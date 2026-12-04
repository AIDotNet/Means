using System.Net;

namespace Means;

/// <summary>
/// Bucket list entry.
/// </summary>
public sealed class BucketSummary
{
    public BucketSummary()
    {
    }

    public BucketSummary(string name, DateTimeOffset? creationDate = null)
    {
        Name = name;
        CreationDate = creationDate;
    }

    public string Name { get; set; } = "";

    public DateTimeOffset? CreationDate { get; set; }
}

/// <summary>
/// Object list entry.
/// </summary>
public sealed class ObjectSummary
{
    public ObjectSummary()
    {
    }

    public ObjectSummary(string key, long size, string? eTag = null, DateTimeOffset? lastModified = null)
    {
        Key = key;
        Size = size;
        ETag = eTag;
        LastModified = lastModified;
    }

    public string Key { get; set; } = "";

    public string? ETag { get; set; }

    public long Size { get; set; }

    public DateTimeOffset? LastModified { get; set; }

    public string? StorageClass { get; set; }

    public string? ContentType { get; set; }
}

/// <summary>
/// Paged ListObjectsV2 result.
/// </summary>
public sealed class ListObjectsResult
{
    public string BucketName { get; set; } = "";

    public string? Prefix { get; set; }

    public string? Delimiter { get; set; }

    public int KeyCount { get; set; }

    public int? MaxKeys { get; set; }

    public bool IsTruncated { get; set; }

    public string? NextContinuationToken { get; set; }

    public List<ObjectSummary> Objects { get; set; } = [];

    public List<string> CommonPrefixes { get; set; } = [];
}

public sealed class BucketVersioningResult : IMeansResponse, IMeansResponseMetadata
{
    public string BucketName { get; set; } = "";

    public string Status { get; set; } = "";

    public HttpStatusCode StatusCode { get; set; }

    public string? RequestId { get; set; }
}

public sealed class ObjectVersionSummary
{
    public string Key { get; set; } = "";

    public string VersionId { get; set; } = "";

    public bool IsLatest { get; set; }

    public bool IsDeleteMarker { get; set; }

    public string? ETag { get; set; }

    public long Size { get; set; }

    public DateTimeOffset? LastModified { get; set; }
}

public sealed class ListObjectVersionsResult : IMeansResponse, IMeansResponseMetadata
{
    public string BucketName { get; set; } = "";

    public string? Prefix { get; set; }

    public string? Delimiter { get; set; }

    public bool IsTruncated { get; set; }

    public string? NextKeyMarker { get; set; }

    public string? NextVersionIdMarker { get; set; }

    public List<ObjectVersionSummary> Versions { get; set; } = [];

    public List<string> CommonPrefixes { get; set; } = [];

    public HttpStatusCode StatusCode { get; set; }

    public string? RequestId { get; set; }
}

public sealed class BucketLifecycleConfiguration
{
    public List<LifecycleRule> Rules { get; set; } = [];
}

public sealed class LifecycleRule
{
    public string Id { get; set; } = "";

    public string Status { get; set; } = "Enabled";

    public string Prefix { get; set; } = "";

    public int? ExpirationDays { get; set; }

    public int? NoncurrentVersionExpirationDays { get; set; }

    public int? AbortIncompleteMultipartUploadDays { get; set; }
}

public sealed class BucketLifecycleResult : IMeansResponse, IMeansResponseMetadata
{
    public string BucketName { get; set; } = "";

    public BucketLifecycleConfiguration Configuration { get; set; } = new();

    public HttpStatusCode StatusCode { get; set; }

    public string? RequestId { get; set; }
}

public sealed class BucketXmlConfigurationResult : IMeansResponse, IMeansResponseMetadata
{
    public string BucketName { get; set; } = "";

    public string Xml { get; set; } = "";

    public HttpStatusCode StatusCode { get; set; }

    public string? RequestId { get; set; }
}

public sealed class ObjectTaggingResult : IMeansResponse, IMeansResponseMetadata
{
    public string BucketName { get; set; } = "";

    public string Key { get; set; } = "";

