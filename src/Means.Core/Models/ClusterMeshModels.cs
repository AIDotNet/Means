namespace Means.Core;

public sealed record PeerHeartbeatExchangeRequest(
    ClusterNodeRegistration Node,
    long ControlRevision,
    string HlcTimestamp,
    long ObjectCount,
    long UsedBytes,
    string? PoolState = null,
    PoolDrainProgress? DrainProgress = null,
    IReadOnlyList<BucketUsageInfo>? BucketUsages = null);

public sealed record PeerHeartbeatExchangeResponse(
    ClusterNodeRegistration Node,
    long ControlRevision,
    string HlcTimestamp,
    string SystemPoolId,
    string? LeaderNodeId,
    long ObjectCount,
    long UsedBytes,
    string? PoolState = null,
    PoolDrainProgress? DrainProgress = null,
    IReadOnlyList<BucketUsageInfo>? BucketUsages = null);

public sealed record ClusterControlMutationEntry(
    string Key,
    string? ValueBase64,
    bool IsDelete);

public sealed record ClusterControlMutationBatch(
    long Revision,
    string OriginNodeId,
    string HlcTimestamp,
    IReadOnlyList<ClusterControlMutationEntry> Entries);

public sealed record ClusterControlMutateRequest(
    string OriginNodeId,
    IReadOnlyList<ClusterControlMutationEntry> Entries);

public sealed record ClusterControlMutateResponse(
    long Revision,
    string HlcTimestamp);

public sealed record ClusterControlSyncResponse(
    long CurrentRevision,
    bool FullSnapshot,
    IReadOnlyList<ClusterControlMutationBatch> Batches,
    IReadOnlyList<ClusterControlMutationEntry>? SnapshotEntries = null);

public sealed record PoolObjectLocateResult(
    bool Found,
    string PoolId,
    string NodeId,
    string? VersionId,
    string? ETag,
    long ContentLength,
    string? ContentType,
    DateTimeOffset LastModified,
    bool IsDeleteMarker,
    string? WriteClock,
    IReadOnlyDictionary<string, string>? Metadata = null,
    IReadOnlyDictionary<string, string>? Tags = null,
    string? CacheControl = null,
    string? ContentDisposition = null,
    ObjectEncryptionMetadata? Encryption = null,
    string? StorageClass = null);

public sealed record PoolListRequest(
    string Kind,
    string BucketName,
    string? Prefix,
    string? Delimiter,
    string? StartAfter,
    string? KeyMarker,
    string? VersionIdMarker,
    string? UploadIdMarker,
    int MaxKeys);

public sealed record PoolListedObjectItem(
    string PoolId,
    string Key,
    string VersionId,
    string ETag,
    long ContentLength,
    DateTimeOffset LastModified,
    string? ContentType,
    string? StorageClass,
    bool IsDeleteMarker,
    bool IsLatest,
    string? WriteClock);

public sealed record PoolListResponse(
    string PoolId,
    IReadOnlyList<PoolListedObjectItem> Objects,
    IReadOnlyList<string> CommonPrefixes,
    IReadOnlyList<MultipartUploadSummary> MultipartUploads,
    bool IsTruncated);

public sealed record PoolMultipartInitiateRequest(
    string BucketName,
    string Key,
    string ContentType,
    IReadOnlyDictionary<string, string>? Metadata,
    string? CacheControl,
    string? ContentDisposition,
    string? ServerSideEncryption,
    string? KmsKeyId,
    string? StorageClass,
    ObjectRetention? Retention,
    ObjectLegalHold? LegalHold,
    string? ExplicitUploadId = null);

public sealed record PoolMultipartCompleteRequest(
    string BucketName,
    string Key,
    string UploadId,
    IReadOnlyList<CompletedMultipartPart> Parts);

public sealed record PoolBatchDeleteRequest(
    string BucketName,
    IReadOnlyList<BatchDeleteObjectIdentifier> Objects,
    bool BypassGovernanceRetention);

public sealed record PoolCopyObjectRequest(
    string SourcePoolId,
    string SourceBucket,
    string SourceKey,
    string? SourceVersionId,
    string DestinationBucket,
    string DestinationKey,
    string? MetadataDirective,
    string? ContentType,
    IReadOnlyDictionary<string, string>? Metadata,
    string? CacheControl,
    string? ContentDisposition,
    string? ServerSideEncryption,
    string? KmsKeyId,
    string? StorageClass,
    ObjectRetention? Retention,
    ObjectLegalHold? LegalHold);

public sealed record PoolDrainStatusResponse(
    string PoolId,
    string State,
    PoolDrainProgress? Progress);

public sealed record ClusterMetricsSummaryResponse(
    string NodeId,
    string PoolId,
    long ObjectCount,
    long TotalObjectBytes,
    IReadOnlyList<BucketUsageInfo> BucketUsages,
    IReadOnlyList<ConsoleHourlyMetric> HourlyMetrics);
