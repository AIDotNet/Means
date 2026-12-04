using Means.Core;

namespace Means.Services;

/// <summary>
/// C# 15 closed hierarchy categorizing built-in background tasks with exhaustive metadata projection.
/// </summary>
internal closed record class BackgroundTaskCategory
{
    public static readonly BackgroundTaskCategory Cluster = new ClusterTaskCategory();
    public static readonly BackgroundTaskCategory Repair = new RepairTaskCategory();
    public static readonly BackgroundTaskCategory Rebalance = new RebalanceTaskCategory();
    public static readonly BackgroundTaskCategory Lifecycle = new LifecycleTaskCategory();
    public static readonly BackgroundTaskCategory Replication = new ReplicationTaskCategory();

    public string Key => this switch
    {
        ClusterTaskCategory => "cluster",
        RepairTaskCategory => "repair",
        RebalanceTaskCategory => "rebalance",
        LifecycleTaskCategory => "lifecycle",
        ReplicationTaskCategory => "replication"
    };

    public string DisplayName => this switch
    {
        ClusterTaskCategory => "Cluster",
        RepairTaskCategory => "Repair",
        RebalanceTaskCategory => "Rebalance",
        LifecycleTaskCategory => "Lifecycle",
        ReplicationTaskCategory => "Replication"
    };

    public int SortOrder => this switch
    {
        ClusterTaskCategory => 0,
        RepairTaskCategory => 1,
        RebalanceTaskCategory => 2,
        LifecycleTaskCategory => 3,
        ReplicationTaskCategory => 4
    };

    public static BackgroundTaskCategory? TryParse(string key) => key switch
    {
        "cluster" => Cluster,
        "repair" => Repair,
        "rebalance" => Rebalance,
        "lifecycle" => Lifecycle,
        "replication" => Replication,
        _ => null
    };
}

internal sealed record ClusterTaskCategory : BackgroundTaskCategory;
internal sealed record RepairTaskCategory : BackgroundTaskCategory;
internal sealed record RebalanceTaskCategory : BackgroundTaskCategory;
internal sealed record LifecycleTaskCategory : BackgroundTaskCategory;
internal sealed record ReplicationTaskCategory : BackgroundTaskCategory;

public static class BackgroundTaskDescriptors
{
    public static BackgroundTaskDescriptor ClusterHeartbeat(int intervalSeconds) =>
        new("cluster-heartbeat", "Local cluster node heartbeat", BackgroundTaskCategory.Cluster.Key, Math.Max(5, intervalSeconds));

    public static BackgroundTaskDescriptor DiskHealthIsolation(int intervalSeconds) =>
        new("disk-health-isolation", "Disk health isolation", BackgroundTaskCategory.Repair.Key, Math.Max(5, intervalSeconds));

    public static BackgroundTaskDescriptor ReplicaRepair(int intervalSeconds) =>
        new("replica-repair", "Replica repair", BackgroundTaskCategory.Repair.Key, Math.Max(5, intervalSeconds));

    public static BackgroundTaskDescriptor ErasureCodingRepair(int intervalSeconds) =>
        new("erasure-coding-repair", "Erasure coding shard repair", BackgroundTaskCategory.Repair.Key, Math.Max(5, intervalSeconds));

    public static BackgroundTaskDescriptor ReplicaRebalance(int intervalSeconds) =>
        new("replica-rebalance", "Replica rebalance", BackgroundTaskCategory.Rebalance.Key, Math.Max(5, intervalSeconds));

    public static BackgroundTaskDescriptor MultipartCleanup(int intervalMinutes) =>
        new("multipart-cleanup", "Abandoned multipart upload cleanup", BackgroundTaskCategory.Lifecycle.Key, Math.Max(1, intervalMinutes) * 60);

    public static BackgroundTaskDescriptor Lifecycle(int intervalSeconds) =>
        new("s3-lifecycle", "S3 lifecycle rules", BackgroundTaskCategory.Lifecycle.Key, Math.Max(5, intervalSeconds));

    public static BackgroundTaskDescriptor ObjectScrub(int intervalSeconds) =>
        new("object-scrub", "Object checksum scrub", BackgroundTaskCategory.Repair.Key, Math.Max(5, intervalSeconds));

    public static BackgroundTaskDescriptor MetadataConsistency(int intervalSeconds) =>
        new("metadata-consistency", "Metadata consistency check", BackgroundTaskCategory.Repair.Key, Math.Max(5, intervalSeconds));

    public static BackgroundTaskDescriptor StorageGarbageCollection(int intervalSeconds) =>
        new("storage-garbage-collection", "Storage garbage collection", BackgroundTaskCategory.Repair.Key, Math.Max(5, intervalSeconds));

    public static BackgroundTaskDescriptor ReplicationWorker(int intervalSeconds) =>
        new("replication-worker", "Replication worker", BackgroundTaskCategory.Replication.Key, Math.Max(5, intervalSeconds));
}
