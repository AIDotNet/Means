namespace Means.Core;

/// <summary>
/// Envelope encryption provider for server-side encryption (SSE-S3 and SSE-KMS).
/// </summary>
public interface IServerSideEncryptionProvider
{
    public const string Aes256 = "AES256";
    public const string AwsKms = "aws:kms";

    public static string NormalizeAlgorithm(string algorithm)
    {
        if (string.Equals(algorithm, Aes256, StringComparison.OrdinalIgnoreCase))
        {
            return Aes256;
        }

        if (string.Equals(algorithm, AwsKms, StringComparison.OrdinalIgnoreCase))
        {
            return AwsKms;
        }

        throw new MeansException(
            MeansErrorCodes.InvalidArgument,
            "The encryption method specified is not supported. Supported values are AES256 and aws:kms.",
            400);
    }

    public static ServerSideEncryptionSpec ParseSpec(string algorithm, string? kmsKeyId = null)
    {
        var normalized = NormalizeAlgorithm(algorithm);
        if (string.Equals(normalized, Aes256, StringComparison.Ordinal))
        {
            if (!string.IsNullOrWhiteSpace(kmsKeyId))
            {
                throw new MeansException(
                    MeansErrorCodes.InvalidArgument,
                    "KMS key ID cannot be specified when using AES256 encryption.",
                    400);
            }

            return new Aes256Encryption();
        }

        return new AwsKmsEncryption(kmsKeyId);
    }

    /// <summary>
    /// Encrypts <paramref name="plaintext"/> to <paramref name="ciphertextOutput"/> using streaming chunked
    /// AES-256-GCM without buffering the full payload in memory.
    /// </summary>
    Task<EncryptedStreamResult> EncryptAsync(
        Stream plaintext,
        Stream ciphertextOutput,
        ServerSideEncryptionSpec encryption,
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
