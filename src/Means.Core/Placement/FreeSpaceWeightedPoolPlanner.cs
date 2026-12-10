namespace Means.Core;

/// <summary>
/// Multi-pool placement planner modeled after MinIO's proportionate free-space pool placement.
/// Selects an eligible Active pool weighted by its effective free space (respecting per-pool
/// replica/EC overhead and watermarks), then delegates intra-pool disk placement to
/// DeterministicObjectPlacementPlanner.
/// </summary>
public sealed class FreeSpaceWeightedPoolPlanner : IObjectPlacementPlanner
{
    private readonly DeterministicObjectPlacementPlanner _innerPlanner;
    private readonly Func<double> _randomUnitSampler;

    public FreeSpaceWeightedPoolPlanner(
        string placementSeed = "means-v1",
        Func<double>? randomUnitSampler = null)
    {
        _innerPlanner = new DeterministicObjectPlacementPlanner(placementSeed);
        _randomUnitSampler = randomUnitSampler ?? (() => Random.Shared.NextDouble());
    }

    public ObjectPlacementPlan PlanPlacement(ObjectPlacementRequest request, ClusterTopology topology)
    {
        IObjectPlacementPlanner.ValidateRequest(request);
        if (!string.IsNullOrWhiteSpace(request.PoolId))
        {
            return _innerPlanner.PlanPlacement(request, topology);
        }

        var selectedPoolId = SelectTargetPool(
            topology,
            request.ContentLength,
            request.MinimumAvailableBytesAfterWrite,
            request.MinimumAvailableRatioAfterWrite,
            request.MinimumDistinctFaultDomains,
            requiredReplicasOverride: request.ReplicaCount,
            preferredPoolId: null,
            excludedPoolIds: null);
        if (selectedPoolId is null)
        {
            throw new MeansException(
                MeansErrorCodes.InvalidArgument,
                $"Insufficient online capacity for {request.ReplicaCount} replicas across active pools.",
                503);
        }

        return _innerPlanner.PlanPlacement(request with { PoolId = selectedPoolId }, topology);
    }

    public string? SelectTargetPool(
        ClusterTopology topology,
        long contentLength,
        long minimumAvailableBytesAfterWrite,
        double minimumAvailableRatioAfterWrite,
        int minimumDistinctFaultDomains = 0,
        int? requiredReplicasOverride = null,
        string? preferredPoolId = null,
        IReadOnlySet<string>? excludedPoolIds = null)
    {
        var eligible = EvaluateEligiblePools(
            topology,
            contentLength,
            minimumAvailableBytesAfterWrite,
            minimumAvailableRatioAfterWrite,
            minimumDistinctFaultDomains,
            requiredReplicasOverride,
            excludedPoolIds);
        if (eligible.Count == 0)
        {
            return null;
        }

        if (!string.IsNullOrWhiteSpace(preferredPoolId))
        {
            var preferred = eligible.FirstOrDefault(item =>
                string.Equals(item.PoolId, preferredPoolId.Trim(), StringComparison.Ordinal));
            if (preferred is not null)
            {
                return preferred.PoolId;
            }
        }

        if (eligible.Count == 1)
        {
            return eligible[0].PoolId;
        }

        var totalWeight = eligible.Sum(item => item.EffectiveAvailableBytes);
        if (totalWeight <= 0)
        {
            return eligible[0].PoolId;
        }

        var sample = Math.Clamp(_randomUnitSampler(), 0.0, 0.999999999) * totalWeight;
        double cumulative = 0;
        foreach (var candidate in eligible)
        {
            cumulative += candidate.EffectiveAvailableBytes;
            if (sample < cumulative)
            {
                return candidate.PoolId;
            }
        }

        return eligible[^1].PoolId;
    }

