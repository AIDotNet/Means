using Means.Configuration;
using Means.Core;
using Means.Infrastructure.XlFs;
using Microsoft.Extensions.Options;

namespace Means.Services;

/// <summary>
/// Coordinates cluster-wide control-plane metadata mutations across all peer nodes:
/// - SystemPool leader commits with monotonic ControlRevision and pushes batches to online peers.
/// - Non-leader nodes forward control mutations to SystemPool leader and fail-closed (503) if leader is offline.
/// - Reconnecting/restarting nodes catch up via incremental or snapshot sync.
/// </summary>
public sealed class ClusterControlPlaneCoordinator : IClusterControlPlaneCoordinator, IDisposable
{
    private readonly XlFsStore _localStore;
    private readonly IClusterPeerClient _peerClient;
    private readonly IOptions<ClusterOptions> _options;
    private readonly HybridLogicalClock _clock;
    private readonly ILogger<ClusterControlPlaneCoordinator> _logger;
    private readonly SemaphoreSlim _syncLock = new(1, 1);

    public ClusterControlPlaneCoordinator(
        XlFsStore localStore,
        IClusterPeerClient peerClient,
        IOptions<ClusterOptions> options,
        HybridLogicalClock clock,
        ILogger<ClusterControlPlaneCoordinator> logger)
    {
        _localStore = localStore;
        _peerClient = peerClient;
        _options = options;
        _clock = clock;
        _logger = logger;
        _localStore.AttachClusterCoordinator(this);
    }

    public bool IsMultiPoolEnabled => _options.Value.IsMultiPoolEnabled;

    public bool IsSystemLeader => _options.Value.IsSelfSystemLeader();

    public string SelfNodeId => _options.Value.ResolveSelfNodeId();

    public string SelfPoolId => _options.Value.ResolveSelfPoolId();

    public string SystemPoolId => _options.Value.ResolveSystemPoolId();

    public HlcTimestamp NextClock() => _clock.Next();

    public HlcTimestamp ObserveClock(string? remoteHeader) => _clock.Receive(remoteHeader);

    public async Task<bool> HandleControlPlaneMutationsAsync(
        IReadOnlyList<ClusterControlMutationEntry> entries,
        CancellationToken cancellationToken)
    {
        if (!IsMultiPoolEnabled || entries.Count == 0)
        {
            return false;
        }

        if (IsSystemLeader)
        {
            var batch = await _localStore.CommitControlMutationsAsLeaderAsync(
                SelfNodeId,
                entries,
                _options.Value.ControlSyncRetentionEntries,
                cancellationToken);
            await BroadcastBatchToPeersAsync(batch, excludeNodeId: null, cancellationToken);
            return true;
        }

        var leader = _options.Value.ResolveSystemLeader();
        if (leader is null || string.IsNullOrWhiteSpace(leader.Endpoint))
        {
            throw new MeansException(
                MeansErrorCodes.SlowDown,
                "Control plane is read-only: system pool leader is not configured.",
                503);
        }

        ClusterControlMutateResponse response;
        try
        {
            response = await _peerClient.MutateControlPlaneAsync(
                leader.Endpoint,
                new ClusterControlMutateRequest(SelfNodeId, entries),
                cancellationToken);
        }
        catch (MeansException ex) when (ex.StatusCode is 503 or 504)
        {
            throw new MeansException(
                MeansErrorCodes.SlowDown,
                $"Control plane is read-only while system pool leader '{leader.NodeId}' is unreachable.",
                503);
        }

        var applied = await _localStore.ApplyControlBatchAsync(
            new ClusterControlMutationBatch(response.Revision, SelfNodeId, response.HlcTimestamp, entries),
            cancellationToken);
        if (!applied)
        {
            await SyncFromLeaderAsync(cancellationToken);
        }

        return true;
    }

