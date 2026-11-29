using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Means.Core;

namespace Means.Infrastructure.XlFs;

public sealed partial class XlFsStore
{
    public async Task<AccessKeyCredential?> GetCredentialAsync(string accessKey, CancellationToken cancellationToken)
    {
        await EnsureInitializedAsync(cancellationToken);
        var record = await Db.GetJsonAsync<XlAccessKeyRecord>(Keys.AccessKey(accessKey), cancellationToken);
        if (record is not null)
        {
            var principalArn = !string.IsNullOrWhiteSpace(record.UserName)
                ? $"arn:aws:iam::means:user/{record.UserName}"
                : $"arn:aws:iam::means:access-key/{record.AccessKey}";
            return new AccessKeyCredential(
                record.AccessKey,
                record.SecretKey,
                record.Enabled,
                record.PolicyJson,
                record.TenantId,
                record.UserName,
                principalArn,
                IsTemporary: false);
        }

        var session = await Db.GetJsonAsync<StsSessionCredential>(Keys.StsSession(accessKey), cancellationToken);
        if (session is not null)
        {
            return new AccessKeyCredential(
                session.AccessKeyId,
                session.SecretAccessKey,
                Enabled: true,
                PolicyJson: null,
                TenantId: session.TenantId,
                UserName: session.UserName,
                PrincipalArn: session.PrincipalArn,
                IsTemporary: true,
                SessionToken: session.SessionToken,
                ExpiresAt: session.Expiration,
                AssumedRoleName: session.AssumedRoleName,
                SessionPolicyJson: session.InlinePolicyJson,
                EffectivePolicies: session.EffectivePolicies);
        }

        return null;
    }

    public async Task<string?> GetPolicyAsync(string bucketName, CancellationToken cancellationToken)
    {
        await EnsureInitializedAsync(cancellationToken);
        return await Db.GetJsonAsync<string>(Keys.Policy(bucketName), cancellationToken);
    }

    public async Task PutPolicyAsync(string bucketName, string policyJson, CancellationToken cancellationToken)
    {
        await EnsureBucketAsync(bucketName, cancellationToken);
        await Db.PutJsonAsync(Keys.Policy(bucketName), policyJson, cancellationToken);
    }

    public async Task DeletePolicyAsync(string bucketName, CancellationToken cancellationToken)
    {
        await EnsureInitializedAsync(cancellationToken);
        await Db.PutBatchAsync([new LogDbMutation(Keys.Policy(bucketName), null, true)], cancellationToken);
    }

    public async Task<ConsoleStorageMetrics> GetStorageMetricsAsync(CancellationToken cancellationToken)
    {
        await EnsureInitializedAsync(cancellationToken);
        var buckets = await Db.ScanPrefixAsync(Keys.BucketPrefix, 100_000, null, cancellationToken);
        var objects = await CurrentObjectRecordsAsync(cancellationToken);
        return new ConsoleStorageMetrics(
            buckets.Count,
            objects.LongCount(record => !record.IsDeleteMarker),
            objects.Where(record => !record.IsDeleteMarker).Sum(record => record.ContentLength));
    }

    public async Task<IReadOnlyList<BucketUsageInfo>> ListBucketUsageAsync(CancellationToken cancellationToken)
    {
        await EnsureInitializedAsync(cancellationToken);
        var objects = await CurrentObjectRecordsAsync(cancellationToken);
        var usage = objects.Where(record => !record.IsDeleteMarker)
            .GroupBy(record => record.BucketName, StringComparer.Ordinal)
            .ToDictionary(
                group => group.Key,
                group => (Count: group.LongCount(), Bytes: group.Sum(record => record.ContentLength)),
                StringComparer.Ordinal);
        return (await ListBucketsAsync(cancellationToken))
            .Select(bucket =>
            {
                usage.TryGetValue(bucket.Name, out var value);
                return new BucketUsageInfo(bucket.Name, bucket.CreatedAt, value.Count, value.Bytes);
            })
            .ToArray();
    }

    public async Task<BucketConsoleSummary> GetBucketSummaryAsync(
        string bucketName,
        DateTimeOffset startUtc,
        DateTimeOffset endUtc,
        CancellationToken cancellationToken)
    {
        var bucket = await GetBucketAsync(bucketName, cancellationToken)
            ?? throw new MeansException(MeansErrorCodes.NoSuchBucket, "Bucket does not exist.", 404);
        var objects = (await CurrentObjectRecordsAsync(cancellationToken))
            .Where(record => string.Equals(record.BucketName, bucketName, StringComparison.Ordinal) && !record.IsDeleteMarker)
            .ToArray();
        var metrics = await ReadMetricAggregatesAsync(startUtc, endUtc, cancellationToken);
        var bucketMetrics = metrics
            .Where(metric => string.Equals(metric.BucketName, bucketName, StringComparison.Ordinal))
            .ToArray();
        return new BucketConsoleSummary(
            bucket.Name,
            bucket.CreatedAt,
            objects.LongLength,
            objects.Sum(record => record.ContentLength),
            bucketMetrics.Sum(metric => metric.RequestCount),
            bucketMetrics.Sum(metric => metric.ErrorCount),
            bucketMetrics.Sum(metric => metric.IngressBytes),
            bucketMetrics.Sum(metric => metric.EgressBytes),
            bucketMetrics.Sum(metric => metric.PutCount),
            bucketMetrics.Sum(metric => metric.GetCount),
            bucketMetrics.Sum(metric => metric.DeleteCount),
            bucketMetrics.Sum(metric => metric.HeadCount),
            bucketMetrics.Sum(metric => metric.ListCount),
            bucketMetrics.Length == 0 ? null : bucketMetrics.Max(metric => metric.LastActivityAt));
    }

