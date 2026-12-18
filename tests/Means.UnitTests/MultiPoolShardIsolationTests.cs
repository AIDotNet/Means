using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Means.Core;
using Means.Infrastructure.XlFs;
using Microsoft.Extensions.Options;

namespace Means.UnitTests;

public sealed class MultiPoolShardIsolationTests
{
    [Fact]
    public async Task MultiPoolStore_KeepsWritesAndRebalanceStrictlyInsideLocalPool()
    {
        var root = CreateTempDirectory();
        try
        {
            var diskRoot = Path.Combine(root, "disk0");
            var transport = new RecordingShardTransport();
            // Sampler always returns 0.01 so an unscoped FreeSpaceWeightedPoolPlanner would always pick pool-1.
            var planner = new FreeSpaceWeightedPoolPlanner("seed-isolation", () => 0.01);
            await using var store = new XlFsStore(
                Options.Create(new XlFsOptions
                {
                    DeploymentId = "deploy-1",
                    SetId = "set-pool-2",
                    Disks = [diskRoot],
                    ReplicaCount = 1,
                    WriteQuorum = 1,
                    ReadQuorum = 1,
                    ErasureDataShards = 1,
                    ErasureParityShards = 0
                }),
                planner,
                transport);
            store.AttachClusterCoordinator(new StubMultiPoolCoordinator("means-hk-02", "pool-2"));
            await store.InitializeAsync(CancellationToken.None);

            await RegisterTwoPoolProductionLikeTopologyAsync(store, diskRoot);
            await store.CreateBucketAsync("volumes", CancellationToken.None);

            // Single-PUT object
            var singlePayload = Encoding.UTF8.GetBytes("hello-from-pool-2");
            await using (var body = new MemoryStream(singlePayload))
            {
                await store.PutObjectAsync(
                    new PutObjectRequest("volumes", "single.bin", body, "application/octet-stream", new Dictionary<string, string>(), null, null),
                    CancellationToken.None);
            }

            // Multipart upload (like OpenSandbox volume snapshots)
            var upload = await store.InitiateMultipartUploadAsync(
                new InitiateMultipartUploadRequest("volumes", "snap.tar.zst.enc", "application/octet-stream", new Dictionary<string, string>(), null, null),
                CancellationToken.None);
            var partBytes = new byte[64 * 1024];
            Random.Shared.NextBytes(partBytes);
            await using (var partStream = new MemoryStream(partBytes))
            {
                var part = await store.UploadPartAsync(
                    new UploadPartRequest("volumes", "snap.tar.zst.enc", upload.UploadId, 1, partStream),
                    CancellationToken.None);
                await store.CompleteMultipartUploadAsync(
                    new CompleteMultipartUploadRequest(
                        "volumes",
                        "snap.tar.zst.enc",
                        upload.UploadId,
                        [new CompletedMultipartPart(1, part.ETag)]),
                    CancellationToken.None);
            }

            Assert.Empty(transport.WriteCalls);
            Assert.Empty(transport.DeleteCalls);

            // Rebalance must remain strictly inside pool-2 and never ping-pong shards to pool-1.
            var migrated = await store.RebalanceObjectReplicasAsync(100, CancellationToken.None);
            Assert.Equal(0, migrated);
            Assert.Empty(transport.WriteCalls);
            Assert.Empty(transport.DeleteCalls);

            await using var readBack = await store.GetObjectAsync("volumes", "snap.tar.zst.enc", null, CancellationToken.None);
            using var ms = new MemoryStream();
            await readBack.Content.CopyToAsync(ms);
            Assert.Equal(partBytes, ms.ToArray());
        }
        finally
        {
            TryDeleteDirectory(root);
        }
    }

