using Means.Core;

namespace Means.Infrastructure.XlFs;

public sealed partial class XlFsStore
{
    public async Task<BucketReplicationConfiguration?> GetBucketReplicationAsync(
        string bucketName,
        CancellationToken cancellationToken)
    {
        await EnsureBucketAsync(bucketName, cancellationToken);
        return await Db.GetJsonAsync<BucketReplicationConfiguration>(Keys.BucketReplication(bucketName), cancellationToken);
    }

    public async Task PutBucketReplicationAsync(
        string bucketName,
        BucketReplicationConfiguration configuration,
        CancellationToken cancellationToken)
    {
        await EnsureBucketAsync(bucketName, cancellationToken);
        var versioningStatus = await GetBucketVersioningStatusAsync(bucketName, cancellationToken);
        if (!string.Equals(versioningStatus, BucketVersioningStatuses.Enabled, StringComparison.Ordinal))
        {
            throw new MeansException(
                MeansErrorCodes.InvalidRequest,
                "Versioning must be enabled on the bucket to apply a replication configuration.",
                400);
        }

        var normalized = ValidateAndNormalizeReplicationConfiguration(bucketName, configuration);
        await Db.PutJsonAsync(Keys.BucketReplication(bucketName), normalized, cancellationToken);
    }

    public async Task DeleteBucketReplicationAsync(string bucketName, CancellationToken cancellationToken)
    {
        await EnsureBucketAsync(bucketName, cancellationToken);
        await Db.PutBatchAsync([new LogDbMutation(Keys.BucketReplication(bucketName), null, true)], cancellationToken);
    }

    public async Task<ReplicationTaskRecord> EnqueueReplicationTaskAsync(
        ReplicationTaskRecord task,
        CancellationToken cancellationToken)
    {
        await EnsureInitializedAsync(cancellationToken);
        var now = DateTimeOffset.UtcNow;
        var saved = task with
        {
            TaskId = string.IsNullOrWhiteSpace(task.TaskId) ? Guid.NewGuid().ToString("N") : task.TaskId.Trim(),
            DestinationBucket = ReplicationDestination.NormalizeBucketName(task.DestinationBucket),
            Status = NormalizeReplicationTaskStatus(task.Status),
            MaxAttempts = Math.Max(1, task.MaxAttempts),
            CreatedAt = task.CreatedAt == default ? now : task.CreatedAt.ToUniversalTime(),
            UpdatedAt = task.UpdatedAt == default ? now : task.UpdatedAt.ToUniversalTime()
        };
        await Db.PutJsonAsync(Keys.ReplicationTask(saved.TaskId), saved, cancellationToken);
        return saved;
    }

    public async Task<ReplicationTaskRecord?> GetReplicationTaskAsync(
        string taskId,
        CancellationToken cancellationToken)
    {
        await EnsureInitializedAsync(cancellationToken);
        if (string.IsNullOrWhiteSpace(taskId))
        {
            return null;
        }

        return await Db.GetJsonAsync<ReplicationTaskRecord>(Keys.ReplicationTask(taskId.Trim()), cancellationToken);
    }

