using System.Buffers;
using System.Security.Cryptography;
using System.Text;
using Means.Core;

namespace Means.Infrastructure.XlFs;

/// <summary>
/// C# 15 closed hierarchy distinguishing object data shards from xl.meta manifests in cluster transport operations.
/// </summary>
internal closed record class ClusterFileKind
{
    public static readonly ShardClusterFile Shard = new();
    public static readonly ManifestClusterFile Manifest = new();

    public string DisplayName => this switch
    {
        ShardClusterFile => "Shard",
        ManifestClusterFile => "Manifest"
    };

    public string LowerName => this switch
    {
        ShardClusterFile => "shard",
        ManifestClusterFile => "manifest"
    };

    public string TempSubdirectory => this switch
    {
        ShardClusterFile => "remote-shards",
        ManifestClusterFile => "remote-manifests"
    };
}

internal sealed record class ShardClusterFile : ClusterFileKind;

internal sealed record class ManifestClusterFile : ClusterFileKind;

public sealed partial class XlFsStore
{
    public Task<ClusterShardWriteResult> WriteShardAsync(
        string diskId,
        string relativePath,
        Stream content,
        long? expectedLength,
        string? expectedChecksumSha256,
        long maxBytes,
        CancellationToken cancellationToken)
    {
        return WriteClusterFileAsync(
            ClusterFileKind.Shard,
            diskId,
            relativePath,
            content,
            expectedLength,
            expectedChecksumSha256,
            maxBytes,
            cancellationToken);
    }

    public Task<ClusterShardReadResult> OpenShardAsync(
        string diskId,
        string relativePath,
        CancellationToken cancellationToken)
    {
        return OpenClusterFileAsync(ClusterFileKind.Shard, diskId, relativePath, cancellationToken);
    }

    public Task<ClusterShardStatResult> StatShardAsync(
        string diskId,
        string relativePath,
        CancellationToken cancellationToken)
    {
        return StatClusterFileAsync(ClusterFileKind.Shard, diskId, relativePath, cancellationToken);
    }

    public Task<bool> DeleteShardAsync(
        string diskId,
        string relativePath,
        CancellationToken cancellationToken)
    {
        return DeleteClusterFileAsync(ClusterFileKind.Shard, diskId, relativePath, cancellationToken);
    }

    public Task<ClusterShardWriteResult> WriteManifestAsync(
        string diskId,
        string relativePath,
        Stream content,
        long? expectedLength,
        string? expectedChecksumSha256,
        long maxBytes,
        CancellationToken cancellationToken)
    {
        return WriteClusterFileAsync(
            ClusterFileKind.Manifest,
            diskId,
            relativePath,
            content,
            expectedLength,
            expectedChecksumSha256,
            maxBytes,
            cancellationToken);
    }

    public Task<ClusterShardReadResult> OpenManifestAsync(
        string diskId,
        string relativePath,
        CancellationToken cancellationToken)
    {
        return OpenClusterFileAsync(ClusterFileKind.Manifest, diskId, relativePath, cancellationToken);
    }

    public Task<ClusterShardStatResult> StatManifestAsync(
        string diskId,
        string relativePath,
        CancellationToken cancellationToken)
    {
        return StatClusterFileAsync(ClusterFileKind.Manifest, diskId, relativePath, cancellationToken);
    }

    public Task<bool> DeleteManifestAsync(
        string diskId,
        string relativePath,
        CancellationToken cancellationToken)
    {
        return DeleteClusterFileAsync(ClusterFileKind.Manifest, diskId, relativePath, cancellationToken);
    }

