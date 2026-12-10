using System.Collections.Concurrent;
using Means.Core;

namespace Means.Services;

public sealed record PeerLiveMetricsSnapshot(
    string NodeId,
    string PoolId,
    long ControlRevision,
    long ObjectCount,
    long UsedBytes,
    IReadOnlyList<BucketUsageInfo> BucketUsages,
    DateTimeOffset UpdatedAtUtc);

/// <summary>
/// In-memory cache of live peer metrics, revisions, and bucket usage snapshots exchanged via peer heartbeats.
/// </summary>
public sealed class ClusterPeerStateRegistry
{
    private readonly ConcurrentDictionary<string, PeerLiveMetricsSnapshot> _snapshots = new(StringComparer.Ordinal);

    public void Record(PeerLiveMetricsSnapshot snapshot)
    {
        _snapshots[snapshot.NodeId] = snapshot;
    }

    public IReadOnlyList<PeerLiveMetricsSnapshot> GetAll()
    {
        return _snapshots.Values.ToArray();
    }

    public PeerLiveMetricsSnapshot? TryGet(string nodeId)
    {
        return _snapshots.TryGetValue(nodeId, out var snapshot) ? snapshot : null;
    }

    public long GetBucketTotalObjects(string bucketName, DateTimeOffset offlineBeforeUtc)
    {
        long total = 0;
        foreach (var snapshot in _snapshots.Values)
        {
            if (snapshot.UpdatedAtUtc < offlineBeforeUtc)
            {
                continue;
            }

            foreach (var usage in snapshot.BucketUsages)
            {
                if (string.Equals(usage.BucketName, bucketName, StringComparison.Ordinal))
                {
                    total += usage.ObjectCount;
                }
            }
        }

        return total;
    }

    public long GetBucketTotalBytes(string bucketName, DateTimeOffset offlineBeforeUtc)
    {
        long total = 0;
        foreach (var snapshot in _snapshots.Values)
        {
            if (snapshot.UpdatedAtUtc < offlineBeforeUtc)
            {
                continue;
            }

            foreach (var usage in snapshot.BucketUsages)
            {
                if (string.Equals(usage.BucketName, bucketName, StringComparison.Ordinal))
                {
                    total += usage.TotalBytes;
                }
            }
        }

        return total;
    }
}
