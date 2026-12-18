using Means.Configuration;
using Means.Core;
using Means.Infrastructure.XlFs;
using Microsoft.Extensions.Options;

namespace Means.Services;

/// <summary>
/// Registers the current process as a storage node, refreshes its disk heartbeat,
/// and in multi-pool mode exchanges peer mesh heartbeats + control-plane revision sync
/// with all configured cluster peers.
/// </summary>
public sealed class LocalClusterNodeHeartbeatService : BackgroundService
{
    private readonly XlFsStore _localStore;
    private readonly IClusterPeerClient _peerClient;
    private readonly IClusterControlPlaneCoordinator _controlPlane;
    private readonly ClusterPeerStateRegistry _peerStates;
    private readonly IOptions<ClusterOptions> _clusterOptions;
    private readonly IOptions<XlFsOptions> _storageOptions;
    private readonly IBackgroundTaskRegistry _backgroundTasks;
    private readonly ILogger<LocalClusterNodeHeartbeatService> _logger;
    private readonly BackgroundTaskDescriptor _task;

    public LocalClusterNodeHeartbeatService(
        XlFsStore localStore,
        IClusterPeerClient peerClient,
        IClusterControlPlaneCoordinator controlPlane,
        ClusterPeerStateRegistry peerStates,
        IOptions<ClusterOptions> clusterOptions,
        IOptions<XlFsOptions> storageOptions,
        IBackgroundTaskRegistry backgroundTasks,
        ILogger<LocalClusterNodeHeartbeatService> logger)
    {
        _localStore = localStore;
        _peerClient = peerClient;
        _controlPlane = controlPlane;
        _peerStates = peerStates;
        _clusterOptions = clusterOptions;
        _storageOptions = storageOptions;
        _backgroundTasks = backgroundTasks;
        _logger = logger;
        var interval = clusterOptions.Value.IsMultiPoolEnabled
            ? clusterOptions.Value.PeerHeartbeatIntervalSeconds
            : clusterOptions.Value.HeartbeatIntervalSeconds;
        _task = BackgroundTaskDescriptors.ClusterHeartbeat(interval);
        _backgroundTasks.Register(_task);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            await RefreshNowAsync(stoppingToken);

            var options = _clusterOptions.Value;
            var intervalSeconds = options.IsMultiPoolEnabled
                ? Math.Max(2, options.PeerHeartbeatIntervalSeconds)
                : Math.Max(5, options.HeartbeatIntervalSeconds);
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(intervalSeconds), stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
        }
    }

    public async Task RefreshNowAsync(CancellationToken cancellationToken)
    {
        try
        {
            await _backgroundTasks.RunAsync(
                _task,
                async token =>
                {
                    var now = DateTimeOffset.UtcNow;
                    var registration = CreateLocalRegistration(now);
                    await _localStore.RegisterNodeAsync(registration, token);
                    await _localStore.HeartbeatNodeAsync(
                        new ClusterNodeHeartbeat(
                            registration.NodeId,
                            registration.Disks.Select(disk => new StorageDiskHeartbeat(
                                disk.DiskId,
                                disk.TotalBytes,
                                disk.AvailableBytes,
                                disk.Status,
                                now,
                                disk.CapacityGroupId)).ToArray(),
                            now),
                        token);

                    var options = _clusterOptions.Value;
                    if (!options.IsMultiPoolEnabled)
                    {
                        return $"node={registration.NodeId}; disks={registration.Disks.Count}";
                    }

                    // Ensure configured pool policies are persisted locally.
                    foreach (var poolConfig in options.Pools)
                    {
                        if (!string.IsNullOrWhiteSpace(poolConfig.PoolId))
                        {
                            await _localStore.SetPoolPolicyAsync(
                                poolConfig.PoolId,
                                poolConfig.Name,
                                poolConfig.Storage.ToPolicy(),
                                token);
                        }
                    }

                    var (localObjCount, localUsedBytes, localUsages) = await _localStore.GetLocalUsageSummaryAsync(token);
                    var localRev = await _localStore.GetControlRevisionAsync(token);
                    var localPoolState = await _localStore.GetPoolStateAsync(registration.PoolId, token);
                    var localDrainProgress = await _localStore.GetPoolDrainProgressAsync(registration.PoolId, token);
                    _peerStates.Record(new PeerLiveMetricsSnapshot(
                        registration.NodeId,
                        registration.PoolId,
                        localRev,
                        localObjCount,
                        localUsedBytes,
                        localUsages,
                        now));

                    if (!_peerClient.Enabled)
                    {
                        return $"node={registration.NodeId}; disks={registration.Disks.Count}; peers=disabled";
                    }

                    var request = new PeerHeartbeatExchangeRequest(
                        registration,
                        localRev,
                        _controlPlane.NextClock().Format(),
                        localObjCount,
                        localUsedBytes,
                        localPoolState,
                        localDrainProgress,
                        localUsages);

                    var peers = options.EnumerateAllConfiguredNodes()
                        .Where(item => !string.Equals(item.Node.NodeId.Trim(), registration.NodeId, StringComparison.Ordinal))
                        .ToArray();

                    var onlinePeers = 0;
                    var needControlSync = false;
                    await Parallel.ForEachAsync(
                        peers,
                        new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = token },
                        async (peer, ct) =>
                        {
                            try
                            {
                                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                                timeoutCts.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(options.PeerRequestTimeoutSeconds, 2, 30)));
                                var response = await _peerClient.ExchangeHeartbeatAsync(peer.Node.Endpoint, request, timeoutCts.Token);
                                await RecordRemoteHeartbeatAsync(
                                    response.Node,
                                    response.ControlRevision,
                                    response.ObjectCount,
                                    response.UsedBytes,
                                    response.BucketUsages ?? [],
                                    ct);
                                Interlocked.Increment(ref onlinePeers);
                                if (!_controlPlane.IsSystemLeader && response.ControlRevision > localRev)
                                {
                                    needControlSync = true;
                                }
                            }
                            catch (Exception ex) when (!ct.IsCancellationRequested)
                            {
                                _logger.LogDebug(ex, "Peer heartbeat to {PeerNodeId} ({Endpoint}) failed.", peer.Node.NodeId, peer.Node.Endpoint);
                            }
                        });

                    if (!_controlPlane.IsSystemLeader && (needControlSync || localRev == 0))
                    {
                        await _controlPlane.SyncFromLeaderAsync(token);
                    }

                    return $"node={registration.NodeId}; disks={registration.Disks.Count}; peersOnline={onlinePeers}/{peers.Length}; rev={localRev}";
                },
                cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to refresh cluster node heartbeat.");
        }
    }

    public async Task RecordRemoteHeartbeatAsync(
        ClusterNodeRegistration remoteNode,
        long remoteControlRevision,
        long objectCount,
        long usedBytes,
        IReadOnlyList<BucketUsageInfo> bucketUsages,
        CancellationToken cancellationToken)
    {
        await _localStore.RegisterNodeAsync(remoteNode, cancellationToken);
        var now = DateTimeOffset.UtcNow;
        await _localStore.HeartbeatNodeAsync(
            new ClusterNodeHeartbeat(
                remoteNode.NodeId,
                remoteNode.Disks.Select(disk => new StorageDiskHeartbeat(
                    disk.DiskId,
                    disk.TotalBytes,
                    disk.AvailableBytes,
                    disk.Status,
                    now,
                    disk.CapacityGroupId)).ToArray(),
                now),
            cancellationToken);
        _peerStates.Record(new PeerLiveMetricsSnapshot(
            remoteNode.NodeId,
            remoteNode.PoolId,
            remoteControlRevision,
            objectCount,
            usedBytes,
            bucketUsages,
            now));
    }

    public ClusterNodeRegistration CreateLocalRegistration(DateTimeOffset now)
    {
        var options = _clusterOptions.Value;
        var nodeId = options.ResolveSelfNodeId();
        var poolId = options.ResolveSelfPoolId();
        var poolName = options.ResolveSelfPoolName();
        var endpoint = options.ResolveSelfNodeEndpoint();
        var configuredNode = options.Pools
            .SelectMany(pool => pool.Nodes)
            .FirstOrDefault(node => string.Equals(node.NodeId.Trim(), nodeId, StringComparison.Ordinal));
        var faultDomain = Normalize(
            !string.IsNullOrWhiteSpace(configuredNode?.FaultDomain) ? configuredNode.FaultDomain : options.FaultDomain,
            nodeId);
        var disks = ReadObjectDisks(options, poolId);
        return new ClusterNodeRegistration(
            Normalize(options.ClusterId, "local"),
            Normalize(options.ClusterName, "Local Means Cluster"),
            nodeId,
            Environment.MachineName,
            endpoint,
            poolId,
            poolName,
            disks,
            now,
            faultDomain);
    }

    private IReadOnlyList<StorageDiskRegistration> ReadObjectDisks(ClusterOptions options, string poolId)
    {
        var storage = _storageOptions.Value;
        var configuredRoots = storage.Disks
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Select(ResolvePath)
            .ToArray();
        var roots = configuredRoots.Length == 0
            ? [ResolvePath(storage.ObjectsPath)]
            : configuredRoots;
        List<StorageDiskRegistration> disks = [with(capacity: roots.Length)];
        for (var index = 0; index < roots.Length; index++)
        {
            var path = roots[index];
            var fallbackDiskId = roots.Length == 1 && configuredRoots.Length == 0
                ? Normalize(options.ObjectDiskId, "local-objects")
                : "disk-" + index.ToString("D2");
            try
            {
                Directory.CreateDirectory(path);
                var capacity = StoragePathCapacityReader.Read(path);
                disks.Add(new StorageDiskRegistration(
                    ReadFormattedDiskId(path, fallbackDiskId),
                    poolId,
                    path,
                    capacity.TotalBytes,
                    capacity.AvailableBytes,
                    StorageDiskStatuses.Online,
                    capacity.CapacityGroupId));
            }
            catch
            {
                disks.Add(new StorageDiskRegistration(
                    fallbackDiskId,
                    poolId,
                    path,
                    0,
                    0,
                    StorageDiskStatuses.Offline));
            }
        }

        return disks;
    }

    private static string ReadFormattedDiskId(string rootPath, string fallback)
    {
        var formatPath = Path.Combine(rootPath, ".means.sys", "format.json");
        try
        {
            if (!File.Exists(formatPath))
            {
                return fallback;
            }

            using var document = System.Text.Json.JsonDocument.Parse(File.ReadAllText(formatPath));
            if ((document.RootElement.TryGetProperty("DiskId", out var diskId)
                    || document.RootElement.TryGetProperty("diskId", out diskId))
                && diskId.ValueKind == System.Text.Json.JsonValueKind.String
                && !string.IsNullOrWhiteSpace(diskId.GetString()))
            {
                return diskId.GetString()!;
            }

            return fallback;
        }
        catch
        {
            return fallback;
        }
    }

    private static string ResolvePath(string path)
    {
        return Path.IsPathRooted(path) ? path : Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, path));
    }

    private static string Normalize(string value, string fallback)
    {
        return string.IsNullOrWhiteSpace(value) ? fallback : value.Trim();
    }
}
