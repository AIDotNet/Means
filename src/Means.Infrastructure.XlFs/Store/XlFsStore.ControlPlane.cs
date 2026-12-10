using System.Globalization;
using System.Text;
using Means.Core;

namespace Means.Infrastructure.XlFs;

public sealed partial class XlFsStore
{
    private static readonly string[] ControlPlaneSnapshotPrefixes =
    [
        Keys.BucketPrefix,
        "bv:",
        "bs:",
        "policy:",
        "lc:",
        "cors:",
        "notif:",
        "buckets/",
        "tenants/",
        Keys.AccessKeyPrefix,
        Keys.IamTenantPrefix,
        Keys.IamUserPrefix,
        Keys.IamRolePrefix,
        Keys.IamPolicyPrefix,
        Keys.StsSessionPrefix,
        Keys.EcProfilePrefix,
        Keys.ClusterPoolGlobalPrefix,
        Keys.SystemSettings,
        Keys.ClusterInfo
    ];

    private readonly SemaphoreSlim _controlPlaneLock = new(1, 1);
    private IClusterControlPlaneCoordinator? _clusterCoordinator;
    private long _cachedControlRevision = -1;

    public void AttachClusterCoordinator(IClusterControlPlaneCoordinator coordinator)
    {
        _clusterCoordinator = coordinator;
        if (_db is not null)
        {
            _db.MutationInterceptor = coordinator.IsMultiPoolEnabled
                ? InterceptControlPlaneMutationsAsync
                : null;
        }
    }

    public bool IsSharedNamespaceEnabled => _clusterCoordinator?.IsMultiPoolEnabled == true;

