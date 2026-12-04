namespace Means.Core;

/// <summary>
/// Durable metadata store for bucket replication configurations, queued replication tasks,
/// and per-object-version replication status.
/// </summary>
public interface IReplicationStore
{
    private const double MaxRetryDelaySeconds = 3600.0;

    /// <summary>
    /// Computes bounded exponential backoff delay for a failed replication attempt.
    /// </summary>
    public static TimeSpan ComputeRetryDelay(int attemptCount, int baseRetryDelaySeconds)
    {
        var baseSeconds = Math.Max(1, baseRetryDelaySeconds);
        var exponent = Math.Clamp(attemptCount - 1, 0, 16);
        var delaySeconds = Math.Min(MaxRetryDelaySeconds, baseSeconds * Math.Pow(2, exponent));
        return TimeSpan.FromSeconds(delaySeconds);
    }

    /// <summary>
    /// Evaluates enabled replication rules in ascending Priority order (lower integer = higher precedence).
    /// When multiple matching rules target the exact same destination (bucket + endpoint), the highest-priority
    /// rule wins; rules targeting distinct destinations all match.
    /// </summary>
    public static IReadOnlyList<BucketReplicationRule> MatchRules(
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
        List<BucketReplicationRule> matched = [with(capacity: configuration.Rules.Count)];
        HashSet<string> seenDestinations = [with(capacity: configuration.Rules.Count, comparer: StringComparer.OrdinalIgnoreCase)];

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

        Dictionary<string, string> lookup = [with(capacity: tags.Count, comparer: StringComparer.OrdinalIgnoreCase)];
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

    Task<BucketReplicationConfiguration?> GetBucketReplicationAsync(string bucketName, CancellationToken cancellationToken);

    Task PutBucketReplicationAsync(string bucketName, BucketReplicationConfiguration configuration, CancellationToken cancellationToken);

    Task DeleteBucketReplicationAsync(string bucketName, CancellationToken cancellationToken);

    Task<ReplicationTaskRecord> EnqueueReplicationTaskAsync(ReplicationTaskRecord task, CancellationToken cancellationToken);

    Task<ReplicationTaskRecord?> GetReplicationTaskAsync(string taskId, CancellationToken cancellationToken);

    Task<IReadOnlyList<ReplicationTaskRecord>> ListReplicationTasksAsync(
        string? status = null,
        int limit = 1000,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<ReplicationTaskRecord>> ListDueReplicationTasksAsync(
        DateTimeOffset nowUtc,
        int limit,
        CancellationToken cancellationToken);

    Task SaveReplicationTaskAsync(ReplicationTaskRecord task, CancellationToken cancellationToken);

    Task<ReplicationTaskRecord> RetryReplicationTaskAsync(string taskId, CancellationToken cancellationToken);

    Task<ReplicationSummary> GetReplicationSummaryAsync(
        string? status = null,
        int limit = 1000,
        CancellationToken cancellationToken = default);

    Task<ObjectReplicationStatus?> GetObjectReplicationStatusAsync(
        string bucketName,
        string key,
        string? versionId,
        CancellationToken cancellationToken);

    Task SetObjectReplicationStatusAsync(
        string bucketName,
        string key,
        string? versionId,
        ObjectReplicationStatus status,
        CancellationToken cancellationToken);

    Task<DeleteObjectResult> DeleteReplicaObjectAsync(
        string bucketName,
        string key,
        string? versionId,
        CancellationToken cancellationToken);
}
