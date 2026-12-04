using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace Means.Core;

/// <summary>
/// Deterministic object placement planner for replica and erasure-shard writes.
/// It keeps each object inside one storage pool, prefers distinct nodes inside
/// that pool, then falls back to additional online disks when needed.
/// </summary>
public sealed class DeterministicObjectPlacementPlanner(string placementSeed = "means-v1") : IObjectPlacementPlanner
{
    public ObjectPlacementPlan PlanPlacement(ObjectPlacementRequest request, ClusterTopology topology)
    {
        IObjectPlacementPlanner.ValidateRequest(request);

        var allCandidates = topology.Nodes
            .Where(node => node.Status == ClusterNodeStatuses.Online)
            .SelectMany(node => node.Disks
                .Where(disk => disk.Status == StorageDiskStatuses.Online)
                .Where(disk => IObjectPlacementPlanner.HasWriteCapacity(disk, request))
                .Where(disk => request.PoolId is null || string.Equals(disk.PoolId, request.PoolId, StringComparison.Ordinal))
                .Select(disk => new PlacementCandidate(
                    node.NodeId,
                    IObjectPlacementPlanner.NormalizeFaultDomain(node.FaultDomain, node.NodeId),
                    disk.DiskId,
                    disk.PoolId,
                    disk.MountPath,
                    disk.AvailableBytes)))
            .ToArray();
        var candidates = SelectPoolCandidates(request, allCandidates)
            .OrderBy(candidate => Score(request, candidate))
            .ThenBy(candidate => candidate.NodeId, StringComparer.Ordinal)
            .ThenBy(candidate => candidate.DiskId, StringComparer.Ordinal)
            .ToArray();

        if (candidates.Length < request.ReplicaCount)
        {
            throw new MeansException(
                MeansErrorCodes.InvalidArgument,
                $"Insufficient online capacity for {request.ReplicaCount} replicas.",
                503);
        }

        List<PlacementCandidate> selected = [with(capacity: request.ReplicaCount)];
        HashSet<string> selectedNodes = [with(capacity: request.ReplicaCount, comparer: StringComparer.Ordinal)];
        HashSet<string> selectedFaultDomains = [with(capacity: request.ReplicaCount, comparer: StringComparer.Ordinal)];

        SelectCandidates(candidate =>
            !selectedFaultDomains.Contains(candidate.FaultDomain)
            && !selectedNodes.Contains(candidate.NodeId));

        SelectCandidates(candidate => !selectedNodes.Contains(candidate.NodeId));

        SelectCandidates(_ => true);

        if (selected
                .Select(candidate => candidate.FaultDomain)
                .Distinct(StringComparer.Ordinal)
                .Count() < request.MinimumDistinctFaultDomains)
        {
            throw new MeansException(
                MeansErrorCodes.InvalidArgument,
                $"Insufficient fault domains for {request.ReplicaCount} replicas.",
                503);
        }

        return new ObjectPlacementPlan(
            request.BucketName,
            request.ObjectKey,
            request.VersionId,
            selected.Select((candidate, index) => new ObjectPlacementReplica(
                index,
                candidate.NodeId,
                candidate.DiskId,
                candidate.PoolId,
                candidate.MountPath)).ToArray());

        void SelectCandidates(Func<PlacementCandidate, bool> predicate)
        {
            foreach (var candidate in candidates)
            {
                if (selected.Count == request.ReplicaCount)
                {
                    return;
                }

                if (selected.Contains(candidate))
                {
                    continue;
                }

                if (!predicate(candidate))
                {
                    continue;
                }

                selected.Add(candidate);
                selectedNodes.Add(candidate.NodeId);
                selectedFaultDomains.Add(candidate.FaultDomain);
            }
        }
    }

    private PlacementCandidate[] SelectPoolCandidates(
        ObjectPlacementRequest request,
        IReadOnlyList<PlacementCandidate> candidates)
    {
        if (request.PoolId is not null)
        {
            return candidates.ToArray();
        }

        var eligiblePools = candidates
            .GroupBy(candidate => candidate.PoolId, StringComparer.Ordinal)
            .Where(group => group.Count() >= request.ReplicaCount)
            .Where(group => request.MinimumDistinctFaultDomains == 0
                || group.Select(candidate => candidate.FaultDomain).Distinct(StringComparer.Ordinal).Count() >= request.MinimumDistinctFaultDomains)
            .OrderBy(group => PoolScore(request, group.Key))
            .ThenBy(group => group.Key, StringComparer.Ordinal)
            .Select(group => group.ToArray())
            .ToArray();
        return eligiblePools.Length == 0 ? [] : eligiblePools[0];
    }

    private ulong Score(ObjectPlacementRequest request, PlacementCandidate candidate)
    {
        return HashPipeSeparated(
            placementSeed,
            request.BucketName,
            request.ObjectKey,
            request.VersionId ?? "",
            request.PoolId ?? "",
            candidate.FaultDomain,
            candidate.NodeId,
            candidate.DiskId);
    }

    private ulong PoolScore(ObjectPlacementRequest request, string poolId)
    {
        return HashPipeSeparated(
            placementSeed,
            request.BucketName,
            request.ObjectKey,
            request.VersionId ?? "",
            poolId,
            "pool");
    }

    private static ulong HashPipeSeparated(params ReadOnlySpan<string> parts)
    {
        var maxBytes = Math.Max(0, parts.Length - 1);
        foreach (var part in parts)
        {
            maxBytes += Encoding.UTF8.GetMaxByteCount(part.Length);
        }

        byte[]? rented = maxBytes > 512 ? System.Buffers.ArrayPool<byte>.Shared.Rent(maxBytes) : null;
        try
        {
            Span<byte> buffer = rented is not null ? rented.AsSpan(0, maxBytes) : stackalloc byte[maxBytes];
            var offset = 0;
            for (var i = 0; i < parts.Length; i++)
            {
                if (i > 0)
                {
                    buffer[offset++] = (byte)'|';
                }

                offset += Encoding.UTF8.GetBytes(parts[i], buffer[offset..]);
            }

            Span<byte> hash = stackalloc byte[32];
            SHA256.HashData(buffer[..offset], hash);
            return BinaryPrimitives.ReadUInt64BigEndian(hash[..8]);
        }
        finally
        {
            if (rented is not null)
            {
                System.Buffers.ArrayPool<byte>.Shared.Return(rented);
            }
        }
    }

    private sealed record PlacementCandidate(
        string NodeId,
        string FaultDomain,
        string DiskId,
        string PoolId,
        string MountPath,
        long AvailableBytes);
}