    [Fact]
    public async Task MultiPoolStore_RebalancePullsLegacyCrossPoolStrandedShardBackToLocalPool()
    {
        var root = CreateTempDirectory();
        try
        {
            var diskRoot = Path.Combine(root, "disk0");
            var transport = new RecordingShardTransport();
            var planner = new FreeSpaceWeightedPoolPlanner("seed-migrate-home", () => 0.01);
            await using var store = new XlFsStore(
                Options.Create(new XlFsOptions
                {
                    DeploymentId = "deploy-1",
                    SetId = "set-pool-2",
                    Disks = [diskRoot],
                    ReplicaCount = 1,
                    WriteQuorum = 1,
                    ReadQuorum = 1,
                    ErasureDataShards = 1,
                    ErasureParityShards = 0
                }),
                planner,
                transport);
            store.AttachClusterCoordinator(new StubMultiPoolCoordinator("means-hk-02", "pool-2"));
            await store.InitializeAsync(CancellationToken.None);

            await RegisterTwoPoolProductionLikeTopologyAsync(store, diskRoot);
            await store.CreateBucketAsync("volumes", CancellationToken.None);

            var payload = Encoding.UTF8.GetBytes("legacy-stranded-on-pool-1-disk-03");
            await using (var body = new MemoryStream(payload))
            {
                await store.PutObjectAsync(
                    new PutObjectRequest("volumes", "stranded.bin", body, "application/octet-stream", new Dictionary<string, string>(), null, null),
                    CancellationToken.None);
            }

            // Simulate a legacy pool-2 object whose shard was previously placed onto pool-1's disk-03.
            var manifestPath = Directory.EnumerateFiles(Path.Combine(diskRoot, "objects"), "xl.meta", SearchOption.AllDirectories).Single();
            var originalManifest = JsonSerializer.Deserialize<XlObjectManifest>(await File.ReadAllTextAsync(manifestPath))!;
            var originalShard = originalManifest.Parts[0].Shards[0];
            var localShardPath = Path.Combine(diskRoot, originalShard.RelativePath);
            var shardBytes = await File.ReadAllBytesAsync(localShardPath);
            File.Delete(localShardPath);

            transport.SeedShard("disk-03", originalShard.RelativePath, shardBytes);
            var strandedManifest = originalManifest with
            {
                Parts =
                [
                    originalManifest.Parts[0] with
                    {
                        Shards = [originalShard with { DiskId = "disk-03" }]
                    }
                ]
            };
            await File.WriteAllTextAsync(manifestPath, JsonSerializer.Serialize(strandedManifest));

            // 1. Legacy stranded object is still readable via cross-pool fallback.
            await using (var beforeRead = await store.GetObjectAsync("volumes", "stranded.bin", null, CancellationToken.None))
            {
                using var beforeMs = new MemoryStream();
                await beforeRead.Content.CopyToAsync(beforeMs);
                Assert.Equal(payload, beforeMs.ToArray());
            }

            // 2. Rebalance pulls the shard home onto pool-2's local disk-00 and deletes the stranded copy on pool-1.
            var migrated = await store.RebalanceObjectReplicasAsync(100, CancellationToken.None);
            Assert.Equal(1, migrated);
            Assert.True(File.Exists(localShardPath));
            Assert.False(transport.HasShard("disk-03", originalShard.RelativePath));

            // 3. Object reads purely from local pool-2 disk afterwards.
            await using var afterRead = await store.GetObjectAsync("volumes", "stranded.bin", null, CancellationToken.None);
            using var afterMs = new MemoryStream();
            await afterRead.Content.CopyToAsync(afterMs);
            Assert.Equal(payload, afterMs.ToArray());
        }
        finally
        {
            TryDeleteDirectory(root);
        }
    }