    public static bool IsControlPlaneKey(string key)
    {
        if (string.IsNullOrEmpty(key))
        {
            return false;
        }

        if (key.StartsWith(Keys.ClusterNodePrefix, StringComparison.Ordinal)
            || key.StartsWith(Keys.ControlLogPrefix, StringComparison.Ordinal)
            || string.Equals(key, Keys.ControlRevision, StringComparison.Ordinal))
        {
            return false;
        }

        foreach (var prefix in ControlPlaneSnapshotPrefixes)
        {
            if (key.StartsWith(prefix, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    public async Task<long> GetControlRevisionAsync(CancellationToken cancellationToken)
    {
        await EnsureInitializedAsync(cancellationToken);
        var cached = Volatile.Read(ref _cachedControlRevision);
        if (cached >= 0)
        {
            return cached;
        }

        var raw = await Db.GetAsync(Keys.ControlRevision, cancellationToken);
        var rev = raw is not null && long.TryParse(Encoding.UTF8.GetString(raw), NumberStyles.None, CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : 0L;
        Volatile.Write(ref _cachedControlRevision, rev);
        return rev;
    }

    public async Task<ClusterControlMutationBatch> CommitControlMutationsAsLeaderAsync(
        string originNodeId,
        IReadOnlyList<ClusterControlMutationEntry> entries,
        int retentionEntries,
        CancellationToken cancellationToken)
    {
        await EnsureInitializedAsync(cancellationToken);
        await _controlPlaneLock.WaitAsync(cancellationToken);
        try
        {
            var nextRev = await GetControlRevisionAsync(cancellationToken) + 1;
            var clock = NextWriteClock();
            var batch = new ClusterControlMutationBatch(nextRev, originNodeId, clock, entries);
            List<LogDbMutation> mutations = [with(capacity: entries.Count + 3)];
            foreach (var entry in entries)
            {
                mutations.Add(ToLogDbMutation(entry));
            }

            mutations.Add(new LogDbPut(Keys.ControlRevision, Encoding.UTF8.GetBytes(nextRev.ToString(CultureInfo.InvariantCulture))));
            mutations.Add(new LogDbPut(Keys.ControlLog(nextRev), Serialize(batch)));

            var pruneBefore = nextRev - Math.Max(100, retentionEntries);
            if (pruneBefore > 0)
            {
                var oldLogs = await Db.ScanPrefixAsync(Keys.ControlLogPrefix, 64, null, cancellationToken);
                foreach (var oldLog in oldLogs)
                {
                    if (TryParseControlLogRevision(oldLog.Key, out var oldRev) && oldRev <= pruneBefore)
                    {
                        mutations.Add(new LogDbDelete(oldLog.Key));
                    }
                    else
                    {
                        break;
                    }
                }
            }

            await Db.PutBatchRawAsync(mutations, cancellationToken);
            Volatile.Write(ref _cachedControlRevision, nextRev);
            return batch;
        }
        finally
        {
            _controlPlaneLock.Release();
        }
    }

    /// <summary>
    /// Applies a replicated control-plane batch strictly in revision order.
    /// Returns true if applied (or already applied/idempotent), or false if a revision gap
    /// (batch.Revision > currentRev + 1) was detected so the caller can trigger a leader sync.
    /// </summary>
    public async Task<bool> ApplyControlBatchAsync(ClusterControlMutationBatch batch, CancellationToken cancellationToken)
    {
        await EnsureInitializedAsync(cancellationToken);
        await _controlPlaneLock.WaitAsync(cancellationToken);
        try
        {
            var currentRev = await GetControlRevisionAsync(cancellationToken);
            if (batch.Revision <= currentRev)
            {
                return true;
            }

            if (batch.Revision > currentRev + 1)
            {
                return false;
            }

            _clusterCoordinator?.ObserveClock(batch.HlcTimestamp);
            List<LogDbMutation> mutations = [with(capacity: batch.Entries.Count + 2)];
            foreach (var entry in batch.Entries)
            {
                mutations.Add(ToLogDbMutation(entry));
            }

            mutations.Add(new LogDbPut(Keys.ControlRevision, Encoding.UTF8.GetBytes(batch.Revision.ToString(CultureInfo.InvariantCulture))));
            mutations.Add(new LogDbPut(Keys.ControlLog(batch.Revision), Serialize(batch)));
            await Db.PutBatchRawAsync(mutations, cancellationToken);
            Volatile.Write(ref _cachedControlRevision, batch.Revision);
            return true;
        }
        finally
        {
            _controlPlaneLock.Release();
        }
    }

    public async Task<ClusterControlSyncResponse> ExportControlSyncAsync(
        long sinceRevision,
        CancellationToken cancellationToken)
    {
        await EnsureInitializedAsync(cancellationToken);
        await _controlPlaneLock.WaitAsync(cancellationToken);
        try
        {
            var currentRev = await GetControlRevisionAsync(cancellationToken);
            if (sinceRevision >= currentRev && sinceRevision > 0)
            {
                return new ClusterControlSyncResponse(currentRev, FullSnapshot: false, []);
            }

            if (sinceRevision > 0)
            {
                var firstAvailable = await Db.ScanPrefixAsync(Keys.ControlLogPrefix, 1, null, cancellationToken);
                if (firstAvailable.Count > 0
                    && TryParseControlLogRevision(firstAvailable[0].Key, out var earliestRev)
                    && sinceRevision + 1 >= earliestRev)
                {
                    var logRows = await Db.ScanPrefixAsync(
                        Keys.ControlLogPrefix,
                        10_000,
                        Keys.ControlLog(sinceRevision),
                        cancellationToken);
                    var batches = logRows
                        .Select(row => Deserialize<ClusterControlMutationBatch>(row.Value))
                        .Where(item => item.Revision > sinceRevision)
                        .OrderBy(item => item.Revision)
                        .ToArray();
                    return new ClusterControlSyncResponse(currentRev, FullSnapshot: false, batches);
                }
            }

            // Full control-plane snapshot (small KV set, excludes object data-plane keys)
            List<ClusterControlMutationEntry> snapshot = [];
            HashSet<string> seen = [with(comparer: StringComparer.Ordinal)];
            foreach (var prefix in ControlPlaneSnapshotPrefixes)
            {
                var rows = await Db.ScanAllPrefixAsync(prefix, cancellationToken);
                foreach (var row in rows)
                {
                    if (IsControlPlaneKey(row.Key) && seen.Add(row.Key))
                    {
                        snapshot.Add(new ClusterControlMutationEntry(
                            row.Key,
                            Convert.ToBase64String(row.Value),
                            IsDelete: false));
                    }
                }
            }

            return new ClusterControlSyncResponse(currentRev, FullSnapshot: true, [], snapshot);
        }
        finally
        {
            _controlPlaneLock.Release();
        }
    }

    public async Task ApplyControlSyncResponseAsync(
        ClusterControlSyncResponse response,
        CancellationToken cancellationToken)
    {
        await EnsureInitializedAsync(cancellationToken);
        if (!response.FullSnapshot)
        {
            foreach (var batch in response.Batches.OrderBy(item => item.Revision))
            {
                await ApplyControlBatchAsync(batch, cancellationToken);
            }

            return;
        }

        await _controlPlaneLock.WaitAsync(cancellationToken);
        try
        {
            var incomingByKey = (response.SnapshotEntries ?? [])
                .ToDictionary(entry => entry.Key, StringComparer.Ordinal);
            List<LogDbMutation> mutations = [with(capacity: incomingByKey.Count + 16)];

            // Remove stale local control-plane keys absent from leader snapshot
            foreach (var prefix in ControlPlaneSnapshotPrefixes)
            {
                var existingRows = await Db.ScanAllPrefixAsync(prefix, cancellationToken);
                foreach (var existing in existingRows)
                {
                    if (IsControlPlaneKey(existing.Key) && !incomingByKey.ContainsKey(existing.Key))
                    {
                        mutations.Add(new LogDbDelete(existing.Key));
                    }
                }
            }

            foreach (var entry in incomingByKey.Values)
            {
                mutations.Add(ToLogDbMutation(entry));
            }

            mutations.Add(new LogDbPut(
                Keys.ControlRevision,
                Encoding.UTF8.GetBytes(response.CurrentRevision.ToString(CultureInfo.InvariantCulture))));
            await Db.PutBatchRawAsync(mutations, cancellationToken);
            Volatile.Write(ref _cachedControlRevision, response.CurrentRevision);
        }
        finally
        {
            _controlPlaneLock.Release();
        }
    }

    public async Task<PoolObjectLocateResult> LocateLocalObjectAsync(
        string bucketName,
        string key,
        string? versionId,
        CancellationToken cancellationToken)
    {
        await EnsureInitializedAsync(cancellationToken);
        var poolId = _clusterCoordinator?.SelfPoolId ?? _options.SetId;
        var nodeId = _clusterCoordinator?.SelfNodeId ?? Environment.MachineName;

        XlObjectRecord? record;
        if (!string.IsNullOrWhiteSpace(versionId))
        {
            record = await Db.GetJsonAsync<XlObjectRecord>(Keys.Version(bucketName, key, versionId), cancellationToken);
            if (record is null)
            {
                var current = await Db.GetJsonAsync<XlObjectRecord>(Keys.CurrentObject(bucketName, key), cancellationToken);
                if (current is not null && string.Equals(current.VersionId, versionId, StringComparison.Ordinal))
                {
                    record = current;
                }
            }
        }
        else
        {
            record = await Db.GetJsonAsync<XlObjectRecord>(Keys.CurrentObject(bucketName, key), cancellationToken);
        }

        if (record is null)
        {
            return new PoolObjectLocateResult(
                Found: false,
                poolId,
                nodeId,
                VersionId: null,
                ETag: null,
                ContentLength: 0,
                ContentType: null,
                LastModified: DateTimeOffset.MinValue,
                IsDeleteMarker: false,
                WriteClock: null);
        }

        return new PoolObjectLocateResult(
            Found: true,
            string.IsNullOrWhiteSpace(record.PoolId) ? poolId : record.PoolId,
            nodeId,
            string.IsNullOrEmpty(record.VersionId) ? null : record.VersionId,
            record.ETag,
            record.ContentLength,
            record.ContentType,
            record.LastModified,
            record.IsDeleteMarker,
            record.WriteClock ?? HlcTimestamp.FromFallback(record.LastModified, nodeId).Format(),
            record.Metadata,
            record.Tags,
            record.CacheControl,
            record.ContentDisposition,
            record.Encryption,
            record.StorageClass);
    }

    public async Task<PoolListResponse> ListLocalPoolAsync(PoolListRequest request, CancellationToken cancellationToken)
    {
        await EnsureInitializedAsync(cancellationToken);
        var poolId = _clusterCoordinator?.SelfPoolId ?? _options.SetId;
        var nodeId = _clusterCoordinator?.SelfNodeId ?? Environment.MachineName;
        var maxKeys = Math.Clamp(request.MaxKeys, 1, 1000);

        if (string.Equals(request.Kind, "versions", StringComparison.OrdinalIgnoreCase))
        {
            var result = await ListObjectVersionsAsync(
                request.BucketName,
                new ListObjectVersionsOptions(
                    Prefix: request.Prefix,
                    Delimiter: request.Delimiter,
                    KeyMarker: request.KeyMarker,
                    VersionIdMarker: request.VersionIdMarker,
                    MaxKeys: maxKeys),
                cancellationToken);
            List<PoolListedObjectItem> items = [with(capacity: result.Versions.Count)];
            foreach (var v in result.Versions)
            {
                var record = !string.IsNullOrEmpty(v.VersionId)
                    ? await Db.GetJsonAsync<XlObjectRecord>(Keys.Version(request.BucketName, v.Key, v.VersionId), cancellationToken)
                    : await Db.GetJsonAsync<XlObjectRecord>(Keys.CurrentObject(request.BucketName, v.Key), cancellationToken);
                var clock = record?.WriteClock ?? HlcTimestamp.FromFallback(v.LastModified, nodeId).Format();
                items.Add(new PoolListedObjectItem(
                    poolId,
                    v.Key,
                    v.VersionId,
                    v.ETag,
                    v.Size,
                    v.LastModified,
                    record?.ContentType,
                    v.StorageClass,
                    v.IsDeleteMarker,
                    v.IsLatest,
                    clock));
            }

            return new PoolListResponse(poolId, items, result.CommonPrefixes, [], result.IsTruncated);
        }

        if (string.Equals(request.Kind, "multiparts", StringComparison.OrdinalIgnoreCase))
        {
            var mpuResult = await ListMultipartUploadsAsync(
                request.BucketName,
                new ListMultipartUploadsOptions(
                    Prefix: request.Prefix,
                    Delimiter: request.Delimiter,
                    KeyMarker: request.KeyMarker,
                    UploadIdMarker: request.UploadIdMarker,
                    MaxUploads: maxKeys),
                cancellationToken);
            return new PoolListResponse(poolId, [], mpuResult.CommonPrefixes, mpuResult.Uploads, mpuResult.IsTruncated);
        }

        // Default: current objects
        if (!string.IsNullOrEmpty(request.Delimiter))
        {
            var localList = await ListObjectsAsync(
                request.BucketName,
                new ListObjectsOptions(
                    Prefix: request.Prefix,
                    Delimiter: request.Delimiter,
                    ContinuationToken: null,
                    MaxKeys: maxKeys,
                    StartAfter: request.StartAfter),
                cancellationToken);
            List<PoolListedObjectItem> delimitedObjects = [with(capacity: localList.Objects.Count)];
            foreach (var obj in localList.Objects)
            {
                var rec = await Db.GetJsonAsync<XlObjectRecord>(Keys.CurrentObject(request.BucketName, obj.Key), cancellationToken);
                delimitedObjects.Add(new PoolListedObjectItem(
                    poolId,
                    obj.Key,
                    rec?.VersionId ?? string.Empty,
                    obj.ETag,
                    obj.Size,
                    obj.LastModified,
                    obj.ContentType,
                    obj.StorageClass,
                    IsDeleteMarker: false,
                    IsLatest: true,
                    rec?.WriteClock ?? HlcTimestamp.FromFallback(obj.LastModified, nodeId).Format()));
            }

            return new PoolListResponse(poolId, delimitedObjects, localList.CommonPrefixes, [], localList.IsTruncated);
        }

        var prefix = request.Prefix ?? string.Empty;
        var bucketPrefix = Keys.CurrentObjectPrefix(request.BucketName);
        var scanPrefix = bucketPrefix + Escape(prefix);
        var afterKey = !string.IsNullOrWhiteSpace(request.StartAfter)
            ? Keys.CurrentObject(request.BucketName, request.StartAfter)
            : null;
        var rows = await Db.ScanPrefixAsync(scanPrefix, Math.Min(maxKeys + 1, 1001), afterKey, cancellationToken);
        List<PoolListedObjectItem> objects = [with(capacity: Math.Min(rows.Count, maxKeys))];
        var isTruncated = false;
        foreach (var row in rows)
        {
            if (objects.Count >= maxKeys)
            {
                isTruncated = true;
                break;
            }

            var rec = Deserialize<XlObjectRecord>(row.Value);
            if (!rec.Key.StartsWith(prefix, StringComparison.Ordinal))
            {
                continue;
            }

            objects.Add(new PoolListedObjectItem(
                poolId,
                rec.Key,
                rec.VersionId,
                rec.ETag,
                rec.ContentLength,
                rec.LastModified,
                rec.ContentType,
                rec.StorageClass,
                rec.IsDeleteMarker,
                IsLatest: true,
                rec.WriteClock ?? HlcTimestamp.FromFallback(rec.LastModified, nodeId).Format()));
        }

        return new PoolListResponse(poolId, objects, [], [], isTruncated);
    }

    public async Task<DeleteObjectResult> DeleteLocalObjectIfOlderThanAsync(
        string bucketName,
        string key,
        string? versionId,
        bool bypassGovernanceRetention,
        string? onlyIfOlderThanClock,
        CancellationToken cancellationToken)
    {
        await EnsureInitializedAsync(cancellationToken);
        if (!string.IsNullOrWhiteSpace(onlyIfOlderThanClock))
        {
            var current = await Db.GetJsonAsync<XlObjectRecord>(Keys.CurrentObject(bucketName, key), cancellationToken);
            if (current is null)
            {
                return new DeleteObjectResult(bucketName, key, null, false);
            }

            var nodeId = _clusterCoordinator?.SelfNodeId ?? Environment.MachineName;
            var currentClock = current.WriteClock ?? HlcTimestamp.FromFallback(current.LastModified, nodeId).Format();
            if (HlcTimestamp.CompareStrings(currentClock, current.LastModified, onlyIfOlderThanClock, DateTimeOffset.UtcNow) >= 0)
            {
                return new DeleteObjectResult(bucketName, key, null, false);
            }
        }

        return await DeleteObjectAsync(bucketName, key, versionId, bypassGovernanceRetention, cancellationToken);
    }

    public async Task<(long ObjectCount, long TotalBytes, IReadOnlyList<BucketUsageInfo> BucketUsages)> GetLocalUsageSummaryAsync(
        CancellationToken cancellationToken)
    {
        await EnsureInitializedAsync(cancellationToken);
        var buckets = await ListBucketsAsync(cancellationToken);
        var createdByBucket = buckets.ToDictionary(b => b.Name, b => b.CreatedAt, StringComparer.Ordinal);
        Dictionary<string, (long Count, long Bytes)> perBucket = [with(comparer: StringComparer.Ordinal)];
        foreach (var bucket in buckets)
        {
            perBucket[bucket.Name] = (0, 0);
        }

        long totalCount = 0;
        long totalBytes = 0;
        var rows = await Db.ScanAllPrefixAsync(Keys.CurrentObjectGlobalPrefix, cancellationToken);
        foreach (var row in rows)
        {
            var rec = Deserialize<XlObjectRecord>(row.Value);
            if (rec.IsDeleteMarker)
            {
                continue;
            }

            totalCount++;
            totalBytes += rec.ContentLength;
            if (perBucket.TryGetValue(rec.BucketName, out var existing))
            {
                perBucket[rec.BucketName] = (existing.Count + 1, existing.Bytes + rec.ContentLength);
            }
            else
            {
                perBucket[rec.BucketName] = (1, rec.ContentLength);
            }
        }

        var usages = perBucket
            .OrderBy(pair => pair.Key, StringComparer.Ordinal)
            .Select(pair => new BucketUsageInfo(
                pair.Key,
                createdByBucket.TryGetValue(pair.Key, out var createdAt) ? createdAt : DateTimeOffset.UtcNow,
                pair.Value.Count,
                pair.Value.Bytes))
            .ToArray();
        return (totalCount, totalBytes, usages);
    }

    public async Task<bool> HasLocalBucketObjectsAsync(string bucketName, CancellationToken cancellationToken)
    {
        await EnsureInitializedAsync(cancellationToken);
        var currentRows = await Db.ScanPrefixAsync(Keys.CurrentObjectPrefix(bucketName), 1, null, cancellationToken);
        if (currentRows.Count > 0)
        {
            return true;
        }

        var versionRows = await Db.ScanPrefixAsync(Keys.VersionPrefix(bucketName), 1, null, cancellationToken);
        return versionRows.Count > 0;
    }

    public async Task<IReadOnlyList<(string StorageKey, XlObjectRecord Record)>> ScanLocalObjectsForDrainAsync(
        string? afterStorageKey,
        int limit,
        CancellationToken cancellationToken)
    {
        await EnsureInitializedAsync(cancellationToken);
        var rows = await Db.ScanPrefixAsync(Keys.CurrentObjectGlobalPrefix, Math.Clamp(limit, 1, 500), afterStorageKey, cancellationToken);
        return rows.Select(row => (row.Key, Deserialize<XlObjectRecord>(row.Value))).ToArray();
    }

    public async Task<long> CountLocalPoolObjectsAndUploadsAsync(CancellationToken cancellationToken)
    {
        await EnsureInitializedAsync(cancellationToken);
        var objectRows = await Db.ScanAllPrefixAsync(Keys.CurrentObjectGlobalPrefix, cancellationToken);
        var activeObjects = objectRows
            .Select(row => Deserialize<XlObjectRecord>(row.Value))
            .Count(rec => !rec.IsDeleteMarker);
        var mpuRows = await Db.ScanAllPrefixAsync(Keys.MultipartUploadGlobalPrefix, cancellationToken);
        return activeObjects + mpuRows.Count;
    }

    public async Task<ClusterMetricsSummaryResponse> GetLocalMetricsSummaryAsync(
        string nodeId,
        string poolId,
        CancellationToken cancellationToken)
    {
        var (count, bytes, usages) = await GetLocalUsageSummaryAsync(cancellationToken);
        var now = DateTimeOffset.UtcNow;
        var metrics = await ListHourlyMetricsAsync(now.AddHours(-24), now, cancellationToken);
        return new ClusterMetricsSummaryResponse(nodeId, poolId, count, bytes, usages, metrics);
    }

    private string NextWriteClock()
    {
        if (_clusterCoordinator is not null)
        {
            return _clusterCoordinator.NextClock().Format();
        }

        return HlcTimestamp.FromFallback(DateTimeOffset.UtcNow, Environment.MachineName).Format();
    }

    private string? CurrentPoolId()
    {
        return _clusterCoordinator?.SelfPoolId;
    }

    private async Task<bool> InterceptControlPlaneMutationsAsync(
        IReadOnlyList<LogDbMutation> mutations,
        CancellationToken cancellationToken)
    {
        var coordinator = _clusterCoordinator;
        if (coordinator is null || !coordinator.IsMultiPoolEnabled)
        {
            return false;
        }

        var hasControlKey = false;
        foreach (var mutation in mutations)
        {
            if (IsControlPlaneKey(mutation.Key))
            {
                hasControlKey = true;
                break;
            }
        }

        if (!hasControlKey)
        {
            return false;
        }

        List<ClusterControlMutationEntry> controlEntries = [];
        List<LogDbMutation> nonControlMutations = [];
        foreach (var mutation in mutations)
        {
            if (IsControlPlaneKey(mutation.Key))
            {
                controlEntries.Add(ToControlEntry(mutation));
            }
            else
            {
                nonControlMutations.Add(mutation);
            }
        }

        var handled = await coordinator.HandleControlPlaneMutationsAsync(controlEntries, cancellationToken);
        if (nonControlMutations.Count > 0)
        {
            await Db.PutBatchRawAsync(nonControlMutations, cancellationToken);
        }

        return handled;
    }

    private static ClusterControlMutationEntry ToControlEntry(LogDbMutation mutation)
    {
        if (mutation.TryGetValue(out LogDbPut put))
        {
            return new ClusterControlMutationEntry(put.Key, Convert.ToBase64String(put.Value), IsDelete: false);
        }

        return new ClusterControlMutationEntry(mutation.Key, ValueBase64: null, IsDelete: true);
    }

    private static LogDbMutation ToLogDbMutation(ClusterControlMutationEntry entry)
    {
        return entry.IsDelete || entry.ValueBase64 is null
            ? new LogDbDelete(entry.Key)
            : new LogDbPut(entry.Key, Convert.FromBase64String(entry.ValueBase64));
    }

    private static bool TryParseControlLogRevision(string key, out long revision)
    {
        revision = 0;
        if (!key.StartsWith(Keys.ControlLogPrefix, StringComparison.Ordinal))
        {
            return false;
        }

        return long.TryParse(
            key.AsSpan(Keys.ControlLogPrefix.Length),
            NumberStyles.None,
            CultureInfo.InvariantCulture,
            out revision);
    }
}
