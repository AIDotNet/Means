namespace Means.Core;

public interface IObjectPlacementPlanner
{
    public static void ValidateRequest(ObjectPlacementRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.BucketName) || string.IsNullOrWhiteSpace(request.ObjectKey))
        {
            throw new MeansException(MeansErrorCodes.InvalidArgument, "Bucket and object key are required.", 400);
        }

        if (request.ReplicaCount is < 1 or > 16)
        {
            throw new MeansException(MeansErrorCodes.InvalidArgument, "Replica count must be between 1 and 16.", 400);
        }

        if (request.ContentLength < 0)
        {
            throw new MeansException(MeansErrorCodes.InvalidArgument, "Content length cannot be negative.", 400);
        }

        if (request.MinimumAvailableBytesAfterWrite < 0)
        {
            throw new MeansException(MeansErrorCodes.InvalidArgument, "Minimum available bytes after write cannot be negative.", 400);
        }

        if (request.MinimumAvailableRatioAfterWrite is < 0 or > 1)
        {
            throw new MeansException(MeansErrorCodes.InvalidArgument, "Minimum available ratio after write must be between 0 and 1.", 400);
        }

        if (request.MinimumDistinctFaultDomains < 0 || request.MinimumDistinctFaultDomains > request.ReplicaCount)
        {
            throw new MeansException(MeansErrorCodes.InvalidArgument, "Minimum distinct fault domains must be between 0 and replica count.", 400);
        }
    }

    public static bool HasWriteCapacity(StorageDiskInfo disk, ObjectPlacementRequest request)
    {
        var remainingBytes = disk.AvailableBytes - request.ContentLength;
        if (remainingBytes < 0)
        {
            return false;
        }

        var minimumBytes = Math.Max(
            request.MinimumAvailableBytesAfterWrite,
            (long)Math.Ceiling(Math.Max(0, disk.TotalBytes) * request.MinimumAvailableRatioAfterWrite));
        return remainingBytes >= minimumBytes;
    }

    public static string NormalizeFaultDomain(string? faultDomain, string nodeId) =>
        string.IsNullOrWhiteSpace(faultDomain) ? nodeId : faultDomain.Trim();

    ObjectPlacementPlan PlanPlacement(ObjectPlacementRequest request, ClusterTopology topology);
}
