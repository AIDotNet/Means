using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using Means.Core;
using Means.Infrastructure.XlFs;
using Means.Services;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Means.IntegrationTests;

public sealed class MultiPoolClusterTests
{
    private const string ClusterToken = "multipool-test-secret-token";

    [Fact]
    public async Task TwoNodeMultiPool_MeshHeartbeatDiscovery_And_SharedNamespaceDiagnostics()
    {
        await using var cluster = await TwoNodeMultiPoolFixture.CreateAsync();

        var topoA = await cluster.StoreA.GetClusterTopologyAsync(DateTimeOffset.UtcNow.AddMinutes(-5), CancellationToken.None);
        var topoB = await cluster.StoreB.GetClusterTopologyAsync(DateTimeOffset.UtcNow.AddMinutes(-5), CancellationToken.None);

        Assert.Equal(2, topoA.Nodes.Count);
        Assert.Equal(2, topoA.Pools.Count);
        Assert.Equal(2, topoB.Nodes.Count);
        Assert.Equal(2, topoB.Pools.Count);

        var diagA = await cluster.StoreA.GetClusterDiagnosticsAsync(DateTimeOffset.UtcNow.AddMinutes(-5), CancellationToken.None);
        Assert.True(diagA.Metadata.SharedNamespace);
        Assert.False(diagA.Metadata.MultiNodeWriteRisk);

        var metricsResponse = await cluster.ClientA.GetAsync("/metrics");
        Assert.Equal(HttpStatusCode.OK, metricsResponse.StatusCode);
        var metricsText = await metricsResponse.Content.ReadAsStringAsync();
        Assert.Contains("means_metadata_shared_namespace 1", metricsText);
        Assert.Contains("means_cluster_pool_write_weight{pool=\"pool-1\"}", metricsText);
        Assert.Contains("means_cluster_pool_write_weight{pool=\"pool-2\"}", metricsText);
        Assert.Contains("means_cluster_control_revision", metricsText);
    }

    [Fact]
    public async Task TwoNodeMultiPool_ControlPlaneSync_FollowerWritesForwardToLeaderAndReplicate()
    {
        await using var cluster = await TwoNodeMultiPoolFixture.CreateAsync();

        // Create bucket on follower (node-b) -> forwarded to system leader (node-a) -> synced everywhere
        await cluster.RouterB.CreateBucketAsync("shared-bucket", CancellationToken.None);

        var bucketOnA = await cluster.RouterA.GetBucketAsync("shared-bucket", CancellationToken.None);
        var bucketOnB = await cluster.RouterB.GetBucketAsync("shared-bucket", CancellationToken.None);
        Assert.NotNull(bucketOnA);
        Assert.NotNull(bucketOnB);

        // Create AccessKey on leader (node-a) -> pushed immediately to follower (node-b)
        var createdKey = await cluster.StoreA.CreateAccessKeyAsync("ak-shared-01", policyJson: null, CancellationToken.None);
        var keyOnB = await cluster.StoreB.GetCredentialAsync(createdKey.AccessKey, CancellationToken.None);
        Assert.NotNull(keyOnB);
        Assert.Equal(createdKey.SecretKey, keyOnB!.SecretKey);

        var revA = await cluster.StoreA.GetControlRevisionAsync(CancellationToken.None);
        var revB = await cluster.StoreB.GetControlRevisionAsync(CancellationToken.None);
        Assert.True(revA >= 2);
        Assert.Equal(revA, revB);
    }

