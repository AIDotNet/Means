namespace Means.Core;

/// <summary>
/// Envelope encryption provider for server-side encryption (SSE-S3 and SSE-KMS).
/// </summary>
public interface IServerSideEncryptionProvider
{
    /// <summary>
    /// Encrypts <paramref name="plaintext"/> to <paramref name="ciphertextOutput"/> using streaming chunked
    /// AES-256-GCM without buffering the full payload in memory.
    /// </summary>
    Task<EncryptedStreamResult> EncryptAsync(
        Stream plaintext,
        Stream ciphertextOutput,
        string algorithm,
        string? kmsKeyId,
        CancellationToken cancellationToken);

    /// <summary>
    /// Creates a seekable decrypting stream over <paramref name="ciphertext"/> supporting O(1) seek for Range GETs.
    /// </summary>
    Task<Stream> CreateDecryptStreamAsync(
        Stream ciphertext,
        ObjectEncryptionMetadata metadata,
        bool leaveOpen = false,
        CancellationToken cancellationToken = default);
}
