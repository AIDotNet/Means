namespace Means.Core;

public static class ReplicationRuleStatuses
{
    public const string Enabled = "Enabled";
    public const string Disabled = "Disabled";
}

public static class ReplicationTaskStatuses
{
    public const string Pending = "PENDING";
    public const string Completed = "COMPLETED";
    public const string Failed = "FAILED";
}

public static class ObjectReplicationStatuses
{
    public const string Pending = "PENDING";
    public const string Completed = "COMPLETED";
    public const string Failed = "FAILED";
    public const string Replica = "REPLICA";
}

public sealed record BucketReplicationConfiguration(
    string Role,
    IReadOnlyList<BucketReplicationRule> Rules);

public sealed record BucketReplicationRule(
    string Id,
    int Priority,
    string Status,
    string Prefix,
    IReadOnlyDictionary<string, string>? Tags,
    string DeleteMarkerReplicationStatus,
    ReplicationDestination Destination);

/// <summary>
/// Same-cluster local bucket replication target.
/// </summary>
public readonly record struct LocalReplicationTarget(string BucketName, string? StorageClass);

/// <summary>
/// Cross-cluster remote replication target.
/// </summary>
public readonly record struct RemoteReplicationTarget(string BucketName, ReplicationDestination Destination);

/// <summary>
/// C# 15 union discriminating local cross-bucket replication from remote cross-cluster replication.
/// </summary>
public union ReplicationTarget(LocalReplicationTarget, RemoteReplicationTarget);

public sealed record ReplicationDestination(
    string Bucket,
    string? StorageClass = null,
    string? Endpoint = null,
    string? Region = null,
    string? AccessKey = null,
    string? SecretKey = null)
{
    private const string S3BucketArnPrefix = "arn:aws:s3:::";

    public string ResolveBucketName()
    {
        return NormalizeBucketName(Bucket);
    }

    public ReplicationTarget ToTarget()
    {
        var bucketName = ResolveBucketName();
        if (string.IsNullOrWhiteSpace(bucketName))
        {
            throw new MeansException(MeansErrorCodes.InvalidArgument, "Replication destination bucket is empty.", 400);
        }

        return string.IsNullOrWhiteSpace(Endpoint)
            ? new LocalReplicationTarget(bucketName, StorageClass)
            : new RemoteReplicationTarget(bucketName, this);
    }

    public static string NormalizeBucketName(string? bucket)
    {
        var trimmed = (bucket ?? string.Empty).Trim();
        return trimmed.StartsWith(S3BucketArnPrefix, StringComparison.OrdinalIgnoreCase)
            ? trimmed[S3BucketArnPrefix.Length..].Trim()
            : trimmed;
    }
}

public sealed record ReplicationTaskRecord(
    string TaskId,
    string SourceBucket,
    string Key,
    string? VersionId,
    string RuleId,
    string DestinationBucket,
    string? DestinationEndpoint,
    bool IsDeleteMarker,
    string Status,
    int AttemptCount,
    int MaxAttempts,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    DateTimeOffset? NextAttemptAt,
    string? LastError);

public sealed record ObjectReplicationStatus(
    string Status,
    DateTimeOffset UpdatedAt,
    string? LastError = null);

public sealed record ReplicationSummary(
    int PendingCount,
    int CompletedCount,
    int FailedCount,
    IReadOnlyList<ReplicationTaskRecord> Tasks);

public sealed record ReplicationWorkerResult(
    int ProcessedCount,
    int ReplicatedCount,
    int FailedCount,
    int RetriedCount);
