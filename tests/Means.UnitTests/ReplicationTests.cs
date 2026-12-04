using System.Text;
using Means.Core;
using Means.Infrastructure.XlFs;
using Means.Protocol.S3;
using Microsoft.Extensions.Options;

namespace Means.UnitTests;

public sealed class ReplicationTests
{
    [Fact]
    public void RuleMatcherEvaluatesPriorityPrefixTagsDeleteMarkersAndDestinationConflicts()
    {
        var config = new BucketReplicationConfiguration(
            "arn:aws:iam::123456789012:role/replication",
            [
                new BucketReplicationRule(
                    "disabled-rule",
                    Priority: 0,
                    Status: ReplicationRuleStatuses.Disabled,
                    Prefix: "logs/",
                    Tags: null,
                    DeleteMarkerReplicationStatus: ReplicationRuleStatuses.Enabled,
                    Destination: new ReplicationDestination("arn:aws:s3:::disabled-dest")),
                new BucketReplicationRule(
                    "low-priority-same-dest",
                    Priority: 10,
                    Status: ReplicationRuleStatuses.Enabled,
                    Prefix: "",
                    Tags: null,
                    DeleteMarkerReplicationStatus: ReplicationRuleStatuses.Disabled,
                    Destination: new ReplicationDestination("arn:aws:s3:::dest-a")),
                new BucketReplicationRule(
                    "high-priority-same-dest",
                    Priority: 1,
                    Status: ReplicationRuleStatuses.Enabled,
                    Prefix: "logs/",
                    Tags: new Dictionary<string, string> { ["env"] = "prod" },
                    DeleteMarkerReplicationStatus: ReplicationRuleStatuses.Enabled,
                    Destination: new ReplicationDestination("dest-a")),
                new BucketReplicationRule(
                    "second-dest",
                    Priority: 5,
                    Status: ReplicationRuleStatuses.Enabled,
                    Prefix: "logs/",
                    Tags: null,
                    DeleteMarkerReplicationStatus: ReplicationRuleStatuses.Enabled,
                    Destination: new ReplicationDestination("arn:aws:s3:::dest-b"))
            ]);

        var matchedWithTag = IReplicationStore.MatchRules(
            config,
            "logs/app.log",
            new Dictionary<string, string> { ["Env"] = "prod", ["team"] = "core" },
            isDeleteMarker: false);
        Assert.Equal(["high-priority-same-dest", "second-dest"], matchedWithTag.Select(rule => rule.Id).ToArray());

        var matchedWithoutTag = IReplicationStore.MatchRules(
            config,
            "logs/app.log",
            objectTags: null,
            isDeleteMarker: false);
        Assert.Equal(["second-dest", "low-priority-same-dest"], matchedWithoutTag.Select(rule => rule.Id).ToArray());

        var matchedDeleteMarker = IReplicationStore.MatchRules(
            config,
            "logs/app.log",
            objectTags: null,
            isDeleteMarker: true);
        // Only "second-dest" has DeleteMarkerReplication Enabled without a tag requirement.
        Assert.Equal(["second-dest"], matchedDeleteMarker.Select(rule => rule.Id).ToArray());
    }

