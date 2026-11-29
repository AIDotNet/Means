using Means.Core;

namespace Means.Configuration;

/// <summary>
/// Configuration options bound to <c>Means:Encryption</c> for server-side encryption (SSE-S3 and SSE-KMS).
/// </summary>
public sealed class EncryptionOptions
{
    /// <summary>
    /// Optional 32-byte (256-bit) Base64-encoded master KEK.
    /// When omitted, a random 256-bit key is generated and persisted in the local metadata directory.
    /// </summary>
    public string? MasterKeyBase64 { get; set; }

    /// <summary>
    /// Default KMS key ID used for <c>aws:kms</c> requests that omit <c>x-amz-server-side-encryption-aws-kms-key-id</c>.
    /// </summary>
    public string DefaultKmsKeyId { get; set; } = LocalKmsKeyProvider.DefaultMasterKeyId;

    /// <summary>
    /// Optional named KMS keys mapping key ID (or ARN/alias) to Base64-encoded 32-byte key material.
    /// </summary>
    public Dictionary<string, string> KmsKeys { get; set; } = new(StringComparer.Ordinal);

    /// <summary>
    /// Plaintext chunk size in bytes used by chunked AES-256-GCM streaming encryption (default 64 KiB).
    /// </summary>
    public int ChunkSizeBytes { get; set; } = ChunkedAesGcmEncryptionProvider.DefaultChunkSizeBytes;
}