    public string? VersionId { get; set; }

    public Dictionary<string, string> Tags { get; set; } = [with(StringComparer.Ordinal)];

    public HttpStatusCode StatusCode { get; set; }

    public string? RequestId { get; set; }
}

/// <summary>
/// Metadata returned by HEAD object and GET object.
/// </summary>
public sealed class ObjectHeadResult : IMeansResponse, IMeansResponseMetadata
{
    public string? BucketName { get; set; }

    public string? Key { get; set; }

    public HttpStatusCode StatusCode { get; set; }

    public string? ETag { get; set; }

    public long? ContentLength { get; set; }

    public string? ContentType { get; set; }

    public DateTimeOffset? LastModified { get; set; }

    public string? CacheControl { get; set; }

    public string? ContentDisposition { get; set; }

    public string? ContentEncoding { get; set; }

    public string? AcceptRanges { get; set; }

    public string? VersionId { get; set; }

    public string? ObjectLockMode { get; set; }

    public DateTimeOffset? ObjectLockRetainUntilDate { get; set; }

    public string? ObjectLockLegalHoldStatus { get; set; }

    public string? RequestId { get; set; }

    public Dictionary<string, string> Metadata { get; set; } = [with(StringComparer.OrdinalIgnoreCase)];
}

/// <summary>
/// Stream and metadata returned by GET object.
/// </summary>
public sealed class GetObjectResult : IDisposable, IAsyncDisposable
{
    private readonly IDisposable? _owner;

    internal GetObjectResult(Stream content, ObjectHeadResult head, IDisposable? owner)
    {
        Content = content;
        Head = head;
        _owner = owner;
    }

    public Stream Content { get; }

    public ObjectHeadResult Head { get; }

    public string? ETag => Head.ETag;

    public long? ContentLength => Head.ContentLength;

    public string? ContentType => Head.ContentType;

    public DateTimeOffset? LastModified => Head.LastModified;

    public Dictionary<string, string> Metadata => Head.Metadata;

    public void Dispose()
    {
        Content.Dispose();
        _owner?.Dispose();
    }

    public ValueTask DisposeAsync()
    {
        Content.Dispose();
        _owner?.Dispose();
        return default;
    }
}

/// <summary>
/// Result returned after PUT object.
/// </summary>
public sealed class PutObjectResult : IMeansResponse, IMeansResponseMetadata
{
    public string BucketName { get; set; } = "";

    public string Key { get; set; } = "";

    public HttpStatusCode StatusCode { get; set; }

    public string? ETag { get; set; }

    public DateTimeOffset? LastModified { get; set; }

    public string? VersionId { get; set; }

    public string? RequestId { get; set; }
}

public sealed class DeleteObjectResult : IMeansResponse, IMeansResponseMetadata
{
    public string BucketName { get; set; } = "";

    public string Key { get; set; } = "";

    public string? VersionId { get; set; }

    public bool DeleteMarker { get; set; }

    public HttpStatusCode StatusCode { get; set; }

    public string? RequestId { get; set; }
}

/// <summary>
/// Result returned after server-side object copy.
/// </summary>
public sealed class CopyObjectResult : IMeansResponse, IMeansResponseMetadata
{
    public string BucketName { get; set; } = "";

    public string Key { get; set; } = "";

    public string SourceBucketName { get; set; } = "";

    public string SourceKey { get; set; } = "";

    public string? SourceVersionId { get; set; }

    public HttpStatusCode StatusCode { get; set; }

    public string? ETag { get; set; }

    public DateTimeOffset? LastModified { get; set; }

    public string? VersionId { get; set; }

    public string? RequestId { get; set; }
}

public sealed class CopyObjectOptions
{
    public string SourceBucketName { get; set; } = "";

    public string SourceKey { get; set; } = "";

    public string? SourceVersionId { get; set; }

    public string DestinationBucketName { get; set; } = "";

    public string DestinationKey { get; set; } = "";

    public IReadOnlyDictionary<string, string>? Metadata { get; set; }

    public string? MetadataDirective { get; set; }

    public string? ContentType { get; set; }

