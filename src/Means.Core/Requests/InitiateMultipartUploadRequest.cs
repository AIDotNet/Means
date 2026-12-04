namespace Means.Core;

/// <summary>
/// Storage-layer command for starting a multipart upload.
/// Object metadata is captured at initiation, matching S3 multipart semantics.
/// </summary>
public sealed record InitiateMultipartUploadRequest(
    string BucketName,
    string Key,
    string ContentType,
    IReadOnlyDictionary<string, string> Metadata,
    string? CacheControl,
    string? ContentDisposition,
    string? ServerSideEncryption = null,
    string? KmsKeyId = null,
    string? StorageClass = null,
    ObjectRetention? Retention = null,
    ObjectLegalHold? LegalHold = null,
    string? TenantId = null)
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