    public async Task<IReadOnlyList<ReplicationTaskRecord>> ListReplicationTasksAsync(
        string? status = null,
        int limit = 1000,
        CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken);
        var rows = await Db.ScanAllPrefixAsync(Keys.ReplicationTaskPrefix, cancellationToken);
        var normalizedStatus = string.IsNullOrWhiteSpace(status) ? null : status.Trim();
        return rows.Select(row => Deserialize<ReplicationTaskRecord>(row.Value))
            .Where(task => normalizedStatus is null || string.Equals(task.Status, normalizedStatus, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(task => task.UpdatedAt)
            .ThenByDescending(task => task.CreatedAt)
            .ThenBy(task => task.TaskId, StringComparer.Ordinal)
            .Take(Math.Clamp(limit, 1, 100_000))
            .ToArray();
    }

    public async Task<IReadOnlyList<ReplicationTaskRecord>> ListDueReplicationTasksAsync(
        DateTimeOffset nowUtc,
        int limit,
        CancellationToken cancellationToken)
    {
        await EnsureInitializedAsync(cancellationToken);
        var rows = await Db.ScanAllPrefixAsync(Keys.ReplicationTaskPrefix, cancellationToken);
        var cutoff = nowUtc.ToUniversalTime();
        return rows.Select(row => Deserialize<ReplicationTaskRecord>(row.Value))
            .Where(task =>
                string.Equals(task.Status, ReplicationTaskStatuses.Pending, StringComparison.OrdinalIgnoreCase)
                && (task.NextAttemptAt is null || task.NextAttemptAt.Value <= cutoff))
            .OrderBy(task => task.CreatedAt)
            .ThenBy(task => task.TaskId, StringComparer.Ordinal)
            .Take(Math.Clamp(limit, 1, 100_000))
            .ToArray();
    }

    public async Task SaveReplicationTaskAsync(
        ReplicationTaskRecord task,
        CancellationToken cancellationToken)
    {
        await EnsureInitializedAsync(cancellationToken);
        await Db.PutJsonAsync(Keys.ReplicationTask(task.TaskId), task, cancellationToken);
    }

    public async Task<ReplicationTaskRecord> RetryReplicationTaskAsync(
        string taskId,
        CancellationToken cancellationToken)
    {
        await EnsureInitializedAsync(cancellationToken);
        var normalizedTaskId = (taskId ?? string.Empty).Trim();
        var existing = await Db.GetJsonAsync<ReplicationTaskRecord>(Keys.ReplicationTask(normalizedTaskId), cancellationToken)
            ?? throw new MeansException(MeansErrorCodes.InvalidArgument, "Replication task does not exist.", 404);
        if (string.Equals(existing.Status, ReplicationTaskStatuses.Completed, StringComparison.OrdinalIgnoreCase))
        {
            throw new MeansException(MeansErrorCodes.InvalidRequest, "Completed replication tasks cannot be retried.", 409);
        }

        var now = DateTimeOffset.UtcNow;
        var updated = existing with
        {
            Status = ReplicationTaskStatuses.Pending,
            AttemptCount = 0,
            UpdatedAt = now,
            NextAttemptAt = now,
            LastError = null
        };
        var statusRecord = new ObjectReplicationStatus(ObjectReplicationStatuses.Pending, now, null);
        await Db.PutBatchAsync(
        [
            new LogDbMutation(Keys.ReplicationTask(updated.TaskId), Serialize(updated), false),
            new LogDbMutation(Keys.ReplicationStatus(updated.SourceBucket, updated.Key, updated.VersionId), Serialize(statusRecord), false)
        ], cancellationToken);
        return updated;
    }

    public async Task<ReplicationSummary> GetReplicationSummaryAsync(
        string? status = null,
        int limit = 1000,
        CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken);
        var rows = await Db.ScanAllPrefixAsync(Keys.ReplicationTaskPrefix, cancellationToken);
        var all = rows.Select(row => Deserialize<ReplicationTaskRecord>(row.Value)).ToArray();
        var pending = 0;
        var completed = 0;
        var failed = 0;
        foreach (var task in all)
        {
            if (string.Equals(task.Status, ReplicationTaskStatuses.Pending, StringComparison.OrdinalIgnoreCase))
            {
                pending++;
            }
            else if (string.Equals(task.Status, ReplicationTaskStatuses.Completed, StringComparison.OrdinalIgnoreCase))
            {
                completed++;
            }
            else if (string.Equals(task.Status, ReplicationTaskStatuses.Failed, StringComparison.OrdinalIgnoreCase))
            {
                failed++;
            }
        }

        var normalizedStatus = string.IsNullOrWhiteSpace(status) ? null : status.Trim();
        var visible = all
            .Where(task => normalizedStatus is null || string.Equals(task.Status, normalizedStatus, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(task => task.UpdatedAt)
            .ThenByDescending(task => task.CreatedAt)
            .ThenBy(task => task.TaskId, StringComparer.Ordinal)
            .Take(Math.Clamp(limit, 1, 10_000))
            .ToArray();

        return new ReplicationSummary(pending, completed, failed, visible);
    }

    public async Task<ObjectReplicationStatus?> GetObjectReplicationStatusAsync(
        string bucketName,
        string key,
        string? versionId,
        CancellationToken cancellationToken)
    {
        await EnsureInitializedAsync(cancellationToken);
        return await Db.GetJsonAsync<ObjectReplicationStatus>(
            Keys.ReplicationStatus(bucketName, key, versionId),
            cancellationToken);
    }

    public async Task SetObjectReplicationStatusAsync(
        string bucketName,
        string key,
        string? versionId,
        ObjectReplicationStatus status,
        CancellationToken cancellationToken)
    {
        await EnsureInitializedAsync(cancellationToken);
        await Db.PutJsonAsync(Keys.ReplicationStatus(bucketName, key, versionId), status, cancellationToken);
    }

    public Task<DeleteObjectResult> DeleteReplicaObjectAsync(
        string bucketName,
        string key,
        string? versionId,
        CancellationToken cancellationToken)
    {
        return DeleteObjectInternalAsync(bucketName, key, versionId, isReplica: true, cancellationToken);
    }

    private async Task<string?> EnqueueMatchingReplicationTasksAsync(
        string bucketName,
        string key,
        string? versionId,
        IReadOnlyDictionary<string, string>? tags,
        bool isDeleteMarker,
        DateTimeOffset now,
        bool deduplicateExistingRuleTasks,
        CancellationToken cancellationToken)
    {
        var existingStatus = await Db.GetJsonAsync<ObjectReplicationStatus>(
            Keys.ReplicationStatus(bucketName, key, versionId),
            cancellationToken);
        if (string.Equals(existingStatus?.Status, ObjectReplicationStatuses.Replica, StringComparison.OrdinalIgnoreCase))
        {
            return ObjectReplicationStatuses.Replica;
        }

        var config = await Db.GetJsonAsync<BucketReplicationConfiguration>(Keys.BucketReplication(bucketName), cancellationToken);
        if (config is null || config.Rules.Count == 0)
        {
            return existingStatus?.Status;
        }

        var matchedRules = ReplicationRuleMatcher.Match(config, key, tags, isDeleteMarker);
        if (matchedRules.Count == 0)
        {
            return existingStatus?.Status;
        }

        HashSet<string>? existingRuleIds = null;
        if (deduplicateExistingRuleTasks)
        {
            var normalizedVersion = string.IsNullOrWhiteSpace(versionId) ? null : versionId;
            var allTasks = await Db.ScanAllPrefixAsync(Keys.ReplicationTaskPrefix, cancellationToken);
            existingRuleIds = allTasks
                .Select(row => Deserialize<ReplicationTaskRecord>(row.Value))
                .Where(task =>
                    string.Equals(task.SourceBucket, bucketName, StringComparison.Ordinal)
                    && string.Equals(task.Key, key, StringComparison.Ordinal)
                    && string.Equals(string.IsNullOrWhiteSpace(task.VersionId) ? null : task.VersionId, normalizedVersion, StringComparison.Ordinal))
                .Select(task => task.RuleId)
                .ToHashSet(StringComparer.Ordinal);
        }

        var mutations = new List<LogDbMutation>();
        var enqueuedCount = 0;
        var maxAttempts = MaxReplicationAttempts;
        foreach (var rule in matchedRules)
        {
            if (existingRuleIds is not null && existingRuleIds.Contains(rule.Id))
            {
                continue;
            }

            var destinationBucket = rule.Destination.ResolveBucketName();
            var destinationEndpoint = string.IsNullOrWhiteSpace(rule.Destination.Endpoint)
                ? null
                : rule.Destination.Endpoint.Trim();
            var taskId = Guid.NewGuid().ToString("N");
            var task = new ReplicationTaskRecord(
                taskId,
                bucketName,
                key,
                string.IsNullOrWhiteSpace(versionId) ? null : versionId,
                rule.Id,
                destinationBucket,
                destinationEndpoint,
                isDeleteMarker,
                ReplicationTaskStatuses.Pending,
                AttemptCount: 0,
                MaxAttempts: maxAttempts,
                CreatedAt: now,
                UpdatedAt: now,
                NextAttemptAt: now,
                LastError: null);
            mutations.Add(new LogDbMutation(Keys.ReplicationTask(taskId), Serialize(task), false));
            enqueuedCount++;
        }

        if (enqueuedCount == 0)
        {
            return existingStatus?.Status;
        }

        var statusRecord = new ObjectReplicationStatus(ObjectReplicationStatuses.Pending, now, null);
        mutations.Add(new LogDbMutation(Keys.ReplicationStatus(bucketName, key, versionId), Serialize(statusRecord), false));
        await Db.PutBatchAsync(mutations, cancellationToken);
        return ObjectReplicationStatuses.Pending;
    }

    private async Task RecordReplicaStatusAsync(
        string bucketName,
        string key,
        string? versionId,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var status = new ObjectReplicationStatus(ObjectReplicationStatuses.Replica, now, null);
        await Db.PutJsonAsync(Keys.ReplicationStatus(bucketName, key, versionId), status, cancellationToken);
    }

    private static BucketReplicationConfiguration ValidateAndNormalizeReplicationConfiguration(
        string sourceBucket,
        BucketReplicationConfiguration configuration)
    {
        if (configuration.Rules is null || configuration.Rules.Count == 0)
        {
            throw new MeansException(MeansErrorCodes.MalformedXML, "Replication configuration requires at least one rule.", 400);
        }

        var normalizedRules = new List<BucketReplicationRule>(configuration.Rules.Count);
        var seenRuleIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var rule in configuration.Rules)
        {
            var id = string.IsNullOrWhiteSpace(rule.Id) ? Guid.NewGuid().ToString("N") : rule.Id.Trim();
            if (!seenRuleIds.Add(id))
            {
                throw new MeansException(MeansErrorCodes.InvalidRequest, $"Duplicate replication rule ID '{id}'.", 400);
            }

            if (rule.Priority < 0)
            {
                throw new MeansException(MeansErrorCodes.InvalidArgument, "Replication rule priority must be non-negative.", 400);
            }

            var status = NormalizeReplicationRuleStatus(rule.Status, required: true);
            var deleteMarkerStatus = NormalizeReplicationRuleStatus(rule.DeleteMarkerReplicationStatus, required: false);
            if (rule.Destination is null)
            {
                throw new MeansException(MeansErrorCodes.MalformedXML, "Replication rule requires a Destination.", 400);
            }

            var destBucketRaw = (rule.Destination.Bucket ?? string.Empty).Trim();
            var destBucketName = ReplicationDestination.NormalizeBucketName(destBucketRaw);
            if (string.IsNullOrWhiteSpace(destBucketName))
            {
                throw new MeansException(MeansErrorCodes.MalformedXML, "Replication Destination requires a Bucket.", 400);
            }

            var endpoint = string.IsNullOrWhiteSpace(rule.Destination.Endpoint)
                ? null
                : rule.Destination.Endpoint.Trim();
            if (endpoint is not null)
            {
                if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var parsedUri)
                    || (parsedUri.Scheme != Uri.UriSchemeHttp && parsedUri.Scheme != Uri.UriSchemeHttps))
                {
                    throw new MeansException(MeansErrorCodes.InvalidArgument, "Replication destination endpoint must be a valid HTTP or HTTPS URL.", 400);
                }
            }
            else if (string.Equals(destBucketName, sourceBucket, StringComparison.Ordinal))
            {
                throw new MeansException(
                    MeansErrorCodes.InvalidRequest,
                    "Destination bucket cannot be the same as the source bucket for local replication.",
                    400);
            }

            Dictionary<string, string>? normalizedTags = null;
            if (rule.Tags is { Count: > 0 })
            {
                normalizedTags = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (var tag in rule.Tags)
                {
                    if (string.IsNullOrWhiteSpace(tag.Key))
                    {
                        throw new MeansException(MeansErrorCodes.InvalidTag, "Replication filter tag key is required.", 400);
                    }

                    normalizedTags[tag.Key] = tag.Value ?? string.Empty;
                }
            }

            normalizedRules.Add(new BucketReplicationRule(
                id,
                rule.Priority,
                status,
                rule.Prefix ?? string.Empty,
                normalizedTags,
                deleteMarkerStatus,
                new ReplicationDestination(
                    destBucketRaw,
                    string.IsNullOrWhiteSpace(rule.Destination.StorageClass) ? null : rule.Destination.StorageClass.Trim(),
                    endpoint,
                    string.IsNullOrWhiteSpace(rule.Destination.Region) ? null : rule.Destination.Region.Trim(),
                    string.IsNullOrWhiteSpace(rule.Destination.AccessKey) ? null : rule.Destination.AccessKey.Trim(),
                    string.IsNullOrWhiteSpace(rule.Destination.SecretKey) ? null : rule.Destination.SecretKey)));
        }