    [Fact]
    public async Task TwoNodeMultiPool_PeerToPeer_PutGetHeadListMultipartCopyAndDeleteWorkFromAnyNode()
    {
        await using var cluster = await TwoNodeMultiPoolFixture.CreateAsync();

        await cluster.RouterA.CreateBucketAsync("media", CancellationToken.None);

        // Explicitly write one object to pool-1 (node-a) and one object to pool-2 (node-b)
        await cluster.RouterA.PutObjectToExplicitPoolAsync(
            "pool-1",
            CreatePut("media", "dir/alpha.txt", "alpha-from-pool-1"),
            topology: null,
            CancellationToken.None);
        await cluster.RouterA.PutObjectToExplicitPoolAsync(
            "pool-2",
            CreatePut("media", "dir/beta.txt", "beta-from-pool-2"),
            topology: null,
            CancellationToken.None);

        // Read pool-2's object through node-a AND pool-1's object through node-b!
        await using (var fromA = await cluster.RouterA.GetObjectAsync("media", "dir/beta.txt", CancellationToken.None))
        {
            Assert.Equal("beta-from-pool-2", await ReadTextAsync(fromA.Content));
        }

        await using (var fromB = await cluster.RouterB.GetObjectAsync("media", "dir/alpha.txt", CancellationToken.None))
        {
            Assert.Equal("alpha-from-pool-1", await ReadTextAsync(fromB.Content));
        }

        // HEAD from opposite node
        var headFromB = await cluster.RouterB.HeadObjectAsync("media", "dir/alpha.txt", CancellationToken.None);
        Assert.Equal("alpha-from-pool-1".Length, headFromB.ContentLength);

        // K-way merged LIST from either node sees BOTH pools in sorted order
        var listFromA = await cluster.RouterA.ListObjectsAsync("media", new ListObjectsOptions("dir/", null, null, 100), CancellationToken.None);
        var listFromB = await cluster.RouterB.ListObjectsAsync("media", new ListObjectsOptions("dir/", null, null, 100), CancellationToken.None);
        Assert.Equal(["dir/alpha.txt", "dir/beta.txt"], listFromA.Objects.Select(o => o.Key).ToArray());
        Assert.Equal(["dir/alpha.txt", "dir/beta.txt"], listFromB.Objects.Select(o => o.Key).ToArray());

        // Delimiter collapsing across pools
        var delimList = await cluster.RouterB.ListObjectsAsync("media", new ListObjectsOptions(null, "/", null, 100), CancellationToken.None);
        Assert.Empty(delimList.Objects);
        Assert.Equal(["dir/"], delimList.CommonPrefixes.ToArray());

        // Multipart upload: initiate on node-a, upload part on node-b, complete on node-a!
        var mpu = await cluster.RouterA.InitiateMultipartUploadAsync(
            new InitiateMultipartUploadRequest("media", "dir/multi.bin", "application/octet-stream", new Dictionary<string, string>(), null, null),
            CancellationToken.None);
        Assert.Contains("~", mpu.UploadId);
        var partPayload = Encoding.UTF8.GetBytes("multipart-cross-node-payload");
        var part = await cluster.RouterB.UploadPartAsync(
            new UploadPartRequest("media", "dir/multi.bin", mpu.UploadId, 1, new MemoryStream(partPayload)),
            CancellationToken.None);
        var completed = await cluster.RouterA.CompleteMultipartUploadAsync(
            new CompleteMultipartUploadRequest("media", "dir/multi.bin", mpu.UploadId, [new Means.Core.CompletedMultipartPart(1, part.ETag)]),
            CancellationToken.None);
        Assert.Equal(partPayload.Length, completed.ContentLength);
        await using (var multiRead = await cluster.RouterB.GetObjectAsync("media", "dir/multi.bin", CancellationToken.None))
        {
            Assert.Equal("multipart-cross-node-payload", await ReadTextAsync(multiRead.Content));
        }

        // Delete object on pool-2 via node-a, verify gone from both nodes
        await cluster.RouterA.DeleteObjectAsync("media", "dir/beta.txt", CancellationToken.None);
        await Assert.ThrowsAsync<MeansException>(() => cluster.RouterB.HeadObjectAsync("media", "dir/beta.txt", CancellationToken.None));
    }

