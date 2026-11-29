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

public static class ReplicationRuleMatcher
{
    /// <summary>
    /// Evaluates enabled replication rules in ascending Priority order (lower integer = higher precedence).
    /// When multiple matching rules target the exact same destination (bucket + endpoint), the highest-priority
    /// rule wins; rules targeting distinct destinations all match.
    /// </summary>
    public static IReadOnlyList<BucketReplicationRule> Match(
        BucketReplicationConfiguration configuration,
        string key,
        IReadOnlyDictionary<string, string>? objectTags,
        bool isDeleteMarker)
    {
        if (configuration.Rules.Count == 0)
        {
            return [];
        }

        var tagLookup = BuildTagLookup(objectTags);
        var matched = new List<BucketReplicationRule>();
        var seenDestinations = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var rule in configuration.Rules
            .OrderBy(rule => rule.Priority)
            .ThenBy(rule => rule.Id, StringComparer.Ordinal))
        {
            if (!string.Equals(rule.Status, ReplicationRuleStatuses.Enabled, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (isDeleteMarker
                && !string.Equals(rule.DeleteMarkerReplicationStatus, ReplicationRuleStatuses.Enabled, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var prefix = rule.Prefix ?? string.Empty;
            if (prefix.Length > 0 && !key.StartsWith(prefix, StringComparison.Ordinal))
            {
                continue;
            }

            if (!TagsMatch(rule.Tags, tagLookup))
            {
                continue;
            }

            var destBucket = rule.Destination.ResolveBucketName();
            if (string.IsNullOrWhiteSpace(destBucket))
            {
                continue;
            }

            var destEndpoint = string.IsNullOrWhiteSpace(rule.Destination.Endpoint)
                ? string.Empty
                : rule.Destination.Endpoint.Trim().TrimEnd('/');
            var destinationKey = destEndpoint + "|" + destBucket;
            if (seenDestinations.Add(destinationKey))
            {
                matched.Add(rule);
            }
        }

        return matched;
    }

    private static Dictionary<string, string>? BuildTagLookup(IReadOnlyDictionary<string, string>? tags)
    {
        if (tags is null || tags.Count == 0)
        {
            return null;
        }

        var lookup = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in tags)
        {
            lookup[item.Key] = item.Value;
        }

        return lookup;
    }

    private static bool TagsMatch(
        IReadOnlyDictionary<string, string>? requiredTags,
        Dictionary<string, string>? objectTags)
    {
        if (requiredTags is null || requiredTags.Count == 0)
        {
            return true;
        }

        if (objectTags is null || objectTags.Count == 0)
        {
            return false;
        }

        foreach (var required in requiredTags)
        {
            if (!objectTags.TryGetValue(required.Key, out var actual)
                || !string.Equals(actual, required.Value, StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }
}
