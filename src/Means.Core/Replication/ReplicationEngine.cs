namespace Means.Core;

/// <summary>
/// Core execution engine for cross-bucket (local) and cross-cluster (remote) object replication
/// with loop prevention and exponential backoff retries.
/// </summary>
public sealed class ReplicationEngine
{
    private readonly IObjectStore _objectStore;
    private readonly IReplicationStore _replicationStore;
    private readonly IObjectReplicationClient _replicationClient;
    private readonly Action<ReplicationTaskRecord, int, int, DateTimeOffset?, Exception>? _onFailure;

    public ReplicationEngine(
        IObjectStore objectStore,
        IReplicationStore replicationStore,
        IObjectReplicationClient replicationClient,
        Action<ReplicationTaskRecord, int, int, DateTimeOffset?, Exception>? onFailure = null)
    {
        _objectStore = objectStore ?? throw new ArgumentNullException(nameof(objectStore));
        _replicationStore = replicationStore ?? throw new ArgumentNullException(nameof(replicationStore));
        _replicationClient = replicationClient ?? throw new ArgumentNullException(nameof(replicationClient));
        _onFailure = onFailure;
    }

    public async Task<ReplicationWorkerResult> ProcessPendingTasksAsync(
        int maxItems,
        int baseRetryDelaySeconds = 5,
        DateTimeOffset? nowUtc = null,
        CancellationToken cancellationToken = default)
    {
        var now = (nowUtc ?? DateTimeOffset.UtcNow).ToUniversalTime();
        var limit = Math.Clamp(maxItems, 1, 10_000);
        var dueTasks = await _replicationStore.ListDueReplicationTasksAsync(now, limit, cancellationToken);
        if (dueTasks.Count == 0)
        {
            return new ReplicationWorkerResult(0, 0, 0, 0);
        }

        var processed = 0;
        var replicated = 0;
        var failed = 0;
        var retried = 0;

        foreach (var task in dueTasks)
        {
            cancellationToken.ThrowIfCancellationRequested();
            processed++;

            var sourceStatus = await _replicationStore.GetObjectReplicationStatusAsync(
                task.SourceBucket,
                task.Key,
                task.VersionId,
                cancellationToken);
            if (string.Equals(sourceStatus?.Status, ObjectReplicationStatuses.Replica, StringComparison.OrdinalIgnoreCase))
            {
                var skipped = task with
                {
                    Status = ReplicationTaskStatuses.Completed,
                    UpdatedAt = now,
                    NextAttemptAt = null,
                    LastError = null
                };
                await _replicationStore.SaveReplicationTaskAsync(skipped, cancellationToken);
                replicated++;
                continue;
            }

            try
            {
                var destination = await ResolveDestinationAsync(task, cancellationToken);
                await ExecuteTaskAsync(task, destination, cancellationToken);

                var completed = task with
                {
                    Status = ReplicationTaskStatuses.Completed,
                    AttemptCount = task.AttemptCount + 1,
                    UpdatedAt = now,
                    NextAttemptAt = null,
                    LastError = null
                };
                await _replicationStore.SaveReplicationTaskAsync(completed, cancellationToken);
                await UpdateAggregateObjectStatusAsync(task.SourceBucket, task.Key, task.VersionId, now, cancellationToken);
                replicated++;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                var attemptCount = task.AttemptCount + 1;
                var maxAttempts = Math.Max(1, task.MaxAttempts);
                var exhausted = attemptCount >= maxAttempts;
                var error = TruncateError(ex.Message);
                var nextAttemptAt = exhausted
                    ? (DateTimeOffset?)null
                    : now.Add(IReplicationStore.ComputeRetryDelay(attemptCount, baseRetryDelaySeconds));

                var updated = task with
                {
                    Status = exhausted ? ReplicationTaskStatuses.Failed : ReplicationTaskStatuses.Pending,
                    AttemptCount = attemptCount,
                    UpdatedAt = now,
                    NextAttemptAt = nextAttemptAt,
                    LastError = error
                };
                await _replicationStore.SaveReplicationTaskAsync(updated, cancellationToken);
                await _replicationStore.SetObjectReplicationStatusAsync(
                    task.SourceBucket,
                    task.Key,
                    task.VersionId,
                    new ObjectReplicationStatus(ObjectReplicationStatuses.Failed, now, error),
                    cancellationToken);

                if (exhausted)
                {
                    failed++;
                }
                else
                {
                    retried++;
                }

                _onFailure?.Invoke(updated, attemptCount, maxAttempts, nextAttemptAt, ex);
            }
        }

        return new ReplicationWorkerResult(processed, replicated, failed, retried);
    }

    private async Task<ReplicationDestination> ResolveDestinationAsync(
        ReplicationTaskRecord task,
        CancellationToken cancellationToken)
    {
        BucketReplicationConfiguration? config = null;
        try
        {
            config = await _replicationStore.GetBucketReplicationAsync(task.SourceBucket, cancellationToken);
        }
        catch (MeansException ex) when (ex.Code == MeansErrorCodes.NoSuchBucket)
        {
        }

        if (config?[task.RuleId] is { } rule)
        {
            return rule.Destination;
        }

        return new ReplicationDestination(
            task.DestinationBucket,
            Endpoint: task.DestinationEndpoint);
    }

