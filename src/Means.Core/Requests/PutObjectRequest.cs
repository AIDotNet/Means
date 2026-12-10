namespace Means.Core;

/// <summary>
/// Storage-layer command for writing a complete object atomically.
/// Content remains a stream so HTTP uploads do not need to be fully buffered by the host.
/// </summary>
public sealed record PutObjectRequest(
    string BucketName,
    string Key,
    Stream Content,
    string ContentType,
    IReadOnlyDictionary<string, string> Metadata,
    string? CacheControl,
    string? ContentDisposition,
    string? IdempotencyKey = null,
    string? ServerSideEncryption = null,
    string? KmsKeyId = null,
    string? StorageClass = null,
    ObjectRetention? Retention = null,
    ObjectLegalHold? LegalHold = null,
    string? TenantId = null,
    IReadOnlyDictionary<string, string>? Tags = null,
    bool IsReplica = false,
    long? ExpectedContentLength = null)
    : ObjectWriteRequest(
        Metadata,
        ContentType,
        CacheControl,
        ContentDisposition,
        ServerSideEncryption,
        KmsKeyId,
        StorageClass,
        Retention,
        LegalHold,
        TenantId)
{
    public new string ContentType { get; init; } = ContentType;
}
