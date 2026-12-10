using Means.Core;
using Means.Infrastructure.XlFs;

namespace Means.UnitTests;

public sealed class MultiPoolPlacementAndClockTests
{
    [Fact]
    public void FreeSpaceWeightedPoolPlanner_DistributesProportionallyToHeterogeneousCapacity()
    {
        // Pool 1 = 1 TB, Pool 2 = 2 TB => expected selection split 1/3 vs 2/3.
        const long tb = 1024L * 1024 * 1024 * 1024;
        var topology = CreateHeterogeneousTopology(
            pool1Available: 1 * tb,
            pool2Available: 2 * tb);

        var samples = new[] { 0.05, 0.20, 0.33, 0.34, 0.50, 0.75, 0.99 };
        var index = 0;
        var planner = new FreeSpaceWeightedPoolPlanner("seed-1", () => samples[index++]);

        var selected = new List<string>();
        for (var i = 0; i < samples.Length; i++)
        {
            var pool = planner.SelectTargetPool(topology, contentLength: 1024, minimumAvailableBytesAfterWrite: 0, minimumAvailableRatioAfterWrite: 0);
            Assert.NotNull(pool);
            selected.Add(pool!);
        }

        // 0.05, 0.20, 0.33 < 0.3333 => pool-1 (3 times); 0.34, 0.50, 0.75, 0.99 >= 0.3333 => pool-2 (4 times)
        Assert.Equal(3, selected.Count(p => p == "pool-1"));
        Assert.Equal(4, selected.Count(p => p == "pool-2"));
    }

    [Fact]
    public void FreeSpaceWeightedPoolPlanner_SkipsDrainingAndFullPools()
    {
        const long gb = 1024L * 1024 * 1024;
        var drainingTopology = CreateHeterogeneousTopology(
            pool1Available: 100 * gb,
            pool2Available: 200 * gb,
            pool1State: StoragePoolStates.Draining);

        var planner = new FreeSpaceWeightedPoolPlanner("seed-1", () => 0.01);
        var chosen = planner.SelectTargetPool(drainingTopology, contentLength: 1024, minimumAvailableBytesAfterWrite: 1 * gb, minimumAvailableRatioAfterWrite: 0);
        Assert.Equal("pool-2", chosen);

        // Pool 1 nearly full (below 1 GiB watermark after write), Pool 2 still has space.
        var fullPool1Topology = CreateHeterogeneousTopology(
            pool1Available: 500L * 1024 * 1024,
            pool2Available: 200 * gb);
        var spillover = planner.SelectTargetPool(fullPool1Topology, contentLength: 1024, minimumAvailableBytesAfterWrite: 1 * gb, minimumAvailableRatioAfterWrite: 0);
        Assert.Equal("pool-2", spillover);
    }

    [Fact]
    public void FreeSpaceWeightedPoolPlanner_RespectsPerPoolErasureOverhead()
    {
        const long tb = 1024L * 1024 * 1024 * 1024;
        // Pool 1: 1T raw FullCopy x1 => 1T effective.
        // Pool 2: 2T raw EC 2+2 (50% efficiency) => 1T effective => 50/50 split!
        var ecPolicy = new PoolStoragePolicy(PoolStorageModes.ErasureCoding, 1, 2, 2, 3, 2);
        var fullCopyPolicy = new PoolStoragePolicy(PoolStorageModes.FullCopy, 1, 1, 0, 1, 1);
        var now = DateTimeOffset.UtcNow;
        var nodeA = new ClusterNodeInfo("node-a", "c1", "node-a", "http://node-a", ClusterNodeStatuses.Online, now, now,
            [new StorageDiskInfo("d-a1", "node-a", "pool-1", "/a1", 1 * tb, 1 * tb, StorageDiskStatuses.Online, now, "cg-a1")], "node-a");
        var nodeB = new ClusterNodeInfo("node-b", "c1", "node-b", "http://node-b", ClusterNodeStatuses.Online, now, now,
            [
                new StorageDiskInfo("d-b1", "node-b", "pool-2", "/b1", 512L * 1024 * 1024 * 1024, 512L * 1024 * 1024 * 1024, StorageDiskStatuses.Online, now, "cg-b1"),
                new StorageDiskInfo("d-b2", "node-b", "pool-2", "/b2", 512L * 1024 * 1024 * 1024, 512L * 1024 * 1024 * 1024, StorageDiskStatuses.Online, now, "cg-b2"),
                new StorageDiskInfo("d-b3", "node-b", "pool-2", "/b3", 512L * 1024 * 1024 * 1024, 512L * 1024 * 1024 * 1024, StorageDiskStatuses.Online, now, "cg-b3"),
                new StorageDiskInfo("d-b4", "node-b", "pool-2", "/b4", 512L * 1024 * 1024 * 1024, 512L * 1024 * 1024 * 1024, StorageDiskStatuses.Online, now, "cg-b4")
            ], "node-b");
        var topology = new ClusterTopology(
            new StorageClusterInfo("c1", "Cluster", now),
            [nodeA, nodeB],
            [
                new StoragePoolInfo("pool-1", "c1", "Pool 1", now, 1, 1, 1 * tb, 1 * tb, StoragePoolStates.Active, fullCopyPolicy),
                new StoragePoolInfo("pool-2", "c1", "Pool 2", now, 1, 4, 2 * tb, 2 * tb, StoragePoolStates.Active, ecPolicy)
            ]);

        var planner = new FreeSpaceWeightedPoolPlanner("seed-1", () => 0.49);
        Assert.Equal("pool-1", planner.SelectTargetPool(topology, 1024, 0, 0));

        var planner2 = new FreeSpaceWeightedPoolPlanner("seed-1", () => 0.51);
        Assert.Equal("pool-2", planner2.SelectTargetPool(topology, 1024, 0, 0));
    }

