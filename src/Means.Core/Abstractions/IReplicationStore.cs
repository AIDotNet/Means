namespace Means.Core;

/// <summary>
/// Durable metadata store for bucket replication configurations, queued replication tasks,
/// and per-object-version replication status.
/// </summary>
public interface IReplicationStore
{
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