    [Fact]
    public async Task CollectStorageGarbageAsync_PreservesRemoteClusterShardsAndForeignPoolFiles()
    {
        var root = CreateTempDirectory();
        try
        {
            var diskRoot = Path.Combine(root, "disk0");
            await using var store = new XlFsStore(
                Options.Create(new XlFsOptions
                {
                    DeploymentId = "deploy-1",
                    SetId = "set-1",
                    Disks = [diskRoot],
                    ReplicaCount = 1,
                    WriteQuorum = 1,
                    ReadQuorum = 1,
                    ErasureDataShards = 1,
                    ErasureParityShards = 0,
                    GarbageCollectionTempFileAgeMinutes = 1
                }));
            store.AttachClusterCoordinator(new StubMultiPoolCoordinator("means-hk-01", "pool-1"));
            await store.InitializeAsync(CancellationToken.None);

            var oldTime = DateTime.UtcNow.AddHours(-2);

            // 1. Remote shard written via WriteShardAsync (tracked in LogDb under rcf:)
            var remoteShardRel = Path.Combine("objects", "27391b51", "remoteobj1", "part.00");
            var remoteBytes = Encoding.UTF8.GetBytes("remote-peer-owned-shard");
            await using (var remoteStream = new MemoryStream(remoteBytes))
            {
                await store.WriteShardAsync("disk-00", remoteShardRel, remoteStream, remoteBytes.Length, null, 1024 * 1024, CancellationToken.None);
            }

            var remoteShardFull = Path.Combine(diskRoot, remoteShardRel);
            File.SetLastWriteTimeUtc(remoteShardFull, oldTime);

            // 2. Legacy foreign-pool multipart shard (untracked in LogDb, identified by multipart-pool-2~ prefix)
            var foreignMpFull = Path.Combine(diskRoot, "objects", "27391b51", "multipart-pool-2~abc123", "part1", "part.00");
            Directory.CreateDirectory(Path.GetDirectoryName(foreignMpFull)!);
            await File.WriteAllBytesAsync(foreignMpFull, Encoding.UTF8.GetBytes("foreign-mp-shard"));
            File.SetLastWriteTimeUtc(foreignMpFull, oldTime);

            // 3. Legacy foreign-pool single-PUT object (untracked in LogDb, identified by xl.meta PoolId=pool-2)
            var foreignObjRel = Path.Combine("objects", "27391b51", "foreignobj1", "part.00");
            var foreignObjFull = Path.Combine(diskRoot, foreignObjRel);
            var foreignMetaFull = Path.Combine(diskRoot, "objects", "27391b51", "foreignobj1", "xl.meta");
            Directory.CreateDirectory(Path.GetDirectoryName(foreignObjFull)!);
            var foreignPayload = Encoding.UTF8.GetBytes("foreign-single-shard");
            var foreignSha = Convert.ToHexString(SHA256.HashData(foreignPayload)).ToLowerInvariant();
            await File.WriteAllBytesAsync(foreignObjFull, foreignPayload);
            var foreignManifest = new XlObjectManifest(
                1,
                "volumes",
                "k",
                "v1",
                "foreignobj1",
                "etag",
                foreignPayload.Length,
                "application/octet-stream",
                DateTimeOffset.UtcNow,
                false,
                new XlErasureInfo("full-copy", 1, 0, 1024, 1, 1),
                [new XlPartManifest(1, "p1", foreignPayload.Length, "etag", foreignSha, [new XlShardManifest("disk-00", 0, foreignObjRel, foreignPayload.Length, foreignSha)])],
                new Dictionary<string, string>(),
                new Dictionary<string, string>(),
                null,
                null,
                PoolId: "pool-2");
            await File.WriteAllTextAsync(foreignMetaFull, JsonSerializer.Serialize(foreignManifest));
            File.SetLastWriteTimeUtc(foreignObjFull, oldTime);
            File.SetLastWriteTimeUtc(foreignMetaFull, oldTime);

            // 4. Genuine local orphan + expired temp file (SHOULD be deleted)
            var localOrphanFull = Path.Combine(diskRoot, "objects", "27391b51", "orphanobj", "part.00");
            Directory.CreateDirectory(Path.GetDirectoryName(localOrphanFull)!);
            await File.WriteAllBytesAsync(localOrphanFull, Encoding.UTF8.GetBytes("orphan"));
            File.SetLastWriteTimeUtc(localOrphanFull, oldTime);

            var expiredTempFull = Path.Combine(diskRoot, ".means.sys", "tmp", "stale.tmp");
            Directory.CreateDirectory(Path.GetDirectoryName(expiredTempFull)!);
            await File.WriteAllBytesAsync(expiredTempFull, Encoding.UTF8.GetBytes("tmp"));
            File.SetLastWriteTimeUtc(expiredTempFull, oldTime);

            var gc = await store.CollectStorageGarbageAsync(delete: true, maxFiles: 100, CancellationToken.None);

            Assert.True(File.Exists(remoteShardFull));
            Assert.True(File.Exists(foreignMpFull));
            Assert.True(File.Exists(foreignObjFull));
            Assert.True(File.Exists(foreignMetaFull));
            Assert.False(File.Exists(localOrphanFull));
            Assert.False(File.Exists(expiredTempFull));
            Assert.Equal(2, gc.DeletedFileCount);
        }
        finally
        {
            TryDeleteDirectory(root);
        }
    }