    [Fact]
    public void S3XmlReplicationRoundTripsPrefixTagsAndRemoteDestination()
    {
        var config = new BucketReplicationConfiguration(
            "arn:aws:iam::123456789012:role/means-repl",
            [
                new BucketReplicationRule(
                    "rule-local",
                    Priority: 1,
                    Status: ReplicationRuleStatuses.Enabled,
                    Prefix: "docs/",
                    Tags: new Dictionary<string, string> { ["tier"] = "gold", ["env"] = "prod" },
                    DeleteMarkerReplicationStatus: ReplicationRuleStatuses.Enabled,
                    Destination: new ReplicationDestination("arn:aws:s3:::backup-bucket", StorageClass: "STANDARD_IA")),
                new BucketReplicationRule(
                    "rule-remote",
                    Priority: 2,
                    Status: ReplicationRuleStatuses.Disabled,
                    Prefix: "",
                    Tags: new Dictionary<string, string> { ["sync"] = "true" },
                    DeleteMarkerReplicationStatus: ReplicationRuleStatuses.Disabled,
                    Destination: new ReplicationDestination(
                        "arn:aws:s3:::remote-bucket",
                        StorageClass: "STANDARD",
                        Endpoint: "https://remote.means.local",
                        Region: "us-west-2",
                        AccessKey: "remoteak",
                        SecretKey: "remotesk"))
            ]);

        var xml = S3Xml.BucketReplication(config);
        Assert.Contains("xmlns=\"http://s3.amazonaws.com/doc/2006-03-01/\"", xml);

        var parsed = S3Xml.ParseBucketReplication(xml);
        Assert.Equal(config.Role, parsed.Role);
        Assert.Equal(2, parsed.Rules.Count);

        var r1 = parsed.Rules[0];
        Assert.Equal("rule-local", r1.Id);
        Assert.Equal(1, r1.Priority);
        Assert.Equal(ReplicationRuleStatuses.Enabled, r1.Status);
        Assert.Equal("docs/", r1.Prefix);
        Assert.Equal(ReplicationRuleStatuses.Enabled, r1.DeleteMarkerReplicationStatus);
        Assert.NotNull(r1.Tags);
        Assert.Equal("gold", r1.Tags!["tier"]);
        Assert.Equal("prod", r1.Tags["env"]);
        Assert.Equal("arn:aws:s3:::backup-bucket", r1.Destination.Bucket);
        Assert.Equal("backup-bucket", r1.Destination.ResolveBucketName());
        Assert.Equal("STANDARD_IA", r1.Destination.StorageClass);

        var r2 = parsed.Rules[1];
        Assert.Equal("rule-remote", r2.Id);
        Assert.Equal(2, r2.Priority);
        Assert.Equal(ReplicationRuleStatuses.Disabled, r2.Status);
        Assert.Equal(string.Empty, r2.Prefix);
        Assert.Equal(ReplicationRuleStatuses.Disabled, r2.DeleteMarkerReplicationStatus);
        Assert.NotNull(r2.Tags);
        Assert.Equal("true", r2.Tags!["sync"]);
        Assert.Equal("https://remote.means.local", r2.Destination.Endpoint);
        Assert.Equal("us-west-2", r2.Destination.Region);
        Assert.Equal("remoteak", r2.Destination.AccessKey);
        Assert.Equal("remotesk", r2.Destination.SecretKey);
    }

    [Fact]
    public void S3XmlReplicationParsesV1PrefixAndHandlesElementOrdering()
    {
        // DeleteMarkerReplication appears BEFORE Rule Status to ensure direct-child parsing does not mix them up.
        const string xml = """
            <?xml version="1.0" encoding="UTF-8"?>
            <ReplicationConfiguration xmlns="http://s3.amazonaws.com/doc/2006-03-01/">
              <Role>arn:aws:iam::111122223333:role/v1</Role>
              <Rule>
                <ID>v1-rule</ID>
                <Prefix>archive/</Prefix>
                <DeleteMarkerReplication>
                  <Status>Disabled</Status>
                </DeleteMarkerReplication>
                <Status>Enabled</Status>
                <Destination>
                  <Bucket>arn:aws:s3:::target-v1</Bucket>
                </Destination>
              </Rule>
            </ReplicationConfiguration>
            """;

        var parsed = S3Xml.ParseBucketReplication(xml);
        var rule = Assert.Single(parsed.Rules);
        Assert.Equal("v1-rule", rule.Id);
        Assert.Equal("archive/", rule.Prefix);
        Assert.Equal(ReplicationRuleStatuses.Enabled, rule.Status);
        Assert.Equal(ReplicationRuleStatuses.Disabled, rule.DeleteMarkerReplicationStatus);
        Assert.Equal("target-v1", rule.Destination.ResolveBucketName());

        Assert.Throws<MeansException>(() => S3Xml.ParseBucketReplication("<NotReplication />"));
        Assert.Throws<MeansException>(() => S3Xml.ParseBucketReplication("<ReplicationConfiguration><Role>r</Role></ReplicationConfiguration>"));
    }

