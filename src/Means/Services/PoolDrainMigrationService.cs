using Means.Configuration;
using Means.Core;
using Means.Infrastructure.XlFs;
using Microsoft.Extensions.Options;

namespace Means.Services;

/// <summary>
/// Background and on-demand migration worker for draining a Storage Pool (Active -> Draining -> Drained)
/// and for cross-pool capacity rebalancing when heterogeneous pools are added.
/// </summary>
public sealed class PoolDrainMigrationService : BackgroundService
{
    public const string TaskId = "pool-drain-migration";

    public static BackgroundTaskDescriptor CreateTaskDescriptor() => new(
        TaskId,
        "Pool Drain & Migration",
        "Cluster",
        30,
        ManualRunSupported: true);

    private readonly XlFsStore _localStore;
    private readonly ClusterRoutingObjectStore _routingStore;
    private readonly IClusterControlPlaneCoordinator _controlPlane;
    private readonly IOptions<ClusterOptions> _clusterOptions;
    private readonly IBackgroundTaskRegistry _backgroundTasks;
    private readonly ILogger<PoolDrainMigrationService> _logger;
    private readonly BackgroundTaskDescriptor _task;

    public PoolDrainMigrationService(
        XlFsStore localStore,
        ClusterRoutingObjectStore routingStore,
        IClusterControlPlaneCoordinator controlPlane,
        IOptions<ClusterOptions> clusterOptions,
        IBackgroundTaskRegistry backgroundTasks,
        ILogger<PoolDrainMigrationService> logger)
    {
        _localStore = localStore;
        _routingStore = routingStore;
        _controlPlane = controlPlane;
        _clusterOptions = clusterOptions;
        _backgroundTasks = backgroundTasks;
        _logger = logger;
        _task = CreateTaskDescriptor();
        _backgroundTasks.Register(_task);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(15), stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }

            if (!_clusterOptions.Value.IsMultiPoolEnabled)
            {
                continue;
            }