    [Fact]
    public void FreeSpaceWeightedPoolPlanner_PrefersExistingPoolForInPlaceOverwrite()
    {
        const long tb = 1024L * 1024 * 1024 * 1024;
        var topology = CreateHeterogeneousTopology(1 * tb, 2 * tb);
        // Sampler would normally pick pool-2 (0.95), but preferredPoolId = pool-1 wins for in-place overwrite.
        var planner = new FreeSpaceWeightedPoolPlanner("seed-1", () => 0.95);
        var chosen = planner.SelectTargetPool(topology, 1024, 0, 0, preferredPoolId: "pool-1");
        Assert.Equal("pool-1", chosen);
    }

    [Fact]
    public void HybridLogicalClock_AdvancesMonotonicallyAndRoundTrips()
    {
        var clockA = new HybridLogicalClock("node-a");
        var clockB = new HybridLogicalClock("node-b");

        var t1 = clockA.Next();
        var t2 = clockA.Next();
        Assert.True(t2.CompareTo(t1) > 0);

        var formatted = t2.Format();
        Assert.True(HlcTimestamp.TryParse(formatted, out var parsed));
        Assert.Equal(t2, parsed);

        // Simulate clock B receiving a future timestamp from A
        var future = new HlcTimestamp(t2.PhysicalTimeMs + 10_000, 5, "node-a");
        var t3 = clockB.Receive(future.Format());
        Assert.True(t3.CompareTo(future) > 0);
        Assert.Equal("node-b", t3.NodeId);
    }

    [Fact]
    public void ControlPlaneKeyClassifier_SeparatesControlFromDataPlaneKeys()
    {
        Assert.True(XlFsStore.IsControlPlaneKey("b:photos"));
        Assert.True(XlFsStore.IsControlPlaneKey("ak:meansadmin"));
        Assert.True(XlFsStore.IsControlPlaneKey("iam/users/alice"));
        Assert.True(XlFsStore.IsControlPlaneKey("policy:photos"));
        Assert.True(XlFsStore.IsControlPlaneKey("cluster:pool:c1:pool-1"));
        Assert.True(XlFsStore.IsControlPlaneKey("sys:settings"));

        Assert.False(XlFsStore.IsControlPlaneKey("o:photos:cat.jpg"));
        Assert.False(XlFsStore.IsControlPlaneKey("v:photos:cat.jpg:v1"));
        Assert.False(XlFsStore.IsControlPlaneKey("mpu:photos:cat.jpg:u1"));
        Assert.False(XlFsStore.IsControlPlaneKey("cluster:node:node-a"));
        Assert.False(XlFsStore.IsControlPlaneKey("sys:control_rev"));
        Assert.False(XlFsStore.IsControlPlaneKey("clog:00000000000000000001"));
    }

    private static ClusterTopology CreateHeterogeneousTopology(
        long pool1Available,
        long pool2Available,
        string pool1State = StoragePoolStates.Active,
        string pool2State = StoragePoolStates.Active)
    {
        var now = DateTimeOffset.UtcNow;
        var fullCopy = new PoolStoragePolicy(PoolStorageModes.FullCopy, 1, 1, 0, 1, 1);
        var nodeA = new ClusterNodeInfo(
            "node-a",
            "cluster-1",
            "node-a",
            "http://node-a:8080",
            ClusterNodeStatuses.Online,
            now,
            now,
            [new StorageDiskInfo("disk-a", "node-a", "pool-1", "/data/a", Math.Max(pool1Available, 1), pool1Available, StorageDiskStatuses.Online, now, "cg-a")],
            "node-a");
        var nodeB = new ClusterNodeInfo(
            "node-b",
            "cluster-1",
            "node-b",
            "http://node-b:8080",
            ClusterNodeStatuses.Online,
            now,
            now,
            [new StorageDiskInfo("disk-b", "node-b", "pool-2", "/data/b", Math.Max(pool2Available, 1), pool2Available, StorageDiskStatuses.Online, now, "cg-b")],
            "node-b");

        return new ClusterTopology(
            new StorageClusterInfo("cluster-1", "Cluster 1", now),
            [nodeA, nodeB],
            [
                new StoragePoolInfo("pool-1", "cluster-1", "Pool 1", now, 1, 1, Math.Max(pool1Available, 1), pool1Available, pool1State, fullCopy),
                new StoragePoolInfo("pool-2", "cluster-1", "Pool 2", now, 1, 1, Math.Max(pool2Available, 1), pool2Available, pool2State, fullCopy)
            ]);
    }
}
