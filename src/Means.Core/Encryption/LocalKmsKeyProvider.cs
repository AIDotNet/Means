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
    public const string DefaultMasterKeyId = "alias/means/s3";
    private const byte WrapFormatVersion = 1;
    private const int KeySizeBytes = 32;
    private const int NonceSizeBytes = 12;
    private const int TagSizeBytes = 16;
    private const int WrappedKeyLength = 1 + NonceSizeBytes + KeySizeBytes + TagSizeBytes;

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
        _defaultKeyId = string.IsNullOrWhiteSpace(defaultKeyId)
            ? DefaultMasterKeyId
            : defaultKeyId.Trim();
        _fallbackKeyFilePath = string.IsNullOrWhiteSpace(fallbackKeyFilePath)
            ? null
            : fallbackKeyFilePath;

        if (!string.IsNullOrWhiteSpace(masterKeyBase64))
        {
            _masterKey = DecodeKey(masterKeyBase64, "Means:Encryption:MasterKeyBase64");
        }

        var named = new Dictionary<string, byte[]>(StringComparer.Ordinal);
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
        var effectiveKeyId = ResolveKeyId(keyId);
        var kek = ResolveKek(effectiveKeyId);
        try
        {
            var plaintextKey = RandomNumberGenerator.GetBytes(KeySizeBytes);
            var nonce = RandomNumberGenerator.GetBytes(NonceSizeBytes);
            var ciphertext = new byte[KeySizeBytes];
            var tag = new byte[TagSizeBytes];
            var aad = BuildWrapAad(effectiveKeyId);

            using var aes = new AesGcm(kek, TagSizeBytes);
            aes.Encrypt(nonce, plaintextKey, ciphertext, tag, aad);

            var wrapped = new byte[WrappedKeyLength];
            wrapped[0] = WrapFormatVersion;
            Buffer.BlockCopy(nonce, 0, wrapped, 1, NonceSizeBytes);
            Buffer.BlockCopy(ciphertext, 0, wrapped, 1 + NonceSizeBytes, KeySizeBytes);
            Buffer.BlockCopy(tag, 0, wrapped, 1 + NonceSizeBytes + KeySizeBytes, TagSizeBytes);

            return Task.FromResult((effectiveKeyId, plaintextKey, wrapped));
        }
        finally
        {
            if (!_namedKeys.ContainsKey(effectiveKeyId))
            {
                CryptographicOperations.ZeroMemory(kek);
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

        var effectiveKeyId = ResolveKeyId(keyId);
        var kek = ResolveKek(effectiveKeyId);
        try
        {
            var nonce = encryptedDataKey.AsSpan(1, NonceSizeBytes);
            var ciphertext = encryptedDataKey.AsSpan(1 + NonceSizeBytes, KeySizeBytes);
            var tag = encryptedDataKey.AsSpan(1 + NonceSizeBytes + KeySizeBytes, TagSizeBytes);
            var plaintextKey = new byte[KeySizeBytes];
            var aad = BuildWrapAad(effectiveKeyId);

            using var aes = new AesGcm(kek, TagSizeBytes);
            aes.Decrypt(nonce, ciphertext, tag, plaintextKey, aad);

            return Task.FromResult(plaintextKey);
        }
        finally
        {
            if (!_namedKeys.ContainsKey(effectiveKeyId))
            {
                CryptographicOperations.ZeroMemory(kek);
            }
        }
    }

    private string ResolveKeyId(string? keyId)
    {
        return string.IsNullOrWhiteSpace(keyId) ? _defaultKeyId : keyId.Trim();
    }

    private byte[] ResolveKek(string effectiveKeyId)
    {
        if (_namedKeys.TryGetValue(effectiveKeyId, out var namedKek))
        {
            return namedKek;
        }

        var masterKey = EnsureMasterKey();
        return HKDF.DeriveKey(
            HashAlgorithmName.SHA256,
            masterKey,
            KeySizeBytes,
            HkdfSalt,
            Encoding.UTF8.GetBytes(effectiveKeyId));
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

            _masterKey = RandomNumberGenerator.GetBytes(KeySizeBytes);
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

        var generated = RandomNumberGenerator.GetBytes(KeySizeBytes);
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

        if (decoded.Length != KeySizeBytes)
        {
            throw new InvalidOperationException(
                $"Encryption key '{sourceName}' must be exactly {KeySizeBytes} bytes (256 bits), but was {decoded.Length} bytes.");
        }

        return decoded;
    }

    private static byte[] BuildWrapAad(string keyId)
    {
        return Encoding.UTF8.GetBytes("means-dek-wrap-v1:" + keyId);
    }
}