    public async Task<ClusterDiagnostics> GetClusterDiagnosticsAsync(
        DateTimeOffset offlineBeforeUtc,
        CancellationToken cancellationToken)
    {
        await EnsureInitializedAsync(cancellationToken);
        var topology = await GetClusterTopologyAsync(offlineBeforeUtc, cancellationToken);
        var objects = (await CurrentObjectRecordsAsync(cancellationToken))
            .Where(record => !record.IsDeleteMarker)
            .ToArray();
        long replicaRecords = 0;
        long existingReplicaFiles = 0;
        long missingReplicaFiles = 0;
        long missingReplicaObjects = 0;
        long underReplicated = 0;
        long objectsWithoutReplicaManifest = 0;
        long degradedObjects = 0;
        long recoverableDegradedObjects = 0;
        long unrecoverableObjects = 0;
        long readQuorumLostObjects = 0;
        long writeQuorumLostObjects = 0;
        foreach (var record in objects)
        {
            var manifest = await TryReadManifestAsync(record, cancellationToken);
            if (manifest is null)
            {
                missingReplicaObjects++;
                underReplicated++;
                objectsWithoutReplicaManifest++;
                unrecoverableObjects++;
                readQuorumLostObjects++;
                writeQuorumLostObjects++;
                continue;
            }

            if (await CountUnavailableManifestReplicasAsync(manifest, cancellationToken) > 0)
            {
                objectsWithoutReplicaManifest++;
            }

            var objectMissingFiles = 0;
            var objectReadQuorumLost = manifest.Parts.Count == 0;
            var objectWriteQuorumLost = manifest.Parts.Count == 0;
            var objectUnrecoverable = manifest.Parts.Count == 0;
            foreach (var part in manifest.Parts)
            {
                var partExisting = 0;
                var availableSetIndexes = new List<int>(part.Shards.Count);
                foreach (var shard in part.Shards)
                {
                    replicaRecords++;
                    var probe = await ProbeShardAsync(shard, verifyChecksum: false, cancellationToken);
                    if (probe.Status == ShardProbeStatus.Available)
                    {
                        existingReplicaFiles++;
                        partExisting++;
                        availableSetIndexes.Add(shard.SetIndex);
                    }
                    else
                    {
                        missingReplicaFiles++;
                        objectMissingFiles++;
                    }
                }

                var readQuorum = Math.Max(1, manifest.Erasure.ReadQuorum);
                var writeQuorum = Math.Max(1, manifest.Erasure.WriteQuorum);
                var partRecoverable = IsReedSolomonErasure(manifest)
                    ? CanRecoverErasureData(manifest.Erasure.DataShards, availableSetIndexes)
                    : partExisting >= readQuorum;

                if (!partRecoverable)
                {
                    objectUnrecoverable = true;
                }

                if (partExisting < readQuorum || !partRecoverable)
                {
                    objectReadQuorumLost = true;
                }

                if (partExisting < writeQuorum)
                {
                    objectWriteQuorumLost = true;
                }
            }

            if (objectMissingFiles > 0)
            {
                missingReplicaObjects++;
                degradedObjects++;
                if (!objectUnrecoverable)
                {
                    recoverableDegradedObjects++;
                }
            }

            if (objectWriteQuorumLost)
            {
                underReplicated++;
            }

            if (objectUnrecoverable)
            {
                unrecoverableObjects++;
            }

            if (objectReadQuorumLost)
            {
                readQuorumLostObjects++;
            }

            if (objectWriteQuorumLost)
            {
                writeQuorumLostObjects++;
            }
        }

        var healRows = await Db.ScanPrefixAsync(Keys.HealPrefix, 100_000, null, cancellationToken);
        var generatedAt = DateTimeOffset.UtcNow;
        var healRecords = new List<XlHealRecord>(healRows.Count);
        foreach (var row in healRows)
        {
            try
            {
                healRecords.Add(DeserializeHealRecord(row.Value, generatedAt));
            }
            catch
            {
            }
        }

        var diskCount = topology.Nodes.SelectMany(node => node.Disks).Count();
        var onlineDiskCount = topology.Nodes.SelectMany(node => node.Disks)
            .Count(disk => disk.Status == StorageDiskStatuses.Online);
        var totalCapacity = topology.Pools.Sum(pool => pool.TotalBytes);
        var availableCapacity = topology.Pools.Sum(pool => pool.AvailableBytes);
        var bucketCount = (await ListBucketsAsync(cancellationToken)).Count;
        var ecProfiles = await ListErasureCodingProfilesAsync(cancellationToken);
        return new ClusterDiagnostics(
            generatedAt,
            new ClusterDiagnosticsSummary(
                bucketCount,
                objects.LongLength,
                objects.Sum(record => record.ContentLength),
                topology.Nodes.Count,
                topology.Nodes.Count(node => node.Status == ClusterNodeStatuses.Online),
                topology.Nodes.Count(node => node.Status != ClusterNodeStatuses.Online),
                topology.Pools.Count,
                diskCount,
                onlineDiskCount,
                diskCount - onlineDiskCount,
                totalCapacity,
                availableCapacity,
                Math.Max(0, totalCapacity - availableCapacity)),
            topology,
            new ObjectReplicaDiagnostics(
                Math.Max(1, _options.ReplicaCount),
                objects.LongLength,
                replicaRecords,
                replicaRecords,
                existingReplicaFiles,
                missingReplicaFiles,
                missingReplicaObjects,
                underReplicated,
                objectsWithoutReplicaManifest,
                degradedObjects,
                recoverableDegradedObjects,
                unrecoverableObjects,
                readQuorumLostObjects,
                writeQuorumLostObjects),
            BuildRepairQueueDiagnostics(healRecords, generatedAt),
            BuildMetadataDiagnostics(topology),
            new ErasureCodingDiagnostics(
                ecProfiles.Count,
                ecProfiles.Count(profile => profile.Enabled),
                ecProfiles.Count(profile => !profile.Enabled)),
            new ClusterInternalTransportDiagnostics(false, 0, 0, 0, 0),
            BuildCapacityAdmissionDiagnostics(topology),
            BuildPlacementPolicyDiagnostics(topology),
            []);
    }

