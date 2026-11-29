using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using Means.Core;
using Means.Infrastructure.XlFs;
using Means.Protocol.S3;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Console;
using Microsoft.Extensions.Options;

namespace Means.IntegrationTests;

public sealed class DistributedEcAndRebalanceTests
{
    [Fact]
    public async Task EndToEndS3PutHeadGetWithReedSolomon4Plus2CorruptionRecoveryAndStructuredLogging()
    {
        var capture = new CapturingLoggerProvider();
        await using var factory = new EcIntegrationWebApplicationFactory(
            diskCount: 6,
            dataShards: 4,
            parityShards: 2,
            writeQuorum: 4,
            loggingFormat: "Json",
            loggerProvider: capture);

        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://api.means.local")
        });

        // Verify JSON structured console logging is active on the host.
        var consoleOptions = factory.Services.GetRequiredService<IOptions<ConsoleLoggerOptions>>().Value;
        var jsonFormatter = factory.Services.GetRequiredService<IOptions<JsonConsoleFormatterOptions>>().Value;
        Assert.Equal(ConsoleFormatterNames.Json, consoleOptions.FormatterName);
        Assert.True(jsonFormatter.IncludeScopes);
        Assert.True(jsonFormatter.UseUtcTimestamp);

        var credentials = new SigV4SigningCredentials("meansadmin", "meansadminsecret");
        var createBucket = await SendSignedAsync(
            client,
            new HttpRequestMessage(HttpMethod.Put, "https://api.means.local/ec-media"),
            credentials);
        Assert.Equal(HttpStatusCode.OK, createBucket.StatusCode);

        var payload = CreateDeterministicPayload(180 * 1024 + 5, seed: 29);
        var putRequest = new HttpRequestMessage(HttpMethod.Put, "https://api.means.local/ec-media/archive/dataset.bin")
        {
            Content = new ByteArrayContent(payload)
        };
        putRequest.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/octet-stream");
        var putResponse = await SendSignedAsync(client, putRequest, credentials);
        Assert.Equal(HttpStatusCode.OK, putResponse.StatusCode);
        var putRequestId = putResponse.Headers.GetValues("x-amz-request-id").Single();

        var headResponse = await SendSignedAsync(
            client,
            new HttpRequestMessage(HttpMethod.Head, "https://api.means.local/ec-media/archive/dataset.bin"),
            credentials);
        Assert.Equal(HttpStatusCode.OK, headResponse.StatusCode);
        Assert.Equal(payload.Length, headResponse.Content.Headers.ContentLength);
        var headRequestId = headResponse.Headers.GetValues("x-amz-request-id").Single();

        // Confirm on-disk 4+2 Reed-Solomon manifest and shards.
        var manifest = await ReadFirstManifestAsync(factory.Root, 6);
        Assert.Equal("reed-solomon-v1", manifest.Erasure.Algorithm);
        Assert.Equal(4, manifest.Erasure.DataShards);
        Assert.Equal(2, manifest.Erasure.ParityShards);
        var shards = manifest.Parts[0].Shards.OrderBy(s => s.SetIndex).ToArray();
        Assert.Equal(6, shards.Length);

        // Corrupt data shard 0 in-place (bit flip) AND delete data shard 3 (2-shard loss = max parity tolerance).
        var shard0Path = ResolveLocalShardPath(factory.Root, shards[0]);
        var shard0Bytes = await File.ReadAllBytesAsync(shard0Path);
        shard0Bytes[64] ^= 0x5A;
        await File.WriteAllBytesAsync(shard0Path, shard0Bytes);

        var shard3Path = ResolveLocalShardPath(factory.Root, shards[3]);
        File.Delete(shard3Path);

        // End-to-end S3 GET must transparently detect corruption + missing shard and reconstruct exact payload.
        var degradedGet = await SendSignedAsync(
            client,
            new HttpRequestMessage(HttpMethod.Get, "https://api.means.local/ec-media/archive/dataset.bin"),
            credentials);
        Assert.Equal(HttpStatusCode.OK, degradedGet.StatusCode);
        Assert.Equal(payload, await degradedGet.Content.ReadAsByteArrayAsync());
        var getRequestId = degradedGet.Headers.GetValues("x-amz-request-id").Single();

        // Trigger repair to rebuild both corrupted and missing shards on disk.
        var maintenance = factory.Services.GetRequiredService<IStorageMaintenanceOperations>();
        var repaired = await maintenance.RepairQueuedReplicasAsync(100, CancellationToken.None);
        Assert.Equal(1, repaired);
        Assert.True(File.Exists(shard3Path));
        Assert.Equal(shards[0].ChecksumSha256, await ComputeSha256Async(shard0Path));
        Assert.Equal(shards[3].ChecksumSha256, await ComputeSha256Async(shard3Path));

        var scrub = await maintenance.ScrubObjectReplicasAsync(100, CancellationToken.None);
        Assert.Equal(6, scrub.CheckedReplicas);
        Assert.Equal(0, scrub.MissingReplicas);
        Assert.Equal(0, scrub.CorruptReplicas);

        // Verify structured request logs captured all S3 operations with full structured fields.
        var requestLogs = capture.GetByCategory("Means.Http.Requests");
        var putLog = Assert.Single(requestLogs, e => Equals(e.StateProperties["RequestId"], putRequestId));
        Assert.Equal("PUT", putLog.StateProperties["Method"]);
        Assert.Equal("/ec-media/archive/dataset.bin", putLog.StateProperties["Path"]);
        Assert.Equal(200, putLog.StateProperties["StatusCode"]);
        Assert.Equal("ec-media", putLog.StateProperties["S3Bucket"]);
        Assert.Equal("archive/dataset.bin", putLog.StateProperties["S3Key"]);
        Assert.Equal("PutObject", putLog.StateProperties["S3Operation"]);
        Assert.NotNull(putLog.StateProperties["TraceId"]);
        Assert.NotNull(putLog.StateProperties["ClientIp"]);
        Assert.True(Convert.ToDouble(putLog.StateProperties["ElapsedMs"]) >= 0);

        var headLog = Assert.Single(requestLogs, e => Equals(e.StateProperties["RequestId"], headRequestId));
        Assert.Equal("HEAD", headLog.StateProperties["Method"]);
        Assert.Equal("HeadObject", headLog.StateProperties["S3Operation"]);
        Assert.Equal("ec-media", headLog.StateProperties["S3Bucket"]);
        Assert.Equal("archive/dataset.bin", headLog.StateProperties["S3Key"]);

        var getLog = Assert.Single(requestLogs, e => Equals(e.StateProperties["RequestId"], getRequestId));
        Assert.Equal("GET", getLog.StateProperties["Method"]);
        Assert.Equal("GetObject", getLog.StateProperties["S3Operation"]);
        Assert.Equal(200, getLog.StateProperties["StatusCode"]);
    }

    [Fact]
    public async Task EndToEndS3RebalanceMigratesReedSolomonShardsAcrossPoolsAndPreservesS3Reads()
    {
        var planner = new MutablePlacementPlanner(
            ("node-local", "disk-00"),
            ("node-local", "disk-01"),
            ("node-remote", "remote-disk-00"));
        var transport = new InMemoryShardTransport();
        var capture = new CapturingLoggerProvider();

        await using var factory = new EcIntegrationWebApplicationFactory(
            diskCount: 4,
            dataShards: 2,
            parityShards: 1,
            writeQuorum: 2,
            loggingFormat: "Text",
            loggerProvider: capture,
            planner: planner,
            transport: transport);

        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://api.means.local")
        });

        var clusterStore = factory.Services.GetRequiredService<IClusterStore>();
        await RegisterTwoPoolTopologyAsync(clusterStore, factory.Root, localDiskCount: 4, remoteDiskCount: 2);

        var credentials = new SigV4SigningCredentials("meansadmin", "meansadminsecret");
        Assert.Equal(
            HttpStatusCode.OK,
            (await SendSignedAsync(client, new HttpRequestMessage(HttpMethod.Put, "https://api.means.local/rebalance-ec"), credentials)).StatusCode);

        var payload = CreateDeterministicPayload(140 * 1024 + 13, seed: 47);
        var putRequest = new HttpRequestMessage(HttpMethod.Put, "https://api.means.local/rebalance-ec/blob.bin")
        {
            Content = new ByteArrayContent(payload)
        };
        var putResponse = await SendSignedAsync(client, putRequest, credentials);
        Assert.Equal(HttpStatusCode.OK, putResponse.StatusCode);
        var putEtag = putResponse.Headers.ETag?.Tag;

        var before = await ReadFirstManifestAsync(factory.Root, 4);
        Assert.Equal("reed-solomon-v1", before.Erasure.Algorithm);
        Assert.Equal(["disk-00", "disk-01", "remote-disk-00"], before.Parts[0].Shards.OrderBy(s => s.SetIndex).Select(s => s.DiskId).ToArray());

        // Shift placement across disks and pools (local disk-00/disk-01 -> disk-02/disk-03; remote-disk-00 -> remote-disk-01).
        planner.SetPlacements(
            ("node-local", "disk-02"),
            ("node-local", "disk-03"),
            ("node-remote", "remote-disk-01"));

        var maintenance = factory.Services.GetRequiredService<IStorageMaintenanceOperations>();
        var migrated = await maintenance.RebalanceObjectReplicasAsync(100, CancellationToken.None);
        Assert.Equal(1, migrated);

        var after = await ReadFirstManifestAsync(factory.Root, 4);
        Assert.Equal(["disk-02", "disk-03", "remote-disk-01"], after.Parts[0].Shards.OrderBy(s => s.SetIndex).Select(s => s.DiskId).ToArray());
        Assert.False(File.Exists(ResolveLocalShardPath(factory.Root, before.Parts[0].Shards.Single(s => s.SetIndex == 0))));
        Assert.False(transport.HasShard(before.Parts[0].Shards.Single(s => s.SetIndex == 2)));
        Assert.True(transport.HasShard(after.Parts[0].Shards.Single(s => s.SetIndex == 2)));

        // Verify end-to-end S3 HEAD and GET after rebalance.
        var headAfter = await SendSignedAsync(
            client,
            new HttpRequestMessage(HttpMethod.Head, "https://api.means.local/rebalance-ec/blob.bin"),
            credentials);
        Assert.Equal(HttpStatusCode.OK, headAfter.StatusCode);
        Assert.Equal(payload.Length, headAfter.Content.Headers.ContentLength);
        Assert.Equal(putEtag, headAfter.Headers.ETag?.Tag);

        var getAfter = await SendSignedAsync(
            client,
            new HttpRequestMessage(HttpMethod.Get, "https://api.means.local/rebalance-ec/blob.bin"),
            credentials);
        Assert.Equal(HttpStatusCode.OK, getAfter.StatusCode);
        Assert.Equal(payload, await getAfter.Content.ReadAsByteArrayAsync());

        var scrub = await maintenance.ScrubObjectReplicasAsync(100, CancellationToken.None);
        Assert.Equal(3, scrub.CheckedReplicas);
        Assert.Equal(0, scrub.MissingReplicas);
        Assert.Equal(0, scrub.CorruptReplicas);
    }

    private static async Task<HttpResponseMessage> SendSignedAsync(
        HttpClient client,
        HttpRequestMessage request,
        SigV4SigningCredentials credentials,
        string payloadHash = "UNSIGNED-PAYLOAD")
    {
        SigV4RequestSigner.Sign(
            request,
            credentials,
            now: DateTimeOffset.UtcNow,
            payloadHash: payloadHash);
        return await client.SendAsync(request);
    }

    private static async Task RegisterTwoPoolTopologyAsync(IClusterStore store, string root, int localDiskCount, int remoteDiskCount)
    {
        var now = DateTimeOffset.UtcNow;
        var localDisks = Enumerable.Range(0, localDiskCount)
            .Select(i => new StorageDiskRegistration(
                $"disk-{i:D2}",
                "pool-local",
                Path.Combine(root, "disk" + (i + 1)),
                100L * 1024 * 1024 * 1024,
                80L * 1024 * 1024 * 1024,
                StorageDiskStatuses.Online))
            .ToArray();
        var remoteDisks = Enumerable.Range(0, remoteDiskCount)
            .Select(i => new StorageDiskRegistration(
                $"remote-disk-{i:D2}",
                "pool-remote",
                $"/remote/disk{i + 1}",
                100L * 1024 * 1024 * 1024,
                80L * 1024 * 1024 * 1024,
                StorageDiskStatuses.Online))
            .ToArray();

        await store.RegisterNodeAsync(new ClusterNodeRegistration(
            "ec-integration-cluster",
            "EC Integration Cluster",
            "node-local",
            "node-local.test",
            "http://node-local.test",
            "pool-local",
            "Local Pool",
            localDisks,
            now,
            "zone-a"), CancellationToken.None);

        await store.RegisterNodeAsync(new ClusterNodeRegistration(
            "ec-integration-cluster",
            "EC Integration Cluster",
            "node-remote",
            "node-remote.test",
            "http://node-remote.test",
            "pool-remote",
            "Remote Pool",
            remoteDisks,
            now,
            "zone-b"), CancellationToken.None);
    }

    private static byte[] CreateDeterministicPayload(int length, int seed)
    {
        var bytes = new byte[length];
        for (var i = 0; i < bytes.Length; i++)
        {
            bytes[i] = (byte)((i * 29 + seed * 19 + (i >> 7)) & 0xFF);
        }

        return bytes;
    }

    private static async Task<XlObjectManifest> ReadFirstManifestAsync(string root, int diskCount)
    {
        for (var i = 1; i <= diskCount; i++)
        {
            var objectsDir = Path.Combine(root, "disk" + i, "objects");
            if (!Directory.Exists(objectsDir))
            {
                continue;
            }

            foreach (var file in Directory.EnumerateFiles(objectsDir, "xl.meta", SearchOption.AllDirectories))
            {
                var manifest = JsonSerializer.Deserialize<XlObjectManifest>(await File.ReadAllTextAsync(file));
                if (manifest is not null)
                {
                    return manifest;
                }
            }
        }

        throw new InvalidOperationException("No xl.meta manifest found.");
    }

    private static string ResolveLocalShardPath(string root, XlShardManifest shard)
    {
        var diskNumber = int.Parse(shard.DiskId["disk-".Length..]) + 1;
        return Path.Combine(root, "disk" + diskNumber, shard.RelativePath);
    }

    private static async Task<string> ComputeSha256Async(string path)
    {
        var bytes = await File.ReadAllBytesAsync(path);
        return Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
    }

    private sealed class EcIntegrationWebApplicationFactory(
        int diskCount,
        int dataShards,
        int parityShards,
        int writeQuorum,
        string loggingFormat,
        CapturingLoggerProvider loggerProvider,
        IObjectPlacementPlanner? planner = null,
        IClusterShardTransport? transport = null)
        : WebApplicationFactory<Program>
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "means-ec-int-tests", Guid.NewGuid().ToString("N"));

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.ConfigureLogging(logging =>
            {
                logging.AddProvider(loggerProvider);
            });

            builder.ConfigureServices(services =>
            {
                if (planner is not null)
                {
                    services.Replace(ServiceDescriptor.Singleton<IObjectPlacementPlanner>(planner));
                }

                if (transport is not null)
                {
                    services.Replace(ServiceDescriptor.Singleton<IClusterShardTransport>(transport));
                }
            });
        }

        protected override IHost CreateHost(IHostBuilder builder)
        {
            builder.ConfigureAppConfiguration(configuration =>
            {
                var settings = new Dictionary<string, string?>
                {
                    ["Means:Storage:ObjectsPath"] = Path.Combine(Root, "objects"),
                    ["Means:Storage:DeploymentId"] = "ec-int-" + Guid.NewGuid().ToString("N"),
                    ["Means:Storage:SetId"] = "set-1",
                    ["Means:Storage:ErasureDataShards"] = dataShards.ToString(),
                    ["Means:Storage:ErasureParityShards"] = parityShards.ToString(),
                    ["Means:Storage:WriteQuorum"] = writeQuorum.ToString(),
                    ["Means:Storage:ReadQuorum"] = "1",
                    ["Means:Storage:VerifyChecksumOnRead"] = "true",
                    ["Means:Storage:DiskMinAvailableBytesAfterWrite"] = "0",
                    ["Means:Storage:DiskMinAvailablePercentAfterWrite"] = "0",
                    ["Means:Storage:DefaultAccessKey"] = "meansadmin",
                    ["Means:Storage:DefaultSecretKey"] = "meansadminsecret",
                    ["Means:S3:ServiceHost"] = "api.means.local",
                    ["Means:S3:DomainSuffix"] = "means.local",
                    ["Means:RateLimits:Enabled"] = "false",
                    ["Means:Logging:Format"] = loggingFormat,
                    ["Means:Logging:IncludeScopes"] = "true",
                    ["Means:Logging:LogRequests"] = "true",
                    ["Means:Logging:UseUtcTimestamp"] = "true"
                };

                for (var i = 0; i < diskCount; i++)
                {
                    settings[$"Means:Storage:Disks:{i}"] = Path.Combine(Root, "disk" + (i + 1));
                }

                configuration.AddInMemoryCollection(settings);
            });

            return base.CreateHost(builder);
        }

        public override async ValueTask DisposeAsync()
        {
            await base.DisposeAsync();
            try
            {
                if (Directory.Exists(Root))
                {
                    Directory.Delete(Root, recursive: true);
                }
            }
            catch
            {
            }
        }
    }

    private sealed class MutablePlacementPlanner(params (string NodeId, string DiskId)[] initial) : IObjectPlacementPlanner
    {
        private (string NodeId, string DiskId)[] _placements = initial;

        public void SetPlacements(params (string NodeId, string DiskId)[] placements) => _placements = placements;

        public ObjectPlacementPlan PlanPlacement(ObjectPlacementRequest request, ClusterTopology topology)
        {
            var replicas = _placements
                .Take(request.ReplicaCount)
                .Select((target, index) =>
                {
                    var node = topology.Nodes.Single(n => n.NodeId == target.NodeId);
                    var disk = node.Disks.Single(d => d.DiskId == target.DiskId);
                    return new ObjectPlacementReplica(index, node.NodeId, disk.DiskId, disk.PoolId, disk.MountPath);
                })
                .ToArray();
            return new ObjectPlacementPlan(request.BucketName, request.ObjectKey, request.VersionId, replicas);
        }
    }

    private sealed class InMemoryShardTransport : IClusterShardTransport
    {
        private readonly ConcurrentDictionary<string, byte[]> _shards = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, byte[]> _manifests = new(StringComparer.Ordinal);

        public bool Enabled => true;

        public bool HasShard(XlShardManifest shard) => _shards.ContainsKey(Key(shard.DiskId, shard.RelativePath));

        public async Task<ClusterShardWriteResult> WriteShardAsync(
            ClusterNodeInfo node,
            string diskId,
            string relativePath,
            Stream content,
            long contentLength,
            string checksumSha256,
            CancellationToken cancellationToken)
        {
            using var ms = new MemoryStream();
            await content.CopyToAsync(ms, cancellationToken);
            var bytes = ms.ToArray();
            _shards[Key(diskId, relativePath)] = bytes;
            var hash = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
            return new ClusterShardWriteResult(diskId, relativePath, bytes.Length, hash);
        }

        public Task<ClusterShardReadResult> OpenShardAsync(ClusterNodeInfo node, string diskId, string relativePath, CancellationToken cancellationToken)
        {
            if (!_shards.TryGetValue(Key(diskId, relativePath), out var bytes))
            {
                throw new MeansException(MeansErrorCodes.NoSuchKey, "Shard missing.", 404);
            }

            return Task.FromResult(new ClusterShardReadResult(diskId, relativePath, bytes.Length, new MemoryStream(bytes, writable: false)));
        }

        public Task<ClusterShardStatResult> StatShardAsync(ClusterNodeInfo node, string diskId, string relativePath, CancellationToken cancellationToken)
        {
            if (!_shards.TryGetValue(Key(diskId, relativePath), out var bytes))
            {
                throw new MeansException(MeansErrorCodes.NoSuchKey, "Shard missing.", 404);
            }

            var hash = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
            return Task.FromResult(new ClusterShardStatResult(diskId, relativePath, bytes.Length, hash));
        }

        public Task<bool> DeleteShardAsync(ClusterNodeInfo node, string diskId, string relativePath, CancellationToken cancellationToken) =>
            Task.FromResult(_shards.TryRemove(Key(diskId, relativePath), out _));

        public async Task<ClusterShardWriteResult> WriteManifestAsync(
            ClusterNodeInfo node,
            string diskId,
            string relativePath,
            Stream content,
            long contentLength,
            string checksumSha256,
            CancellationToken cancellationToken)
        {
            using var ms = new MemoryStream();
            await content.CopyToAsync(ms, cancellationToken);
            var bytes = ms.ToArray();
            _manifests[Key(diskId, relativePath)] = bytes;
            var hash = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
            return new ClusterShardWriteResult(diskId, relativePath, bytes.Length, hash);
        }

        public Task<ClusterShardReadResult> OpenManifestAsync(ClusterNodeInfo node, string diskId, string relativePath, CancellationToken cancellationToken)
        {
            if (!_manifests.TryGetValue(Key(diskId, relativePath), out var bytes))
            {
                throw new MeansException(MeansErrorCodes.NoSuchKey, "Manifest missing.", 404);
            }

            return Task.FromResult(new ClusterShardReadResult(diskId, relativePath, bytes.Length, new MemoryStream(bytes, writable: false)));
        }

        public Task<ClusterShardStatResult> StatManifestAsync(ClusterNodeInfo node, string diskId, string relativePath, CancellationToken cancellationToken)
        {
            if (!_manifests.TryGetValue(Key(diskId, relativePath), out var bytes))
            {
                throw new MeansException(MeansErrorCodes.NoSuchKey, "Manifest missing.", 404);
            }

            var hash = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
            return Task.FromResult(new ClusterShardStatResult(diskId, relativePath, bytes.Length, hash));
        }

        public Task<bool> DeleteManifestAsync(ClusterNodeInfo node, string diskId, string relativePath, CancellationToken cancellationToken) =>
            Task.FromResult(_manifests.TryRemove(Key(diskId, relativePath), out _));

        private static string Key(string diskId, string relativePath) =>
            diskId + "|" + relativePath.Replace('\\', '/');
    }

    private sealed class CapturingLoggerProvider : ILoggerProvider
    {
        private readonly ConcurrentQueue<CapturedLogEntry> _entries = new();

        public IReadOnlyList<CapturedLogEntry> GetByCategory(string category) =>
            _entries.Where(e => string.Equals(e.Category, category, StringComparison.Ordinal)).ToArray();

        public ILogger CreateLogger(string categoryName) => new CapturingLogger(categoryName, _entries);

        public void Dispose()
        {
        }

        private sealed class CapturingLogger(string category, ConcurrentQueue<CapturedLogEntry> entries) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                var props = new Dictionary<string, object?>(StringComparer.Ordinal);
                if (state is IEnumerable<KeyValuePair<string, object?>> pairs)
                {
                    foreach (var pair in pairs)
                    {
                        props[pair.Key] = pair.Value;
                    }
                }

                entries.Enqueue(new CapturedLogEntry(category, logLevel, formatter(state, exception), props));
            }
        }
    }

    private sealed record CapturedLogEntry(
        string Category,
        LogLevel Level,
        string Message,
        Dictionary<string, object?> StateProperties);
}