    [Fact]
    public async Task PutBucketReplicationRequiresVersioningAndRejectsSelfReplication()
    {
        var root = TempDir();
        try
        {
            await using var store = CreateStore(root);
            await store.CreateBucketAsync("source", CancellationToken.None);
            await store.CreateBucketAsync("dest", CancellationToken.None);

            var config = new BucketReplicationConfiguration(
                "role-1",
                [
                    new BucketReplicationRule(
                        "r1",
                        1,
                        ReplicationRuleStatuses.Enabled,
                        "",
                        null,
                        ReplicationRuleStatuses.Disabled,
                        new ReplicationDestination("arn:aws:s3:::dest"))
                ]);

            var noVersioningEx = await Assert.ThrowsAsync<MeansException>(() =>
                store.PutBucketReplicationAsync("source", config, CancellationToken.None));
            Assert.Equal(400, noVersioningEx.StatusCode);
            Assert.Equal(MeansErrorCodes.InvalidRequest, noVersioningEx.Code);

            await store.PutBucketVersioningAsync("source", BucketVersioningStatuses.Enabled, CancellationToken.None);

            var selfConfig = new BucketReplicationConfiguration(
                "role-1",
                [
                    new BucketReplicationRule(
                        "self",
                        1,
                        ReplicationRuleStatuses.Enabled,
                        "",
                        null,
                        ReplicationRuleStatuses.Disabled,
                        new ReplicationDestination("arn:aws:s3:::source"))
                ]);
            var selfEx = await Assert.ThrowsAsync<MeansException>(() =>
                store.PutBucketReplicationAsync("source", selfConfig, CancellationToken.None));
            Assert.Equal(400, selfEx.StatusCode);
            Assert.Equal(MeansErrorCodes.InvalidRequest, selfEx.Code);

            await store.PutBucketReplicationAsync("source", config, CancellationToken.None);
            var loaded = await store.GetBucketReplicationAsync("source", CancellationToken.None);
            Assert.NotNull(loaded);
            Assert.Single(loaded!.Rules);
            Assert.Equal("r1", loaded.Rules[0].Id);
        }
        finally
        {
            DeleteDir(root);
        }
    }

    [Fact]
    public async Task LocalCrossBucketReplicationCopiesContentMetadataTagsAndPreventsBidirectionalLoops()
    {
        var root = TempDir();
        try
        {
            await using var store = CreateStore(root);
            await store.CreateBucketAsync("bucket-a", CancellationToken.None);
            await store.CreateBucketAsync("bucket-b", CancellationToken.None);
            await store.PutBucketVersioningAsync("bucket-a", BucketVersioningStatuses.Enabled, CancellationToken.None);
            await store.PutBucketVersioningAsync("bucket-b", BucketVersioningStatuses.Enabled, CancellationToken.None);

            // Configure bidirectional replication between bucket-a and bucket-b.
            await store.PutBucketReplicationAsync(
                "bucket-a",
                new BucketReplicationConfiguration(
                    "role-a",
                    [
                        new BucketReplicationRule(
                            "a-to-b",
                            1,
                            ReplicationRuleStatuses.Enabled,
                            "data/",
                            new Dictionary<string, string> { ["sync"] = "yes" },
                            ReplicationRuleStatuses.Enabled,
                            new ReplicationDestination("arn:aws:s3:::bucket-b"))
                    ]),
                CancellationToken.None);
            await store.PutBucketReplicationAsync(
                "bucket-b",
                new BucketReplicationConfiguration(
                    "role-b",
                    [
                        new BucketReplicationRule(
                            "b-to-a",
                            1,
                            ReplicationRuleStatuses.Enabled,
                            "data/",
                            null,
                            ReplicationRuleStatuses.Enabled,
                            new ReplicationDestination("arn:aws:s3:::bucket-a"))
                    ]),
                CancellationToken.None);

            // Non-matching prefix does not enqueue replication.
            await using (var otherStream = new MemoryStream(Encoding.UTF8.GetBytes("ignore-me")))
            {
                var ignored = await store.PutObjectAsync(
                    new PutObjectRequest(
                        "bucket-a",
                        "other/file.txt",
                        otherStream,
                        "text/plain",
                        new Dictionary<string, string>(),
                        null,
                        null,
                        Tags: new Dictionary<string, string> { ["sync"] = "yes" }),
                    CancellationToken.None);
                Assert.Null(ignored.ReplicationStatus);
            }

            // Matching object enqueues one PENDING task.
            ObjectInfo sourceInfo;
            await using (var payload = new MemoryStream(Encoding.UTF8.GetBytes("replicated payload")))
            {
                sourceInfo = await store.PutObjectAsync(
                    new PutObjectRequest(
                        "bucket-a",
                        "data/hello.txt",
                        payload,
                        "text/plain",
                        new Dictionary<string, string> { ["author"] = "alice" },
                        "max-age=60",
                        "inline",
                        Tags: new Dictionary<string, string> { ["sync"] = "yes" }),
                    CancellationToken.None);
            }

            Assert.Equal(ObjectReplicationStatuses.Pending, sourceInfo.ReplicationStatus);
            var headBefore = await store.HeadObjectAsync("bucket-a", "data/hello.txt", CancellationToken.None);
            Assert.Equal(ObjectReplicationStatuses.Pending, headBefore.ReplicationStatus);

            var engine = new ReplicationEngine(store, store, new RecordingReplicationClient());
            var result = await engine.ProcessPendingTasksAsync(maxItems: 50, cancellationToken: CancellationToken.None);
            Assert.Equal(1, result.ProcessedCount);
            Assert.Equal(1, result.ReplicatedCount);
            Assert.Equal(0, result.FailedCount);
            Assert.Equal(0, result.RetriedCount);

            // Source object is now COMPLETED.
            var headSourceAfter = await store.HeadObjectAsync("bucket-a", "data/hello.txt", CancellationToken.None);
            Assert.Equal(ObjectReplicationStatuses.Completed, headSourceAfter.ReplicationStatus);

            // Destination object exists with identical bytes, metadata, tags, and REPLICA status.
            await using var replica = await store.GetObjectAsync("bucket-b", "data/hello.txt", CancellationToken.None);
            Assert.Equal(ObjectReplicationStatuses.Replica, replica.Info.ReplicationStatus);
            Assert.Equal("text/plain", replica.Info.ContentType);
            Assert.Equal("alice", replica.Info.Metadata["author"]);
            Assert.Equal("max-age=60", replica.Info.CacheControl);
            Assert.Equal("inline", replica.Info.ContentDisposition);
            using (var reader = new StreamReader(replica.Content, Encoding.UTF8))
            {
                Assert.Equal("replicated payload", await reader.ReadToEndAsync());
            }

            var replicaTags = await store.GetObjectTaggingAsync("bucket-b", "data/hello.txt", null, CancellationToken.None);
            Assert.Equal("yes", replicaTags.Tags["sync"]);

            // Loop prevention: bucket-b's rule b-to-a must NOT have queued a reverse task!
            var summary = await store.GetReplicationSummaryAsync(cancellationToken: CancellationToken.None);
            Assert.Equal(0, summary.PendingCount);
            Assert.Equal(1, summary.CompletedCount);
            Assert.Equal(0, summary.FailedCount);
        }
        finally
        {
            DeleteDir(root);
        }
    }