    private MetadataDiagnostics BuildMetadataDiagnostics(ClusterTopology topology)
    {
        var stats = Db.GetStats();
        var syncMode = NormalizeMetaSyncMode(stats.SyncMode);
        const bool sharedNamespace = false;
        return new MetadataDiagnostics(
            0,
            0,
            syncMode,
            string.Equals(syncMode, XlMetaSyncModes.Always, StringComparison.OrdinalIgnoreCase),
            sharedNamespace,
            !sharedNamespace && topology.Nodes.Count(node => string.Equals(node.Status, ClusterNodeStatuses.Online, StringComparison.Ordinal)) > 1,
            stats.WalBytes,
            stats.KeyCount);
    }

    private static string NormalizeMetaSyncMode(string? syncMode)
    {
        if (string.Equals(syncMode, XlMetaSyncModes.Batch, StringComparison.OrdinalIgnoreCase))
        {
            return XlMetaSyncModes.Batch;
        }

        if (string.Equals(syncMode, XlMetaSyncModes.None, StringComparison.OrdinalIgnoreCase))
        {
            return XlMetaSyncModes.None;
        }

        return XlMetaSyncModes.Always;
    }

    private CapacityAdmissionDiagnostics BuildCapacityAdmissionDiagnostics(ClusterTopology topology)
    {
        var minimumBytes = DiskMinAvailableBytesAfterWrite;
        var minimumPercent = Math.Clamp(_options.DiskMinAvailablePercentAfterWrite, 0, 95);
        var onlineDisks = topology.Nodes
            .Where(node => string.Equals(node.Status, ClusterNodeStatuses.Online, StringComparison.Ordinal))
            .SelectMany(node => node.Disks)
            .Where(disk => string.Equals(disk.Status, StorageDiskStatuses.Online, StringComparison.Ordinal))
            .ToArray();
        var writableDiskIds = onlineDisks
            .Where(disk => WritableBytesAfterReserve(disk, minimumBytes, minimumPercent) > 0)
            .Select(DiskTopologyKey)
            .ToHashSet(StringComparer.Ordinal);
        var writablePools = onlineDisks
            .GroupBy(disk => disk.PoolId, StringComparer.Ordinal)
            .Count(group => group.Any(disk => writableDiskIds.Contains(DiskTopologyKey(disk))));
        var poolsWithOnlineDisks = onlineDisks
            .Select(disk => disk.PoolId)
            .Distinct(StringComparer.Ordinal)
            .Count();

        return new CapacityAdmissionDiagnostics(
            minimumBytes > 0 || minimumPercent > 0,
            minimumBytes,
            minimumPercent,
            writableDiskIds.Count,
            Math.Max(0, onlineDisks.Length - writableDiskIds.Count),
            writablePools,
            Math.Max(0, poolsWithOnlineDisks - writablePools),
            onlineDisks.Length == 0
                ? 0
                : onlineDisks.Max(disk => WritableBytesAfterReserve(disk, minimumBytes, minimumPercent)));
    }

    private static long WritableBytesAfterReserve(StorageDiskInfo disk, long minimumBytes, double minimumPercent)
    {
        var reservedBytes = Math.Max(
            Math.Max(0, minimumBytes),
            (long)Math.Ceiling(Math.Max(0, disk.TotalBytes) * Math.Clamp(minimumPercent, 0, 95) / 100d));
        return Math.Max(0, disk.AvailableBytes - reservedBytes);
    }

    private static string DiskTopologyKey(StorageDiskInfo disk)
    {
        return disk.NodeId + ":" + disk.DiskId;
    }

    private PlacementPolicyDiagnostics BuildPlacementPolicyDiagnostics(ClusterTopology topology)
    {
        var minimumFaultDomains = Math.Max(0, _options.PlacementMinFaultDomains);
        var minimumBytes = DiskMinAvailableBytesAfterWrite;
        var minimumPercent = Math.Clamp(_options.DiskMinAvailablePercentAfterWrite, 0, 95);
        var onlineNodesById = topology.Nodes
            .Where(node => string.Equals(node.Status, ClusterNodeStatuses.Online, StringComparison.Ordinal))
            .ToDictionary(node => node.NodeId, StringComparer.Ordinal);
        var onlineDisks = onlineNodesById.Values
            .SelectMany(node => node.Disks.Select(disk => (Node: node, Disk: disk)))
            .Where(item => string.Equals(item.Disk.Status, StorageDiskStatuses.Online, StringComparison.Ordinal))
            .ToArray();
        var writable = onlineDisks
            .Where(item => WritableBytesAfterReserve(item.Disk, minimumBytes, minimumPercent) > 0)
            .ToArray();
        var onlineFaultDomainCount = onlineDisks
            .Select(item => NormalizeFaultDomain(item.Node.FaultDomain, item.Node.NodeId))
            .Distinct(StringComparer.Ordinal)
            .Count();
        var writableFaultDomainCount = writable
            .Select(item => NormalizeFaultDomain(item.Node.FaultDomain, item.Node.NodeId))
            .Distinct(StringComparer.Ordinal)
            .Count();
        var required = minimumFaultDomains <= 0 ? 0 : minimumFaultDomains;
        var pools = writable
            .GroupBy(item => item.Disk.PoolId, StringComparer.Ordinal)
            .Select(group => group
                .Select(item => NormalizeFaultDomain(item.Node.FaultDomain, item.Node.NodeId))
                .Distinct(StringComparer.Ordinal)
                .Count())
            .ToArray();

        return new PlacementPolicyDiagnostics(
            minimumFaultDomains,
            onlineFaultDomainCount,
            writableFaultDomainCount,
            required == 0 ? pools.Length : pools.Count(count => count >= required),
            required == 0 ? 0 : pools.Count(count => count < required));
    }

