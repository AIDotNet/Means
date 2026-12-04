namespace Means.Infrastructure.XlFs;

internal sealed record XlDisk(
    string DiskId,
    string RootPath,
    int SetIndex,
    bool Online,
    long TotalBytes,
    long AvailableBytes,
    string CapacityGroupId);

/// <summary>
/// C# 15 closed hierarchy representing an object's or part's physical storage layout.
/// Replaces string-based algorithm checks with exhaustive pattern matching.
/// </summary>
internal closed record class XlStorageLayout
{
    public const string FullCopyAlgorithm = "full-copy-v1";
    public const string ReedSolomonAlgorithm = "reed-solomon-v1";

    public static XlStorageLayout From(XlErasureInfo? erasure)
    {
        if (erasure is not null
            && string.Equals(erasure.Algorithm, ReedSolomonAlgorithm, StringComparison.Ordinal))
        {
            return new ReedSolomonLayout(
                erasure.DataShards,
                erasure.ParityShards,
                erasure.BlockSizeBytes,
                erasure.WriteQuorum,
                erasure.ReadQuorum);
        }

        return new FullCopyLayout(
            erasure?.WriteQuorum ?? 1,
            erasure?.ReadQuorum ?? 1);
    }

    public static XlStorageLayout From(XlObjectManifest manifest) => From(manifest.Erasure);
}

internal sealed record class FullCopyLayout(int WriteQuorum, int ReadQuorum) : XlStorageLayout;

internal sealed record class ReedSolomonLayout(
    int DataShards,
    int ParityShards,
    int BlockSizeBytes,
    int WriteQuorum,
    int ReadQuorum) : XlStorageLayout
{
    public int TotalShards => DataShards + ParityShards;
}
