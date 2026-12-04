using System.Runtime.CompilerServices;

namespace Means.Core;

/// <summary>
/// SSE-S3 encryption mode (AES-256). Carries no KMS key ID by construction.
/// </summary>
public readonly record struct Aes256Encryption;

/// <summary>
/// SSE-KMS encryption mode (aws:kms) with an optional KMS key identifier.
/// </summary>
public readonly record struct AwsKmsEncryption(string? KmsKeyId = null);

/// <summary>
/// Non-boxing C# 15 union representing a validated server-side encryption specification.
/// Eliminates impossible states such as pairing <c>AES256</c> with a KMS key ID.
/// </summary>
[Union]
public readonly struct ServerSideEncryptionSpec : IUnion
{
    private readonly byte _tag;
    private readonly string? _kmsKeyId;

    public ServerSideEncryptionSpec(Aes256Encryption value)
    {
        _ = value;
        _tag = 1;
        _kmsKeyId = null;
    }

    public ServerSideEncryptionSpec(AwsKmsEncryption value)
    {
        _tag = 2;
        _kmsKeyId = string.IsNullOrWhiteSpace(value.KmsKeyId) ? null : value.KmsKeyId.Trim();
    }

    public object? Value => _tag switch
    {
        1 => new Aes256Encryption(),
        2 => new AwsKmsEncryption(_kmsKeyId),
        _ => null
    };

    public bool HasValue => _tag != 0;

    public bool TryGetValue(out Aes256Encryption value)
    {
        value = default;
        return _tag == 1;
    }

    public bool TryGetValue(out AwsKmsEncryption value)
    {
        value = new AwsKmsEncryption(_kmsKeyId);
        return _tag == 2;
    }

    public string Algorithm => this switch
    {
        Aes256Encryption => IServerSideEncryptionProvider.Aes256,
        AwsKmsEncryption => IServerSideEncryptionProvider.AwsKms,
        null => throw new InvalidOperationException("ServerSideEncryptionSpec has no value.")
    };

    public string? KmsKeyId => this switch
    {
        Aes256Encryption => null,
        AwsKmsEncryption kms => kms.KmsKeyId,
        null => null
    };
}

/// <summary>
/// Bucket-level default server-side encryption configuration (<c>GET/PUT/DELETE /{bucket}?encryption</c>).
/// </summary>
public sealed record BucketEncryptionConfiguration(
    string SseAlgorithm,
    string? KmsMasterKeyId = null,
    bool BucketKeyEnabled = false)
{
    public ServerSideEncryptionSpec ToSpec() =>
        IServerSideEncryptionProvider.ParseSpec(SseAlgorithm, KmsMasterKeyId);
}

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
    int ChunkSizeBytes)
{
    public ServerSideEncryptionSpec ToSpec() =>
        IServerSideEncryptionProvider.ParseSpec(Algorithm, KmsKeyId);
}

/// <summary>
/// Result of encrypting a plaintext stream into a ciphertext output stream.
/// </summary>
public sealed record EncryptedStreamResult(
    ObjectEncryptionMetadata Metadata,
    string PlaintextETag,
    string CiphertextSha256);