    [Fact]
    public async Task TwoNodeMultiPool_PoolDrainMigration_MovesObjectsToActivePoolAndMarksDrained()
    {
        await using var cluster = await TwoNodeMultiPoolFixture.CreateAsync();

        await cluster.RouterA.CreateBucketAsync("archive", CancellationToken.None);
        await cluster.RouterA.PutObjectToExplicitPoolAsync("pool-1", CreatePut("archive", "k1.txt", "payload-one"), null, CancellationToken.None);
        await cluster.RouterA.PutObjectToExplicitPoolAsync("pool-1", CreatePut("archive", "k2.txt", "payload-two"), null, CancellationToken.None);

        // Verify both objects start on pool-1 (local to node-a) and are absent from pool-2 (local to node-b)
        Assert.Equal(2, await cluster.StoreA.CountLocalPoolObjectsAndUploadsAsync(CancellationToken.None));
        Assert.Equal(0, await cluster.StoreB.CountLocalPoolObjectsAndUploadsAsync(CancellationToken.None));

        // Start Drain on pool-1 via node-b (proves control-plane pool state replicates back to node-a!)
        var drainStatus = await cluster.DrainB.StartDrainPoolAsync("pool-1", CancellationToken.None);
        Assert.Equal(StoragePoolStates.Draining, drainStatus.State);
        Assert.Equal(StoragePoolStates.Draining, await cluster.StoreA.GetPoolStateAsync("pool-1", CancellationToken.None));

        // New write while pool-1 is Draining MUST land on pool-2
        await cluster.RouterA.PutObjectAsync(CreatePut("archive", "k3-new.txt", "payload-three"), CancellationToken.None);
        var loc3 = await cluster.StoreB.LocateLocalObjectAsync("archive", "k3-new.txt", null, CancellationToken.None);
        Assert.True(loc3.Found);

        // Run drain pass on node-a -> migrates k1 and k2 from pool-1 to pool-2 and marks pool-1 Drained
        var summary = await cluster.DrainA.RunDrainPassAsync(CancellationToken.None);
        Assert.Contains("state=Drained", summary);

        Assert.Equal(0, await cluster.StoreA.CountLocalPoolObjectsAndUploadsAsync(CancellationToken.None));
        Assert.Equal(3, await cluster.StoreB.CountLocalPoolObjectsAndUploadsAsync(CancellationToken.None));
        Assert.Equal(StoragePoolStates.Drained, await cluster.StoreB.GetPoolStateAsync("pool-1", CancellationToken.None));

        // All 3 objects remain seamlessly readable from BOTH node-a and node-b!
        await using (var r1 = await cluster.RouterA.GetObjectAsync("archive", "k1.txt", CancellationToken.None))
        {
            Assert.Equal("payload-one", await ReadTextAsync(r1.Content));
        }

        await using (var r2 = await cluster.RouterB.GetObjectAsync("archive", "k2.txt", CancellationToken.None))
        {
            Assert.Equal("payload-two", await ReadTextAsync(r2.Content));
        }

        // Resume pool-1 back to Active
        var resumed = await cluster.DrainA.ResumePoolAsync("pool-1", CancellationToken.None);
        Assert.Equal(StoragePoolStates.Active, resumed.State);
        Assert.Equal(StoragePoolStates.Active, await cluster.StoreB.GetPoolStateAsync("pool-1", CancellationToken.None));
    }

    [Fact]
    public async Task TwoNodeMultiPool_SystemLeaderOffline_FollowerControlPlaneIsReadOnlyWhileLocalReadsWork()
    {
        await using var cluster = await TwoNodeMultiPoolFixture.CreateAsync();

        await cluster.RouterA.CreateBucketAsync("resilient", CancellationToken.None);
        await cluster.RouterA.PutObjectToExplicitPoolAsync("pool-2", CreatePut("resilient", "local-b.txt", "survives-leader-outage"), null, CancellationToken.None);

        // Cut network to SystemPool leader (node-a)
        cluster.SetNodeReachable("http://node-a.local", reachable: false);

        // Follower control-plane write fails closed with 503 (prevents split-brain)
        var ex = await Assert.ThrowsAsync<MeansException>(() => cluster.RouterB.CreateBucketAsync("split-brain-bucket", CancellationToken.None));
        Assert.Equal(503, ex.StatusCode);

        // Local object already stored on node-b (pool-2) remains readable!
        await using var data = await cluster.RouterB.GetObjectAsync("resilient", "local-b.txt", CancellationToken.None);
        Assert.Equal("survives-leader-outage", await ReadTextAsync(data.Content));
    }

    [Fact]
    public async Task TwoNodeMultiPool_UnversionedOverwrite_SpillsWhenPoolDrainingAndCleansStaleCopy()
    {
        await using var cluster = await TwoNodeMultiPoolFixture.CreateAsync();

        await cluster.RouterA.CreateBucketAsync("docs", CancellationToken.None);
        await cluster.RouterA.PutObjectToExplicitPoolAsync("pool-1", CreatePut("docs", "readme.txt", "v1-on-pool-1"), null, CancellationToken.None);

        // Mark pool-1 as Draining so next write must spill to pool-2
        await cluster.DrainA.StartDrainPoolAsync("pool-1", CancellationToken.None);

        // Overwrite readme.txt via node-b -> writes to pool-2 and deletes stale copy on pool-1
        await cluster.RouterB.PutObjectAsync(CreatePut("docs", "readme.txt", "v2-on-pool-2"), CancellationToken.None);

        var onPool1 = await cluster.StoreA.LocateLocalObjectAsync("docs", "readme.txt", null, CancellationToken.None);
        var onPool2 = await cluster.StoreB.LocateLocalObjectAsync("docs", "readme.txt", null, CancellationToken.None);
        Assert.False(onPool1.Found);
        Assert.True(onPool2.Found);

        await using var readFromA = await cluster.RouterA.GetObjectAsync("docs", "readme.txt", CancellationToken.None);
        Assert.Equal("v2-on-pool-2", await ReadTextAsync(readFromA.Content));
    }