    private async Task ExecuteTaskAsync(
        ReplicationTaskRecord task,
        ReplicationDestination destination,
        CancellationToken cancellationToken)
    {
        var target = destination.ToTarget();
        if (task.IsDeleteMarker)
        {
            await (target switch
            {
                RemoteReplicationTarget remote => _replicationClient.ReplicateDeleteMarkerAsync(remote.Destination, task.Key, cancellationToken),
                LocalReplicationTarget local => DeleteLocalReplicaAsync(local.BucketName, task.Key, cancellationToken),
                null => throw new MeansException(MeansErrorCodes.InvalidArgument, "Replication destination is missing.", 400)
            });
            return;
        }

        await using var source = await _objectStore.GetObjectAsync(task.SourceBucket, task.Key, task.VersionId, cancellationToken);
        var tags = await _objectStore.GetObjectTaggingAsync(task.SourceBucket, task.Key, task.VersionId, cancellationToken);

        await (target switch
        {
            RemoteReplicationTarget remote => _replicationClient.ReplicateObjectAsync(
                remote.Destination,
                new RemoteReplicationObject(
                    task.Key,
                    source.Info.ContentType,
                    source.Info.ContentLength,
                    source.Content,
                    source.Info.Metadata,
                    tags.Tags,
                    source.Info.CacheControl,
                    source.Info.ContentDisposition),
                cancellationToken),
            LocalReplicationTarget local => _objectStore.PutObjectAsync(
                new PutObjectRequest(
                    local.BucketName,
                    task.Key,
                    source.Content,
                    source.Info.ContentType,
                    source.Info.Metadata,
                    source.Info.CacheControl,
                    source.Info.ContentDisposition,
                    Tags: tags.Tags,
                    IsReplica: true),
                cancellationToken),
            null => throw new MeansException(MeansErrorCodes.InvalidArgument, "Replication destination is missing.", 400)
        });
    }

    private async Task DeleteLocalReplicaAsync(string destBucket, string key, CancellationToken cancellationToken)
    {
        if (await _objectStore.GetBucketAsync(destBucket, cancellationToken) is null)
        {
            throw new MeansException(MeansErrorCodes.NoSuchBucket, $"Destination bucket '{destBucket}' does not exist.", 404);
        }

        await _replicationStore.DeleteReplicaObjectAsync(destBucket, key, versionId: null, cancellationToken);
    }

    private async Task UpdateAggregateObjectStatusAsync(
        string sourceBucket,
        string key,
        string? versionId,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var normalizedVersion = string.IsNullOrWhiteSpace(versionId) ? null : versionId;
        var allTasks = await _replicationStore.ListReplicationTasksAsync(status: null, limit: 100_000, cancellationToken);
        var related = allTasks
            .Where(item =>
                string.Equals(item.SourceBucket, sourceBucket, StringComparison.Ordinal)
                && string.Equals(item.Key, key, StringComparison.Ordinal)
                && string.Equals(string.IsNullOrWhiteSpace(item.VersionId) ? null : item.VersionId, normalizedVersion, StringComparison.Ordinal))
            .ToArray();

        if (related.Length == 0)
        {
            await _replicationStore.SetObjectReplicationStatusAsync(
                sourceBucket,
                key,
                versionId,
                new ObjectReplicationStatus(ObjectReplicationStatuses.Completed, now, null),
                cancellationToken);
            return;
        }

        var failedTask = related.FirstOrDefault(item =>
            string.Equals(item.Status, ReplicationTaskStatuses.Failed, StringComparison.OrdinalIgnoreCase)
            || !string.IsNullOrWhiteSpace(item.LastError));
        if (failedTask is not null)
        {
            await _replicationStore.SetObjectReplicationStatusAsync(
                sourceBucket,
                key,
                versionId,
                new ObjectReplicationStatus(ObjectReplicationStatuses.Failed, now, failedTask.LastError),
                cancellationToken);
            return;
        }

        if (related.Any(item => string.Equals(item.Status, ReplicationTaskStatuses.Pending, StringComparison.OrdinalIgnoreCase)))
        {
            await _replicationStore.SetObjectReplicationStatusAsync(
                sourceBucket,
                key,
                versionId,
                new ObjectReplicationStatus(ObjectReplicationStatuses.Pending, now, null),
                cancellationToken);
            return;
        }

        await _replicationStore.SetObjectReplicationStatusAsync(
            sourceBucket,
            key,
            versionId,
            new ObjectReplicationStatus(ObjectReplicationStatuses.Completed, now, null),
            cancellationToken);
    }

    private static string TruncateError(string? message)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return "Replication failed.";
        }

        var trimmed = message.Trim();
        return trimmed.Length <= 512 ? trimmed : trimmed[..512];
    }
}