    public string? CacheControl { get; set; }

    public string? ContentDisposition { get; set; }
}

/// <summary>
/// Multipart upload session returned after CreateMultipartUpload.
/// </summary>
public sealed class MultipartUploadResult : IMeansResponse, IMeansResponseMetadata
{
    public string BucketName { get; set; } = "";

    public string Key { get; set; } = "";

    public string UploadId { get; set; } = "";

    public HttpStatusCode StatusCode { get; set; }

    public string? RequestId { get; set; }
}

/// <summary>
/// Result returned after uploading one multipart part.
/// </summary>
public sealed class UploadPartResult : IMeansResponse, IMeansResponseMetadata
{
    public string BucketName { get; set; } = "";

    public string Key { get; set; } = "";

    public string UploadId { get; set; } = "";

    public int PartNumber { get; set; }

    public string? ETag { get; set; }

    public HttpStatusCode StatusCode { get; set; }

    public string? RequestId { get; set; }
}

/// <summary>
/// Options for server-side UploadPartCopy.
/// </summary>
public sealed class UploadPartCopyOptions
{
    public string BucketName { get; set; } = "";

    public string Key { get; set; } = "";

    public string UploadId { get; set; } = "";

    public int PartNumber { get; set; }

    public string SourceBucketName { get; set; } = "";

    public string SourceKey { get; set; } = "";

    public string? SourceVersionId { get; set; }

    public string? CopySourceRange { get; set; }
}

/// <summary>
/// Result returned after server-side UploadPartCopy.
/// </summary>
public sealed class CopyPartResult : IMeansResponse, IMeansResponseMetadata
{
    public string BucketName { get; set; } = "";

    public string Key { get; set; } = "";

    public string UploadId { get; set; } = "";

    public int PartNumber { get; set; }

    public string SourceBucketName { get; set; } = "";

    public string SourceKey { get; set; } = "";

    public string? SourceVersionId { get; set; }

    public string? ETag { get; set; }

    public DateTimeOffset? LastModified { get; set; }

    public HttpStatusCode StatusCode { get; set; }

    public string? RequestId { get; set; }
}

/// <summary>
/// Part reference supplied to CompleteMultipartUpload.
/// </summary>
public sealed class CompletedMultipartPart
{
    public CompletedMultipartPart()
    {
    }

    public CompletedMultipartPart(int partNumber, string eTag)
    {
        PartNumber = partNumber;
        ETag = eTag;
    }

    public int PartNumber { get; set; }

    public string ETag { get; set; } = "";
}

/// <summary>
/// Result returned after completing a multipart upload.
/// </summary>
public sealed class CompleteMultipartUploadResult : IMeansResponse, IMeansResponseMetadata
{
    public string BucketName { get; set; } = "";

    public string Key { get; set; } = "";

    public string? Location { get; set; }

    public string? ETag { get; set; }

    public HttpStatusCode StatusCode { get; set; }

    public string? RequestId { get; set; }
}

/// <summary>
/// Multipart part list entry.
/// </summary>
public sealed class MultipartPartSummary
{
    public int PartNumber { get; set; }

    public string? ETag { get; set; }

    public long Size { get; set; }

    public DateTimeOffset? LastModified { get; set; }
}

/// <summary>
/// Paged ListParts result.
/// </summary>
public sealed class ListPartsResult : IMeansResponse, IMeansResponseMetadata
{
    public string BucketName { get; set; } = "";

    public string Key { get; set; } = "";

    public string UploadId { get; set; } = "";

    public DateTimeOffset? Initiated { get; set; }

    public int PartNumberMarker { get; set; }

    public int NextPartNumberMarker { get; set; }

    public int MaxParts { get; set; }

    public bool IsTruncated { get; set; }

    public List<MultipartPartSummary> Parts { get; set; } = [];

    public HttpStatusCode StatusCode { get; set; }

    public string? RequestId { get; set; }
}

/// <summary>
/// In-progress multipart upload list entry.
/// </summary>
public sealed class MultipartUploadSummary
{
    public string Key { get; set; } = "";

