namespace Means.Core;

public static class ClusterNodeStatuses
{
    public const string Online = "Online";
    public const string Offline = "Offline";
}

public static class StorageDiskStatuses
{
    public const string Online = "Online";
    public const string Offline = "Offline";
}

public static class StoragePoolStates
{
    public const string Active = "Active";
    public const string Draining = "Draining";
    public const string Drained = "Drained";
    public const string Offline = "Offline";
}

public static class PoolStorageModes
{
    public const string FullCopy = "FullCopy";
    public const string ErasureCoding = "ErasureCoding";
}

public sealed record PoolStoragePolicy(
    string Mode,
    int ReplicaCount,
    int ErasureDataShards,
    int ErasureParityShards,
    int WriteQuorum,
    int ReadQuorum)
{
    public double EffectiveCapacityRatio =>
        string.Equals(Mode, PoolStorageModes.ErasureCoding, StringComparison.OrdinalIgnoreCase)
            && ErasureDataShards > 0
            && ErasureDataShards + ErasureParityShards > 0
            ? (double)ErasureDataShards / (ErasureDataShards + ErasureParityShards)
            : 1.0 / Math.Max(1, ReplicaCount);

    public int RequiredShards =>
        string.Equals(Mode, PoolStorageModes.ErasureCoding, StringComparison.OrdinalIgnoreCase)
            && ErasureParityShards > 0
            ? Math.Max(1, ErasureDataShards) + ErasureParityShards
            : Math.Max(1, Math.Max(ReplicaCount, WriteQuorum));
}

public sealed record PoolDrainProgress(
    long MigratedObjects,
    long FailedObjects,
    long RemainingObjects,
    long MigratedBytes,
    DateTimeOffset? StartedAt,
    DateTimeOffset? UpdatedAt,
    string? LastError = null);

public sealed record StorageClusterInfo(
    string ClusterId,
    string Name,
    DateTimeOffset CreatedAt);

public sealed record StoragePoolInfo(
    string PoolId,
    string ClusterId,
    string Name,
    DateTimeOffset CreatedAt,
    int NodeCount,
    int DiskCount,
    long TotalBytes,
    long AvailableBytes,
    string State = StoragePoolStates.Active,
    PoolStoragePolicy? StoragePolicy = null,
    double WriteWeight = 0,
    PoolDrainProgress? DrainProgress = null);

public sealed record StorageDiskInfo(
    string DiskId,
    string NodeId,
    string PoolId,
    string MountPath,
    long TotalBytes,
    long AvailableBytes,
    string Status,
    DateTimeOffset LastSeenAt,
    string CapacityGroupId = "");

public sealed record ClusterNodeInfo(
    string NodeId,
    string ClusterId,
    string HostName,
    string Endpoint,
    string Status,
    DateTimeOffset RegisteredAt,
    DateTimeOffset LastHeartbeatAt,
    IReadOnlyList<StorageDiskInfo> Disks,
    string FaultDomain = "");

public sealed record ClusterTopology(
    StorageClusterInfo Cluster,
    IReadOnlyList<ClusterNodeInfo> Nodes,
    IReadOnlyList<StoragePoolInfo> Pools);

public sealed record ClusterNodeRegistration(
    string ClusterId,
    string ClusterName,
    string NodeId,
    string HostName,
    string Endpoint,
    string PoolId,
    string PoolName,
    IReadOnlyList<StorageDiskRegistration> Disks,
    DateTimeOffset RegisteredAt,
    string FaultDomain = "");

public sealed record StorageDiskRegistration(
    string DiskId,
    string PoolId,
    string MountPath,
    long TotalBytes,
    long AvailableBytes,
    string Status,
    string CapacityGroupId = "");

public sealed record ClusterNodeHeartbeat(
    string NodeId,
    IReadOnlyList<StorageDiskHeartbeat> Disks,
    DateTimeOffset HeartbeatAt);

public sealed record StorageDiskHeartbeat(
    string DiskId,
    long TotalBytes,
    long AvailableBytes,
    string Status,
    DateTimeOffset LastSeenAt,
    string CapacityGroupId = "");