    private async Task<ClusterShardWriteResult> WriteClusterFileAsync(
        ClusterFileKind kind,
        string diskId,
        string relativePath,
        Stream content,
        long? expectedLength,
        string? expectedChecksumSha256,
        long maxBytes,
        CancellationToken cancellationToken)
    {
        await EnsureInitializedAsync(cancellationToken);
        if (expectedLength is < 0)
        {
            throw new MeansException(MeansErrorCodes.InvalidArgument, $"Invalid {kind.LowerName} length.", 400);
        }

        if (expectedLength is not null && expectedLength > maxBytes)
        {
            throw new MeansException(MeansErrorCodes.EntityTooLarge, $"{kind.DisplayName} exceeds the configured transfer limit.", 413);
        }

        var (disk, targetPath, normalizedRelativePath) = ResolveClusterFileTarget(kind, diskId, relativePath);
        var tempPath = Path.Combine(disk.RootPath, ".means.sys", "tmp", kind.TempSubdirectory, Guid.NewGuid().ToString("N") + ".tmp");
        Directory.CreateDirectory(Path.GetDirectoryName(tempPath)!);
        Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
        try
        {
            var (length, checksum) = await WriteClusterTempFileAsync(
                kind,
                content,
                tempPath,
                maxBytes,
                cancellationToken);
            if (expectedLength is not null && length != expectedLength)
            {
                throw new MeansException(MeansErrorCodes.InvalidArgument, $"{kind.DisplayName} length mismatch.", 400);
            }

            if (!string.IsNullOrWhiteSpace(expectedChecksumSha256)
                && !string.Equals(checksum, expectedChecksumSha256.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                throw new MeansException(MeansErrorCodes.InvalidArgument, $"{kind.DisplayName} checksum mismatch.", 400);
            }

            File.Move(tempPath, targetPath, overwrite: true);
            await Db.PutBatchRawAsync(
                [new LogDbPut(Keys.RemoteClusterFile(disk.DiskId, normalizedRelativePath), Encoding.UTF8.GetBytes(NormalizeStoragePath(targetPath)))],
                cancellationToken);
            return new ClusterShardWriteResult(disk.DiskId, normalizedRelativePath, length, checksum);
        }
        finally
        {
            DeleteFileQuietly(tempPath);
        }
    }

    private async Task<ClusterShardReadResult> OpenClusterFileAsync(
        ClusterFileKind kind,
        string diskId,
        string relativePath,
        CancellationToken cancellationToken)
    {
        await EnsureInitializedAsync(cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        var (disk, targetPath, normalizedRelativePath) = ResolveClusterFileTarget(kind, diskId, relativePath);
        if (!File.Exists(targetPath))
        {
            throw new MeansException(MeansErrorCodes.NoSuchKey, $"{kind.DisplayName} does not exist.", 404);
        }

        var file = new FileInfo(targetPath);
        return new ClusterShardReadResult(
            disk.DiskId,
            normalizedRelativePath,
            file.Length,
            new FileStream(targetPath, FileMode.Open, FileAccess.Read, FileShare.Read, XlStreamBufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan),
            targetPath);
    }

    private async Task<ClusterShardStatResult> StatClusterFileAsync(
        ClusterFileKind kind,
        string diskId,
        string relativePath,
        CancellationToken cancellationToken)
    {
        await EnsureInitializedAsync(cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        var (disk, targetPath, normalizedRelativePath) = ResolveClusterFileTarget(kind, diskId, relativePath);
        if (!File.Exists(targetPath))
        {
            throw new MeansException(MeansErrorCodes.NoSuchKey, $"{kind.DisplayName} does not exist.", 404);
        }

        var file = new FileInfo(targetPath);
        return new ClusterShardStatResult(
            disk.DiskId,
            normalizedRelativePath,
            file.Length,
            await ComputeFileSha256Async(targetPath, cancellationToken));
    }

    private async Task<bool> DeleteClusterFileAsync(
        ClusterFileKind kind,
        string diskId,
        string relativePath,
        CancellationToken cancellationToken)
    {
        await EnsureInitializedAsync(cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        var (disk, targetPath, normalizedRelativePath) = ResolveClusterFileTarget(kind, diskId, relativePath);
        var existed = File.Exists(targetPath);
        if (existed)
        {
            File.Delete(targetPath);
        }

        await Db.PutBatchRawAsync(
            [new LogDbDelete(Keys.RemoteClusterFile(disk.DiskId, normalizedRelativePath))],
            cancellationToken);
        return existed;
    }

    private async Task<(long Length, string ChecksumSha256)> WriteClusterTempFileAsync(
        ClusterFileKind kind,
        Stream content,
        string tempPath,
        long maxBytes,
        CancellationToken cancellationToken)
    {
        using var sha256 = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = ArrayPool<byte>.Shared.Rent(XlStreamBufferSize);
        long length = 0;
        try
        {
            await using var output = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, XlStreamBufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan);
            int read;
            while ((read = await content.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken)) > 0)
            {
                length += read;
                if (length > maxBytes)
                {
                    throw new MeansException(MeansErrorCodes.EntityTooLarge, $"{kind.DisplayName} exceeds the configured transfer limit.", 413);
                }

                await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                sha256.AppendData(buffer.AsSpan(0, read));
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        return (length, Convert.ToHexString(sha256.GetHashAndReset()).ToLowerInvariant());
    }

    private (XlDisk Disk, string TargetPath, string NormalizedRelativePath) ResolveClusterFileTarget(
        ClusterFileKind kind,
        string diskId,
        string relativePath)
    {
        var normalizedRelativePath = NormalizeClusterRelativePath(kind, relativePath);
        if (string.IsNullOrWhiteSpace(diskId))
        {
            throw new MeansException(MeansErrorCodes.InvalidArgument, "Disk id is required.", 400);
        }

        var disk = _disks[diskId.Trim()]
            ?? throw new MeansException(MeansErrorCodes.InvalidArgument, "Disk is not registered on this node.", 404);
        var targetPath = Path.GetFullPath(Path.Combine(disk.RootPath, normalizedRelativePath));
        var diskRoot = Path.GetFullPath(disk.RootPath);
        if (!targetPath.StartsWith(diskRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
        {
            throw new MeansException(MeansErrorCodes.InvalidArgument, $"{kind.DisplayName} path escapes the disk root.", 400);
        }

        return (disk, targetPath, normalizedRelativePath);
    }

    private static string NormalizeClusterRelativePath(ClusterFileKind kind, string relativePath)
    {
        var normalized = (relativePath ?? string.Empty).Trim()
            .Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar);
        var label = kind is ShardClusterFile ? "Shard" : "Cluster file";
        if (string.IsNullOrWhiteSpace(normalized) || Path.IsPathRooted(normalized))
        {
            throw new MeansException(MeansErrorCodes.InvalidArgument, $"{label} path must be relative.", 400);
        }

        if (normalized.Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries).Any(part => part == ".."))
        {
            throw new MeansException(MeansErrorCodes.InvalidArgument, $"{label} path cannot contain traversal segments.", 400);
        }

        var isObjectPath = normalized.StartsWith("objects" + Path.DirectorySeparatorChar, StringComparison.Ordinal);
        var isManifestFile = string.Equals(Path.GetFileName(normalized), "xl.meta", StringComparison.OrdinalIgnoreCase);

        switch (kind)
        {
            case ShardClusterFile:
                if (!isObjectPath || isManifestFile)
                {
                    throw new MeansException(MeansErrorCodes.InvalidArgument, "Shard path must target an object data file.", 400);
                }

                break;
            case ManifestClusterFile:
                if (!isObjectPath || !isManifestFile)
                {
                    throw new MeansException(MeansErrorCodes.InvalidArgument, "Manifest path must target an object xl.meta file.", 400);
                }

                break;
        }

        return normalized;
    }
}
