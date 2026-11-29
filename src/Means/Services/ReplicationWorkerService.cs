using Means.Core;
using Means.Infrastructure.XlFs;
using Microsoft.Extensions.Options;

namespace Means.Services;

/// <summary>
/// Host service wrapper around <see cref="ReplicationEngine"/> configured from <see cref="XlFsOptions"/>.
/// </summary>
public sealed class ReplicationWorkerService
{
    private readonly ReplicationEngine _engine;
    private readonly IOptions<XlFsOptions> _storageOptions;
    private readonly ILogger<ReplicationWorkerService> _logger;

    public ReplicationWorkerService(
        IObjectStore objectStore,
        IReplicationStore replicationStore,
        IObjectReplicationClient replicationClient,
        IOptions<XlFsOptions> storageOptions,
        ILogger<ReplicationWorkerService> logger)
    {
        _storageOptions = storageOptions;
        _logger = logger;
        _engine = new ReplicationEngine(
            objectStore,
            replicationStore,
            replicationClient,
            LogReplicationFailure);
    }

    public Task<ReplicationWorkerResult> ProcessPendingTasksAsync(
        int? maxItems = null,
        DateTimeOffset? nowUtc = null,
        CancellationToken cancellationToken = default)
    {
        var options = _storageOptions.Value;
        return _engine.ProcessPendingTasksAsync(
            maxItems ?? options.ReplicationBatchSize,
            options.ReplicationBaseRetryDelaySeconds,
            nowUtc,
            cancellationToken);
    }

    public static TimeSpan ComputeRetryDelay(int attemptCount, int baseRetryDelaySeconds)
    {
        return ReplicationEngine.ComputeRetryDelay(attemptCount, baseRetryDelaySeconds);
    }

    private void LogReplicationFailure(
        ReplicationTaskRecord task,
        int attemptCount,
        int maxAttempts,
        DateTimeOffset? nextAttemptAt,
        Exception ex)
    {
        if (nextAttemptAt is null)
        {
            _logger.LogWarning(
                ex,
                "Replication task {TaskId} for {SourceBucket}/{Key} exhausted {AttemptCount}/{MaxAttempts} attempts.",
                task.TaskId,
                task.SourceBucket,
                task.Key,
                attemptCount,
                maxAttempts);
            return;
        }

        _logger.LogWarning(
            ex,
            "Replication task {TaskId} for {SourceBucket}/{Key} failed attempt {AttemptCount}/{MaxAttempts}; retrying at {NextAttemptAt}.",
            task.TaskId,
            task.SourceBucket,
            task.Key,
            attemptCount,
            maxAttempts,
            nextAttemptAt);
    }
}