    [Fact]
    public async Task MultipartUploadAndCopyObjectEnqueueAndReplicate()
    {
        var root = TempDir();
        try
        {
            await using var store = CreateStore(root);
            await store.CreateBucketAsync("staging", CancellationToken.None);
            await store.CreateBucketAsync("src", CancellationToken.None);
            await store.CreateBucketAsync("dst", CancellationToken.None);
            await store.PutBucketVersioningAsync("src", BucketVersioningStatuses.Enabled, CancellationToken.None);
            await store.PutBucketReplicationAsync(
                "src",
                new BucketReplicationConfiguration(
                    "role",
                    [
                        new BucketReplicationRule(
                            "all",
                            1,
                            ReplicationRuleStatuses.Enabled,
                            "",
                            null,
                            ReplicationRuleStatuses.Disabled,
                            new ReplicationDestination("dst"))
                    ]),
                CancellationToken.None);

            // Multipart upload in src.
            var upload = await store.InitiateMultipartUploadAsync(
                new InitiateMultipartUploadRequest("src", "mp.bin", "application/octet-stream", new Dictionary<string, string>(), null, null),
                CancellationToken.None);
            MultipartPartInfo part;
            await using (var partStream = new MemoryStream(Encoding.UTF8.GetBytes("multipart-body")))
            {
                part = await store.UploadPartAsync(new UploadPartRequest("src", "mp.bin", upload.UploadId, 1, partStream), CancellationToken.None);
            }

            var completed = await store.CompleteMultipartUploadAsync(
                new CompleteMultipartUploadRequest("src", "mp.bin", upload.UploadId, [new CompletedMultipartPart(1, part.ETag)]),
                CancellationToken.None);
            Assert.Equal(ObjectReplicationStatuses.Pending, completed.ReplicationStatus);

            // CopyObject from staging -> src.
            await using (var stagingStream = new MemoryStream(Encoding.UTF8.GetBytes("copied-body")))
            {
                await store.PutObjectAsync(
                    new PutObjectRequest("staging", "orig.txt", stagingStream, "text/plain", new Dictionary<string, string>(), null, null),
                    CancellationToken.None);
            }

            var copied = await store.CopyObjectAsync(
                new CopyObjectRequest("staging", "orig.txt", null, "src", "copied.txt", new Dictionary<string, string>(), CopyMetadataDirectives.Copy, null, null, null),
                CancellationToken.None);
            Assert.Equal(ObjectReplicationStatuses.Pending, copied.ReplicationStatus);

            var engine = new ReplicationEngine(store, store, new RecordingReplicationClient());
            var result = await engine.ProcessPendingTasksAsync(50, cancellationToken: CancellationToken.None);
            Assert.Equal(2, result.ReplicatedCount);

            await using var replicatedMp = await store.GetObjectAsync("dst", "mp.bin", CancellationToken.None);
            Assert.Equal(ObjectReplicationStatuses.Replica, replicatedMp.Info.ReplicationStatus);
            using (var r = new StreamReader(replicatedMp.Content, Encoding.UTF8))
            {
                Assert.Equal("multipart-body", await r.ReadToEndAsync());
            }

            await using var replicatedCopy = await store.GetObjectAsync("dst", "copied.txt", CancellationToken.None);
            Assert.Equal(ObjectReplicationStatuses.Replica, replicatedCopy.Info.ReplicationStatus);
            using (var r = new StreamReader(replicatedCopy.Content, Encoding.UTF8))
            {
                Assert.Equal("copied-body", await r.ReadToEndAsync());
            }
        }
        finally
        {
            DeleteDir(root);
        }
    }