    public string UploadId { get; set; } = "";

    public DateTimeOffset? Initiated { get; set; }
}

/// <summary>
/// Paged ListMultipartUploads result.
/// </summary>
public sealed class ListMultipartUploadsResult : IMeansResponse, IMeansResponseMetadata
{
    public string BucketName { get; set; } = "";

    public string? Prefix { get; set; }

    public string? Delimiter { get; set; }

    public string? KeyMarker { get; set; }

    public string? UploadIdMarker { get; set; }

    public int MaxUploads { get; set; }

    public bool IsTruncated { get; set; }

    public string? NextKeyMarker { get; set; }

    public string? NextUploadIdMarker { get; set; }

    public List<MultipartUploadSummary> Uploads { get; set; } = [];

    public List<string> CommonPrefixes { get; set; } = [];

    public HttpStatusCode StatusCode { get; set; }

    public string? RequestId { get; set; }
}

public sealed class ListMultipartUploadsOptions
{
    public string BucketName { get; set; } = "";

    public string? Prefix { get; set; }

    public string? Delimiter { get; set; }

    public string? KeyMarker { get; set; }

    public string? UploadIdMarker { get; set; }

    public int? MaxUploads { get; set; }
}

/// <summary>
/// Optional overrides for a presigned GET URL.
/// Values are signed into the URL as S3 <c>response-*</c> query parameters.
/// </summary>
public sealed class PresignedGetUrlOptions
{
    /// <summary>
    /// Optional object version id.
    /// </summary>
    public string? VersionId { get; set; }

    /// <summary>
    /// Overrides the response <c>Content-Type</c> header via <c>response-content-type</c>.
    /// </summary>
    public string? ResponseContentType { get; set; }

    /// <summary>
    /// Overrides the response <c>Content-Language</c> header via <c>response-content-language</c>.
    /// </summary>
    public string? ResponseContentLanguage { get; set; }

    /// <summary>
    /// Overrides the response <c>Expires</c> header via <c>response-expires</c>.
    /// </summary>
    public string? ResponseExpires { get; set; }

    /// <summary>
    /// Overrides the response <c>Cache-Control</c> header via <c>response-cache-control</c>.
    /// </summary>
    public string? ResponseCacheControl { get; set; }

    /// <summary>
    /// Overrides the response <c>Content-Disposition</c> header via <c>response-content-disposition</c>.
    /// Use this to customize the download filename, e.g. <c>attachment; filename="report.pdf"</c>.
    /// </summary>
    public string? ResponseContentDisposition { get; set; }

    /// <summary>
    /// Overrides the response <c>Content-Encoding</c> header via <c>response-content-encoding</c>.
    /// </summary>
    public string? ResponseContentEncoding { get; set; }
}

/// <summary>
/// SigV4 presigned request information.
/// </summary>
public sealed class PresignedRequest
{
    public PresignedRequest()
    {
    }

    public PresignedRequest(Uri url, HttpMethod method, DateTimeOffset expiresAt)
    {
        Url = url;
        Method = method;
        ExpiresAt = expiresAt;
    }

    public Uri Url { get; set; } = new("about:blank");

    public HttpMethod Method { get; set; } = HttpMethod.Get;

    public DateTimeOffset ExpiresAt { get; set; }

    public Dictionary<string, string> Headers { get; set; } = [with(StringComparer.OrdinalIgnoreCase)];

    public override string ToString()
    {
        return Url.ToString();
    }
}

/// <summary>
/// Options for creating a bucket.
/// </summary>
public sealed class CreateBucketOptions
{
    public string BucketName { get; set; } = "";

    public bool ObjectLockEnabledForBucket { get; set; }
}

/// <summary>
/// Options for uploading an object, including optional Object Lock headers.
/// </summary>
public sealed class PutObjectOptions
{
    public string BucketName { get; set; } = "";

    public string Key { get; set; } = "";

    public Stream Content { get; set; } = Stream.Null;

    public string? ContentType { get; set; }

    public IReadOnlyDictionary<string, string>? Metadata { get; set; }

