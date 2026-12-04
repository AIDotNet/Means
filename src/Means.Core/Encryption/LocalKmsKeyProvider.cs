using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;

namespace Means.Core;

/// <summary>
/// Local KMS key provider wrapping 256-bit DEKs with AES-256-GCM.
/// Supports an explicit 256-bit master key, named KMS keys, and safe dev/test fallback key persistence
/// in the metadata directory when no master key is explicitly configured.
/// </summary>
public sealed class LocalKmsKeyProvider : IKmsKeyProvider
{
    private const byte WrapFormatVersion = 1;
    private const int NonceSizeBytes = 12;
    private const int TagSizeBytes = 16;
    private const int WrappedKeyLength = 1 + NonceSizeBytes + IKmsKeyProvider.DataKeySizeBytes + TagSizeBytes;

    private static readonly byte[] HkdfSalt = "means-local-kms-kek-v1"u8.ToArray();

    private readonly string _defaultKeyId;
    private readonly string? _fallbackKeyFilePath;
    private readonly IReadOnlyDictionary<string, byte[]> _namedKeys;
    private readonly object _masterKeyLock = new();
    private byte[]? _masterKey;

    public LocalKmsKeyProvider(
        string? masterKeyBase64 = null,
        IReadOnlyDictionary<string, string>? kmsKeys = null,
        string? defaultKeyId = null,
        string? fallbackKeyFilePath = null)
    {
        _defaultKeyId = IKmsKeyProvider.ResolveKeyId(defaultKeyId);
        _fallbackKeyFilePath = string.IsNullOrWhiteSpace(fallbackKeyFilePath)
            ? null
            : fallbackKeyFilePath;

        if (!string.IsNullOrWhiteSpace(masterKeyBase64))
        {
            _masterKey = DecodeKey(masterKeyBase64, "Means:Encryption:MasterKeyBase64");
        }

        Dictionary<string, byte[]> named = [with(StringComparer.Ordinal)];
        if (kmsKeys is not null)
        {
            foreach (var entry in kmsKeys)
            {
                if (string.IsNullOrWhiteSpace(entry.Key))
                {
                    continue;
                }

                named[entry.Key.Trim()] = DecodeKey(entry.Value, $"Means:Encryption:KmsKeys:{entry.Key}");
            }
        }

        _namedKeys = named;
    }

    public Task<(string KeyId, byte[] PlaintextKey, byte[] EncryptedDataKey)> GenerateDataKeyAsync(
        string? keyId,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var effectiveKeyId = IKmsKeyProvider.ResolveKeyId(keyId, _defaultKeyId);
        var resolvedKek = ResolveKek(effectiveKeyId);
        try
        {
            var plaintextKey = RandomNumberGenerator.GetBytes(IKmsKeyProvider.DataKeySizeBytes);
            var nonce = RandomNumberGenerator.GetBytes(NonceSizeBytes);
            var ciphertext = new byte[IKmsKeyProvider.DataKeySizeBytes];
            var tag = new byte[TagSizeBytes];
            var aad = BuildWrapAad(effectiveKeyId);

            using var aes = new AesGcm(resolvedKek.Bytes, TagSizeBytes);
            aes.Encrypt(nonce, plaintextKey, ciphertext, tag, aad);

            var wrapped = new byte[WrappedKeyLength];
            wrapped[0] = WrapFormatVersion;
            Buffer.BlockCopy(nonce, 0, wrapped, 1, NonceSizeBytes);
            Buffer.BlockCopy(ciphertext, 0, wrapped, 1 + NonceSizeBytes, IKmsKeyProvider.DataKeySizeBytes);
            Buffer.BlockCopy(tag, 0, wrapped, 1 + NonceSizeBytes + IKmsKeyProvider.DataKeySizeBytes, TagSizeBytes);

            return Task.FromResult((effectiveKeyId, plaintextKey, wrapped));
        }
        finally
        {
            if (resolvedKek is DerivedKek derived)
            {
                CryptographicOperations.ZeroMemory(derived.KeyBytes);
            }
        }
    }

    public Task<byte[]> DecryptDataKeyAsync(
        string? keyId,
        byte[] encryptedDataKey,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (encryptedDataKey is null || encryptedDataKey.Length != WrappedKeyLength || encryptedDataKey[0] != WrapFormatVersion)
        {
            throw new CryptographicException("Encrypted data key is malformed or has an unsupported version.");
        }

        var effectiveKeyId = IKmsKeyProvider.ResolveKeyId(keyId, _defaultKeyId);
        var resolvedKek = ResolveKek(effectiveKeyId);
        try
        {
            var nonce = encryptedDataKey.AsSpan(1, NonceSizeBytes);
            var ciphertext = encryptedDataKey.AsSpan(1 + NonceSizeBytes, IKmsKeyProvider.DataKeySizeBytes);
            var tag = encryptedDataKey.AsSpan(1 + NonceSizeBytes + IKmsKeyProvider.DataKeySizeBytes, TagSizeBytes);
            var plaintextKey = new byte[IKmsKeyProvider.DataKeySizeBytes];
            var aad = BuildWrapAad(effectiveKeyId);

            using var aes = new AesGcm(resolvedKek.Bytes, TagSizeBytes);
            aes.Decrypt(nonce, ciphertext, tag, plaintextKey, aad);

            return Task.FromResult(plaintextKey);
        }
        finally
        {
            if (resolvedKek is DerivedKek derived)
            {
                CryptographicOperations.ZeroMemory(derived.KeyBytes);
            }
        }
    }