    public async Task<BucketSettings> GetBucketSettingsAsync(string bucketName, CancellationToken cancellationToken)
    {
        await EnsureBucketAsync(bucketName, cancellationToken);
        return await Db.GetJsonAsync<BucketSettings>(Keys.BucketSettings(bucketName), cancellationToken)
            ?? new BucketSettings(
                bucketName,
                new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
                new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
                null);
    }

    public async Task SaveBucketSettingsAsync(BucketSettings settings, CancellationToken cancellationToken)
    {
        await EnsureBucketAsync(settings.BucketName, cancellationToken);
        var saved = settings with { UpdatedAt = settings.UpdatedAt ?? DateTimeOffset.UtcNow };
        await Db.PutJsonAsync(Keys.BucketSettings(settings.BucketName), saved, cancellationToken);
    }

    private readonly System.Collections.Concurrent.ConcurrentDictionary<(DateTimeOffset HourUtc, string BucketName), PendingMetricDelta> _pendingMetrics = new();
    private readonly SemaphoreSlim _metricFlushLock = new(1, 1);
    private long _lastMetricFlushTicks;
    private static readonly long MetricFlushIntervalTicks = TimeSpan.FromSeconds(5).Ticks;

    public async Task RecordRequestMetricAsync(ConsoleRequestMetric metric, CancellationToken cancellationToken)
    {
        await EnsureInitializedAsync(cancellationToken);
        var occurredAt = metric.OccurredAt.ToUniversalTime();
        var hourUtc = TruncateToHour(occurredAt);
        var bucketName = metric.BucketName ?? string.Empty;
        var method = metric.Method.ToUpperInvariant();
        var delta = _pendingMetrics.GetOrAdd((hourUtc, bucketName), _ => new PendingMetricDelta());
        delta.Add(
            metric.IsError,
            Math.Max(0, metric.IngressBytes),
            Math.Max(0, metric.EgressBytes),
            method == "PUT" && !metric.IsListOperation,
            method == "GET" && !metric.IsListOperation,
            method == "DELETE" && !metric.IsListOperation,
            method == "HEAD" && !metric.IsListOperation,
            metric.IsListOperation,
            occurredAt);

        var nowTicks = DateTimeOffset.UtcNow.UtcTicks;
        var lastTicks = Interlocked.Read(ref _lastMetricFlushTicks);
        if (nowTicks - lastTicks >= MetricFlushIntervalTicks
            && Interlocked.CompareExchange(ref _lastMetricFlushTicks, nowTicks, lastTicks) == lastTicks)
        {
            await FlushPendingMetricsAsync(cancellationToken);
        }
    }

    private async Task FlushPendingMetricsAsync(CancellationToken cancellationToken)
    {
        if (_pendingMetrics.IsEmpty)
        {
            return;
        }

        await _metricFlushLock.WaitAsync(cancellationToken);
        try
        {
            var drained = new List<((DateTimeOffset HourUtc, string BucketName) Key, PendingMetricSnapshot Snapshot)>();
            foreach (var key in _pendingMetrics.Keys.ToArray())
            {
                if (_pendingMetrics.TryRemove(key, out var delta))
                {
                    var snapshot = delta.TakeSnapshot();
                    if (snapshot.RequestCount > 0)
                    {
                        drained.Add((key, snapshot));
                    }
                }
            }

            if (drained.Count == 0)
            {
                return;
            }

            var mutations = new List<LogDbMutation>(drained.Count);
            foreach (var (key, snap) in drained)
            {
                var dbKey = Keys.Metric(key.HourUtc, key.BucketName);
                var existing = await Db.GetJsonAsync<XlRequestMetricAggregate>(dbKey, cancellationToken);
                var updated = new XlRequestMetricAggregate(
                    key.HourUtc,
                    key.BucketName,
                    (existing?.RequestCount ?? 0) + snap.RequestCount,
                    (existing?.ErrorCount ?? 0) + snap.ErrorCount,
                    (existing?.IngressBytes ?? 0) + snap.IngressBytes,
                    (existing?.EgressBytes ?? 0) + snap.EgressBytes,
                    (existing?.PutCount ?? 0) + snap.PutCount,
                    (existing?.GetCount ?? 0) + snap.GetCount,
                    (existing?.DeleteCount ?? 0) + snap.DeleteCount,
                    (existing?.HeadCount ?? 0) + snap.HeadCount,
                    (existing?.ListCount ?? 0) + snap.ListCount,
                    existing is null || snap.LastActivityAt > existing.LastActivityAt ? snap.LastActivityAt : existing.LastActivityAt);
                mutations.Add(new LogDbMutation(dbKey, Serialize(updated), false));
            }

            await Db.PutBatchAsync(mutations, cancellationToken);
            Interlocked.Exchange(ref _lastMetricFlushTicks, DateTimeOffset.UtcNow.UtcTicks);
        }
        finally
        {
            _metricFlushLock.Release();
        }
    }

