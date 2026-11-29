namespace Means.Core;

/// <summary>
/// Key Management Service abstraction for generating and unwrapping 256-bit data encryption keys (DEKs).
/// </summary>
public interface IKmsKeyProvider
{
    /// <summary>
    /// Generates a fresh 256-bit plaintext DEK and its KEK-wrapped ciphertext representation.
    /// </summary>
    Task<(string KeyId, byte[] PlaintextKey, byte[] EncryptedDataKey)> GenerateDataKeyAsync(
        string? keyId,
        CancellationToken cancellationToken);

    /// <summary>
    /// Unwraps a previously generated encrypted data key back into its 256-bit plaintext DEK.
    /// </summary>
    Task<byte[]> DecryptDataKeyAsync(
        string? keyId,
        byte[] encryptedDataKey,
        CancellationToken cancellationToken);
}