        return new BucketReplicationConfiguration((configuration.Role ?? string.Empty).Trim(), normalizedRules);
    }

    private static string NormalizeReplicationRuleStatus(string? status, bool required)
    {
        if (string.IsNullOrWhiteSpace(status))
        {
            if (required)
            {
                throw new MeansException(MeansErrorCodes.MalformedXML, "Replication rule Status is required.", 400);
            }

            return ReplicationRuleStatuses.Disabled;
        }

        if (string.Equals(status.Trim(), ReplicationRuleStatuses.Enabled, StringComparison.OrdinalIgnoreCase))
        {
            return ReplicationRuleStatuses.Enabled;
        }

        if (string.Equals(status.Trim(), ReplicationRuleStatuses.Disabled, StringComparison.OrdinalIgnoreCase))
        {
            return ReplicationRuleStatuses.Disabled;
        }

        throw new MeansException(MeansErrorCodes.MalformedXML, $"Invalid replication status '{status}'. Expected Enabled or Disabled.", 400);
    }

    private static string NormalizeReplicationTaskStatus(string? status)
    {
        if (string.Equals(status, ReplicationTaskStatuses.Completed, StringComparison.OrdinalIgnoreCase))
        {
            return ReplicationTaskStatuses.Completed;
        }

        if (string.Equals(status, ReplicationTaskStatuses.Failed, StringComparison.OrdinalIgnoreCase))
        {
            return ReplicationTaskStatuses.Failed;
        }

        return ReplicationTaskStatuses.Pending;
    }
}