    private sealed class PendingMetricDelta
    {
        private readonly object _sync = new();
        private long _requestCount;
        private long _errorCount;
        private long _ingressBytes;
        private long _egressBytes;
        private long _putCount;
        private long _getCount;
        private long _deleteCount;
        private long _headCount;
        private long _listCount;
        private DateTimeOffset _lastActivityAt = DateTimeOffset.MinValue;

        public void Add(
            bool isError,
            long ingressBytes,
            long egressBytes,
            bool isPut,
            bool isGet,
            bool isDelete,
            bool isHead,
            bool isList,
            DateTimeOffset occurredAt)
        {
            lock (_sync)
            {
                _requestCount++;
                if (isError) _errorCount++;
                _ingressBytes += ingressBytes;
                _egressBytes += egressBytes;
                if (isPut) _putCount++;
                if (isGet) _getCount++;
                if (isDelete) _deleteCount++;
                if (isHead) _headCount++;
                if (isList) _listCount++;
                if (occurredAt > _lastActivityAt) _lastActivityAt = occurredAt;
            }
        }

        public PendingMetricSnapshot TakeSnapshot()
        {
            lock (_sync)
            {
                return new PendingMetricSnapshot(
                    _requestCount,
                    _errorCount,
                    _ingressBytes,
                    _egressBytes,
                    _putCount,
                    _getCount,
                    _deleteCount,
                    _headCount,
                    _listCount,
                    _lastActivityAt);
            }
        }
    }

    private readonly record struct PendingMetricSnapshot(
        long RequestCount,
        long ErrorCount,
        long IngressBytes,
        long EgressBytes,
        long PutCount,
        long GetCount,
        long DeleteCount,
        long HeadCount,
        long ListCount,
        DateTimeOffset LastActivityAt);

    public async Task<IReadOnlyList<ConsoleHourlyMetric>> ListHourlyMetricsAsync(
        DateTimeOffset startUtc,
        DateTimeOffset endUtc,
        CancellationToken cancellationToken)
    {
        var metrics = await ReadMetricAggregatesAsync(startUtc, endUtc, cancellationToken);
        return metrics.GroupBy(metric => metric.HourUtc)
            .OrderBy(group => group.Key)
            .Select(group => new ConsoleHourlyMetric(
                group.Key,
                group.Sum(metric => metric.RequestCount),
                group.Sum(metric => metric.ErrorCount),
                group.Sum(metric => metric.IngressBytes),
                group.Sum(metric => metric.EgressBytes),
                group.Sum(metric => metric.PutCount),
                group.Sum(metric => metric.GetCount),
                group.Sum(metric => metric.DeleteCount),
                group.Sum(metric => metric.HeadCount),
                group.Sum(metric => metric.ListCount)))
            .ToArray();
    }

    public async Task<IReadOnlyList<ConsoleBucketActivity>> ListBucketActivityAsync(
        DateTimeOffset startUtc,
        DateTimeOffset endUtc,
        int limit,
        CancellationToken cancellationToken)
    {
        var metrics = await ReadMetricAggregatesAsync(startUtc, endUtc, cancellationToken);
        return metrics.Where(metric => !string.IsNullOrEmpty(metric.BucketName))
            .GroupBy(metric => metric.BucketName, StringComparer.Ordinal)
            .Select(group => new ConsoleBucketActivity(
                group.Key,
                group.Sum(metric => metric.RequestCount),
                group.Sum(metric => metric.ErrorCount),
                group.Sum(metric => metric.IngressBytes),
                group.Sum(metric => metric.EgressBytes),
                group.Max(metric => metric.LastActivityAt)))
            .OrderByDescending(activity => activity.LastActivityAt)
            .ThenByDescending(activity => activity.RequestCount)
            .Take(Math.Clamp(limit, 1, 50))
            .ToArray();
    }

    public async Task<SystemSettings?> GetSystemSettingsAsync(CancellationToken cancellationToken)
    {
        await EnsureInitializedAsync(cancellationToken);
        return await Db.GetJsonAsync<SystemSettings>(Keys.SystemSettings, cancellationToken);
    }

    public async Task SaveSystemSettingsAsync(SystemSettings settings, CancellationToken cancellationToken)
    {
        await EnsureInitializedAsync(cancellationToken);
        _ = SystemSettings.ValidateMaxUploadSizeBytes(settings.MaxUploadSizeBytes);
        _ = SystemSettings.NormalizePublicOrigin(settings.PublicOrigin);
        await Db.PutJsonAsync(Keys.SystemSettings, settings, cancellationToken);
    }

    public async Task<IReadOnlyList<AccessKeyInfo>> ListAccessKeysAsync(CancellationToken cancellationToken)
    {
        await EnsureInitializedAsync(cancellationToken);
        var rows = await Db.ScanPrefixAsync(Keys.AccessKeyPrefix, 100_000, null, cancellationToken);
        return rows.Select(row => Deserialize<XlAccessKeyRecord>(row.Value))
            .OrderByDescending(record => record.CreatedAt)
            .Select(record => new AccessKeyInfo(
                record.AccessKey,
                record.Enabled,
                record.CreatedAt,
                HasPolicy: !string.IsNullOrWhiteSpace(record.PolicyJson),
                TenantId: record.TenantId,
                UserName: record.UserName))
            .ToArray();
    }