    private static async Task RegisterTwoPoolProductionLikeTopologyAsync(XlFsStore store, string pool2DiskRoot)
    {
        var now = DateTimeOffset.UtcNow;
        const long tb = 1024L * 1024 * 1024 * 1024;
        var fullCopy = new PoolStoragePolicy(PoolStorageModes.FullCopy, 1, 1, 0, 1, 1);

        await store.RegisterNodeAsync(
            new ClusterNodeRegistration(
                "octopus-cloud",
                "Octopus Cloud Storage",
                "means-hk-01",
                "hk-01",
                "http://10.0.0.1:9000",
                "pool-1",
                "Pool 1",
                [
                    new StorageDiskRegistration("disk-00", "pool-1", "/p1/d0", 4 * tb, 4 * tb, StorageDiskStatuses.Online, "cg-p1"),
                    new StorageDiskRegistration("disk-01", "pool-1", "/p1/d1", 4 * tb, 4 * tb, StorageDiskStatuses.Online, "cg-p1"),
                    new StorageDiskRegistration("disk-02", "pool-1", "/p1/d2", 4 * tb, 4 * tb, StorageDiskStatuses.Online, "cg-p1"),
                    new StorageDiskRegistration("disk-03", "pool-1", "/p1/d3", 4 * tb, 4 * tb, StorageDiskStatuses.Online, "cg-p1")
                ],
                now,
                "hk-ds7783"),
            CancellationToken.None);

        await store.RegisterNodeAsync(
            new ClusterNodeRegistration(
                "octopus-cloud",
                "Octopus Cloud Storage",
                "means-hk-02",
                "hk-02",
                "http://10.0.0.2:9000",
                "pool-2",
                "Pool 2",
                [
                    new StorageDiskRegistration("disk-00", "pool-2", pool2DiskRoot, 1 * tb, 1 * tb, StorageDiskStatuses.Online, "cg-p2")
                ],
                now,
                "hk-ds7833"),
            CancellationToken.None);

        await store.SetPoolPolicyAsync("pool-1", "Pool 1", fullCopy, CancellationToken.None);
        await store.SetPoolPolicyAsync("pool-2", "Pool 2", fullCopy, CancellationToken.None);
    }