    private ResolvedKek ResolveKek(string effectiveKeyId)
    {
        if (_namedKeys.TryGetValue(effectiveKeyId, out var namedKek))
        {
            return new BorrowedKek(namedKek);
        }

        var masterKey = EnsureMasterKey();
        return new DerivedKek(HKDF.DeriveKey(
            HashAlgorithmName.SHA256,
            masterKey,
            IKmsKeyProvider.DataKeySizeBytes,
            HkdfSalt,
            Encoding.UTF8.GetBytes(effectiveKeyId)));
    }

    private byte[] EnsureMasterKey()
    {
        if (_masterKey is not null)
        {
            return _masterKey;
        }

        lock (_masterKeyLock)
        {
            if (_masterKey is not null)
            {
                return _masterKey;
            }

            if (_fallbackKeyFilePath is not null)
            {
                _masterKey = LoadOrCreateFallbackKey(_fallbackKeyFilePath);
                return _masterKey;
            }

            _masterKey = RandomNumberGenerator.GetBytes(IKmsKeyProvider.DataKeySizeBytes);
            return _masterKey;
        }
    }

    private static byte[] LoadOrCreateFallbackKey(string path)
    {
        if (File.Exists(path))
        {
            var existingText = File.ReadAllText(path, Encoding.UTF8).Trim();
            return DecodeKey(existingText, path);
        }

        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var generated = RandomNumberGenerator.GetBytes(IKmsKeyProvider.DataKeySizeBytes);
        var encoded = Convert.ToBase64String(generated);
        var tempPath = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(tempPath, encoded, Encoding.UTF8);
            TryRestrictUnixPermissions(tempPath);
            try
            {
                File.Move(tempPath, path, overwrite: false);
                return generated;
            }
            catch (IOException) when (File.Exists(path))
            {
                // Another thread/process persisted the key first; load it so all writers share one KEK.
                var existingText = File.ReadAllText(path, Encoding.UTF8).Trim();
                return DecodeKey(existingText, path);
            }
        }
        finally
        {
            try
            {
                if (File.Exists(tempPath))
                {
                    File.Delete(tempPath);
                }
            }
            catch
            {
            }
        }
    }

    private static void TryRestrictUnixPermissions(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        try
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
        catch
        {
        }
    }

    private static byte[] DecodeKey(string base64Key, string sourceName)
    {
        byte[] decoded;
        try
        {
            decoded = Convert.FromBase64String(base64Key.Trim());
        }
        catch (FormatException ex)
        {
            throw new InvalidOperationException($"Encryption key '{sourceName}' is not valid Base64.", ex);
        }

        if (decoded.Length != IKmsKeyProvider.DataKeySizeBytes)
        {
            throw new InvalidOperationException(
                $"Encryption key '{sourceName}' must be exactly {IKmsKeyProvider.DataKeySizeBytes} bytes (256 bits), but was {decoded.Length} bytes.");
        }

        return decoded;
    }

    private static byte[] BuildWrapAad(string keyId)
    {
        return Encoding.UTF8.GetBytes("means-dek-wrap-v1:" + keyId);
    }

    private readonly record struct BorrowedKek(byte[] KeyBytes);

    private readonly record struct DerivedKek(byte[] KeyBytes);

    [Union]
    private readonly struct ResolvedKek : IUnion
    {
        private readonly byte _tag;
        private readonly byte[] _bytes;

        public ResolvedKek(BorrowedKek borrowed)
        {
            _tag = 1;
            _bytes = borrowed.KeyBytes;
        }

        public ResolvedKek(DerivedKek derived)
        {
            _tag = 2;
            _bytes = derived.KeyBytes;
        }

        public byte[] Bytes => _bytes;

        public object? Value => _tag switch
        {
            1 => new BorrowedKek(_bytes),
            2 => new DerivedKek(_bytes),
            _ => null
        };

        public bool HasValue => _tag != 0;

        public bool TryGetValue(out BorrowedKek value)
        {
            value = new BorrowedKek(_bytes);
            return _tag == 1;
        }

        public bool TryGetValue(out DerivedKek value)
        {
            value = new DerivedKek(_bytes);
            return _tag == 2;
        }
    }
}