    public async Task<AccessKeySecretResult> CreateAccessKeyAsync(
        string? accessKey,
        string? policyJson,
        CancellationToken cancellationToken)
    {
        await EnsureInitializedAsync(cancellationToken);
        var key = string.IsNullOrWhiteSpace(accessKey) ? "means_" + RandomHex(10) : accessKey.Trim();
        if (await Db.GetAsync(Keys.AccessKey(key), cancellationToken) is not null)
        {
            throw new MeansException(MeansErrorCodes.InvalidArgument, "Access key already exists.", 409);
        }

        var normalizedPolicy = NormalizeAccessKeyPolicy(policyJson);
        var secret = RandomHex(32);
        var createdAt = DateTimeOffset.UtcNow;
        var record = new XlAccessKeyRecord(key, secret, true, createdAt, normalizedPolicy);
        await Db.PutJsonAsync(Keys.AccessKey(key), record, cancellationToken);
        return new AccessKeySecretResult(key, secret, true, createdAt, HasPolicy: normalizedPolicy is not null);
    }

    public async Task DeleteAccessKeyAsync(string accessKey, CancellationToken cancellationToken)
    {
        await EnsureInitializedAsync(cancellationToken);
        var key = accessKey.Trim();
        var existing = await Db.GetJsonAsync<XlAccessKeyRecord>(Keys.AccessKey(key), cancellationToken)
            ?? throw new MeansException(MeansErrorCodes.InvalidArgument, "Access key does not exist.", 404);

        await EnsureNotLastEnabledAccessKeyAsync(key, existing.Enabled, intendedEnabled: false, cancellationToken);
        await Db.PutBatchAsync([new LogDbMutation(Keys.AccessKey(key), null, true)], cancellationToken);
    }

    public async Task SetAccessKeyEnabledAsync(string accessKey, bool enabled, CancellationToken cancellationToken)
    {
        await EnsureInitializedAsync(cancellationToken);
        var key = accessKey.Trim();
        var existing = await Db.GetJsonAsync<XlAccessKeyRecord>(Keys.AccessKey(key), cancellationToken)
            ?? throw new MeansException(MeansErrorCodes.InvalidArgument, "Access key does not exist.", 404);

        if (existing.Enabled == enabled)
        {
            return;
        }

        await EnsureNotLastEnabledAccessKeyAsync(key, existing.Enabled, intendedEnabled: enabled, cancellationToken);
        await Db.PutJsonAsync(
            Keys.AccessKey(key),
            existing with { Enabled = enabled },
            cancellationToken);
    }

    private async Task EnsureNotLastEnabledAccessKeyAsync(
        string accessKey,
        bool currentlyEnabled,
        bool intendedEnabled,
        CancellationToken cancellationToken)
    {
        if (!currentlyEnabled || intendedEnabled)
        {
            return;
        }

        var rows = await Db.ScanPrefixAsync(Keys.AccessKeyPrefix, 100_000, null, cancellationToken);
        var otherEnabledExists = rows
            .Select(row => Deserialize<XlAccessKeyRecord>(row.Value))
            .Any(record =>
                record.Enabled
                && !string.Equals(record.AccessKey, accessKey, StringComparison.Ordinal));
        if (!otherEnabledExists)
        {
            throw new MeansException(
                MeansErrorCodes.InvalidArgument,
                "At least one enabled access key must remain. Create or enable another key first.",
                400);
        }
    }

    public async Task<string?> GetAccessKeyPolicyAsync(string accessKey, CancellationToken cancellationToken)
    {
        await EnsureInitializedAsync(cancellationToken);
        var record = await Db.GetJsonAsync<XlAccessKeyRecord>(Keys.AccessKey(accessKey), cancellationToken)
            ?? throw new MeansException(MeansErrorCodes.InvalidArgument, "Access key does not exist.", 404);
        return string.IsNullOrWhiteSpace(record.PolicyJson) ? null : record.PolicyJson;
    }

    public async Task PutAccessKeyPolicyAsync(string accessKey, string policyJson, CancellationToken cancellationToken)
    {
        await EnsureInitializedAsync(cancellationToken);
        var record = await Db.GetJsonAsync<XlAccessKeyRecord>(Keys.AccessKey(accessKey), cancellationToken)
            ?? throw new MeansException(MeansErrorCodes.InvalidArgument, "Access key does not exist.", 404);
        var normalizedPolicy = NormalizeAccessKeyPolicy(policyJson)
            ?? throw new MeansException(MeansErrorCodes.InvalidArgument, "Policy is required.", 400);
        await Db.PutJsonAsync(
            Keys.AccessKey(accessKey),
            record with { PolicyJson = normalizedPolicy },
            cancellationToken);
    }

    public async Task DeleteAccessKeyPolicyAsync(string accessKey, CancellationToken cancellationToken)
    {
        await EnsureInitializedAsync(cancellationToken);
        var record = await Db.GetJsonAsync<XlAccessKeyRecord>(Keys.AccessKey(accessKey), cancellationToken)
            ?? throw new MeansException(MeansErrorCodes.InvalidArgument, "Access key does not exist.", 404);
        if (string.IsNullOrWhiteSpace(record.PolicyJson))
        {
            return;
        }

        await Db.PutJsonAsync(
            Keys.AccessKey(accessKey),
            record with { PolicyJson = null },
            cancellationToken);
    }

    private static string? NormalizeAccessKeyPolicy(string? policyJson)
    {
        if (string.IsNullOrWhiteSpace(policyJson))
        {
            return null;
        }

        return policyJson.Trim();
    }

    private async Task InitializeAuditChainStateAsync(CancellationToken cancellationToken)
    {
        var rows = await Db.ScanAllPrefixAsync(Keys.AuditPrefix, cancellationToken);
        if (rows.Count == 0)
        {
            _auditId = 0;
            _auditSequence = 0;
            _lastAuditHash = AuditGenesisHash;
            return;
        }

        var entries = rows.Select(row => Deserialize<AuditEntry>(row.Value))
            .OrderBy(entry => entry.SequenceNumber)
            .ThenBy(entry => entry.Id)
            .ToArray();
        var latest = entries[^1];
        _auditId = entries.Max(entry => entry.Id);
        _auditSequence = latest.SequenceNumber > 0 ? latest.SequenceNumber : entries.Length;
        _lastAuditHash = !string.IsNullOrWhiteSpace(latest.EntryHash) ? latest.EntryHash : AuditGenesisHash;
    }

