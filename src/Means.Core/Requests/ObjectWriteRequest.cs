namespace Means.Core;

/// <summary>
/// C# 15 closed hierarchy unifying shared object-write request properties across single-PUT,
/// multipart-initiation, and server-side copy commands.
/// </summary>
public closed record class ObjectWriteRequest(
    IReadOnlyDictionary<string, string> Metadata,
    string? ContentType,
    string? CacheControl,
    string? ContentDisposition,
    string? ServerSideEncryption = null,
    string? KmsKeyId = null,
    string? StorageClass = null,
    ObjectRetention? Retention = null,
    ObjectLegalHold? LegalHold = null,
    string? TenantId = null);
