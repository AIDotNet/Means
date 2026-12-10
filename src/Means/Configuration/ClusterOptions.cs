using Means.Core;

namespace Means.Configuration;

public sealed class ClusterOptions
{
    public string ClusterId { get; set; } = "local";

    public string ClusterName { get; set; } = "Local Means Cluster";

    public string NodeId { get; set; } = "";

    public string NodeEndpoint { get; set; } = "http://localhost";

    public string FaultDomain { get; set; } = "";

    public string PoolId { get; set; } = "pool-1";

    public string PoolName { get; set; } = "Pool 1";

    public string ObjectDiskId { get; set; } = "local-objects";

    public string PlacementSeed { get; set; } = "means-v1";

    public string SystemPoolId { get; set; } = "";

    public string PlacementStrategy { get; set; } = "FreeSpaceWeighted";

    public int HeartbeatIntervalSeconds { get; set; } = 15;

    public int PeerHeartbeatIntervalSeconds { get; set; } = 5;

    public int PeerRequestTimeoutSeconds { get; set; } = 30;

    public int OfflineAfterSeconds { get; set; } = 60;

    public int DiskHealthIntervalSeconds { get; set; } = 30;

    public int ControlSyncRetentionEntries { get; set; } = 10_000;

    public string InternalAuthToken { get; set; } = "";

    public long MaxShardTransferBytes { get; set; } = 5L * 1024 * 1024 * 1024;

    public int ShardRpcMaxConnectionsPerNode { get; set; } = 64;

    public int ShardRpcRequestTimeoutSeconds { get; set; } = 600;

    public int ShardRpcPooledConnectionLifetimeSeconds { get; set; } = 300;

    public ClusterPoolConfig[] Pools { get; set; } = [];

    public bool IsMultiPoolEnabled =>
        Pools.Length > 1
        || Pools.Sum(pool => pool.Nodes.Length) > 1;

    public string ResolveSelfNodeId()
    {
        return string.IsNullOrWhiteSpace(NodeId) ? Environment.MachineName : NodeId.Trim();
    }

    public ClusterPoolConfig? ResolveSelfPool()
    {
        if (Pools.Length == 0)
        {
            return null;
        }

        var selfNodeId = ResolveSelfNodeId();
        var byNode = Pools.FirstOrDefault(pool =>
            pool.Nodes.Any(node => string.Equals(node.NodeId.Trim(), selfNodeId, StringComparison.Ordinal)));
        if (byNode is not null)
        {
            return byNode;
        }

        var normalizedPoolId = string.IsNullOrWhiteSpace(PoolId) ? "pool-1" : PoolId.Trim();
        return Pools.FirstOrDefault(pool =>
            string.Equals(pool.PoolId.Trim(), normalizedPoolId, StringComparison.Ordinal))
            ?? Pools[0];
    }

    public string ResolveSelfPoolId()
    {
        var selfPool = ResolveSelfPool();
        if (selfPool is not null && !string.IsNullOrWhiteSpace(selfPool.PoolId))
        {
            return selfPool.PoolId.Trim();
        }

        return string.IsNullOrWhiteSpace(PoolId) ? "pool-1" : PoolId.Trim();
    }

    public string ResolveSelfPoolName()
    {
        var selfPool = ResolveSelfPool();
        if (selfPool is not null && !string.IsNullOrWhiteSpace(selfPool.Name))
        {
            return selfPool.Name.Trim();
        }

        return string.IsNullOrWhiteSpace(PoolName) ? ResolveSelfPoolId() : PoolName.Trim();
    }

    public string ResolveSelfNodeEndpoint()
    {
        var selfNodeId = ResolveSelfNodeId();
        var configured = Pools
            .SelectMany(pool => pool.Nodes)
            .FirstOrDefault(node => string.Equals(node.NodeId.Trim(), selfNodeId, StringComparison.Ordinal));
        if (configured is not null && !string.IsNullOrWhiteSpace(configured.Endpoint))
        {
            return configured.Endpoint.Trim();
        }

        return string.IsNullOrWhiteSpace(NodeEndpoint) ? "http://localhost" : NodeEndpoint.Trim();
    }

