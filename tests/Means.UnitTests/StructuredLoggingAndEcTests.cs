using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Means.Configuration;
using Means.Core;
using Means.Infrastructure.XlFs;
using Means.Middleware;
using Means.Protocol.S3;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Console;
using Microsoft.Extensions.Options;

namespace Means.UnitTests;

public sealed class StructuredLoggingAndEcTests
{
    [Fact]
    public void ConfigureMeansConsoleLoggingSelectsJsonAndTextFormatters()
    {
        var defaults = new LoggingOptions();
        Assert.Equal("Text", defaults.Format);
        Assert.True(defaults.IncludeScopes);
        Assert.True(defaults.LogRequests);
        Assert.True(defaults.UseUtcTimestamp);
        Assert.False(defaults.IsJsonFormat);

        var jsonConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Means:Logging:Format"] = "Json",
                ["Means:Logging:IncludeScopes"] = "true",
                ["Means:Logging:LogRequests"] = "true",
                ["Means:Logging:UseUtcTimestamp"] = "true"
            })
            .Build();

        using (var jsonProvider = BuildLoggingServices(jsonConfig))
        {
            var loggingOptions = jsonProvider.GetRequiredService<IOptions<LoggingOptions>>().Value;
            var consoleOptions = jsonProvider.GetRequiredService<IOptions<ConsoleLoggerOptions>>().Value;
            var jsonFormatter = jsonProvider.GetRequiredService<IOptions<JsonConsoleFormatterOptions>>().Value;

            Assert.True(loggingOptions.IsJsonFormat);
            Assert.Equal(ConsoleFormatterNames.Json, consoleOptions.FormatterName);
            Assert.True(jsonFormatter.IncludeScopes);
            Assert.True(jsonFormatter.UseUtcTimestamp);
            Assert.Equal("O", jsonFormatter.TimestampFormat);
        }

        var textConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Means:Logging:Format"] = "Text",
                ["Means:Logging:IncludeScopes"] = "false",
                ["Means:Logging:LogRequests"] = "false",
                ["Means:Logging:UseUtcTimestamp"] = "false"
            })
            .Build();

        using (var textProvider = BuildLoggingServices(textConfig))
        {
            var loggingOptions = textProvider.GetRequiredService<IOptions<LoggingOptions>>().Value;
            var consoleOptions = textProvider.GetRequiredService<IOptions<ConsoleLoggerOptions>>().Value;
            var simpleFormatter = textProvider.GetRequiredService<IOptions<SimpleConsoleFormatterOptions>>().Value;

            Assert.False(loggingOptions.IsJsonFormat);
            Assert.False(loggingOptions.LogRequests);
            Assert.Equal(ConsoleFormatterNames.Simple, consoleOptions.FormatterName);
            Assert.False(simpleFormatter.IncludeScopes);
            Assert.False(simpleFormatter.UseUtcTimestamp);
            Assert.True(simpleFormatter.SingleLine);
        }
    }

    [Fact]
    public async Task StructuredRequestLoggingMiddlewareEmitsStructuredFieldsAndScopeForS3Request()
    {
        var capture = new CapturingLoggerProvider();
        using var services = BuildMiddlewareServices(capture, new LoggingOptions
        {
            Format = "Json",
            IncludeScopes = true,
            LogRequests = true,
            UseUtcTimestamp = true
        });

        var app = new ApplicationBuilder(services);
        app.UseMeansStructuredRequestLogging();
        app.Run(context =>
        {
            var downstreamLogger = context.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("Downstream.Test");
            downstreamLogger.LogInformation("Inside S3 handler");
            context.Response.Headers["x-amz-request-id"] = "req-s3-12345";
            context.Response.StatusCode = StatusCodes.Status200OK;
            return Task.CompletedTask;
        });

        var pipeline = app.Build();
        var httpContext = new DefaultHttpContext
        {
            RequestServices = services,
            TraceIdentifier = "trace-fallback-01"
        };
        httpContext.Request.Method = HttpMethods.Put;
        httpContext.Request.Host = new HostString("api.means.local");
        httpContext.Request.Path = "/photos/album/cat.jpg";
        httpContext.Connection.RemoteIpAddress = IPAddress.Parse("10.20.30.40");

        using var activity = new Activity("test-s3-request").Start();
        await pipeline(httpContext);

        var downstreamEntry = Assert.Single(capture.Entries, entry => entry.Category == "Downstream.Test");
        var scopeMap = downstreamEntry.ScopeProperties;
        Assert.Equal("trace-fallback-01", scopeMap["RequestId"]);
        Assert.Equal(activity.TraceId.ToString(), scopeMap["TraceId"]);
        Assert.Equal("PUT", scopeMap["Method"]);
        Assert.Equal("/photos/album/cat.jpg", scopeMap["Path"]);
        Assert.Equal("10.20.30.40", scopeMap["ClientIp"]);
        Assert.Equal("photos", scopeMap["S3Bucket"]);
        Assert.Equal("album/cat.jpg", scopeMap["S3Key"]);
        Assert.Equal("PutObject", scopeMap["S3Operation"]);

        var requestEntry = Assert.Single(capture.Entries, entry => entry.Category == "Means.Http.Requests");
        Assert.Equal(LogLevel.Information, requestEntry.Level);
        Assert.Equal("req-s3-12345", requestEntry.StateProperties["RequestId"]);
        Assert.Equal(activity.TraceId.ToString(), requestEntry.StateProperties["TraceId"]);
        Assert.Equal("PUT", requestEntry.StateProperties["Method"]);
        Assert.Equal("/photos/album/cat.jpg", requestEntry.StateProperties["Path"]);
        Assert.Equal(200, requestEntry.StateProperties["StatusCode"]);
        Assert.True(Convert.ToDouble(requestEntry.StateProperties["ElapsedMs"]) >= 0);
        Assert.Equal("10.20.30.40", requestEntry.StateProperties["ClientIp"]);
        Assert.Equal("photos", requestEntry.StateProperties["S3Bucket"]);
        Assert.Equal("album/cat.jpg", requestEntry.StateProperties["S3Key"]);
        Assert.Equal("PutObject", requestEntry.StateProperties["S3Operation"]);
    }

    [Fact]
    public async Task StructuredRequestLoggingMiddlewareHandlesDisabledModeVirtualHostedAndExceptions()
    {
        var disabledCapture = new CapturingLoggerProvider();
        using (var services = BuildMiddlewareServices(disabledCapture, new LoggingOptions { LogRequests = false }))
        {
            var app = new ApplicationBuilder(services);
            app.UseMeansStructuredRequestLogging();
            app.Run(context =>
            {
                context.Response.StatusCode = StatusCodes.Status204NoContent;
                return Task.CompletedTask;
            });

            var context = new DefaultHttpContext { RequestServices = services };
            context.Request.Method = HttpMethods.Get;
            context.Request.Path = "/api/console/health";
            await app.Build()(context);

            Assert.Empty(disabledCapture.Entries);
        }

        var capture = new CapturingLoggerProvider();
        using (var services = BuildMiddlewareServices(capture, new LoggingOptions { LogRequests = true, IncludeScopes = true }))
        {
            var app = new ApplicationBuilder(services);
            app.UseMeansStructuredRequestLogging();
            app.Run(context =>
            {
                if (context.Request.Path == "/boom")
                {
                    throw new InvalidOperationException("simulated failure");
                }

                context.Response.StatusCode = context.Request.Path.StartsWithSegments("/api/console")
                    ? StatusCodes.Status200OK
                    : StatusCodes.Status404NotFound;
                return Task.CompletedTask;
            });
            var pipeline = app.Build();

            // Non-S3 console path should leave S3 fields null.
            var consoleContext = new DefaultHttpContext { RequestServices = services, TraceIdentifier = "console-1" };
            consoleContext.Request.Method = HttpMethods.Get;
            consoleContext.Request.Host = new HostString("api.means.local");
            consoleContext.Request.Path = "/api/console/cluster";
            await pipeline(consoleContext);

            // Virtual-hosted S3 GET returning 404 should log at Warning with S3 fields populated.
            var s3Context = new DefaultHttpContext { RequestServices = services, TraceIdentifier = "s3-vh-1" };
            s3Context.Request.Method = HttpMethods.Get;
            s3Context.Request.Host = new HostString("media.means.local");
            s3Context.Request.Path = "/clips/intro.mp4";
            await pipeline(s3Context);

            // Unhandled exception should log at Error with StatusCode=500 and rethrow.
            var boomContext = new DefaultHttpContext { RequestServices = services, TraceIdentifier = "boom-1" };
            boomContext.Request.Method = HttpMethods.Post;
            boomContext.Request.Host = new HostString("api.means.local");
            boomContext.Request.Path = "/boom";
            await Assert.ThrowsAsync<InvalidOperationException>(() => pipeline(boomContext));

            Assert.Equal(3, capture.Entries.Count);

            var consoleLog = capture.Entries[0];
            Assert.Equal(LogLevel.Information, consoleLog.Level);
            Assert.Null(consoleLog.StateProperties["S3Bucket"]);
            Assert.Null(consoleLog.StateProperties["S3Key"]);
            Assert.Null(consoleLog.StateProperties["S3Operation"]);

            var s3Log = capture.Entries[1];
            Assert.Equal(LogLevel.Warning, s3Log.Level);
            Assert.Equal(404, s3Log.StateProperties["StatusCode"]);
            Assert.Equal("media", s3Log.StateProperties["S3Bucket"]);
            Assert.Equal("clips/intro.mp4", s3Log.StateProperties["S3Key"]);
            Assert.Equal("GetObject", s3Log.StateProperties["S3Operation"]);

            var errorLog = capture.Entries[2];
            Assert.Equal(LogLevel.Error, errorLog.Level);
            Assert.Equal(500, errorLog.StateProperties["StatusCode"]);
            Assert.IsType<InvalidOperationException>(errorLog.Exception);
        }
    }

    [Fact]
    public async Task ReedSolomon4Plus2RecoversFromEveryTwoShardLossCombinationAndRepairsOnDisk()
    {
        var root = CreateTempRoot();
        try
        {
            await using var store = CreateLocalStore(root, diskCount: 6, dataShards: 4, parityShards: 2, verifyChecksumOnRead: true);
            await store.CreateBucketAsync("ec42", CancellationToken.None);

            // Non-multiple of 4 length exercises zero-padding on final data shard.
            var payload = CreateDeterministicPayload(200 * 1024 + 7, seed: 13);
            await store.PutObjectAsync(new PutObjectRequest(
                "ec42",
                "dataset.bin",
                new MemoryStream(payload),
                "application/octet-stream",
                new Dictionary<string, string>(),
                null,
                null), CancellationToken.None);

            var manifest = await ReadFirstManifestAsync(root, 6);
            Assert.Equal("reed-solomon-v1", manifest.Erasure.Algorithm);
            Assert.Equal(4, manifest.Erasure.DataShards);
            Assert.Equal(2, manifest.Erasure.ParityShards);
            var shards = manifest.Parts[0].Shards.OrderBy(s => s.SetIndex).ToArray();
            Assert.Equal(6, shards.Length);

            // Exhaustively verify all C(6, 2) = 15 two-shard loss pairs:
            // data+data, data+parity, and parity+parity.
            for (var first = 0; first < 6; first++)
            {
                for (var second = first + 1; second < 6; second++)
                {
                    var pathA = ResolveLocalShardPath(root, shards[first]);
                    var pathB = ResolveLocalShardPath(root, shards[second]);
                    File.Delete(pathA);
                    File.Delete(pathB);

                    await using (var data = await store.GetObjectAsync("ec42", "dataset.bin", CancellationToken.None))
                    {
                        using var ms = new MemoryStream();
                        await data.Content.CopyToAsync(ms);
                        Assert.Equal(payload, ms.ToArray());
                    }

                    // For parity-only losses, read fast-path doesn't inspect parity; consistency/scrub enqueues repair.
                    var consistency = await store.CheckMetadataConsistencyAsync(repair: true, 100, CancellationToken.None);
                    Assert.Equal(2, consistency.MissingReplicaFileCount);

                    var repaired = await store.RepairQueuedReplicasAsync(100, CancellationToken.None);
                    Assert.Equal(1, repaired);
                    Assert.True(File.Exists(pathA));
                    Assert.True(File.Exists(pathB));
                    Assert.Equal(shards[first].ChecksumSha256, await ComputeSha256Async(pathA));
                    Assert.Equal(shards[second].ChecksumSha256, await ComputeSha256Async(pathB));
                }
            }

            var scrub = await store.ScrubObjectReplicasAsync(100, CancellationToken.None);
            Assert.Equal(6, scrub.CheckedReplicas);
            Assert.Equal(0, scrub.MissingReplicas);
            Assert.Equal(0, scrub.CorruptReplicas);
        }
        finally
        {
            DeleteTempRoot(root);
        }
    }

    [Fact]
    public async Task ReedSolomon5Plus3CauchyMdsRecoversThreeLostShardsIncluding124Subset()
    {
        var root = CreateTempRoot();
        try
        {
            await using var store = CreateLocalStore(root, diskCount: 8, dataShards: 5, parityShards: 3, verifyChecksumOnRead: true);
            await store.CreateBucketAsync("ec53", CancellationToken.None);

            var payload = CreateDeterministicPayload(160 * 1024 + 3, seed: 37);
            await store.PutObjectAsync(new PutObjectRequest(
                "ec53",
                "cauchy.bin",
                new MemoryStream(payload),
                "application/octet-stream",
                new Dictionary<string, string>(),
                null,
                null), CancellationToken.None);

            var manifest = await ReadFirstManifestAsync(root, 8);
            var shards = manifest.Parts[0].Shards.OrderBy(s => s.SetIndex).ToArray();
            Assert.Equal(8, shards.Length);

            // Losing data shards {1, 2, 4} is singular under naive Vandermonde [I; V] in GF(2^8),
            // and must succeed cleanly with our Cauchy MDS matrix.
            int[] lost = [1, 2, 4];
            foreach (var index in lost)
            {
                File.Delete(ResolveLocalShardPath(root, shards[index]));
            }

            await using (var data = await store.GetObjectAsync("ec53", "cauchy.bin", CancellationToken.None))
            {
                using var ms = new MemoryStream();
                await data.Content.CopyToAsync(ms);
                Assert.Equal(payload, ms.ToArray());
            }

            var repaired = await store.RepairQueuedReplicasAsync(100, CancellationToken.None);
            Assert.Equal(1, repaired);

            foreach (var index in lost)
            {
                var path = ResolveLocalShardPath(root, shards[index]);
                Assert.True(File.Exists(path));
                Assert.Equal(shards[index].ChecksumSha256, await ComputeSha256Async(path));
            }
        }
        finally
        {
            DeleteTempRoot(root);
        }
    }

    [Fact]
    public async Task ReedSolomonDetectsCorruptedAndTruncatedShardsReconstructsAndRepairs()
    {
        var root = CreateTempRoot();
        try
        {
            var payload = CreateDeterministicPayload(128 * 1024 + 19, seed: 53);
            string shard2Path;

            await using (var store = CreateLocalStore(root, diskCount: 6, dataShards: 4, parityShards: 2, verifyChecksumOnRead: true))
            {
                await store.CreateBucketAsync("corrupt", CancellationToken.None);
                await store.PutObjectAsync(new PutObjectRequest(
                    "corrupt",
                    "integrity.bin",
                    new MemoryStream(payload),
                    "application/octet-stream",
                    new Dictionary<string, string>(),
                    null,
                    null), CancellationToken.None);

                var manifest = await ReadFirstManifestAsync(root, 6);
                var shards = manifest.Parts[0].Shards.OrderBy(s => s.SetIndex).ToArray();

                // Corrupt shard 0 in-place (bit flip, same length) and truncate shard 2.
                var shard0Path = ResolveLocalShardPath(root, shards[0]);
                var shard0Bytes = await File.ReadAllBytesAsync(shard0Path);
                shard0Bytes[123] ^= 0xFF;
                await File.WriteAllBytesAsync(shard0Path, shard0Bytes);

                shard2Path = ResolveLocalShardPath(root, shards[2]);
                await File.WriteAllBytesAsync(shard2Path, [1, 2, 3]);

                await using (var data = await store.GetObjectAsync("corrupt", "integrity.bin", CancellationToken.None))
                {
                    using var ms = new MemoryStream();
                    await data.Content.CopyToAsync(ms);
                    Assert.Equal(payload, ms.ToArray());
                }

                var repaired = await store.RepairQueuedReplicasAsync(100, CancellationToken.None);
                Assert.Equal(1, repaired);
                Assert.Equal(shards[0].ChecksumSha256, await ComputeSha256Async(shard0Path));
                Assert.Equal(shards[2].ChecksumSha256, await ComputeSha256Async(shard2Path));
            }

            // Also verify truncated local shard is detected and reconstructed even when VerifyChecksumOnRead=false.
            await using var fastStore = CreateLocalStore(root, diskCount: 6, dataShards: 4, parityShards: 2, verifyChecksumOnRead: false);
            await File.WriteAllBytesAsync(shard2Path, [9, 8]);
            await using (var data = await fastStore.GetObjectAsync("corrupt", "integrity.bin", CancellationToken.None))
            {
                using var ms = new MemoryStream();
                await data.Content.CopyToAsync(ms);
                Assert.Equal(payload, ms.ToArray());
            }

            // Corrupting a single xl.meta replica must fall back to remaining healthy disks.
            var manifestOnDisk1 = Directory.EnumerateFiles(Path.Combine(root, "disk1", "objects"), "xl.meta", SearchOption.AllDirectories).Single();
            await File.WriteAllTextAsync(manifestOnDisk1, "{not-valid-json");
            await using (var data = await fastStore.GetObjectAsync("corrupt", "integrity.bin", CancellationToken.None))
            {
                using var ms = new MemoryStream();
                await data.Content.CopyToAsync(ms);
                Assert.Equal(payload, ms.ToArray());
            }

            var repairedAfterCorruptManifest = await fastStore.RepairQueuedReplicasAsync(100, CancellationToken.None);
            Assert.Equal(1, repairedAfterCorruptManifest);
            var parsedManifest = JsonSerializer.Deserialize<XlObjectManifest>(await File.ReadAllTextAsync(manifestOnDisk1));
            Assert.NotNull(parsedManifest);
        }
        finally
        {
            DeleteTempRoot(root);
        }
    }

    [Fact]
    public async Task ReedSolomonFailsWhenLossesExceedParityTolerance()
    {
        var root = CreateTempRoot();
        try
        {
            await using var store = CreateLocalStore(root, diskCount: 6, dataShards: 4, parityShards: 2, verifyChecksumOnRead: true);
            await store.CreateBucketAsync("ec-loss", CancellationToken.None);

            var payload = CreateDeterministicPayload(64 * 1024 + 5, seed: 71);
            await store.PutObjectAsync(new PutObjectRequest(
                "ec-loss",
                "too-many-losses.bin",
                new MemoryStream(payload),
                "application/octet-stream",
                new Dictionary<string, string>(),
                null,
                null), CancellationToken.None);

            var manifest = await ReadFirstManifestAsync(root, 6);
            var shards = manifest.Parts[0].Shards.OrderBy(s => s.SetIndex).ToArray();
            File.Delete(ResolveLocalShardPath(root, shards[0]));
            File.Delete(ResolveLocalShardPath(root, shards[1]));
            File.Delete(ResolveLocalShardPath(root, shards[4]));

            var error = await Assert.ThrowsAsync<MeansException>(() => store.GetObjectAsync("ec-loss", "too-many-losses.bin", CancellationToken.None));
            Assert.Equal(404, error.StatusCode);

            var repaired = await store.RepairQueuedReplicasAsync(100, CancellationToken.None);
            Assert.Equal(0, repaired);
        }
        finally
        {
            DeleteTempRoot(root);
        }
    }

    [Fact]
    public async Task RebalanceMigratesFullCopyReplicasAcrossPoolsAndPreservesIntegrity()
    {
        var root = CreateTempRoot();
        var transport = new TestClusterShardTransport();
        var planner = new MutablePlacementPlanner(
            ("node-a", "disk-00"),
            ("node-a", "disk-01"),
            ("node-b", "remote-disk-00"));
        try
        {
            await using var store = CreateDistributedStore(root, diskCount: 3, dataShards: 1, parityShards: 0, writeQuorum: 2, planner, transport);
            await store.CreateBucketAsync("fullcopy", CancellationToken.None);
            await RegisterTwoPoolTopologyAsync(store, root, localDiskCount: 3, remoteDiskCount: 3);

            var payload = CreateDeterministicPayload(192 * 1024 + 11, seed: 91);
            await store.PutObjectAsync(new PutObjectRequest(
                "fullcopy",
                "archive.tar",
                new MemoryStream(payload),
                "application/octet-stream",
                new Dictionary<string, string>(),
                null,
                null), CancellationToken.None);

            var before = await ReadFirstManifestAsync(root, 3);
            Assert.Equal("full-copy-v1", before.Erasure.Algorithm);
            Assert.Equal(["disk-00", "disk-01", "remote-disk-00"], before.Parts[0].Shards.Select(s => s.DiskId).OrderBy(id => id).ToArray());

            // Move replicas across pools/disks: drop disk-00 and remote-disk-00, migrate to disk-02 and remote-disk-01.
            planner.SetPlacements(
                ("node-a", "disk-01"),
                ("node-a", "disk-02"),
                ("node-b", "remote-disk-01"));

            var migrated = await store.RebalanceObjectReplicasAsync(100, CancellationToken.None);
            Assert.Equal(1, migrated);

            var after = await ReadFirstManifestAsync(root, 3);
            Assert.Equal(["disk-01", "disk-02", "remote-disk-01"], after.Parts[0].Shards.Select(s => s.DiskId).OrderBy(id => id).ToArray());

            var removedLocalShard = before.Parts[0].Shards.Single(s => s.DiskId == "disk-00");
            var removedRemoteShard = before.Parts[0].Shards.Single(s => s.DiskId == "remote-disk-00");
            Assert.False(File.Exists(ResolveLocalShardPath(root, removedLocalShard)));
            Assert.False(transport.HasShard(removedRemoteShard));

            var newRemoteShard = after.Parts[0].Shards.Single(s => s.DiskId == "remote-disk-01");
            Assert.True(transport.HasShard(newRemoteShard));

            await using (var data = await store.GetObjectAsync("fullcopy", "archive.tar", CancellationToken.None))
            {
                using var ms = new MemoryStream();
                await data.Content.CopyToAsync(ms);
                Assert.Equal(payload, ms.ToArray());
            }

            var scrub = await store.ScrubObjectReplicasAsync(100, CancellationToken.None);
            Assert.Equal(3, scrub.CheckedReplicas);
            Assert.Equal(0, scrub.MissingReplicas);
            Assert.Equal(0, scrub.CorruptReplicas);
        }
        finally
        {
            DeleteTempRoot(root);
        }
    }

    [Fact]
    public async Task RebalanceMigratesReedSolomonSingleAndMultipartObjectsAcrossPools()
    {
        var root = CreateTempRoot();
        var transport = new TestClusterShardTransport();
        var planner = new MutablePlacementPlanner(
            ("node-a", "disk-00"),
            ("node-a", "disk-01"),
            ("node-a", "disk-02"),
            ("node-b", "remote-disk-00"),
            ("node-b", "remote-disk-01"),
            ("node-b", "remote-disk-02"));
        try
        {
            await using var store = CreateDistributedStore(root, diskCount: 4, dataShards: 4, parityShards: 2, writeQuorum: 4, planner, transport);
            await store.CreateBucketAsync("ec-rebalance", CancellationToken.None);
            await RegisterTwoPoolTopologyAsync(store, root, localDiskCount: 4, remoteDiskCount: 4);

            var singlePayload = CreateDeterministicPayload(150 * 1024 + 9, seed: 101);
            await store.PutObjectAsync(new PutObjectRequest(
                "ec-rebalance",
                "single.bin",
                new MemoryStream(singlePayload),
                "application/octet-stream",
                new Dictionary<string, string>(),
                null,
                null), CancellationToken.None);

            // Multipart 4+2 EC object: ensures per-part shard relative paths are preserved during rebalance.
            var upload = await store.InitiateMultipartUploadAsync(new InitiateMultipartUploadRequest(
                "ec-rebalance",
                "multipart.bin",
                "application/octet-stream",
                new Dictionary<string, string>(),
                null,
                null), CancellationToken.None);
            var part1Bytes = CreateDeterministicPayload(5 * 1024 * 1024, seed: 109);
            var part2Bytes = CreateDeterministicPayload(200 * 1024 + 13, seed: 127);
            var part1 = await store.UploadPartAsync(new UploadPartRequest("ec-rebalance", "multipart.bin", upload.UploadId, 1, new MemoryStream(part1Bytes)), CancellationToken.None);
            var part2 = await store.UploadPartAsync(new UploadPartRequest("ec-rebalance", "multipart.bin", upload.UploadId, 2, new MemoryStream(part2Bytes)), CancellationToken.None);
            await store.CompleteMultipartUploadAsync(new CompleteMultipartUploadRequest(
                "ec-rebalance",
                "multipart.bin",
                upload.UploadId,
                [new CompletedMultipartPart(1, part1.ETag), new CompletedMultipartPart(2, part2.ETag)]), CancellationToken.None);

            // Delete data shard 0 and parity shard 4 of single.bin before rebalance to verify repair-during-rebalance
            // including repairing parity from freshly migrated data shard 0.
            var manifestsBefore = await ReadAllManifestsByKeyAsync(root, 4);
            var singleBefore = manifestsBefore["single.bin"];
            File.Delete(ResolveLocalShardPath(root, singleBefore.Parts[0].Shards.Single(s => s.SetIndex == 0)));
            Assert.True(transport.RemoveShard(singleBefore.Parts[0].Shards.Single(s => s.SetIndex == 4)));

            // Rebalance onto new disk set spanning both pools.
            planner.SetPlacements(
                ("node-a", "disk-03"),
                ("node-a", "disk-01"),
                ("node-a", "disk-02"),
                ("node-b", "remote-disk-03"),
                ("node-b", "remote-disk-01"),
                ("node-b", "remote-disk-02"));

            var migrated = await store.RebalanceObjectReplicasAsync(100, CancellationToken.None);
            Assert.Equal(2, migrated);

            await using (var data = await store.GetObjectAsync("ec-rebalance", "single.bin", CancellationToken.None))
            {
                using var ms = new MemoryStream();
                await data.Content.CopyToAsync(ms);
                Assert.Equal(singlePayload, ms.ToArray());
            }

            await using (var data = await store.GetObjectAsync("ec-rebalance", "multipart.bin", CancellationToken.None))
            {
                using var ms = new MemoryStream();
                await data.Content.CopyToAsync(ms);
                Assert.Equal(part1Bytes.Concat(part2Bytes).ToArray(), ms.ToArray());
            }

            var manifestsAfter = await ReadAllManifestsByKeyAsync(root, 4);
            var multipartAfter = manifestsAfter["multipart.bin"];
            Assert.Equal(2, multipartAfter.Parts.Count);
            Assert.NotEqual(
                multipartAfter.Parts[0].Shards[0].RelativePath,
                multipartAfter.Parts[1].Shards[0].RelativePath);

            var scrub = await store.ScrubObjectReplicasAsync(100, CancellationToken.None);
            Assert.Equal(18, scrub.CheckedReplicas); // 6 shards for single + 12 shards for 2-part multipart
            Assert.Equal(0, scrub.MissingReplicas);
            Assert.Equal(0, scrub.CorruptReplicas);
        }
        finally
        {
            DeleteTempRoot(root);
        }
    }

    [Fact]
    public async Task RebalanceRollsBackSafelyWhenTargetWriteFailsForEcAndFullCopy()
    {
        // Part 1: Reed-Solomon EC rollback safety when a target write fails mid-rebalance.
        var ecRoot = CreateTempRoot();
        var ecTransport = new TestClusterShardTransport();
        var ecPlanner = new MutablePlacementPlanner(
            ("node-a", "disk-00"),
            ("node-a", "disk-01"),
            ("node-b", "remote-disk-00"));
        try
        {
            await using var store = CreateDistributedStore(ecRoot, diskCount: 3, dataShards: 2, parityShards: 1, writeQuorum: 2, ecPlanner, ecTransport);
            await store.CreateBucketAsync("rollback", CancellationToken.None);
            await RegisterTwoPoolTopologyAsync(store, ecRoot, localDiskCount: 3, remoteDiskCount: 3);

            var payload = CreateDeterministicPayload(96 * 1024 + 3, seed: 151);
            await store.PutObjectAsync(new PutObjectRequest(
                "rollback",
                "safe-ec.bin",
                new MemoryStream(payload),
                "application/octet-stream",
                new Dictionary<string, string>(),
                null,
                null), CancellationToken.None);

            var before = await ReadFirstManifestAsync(ecRoot, 3);

            // Move shard 0 -> disk-02 (local succeeds) and shard 2 -> remote-disk-02 (fails on transport write!).
            ecPlanner.SetPlacements(
                ("node-a", "disk-02"),
                ("node-a", "disk-01"),
                ("node-b", "remote-disk-02"));
            ecTransport.FailWritesForDiskId = "remote-disk-02";

            var migrated = await store.RebalanceObjectReplicasAsync(100, CancellationToken.None);
            Assert.Equal(0, migrated);

            // Staged local shard on disk-02 must be rolled back (deleted), and original manifest/shards intact.
            var stagedLocalPath = Path.Combine(ecRoot, "disk3", before.Parts[0].Shards.Single(s => s.SetIndex == 0).RelativePath);
            Assert.False(File.Exists(stagedLocalPath));

            var after = await ReadFirstManifestAsync(ecRoot, 3);
            Assert.Equal(
                before.Parts[0].Shards.Select(s => (s.SetIndex, s.DiskId)).OrderBy(x => x.SetIndex).ToArray(),
                after.Parts[0].Shards.Select(s => (s.SetIndex, s.DiskId)).OrderBy(x => x.SetIndex).ToArray());

            await using (var data = await store.GetObjectAsync("rollback", "safe-ec.bin", CancellationToken.None))
            {
                using var ms = new MemoryStream();
                await data.Content.CopyToAsync(ms);
                Assert.Equal(payload, ms.ToArray());
            }
        }
        finally
        {
            DeleteTempRoot(ecRoot);
        }

        // Part 2: Full-copy rollback safety when a target write fails mid-rebalance.
        var fcRoot = CreateTempRoot();
        var fcTransport = new TestClusterShardTransport();
        var fcPlanner = new MutablePlacementPlanner(
            ("node-a", "disk-00"),
            ("node-a", "disk-01"),
            ("node-b", "remote-disk-00"));
        try
        {
            await using var store = CreateDistributedStore(fcRoot, diskCount: 3, dataShards: 1, parityShards: 0, writeQuorum: 2, fcPlanner, fcTransport);
            await store.CreateBucketAsync("rollback", CancellationToken.None);
            await RegisterTwoPoolTopologyAsync(store, fcRoot, localDiskCount: 3, remoteDiskCount: 3);

            var payload = CreateDeterministicPayload(64 * 1024 + 5, seed: 163);
            await store.PutObjectAsync(new PutObjectRequest(
                "rollback",
                "safe-fc.bin",
                new MemoryStream(payload),
                "application/octet-stream",
                new Dictionary<string, string>(),
                null,
                null), CancellationToken.None);

            var before = await ReadFirstManifestAsync(fcRoot, 3);
            Assert.Equal("full-copy-v1", before.Erasure.Algorithm);

            // Replicate to disk-02 (succeeds) and remote-disk-02 (fails on transport write!).
            fcPlanner.SetPlacements(
                ("node-a", "disk-02"),
                ("node-a", "disk-01"),
                ("node-b", "remote-disk-02"));
            fcTransport.FailWritesForDiskId = "remote-disk-02";

            var migrated = await store.RebalanceObjectReplicasAsync(100, CancellationToken.None);
            Assert.Equal(0, migrated);

            // Staged shard on disk-02 must be rolled back (deleted).
            Assert.False(Directory.Exists(Path.Combine(fcRoot, "disk3", "objects"))
                && Directory.EnumerateFiles(Path.Combine(fcRoot, "disk3", "objects"), "*", SearchOption.AllDirectories).Any());

            await using (var data = await store.GetObjectAsync("rollback", "safe-fc.bin", CancellationToken.None))
            {
                using var ms = new MemoryStream();
                await data.Content.CopyToAsync(ms);
                Assert.Equal(payload, ms.ToArray());
            }
        }
        finally
        {
            DeleteTempRoot(fcRoot);
        }
    }

    private static ServiceProvider BuildLoggingServices(IConfiguration configuration)
    {
        var services = new ServiceCollection();
        services.AddSingleton(configuration);
        services.AddLogging(logging => logging.ConfigureMeansConsoleLogging(configuration));
        return services.BuildServiceProvider();
    }

    private static ServiceProvider BuildMiddlewareServices(CapturingLoggerProvider capture, LoggingOptions loggingOptions)
    {
        var services = new ServiceCollection();
        services.AddSingleton(Options.Create(loggingOptions));
        services.AddSingleton(Options.Create(new S3AddressingOptions
        {
            ServiceHost = "api.means.local",
            DomainSuffix = "means.local",
            AliasPrefix = "/s3"
        }));
        services.AddLogging(logging =>
        {
            logging.ClearProviders();
            logging.SetMinimumLevel(LogLevel.Trace);
            logging.AddProvider(capture);
        });
        return services.BuildServiceProvider();
    }

    private static XlFsStore CreateLocalStore(
        string root,
        int diskCount,
        int dataShards,
        int parityShards,
        bool verifyChecksumOnRead)
    {
        var disks = Enumerable.Range(1, diskCount)
            .Select(i => Path.Combine(root, "disk" + i))
            .ToArray();
        var options = Options.Create(new XlFsOptions
        {
            ObjectsPath = Path.Combine(root, "objects"),
            Disks = disks,
            DeploymentId = "test-ec-local",
            SetId = "set-1",
            ErasureDataShards = dataShards,
            ErasureParityShards = parityShards,
            WriteQuorum = dataShards,
            ReadQuorum = 1,
            VerifyChecksumOnRead = verifyChecksumOnRead,
            DiskMinAvailableBytesAfterWrite = 0,
            DiskMinAvailablePercentAfterWrite = 0
        });
        return new XlFsStore(options);
    }

    private static XlFsStore CreateDistributedStore(
        string root,
        int diskCount,
        int dataShards,
        int parityShards,
        int writeQuorum,
        IObjectPlacementPlanner planner,
        IClusterShardTransport transport)
    {
        var disks = Enumerable.Range(1, diskCount)
            .Select(i => Path.Combine(root, "disk" + i))
            .ToArray();
        var options = Options.Create(new XlFsOptions
        {
            ObjectsPath = Path.Combine(root, "objects"),
            Disks = disks,
            DeploymentId = "test-ec-dist",
            SetId = "pool-a",
            ErasureDataShards = dataShards,
            ErasureParityShards = parityShards,
            WriteQuorum = writeQuorum,
            ReadQuorum = 1,
            VerifyChecksumOnRead = true,
            DiskMinAvailableBytesAfterWrite = 0,
            DiskMinAvailablePercentAfterWrite = 0
        });
        return new XlFsStore(options, planner, transport);
    }

    private static async Task RegisterTwoPoolTopologyAsync(XlFsStore store, string root, int localDiskCount, int remoteDiskCount)
    {
        var now = DateTimeOffset.UtcNow;
        var localDisks = Enumerable.Range(0, localDiskCount)
            .Select(i => new StorageDiskRegistration(
                $"disk-{i:D2}",
                "pool-a",
                Path.Combine(root, "disk" + (i + 1)),
                100L * 1024 * 1024 * 1024,
                80L * 1024 * 1024 * 1024,
                StorageDiskStatuses.Online))
            .ToArray();
        var remoteDisks = Enumerable.Range(0, remoteDiskCount)
            .Select(i => new StorageDiskRegistration(
                $"remote-disk-{i:D2}",
                "pool-b",
                $"/remote/disk{i + 1}",
                100L * 1024 * 1024 * 1024,
                80L * 1024 * 1024 * 1024,
                StorageDiskStatuses.Online))
            .ToArray();

        await store.RegisterNodeAsync(new ClusterNodeRegistration(
            "cluster-1",
            "Cluster 1",
            "node-a",
            "node-a.local",
            "http://node-a.local",
            "pool-a",
            "Pool A",
            localDisks,
            now,
            "rack-a"), CancellationToken.None);

        await store.RegisterNodeAsync(new ClusterNodeRegistration(
            "cluster-1",
            "Cluster 1",
            "node-b",
            "node-b.local",
            "http://node-b.local",
            "pool-b",
            "Pool B",
            remoteDisks,
            now,
            "rack-b"), CancellationToken.None);
    }

    private static byte[] CreateDeterministicPayload(int length, int seed)
    {
        var bytes = new byte[length];
        for (var i = 0; i < bytes.Length; i++)
        {
            bytes[i] = (byte)((i * 31 + seed * 17 + (i >> 8)) & 0xFF);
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

    private static async Task<Dictionary<string, XlObjectManifest>> ReadAllManifestsByKeyAsync(string root, int diskCount)
    {
        var result = new Dictionary<string, XlObjectManifest>(StringComparer.Ordinal);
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
                    result[manifest.Key] = manifest;
                }
            }
        }

        return result;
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

    private static string CreateTempRoot()
    {
        var root = Path.Combine(Path.GetTempPath(), "means-ec-log-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        return root;
    }

    private static void DeleteTempRoot(string root)
    {
        try
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
        catch
        {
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

    private sealed class TestClusterShardTransport : IClusterShardTransport
    {
        private readonly ConcurrentDictionary<string, byte[]> _shards = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, byte[]> _manifests = new(StringComparer.Ordinal);

        public bool Enabled => true;

        public string? FailWritesForDiskId { get; set; }

        public bool HasShard(XlShardManifest shard) => _shards.ContainsKey(Key(shard.DiskId, shard.RelativePath));

        public bool RemoveShard(XlShardManifest shard) => _shards.TryRemove(Key(shard.DiskId, shard.RelativePath), out _);

        public async Task<ClusterShardWriteResult> WriteShardAsync(
            ClusterNodeInfo node,
            string diskId,
            string relativePath,
            Stream content,
            long contentLength,
            string checksumSha256,
            CancellationToken cancellationToken)
        {
            if (string.Equals(FailWritesForDiskId, diskId, StringComparison.Ordinal))
            {
                throw new MeansException(MeansErrorCodes.SlowDown, "Simulated remote disk failure.", 503);
            }

            using var ms = new MemoryStream();
            await content.CopyToAsync(ms, cancellationToken);
            var bytes = ms.ToArray();
            _shards[Key(diskId, relativePath)] = bytes;
            var actualHash = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
            return new ClusterShardWriteResult(diskId, relativePath, bytes.Length, actualHash);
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

        public Task<bool> DeleteShardAsync(ClusterNodeInfo node, string diskId, string relativePath, CancellationToken cancellationToken)
        {
            return Task.FromResult(_shards.TryRemove(Key(diskId, relativePath), out _));
        }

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

        public Task<bool> DeleteManifestAsync(ClusterNodeInfo node, string diskId, string relativePath, CancellationToken cancellationToken)
        {
            return Task.FromResult(_manifests.TryRemove(Key(diskId, relativePath), out _));
        }

        private static string Key(string diskId, string relativePath) =>
            diskId + "|" + relativePath.Replace('\\', '/');
    }

    private sealed class CapturingLoggerProvider : ILoggerProvider, ISupportExternalScope
    {
        private IExternalScopeProvider _scopeProvider = new LoggerExternalScopeProvider();

        public List<CapturedLogEntry> Entries { get; } = [];

        public ILogger CreateLogger(string categoryName) => new CapturingLogger(categoryName, this);

        public void SetScopeProvider(IExternalScopeProvider scopeProvider) => _scopeProvider = scopeProvider;

        public void Dispose()
        {
        }

        private void Record(string category, LogLevel level, EventId eventId, object? state, Exception? exception, string message)
        {
            var stateProps = new Dictionary<string, object?>(StringComparer.Ordinal);
            if (state is IEnumerable<KeyValuePair<string, object?>> pairs)
            {
                foreach (var pair in pairs)
                {
                    stateProps[pair.Key] = pair.Value;
                }
            }

            var scopeProps = new Dictionary<string, object?>(StringComparer.Ordinal);
            _scopeProvider.ForEachScope((scope, acc) =>
            {
                if (scope is IEnumerable<KeyValuePair<string, object?>> scopePairs)
                {
                    foreach (var pair in scopePairs)
                    {
                        acc[pair.Key] = pair.Value;
                    }
                }
            }, scopeProps);

            lock (Entries)
            {
                Entries.Add(new CapturedLogEntry(category, level, eventId, message, exception, stateProps, scopeProps));
            }
        }

        private sealed class CapturingLogger(string category, CapturingLoggerProvider owner) : ILogger
        {
            public IDisposable BeginScope<TState>(TState state) where TState : notnull => owner._scopeProvider.Push(state);

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                owner.Record(category, logLevel, eventId, state, exception, formatter(state, exception));
            }
        }
    }

    private sealed record CapturedLogEntry(
        string Category,
        LogLevel Level,
        EventId EventId,
        string Message,
        Exception? Exception,
        Dictionary<string, object?> StateProperties,
        Dictionary<string, object?> ScopeProperties);
}