    public async Task AppendAuditAsync(AuditEntry entry, CancellationToken cancellationToken)
    {
        await EnsureInitializedAsync(cancellationToken);
        await _auditLock.WaitAsync(cancellationToken);
        try
        {
            var occurredAt = entry.OccurredAt == default
                ? DateTimeOffset.UtcNow
                : entry.OccurredAt.ToUniversalTime();
            var candidateId = entry.Id > 0 ? entry.Id : DateTimeOffset.UtcNow.UtcTicks;
            var id = Math.Max(_auditId + 1, candidateId);
            var sequence = _auditSequence + 1;
            var previousHash = _lastAuditHash;
            var entryHash = ComputeAuditHash(
                sequence,
                occurredAt,
                entry.Actor,
                entry.Action,
                entry.Resource,
                entry.Status,
                entry.Message,
                previousHash);

            var stored = entry with
            {
                Id = id,
                OccurredAt = occurredAt,
                SequenceNumber = sequence,
                PreviousHash = previousHash,
                EntryHash = entryHash
            };

            await Db.PutJsonAsync(Keys.Audit(id), stored, cancellationToken);
            _auditId = id;
            _auditSequence = sequence;
            _lastAuditHash = entryHash;

            await TryAppendAuditFileSinkAsync(stored, cancellationToken);
        }
        finally
        {
            _auditLock.Release();
        }
    }

    public async Task<IReadOnlyList<AuditEntry>> ListAuditAsync(int limit, CancellationToken cancellationToken)
    {
        await EnsureInitializedAsync(cancellationToken);
        var rows = await Db.ScanAllPrefixAsync(Keys.AuditPrefix, cancellationToken);
        return rows.Select(row => Deserialize<AuditEntry>(row.Value))
            .OrderByDescending(entry => entry.SequenceNumber)
            .ThenByDescending(entry => entry.Id)
            .Take(Math.Clamp(limit, 1, 200))
            .ToArray();
    }

    public async Task<AuditChainVerificationResult> VerifyAuditChainAsync(CancellationToken cancellationToken)
    {
        await EnsureInitializedAsync(cancellationToken);
        var rows = await Db.ScanAllPrefixAsync(Keys.AuditPrefix, cancellationToken);
        if (rows.Count == 0)
        {
            return new AuditChainVerificationResult(
                IsValid: true,
                TotalEntries: 0,
                VerifiedEntries: 0,
                FirstBrokenSequence: null,
                FirstBrokenReason: null,
                LatestEntryHash: null);
        }

        var entries = rows.Select(row => Deserialize<AuditEntry>(row.Value))
            .OrderBy(entry => entry.SequenceNumber)
            .ThenBy(entry => entry.Id)
            .ToArray();

        long expectedSequence = 1;
        var expectedPreviousHash = AuditGenesisHash;
        long verified = 0;
        string? lastValidHash = null;

        foreach (var entry in entries)
        {
            if (entry.SequenceNumber != expectedSequence)
            {
                return new AuditChainVerificationResult(
                    IsValid: false,
                    TotalEntries: entries.LongLength,
                    VerifiedEntries: verified,
                    FirstBrokenSequence: entry.SequenceNumber > 0 ? entry.SequenceNumber : expectedSequence,
                    FirstBrokenReason: $"Expected sequence {expectedSequence}, found {entry.SequenceNumber}.",
                    LatestEntryHash: lastValidHash);
            }

            if (!string.Equals(entry.PreviousHash, expectedPreviousHash, StringComparison.Ordinal))
            {
                return new AuditChainVerificationResult(
                    IsValid: false,
                    TotalEntries: entries.LongLength,
                    VerifiedEntries: verified,
                    FirstBrokenSequence: entry.SequenceNumber,
                    FirstBrokenReason: "PreviousHash does not match the preceding entry hash.",
                    LatestEntryHash: lastValidHash);
            }

            var expectedHash = ComputeAuditHash(
                entry.SequenceNumber,
                entry.OccurredAt.ToUniversalTime(),
                entry.Actor,
                entry.Action,
                entry.Resource,
                entry.Status,
                entry.Message,
                entry.PreviousHash ?? string.Empty);
            if (!string.Equals(entry.EntryHash, expectedHash, StringComparison.Ordinal))
            {
                return new AuditChainVerificationResult(
                    IsValid: false,
                    TotalEntries: entries.LongLength,
                    VerifiedEntries: verified,
                    FirstBrokenSequence: entry.SequenceNumber,
                    FirstBrokenReason: "EntryHash mismatch: audit record content was tampered.",
                    LatestEntryHash: lastValidHash);
            }

            verified++;
            expectedSequence++;
            expectedPreviousHash = entry.EntryHash!;
            lastValidHash = entry.EntryHash;
        }

        return new AuditChainVerificationResult(
            IsValid: true,
            TotalEntries: entries.LongLength,
            VerifiedEntries: verified,
            FirstBrokenSequence: null,
            FirstBrokenReason: null,
            LatestEntryHash: lastValidHash);
    }

    internal async Task OverwriteRawAuditEntryForTestAsync(long id, AuditEntry tampered, CancellationToken cancellationToken)
    {
        await EnsureInitializedAsync(cancellationToken);
        await Db.PutJsonAsync(Keys.Audit(id), tampered, cancellationToken);
    }