    public async Task<ClusterControlMutateResponse> AcceptFollowerMutationAsync(
        ClusterControlMutateRequest request,
        CancellationToken cancellationToken)
    {
        if (!IsSystemLeader)
        {
            throw new MeansException(
                MeansErrorCodes.InvalidRequest,
                $"Node '{SelfNodeId}' is not the system pool leader.",
                409);
        }

        var batch = await _localStore.CommitControlMutationsAsLeaderAsync(
            request.OriginNodeId,
            request.Entries,
            _options.Value.ControlSyncRetentionEntries,
            cancellationToken);
        await BroadcastBatchToPeersAsync(batch, excludeNodeId: request.OriginNodeId, cancellationToken);
        return new ClusterControlMutateResponse(batch.Revision, batch.HlcTimestamp);
    }

    public async Task ApplyReplicatedBatchAsync(
        ClusterControlMutationBatch batch,
        CancellationToken cancellationToken)
    {
        var applied = await _localStore.ApplyControlBatchAsync(batch, cancellationToken);
        if (!applied)
        {
            _logger.LogInformation(
                "Control-plane revision gap detected on node {NodeId} (incoming rev={Revision}); syncing from leader.",
                SelfNodeId,
                batch.Revision);
            await SyncFromLeaderAsync(cancellationToken);
        }
    }

    public void Dispose()
    {
        _syncLock.Dispose();
    }

    public Task<ClusterControlSyncResponse> ExportSyncAsync(
        long sinceRevision,
        CancellationToken cancellationToken)
    {
        return _localStore.ExportControlSyncAsync(sinceRevision, cancellationToken);
    }

    public async Task<bool> SyncFromLeaderAsync(CancellationToken cancellationToken)
    {
        if (!IsMultiPoolEnabled || IsSystemLeader || !_peerClient.Enabled)
        {
            return false;
        }

        var leader = _options.Value.ResolveSystemLeader();
        if (leader is null || string.IsNullOrWhiteSpace(leader.Endpoint))
        {
            return false;
        }

        if (!await _syncLock.WaitAsync(0, cancellationToken))
        {
            return false;
        }

        try
        {
            var localRev = await _localStore.GetControlRevisionAsync(cancellationToken);
            var syncResponse = await _peerClient.SyncControlPlaneAsync(leader.Endpoint, localRev, cancellationToken);
            if (syncResponse.CurrentRevision > localRev || syncResponse.FullSnapshot)
            {
                await _localStore.ApplyControlSyncResponseAsync(syncResponse, cancellationToken);
                return true;
            }

            return false;
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Failed to sync control-plane metadata from system leader {LeaderNodeId}.", leader.NodeId);
            return false;
        }
        finally
        {
            _syncLock.Release();
        }
    }

    private async Task BroadcastBatchToPeersAsync(
        ClusterControlMutationBatch batch,
        string? excludeNodeId,
        CancellationToken cancellationToken)
    {
        if (!_peerClient.Enabled)
        {
            return;
        }

        var selfNodeId = SelfNodeId;
        var peers = _options.Value.EnumerateAllConfiguredNodes()
            .Where(item =>
                !string.Equals(item.Node.NodeId.Trim(), selfNodeId, StringComparison.Ordinal)
                && (excludeNodeId is null || !string.Equals(item.Node.NodeId.Trim(), excludeNodeId, StringComparison.Ordinal)))
            .ToArray();
        if (peers.Length == 0)
        {
            return;
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(_options.Value.PeerRequestTimeoutSeconds, 2, 30)));
        var tasks = peers.Select(async peer =>
        {
            try
            {
                await _peerClient.ApplyControlBatchAsync(peer.Node.Endpoint, batch, timeoutCts.Token);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                // Offline peer will catch up automatically on next heartbeat via ControlRevision check.
                _logger.LogWarning(
                    ex,
                    "Peer {PeerNodeId} did not acknowledge control revision {Revision}; will catch up on reconnect.",
                    peer.Node.NodeId,
                    batch.Revision);
            }
        });
        await Task.WhenAll(tasks);
    }
}