    public string? CacheControl { get; set; }

    public string? ContentDisposition { get; set; }

    public string? ObjectLockMode { get; set; }

    public DateTimeOffset? ObjectLockRetainUntilDate { get; set; }

    public string? ObjectLockLegalHoldStatus { get; set; }
}

/// <summary>
/// Default retention settings inside a bucket Object Lock configuration.
/// </summary>
public sealed class ObjectLockDefaultRetention
{
    public string Mode { get; set; } = "GOVERNANCE";

    public int? Days { get; set; }

    public int? Years { get; set; }
}

/// <summary>
/// Rule wrapper inside an Object Lock configuration.
/// </summary>
public sealed class ObjectLockRule
{
    public ObjectLockDefaultRetention? DefaultRetention { get; set; }
}

/// <summary>
/// Bucket-level Object Lock configuration.
/// </summary>
public sealed class ObjectLockConfiguration
{
    public string ObjectLockEnabled { get; set; } = "Enabled";

    public ObjectLockRule? Rule { get; set; }
}

public sealed class ObjectLockConfigurationResult : IMeansResponse, IMeansResponseMetadata
{
    public string BucketName { get; set; } = "";

    public ObjectLockConfiguration Configuration { get; set; } = new();

    public HttpStatusCode StatusCode { get; set; }

    public string? RequestId { get; set; }
}

/// <summary>
/// Object retention configuration (GOVERNANCE or COMPLIANCE).
/// </summary>
public sealed class ObjectRetention
{
    public string Mode { get; set; } = "GOVERNANCE";

    public DateTimeOffset RetainUntilDate { get; set; }
}

public sealed class ObjectRetentionResult : IMeansResponse, IMeansResponseMetadata
{
    public string BucketName { get; set; } = "";

    public string Key { get; set; } = "";

    public string? VersionId { get; set; }

    public string? Mode { get; set; }

    public DateTimeOffset? RetainUntilDate { get; set; }

    public HttpStatusCode StatusCode { get; set; }

    public string? RequestId { get; set; }
}

public sealed class ObjectLegalHoldResult : IMeansResponse, IMeansResponseMetadata
{
    public string BucketName { get; set; } = "";

    public string Key { get; set; } = "";

    public string? VersionId { get; set; }

    public string Status { get; set; } = "OFF";

    public HttpStatusCode StatusCode { get; set; }

    public string? RequestId { get; set; }
}

/// <summary>
/// Temporary security credentials issued by STS.
/// </summary>
public sealed class StsCredentials
{
    public string AccessKeyId { get; set; } = "";

    public string SecretAccessKey { get; set; } = "";

    public string SessionToken { get; set; } = "";

    public DateTimeOffset? Expiration { get; set; }

    public MeansCredentials ToMeansCredentials()
    {
        return new MeansCredentials(AccessKeyId, SecretAccessKey, SessionToken);
    }
}

public sealed class AssumedRoleUser
{
    public string AssumedRoleId { get; set; } = "";

    public string Arn { get; set; } = "";
}

public sealed class AssumeRoleOptions
{
    public string RoleArn { get; set; } = "";

    public string RoleSessionName { get; set; } = "";

    public int? DurationSeconds { get; set; }

    public string? Policy { get; set; }
}

public sealed class AssumeRoleResult : IMeansResponse, IMeansResponseMetadata
{
    public StsCredentials Credentials { get; set; } = new();

    public AssumedRoleUser AssumedRoleUser { get; set; } = new();

    public HttpStatusCode StatusCode { get; set; }

    public string? RequestId { get; set; }
}

public sealed class GetSessionTokenOptions
{
    public int? DurationSeconds { get; set; }
}

public sealed class GetSessionTokenResult : IMeansResponse, IMeansResponseMetadata
{
    public StsCredentials Credentials { get; set; } = new();

    public HttpStatusCode StatusCode { get; set; }

    public string? RequestId { get; set; }
}

public sealed class IamUser
{
    public string UserName { get; set; } = "";

    public string? TenantId { get; set; }

    public string? Arn { get; set; }