    private async Task TryAppendAuditFileSinkAsync(AuditEntry entry, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(_options.AuditLogFilePath))
        {
            return;
        }

        var path = ResolvePath(_options.AuditLogFilePath);
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var line = JsonSerializer.Serialize(entry, XlJsonContext.Default.AuditEntry) + "\n";
        var bytes = Encoding.UTF8.GetBytes(line);
        await using var stream = new FileStream(
            path,
            FileMode.Append,
            FileAccess.Write,
            FileShare.Read,
            bufferSize: 4096,
            FileOptions.Asynchronous);
        await stream.WriteAsync(bytes, cancellationToken);
        await stream.FlushAsync(cancellationToken);
    }

    internal static string ComputeAuditHash(
        long sequenceNumber,
        DateTimeOffset timestampUtc,
        string actor,
        string action,
        string target,
        string outcome,
        string? detail,
        string previousHash)
    {
        var canonical = string.Join(
            '\n',
            sequenceNumber.ToString(CultureInfo.InvariantCulture),
            timestampUtc.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture),
            actor,
            action,
            target,
            outcome,
            detail ?? string.Empty,
            previousHash);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical))).ToLowerInvariant();
    }

    private async Task<IReadOnlyList<XlObjectRecord>> CurrentObjectRecordsAsync(CancellationToken cancellationToken)
    {
        var rows = await Db.ScanAllPrefixAsync(Keys.CurrentObjectGlobalPrefix, cancellationToken);
        return rows.Select(row => Deserialize<XlObjectRecord>(row.Value)).ToArray();
    }

    private async Task<IReadOnlyList<XlRequestMetricAggregate>> ReadMetricAggregatesAsync(
        DateTimeOffset startUtc,
        DateTimeOffset endUtc,
        CancellationToken cancellationToken)
    {
        await EnsureInitializedAsync(cancellationToken);
        await FlushPendingMetricsAsync(cancellationToken);
        var rows = await Db.ScanAllPrefixAsync(Keys.MetricPrefix, cancellationToken);
        var start = startUtc.ToUniversalTime();
        var end = endUtc.ToUniversalTime();
        return rows.Select(row => Deserialize<XlRequestMetricAggregate>(row.Value))
            .Where(metric => metric.HourUtc >= start && metric.HourUtc < end)
            .ToArray();
    }

    private ReplicaRepairQueueDiagnostics BuildRepairQueueDiagnostics(
        IReadOnlyList<XlHealRecord> records,
        DateTimeOffset generatedAt)
    {
        var statusCounts = records
            .GroupBy(record => RepairQueueStatusForDiagnostics(record, generatedAt), StringComparer.Ordinal)
            .Select(group => new ReplicaRepairQueueStatusDiagnostics(group.Key, group.LongCount()))
            .OrderBy(item => item.Status, StringComparer.Ordinal)
            .ToArray();
        var failed = records.LongCount(IsFailedRepairRecord);
        var pending = records.LongCount(record => !IsFailedRepairRecord(record));
        var retryableFailed = records.LongCount(record =>
            record.AttemptCount > 0
            && !IsFailedRepairRecord(record));
        var activeRecords = records.Where(record => !IsFailedRepairRecord(record)).ToArray();
        var items = records
            .OrderByDescending(record => RepairQueueItemPriority(record, generatedAt))
            .ThenBy(record => record.NextAttemptAt ?? record.QueuedAt)
            .ThenBy(record => record.QueuedAt)
            .Take(25)
            .Select(record => new ReplicaRepairQueueItemDiagnostics(
                record.BucketName,
                record.Key,
                record.ObjectId,
                record.Reason,
                RepairQueueStatusForDiagnostics(record, generatedAt),
                record.AttemptCount,
                record.QueuedAt,
                record.UpdatedAt,
                record.LastAttemptAt,
                record.NextAttemptAt,
                record.LastError))
            .ToArray();
        return new ReplicaRepairQueueDiagnostics(
            records.Count,
            pending,
            0,
            failed,
            retryableFailed,
            records.LongCount(record => record.AttemptCount >= MaxRepairAttempts),
            activeRecords.Length == 0 ? null : activeRecords.Min(record => record.QueuedAt),
            records.Count == 0 ? null : records.Max(record => record.UpdatedAt),
            statusCounts,
            items);
    }

    private int RepairQueueItemPriority(XlHealRecord record, DateTimeOffset generatedAt)
    {
        if (IsFailedRepairRecord(record))
        {
            return 3;
        }

        return record.NextAttemptAt is { } nextAttemptAt && nextAttemptAt > generatedAt ? 2 : 1;
    }

    private string RepairQueueStatusForDiagnostics(XlHealRecord record, DateTimeOffset generatedAt)
    {
        if (IsFailedRepairRecord(record))
        {
            return HealStatuses.Failed;
        }

        return record.NextAttemptAt is { } nextAttemptAt && nextAttemptAt > generatedAt
            ? HealStatuses.RetryScheduled
            : HealStatuses.Pending;
    }

    private bool IsFailedRepairRecord(XlHealRecord record)
    {
        return record.AttemptCount >= MaxRepairAttempts
            || string.Equals(record.Status, HealStatuses.Failed, StringComparison.Ordinal);
    }

    private static string RandomHex(int bytes)
    {
        return Convert.ToHexString(RandomNumberGenerator.GetBytes(bytes)).ToLowerInvariant();
    }

    private static DateTimeOffset TruncateToHour(DateTimeOffset value)
    {
        var utc = value.ToUniversalTime();
        return new DateTimeOffset(utc.Year, utc.Month, utc.Day, utc.Hour, 0, 0, TimeSpan.Zero);
    }
}