    [Fact]
    public async Task TwoNodeMultiPool_ControlPlaneGapDetection_SyncsMissingRevisionsInOrder()
    {
        await using var cluster = await TwoNodeMultiPoolFixture.CreateAsync();

        // Disconnect follower (node-b) while leader (node-a) commits rev+1 ("missed-bucket")
        cluster.SetNodeReachable("http://node-b.local", reachable: false);
        await cluster.RouterA.CreateBucketAsync("missed-bucket", CancellationToken.None);
        Assert.Null(await cluster.RouterB.GetBucketAsync("missed-bucket", CancellationToken.None));

        // Reconnect follower and commit rev+2 ("later-bucket"): follower receives rev+2 out-of-order,
        // detects the revision gap, and syncs BOTH missed-bucket and later-bucket in strict order!
        cluster.SetNodeReachable("http://node-b.local", reachable: true);
        await cluster.RouterA.CreateBucketAsync("later-bucket", CancellationToken.None);

        Assert.NotNull(await cluster.RouterB.GetBucketAsync("missed-bucket", CancellationToken.None));
        Assert.NotNull(await cluster.RouterB.GetBucketAsync("later-bucket", CancellationToken.None));
        Assert.Equal(
            await cluster.StoreA.GetControlRevisionAsync(CancellationToken.None),
            await cluster.StoreB.GetControlRevisionAsync(CancellationToken.None));
    }