    [Fact]
    public async Task DeleteMarkerReplicationRespectsRuleSettingAndPreventsLoops()
    {
        var root = TempDir();
        try
        {
            await using var store = CreateStore(root);
            await store.CreateBucketAsync("src", CancellationToken.None);
            await store.CreateBucketAsync("dst-with-dm", CancellationToken.None);
            await store.CreateBucketAsync("dst-no-dm", CancellationToken.None);
            await store.PutBucketVersioningAsync("src", BucketVersioningStatuses.Enabled, CancellationToken.None);
            await store.PutBucketVersioningAsync("dst-with-dm", BucketVersioningStatuses.Enabled, CancellationToken.None);
            await store.PutBucketVersioningAsync("dst-no-dm", BucketVersioningStatuses.Enabled, CancellationToken.None);

            await store.PutBucketReplicationAsync(
                "src",
                new BucketReplicationConfiguration(
                    "role",
                    [
                        new BucketReplicationRule(
                            "with-dm",
                            1,
                            ReplicationRuleStatuses.Enabled,
                            "",
                            null,
                            ReplicationRuleStatuses.Enabled,
                            new ReplicationDestination("dst-with-dm")),
                        new BucketReplicationRule(
                            "without-dm",
                            2,
                            ReplicationRuleStatuses.Enabled,
                            "",
                            null,
                            ReplicationRuleStatuses.Disabled,
                            new ReplicationDestination("dst-no-dm"))
                    ]),
                CancellationToken.None);

            // Bidirectional delete marker rule on dst-with-dm -> src to verify no loop!
            await store.PutBucketReplicationAsync(
                "dst-with-dm",
                new BucketReplicationConfiguration(
                    "role-reverse",
                    [
                        new BucketReplicationRule(
                            "reverse-dm",
                            1,
                            ReplicationRuleStatuses.Enabled,
                            "",
                            null,
                            ReplicationRuleStatuses.Enabled,
                            new ReplicationDestination("src"))
                    ]),
                CancellationToken.None);

            await using (var payload = new MemoryStream(Encoding.UTF8.GetBytes("ephemeral")))
            {
                await store.PutObjectAsync(
                    new PutObjectRequest("src", "item.txt", payload, "text/plain", new Dictionary<string, string>(), null, null),
                    CancellationToken.None);
            }

            var engine = new ReplicationEngine(store, store, new RecordingReplicationClient());
            var putResult = await engine.ProcessPendingTasksAsync(50, cancellationToken: CancellationToken.None);
            Assert.Equal(2, putResult.ReplicatedCount);

            // Delete object in src -> creates delete marker -> only "with-dm" rule should enqueue delete task.
            var deleteResult = await store.DeleteObjectAsync("src", "item.txt", null, CancellationToken.None);
            Assert.True(deleteResult.DeleteMarker);

            var dueTasks = await store.ListDueReplicationTasksAsync(DateTimeOffset.UtcNow.AddSeconds(1), 50, CancellationToken.None);
            var dmTask = Assert.Single(dueTasks);
            Assert.True(dmTask.IsDeleteMarker);
            Assert.Equal("dst-with-dm", dmTask.DestinationBucket);

            var dmResult = await engine.ProcessPendingTasksAsync(50, cancellationToken: CancellationToken.None);
            Assert.Equal(1, dmResult.ReplicatedCount);

            // dst-with-dm now returns 404 for item.txt, while dst-no-dm still serves it.
            await Assert.ThrowsAsync<MeansException>(() => store.HeadObjectAsync("dst-with-dm", "item.txt", CancellationToken.None));
            var stillPresent = await store.HeadObjectAsync("dst-no-dm", "item.txt", CancellationToken.None);
            Assert.Equal(ObjectReplicationStatuses.Replica, stillPresent.ReplicationStatus);

            // No reverse delete marker task was queued by dst-with-dm!
            var summary = await store.GetReplicationSummaryAsync(cancellationToken: CancellationToken.None);
            Assert.Equal(0, summary.PendingCount);
            Assert.Equal(3, summary.CompletedCount);
        }
        finally
        {
            DeleteDir(root);
        }
    }

