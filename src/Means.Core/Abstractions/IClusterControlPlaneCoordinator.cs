namespace Means.Core;

/// <summary>
/// Intercepts control-plane mutations in multi-pool mode so all cluster nodes share
/// a single ordered revision stream for buckets, IAM, policies, quotas, settings, and pool states.
/// </summary>
public interface IClusterControlPlaneCoordinator
{
    bool IsMultiPoolEnabled { get; }

    bool IsSystemLeader { get; }

    string SelfNodeId { get; }

    string SelfPoolId { get; }

    string SystemPoolId { get; }

    HlcTimestamp NextClock();

    HlcTimestamp ObserveClock(string? remoteHeader);

    Task<bool> HandleControlPlaneMutationsAsync(
        IReadOnlyList<ClusterControlMutationEntry> entries,
        CancellationToken cancellationToken);

    Task<ClusterControlMutateResponse> AcceptFollowerMutationAsync(
        ClusterControlMutateRequest request,
        CancellationToken cancellationToken);

    Task ApplyReplicatedBatchAsync(
        ClusterControlMutationBatch batch,
        CancellationToken cancellationToken);

    Task<ClusterControlSyncResponse> ExportSyncAsync(
        long sinceRevision,
        CancellationToken cancellationToken);

    Task<bool> SyncFromLeaderAsync(CancellationToken cancellationToken);
}