    [Fact]
    public async Task TwoNodeMultiPool_CrossPoolRangeGet_StreamsPartialContentWithoutSeekError()
    {
        await using var cluster = await TwoNodeMultiPoolFixture.CreateAsync();

        await cluster.RouterA.CreateBucketAsync("range-bucket", CancellationToken.None);
        await cluster.StoreA.PutPolicyAsync(
            "range-bucket",
            """{"Version":"2012-10-17","Statement":[{"Effect":"Allow","Principal":"*","Action":["s3:GetObject"],"Resource":["arn:aws:s3:::range-bucket/*"]}]}""",
            CancellationToken.None);

        const string body = "0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZ";
        await cluster.RouterA.PutObjectToExplicitPoolAsync("pool-2", CreatePut("range-bucket", "data.bin", body), null, CancellationToken.None);

        // Request Range GET through Node A for object residing on Node B (pool-2)
        using var req = new HttpRequestMessage(HttpMethod.Get, "/s3/range-bucket/data.bin");
        req.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(10, 19);
        var response = await cluster.ClientA.SendAsync(req);

        Assert.Equal(HttpStatusCode.PartialContent, response.StatusCode);
        Assert.Equal("ABCDEFGHIJ", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task TwoNodeMultiPool_SpecialKeyCharacters_PreservedLosslesslyAcrossPools()
    {
        await using var cluster = await TwoNodeMultiPoolFixture.CreateAsync();

        await cluster.RouterA.CreateBucketAsync("special-keys", CancellationToken.None);
        var trickyKeys = new[]
        {
            "a/../b.txt",
            "/leading/slash.txt",
            "dir//double-slash.txt",
            "space name #1?v=2&x=3.txt"
        };

        foreach (var key in trickyKeys)
        {
            var payload = "payload-for-" + key;
            await cluster.RouterA.PutObjectToExplicitPoolAsync("pool-2", CreatePut("special-keys", key, payload), null, CancellationToken.None);

            // Read back from Node A (cross-pool RPC to Node B) and verify exact key round-trip
            await using var read = await cluster.RouterA.GetObjectAsync("special-keys", key, CancellationToken.None);
            Assert.Equal(payload, await ReadTextAsync(read.Content));
        }

        // Verify "a/../b.txt" was NOT collapsed into "b.txt"
        await Assert.ThrowsAsync<MeansException>(() => cluster.RouterA.HeadObjectAsync("special-keys", "b.txt", CancellationToken.None));
    }

    [Fact]
    public async Task TwoNodeMultiPool_DelimiterPaginationAcrossLargeFolders_DoesNotDropSiblings()
    {
        await using var cluster = await TwoNodeMultiPoolFixture.CreateAsync();

        await cluster.RouterA.CreateBucketAsync("folders", CancellationToken.None);
        // Put 25 objects under folderA/ on pool-1 (more than maxKeys=2!)
        for (var i = 0; i < 25; i++)
        {
            await cluster.RouterA.PutObjectToExplicitPoolAsync(
                "pool-1",
                CreatePut("folders", $"folderA/file-{i:D2}.txt", $"v{i}"),
                null,
                CancellationToken.None);
        }

        // Put sibling folders on pool-2
        await cluster.RouterA.PutObjectToExplicitPoolAsync("pool-2", CreatePut("folders", "folderB/x.txt", "xb"), null, CancellationToken.None);
        await cluster.RouterA.PutObjectToExplicitPoolAsync("pool-2", CreatePut("folders", "folderC/y.txt", "yc"), null, CancellationToken.None);

        var page1 = await cluster.RouterA.ListObjectsAsync(
            "folders",
            new ListObjectsOptions(Prefix: null, Delimiter: "/", ContinuationToken: null, MaxKeys: 2),
            CancellationToken.None);
        Assert.Equal(["folderA/", "folderB/"], page1.CommonPrefixes.ToArray());
        Assert.True(page1.IsTruncated);
        Assert.NotNull(page1.NextContinuationToken);

        var page2 = await cluster.RouterB.ListObjectsAsync(
            "folders",
            new ListObjectsOptions(Prefix: null, Delimiter: "/", ContinuationToken: page1.NextContinuationToken, MaxKeys: 2),
            CancellationToken.None);
        Assert.Equal(["folderC/"], page2.CommonPrefixes.ToArray());
        Assert.False(page2.IsTruncated);
    }

    [Fact]
    public async Task TwoNodeMultiPool_PoolIdMismatchRejected_And_ManualDrainTaskRegistered()
    {
        await using var cluster = await TwoNodeMultiPoolFixture.CreateAsync();

        // Wrong poolId sent to node-a (which owns pool-1) must return 409 Conflict
        using var mismatchReq = new HttpRequestMessage(HttpMethod.Get, "/api/internal/cluster/pools/pool-99/meta?bucket=b&key=k");
        mismatchReq.Headers.Add("x-means-cluster-token", ClusterToken);
        var mismatchResp = await cluster.ClientA.SendAsync(mismatchReq);
        Assert.Equal(HttpStatusCode.Conflict, mismatchResp.StatusCode);

        // BackgroundTaskManager can manually run pool-drain-migration without 404
        var snapshot = await cluster.TaskManagerA.RunTaskAsync(PoolDrainMigrationService.TaskId, CancellationToken.None);
        Assert.Equal(BackgroundTaskStatuses.Succeeded, snapshot.Status);
    }

    private static PutObjectRequest CreatePut(string bucket, string key, string content)
    {
        return new PutObjectRequest(
            bucket,
            key,
            new MemoryStream(Encoding.UTF8.GetBytes(content)),
            "text/plain",
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
            null,
            null);
    }

    private static async Task<string> ReadTextAsync(Stream stream)
    {
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return await reader.ReadToEndAsync();
    }

    private sealed class TwoNodeMultiPoolFixture : IAsyncDisposable
    {
        private readonly string _root;
        private readonly InMemoryMeshHttpClientFactory _meshFactory;
        private readonly NodeWebApplicationFactory _factoryA;
        private readonly NodeWebApplicationFactory _factoryB;

        private TwoNodeMultiPoolFixture(
            string root,
            InMemoryMeshHttpClientFactory meshFactory,
            NodeWebApplicationFactory factoryA,
            NodeWebApplicationFactory factoryB,
            HttpClient clientA,
            HttpClient clientB)
        {
            _root = root;
            _meshFactory = meshFactory;
            _factoryA = factoryA;
            _factoryB = factoryB;
            ClientA = clientA;
            ClientB = clientB;
        }

        public HttpClient ClientA { get; }
        public HttpClient ClientB { get; }

        public XlFsStore StoreA => _factoryA.Services.GetRequiredService<XlFsStore>();
        public XlFsStore StoreB => _factoryB.Services.GetRequiredService<XlFsStore>();
        public ClusterRoutingObjectStore RouterA => _factoryA.Services.GetRequiredService<ClusterRoutingObjectStore>();
        public ClusterRoutingObjectStore RouterB => _factoryB.Services.GetRequiredService<ClusterRoutingObjectStore>();
        public PoolDrainMigrationService DrainA => _factoryA.Services.GetRequiredService<PoolDrainMigrationService>();
        public PoolDrainMigrationService DrainB => _factoryB.Services.GetRequiredService<PoolDrainMigrationService>();
        public IBackgroundTaskManager TaskManagerA => _factoryA.Services.GetRequiredService<IBackgroundTaskManager>();

        public void SetNodeReachable(string endpoint, bool reachable) => _meshFactory.SetReachable(endpoint, reachable);

        public static async Task<TwoNodeMultiPoolFixture> CreateAsync()
        {
            var root = Path.Combine(Path.GetTempPath(), "means-multipool-test-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            var meshFactory = new InMemoryMeshHttpClientFactory();

            var factoryA = new NodeWebApplicationFactory(root, "node-a", "pool-1", "Pool 1 (A)", "http://node-a.local", meshFactory);
            var factoryB = new NodeWebApplicationFactory(root, "node-b", "pool-2", "Pool 2 (B)", "http://node-b.local", meshFactory);

            var clientA = factoryA.CreateClient();
            var clientB = factoryB.CreateClient();
            meshFactory.Register("http://node-a.local", factoryA.Server.CreateHandler());
            meshFactory.Register("http://node-b.local", factoryB.Server.CreateHandler());

            var fixture = new TwoNodeMultiPoolFixture(root, meshFactory, factoryA, factoryB, clientA, clientB);

            // Trigger immediate mesh heartbeat exchange on both nodes so topology is converged.
            await factoryA.Services.GetRequiredService<LocalClusterNodeHeartbeatService>().RefreshNowAsync(CancellationToken.None);
            await factoryB.Services.GetRequiredService<LocalClusterNodeHeartbeatService>().RefreshNowAsync(CancellationToken.None);
            await factoryA.Services.GetRequiredService<LocalClusterNodeHeartbeatService>().RefreshNowAsync(CancellationToken.None);

            return fixture;
        }

        public async ValueTask DisposeAsync()
        {
            ClientA.Dispose();
            ClientB.Dispose();
            await _factoryA.DisposeAsync();
            await _factoryB.DisposeAsync();
            _meshFactory.Dispose();
            try
            {
                if (Directory.Exists(_root))
                {
                    Directory.Delete(_root, recursive: true);
                }
            }
            catch
            {
            }
        }
    }

    private sealed class NodeWebApplicationFactory : WebApplicationFactory<Program>
    {
        private readonly string _nodeRoot;
        private readonly string _nodeId;
        private readonly string _poolId;
        private readonly string _poolName;
        private readonly string _endpoint;
        private readonly InMemoryMeshHttpClientFactory _meshFactory;

        public NodeWebApplicationFactory(
            string testRoot,
            string nodeId,
            string poolId,
            string poolName,
            string endpoint,
            InMemoryMeshHttpClientFactory meshFactory)
        {
            _nodeRoot = Path.Combine(testRoot, nodeId);
            Directory.CreateDirectory(_nodeRoot);
            _nodeId = nodeId;
            _poolId = poolId;
            _poolName = poolName;
            _endpoint = endpoint;
            _meshFactory = meshFactory;
        }

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Development");
            builder.ConfigureAppConfiguration((_, config) =>
            {
                config.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Means:Storage:ObjectsPath"] = Path.Combine(_nodeRoot, "objects"),
                    ["Means:Storage:Disks:0"] = Path.Combine(_nodeRoot, "disk1"),
                    ["Means:Storage:Disks:1"] = null,
                    ["Means:Storage:Disks:2"] = null,
                    ["Means:Storage:Disks:3"] = null,
                    ["Means:Storage:DeploymentId"] = "multipool-test",
                    ["Means:Storage:SetId"] = "set-" + _poolId,
                    ["Means:Storage:ErasureDataShards"] = "1",
                    ["Means:Storage:ErasureParityShards"] = "0",
                    ["Means:Storage:ReplicaCount"] = "1",
                    ["Means:Storage:WriteQuorum"] = "1",
                    ["Means:Storage:ReadQuorum"] = "1",
                    ["Means:Storage:DiskMinAvailableBytesAfterWrite"] = "0",
                    ["Means:Storage:MetaSyncMode"] = "None",
                    ["Means:Cluster:ClusterId"] = "multipool-test-cluster",
                    ["Means:Cluster:ClusterName"] = "Multi-Pool Test Cluster",
                    ["Means:Cluster:NodeId"] = _nodeId,
                    ["Means:Cluster:PoolId"] = _poolId,
                    ["Means:Cluster:PoolName"] = _poolName,
                    ["Means:Cluster:NodeEndpoint"] = _endpoint,
                    ["Means:Cluster:SystemPoolId"] = "pool-1",
                    ["Means:Cluster:PlacementStrategy"] = "FreeSpaceWeighted",
                    ["Means:Cluster:InternalAuthToken"] = ClusterToken,
                    ["Means:Cluster:PeerHeartbeatIntervalSeconds"] = "60",
                    ["Means:Cluster:OfflineAfterSeconds"] = "60",
                    ["Means:Cluster:Pools:0:PoolId"] = "pool-1",
                    ["Means:Cluster:Pools:0:Name"] = "Pool 1 (A)",
                    ["Means:Cluster:Pools:0:Storage:Mode"] = "FullCopy",
                    ["Means:Cluster:Pools:0:Storage:ReplicaCount"] = "1",
                    ["Means:Cluster:Pools:0:Storage:WriteQuorum"] = "1",
                    ["Means:Cluster:Pools:0:Storage:ReadQuorum"] = "1",
                    ["Means:Cluster:Pools:0:Nodes:0:NodeId"] = "node-a",
                    ["Means:Cluster:Pools:0:Nodes:0:Endpoint"] = "http://node-a.local",
                    ["Means:Cluster:Pools:1:PoolId"] = "pool-2",
                    ["Means:Cluster:Pools:1:Name"] = "Pool 2 (B)",
                    ["Means:Cluster:Pools:1:Storage:Mode"] = "FullCopy",
                    ["Means:Cluster:Pools:1:Storage:ReplicaCount"] = "1",
                    ["Means:Cluster:Pools:1:Storage:WriteQuorum"] = "1",
                    ["Means:Cluster:Pools:1:Storage:ReadQuorum"] = "1",
                    ["Means:Cluster:Pools:1:Nodes:0:NodeId"] = "node-b",
                    ["Means:Cluster:Pools:1:Nodes:0:Endpoint"] = "http://node-b.local"
                });
            });
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IClusterHttpClientFactory>();
                services.AddSingleton<IClusterHttpClientFactory>(_meshFactory);
            });
        }
    }

    private sealed class InMemoryMeshHttpClientFactory : IClusterHttpClientFactory, IDisposable
    {
        private readonly ConcurrentDictionary<string, (HttpClient Client, ToggleableHandler Toggle)> _clients = new(StringComparer.OrdinalIgnoreCase);

        public void Register(string endpoint, HttpMessageHandler innerHandler)
        {
            var normalized = endpoint.TrimEnd('/');
            var toggle = new ToggleableHandler(innerHandler);
            var client = new HttpClient(toggle) { BaseAddress = new Uri(normalized + "/") };
            _clients[normalized] = (client, toggle);
        }

        public void SetReachable(string endpoint, bool reachable)
        {
            var normalized = endpoint.TrimEnd('/');
            if (_clients.TryGetValue(normalized, out var entry))
            {
                entry.Toggle.Reachable = reachable;
            }
        }

        public HttpClient GetClient(string nodeEndpoint)
        {
            var normalized = nodeEndpoint.TrimEnd('/');
            if (_clients.TryGetValue(normalized, out var entry))
            {
                return entry.Client;
            }

            throw new HttpRequestException($"No in-memory peer registered for {nodeEndpoint}.");
        }

        public void Dispose()
        {
            foreach (var entry in _clients.Values)
            {
                entry.Client.Dispose();
            }
        }

        private sealed class ToggleableHandler(HttpMessageHandler inner) : DelegatingHandler(inner)
        {
            public volatile bool Reachable = true;

            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                if (!Reachable)
                {
                    throw new HttpRequestException("Simulated peer outage.");
                }

                return base.SendAsync(request, cancellationToken);
            }
        }
    }
}