    [Fact]
    public async Task FailureTrackingAppliesExponentialBackoffExhaustsAttemptsAndSupportsManualRetry()
    {
        var root = TempDir();
        try
        {
            await using var store = CreateStore(root, maxAttempts: 3, baseRetryDelaySeconds: 10);
            await store.CreateBucketAsync("src", CancellationToken.None);
            await store.PutBucketVersioningAsync("src", BucketVersioningStatuses.Enabled, CancellationToken.None);

            // Destination bucket "missing-dest" does not exist yet -> replication fails.
            await store.PutBucketReplicationAsync(
                "src",
                new BucketReplicationConfiguration(
                    "role",
                    [
                        new BucketReplicationRule(
                            "to-missing",
                            1,
                            ReplicationRuleStatuses.Enabled,
                            "",
                            null,
                            ReplicationRuleStatuses.Disabled,
                            new ReplicationDestination("missing-dest"))
                    ]),
                CancellationToken.None);

            await using (var payload = new MemoryStream(Encoding.UTF8.GetBytes("retry-me")))
            {
                await store.PutObjectAsync(
                    new PutObjectRequest("src", "doc.txt", payload, "text/plain", new Dictionary<string, string>(), null, null),
                    CancellationToken.None);
            }

            var engine = new ReplicationEngine(store, store, new RecordingReplicationClient());
            var t0 = DateTimeOffset.UtcNow.AddSeconds(1);

            // Attempt 1 fails -> backoff = 10s * 2^0 = 10s.
            var run1 = await engine.ProcessPendingTasksAsync(50, baseRetryDelaySeconds: 10, nowUtc: t0, cancellationToken: CancellationToken.None);
            Assert.Equal(1, run1.ProcessedCount);
            Assert.Equal(1, run1.RetriedCount);
            Assert.Equal(0, run1.FailedCount);

            var taskAfter1 = Assert.Single(await store.ListReplicationTasksAsync(cancellationToken: CancellationToken.None));
            Assert.Equal(ReplicationTaskStatuses.Pending, taskAfter1.Status);
            Assert.Equal(1, taskAfter1.AttemptCount);
            Assert.Equal(t0.AddSeconds(10), taskAfter1.NextAttemptAt);
            Assert.NotNull(taskAfter1.LastError);

            var headAfter1 = await store.HeadObjectAsync("src", "doc.txt", CancellationToken.None);
            Assert.Equal(ObjectReplicationStatuses.Failed, headAfter1.ReplicationStatus);

            // Before NextAttemptAt, worker does not run the task again.
            var tooEarly = await engine.ProcessPendingTasksAsync(50, baseRetryDelaySeconds: 10, nowUtc: t0.AddSeconds(5), cancellationToken: CancellationToken.None);
            Assert.Equal(0, tooEarly.ProcessedCount);

            // Attempt 2 at t0 + 10s fails -> backoff = 10s * 2^1 = 20s.
            var t1 = t0.AddSeconds(10);
            var run2 = await engine.ProcessPendingTasksAsync(50, baseRetryDelaySeconds: 10, nowUtc: t1, cancellationToken: CancellationToken.None);
            Assert.Equal(1, run2.RetriedCount);
            var taskAfter2 = await store.GetReplicationTaskAsync(taskAfter1.TaskId, CancellationToken.None);
            Assert.Equal(ReplicationTaskStatuses.Pending, taskAfter2!.Status);
            Assert.Equal(2, taskAfter2.AttemptCount);
            Assert.Equal(t1.AddSeconds(20), taskAfter2.NextAttemptAt);

            // Attempt 3 at t1 + 20s exhausts MaxAttempts (3) -> status becomes FAILED, NextAttemptAt = null.
            var t2 = t1.AddSeconds(20);
            var run3 = await engine.ProcessPendingTasksAsync(50, baseRetryDelaySeconds: 10, nowUtc: t2, cancellationToken: CancellationToken.None);
            Assert.Equal(1, run3.FailedCount);
            Assert.Equal(0, run3.RetriedCount);

            var taskAfter3 = await store.GetReplicationTaskAsync(taskAfter1.TaskId, CancellationToken.None);
            Assert.Equal(ReplicationTaskStatuses.Failed, taskAfter3!.Status);
            Assert.Equal(3, taskAfter3.AttemptCount);
            Assert.Null(taskAfter3.NextAttemptAt);

            var summaryFailed = await store.GetReplicationSummaryAsync(cancellationToken: CancellationToken.None);
            Assert.Equal(0, summaryFailed.PendingCount);
            Assert.Equal(0, summaryFailed.CompletedCount);
            Assert.Equal(1, summaryFailed.FailedCount);

            // Create the missing destination bucket and manually retry the failed task.
            await store.CreateBucketAsync("missing-dest", CancellationToken.None);
            var retried = await store.RetryReplicationTaskAsync(taskAfter1.TaskId, CancellationToken.None);
            Assert.Equal(ReplicationTaskStatuses.Pending, retried.Status);
            Assert.Equal(0, retried.AttemptCount);
            Assert.Null(retried.LastError);

            var headAfterRetryQueue = await store.HeadObjectAsync("src", "doc.txt", CancellationToken.None);
            Assert.Equal(ObjectReplicationStatuses.Pending, headAfterRetryQueue.ReplicationStatus);

            var run4 = await engine.ProcessPendingTasksAsync(50, baseRetryDelaySeconds: 10, nowUtc: DateTimeOffset.UtcNow.AddSeconds(1), cancellationToken: CancellationToken.None);
            Assert.Equal(1, run4.ReplicatedCount);

            var headCompleted = await store.HeadObjectAsync("src", "doc.txt", CancellationToken.None);
            Assert.Equal(ObjectReplicationStatuses.Completed, headCompleted.ReplicationStatus);
            var headReplica = await store.HeadObjectAsync("missing-dest", "doc.txt", CancellationToken.None);
            Assert.Equal(ObjectReplicationStatuses.Replica, headReplica.ReplicationStatus);
        }
        finally
        {
            DeleteDir(root);
        }
    }

