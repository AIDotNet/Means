using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;

namespace Means.Protocol.S3;

internal static class SigV4Cryptography
{
    private readonly record struct SigningKeyCacheKey(string SecretKey, string Date, string Region, string Service);

    private static readonly ConcurrentDictionary<SigningKeyCacheKey, byte[]> SigningKeyCache = new();
    private static readonly byte[] Aws4RequestBytes = "aws4_request"u8.ToArray();

    public static string ComputeSignature(string secretKey, SigV4CredentialScope credential, string amzDate, string canonicalRequest)
    {
        Span<byte> canonicalHash = stackalloc byte[32];
        ComputeUtf8Sha256(canonicalRequest, canonicalHash);

        var scope = $"{credential.Date}/{credential.Region}/{credential.Service}/aws4_request";
        var stringToSign = $"AWS4-HMAC-SHA256\n{amzDate}\n{scope}\n{Convert.ToHexStringLower(canonicalHash)}";

        var signingKey = GetOrDeriveSigningKey(secretKey, credential.Date, credential.Region, credential.Service);
        Span<byte> sigBytes = stackalloc byte[32];
        ComputeUtf8HmacSha256(signingKey, stringToSign, sigBytes);
        return Convert.ToHexStringLower(sigBytes);
    }

    public static byte[] DeriveSigningKey(string secretKey, string date, string region, string service)
    {
        return GetOrDeriveSigningKey(secretKey, date, region, service);
    }

    private static byte[] GetOrDeriveSigningKey(string secretKey, string date, string region, string service)
    {
        var cacheKey = new SigningKeyCacheKey(secretKey, date, region, service);
        if (SigningKeyCache.TryGetValue(cacheKey, out var cached))
        {
            return cached;
        }

        var secretMaxBytes = Encoding.UTF8.GetMaxByteCount(secretKey.Length) + 4;
        byte[]? rentedSecret = null;
        Span<byte> initialKey = secretMaxBytes <= 256
            ? stackalloc byte[secretMaxBytes]
            : (rentedSecret = new byte[secretMaxBytes]);
        "AWS4"u8.CopyTo(initialKey);
        var initialKeyLen = 4 + Encoding.UTF8.GetBytes(secretKey, initialKey[4..]);

        Span<byte> kDate = stackalloc byte[32];
        Span<byte> kRegion = stackalloc byte[32];
        Span<byte> kService = stackalloc byte[32];
        ComputeUtf8HmacSha256(initialKey[..initialKeyLen], date, kDate);
        ComputeUtf8HmacSha256(kDate, region, kRegion);
        ComputeUtf8HmacSha256(kRegion, service, kService);

        var kSigning = new byte[32];
        HMACSHA256.HashData(kService, Aws4RequestBytes, kSigning);

        if (SigningKeyCache.Count >= 1024)
        {
            SigningKeyCache.Clear();
        }

        SigningKeyCache[cacheKey] = kSigning;
        return kSigning;
    }

    public static string Hex(byte[] bytes)
    {
        return Convert.ToHexStringLower(bytes);
    }

    public static bool FixedTimeEquals(string expected, string actual)
    {
        if (expected.Length != actual.Length)
        {
            return false;
        }

        if (expected.Length <= 128)
        {
            Span<byte> expectedBytes = stackalloc byte[expected.Length];
            Span<byte> actualBytes = stackalloc byte[actual.Length];
            Encoding.ASCII.GetBytes(expected, expectedBytes);
            Encoding.ASCII.GetBytes(actual, actualBytes);
            return CryptographicOperations.FixedTimeEquals(expectedBytes, actualBytes);
        }

        var expArr = Encoding.ASCII.GetBytes(expected);
        var actArr = Encoding.ASCII.GetBytes(actual);
        return actArr.Length == expArr.Length && CryptographicOperations.FixedTimeEquals(expArr, actArr);
    }

    private static void ComputeUtf8Sha256(string text, Span<byte> destination)
    {
        var maxBytes = Encoding.UTF8.GetMaxByteCount(text.Length);
        if (maxBytes <= 1024)
        {
            Span<byte> utf8 = stackalloc byte[maxBytes];
            var written = Encoding.UTF8.GetBytes(text, utf8);
            SHA256.HashData(utf8[..written], destination);
            return;
        }

        var rented = System.Buffers.ArrayPool<byte>.Shared.Rent(maxBytes);
        try
        {
            var written = Encoding.UTF8.GetBytes(text, rented);
            SHA256.HashData(rented.AsSpan(0, written), destination);
        }
        finally
        {
            System.Buffers.ArrayPool<byte>.Shared.Return(rented);
        }
    }

    private static void ComputeUtf8HmacSha256(ReadOnlySpan<byte> key, string value, Span<byte> destination)
    {
        var maxBytes = Encoding.UTF8.GetMaxByteCount(value.Length);
        if (maxBytes <= 512)
        {
            Span<byte> utf8 = stackalloc byte[maxBytes];
            var written = Encoding.UTF8.GetBytes(value, utf8);
            HMACSHA256.HashData(key, utf8[..written], destination);
            return;
        }

        var rented = System.Buffers.ArrayPool<byte>.Shared.Rent(maxBytes);
        try
        {
            var written = Encoding.UTF8.GetBytes(value, rented);
            HMACSHA256.HashData(key, rented.AsSpan(0, written), destination);
        }
        finally
        {
            System.Buffers.ArrayPool<byte>.Shared.Return(rented);
        }
    }
}
