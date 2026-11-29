namespace Means.Core;

public static class ServerSideEncryptionAlgorithms
{
    public const string Aes256 = "AES256";
    public const string AwsKms = "aws:kms";

    public static string Normalize(string algorithm)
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

    public static void Validate(string algorithm, string? kmsKeyId)
    {
        var normalized = Normalize(algorithm);
        if (string.Equals(normalized, Aes256, StringComparison.Ordinal)
            && !string.IsNullOrWhiteSpace(kmsKeyId))
        {
            throw new MeansException(
                MeansErrorCodes.InvalidArgument,
                "KMS key ID cannot be specified when using AES256 encryption.",
                400);
        }
    }
}

/// <summary>
/// Bucket-level default server-side encryption configuration (<c>GET/PUT/DELETE /{bucket}?encryption</c>).
/// </summary>
public sealed record BucketEncryptionConfiguration(
    string SseAlgorithm,
    string? KmsMasterKeyId = null,
    bool BucketKeyEnabled = false);

/// <summary>
/// Per-object or per-part encryption envelope persisted alongside storage metadata.
/// </summary>
public sealed record ObjectEncryptionMetadata(
    string Algorithm,
    string? KmsKeyId,
    string EncryptedDataKeyBase64,
    string NonceBase64,
    string TagBase64,
    long PlaintextLength,
    long CiphertextLength,
    int ChunkSizeBytes);

/// <summary>
/// Result of encrypting a plaintext stream into a ciphertext output stream.
/// </summary>
public sealed record EncryptedStreamResult(
    ObjectEncryptionMetadata Metadata,
    string PlaintextETag,
    string CiphertextSha256);