    [Fact]
    public async Task RemoteReplicationUsesObjectReplicationClientWithMetadataAndTags()
    {
        var root = TempDir();
        try
        {
            await using var store = CreateStore(root);
            await store.CreateBucketAsync("src", CancellationToken.None);
            await store.PutBucketVersioningAsync("src", BucketVersioningStatuses.Enabled, CancellationToken.None);
            await store.PutBucketReplicationAsync(
                "src",
                new BucketReplicationConfiguration(
                    "role-remote",
                    [
                        new BucketReplicationRule(
                            "remote-rule",
                            1,
                            ReplicationRuleStatuses.Enabled,
                            "",
                            null,
                            ReplicationRuleStatuses.Enabled,
                            new ReplicationDestination(
                                "arn:aws:s3:::remote-dest",
                                StorageClass: "STANDARD_IA",
                                Endpoint: "https://cluster-b.means.local",
                                Region: "eu-central-1",
                                AccessKey: "ak-remote",
                                SecretKey: "sk-remote"))
                    ]),
                CancellationToken.None);

            await using (var payload = new MemoryStream(Encoding.UTF8.GetBytes("remote-data")))
            {
                await store.PutObjectAsync(
                    new PutObjectRequest(
                        "src",
                        "folder/report.csv",
                        payload,
                        "text/csv",
                        new Dictionary<string, string> { ["owner"] = "finance" },
                        null,
                        null,
                        Tags: new Dictionary<string, string> { ["region"] = "eu" }),
                    CancellationToken.None);
            }

            var client = new RecordingReplicationClient();
            var engine = new ReplicationEngine(store, store, client);
            var putRun = await engine.ProcessPendingTasksAsync(50, cancellationToken: CancellationToken.None);
            Assert.Equal(1, putRun.ReplicatedCount);

            var recordedPut = Assert.Single(client.PutCalls);
            Assert.Equal("https://cluster-b.means.local", recordedPut.Destination.Endpoint);
            Assert.Equal("remote-dest", recordedPut.Destination.ResolveBucketName());
            Assert.Equal("eu-central-1", recordedPut.Destination.Region);
            Assert.Equal("folder/report.csv", recordedPut.Key);
            Assert.Equal("remote-data", recordedPut.Body);
            Assert.Equal("finance", recordedPut.Metadata["owner"]);
            Assert.Equal("eu", recordedPut.Tags["region"]);

            await store.DeleteObjectAsync("src", "folder/report.csv", null, CancellationToken.None);
            var delRun = await engine.ProcessPendingTasksAsync(50, cancellationToken: CancellationToken.None);
            Assert.Equal(1, delRun.ReplicatedCount);

            var recordedDelete = Assert.Single(client.DeleteCalls);
            Assert.Equal("remote-dest", recordedDelete.Destination.ResolveBucketName());
            Assert.Equal("folder/report.csv", recordedDelete.Key);
        }
        finally
        {
            DeleteDir(root);
        }
    }

