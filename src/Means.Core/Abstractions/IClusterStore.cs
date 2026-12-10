namespace Means.Core;

/// <summary>
/// Cluster metadata boundary used by distributed storage control-plane features.
/// XlFs implements this first so higher layers can move from local topology to real
/// multi-node placement without changing API shape.
/// </summary>
public interface IClusterStore
{
    Task RegisterNodeAsync(ClusterNodeRegistration registration, CancellationToken cancellationToken);

    Task HeartbeatNodeAsync(ClusterNodeHeartbeat heartbeat, CancellationToken cancellationToken);

    Task<ClusterTopology> GetClusterTopologyAsync(DateTimeOffset offlineBeforeUtc, CancellationToken cancellationToken);

    Task SetPoolStateAsync(string poolId, string state, PoolDrainProgress? drainProgress, CancellationToken cancellationToken)
        => Task.CompletedTask;

    Task<string> GetPoolStateAsync(string poolId, CancellationToken cancellationToken)
        => Task.FromResult(StoragePoolStates.Active);

    Task<PoolDrainProgress?> GetPoolDrainProgressAsync(string poolId, CancellationToken cancellationToken)
        => Task.FromResult<PoolDrainProgress?>(null);
}