    public IReadOnlyList<WeightedPoolCandidate> EvaluateEligiblePools(
        ClusterTopology topology,
        long contentLength,
        long minimumAvailableBytesAfterWrite,
        double minimumAvailableRatioAfterWrite,
        int minimumDistinctFaultDomains = 0,
        int? requiredReplicasOverride = null,
        IReadOnlySet<string>? excludedPoolIds = null)
    {
        var poolsById = topology.Pools.ToDictionary(pool => pool.PoolId, StringComparer.Ordinal);
        var disksByPool = topology.Nodes
            .Where(node => string.Equals(node.Status, ClusterNodeStatuses.Online, StringComparison.Ordinal))
            .SelectMany(node => node.Disks
                .Where(disk => string.Equals(disk.Status, StorageDiskStatuses.Online, StringComparison.Ordinal))
                .Select(disk => (
                    Node: node,
                    FaultDomain: IObjectPlacementPlanner.NormalizeFaultDomain(node.FaultDomain, node.NodeId),
                    Disk: disk)))
            .GroupBy(item => item.Disk.PoolId, StringComparer.Ordinal);

        List<WeightedPoolCandidate> eligible = [];
        foreach (var group in disksByPool)
        {
            var poolId = group.Key;
            if (excludedPoolIds is not null && excludedPoolIds.Contains(poolId))
            {
                continue;
            }

            poolsById.TryGetValue(poolId, out var poolInfo);
            var poolState = poolInfo?.State ?? StoragePoolStates.Active;
            if (!string.Equals(poolState, StoragePoolStates.Active, StringComparison.Ordinal))
            {
                continue;
            }

            var policy = poolInfo?.StoragePolicy;
            var requiredShards = requiredReplicasOverride ?? (policy?.RequiredShards ?? 1);
            var perShardBytes = ComputePerShardBytes(contentLength, policy);
            var probeRequest = new ObjectPlacementRequest(
                "probe",
                "probe",
                null,
                requiredShards,
                perShardBytes,
                poolId,
                minimumAvailableBytesAfterWrite,
                minimumAvailableRatioAfterWrite,
                minimumDistinctFaultDomains);

            var writableDisks = group
                .Where(item => IObjectPlacementPlanner.HasWriteCapacity(item.Disk, probeRequest))
                .ToArray();
            if (writableDisks.Length < requiredShards)
            {
                continue;
            }

            if (minimumDistinctFaultDomains > 0)
            {
                var distinctFaultDomains = writableDisks
                    .Select(item => item.FaultDomain)
                    .Distinct(StringComparer.Ordinal)
                    .Count();
                if (distinctFaultDomains < minimumDistinctFaultDomains)
                {
                    continue;
                }
            }

            var distinctAvailableBytes = writableDisks
                .GroupBy(item => (
                    item.Disk.NodeId,
                    CapacityGroupId: string.IsNullOrWhiteSpace(item.Disk.CapacityGroupId) ? item.Disk.DiskId : item.Disk.CapacityGroupId))
                .Sum(capGroup => capGroup.Min(item => Math.Max(0L, item.Disk.AvailableBytes)));
            var effectiveAvailable = Math.Max(1.0, distinctAvailableBytes * (policy?.EffectiveCapacityRatio ?? 1.0));
            eligible.Add(new WeightedPoolCandidate(poolId, distinctAvailableBytes, effectiveAvailable));
        }

        return eligible.OrderBy(item => item.PoolId, StringComparer.Ordinal).ToArray();
    }

    private static long ComputePerShardBytes(long contentLength, PoolStoragePolicy? policy)
    {
        var safeLength = Math.Max(0, contentLength);
        if (policy is not null
            && string.Equals(policy.Mode, PoolStorageModes.ErasureCoding, StringComparison.OrdinalIgnoreCase)
            && policy.ErasureDataShards > 1
            && policy.ErasureParityShards > 0)
        {
            return (safeLength + policy.ErasureDataShards - 1) / policy.ErasureDataShards;
        }

        return safeLength;
    }
}

public sealed record WeightedPoolCandidate(
    string PoolId,
    long RawAvailableBytes,
    double EffectiveAvailableBytes);