    [Fact]
    public async Task TagUpdateEnqueuesTagFilteredRuleWithoutDuplicatingPrefixRuleTasks()
    {
        var root = TempDir();
        try
        {
            await using var store = CreateStore(root);
            await store.CreateBucketAsync("src", CancellationToken.None);
            await store.CreateBucketAsync("dst-all", CancellationToken.None);
            await store.CreateBucketAsync("dst-vip", CancellationToken.None);
            await store.PutBucketVersioningAsync("src", BucketVersioningStatuses.Enabled, CancellationToken.None);

            await store.PutBucketReplicationAsync(
                "src",
                new BucketReplicationConfiguration(
                    "role",
                    [
                        new BucketReplicationRule(
                            "all-rule",
                            1,
                            ReplicationRuleStatuses.Enabled,
                            "",
                            null,
                            ReplicationRuleStatuses.Disabled,
                            new ReplicationDestination("dst-all")),
                        new BucketReplicationRule(
                            "vip-rule",
                            2,
                            ReplicationRuleStatuses.Enabled,
                            "",
                            new Dictionary<string, string> { ["tier"] = "vip" },
                            ReplicationRuleStatuses.Disabled,
                            new ReplicationDestination("dst-vip"))
                    ]),
                CancellationToken.None);

            ObjectInfo uploaded;
            await using (var payload = new MemoryStream(Encoding.UTF8.GetBytes("tagged-later")))
            {
                uploaded = await store.PutObjectAsync(
                    new PutObjectRequest("src", "file.txt", payload, "text/plain", new Dictionary<string, string>(), null, null),
                    CancellationToken.None);
            }

            // Initially only all-rule matched.
            Assert.Single(await store.ListReplicationTasksAsync(cancellationToken: CancellationToken.None));

            // Adding tier=vip tag should enqueue vip-rule without duplicating all-rule.
            await store.PutObjectTaggingAsync(
                "src",
                "file.txt",
                uploaded.VersionId,
                new ObjectTagSet(new Dictionary<string, string> { ["tier"] = "vip" }),
                CancellationToken.None);

            var tasks = await store.ListReplicationTasksAsync(cancellationToken: CancellationToken.None);
            Assert.Equal(2, tasks.Count);
            Assert.Contains(tasks, task => task.RuleId == "all-rule");
            Assert.Contains(tasks, task => task.RuleId == "vip-rule");
        }
        finally
        {
            DeleteDir(root);
        }
    }

    private static XlFsStore CreateStore(string root, int maxAttempts = 5, int baseRetryDelaySeconds = 5)
    {
        return new XlFsStore(Options.Create(new XlFsOptions
        {
            ObjectsPath = Path.Combine(root, "objects"),
            Disks = [Path.Combine(root, "disk0"), Path.Combine(root, "disk1")],
            DeploymentId = "repl-unit-" + Guid.NewGuid().ToString("N"),
            SetId = "set-1",
            ReplicationMaxAttempts = maxAttempts,
            ReplicationBaseRetryDelaySeconds = baseRetryDelaySeconds
        }));
    }

    private static string TempDir()
    {
        var path = Path.Combine(Path.GetTempPath(), "means-repl-unit", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    private static void DeleteDir(string path)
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

    private sealed class RecordingReplicationClient : IObjectReplicationClient
    {
        public List<(ReplicationDestination Destination, string Key, string Body, IReadOnlyDictionary<string, string> Metadata, IReadOnlyDictionary<string, string> Tags)> PutCalls { get; } = [];

        public List<(ReplicationDestination Destination, string Key)> DeleteCalls { get; } = [];

        public async Task ReplicateObjectAsync(
            ReplicationDestination destination,
            RemoteReplicationObject sourceObject,
            CancellationToken cancellationToken)
        {
            using var reader = new StreamReader(sourceObject.Content, Encoding.UTF8, leaveOpen: true);
            var body = await reader.ReadToEndAsync(cancellationToken);
            PutCalls.Add((
                destination,
                sourceObject.Key,
                body,
                new Dictionary<string, string>(sourceObject.Metadata, StringComparer.OrdinalIgnoreCase),
                new Dictionary<string, string>(sourceObject.Tags, StringComparer.OrdinalIgnoreCase)));
        }

        public Task ReplicateDeleteMarkerAsync(
            ReplicationDestination destination,
            string key,
            CancellationToken cancellationToken)
        {
            DeleteCalls.Add((destination, key));
            return Task.CompletedTask;
        }
    }
}
