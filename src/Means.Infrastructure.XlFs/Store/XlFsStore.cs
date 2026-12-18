using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Means.Core;
using Microsoft.Extensions.Options;

namespace Means.Infrastructure.XlFs;

public sealed partial class XlFsStore : IObjectStore,
    IObjectLockStore,
    IQuotaStore,
    IAccessKeyStore,
    IBucketEncryptionStore,
    IIamStore,
    IBucketPolicyRepository,
    IConsoleStore,
    IClusterStore,
    IClusterShardStore,
    IErasureCodingProfileStore,
    IMetadataMaintenanceStore,
    IStorageMaintenanceOperations,
    IReplicationStore,
    IAsyncDisposable
{
    private const int FormatVersion = 1;
    private const long MinimumMultipartPartSize = 5L * 1024 * 1024;
    private static readonly string AuditGenesisHash = new('0', 64);
    private static readonly ConcurrentDictionary<string, string> BucketHashCache = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, CachedManifestEntry> _manifestCache = new(StringComparer.Ordinal);
    private static readonly IReadOnlyDictionary<string, string> EmptyCaseInsensitiveMetadata =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

    private readonly record struct CachedManifestEntry(string Path, long Length, long LastWriteTicksUtc, XlObjectManifest Manifest);
    private readonly XlFsOptions _options;
    private readonly IObjectPlacementPlanner _placementPlanner;
    private readonly IClusterShardTransport _shardTransport;
    private IServerSideEncryptionProvider? _encryptionProvider;
    private readonly IStorageClassPolicy _storageClassPolicy;
    private readonly SemaphoreSlim _initLock = new(1, 1);
    private readonly SemaphoreSlim _auditLock = new(1, 1);
    private bool _initialized;
    private MeansLogDb? _db;
    private IReadOnlyList<XlDisk> _disks = [];
    private long _auditId;
    private long _auditSequence;
    private string _lastAuditHash = AuditGenesisHash;

    public XlFsStore(IOptions<XlFsOptions> options)
        : this(options, new DeterministicObjectPlacementPlanner(), NoopClusterShardTransport.Instance, encryptionProvider: null, storageClassPolicy: IStorageClassPolicy.Default)
    {
    }

    public XlFsStore(
        IOptions<XlFsOptions> options,
        IObjectPlacementPlanner placementPlanner,
        IClusterShardTransport shardTransport,
        IServerSideEncryptionProvider? encryptionProvider = null,
        IStorageClassPolicy? storageClassPolicy = null)
    {
        _options = options.Value;
        _options.ObjectsPath = ResolvePath(_options.ObjectsPath);
        _placementPlanner = placementPlanner;
        _shardTransport = shardTransport;
        _encryptionProvider = encryptionProvider;
        _storageClassPolicy = storageClassPolicy ?? IStorageClassPolicy.Default;
    }

    public async ValueTask DisposeAsync()
    {
        if (_db is not null)
        {
            await _db.DisposeAsync();
        }

        _initLock.Dispose();
        _auditLock.Dispose();
        _controlPlaneLock.Dispose();
    }

    public Task InitializeAsync(CancellationToken cancellationToken)
    {
        return EnsureInitializedAsync(cancellationToken);
    }

    private async Task EnsureInitializedAsync(CancellationToken cancellationToken)
    {
        if (_initialized)
        {
            return;
        }

        await _initLock.WaitAsync(cancellationToken);
        try
        {
            if (_initialized)
            {
                return;
            }

            var configuredRoots = _options.Disks
                .Where(path => !string.IsNullOrWhiteSpace(path))
                .Select(ResolvePath)
                .ToArray();
            var roots = configuredRoots.Length == 0 ? [_options.ObjectsPath] : configuredRoots;
            var deploymentId = string.IsNullOrWhiteSpace(_options.DeploymentId) ? "local-xlfs" : _options.DeploymentId.Trim();
            List<XlDisk> disks = [with(capacity: roots.Length)];
            for (var index = 0; index < roots.Length; index++)
            {
                var root = roots[index];
                Directory.CreateDirectory(root);
                var format = await EnsureDiskFormatAsync(root, deploymentId, index, cancellationToken);
                var capacity = StoragePathCapacityReader.Read(root);
                disks.Add(new XlDisk(
                    format.DiskId,
                    root,
                    format.SetIndex,
                    true,
                    capacity.TotalBytes,
                    capacity.AvailableBytes,
                    capacity.CapacityGroupId));
            }

            _disks = disks;
            _db = await MeansLogDb.OpenAsync(
                Path.Combine(_disks[0].RootPath, ".means.sys", "meta"),
                cancellationToken,
                _options.MetaSyncMode);
            _encryptionProvider ??= new ChunkedAesGcmEncryptionProvider(
                new LocalKmsKeyProvider(
                    fallbackKeyFilePath: Path.Combine(_disks[0].RootPath, ".means.sys", "meta", "kms-master.key")));
            await EnsureBootstrapAccessKeyAsync(cancellationToken);
            await InitializeAuditChainStateAsync(cancellationToken);

            if (_clusterCoordinator?.IsMultiPoolEnabled == true)
            {
                _db.MutationInterceptor = InterceptControlPlaneMutationsAsync;
            }

            _initialized = true;
        }
        finally
        {
            _initLock.Release();
        }
    }

    private async Task EnsureBootstrapAccessKeyAsync(CancellationToken cancellationToken)
    {
        var accessKey = string.IsNullOrWhiteSpace(_options.DefaultAccessKey)
            ? "meansadmin"
            : _options.DefaultAccessKey.Trim();
        var secretKey = string.IsNullOrWhiteSpace(_options.DefaultSecretKey)
            ? "meansadminsecret"
            : _options.DefaultSecretKey;
        var existing = await Db.GetJsonAsync<XlAccessKeyRecord>(Keys.AccessKey(accessKey), cancellationToken);
        if (existing is null)
        {
            // Only seed the configured bootstrap key when the deployment has no access keys yet.
            // If operators deleted the bootstrap key after creating another key, do not recreate it.
            var existingKeys = await Db.ScanPrefixAsync(Keys.AccessKeyPrefix, 1, null, cancellationToken);
            if (existingKeys.Count > 0)
            {
                return;
            }

            await Db.PutBatchRawAsync(
                [new LogDbPut(Keys.AccessKey(accessKey), Serialize(new XlAccessKeyRecord(accessKey, secretKey, true, DateTimeOffset.UtcNow)))],
                cancellationToken);
            return;
        }

        // Configured DefaultSecretKey is the operator bootstrap secret.
        // Re-apply it on every startup so compose/env overrides take effect without wiping volumes.
        // Preserve Enabled/Policy so console disable/delete workflows remain durable across restarts.
        if (!string.Equals(existing.SecretKey, secretKey, StringComparison.Ordinal))
        {
            await Db.PutBatchRawAsync(
                [new LogDbPut(Keys.AccessKey(accessKey), Serialize(existing with { SecretKey = secretKey }))],
                cancellationToken);
        }
    }

    private async Task<XlDiskFormat> EnsureDiskFormatAsync(
        string root,
        string deploymentId,
        int setIndex,
        CancellationToken cancellationToken)
    {
        var path = Path.Combine(root, ".means.sys", "format.json");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        if (File.Exists(path))
        {
            var existing = JsonSerializer.Deserialize(await File.ReadAllTextAsync(path, cancellationToken), XlJsonContext.Default.XlDiskFormat)
                ?? throw new InvalidOperationException("Invalid XlFs disk format.");
            if (existing.FormatVersion != FormatVersion ||
                !string.Equals(existing.DeploymentId, deploymentId, StringComparison.Ordinal))
            {
                throw new InvalidOperationException("XlFs disk format is incompatible with this deployment.");
            }

            return existing;
        }

        var created = new XlDiskFormat(
            FormatVersion,
            deploymentId,
            "disk-" + setIndex.ToString("D2"),
            _options.SetId,
            setIndex,
            DateTimeOffset.UtcNow);
        await File.WriteAllTextAsync(path, JsonSerializer.Serialize(created, XlJsonContext.Default.XlDiskFormat), cancellationToken);
        return created;
    }

    private async Task<bool> BucketExistsAsync(string bucketName, CancellationToken cancellationToken)
    {
        await EnsureInitializedAsync(cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        return Db.ContainsKey(Keys.Bucket(bucketName));
    }

    private async Task EnsureBucketAsync(string bucketName, CancellationToken cancellationToken)
    {
        if (!await BucketExistsAsync(bucketName, cancellationToken))
        {
            throw new MeansException(MeansErrorCodes.NoSuchBucket, "Bucket does not exist.", 404);
        }
    }

    private async Task<XlObjectRecord> ReadObjectRecordAsync(
        string bucketName,
        string key,
        string? versionId,
        CancellationToken cancellationToken)
    {
        await EnsureBucketAsync(bucketName, cancellationToken);
        var record = string.IsNullOrWhiteSpace(versionId)
            ? await Db.GetJsonAsync<XlObjectRecord>(Keys.CurrentObject(bucketName, key), cancellationToken)
            : await Db.GetJsonAsync<XlObjectRecord>(Keys.Version(bucketName, key, versionId), cancellationToken);
        return record ?? throw new MeansException(
            string.IsNullOrWhiteSpace(versionId) ? MeansErrorCodes.NoSuchKey : MeansErrorCodes.NoSuchVersion,
            "Object does not exist.",
            404);
    }

    private async Task<XlObjectManifest> ReadManifestAsync(ObjectInfo info, CancellationToken cancellationToken)
    {
        if (!_options.VerifyChecksumOnRead
            && _manifestCache.TryGetValue(info.ObjectId, out var cached))
        {
            var cachedFile = new FileInfo(cached.Path);
            if (cachedFile.Exists
                && cachedFile.Length == cached.Length
                && cachedFile.LastWriteTimeUtc.Ticks == cached.LastWriteTicksUtc)
            {
                return cached.Manifest;
            }

            _manifestCache.TryRemove(info.ObjectId, out _);
        }

        var sawCorruptManifest = false;
        var relativePath = ObjectManifestRelativePath(info.BucketName, info.ObjectId);
        foreach (var disk in _disks)
        {
            var path = Path.Combine(disk.RootPath, relativePath);
            var fileInfo = new FileInfo(path);
            if (!fileInfo.Exists)
            {
                continue;
            }

            try
            {
                var rawBytes = await File.ReadAllBytesAsync(path, cancellationToken);
                var manifest = JsonSerializer.Deserialize(rawBytes, XlJsonContext.Default.XlObjectManifest);
                if (manifest is not null)
                {
                    if (sawCorruptManifest)
                    {
                        await TryQueueHealAsync(info, "ManifestCorrupt", cancellationToken);
                    }
                    else if (!_options.VerifyChecksumOnRead && _manifestCache.Count < 8192)
                    {
                        _manifestCache[info.ObjectId] = new CachedManifestEntry(
                            path,
                            fileInfo.Length,
                            fileInfo.LastWriteTimeUtc.Ticks,
                            manifest);
                    }

                    return manifest;
                }

                sawCorruptManifest = true;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                sawCorruptManifest = true;
            }
        }

        throw new MeansException(
            MeansErrorCodes.NoSuchKey,
            sawCorruptManifest ? "Object manifest is invalid." : "Object manifest is missing.",
            404);
    }

    private async Task QueueHealAsync(ObjectInfo info, string reason, CancellationToken cancellationToken)
    {
        var key = Keys.Heal(info.ObjectId);
        var now = DateTimeOffset.UtcNow;
        var existingBytes = await Db.GetAsync(key, cancellationToken);
        var existing = existingBytes is null ? null : DeserializeHealRecord(existingBytes, now);
        var maxAttemptsReached = existing is not null && existing.AttemptCount >= MaxRepairAttempts;
        var status = maxAttemptsReached
            ? HealStatuses.Failed
            : string.Equals(existing?.Status, HealStatuses.RetryScheduled, StringComparison.Ordinal)
                ? HealStatuses.RetryScheduled
                : HealStatuses.Pending;
        var record = new XlHealRecord(
            info.BucketName,
            info.Key,
            info.ObjectId,
            reason,
            status,
            existing?.AttemptCount ?? 0,
            existing?.QueuedAt ?? now,
            now,
            existing?.LastAttemptAt,
            status == HealStatuses.RetryScheduled ? existing?.NextAttemptAt : null,
            existing?.LastError);
        await Db.PutJsonAsync(key, record, cancellationToken);
    }

    private int MaxRepairAttempts => Math.Max(1, _options.ReplicaRepairMaxAttempts);

    private int MaxReplicationAttempts => Math.Max(1, _options.ReplicationMaxAttempts);

    private int MaxRepairConcurrency => Math.Clamp(_options.ReplicaRepairMaxConcurrency, 1, 32);

    private TimeSpan RepairThrottleDelay => TimeSpan.FromMilliseconds(Math.Clamp(_options.ReplicaRepairThrottleDelayMilliseconds, 0, 60_000));

    private int ShardTransferMaxConcurrency => Math.Clamp(_options.ShardTransferMaxConcurrency, 1, 64);

    private long DiskMinAvailableBytesAfterWrite => Math.Max(0, _options.DiskMinAvailableBytesAfterWrite);

    private double DiskMinAvailableRatioAfterWrite => Math.Clamp(_options.DiskMinAvailablePercentAfterWrite, 0, 95) / 100d;

    private int PlacementMinFaultDomains(int replicaCount)
    {
        return Math.Clamp(_options.PlacementMinFaultDomains, 0, Math.Max(1, replicaCount));
    }

    private string? ResolveLocalPoolId()
    {
        return _clusterCoordinator?.IsMultiPoolEnabled == true
            && !string.IsNullOrWhiteSpace(_clusterCoordinator.SelfPoolId)
            ? _clusterCoordinator.SelfPoolId.Trim()
            : null;
    }

    private string? ResolveLocalNodeId()
    {
        return _clusterCoordinator?.IsMultiPoolEnabled == true
            && !string.IsNullOrWhiteSpace(_clusterCoordinator.SelfNodeId)
            ? _clusterCoordinator.SelfNodeId.Trim()
            : null;
    }

    private ClusterTopology ScopeTopologyToLocalPool(ClusterTopology topology)
    {
        var localPoolId = ResolveLocalPoolId();
        if (localPoolId is null)
        {
            return topology;
        }

        var scopedNodes = topology.Nodes
            .Select(node =>
            {
                var poolDisks = node.Disks
                    .Where(disk => string.Equals(disk.PoolId, localPoolId, StringComparison.Ordinal))
                    .ToArray();
                return poolDisks.Length == 0 ? null : node with { Disks = poolDisks };
            })
            .Where(static node => node is not null)
            .Select(static node => node!)
            .ToArray();
        var scopedPools = topology.Pools
            .Where(pool => string.Equals(pool.PoolId, localPoolId, StringComparison.Ordinal))
            .ToArray();
        return new ClusterTopology(topology.Cluster, scopedNodes, scopedPools);
    }

    private bool TryResolveLocalDiskForPlannedReplica(ObjectPlacementReplica replica, out XlDisk? localDisk)
    {
        localDisk = _disks[replica.DiskId];
        if (localDisk is null)
        {
            return false;
        }

        var selfNodeId = ResolveLocalNodeId();
        if (selfNodeId is not null
            && !string.IsNullOrWhiteSpace(replica.NodeId)
            && !string.Equals(replica.NodeId, "local", StringComparison.Ordinal)
            && !string.Equals(replica.NodeId, selfNodeId, StringComparison.Ordinal))
        {
            localDisk = null;
            return false;
        }

        return true;
    }

    private ObjectPlacementRequest CreatePlacementRequest(
        string bucketName,
        string objectKey,
        string? versionId,
        int replicaCount,
        long contentLength,
        string? poolId = null)
    {
        return new ObjectPlacementRequest(
            bucketName,
            objectKey,
            versionId,
            replicaCount,
            contentLength,
            poolId ?? ResolveLocalPoolId(),
            DiskMinAvailableBytesAfterWrite,
            DiskMinAvailableRatioAfterWrite,
            PlacementMinFaultDomains(replicaCount));
    }

    private readonly object _diskCapacityRefreshLock = new();
    private long _lastDiskCapacityRefreshTicks;
    private static readonly long DiskCapacityRefreshIntervalTicks = TimeSpan.FromSeconds(5).Ticks;

    private void RefreshLocalDiskCapacity()
    {
        if (_disks.Count == 0)
        {
            return;
        }

        var nowTicks = DateTimeOffset.UtcNow.UtcTicks;
        var lastTicks = Interlocked.Read(ref _lastDiskCapacityRefreshTicks);
        if (nowTicks - lastTicks < DiskCapacityRefreshIntervalTicks)
        {
            return;
        }

        lock (_diskCapacityRefreshLock)
        {
            nowTicks = DateTimeOffset.UtcNow.UtcTicks;
            if (nowTicks - _lastDiskCapacityRefreshTicks < DiskCapacityRefreshIntervalTicks)
            {
                return;
            }

            _disks = _disks.Select(disk =>
            {
                try
                {
                    var capacity = StoragePathCapacityReader.Read(disk.RootPath);
                    return disk with
                    {
                        TotalBytes = capacity.TotalBytes,
                        AvailableBytes = capacity.AvailableBytes,
                        CapacityGroupId = capacity.CapacityGroupId
                    };
                }
                catch
                {
                    return disk with
                    {
                        Online = false,
                        TotalBytes = 0,
                        AvailableBytes = 0
                    };
                }
            }).ToArray();

            Interlocked.Exchange(ref _lastDiskCapacityRefreshTicks, nowTicks);
        }
    }

    private static XlHealRecord DeserializeHealRecord(byte[] value, DateTimeOffset fallbackTimestamp)
    {
        using var document = JsonDocument.Parse(value);
        var root = document.RootElement;
        var bucket = GetJsonString(root, "BucketName", "bucketName", "bucket") ?? string.Empty;
        var key = GetJsonString(root, "Key", "key") ?? string.Empty;
        var objectId = GetJsonString(root, "ObjectId", "objectId") ?? string.Empty;
        var reason = GetJsonString(root, "Reason", "reason") ?? "Unspecified";
        var attemptCount = Math.Max(0, GetJsonInt(root, "AttemptCount", "attemptCount", "attempts") ?? 0);
        return new XlHealRecord(
            bucket,
            key,
            objectId,
            reason,
            NormalizeHealStatus(GetJsonString(root, "Status", "status"), attemptCount),
            attemptCount,
            GetJsonDateTime(root, fallbackTimestamp, "QueuedAt", "queuedAt"),
            GetJsonDateTime(root, fallbackTimestamp, "UpdatedAt", "updatedAt"),
            GetJsonNullableDateTime(root, "LastAttemptAt", "lastAttemptAt"),
            GetJsonNullableDateTime(root, "NextAttemptAt", "nextAttemptAt"),
            TruncateHealError(GetJsonString(root, "LastError", "lastError")));
    }

    private static string NormalizeHealStatus(string? status, int attemptCount)
    {
        if (string.Equals(status, HealStatuses.Failed, StringComparison.OrdinalIgnoreCase))
        {
            return HealStatuses.Failed;
        }

        if (string.Equals(status, HealStatuses.RetryScheduled, StringComparison.OrdinalIgnoreCase))
        {
            return HealStatuses.RetryScheduled;
        }

        return attemptCount > 0 && !string.IsNullOrWhiteSpace(status)
            ? HealStatuses.RetryScheduled
            : HealStatuses.Pending;
    }

    private static string? GetJsonString(JsonElement element, params ReadOnlySpan<string> names)
    {
        return element[names] is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;
    }

    private static int? GetJsonInt(JsonElement element, params ReadOnlySpan<string> names)
    {
        return element[names] switch
        {
            { ValueKind: JsonValueKind.Number } value when value.TryGetInt32(out var number) => number,
            { ValueKind: JsonValueKind.String } value when int.TryParse(value.GetString(), out var number) => number,
            _ => null
        };
    }

    private static DateTimeOffset GetJsonDateTime(
        JsonElement element,
        DateTimeOffset fallback,
        params ReadOnlySpan<string> names)
    {
        return GetJsonNullableDateTime(element, names) ?? fallback;
    }

    private static DateTimeOffset? GetJsonNullableDateTime(JsonElement element, params ReadOnlySpan<string> names)
    {
        return element[names] is { ValueKind: JsonValueKind.String } value
            && DateTimeOffset.TryParse(value.GetString(), out var parsed)
            ? parsed.ToUniversalTime()
            : null;
    }

    private static string? TruncateHealError(string? error)
    {
        if (string.IsNullOrWhiteSpace(error))
        {
            return null;
        }

        return error.Length <= 512 ? error : error[..512];
    }

    private static class HealStatuses
    {
        public const string Pending = "Pending";
        public const string RetryScheduled = "RetryScheduled";
        public const string Failed = "Failed";
    }

    private static ObjectInfo ToObjectInfo(XlObjectRecord record, string? replicationStatus = null)
    {
        return new ObjectInfo(
            record.BucketName,
            record.Key,
            record.ObjectId,
            record.ETag,
            record.ContentLength,
            record.ContentType,
            record.LastModified,
            record.Metadata,
            record.CacheControl,
            record.ContentDisposition,
            string.IsNullOrWhiteSpace(record.VersionId) ? null : record.VersionId,
            record.Encryption?.Algorithm,
            record.Encryption?.KmsKeyId,
            NormalizeStorageClass(record.StorageClass),
            string.IsNullOrWhiteSpace(replicationStatus) ? null : replicationStatus);
    }

    private static string NormalizeStorageClass(string? storageClass)
    {
        return string.IsNullOrWhiteSpace(storageClass) ? StorageClasses.Standard : storageClass;
    }

    private ErasureCodingProfile DefaultEcProfile()
    {
        return new ErasureCodingProfile(
            "xlfs-default",
            Math.Max(1, _options.ErasureDataShards),
            Math.Max(0, _options.ErasureParityShards),
            128 * 1024,
            true,
            DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow);
    }

    private int WriteQuorum => _options.WriteQuorum > 0 ? _options.WriteQuorum : Math.Max(1, _options.ErasureDataShards);

    private int ReadQuorum => _options.ReadQuorum > 0 ? _options.ReadQuorum : 1;

    private MeansLogDb Db => _db ?? throw new InvalidOperationException("XlFs store is not initialized.");

    private IServerSideEncryptionProvider EncryptionProvider =>
        _encryptionProvider ?? throw new InvalidOperationException("XlFs store encryption provider is not initialized.");

    private static IReadOnlyDictionary<string, string> NormalizeMetadata(IReadOnlyDictionary<string, string> metadata)
    {
        return metadata.ToDictionary(item => item.Key.ToLowerInvariant(), item => item.Value, StringComparer.OrdinalIgnoreCase);
    }

    private static string NormalizeVersioningStatus(string status)
    {
        if (string.Equals(status, BucketVersioningStatuses.Enabled, StringComparison.OrdinalIgnoreCase))
        {
            return BucketVersioningStatuses.Enabled;
        }

        return string.Equals(status, BucketVersioningStatuses.Suspended, StringComparison.OrdinalIgnoreCase)
            ? BucketVersioningStatuses.Suspended
            : BucketVersioningStatuses.Off;
    }

    private string TempPath(string fileName)
    {
        return Path.Combine(_disks.Count > 0 ? _disks[0].RootPath : _options.ObjectsPath, ".means.sys", "tmp", fileName);
    }

    private static string ObjectRelativePath(string bucketName, string objectId, int setIndex)
    {
        return Path.Combine("objects", BucketHash(bucketName), objectId, "part." + setIndex.ToString("D2"));
    }

    private static string ObjectManifestRelativePath(string bucketName, string objectId)
    {
        return Path.Combine("objects", BucketHash(bucketName), objectId, "xl.meta");
    }

    private static string BucketHash(string bucketName)
    {
        if (BucketHashCache.TryGetValue(bucketName, out var cached))
        {
            return cached;
        }

        Span<byte> hash = stackalloc byte[32];
        var maxBytes = Encoding.UTF8.GetMaxByteCount(bucketName.Length);
        if (maxBytes <= 256)
        {
            Span<byte> utf8 = stackalloc byte[maxBytes];
            var written = Encoding.UTF8.GetBytes(bucketName, utf8);
            SHA256.HashData(utf8[..written], hash);
        }
        else
        {
            SHA256.HashData(Encoding.UTF8.GetBytes(bucketName), hash);
        }

        var computed = Convert.ToHexStringLower(hash[..4]);
        if (BucketHashCache.Count < 4096)
        {
            BucketHashCache.TryAdd(bucketName, computed);
        }

        return computed;
    }

    private static string Escape(string value)
    {
        if (value.Length == 0)
        {
            return string.Empty;
        }

        var maxBytes = Encoding.UTF8.GetMaxByteCount(value.Length);
        if (maxBytes <= 256)
        {
            Span<byte> utf8 = stackalloc byte[maxBytes];
            var written = Encoding.UTF8.GetBytes(value, utf8);
            return Convert.ToHexStringLower(utf8[..written]);
        }

        return Convert.ToHexStringLower(Encoding.UTF8.GetBytes(value));
    }

    private static string Unescape(string value)
    {
        return Encoding.UTF8.GetString(Convert.FromHexString(value));
    }

    private static string? EncodeToken(string key) => Escape(key);

    private static string? DecodeToken(string? token)
    {
        return string.IsNullOrWhiteSpace(token) ? null : Unescape(token);
    }

    private static string NormalizeEtag(string etag) => etag.Trim().Trim('"').ToLowerInvariant();

    private static byte[] Serialize<T>(T value) => JsonSerializer.SerializeToUtf8Bytes(value, XlJson.TypeInfo<T>());

    private static T Deserialize<T>(byte[] value)
    {
        return JsonSerializer.Deserialize(value, XlJson.TypeInfo<T>())
            ?? throw new InvalidOperationException("Stored XlFs metadata is invalid.");
    }

    private static string ResolvePath(string path)
    {
        return Path.IsPathRooted(path) ? path : Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, path));
    }

    private static async Task<string> ComputeFileSha256Async(string path, CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        return Convert.ToHexString(await SHA256.HashDataAsync(stream, cancellationToken)).ToLowerInvariant();
    }

    private static void DeleteFileQuietly(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
        }
    }

    private sealed class NoopClusterShardTransport : IClusterShardTransport
    {
        public static readonly NoopClusterShardTransport Instance = new();

        public bool Enabled => false;

        public Task<ClusterShardWriteResult> WriteShardAsync(
            ClusterNodeInfo node,
            string diskId,
            string relativePath,
            Stream content,
            long expectedLength,
            string expectedChecksumSha256,
            CancellationToken cancellationToken)
        {
            throw NotConfigured();
        }

        public Task<ClusterShardReadResult> OpenShardAsync(
            ClusterNodeInfo node,
            string diskId,
            string relativePath,
            CancellationToken cancellationToken)
        {
            throw NotConfigured();
        }

        public Task<ClusterShardStatResult> StatShardAsync(
            ClusterNodeInfo node,
            string diskId,
            string relativePath,
            CancellationToken cancellationToken)
        {
            throw NotConfigured();
        }

        public Task<bool> DeleteShardAsync(
            ClusterNodeInfo node,
            string diskId,
            string relativePath,
            CancellationToken cancellationToken)
        {
            throw NotConfigured();
        }

        public Task<ClusterShardWriteResult> WriteManifestAsync(
            ClusterNodeInfo node,
            string diskId,
            string relativePath,
            Stream content,
            long expectedLength,
            string expectedChecksumSha256,
            CancellationToken cancellationToken)
        {
            throw NotConfigured();
        }

        public Task<ClusterShardReadResult> OpenManifestAsync(
            ClusterNodeInfo node,
            string diskId,
            string relativePath,
            CancellationToken cancellationToken)
        {
            throw NotConfigured();
        }

        public Task<ClusterShardStatResult> StatManifestAsync(
            ClusterNodeInfo node,
            string diskId,
            string relativePath,
            CancellationToken cancellationToken)
        {
            throw NotConfigured();
        }

        public Task<bool> DeleteManifestAsync(
            ClusterNodeInfo node,
            string diskId,
            string relativePath,
            CancellationToken cancellationToken)
        {
            throw NotConfigured();
        }

        private static MeansException NotConfigured()
        {
            return new MeansException(MeansErrorCodes.InvalidRequest, "Cluster shard transport is not configured.", 503);
        }
    }
}