    private static string CreateTempDirectory()
    {
        var path = Path.Combine(Path.GetTempPath(), "means-multipool-isolation-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch
        {
        }
    }

    private sealed class StubMultiPoolCoordinator(string selfNodeId, string selfPoolId) : IClusterControlPlaneCoordinator
    {
        private readonly HybridLogicalClock _clock = new(selfNodeId);

        public bool IsMultiPoolEnabled => true;
        public bool IsSystemLeader => true;
        public string SelfNodeId => selfNodeId;
        public string SelfPoolId => selfPoolId;
        public string SystemPoolId => "pool-1";
        public HlcTimestamp NextClock() => _clock.Next();
        public HlcTimestamp ObserveClock(string? remoteHeader) => _clock.Receive(remoteHeader);
        public Task<bool> HandleControlPlaneMutationsAsync(IReadOnlyList<ClusterControlMutationEntry> entries, CancellationToken cancellationToken) => Task.FromResult(false);
        public Task<ClusterControlMutateResponse> AcceptFollowerMutationAsync(ClusterControlMutateRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task ApplyReplicatedBatchAsync(ClusterControlMutationBatch batch, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task<ClusterControlSyncResponse> ExportSyncAsync(long sinceRevision, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<bool> SyncFromLeaderAsync(CancellationToken cancellationToken) => Task.FromResult(false);
    }

    private sealed class RecordingShardTransport : IClusterShardTransport
    {
        private readonly ConcurrentDictionary<string, byte[]> _shards = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, byte[]> _manifests = new(StringComparer.Ordinal);
        public ConcurrentBag<string> WriteCalls { get; } = [];
        public ConcurrentBag<string> DeleteCalls { get; } = [];

        public bool Enabled => true;

        public void SeedShard(string diskId, string relativePath, byte[] bytes) =>
            _shards[Key(diskId, relativePath)] = bytes;

        public bool HasShard(string diskId, string relativePath) =>
            _shards.ContainsKey(Key(diskId, relativePath));

        public async Task<ClusterShardWriteResult> WriteShardAsync(
            ClusterNodeInfo node,
            string diskId,
            string relativePath,
            Stream content,
            long expectedLength,
            string expectedChecksumSha256,
            CancellationToken cancellationToken)
        {
            WriteCalls.Add($"{node.NodeId}:{diskId}:{relativePath}");
            using var ms = new MemoryStream();
            await content.CopyToAsync(ms, cancellationToken);
            var bytes = ms.ToArray();
            _shards[Key(diskId, relativePath)] = bytes;
            var sha = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
            return new ClusterShardWriteResult(diskId, relativePath, bytes.Length, sha);
        }

        public Task<ClusterShardReadResult> OpenShardAsync(ClusterNodeInfo node, string diskId, string relativePath, CancellationToken cancellationToken)
        {
            if (!_shards.TryGetValue(Key(diskId, relativePath), out var bytes))
            {
                throw new MeansException(MeansErrorCodes.NoSuchKey, "Shard does not exist.", 404);
            }

            return Task.FromResult(new ClusterShardReadResult(diskId, relativePath, bytes.Length, new MemoryStream(bytes, writable: false)));
        }

        public Task<ClusterShardStatResult> StatShardAsync(ClusterNodeInfo node, string diskId, string relativePath, CancellationToken cancellationToken)
        {
            if (!_shards.TryGetValue(Key(diskId, relativePath), out var bytes))
            {
                throw new MeansException(MeansErrorCodes.NoSuchKey, "Shard does not exist.", 404);
            }

            var sha = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
            return Task.FromResult(new ClusterShardStatResult(diskId, relativePath, bytes.Length, sha));
        }

        public Task<bool> DeleteShardAsync(ClusterNodeInfo node, string diskId, string relativePath, CancellationToken cancellationToken)
        {
            DeleteCalls.Add($"{node.NodeId}:{diskId}:{relativePath}");
            return Task.FromResult(_shards.TryRemove(Key(diskId, relativePath), out _));
        }

        public async Task<ClusterShardWriteResult> WriteManifestAsync(
            ClusterNodeInfo node,
            string diskId,
            string relativePath,
            Stream content,
            long expectedLength,
            string expectedChecksumSha256,
            CancellationToken cancellationToken)
        {
            using var ms = new MemoryStream();
            await content.CopyToAsync(ms, cancellationToken);
            var bytes = ms.ToArray();
            _manifests[Key(diskId, relativePath)] = bytes;
            var sha = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
            return new ClusterShardWriteResult(diskId, relativePath, bytes.Length, sha);
        }

        public Task<ClusterShardReadResult> OpenManifestAsync(ClusterNodeInfo node, string diskId, string relativePath, CancellationToken cancellationToken)
        {
            if (!_manifests.TryGetValue(Key(diskId, relativePath), out var bytes))
            {
                throw new MeansException(MeansErrorCodes.NoSuchKey, "Manifest does not exist.", 404);
            }

            return Task.FromResult(new ClusterShardReadResult(diskId, relativePath, bytes.Length, new MemoryStream(bytes, writable: false)));
        }

        public Task<ClusterShardStatResult> StatManifestAsync(ClusterNodeInfo node, string diskId, string relativePath, CancellationToken cancellationToken)
        {
            if (!_manifests.TryGetValue(Key(diskId, relativePath), out var bytes))
            {
                throw new MeansException(MeansErrorCodes.NoSuchKey, "Manifest does not exist.", 404);
            }

            var sha = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
            return Task.FromResult(new ClusterShardStatResult(diskId, relativePath, bytes.Length, sha));
        }

        public Task<bool> DeleteManifestAsync(ClusterNodeInfo node, string diskId, string relativePath, CancellationToken cancellationToken)
        {
            return Task.FromResult(_manifests.TryRemove(Key(diskId, relativePath), out _));
        }

        private static string Key(string diskId, string relativePath) =>
            diskId + "|" + relativePath.Replace('\\', '/');
    }
}