            try
            {
                await RunDrainPassAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Pool drain migration background pass failed.");
            }
        }
    }

    public async Task<PoolDrainStatusResponse> StartDrainPoolAsync(string poolId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(poolId))
        {
            throw new MeansException(MeansErrorCodes.InvalidArgument, "Pool id is required.", 400);
        }

        var normalizedPoolId = poolId.Trim();
        var topology = await _routingStore.GetCurrentTopologyAsync(cancellationToken);
        var targetPool = topology.Pools.FirstOrDefault(p => string.Equals(p.PoolId, normalizedPoolId, StringComparison.Ordinal))
            ?? throw new MeansException(MeansErrorCodes.InvalidArgument, $"Storage pool '{normalizedPoolId}' was not found.", 404);

        var otherActivePools = topology.Pools.Count(p =>
            !string.Equals(p.PoolId, normalizedPoolId, StringComparison.Ordinal)
            && string.Equals(p.State, StoragePoolStates.Active, StringComparison.Ordinal)
            && p.AvailableBytes > 0);
        if (otherActivePools == 0)
        {
            throw new MeansException(
                MeansErrorCodes.InvalidArgument,
                $"Cannot drain pool '{normalizedPoolId}' because no other active pool with available capacity exists.",
                409);
        }

        var now = DateTimeOffset.UtcNow;
        var initialProgress = targetPool.DrainProgress ?? new PoolDrainProgress(0, 0, 0, 0, now, now);
        await _localStore.SetPoolStateAsync(normalizedPoolId, StoragePoolStates.Draining, initialProgress, cancellationToken);
        return new PoolDrainStatusResponse(normalizedPoolId, StoragePoolStates.Draining, initialProgress);
    }

    public async Task<PoolDrainStatusResponse> ResumePoolAsync(string poolId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(poolId))
        {
            throw new MeansException(MeansErrorCodes.InvalidArgument, "Pool id is required.", 400);
        }

        var normalizedPoolId = poolId.Trim();
        await _localStore.SetPoolStateAsync(normalizedPoolId, StoragePoolStates.Active, drainProgress: null, cancellationToken);
        return new PoolDrainStatusResponse(normalizedPoolId, StoragePoolStates.Active, null);
    }

    public async Task<PoolDrainStatusResponse> GetDrainStatusAsync(string poolId, CancellationToken cancellationToken)
    {
        var normalizedPoolId = poolId.Trim();
        var state = await _localStore.GetPoolStateAsync(normalizedPoolId, cancellationToken);
        var progress = await _localStore.GetPoolDrainProgressAsync(normalizedPoolId, cancellationToken);
        return new PoolDrainStatusResponse(normalizedPoolId, state, progress);
    }

    public async Task<string> RunDrainPassAsync(CancellationToken cancellationToken)
    {
        if (!_clusterOptions.Value.IsMultiPoolEnabled)
        {
            return "single-node";
        }

        var selfPoolId = _controlPlane.SelfPoolId;
        var state = await _localStore.GetPoolStateAsync(selfPoolId, cancellationToken);
        if (!string.Equals(state, StoragePoolStates.Draining, StringComparison.Ordinal))
        {
            return $"pool={selfPoolId}; state={state}";
        }

        var summary = string.Empty;
        await _backgroundTasks.RunAsync(
            _task,
            async token =>
            {
                var existingProgress = await _localStore.GetPoolDrainProgressAsync(selfPoolId, token);
                var startedAt = existingProgress?.StartedAt ?? DateTimeOffset.UtcNow;
                var migratedObjects = existingProgress?.MigratedObjects ?? 0;
                var failedObjects = existingProgress?.FailedObjects ?? 0;
                var migratedBytes = existingProgress?.MigratedBytes ?? 0;
                var lastError = existingProgress?.LastError;

                var topology = await _routingStore.GetCurrentTopologyAsync(token);
                HashSet<string> excluded = [with(comparer: StringComparer.Ordinal)];
                excluded.Add(selfPoolId);

                const int pageSize = 100;
                string? cursor = null;
                while (true)
                {
                    var batch = await _localStore.ScanLocalObjectsForDrainAsync(afterStorageKey: cursor, limit: pageSize, token);
                    if (batch.Count == 0)
                    {
                        break;
                    }

                    foreach (var (storageKey, record) in batch)
                    {
                        cursor = storageKey;
                        token.ThrowIfCancellationRequested();
                        if (record.IsDeleteMarker)
                        {
                            await _localStore.DeleteObjectAsync(
                                record.BucketName,
                                record.Key,
                                string.IsNullOrEmpty(record.VersionId) ? null : record.VersionId,
                                bypassGovernanceRetention: true,
                                token);
                            continue;
                        }

                        try
                        {
                            var targetPoolId = _routingStore.SelectTargetPoolForWrite(
                                topology,
                                record.ContentLength,
                                preferredPoolId: null,
                                excludedPoolIds: excluded);

                            var versionId = string.IsNullOrEmpty(record.VersionId) ? null : record.VersionId;
                            var (retention, legalHold) = await TryReadObjectLockStateAsync(record.BucketName, record.Key, versionId, token);
                            await using var objectData = await _localStore.GetObjectAsync(record.BucketName, record.Key, versionId, token);
                            var written = await _routingStore.PutObjectToExplicitPoolAsync(
                                targetPoolId,
                                new PutObjectRequest(
                                    record.BucketName,
                                    record.Key,
                                    objectData.Content,
                                    record.ContentType,
                                    record.Metadata,
                                    record.CacheControl,
                                    record.ContentDisposition,
                                    ServerSideEncryption: record.Encryption?.Algorithm,
                                    KmsKeyId: record.Encryption?.KmsKeyId,
                                    StorageClass: record.StorageClass,
                                    Retention: retention,
                                    LegalHold: legalHold,
                                    Tags: record.Tags,
                                    ExpectedContentLength: record.ContentLength),
                                topology,
                                token);

                            if (written.ContentLength != record.ContentLength
                                || (!string.IsNullOrEmpty(record.ETag) && !string.Equals(written.ETag, record.ETag, StringComparison.Ordinal)))
                            {
                                throw new MeansException(
                                    MeansErrorCodes.InternalError,
                                    $"Migrated object {record.BucketName}/{record.Key} integrity check mismatch (expected ETag {record.ETag}, got {written.ETag}).",
                                    500);
                            }

                            await _localStore.DeleteObjectAsync(
                                record.BucketName,
                                record.Key,
                                versionId,
                                bypassGovernanceRetention: true,
                                token);

                            migratedObjects++;
                            migratedBytes += record.ContentLength;
                        }
                        catch (Exception ex) when (!token.IsCancellationRequested)
                        {
                            failedObjects++;
                            lastError = $"{record.BucketName}/{record.Key}: {ex.Message}";
                            _logger.LogWarning(ex, "Failed to migrate {Bucket}/{Key} out of draining pool {PoolId}.", record.BucketName, record.Key, selfPoolId);
                        }
                    }

                    if (batch.Count < pageSize)
                    {
                        break;
                    }
                }

                var remaining = await _localStore.CountLocalPoolObjectsAndUploadsAsync(token);
                var nextState = remaining == 0 ? StoragePoolStates.Drained : StoragePoolStates.Draining;
                var updatedProgress = new PoolDrainProgress(
                    migratedObjects,
                    failedObjects,
                    remaining,
                    migratedBytes,
                    startedAt,
                    DateTimeOffset.UtcNow,
                    lastError);
                await _localStore.SetPoolStateAsync(selfPoolId, nextState, updatedProgress, token);

                summary = $"pool={selfPoolId}; state={nextState}; migrated={migratedObjects}; remaining={remaining}; failed={failedObjects}";
                return summary;
            },
            cancellationToken);

        return summary;
    }

    public async Task<string> RebalanceAcrossPoolsAsync(int maxObjects, CancellationToken cancellationToken)
    {
        if (!_clusterOptions.Value.IsMultiPoolEnabled)
        {
            return "single-node";
        }

        var selfPoolId = _controlPlane.SelfPoolId;
        var topology = await _routingStore.GetCurrentTopologyAsync(cancellationToken);
        var selfPool = topology.Pools.FirstOrDefault(p => string.Equals(p.PoolId, selfPoolId, StringComparison.Ordinal));
        if (selfPool is null || selfPool.TotalBytes <= 0 || !string.Equals(selfPool.State, StoragePoolStates.Active, StringComparison.Ordinal))
        {
            return $"pool={selfPoolId}; skipped";
        }

        var selfFreeRatio = (double)selfPool.AvailableBytes / selfPool.TotalBytes;
        var mostFreePool = topology.Pools
            .Where(p =>
                !string.Equals(p.PoolId, selfPoolId, StringComparison.Ordinal)
                && string.Equals(p.State, StoragePoolStates.Active, StringComparison.Ordinal)
                && p.TotalBytes > 0)
            .OrderByDescending(p => (double)p.AvailableBytes / p.TotalBytes)
            .FirstOrDefault();

        if (mostFreePool is null)
        {
            return $"pool={selfPoolId}; no-target-pool";
        }

        var targetFreeRatio = (double)mostFreePool.AvailableBytes / mostFreePool.TotalBytes;
        if (targetFreeRatio - selfFreeRatio < 0.10)
        {
            return $"pool={selfPoolId}; balanced (selfFree={selfFreeRatio:P1}, targetFree={targetFreeRatio:P1})";
        }

        var moved = 0;
        var batch = await _localStore.ScanLocalObjectsForDrainAsync(afterStorageKey: null, Math.Clamp(maxObjects, 1, 200), cancellationToken);
        foreach (var (_, record) in batch)
        {
            if (record.IsDeleteMarker)
            {
                continue;
            }

            var versionId = string.IsNullOrEmpty(record.VersionId) ? null : record.VersionId;
            var (retention, legalHold) = await TryReadObjectLockStateAsync(record.BucketName, record.Key, versionId, cancellationToken);
            await using var objectData = await _localStore.GetObjectAsync(record.BucketName, record.Key, versionId, cancellationToken);
            var written = await _routingStore.PutObjectToExplicitPoolAsync(
                mostFreePool.PoolId,
                new PutObjectRequest(
                    record.BucketName,
                    record.Key,
                    objectData.Content,
                    record.ContentType,
                    record.Metadata,
                    record.CacheControl,
                    record.ContentDisposition,
                    ServerSideEncryption: record.Encryption?.Algorithm,
                    KmsKeyId: record.Encryption?.KmsKeyId,
                    StorageClass: record.StorageClass,
                    Retention: retention,
                    LegalHold: legalHold,
                    Tags: record.Tags,
                    ExpectedContentLength: record.ContentLength),
                topology,
                cancellationToken);
            if (written.ContentLength == record.ContentLength)
            {
                await _localStore.DeleteObjectAsync(record.BucketName, record.Key, versionId, bypassGovernanceRetention: true, cancellationToken);
                moved++;
            }
        }

        return $"pool={selfPoolId}->{mostFreePool.PoolId}; moved={moved}";
    }

    private async Task<(ObjectRetention? Retention, ObjectLegalHold? LegalHold)> TryReadObjectLockStateAsync(
        string bucketName,
        string key,
        string? versionId,
        CancellationToken cancellationToken)
    {
        var lockConfig = await _localStore.GetObjectLockConfigurationAsync(bucketName, cancellationToken);
        if (lockConfig is null
            || !string.Equals(lockConfig.ObjectLockEnabled, ObjectLockEnabledValues.Enabled, StringComparison.OrdinalIgnoreCase))
        {
            return (null, null);
        }

        var retention = await _localStore.GetObjectRetentionAsync(bucketName, key, versionId, cancellationToken);
        var legalHold = await _localStore.GetObjectLegalHoldAsync(bucketName, key, versionId, cancellationToken);
        return (retention, legalHold);
    }
}