    public string ResolveSystemPoolId()
    {
        if (!string.IsNullOrWhiteSpace(SystemPoolId))
        {
            return SystemPoolId.Trim();
        }

        if (Pools.Length > 0 && !string.IsNullOrWhiteSpace(Pools[0].PoolId))
        {
            return Pools[0].PoolId.Trim();
        }

        return ResolveSelfPoolId();
    }

    public ClusterPeerNodeConfig? ResolveSystemLeader()
    {
        var systemPoolId = ResolveSystemPoolId();
        var systemPool = Pools.FirstOrDefault(pool =>
            string.Equals(pool.PoolId.Trim(), systemPoolId, StringComparison.Ordinal))
            ?? Pools.FirstOrDefault();
        return systemPool?.Nodes
            .Where(node => !string.IsNullOrWhiteSpace(node.NodeId) && !string.IsNullOrWhiteSpace(node.Endpoint))
            .OrderBy(node => node.NodeId.Trim(), StringComparer.Ordinal)
            .FirstOrDefault();
    }

    public bool IsSelfSystemLeader()
    {
        if (!IsMultiPoolEnabled)
        {
            return true;
        }

        var leader = ResolveSystemLeader();
        return leader is null
            || string.Equals(leader.NodeId.Trim(), ResolveSelfNodeId(), StringComparison.Ordinal);
    }

    public IReadOnlyList<(string PoolId, string PoolName, PoolStoragePolicy Policy, ClusterPeerNodeConfig Node)> EnumerateAllConfiguredNodes()
    {
        List<(string PoolId, string PoolName, PoolStoragePolicy Policy, ClusterPeerNodeConfig Node)> result = [];
        foreach (var pool in Pools)
        {
            if (string.IsNullOrWhiteSpace(pool.PoolId))
            {
                continue;
            }

            var poolId = pool.PoolId.Trim();
            var poolName = string.IsNullOrWhiteSpace(pool.Name) ? poolId : pool.Name.Trim();
            var policy = pool.Storage.ToPolicy();
            foreach (var node in pool.Nodes)
            {
                if (string.IsNullOrWhiteSpace(node.NodeId) || string.IsNullOrWhiteSpace(node.Endpoint))
                {
                    continue;
                }

                result.Add((poolId, poolName, policy, node));
            }
        }

        return result;
    }

    public ClusterPoolConfig? FindPool(string poolId)
    {
        return Pools.FirstOrDefault(pool =>
            string.Equals(pool.PoolId.Trim(), poolId.Trim(), StringComparison.Ordinal));
    }
}

public sealed class ClusterPoolConfig
{
    public string PoolId { get; set; } = "";

    public string Name { get; set; } = "";

    public PoolStoragePolicyConfig Storage { get; set; } = new();

    public ClusterPeerNodeConfig[] Nodes { get; set; } = [];
}

public sealed class PoolStoragePolicyConfig
{
    public string Mode { get; set; } = PoolStorageModes.FullCopy;

    public int ReplicaCount { get; set; } = 1;

    public int ErasureDataShards { get; set; } = 1;

    public int ErasureParityShards { get; set; }

    public int WriteQuorum { get; set; } = 1;

    public int ReadQuorum { get; set; } = 1;

    public PoolStoragePolicy ToPolicy()
    {
        var normalizedMode = string.Equals(Mode, PoolStorageModes.ErasureCoding, StringComparison.OrdinalIgnoreCase)
            ? PoolStorageModes.ErasureCoding
            : PoolStorageModes.FullCopy;
        return new PoolStoragePolicy(
            normalizedMode,
            Math.Max(1, ReplicaCount),
            Math.Max(1, ErasureDataShards),
            Math.Max(0, ErasureParityShards),
            Math.Max(1, WriteQuorum),
            Math.Max(1, ReadQuorum));
    }
}

public sealed class ClusterPeerNodeConfig
{
    public string NodeId { get; set; } = "";

    public string Endpoint { get; set; } = "";

    public string FaultDomain { get; set; } = "";
}