    public bool Enabled { get; set; } = true;

    public List<string> Policies { get; set; } = [];

    public List<string> Groups { get; set; } = [];

    public DateTimeOffset? CreatedAt { get; set; }

    public DateTimeOffset? UpdatedAt { get; set; }
}

public sealed class CreateIamUserOptions
{
    public string UserName { get; set; } = "";

    public string? TenantId { get; set; }

    public bool Enabled { get; set; } = true;

    public IReadOnlyList<string>? Policies { get; set; }

    public IReadOnlyList<string>? Groups { get; set; }
}

public sealed class IamUserResult : IMeansResponse, IMeansResponseMetadata
{
    public IamUser User { get; set; } = new();

    public HttpStatusCode StatusCode { get; set; }

    public string? RequestId { get; set; }
}

public sealed class ListIamUsersResult : IMeansResponse, IMeansResponseMetadata
{
    public List<IamUser> Users { get; set; } = [];

    public HttpStatusCode StatusCode { get; set; }

    public string? RequestId { get; set; }
}

public sealed class IamRole
{
    public string RoleName { get; set; } = "";

    public string? TenantId { get; set; }

    public string? Arn { get; set; }

    public string? AssumeRolePolicyDocument { get; set; }

    public List<string> Policies { get; set; } = [];

    public int? MaxSessionDurationSeconds { get; set; }

    public string? Description { get; set; }

    public DateTimeOffset? CreatedAt { get; set; }

    public DateTimeOffset? UpdatedAt { get; set; }
}

public sealed class CreateIamRoleOptions
{
    public string RoleName { get; set; } = "";

    public string? TenantId { get; set; }

    public string? AssumeRolePolicyDocument { get; set; }

    public IReadOnlyList<string>? Policies { get; set; }

    public int? MaxSessionDurationSeconds { get; set; }

    public string? Description { get; set; }
}

public sealed class IamRoleResult : IMeansResponse, IMeansResponseMetadata
{
    public IamRole Role { get; set; } = new();

    public HttpStatusCode StatusCode { get; set; }

    public string? RequestId { get; set; }
}

public sealed class ListIamRolesResult : IMeansResponse, IMeansResponseMetadata
{
    public List<IamRole> Roles { get; set; } = [];

    public HttpStatusCode StatusCode { get; set; }

    public string? RequestId { get; set; }
}

public sealed class IamPolicy
{
    public string PolicyName { get; set; } = "";

    public string? TenantId { get; set; }

    public string? Arn { get; set; }

    public string Document { get; set; } = "";

    public string? Description { get; set; }

    public DateTimeOffset? CreatedAt { get; set; }

    public DateTimeOffset? UpdatedAt { get; set; }
}

public sealed class PutIamPolicyOptions
{
    public string PolicyName { get; set; } = "";

    public string Document { get; set; } = "";

    public string? Description { get; set; }

    public string? TenantId { get; set; }
}

public sealed class IamPolicyResult : IMeansResponse, IMeansResponseMetadata
{
    public IamPolicy Policy { get; set; } = new();

    public HttpStatusCode StatusCode { get; set; }

    public string? RequestId { get; set; }
}

public sealed class ListIamPoliciesResult : IMeansResponse, IMeansResponseMetadata
{
    public List<IamPolicy> Policies { get; set; } = [];

    public HttpStatusCode StatusCode { get; set; }

    public string? RequestId { get; set; }
}

public sealed class RotateAccessKeyOptions
{
    public int? GracePeriodSeconds { get; set; }

    public bool? DeactivateOldKey { get; set; }

    public string? Description { get; set; }
}

public sealed class RotateAccessKeyResult : IMeansResponse, IMeansResponseMetadata
{
    public string AccessKey { get; set; } = "";

    public string SecretKey { get; set; } = "";

    public string? PreviousAccessKey { get; set; }

    public DateTimeOffset? GracePeriodExpiresAt { get; set; }

    public DateTimeOffset? CreatedAt { get; set; }

    public HttpStatusCode StatusCode { get; set; }

    public string? RequestId { get; set; }
}
