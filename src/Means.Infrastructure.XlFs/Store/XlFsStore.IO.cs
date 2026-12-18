using System.Buffers;
using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Means.Core;

namespace Means.Infrastructure.XlFs;

public sealed partial class XlFsStore
{
    private const int XlStreamBufferSize = 1024 * 1024;
    private const int InMemoryObjectThresholdBytes = 2 * 1024 * 1024;
    private static readonly byte[] GfExp = CreateGfTables().Exp;
    private static readonly byte[] GfLog = CreateGfTables().Log;
    private static readonly byte[] GfMulFlatTable = CreateGfMulFlatTable();
    private static readonly Vector128<byte>[] GfMulLowTables = CreateGfNibbleTables(high: false);
    private static readonly Vector128<byte>[] GfMulHighTables = CreateGfNibbleTables(high: true);

    private static int AdaptiveBufferSize(long length)
    {
        return length <= 0 ? 4096 : (int)Math.Clamp(length, 4096, XlStreamBufferSize);
    }

    private async Task<XlErasureWriteResult?> TryWriteErasureCodedShardsFromMemoryAsync(
        string bucketName,
        string objectId,
        ReadOnlyMemory<byte> payload,
        CancellationToken cancellationToken)
    {
        var dataShards = Math.Max(1, _options.ErasureDataShards);
        var parityShards = Math.Max(0, _options.ErasureParityShards);
        var totalShards = dataShards + parityShards;
        if (dataShards <= 1 || parityShards <= 0)
        {
            return null;
        }

        var contentLength = payload.Length;
        var shardLength = (int)CalculateErasureShardLength(contentLength, dataShards);
        var targets = await TryPlanErasureShardTargetsAsync(
                bucketName,
                objectId,
                totalShards,
                shardLength,
                cancellationToken)
            ?? PlanLocalErasureShardTargets(bucketName, objectId, totalShards);
        if (targets.Count < totalShards)
        {
            return null;
        }

        var shardBuffers = new byte[totalShards][];
        var prepared = new PreparedShard?[totalShards];
        try
        {
            var sourceSpan = payload.Span;
            var sourceOffset = 0;
            for (var dataIndex = 0; dataIndex < dataShards; dataIndex++)
            {
                if (shardLength == 0)
                {
                    shardBuffers[dataIndex] = [];
                    continue;
                }

                var buf = ArrayPool<byte>.Shared.Rent(shardLength);
                shardBuffers[dataIndex] = buf;
                var remaining = contentLength - sourceOffset;
                var toCopy = Math.Min(shardLength, Math.Max(0, remaining));
                if (toCopy > 0)
                {
                    sourceSpan.Slice(sourceOffset, toCopy).CopyTo(buf.AsSpan(0, toCopy));
                    sourceOffset += toCopy;
                }

                if (toCopy < shardLength)
                {
                    buf.AsSpan(toCopy, shardLength - toCopy).Clear();
                }
            }

            for (var parityIndex = 0; parityIndex < parityShards; parityIndex++)
            {
                var shardIdx = dataShards + parityIndex;
                if (shardLength == 0)
                {
                    shardBuffers[shardIdx] = [];
                    continue;
                }

                var parityBuf = ArrayPool<byte>.Shared.Rent(shardLength);
                shardBuffers[shardIdx] = parityBuf;
                parityBuf.AsSpan(0, shardLength).Clear();
                for (var dataIndex = 0; dataIndex < dataShards; dataIndex++)
                {
                    XorMultiply(
                        parityBuf.AsSpan(0, shardLength),
                        shardBuffers[dataIndex].AsSpan(0, shardLength),
                        ParityCoefficient(parityIndex, dataIndex));
                }
            }

            var writeIndices = Enumerable.Range(0, totalShards);
            await Parallel.ForEachAsync(
                writeIndices,
                new ParallelOptions
                {
                    CancellationToken = cancellationToken,
                    MaxDegreeOfParallelism = ShardTransferMaxConcurrency
                },
                async (shardIndex, token) =>
                {
                    var target = targets[shardIndex];
                    var relative = ObjectShardRelativePath(bucketName, objectId, shardIndex);
                    var data = shardBuffers[shardIndex].AsMemory(0, shardLength);
                    var checksum = ComputeSha256Hex(data.Span);
                    var manifest = new XlShardManifest(target.DiskId, shardIndex, relative, shardLength, checksum);
                    switch (target)
                    {
                        case LocalShardTarget local:
                        {
                            var localPath = Path.Combine(local.Disk.RootPath, relative);
                            try
                            {
                                Directory.CreateDirectory(Path.GetDirectoryName(localPath)!);
                                await WriteAllBytesCreateNewAsync(localPath, data, token);
                                prepared[shardIndex] = new PreparedShard(target, manifest, localPath);
                            }
                            catch
                            {
                                DeleteFileQuietly(localPath);
                                throw;
                            }

                            break;
                        }
                        case RemoteShardTarget remote:
                        {
                            var ps = new PreparedShard(target, manifest, string.Empty);
                            try
                            {
                                using var stream = new MemoryStream(shardBuffers[shardIndex], 0, shardLength, writable: false);
                                await _shardTransport.WriteShardAsync(
                                    remote.Node,
                                    remote.DiskId,
                                    relative,
                                    stream,
                                    shardLength,
                                    checksum,
                                    token);
                                ps.RemoteUploaded = true;
                            }
                            catch when (!token.IsCancellationRequested)
                            {
                            }

                            prepared[shardIndex] = ps;
                            break;
                        }
                        case null:
                            throw new InvalidOperationException("ShardWriteTarget has no value.");
                    }
                });

            var preparedList = prepared.Where(static s => s is not null).Cast<PreparedShard>().ToList();
            var committedShards = preparedList.Where(IsPreparedShardCommitted).ToArray();
            if (committedShards.Length < ErasureWriteQuorum(dataShards, parityShards)
                || !CanRecoverErasureData(dataShards, committedShards.Select(shard => shard.Manifest.SetIndex)))
            {
                await DeletePreparedShardsQuietlyAsync(preparedList, cancellationToken);
                throw new MeansException(MeansErrorCodes.SlowDown, "Insufficient EC shard write quorum.", 503);
            }

            var created = preparedList
                .Select(shard => shard.Manifest)
                .OrderBy(shard => shard.SetIndex)
                .ToArray();

            return new XlErasureWriteResult(
                new XlErasureInfo(
                    XlStorageLayout.ReedSolomonAlgorithm,
                    dataShards,
                    parityShards,
                    ErasureCellSizeBytes,
                    ErasureWriteQuorum(dataShards, parityShards),
                    dataShards),
                created,
                preparedList.Count(shard => !IsPreparedShardCommitted(shard)));
        }
        catch
        {
            var toDelete = prepared.Where(static s => s is not null).Cast<PreparedShard>().ToList();
            if (toDelete.Count > 0)
            {
                await DeletePreparedShardsQuietlyAsync(toDelete, CancellationToken.None);
            }

            throw;
        }
        finally
        {
            for (var i = 0; i < shardBuffers.Length; i++)
            {
                if (shardBuffers[i] is { Length: > 0 } rented)
                {
                    ArrayPool<byte>.Shared.Return(rented);
                }
            }
        }
    }

    private async Task<IReadOnlyList<XlShardManifest>> WriteFullCopyShardsFromMemoryAsync(
        string bucketName,
        string objectKey,
        string? versionId,
        ReadOnlyMemory<byte> payload,
        Func<int, string> relativePathFactory,
        string checksum,
        string quorumErrorMessage,
        CancellationToken cancellationToken)
    {
        var length = payload.Length;
        var targets = await TryPlanFullCopyTargetsAsync(
                bucketName,
                objectKey,
                versionId,
                length,
                cancellationToken)
            ?? PlanLocalFullCopyTargets();
        if (targets.Count < WriteQuorum)
        {
            throw new MeansException(MeansErrorCodes.SlowDown, quorumErrorMessage, 503);
        }

        var shards = new ConcurrentBag<XlShardManifest>();
        await Parallel.ForEachAsync(
            targets,
            new ParallelOptions
            {
                CancellationToken = cancellationToken,
                MaxDegreeOfParallelism = ShardTransferMaxConcurrency
            },
            async (target, token) =>
            {
                var relative = relativePathFactory(target.SetIndex);
                var shard = new XlShardManifest(target.DiskId, target.SetIndex, relative, length, checksum);
                try
                {
                    switch (target)
                    {
                        case LocalFullCopyTarget local:
                        {
                            var path = Path.Combine(local.Disk.RootPath, relative);
                            try
                            {
                                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                                await WriteAllBytesCreateNewAsync(path, payload, token);
                            }
                            catch
                            {
                                DeleteFileQuietly(path);
                                throw;
                            }

                            break;
                        }
                        case RemoteFullCopyTarget remote:
                        {
                            if (MemoryMarshal.TryGetArray(payload, out var segment) && segment.Array is not null)
                            {
                                using var source = new MemoryStream(segment.Array, segment.Offset, segment.Count, writable: false);
                                await _shardTransport.WriteShardAsync(
                                    remote.Node,
                                    remote.DiskId,
                                    relative,
                                    source,
                                    length,
                                    checksum,
                                    token);
                            }
                            else
                            {
                                using var source = new MemoryStream(payload.ToArray(), writable: false);
                                await _shardTransport.WriteShardAsync(
                                    remote.Node,
                                    remote.DiskId,
                                    relative,
                                    source,
                                    length,
                                    checksum,
                                    token);
                            }

                            break;
                        }
                        case null:
                            throw new InvalidOperationException("FullCopyWriteTarget has no value.");
                    }

                    shards.Add(shard);
                }
                catch when (!token.IsCancellationRequested)
                {
                }
            });

        var committed = shards.OrderBy(shard => shard.SetIndex).ToArray();
        if (committed.Length >= WriteQuorum)
        {
            return committed;
        }

        await DeleteShardCopiesQuietlyAsync(committed, CancellationToken.None);
        throw new MeansException(MeansErrorCodes.SlowDown, quorumErrorMessage, 503);
    }

    private static string ComputeSha256Hex(ReadOnlySpan<byte> data)
    {
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(data, hash);
        return Convert.ToHexStringLower(hash);
    }

    private static async Task WriteAllBytesCreateNewAsync(string path, ReadOnlyMemory<byte> data, CancellationToken cancellationToken)
    {
        using var handle = File.OpenHandle(
            path,
            FileMode.CreateNew,
            FileAccess.Write,
            FileShare.None,
            FileOptions.Asynchronous | FileOptions.SequentialScan,
            preallocationSize: data.Length);
        if (data.Length > 0)
        {
            await RandomAccess.WriteAsync(handle, data, 0, cancellationToken);
        }
    }

    private static async Task<bool> ReadExactFromFileAsync(string path, Memory<byte> destination, CancellationToken cancellationToken)
    {
        if (destination.Length == 0)
        {
            return true;
        }

        using var handle = File.OpenHandle(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        long offset = 0;
        while (offset < destination.Length)
        {
            var read = await RandomAccess.ReadAsync(handle, destination[(int)offset..], offset, cancellationToken);
            if (read <= 0)
            {
                return false;
            }

            offset += read;
        }

        return true;
    }

    private async Task<XlErasureWriteResult?> TryWriteErasureCodedShardsAsync(
        string bucketName,
        string objectId,
        string sourcePath,
        long length,
        CancellationToken cancellationToken)
    {
        var dataShards = Math.Max(1, _options.ErasureDataShards);
        var parityShards = Math.Max(0, _options.ErasureParityShards);
        var totalShards = dataShards + parityShards;
        if (dataShards <= 1 || parityShards <= 0)
        {
            return null;
        }

        var shardLength = CalculateErasureShardLength(length, dataShards);
        var targets = await TryPlanErasureShardTargetsAsync(
                bucketName,
                objectId,
                totalShards,
                shardLength,
                cancellationToken)
            ?? PlanLocalErasureShardTargets(bucketName, objectId, totalShards);
        if (targets.Count < totalShards)
        {
            return null;
        }

        List<PreparedShard> prepared = [with(capacity: totalShards)];
        try
        {
            await WriteErasureDataShardsAsync(
                bucketName,
                objectId,
                sourcePath,
                targets.Take(dataShards).ToArray(),
                length,
                shardLength,
                prepared,
                cancellationToken);

            await WriteErasureParityShardsAsync(
                bucketName,
                objectId,
                targets.Skip(dataShards).ToArray(),
                prepared.Take(dataShards).ToArray(),
                shardLength,
                prepared,
                cancellationToken);

            await UploadRemotePreparedShardsAsync(prepared, cancellationToken);
            var committedShards = prepared.Where(IsPreparedShardCommitted).ToArray();
            if (committedShards.Length < ErasureWriteQuorum(dataShards, parityShards)
                || !CanRecoverErasureData(dataShards, committedShards.Select(shard => shard.Manifest.SetIndex)))
            {
                await DeletePreparedShardsQuietlyAsync(prepared, cancellationToken);
                throw new MeansException(MeansErrorCodes.SlowDown, "Insufficient EC shard write quorum.", 503);
            }
        }
        catch
        {
            await DeletePreparedShardsQuietlyAsync(prepared, cancellationToken);
            throw;
        }
        finally
        {
            DeleteRemoteStagingFilesQuietly(prepared);
        }

        var created = prepared
            .Select(shard => shard.Manifest)
            .OrderBy(shard => shard.SetIndex)
            .ToArray();

        return new XlErasureWriteResult(
            new XlErasureInfo(
                XlStorageLayout.ReedSolomonAlgorithm,
                dataShards,
                parityShards,
                ErasureCellSizeBytes,
                ErasureWriteQuorum(dataShards, parityShards),
                dataShards),
            created,
            prepared.Count(shard => !IsPreparedShardCommitted(shard)));
    }

    private async Task WriteErasureDataShardsAsync(
        string bucketName,
        string objectId,
        string sourcePath,
        IReadOnlyList<ShardWriteTarget> targets,
        long contentLength,
        long shardLength,
        List<PreparedShard> prepared,
        CancellationToken cancellationToken)
    {
        var bufferSize = ErasureBufferSize;
        var buffer = ArrayPool<byte>.Shared.Rent(bufferSize);
        var zeroBuffer = ArrayPool<byte>.Shared.Rent(bufferSize);
        Array.Clear(zeroBuffer, 0, zeroBuffer.Length);
        await using var source = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan);
        var totalRead = 0L;
        try
        {
            for (var shardIndex = 0; shardIndex < targets.Count; shardIndex++)
            {
                var target = targets[shardIndex];
                var relative = ObjectShardRelativePath(bucketName, objectId, shardIndex);
                var localPath = target switch
                {
                    LocalShardTarget local => Path.Combine(local.Disk.RootPath, relative),
                    RemoteShardTarget => RemoteShardStagingPath(objectId, shardIndex),
                    null => throw new InvalidOperationException("ShardWriteTarget has no value.")
                };
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(localPath)!);
                    using var sha256 = SHA256.Create();
                    await using var output = new FileStream(localPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, bufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan);
                    var remainingShardBytes = shardLength;
                    while (remainingShardBytes > 0)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var toProcess = (int)Math.Min(buffer.Length, remainingShardBytes);
                        var remainingSourceBytes = contentLength - totalRead;
                        var toRead = (int)Math.Min(toProcess, Math.Max(0, remainingSourceBytes));
                        var read = 0;
                        if (toRead > 0)
                        {
                            read = await source.ReadAsync(buffer.AsMemory(0, toRead), cancellationToken);
                            if (read <= 0)
                            {
                                throw new EndOfStreamException("Object source ended before EC data shards were complete.");
                            }

                            await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                            sha256.TransformBlock(buffer, 0, read, null, 0);
                            totalRead += read;
                        }

                        if (read < toProcess)
                        {
                            var padding = toProcess - read;
                            await output.WriteAsync(zeroBuffer.AsMemory(0, padding), cancellationToken);
                            sha256.TransformBlock(zeroBuffer, 0, padding, null, 0);
                        }

                        remainingShardBytes -= toProcess;
                    }

                    sha256.TransformFinalBlock([], 0, 0);
                    prepared.Add(new PreparedShard(
                        target,
                        new XlShardManifest(
                            target.DiskId,
                            shardIndex,
                            relative,
                            shardLength,
                            Convert.ToHexString(sha256.Hash ?? []).ToLowerInvariant()),
                        localPath));
                }
                catch
                {
                    DeleteFileQuietly(localPath);
                    throw;
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
            ArrayPool<byte>.Shared.Return(zeroBuffer);
        }
    }

    private async Task WriteErasureParityShardsAsync(
        string bucketName,
        string objectId,
        IReadOnlyList<ShardWriteTarget> targets,
        IReadOnlyList<PreparedShard> dataShards,
        long shardLength,
        List<PreparedShard> prepared,
        CancellationToken cancellationToken)
    {
        var bufferSize = ErasureBufferSize;
        var parityBuffers = targets.Select(_ => ArrayPool<byte>.Shared.Rent(bufferSize)).ToArray();
        var readBuffer = ArrayPool<byte>.Shared.Rent(bufferSize);
        List<FileStream> dataStreams = [with(capacity: dataShards.Count)];
        List<FileStream> parityStreams = [with(capacity: targets.Count)];
        List<SHA256> parityHashes = [with(capacity: targets.Count)];
        List<PreparedShard> parityPrepared = [with(capacity: targets.Count)];
        var completed = false;
        try
        {
            foreach (var shard in dataShards.OrderBy(shard => shard.Manifest.SetIndex))
            {
                dataStreams.Add(new FileStream(
                    shard.LocalPath,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.Read,
                    bufferSize,
                    FileOptions.Asynchronous | FileOptions.SequentialScan));
            }

            for (var parityIndex = 0; parityIndex < targets.Count; parityIndex++)
            {
                var target = targets[parityIndex];
                var shardIndex = dataShards.Count + parityIndex;
                var relative = ObjectShardRelativePath(bucketName, objectId, shardIndex);
                var localPath = target switch
                {
                    LocalShardTarget local => Path.Combine(local.Disk.RootPath, relative),
                    RemoteShardTarget => RemoteShardStagingPath(objectId, shardIndex),
                    null => throw new InvalidOperationException("ShardWriteTarget has no value.")
                };
                Directory.CreateDirectory(Path.GetDirectoryName(localPath)!);
                parityStreams.Add(new FileStream(localPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, bufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan));
                parityHashes.Add(SHA256.Create());
                parityPrepared.Add(new PreparedShard(
                    target,
                    new XlShardManifest(
                        target.DiskId,
                        shardIndex,
                        relative,
                        shardLength,
                        string.Empty),
                    localPath));
            }

            var remaining = shardLength;
            while (remaining > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var toProcess = (int)Math.Min(readBuffer.Length, remaining);
                foreach (var parityBuffer in parityBuffers)
                {
                    Array.Clear(parityBuffer, 0, toProcess);
                }

                for (var dataIndex = 0; dataIndex < dataStreams.Count; dataIndex++)
                {
                    await dataStreams[dataIndex].ReadExactlyAsync(readBuffer.AsMemory(0, toProcess), cancellationToken);
                    for (var parityIndex = 0; parityIndex < parityStreams.Count; parityIndex++)
                    {
                        XorMultiply(parityBuffers[parityIndex], readBuffer, ParityCoefficient(parityIndex, dataIndex), toProcess);
                    }
                }

                for (var parityIndex = 0; parityIndex < parityStreams.Count; parityIndex++)
                {
                    await parityStreams[parityIndex].WriteAsync(parityBuffers[parityIndex].AsMemory(0, toProcess), cancellationToken);
                    parityHashes[parityIndex].TransformBlock(parityBuffers[parityIndex], 0, toProcess, null, 0);
                }

                remaining -= toProcess;
            }

            for (var parityIndex = 0; parityIndex < targets.Count; parityIndex++)
            {
                parityHashes[parityIndex].TransformFinalBlock([], 0, 0);
                var shardIndex = dataShards.Count + parityIndex;
                parityPrepared[parityIndex].Manifest = parityPrepared[parityIndex].Manifest with
                {
                    ChecksumSha256 = Convert.ToHexString(parityHashes[parityIndex].Hash ?? []).ToLowerInvariant()
                };
            }

            prepared.AddRange(parityPrepared);
            completed = true;
        }
        finally
        {
            foreach (var stream in dataStreams)
            {
                await stream.DisposeAsync();
            }

            foreach (var stream in parityStreams)
            {
                await stream.DisposeAsync();
            }

            foreach (var hash in parityHashes)
            {
                hash.Dispose();
            }

            foreach (var parityBuffer in parityBuffers)
            {
                ArrayPool<byte>.Shared.Return(parityBuffer);
            }

            ArrayPool<byte>.Shared.Return(readBuffer);

            if (!completed)
            {
                foreach (var shard in parityPrepared)
                {
                    DeleteFileQuietly(shard.LocalPath);
                }
            }
        }
    }

    private async Task<IReadOnlyList<ShardWriteTarget>?> TryPlanErasureShardTargetsAsync(
        string bucketName,
        string objectId,
        int totalShards,
        long shardLength,
        CancellationToken cancellationToken)
    {
        try
        {
            var topology = ScopeTopologyToLocalPool(await GetClusterTopologyAsync(
                DateTimeOffset.UtcNow.Subtract(TimeSpan.FromSeconds(60)),
                cancellationToken));
            var plan = _placementPlanner.PlanPlacement(
                CreatePlacementRequest(
                    bucketName,
                    objectId,
                    objectId,
                    totalShards,
                    shardLength),
                topology);
            var nodesById = topology.Nodes.ToDictionary(node => node.NodeId, StringComparer.Ordinal);
            HashSet<string> selectedDisks = [with(comparer: StringComparer.Ordinal)];
            List<ShardWriteTarget> targets = [with(capacity: totalShards)];
            foreach (var replica in plan.Replicas.OrderBy(replica => replica.ReplicaIndex))
            {
                if (!selectedDisks.Add(replica.DiskId))
                {
                    return null;
                }

                if (TryResolveLocalDiskForPlannedReplica(replica, out var localDisk) && localDisk is not null)
                {
                    if (!localDisk.Online)
                    {
                        return null;
                    }

                    targets.Add(new LocalShardTarget(replica.DiskId, localDisk));
                    continue;
                }

                if (!_shardTransport.Enabled
                    || !nodesById.TryGetValue(replica.NodeId, out var node)
                    || !string.Equals(node.Status, ClusterNodeStatuses.Online, StringComparison.Ordinal))
                {
                    return null;
                }

                var remoteDisk = node.Disks.FirstOrDefault(disk =>
                    string.Equals(disk.DiskId, replica.DiskId, StringComparison.Ordinal)
                    && string.Equals(disk.Status, StorageDiskStatuses.Online, StringComparison.Ordinal));
                if (remoteDisk is null)
                {
                    return null;
                }

                targets.Add(new RemoteShardTarget(replica.DiskId, node));
            }

            return targets.Count == totalShards ? targets : null;
        }
        catch (MeansException)
        {
            return null;
        }
    }

    private IReadOnlyList<ShardWriteTarget> PlanLocalErasureShardTargets(
        string bucketName,
        string objectId,
        int totalShards)
    {
        return _disks
            .Where(disk => disk.Online)
            .OrderBy(disk => ErasureDiskScore(bucketName, objectId, disk), StringComparer.Ordinal)
            .ThenBy(disk => disk.SetIndex)
            .Take(totalShards)
            .Select(disk => (ShardWriteTarget)new LocalShardTarget(disk.DiskId, disk))
            .ToArray();
    }

    private async Task UploadRemotePreparedShardsAsync(
        IReadOnlyList<PreparedShard> prepared,
        CancellationToken cancellationToken)
    {
        List<(PreparedShard Shard, RemoteShardTarget Remote)> remoteShards = [with(capacity: prepared.Count)];
        foreach (var shard in prepared)
        {
            if (shard.Target is RemoteShardTarget remote)
            {
                remoteShards.Add((shard, remote));
            }
        }

        await Parallel.ForEachAsync(
            remoteShards,
            new ParallelOptions
            {
                CancellationToken = cancellationToken,
                MaxDegreeOfParallelism = ShardTransferMaxConcurrency
            },
            async (item, token) =>
            {
                var (shard, remote) = item;
                try
                {
                    await using var content = new FileStream(
                        shard.LocalPath,
                        FileMode.Open,
                        FileAccess.Read,
                        FileShare.Read,
                        XlStreamBufferSize,
                        FileOptions.Asynchronous | FileOptions.SequentialScan);
                    await _shardTransport.WriteShardAsync(
                        remote.Node,
                        remote.DiskId,
                        shard.Manifest.RelativePath,
                        content,
                        shard.Manifest.Size,
                        shard.Manifest.ChecksumSha256,
                        token);
                    shard.RemoteUploaded = true;
                }
                catch when (!token.IsCancellationRequested)
                {
                }
            });
    }

    private async Task DeletePreparedShardsQuietlyAsync(
        IReadOnlyList<PreparedShard> prepared,
        CancellationToken cancellationToken)
    {
        foreach (var shard in prepared)
        {
            cancellationToken.ThrowIfCancellationRequested();
            switch (shard.Target)
            {
                case LocalShardTarget:
                    DeleteFileQuietly(shard.LocalPath);
                    break;
                case RemoteShardTarget remote when shard.RemoteUploaded:
                    try
                    {
                        await _shardTransport.DeleteShardAsync(
                            remote.Node,
                            remote.DiskId,
                            shard.Manifest.RelativePath,
                            CancellationToken.None);
                    }
                    catch
                    {
                    }

                    break;
            }
        }
    }

    private static void DeleteRemoteStagingFilesQuietly(IReadOnlyList<PreparedShard> prepared)
    {
        foreach (var shard in prepared.Where(shard => shard.DeleteLocalAfterUpload))
        {
            DeleteFileQuietly(shard.LocalPath);
        }
    }

    private async Task<IReadOnlyList<XlShardManifest>> WriteFullCopyShardsAsync(
        string bucketName,
        string objectKey,
        string? versionId,
        string sourcePath,
        Func<int, string> relativePathFactory,
        long length,
        string checksum,
        string quorumErrorMessage,
        CancellationToken cancellationToken)
    {
        var targets = await TryPlanFullCopyTargetsAsync(
                bucketName,
                objectKey,
                versionId,
                length,
                cancellationToken)
            ?? PlanLocalFullCopyTargets();
        if (targets.Count < WriteQuorum)
        {
            throw new MeansException(MeansErrorCodes.SlowDown, quorumErrorMessage, 503);
        }

        var shards = new ConcurrentBag<XlShardManifest>();
        await Parallel.ForEachAsync(
            targets,
            new ParallelOptions
            {
                CancellationToken = cancellationToken,
                MaxDegreeOfParallelism = ShardTransferMaxConcurrency
            },
            async (target, token) =>
            {
                var relative = relativePathFactory(target.SetIndex);
                var shard = new XlShardManifest(target.DiskId, target.SetIndex, relative, length, checksum);
                try
                {
                    switch (target)
                    {
                        case LocalFullCopyTarget local:
                        {
                            var path = Path.Combine(local.Disk.RootPath, relative);
                            try
                            {
                                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                                await using var source = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read, XlStreamBufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan);
                                await using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, XlStreamBufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan);
                                await source.CopyToAsync(output, XlStreamBufferSize, token);
                            }
                            catch
                            {
                                DeleteFileQuietly(path);
                                throw;
                            }

                            break;
                        }
                        case RemoteFullCopyTarget remote:
                        {
                            await using var source = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read, XlStreamBufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan);
                            await _shardTransport.WriteShardAsync(
                                remote.Node,
                                remote.DiskId,
                                relative,
                                source,
                                length,
                                checksum,
                                token);
                            break;
                        }
                        case null:
                            throw new InvalidOperationException("FullCopyWriteTarget has no value.");
                    }

                    shards.Add(shard);
                }
                catch when (!token.IsCancellationRequested)
                {
                }
            });

        var committed = shards.OrderBy(shard => shard.SetIndex).ToArray();
        if (committed.Length >= WriteQuorum)
        {
            return committed;
        }

        await DeleteShardCopiesQuietlyAsync(committed, CancellationToken.None);
        throw new MeansException(MeansErrorCodes.SlowDown, quorumErrorMessage, 503);
    }

    private async Task<IReadOnlyList<FullCopyWriteTarget>?> TryPlanFullCopyTargetsAsync(
        string bucketName,
        string objectKey,
        string? versionId,
        long contentLength,
        CancellationToken cancellationToken)
    {
        if (!_shardTransport.Enabled)
        {
            return null;
        }

        try
        {
            var topology = ScopeTopologyToLocalPool(await GetClusterTopologyAsync(
                DateTimeOffset.UtcNow.Subtract(TimeSpan.FromSeconds(60)),
                cancellationToken));
            var selfNodeId = ResolveLocalNodeId();
            var localDiskIds = _disks.Select(disk => disk.DiskId).ToHashSet(StringComparer.Ordinal);
            var onlineRemoteDiskCount = topology.Nodes
                .Where(node =>
                    string.Equals(node.Status, ClusterNodeStatuses.Online, StringComparison.Ordinal)
                    && (selfNodeId is null || !string.Equals(node.NodeId, selfNodeId, StringComparison.Ordinal)))
                .SelectMany(node => node.Disks)
                .Count(disk =>
                    (selfNodeId is not null || !localDiskIds.Contains(disk.DiskId))
                    && string.Equals(disk.Status, StorageDiskStatuses.Online, StringComparison.Ordinal));
            if (onlineRemoteDiskCount == 0)
            {
                return null;
            }

            var onlineDiskCount = topology.Nodes
                .Where(node => string.Equals(node.Status, ClusterNodeStatuses.Online, StringComparison.Ordinal))
                .SelectMany(node => node.Disks)
                .Count(disk => string.Equals(disk.Status, StorageDiskStatuses.Online, StringComparison.Ordinal));
            var configuredReplicaTarget = _options.ReplicaCount > 1 || WriteQuorum == 1
                ? Math.Max(WriteQuorum, Math.Max(1, _options.ReplicaCount))
                : Math.Max(WriteQuorum, _disks.Count(disk => disk.Online));
            var desiredReplicas = Math.Min(
                Math.Min(onlineDiskCount, 16),
                configuredReplicaTarget);
            if (desiredReplicas < WriteQuorum)
            {
                return null;
            }

            var plan = _placementPlanner.PlanPlacement(
                CreatePlacementRequest(
                    bucketName,
                    objectKey,
                    versionId,
                    desiredReplicas,
                    contentLength),
                topology);
            var nodesById = topology.Nodes.ToDictionary(node => node.NodeId, StringComparer.Ordinal);
            HashSet<string> selectedDisks = [with(comparer: StringComparer.Ordinal)];
            List<FullCopyWriteTarget> targets = [with(capacity: desiredReplicas)];
            foreach (var replica in plan.Replicas.OrderBy(replica => replica.ReplicaIndex))
            {
                if (!selectedDisks.Add(replica.DiskId))
                {
                    return null;
                }

                if (TryResolveLocalDiskForPlannedReplica(replica, out var localDisk) && localDisk is not null)
                {
                    if (!localDisk.Online)
                    {
                        return null;
                    }

                    targets.Add(new LocalFullCopyTarget(replica.DiskId, replica.ReplicaIndex, localDisk));
                    continue;
                }

                if (!nodesById.TryGetValue(replica.NodeId, out var node)
                    || !string.Equals(node.Status, ClusterNodeStatuses.Online, StringComparison.Ordinal))
                {
                    return null;
                }

                var remoteDisk = node.Disks.FirstOrDefault(disk =>
                    string.Equals(disk.DiskId, replica.DiskId, StringComparison.Ordinal)
                    && string.Equals(disk.Status, StorageDiskStatuses.Online, StringComparison.Ordinal));
                if (remoteDisk is null)
                {
                    return null;
                }

                targets.Add(new RemoteFullCopyTarget(replica.DiskId, replica.ReplicaIndex, node));
            }

            return targets.Count == desiredReplicas ? targets : null;
        }
        catch (MeansException)
        {
            return null;
        }
    }

    private IReadOnlyList<FullCopyWriteTarget> PlanLocalFullCopyTargets()
    {
        return _disks
            .Where(disk => disk.Online)
            .Select(disk => (FullCopyWriteTarget)new LocalFullCopyTarget(disk.DiskId, disk.SetIndex, disk))
            .ToArray();
    }

    private async Task<Stream> OpenErasureCodedObjectAsync(
        ObjectInfo info,
        XlObjectManifest manifest,
        CancellationToken cancellationToken)
    {
        // Fast path: when all data shards are local and healthy, serve directly from memory (<= 2 MiB)
        // or via a zero-temp-file composite shard stream (> 2 MiB), completely eliminating .ec.read.tmp I/O.
        if (await TryOpenHealthyLocalErasureObjectAsync(manifest, cancellationToken) is { } directStream)
        {
            return directStream;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(TempPath("probe.tmp"))!);
        var tempPath = TempPath(Guid.NewGuid().ToString("N") + ".ec.read.tmp");
        try
        {
            if (manifest.Parts.Count == 1)
            {
                await ReconstructErasureCodedPartAsync(info, manifest, manifest.Parts[0], tempPath, cancellationToken);
            }
            else
            {
                await ReconstructErasureCodedMultipartObjectAsync(info, manifest, tempPath, cancellationToken);
            }

            return new FileStream(
                tempPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                AdaptiveBufferSize(info.ContentLength),
                FileOptions.Asynchronous | FileOptions.SequentialScan | FileOptions.DeleteOnClose);
        }
        catch
        {
            DeleteFileQuietly(tempPath);
            throw;
        }
    }

    private async Task<Stream?> TryOpenHealthyLocalErasureObjectAsync(
        XlObjectManifest manifest,
        CancellationToken cancellationToken)
    {
        var dataShards = manifest.Erasure.DataShards;
        if (dataShards <= 0 || manifest.Parts.Count == 0)
        {
            return null;
        }

        var orderedParts = manifest.Parts.Count == 1
            ? manifest.Parts
            : manifest.Parts.OrderBy(part => part.PartNumber).ToArray();
        long totalStoredBytes = 0;
        foreach (var part in orderedParts)
        {
            totalStoredBytes += part.Size;
        }

        if (totalStoredBytes == 0)
        {
            foreach (var part in orderedParts)
            {
                for (var dataIndex = 0; dataIndex < dataShards; dataIndex++)
                {
                    XlShardManifest? shard = null;
                    foreach (var candidate in part.Shards)
                    {
                        if (candidate.SetIndex == dataIndex)
                        {
                            shard = candidate;
                            break;
                        }
                    }

                    if (shard is null || _disks[shard.DiskId] is not { } disk)
                    {
                        return null;
                    }

                    var fileInfo = new FileInfo(Path.Combine(disk.RootPath, shard.RelativePath));
                    if (!fileInfo.Exists || fileInfo.Length != shard.Size)
                    {
                        return null;
                    }
                }
            }

            return new MemoryStream([], 0, 0, writable: false, publiclyVisible: true);
        }

        List<(XlShardManifest Shard, string LocalPath, long ShardLength, long BytesToCopy)> resolvedShards =
            [with(capacity: orderedParts.Count * dataShards)];

        foreach (var part in orderedParts)
        {
            var shardLength = CalculateErasureShardLength(part.Size, dataShards);
            var remainingPartBytes = part.Size;
            // Find data shards 0 .. dataShards - 1 directly without allocating a dictionary.
            for (var dataIndex = 0; dataIndex < dataShards; dataIndex++)
            {
                XlShardManifest? shard = null;
                foreach (var candidate in part.Shards)
                {
                    if (candidate.SetIndex == dataIndex)
                    {
                        shard = candidate;
                        break;
                    }
                }

                if (shard is null)
                {
                    return null;
                }

                var disk = _disks[shard.DiskId];
                if (disk is null)
                {
                    return null;
                }

                var path = Path.Combine(disk.RootPath, shard.RelativePath);
                var fileInfo = new FileInfo(path);
                if (!fileInfo.Exists || fileInfo.Length != shard.Size)
                {
                    return null;
                }

                var bytesToCopy = Math.Min(shardLength, remainingPartBytes);
                remainingPartBytes -= bytesToCopy;
                resolvedShards.Add((shard, path, shardLength, bytesToCopy));
            }
        }

        if (totalStoredBytes <= InMemoryObjectThresholdBytes)
        {
            var output = new byte[totalStoredBytes];
            var outputOffset = 0;
            foreach (var (shard, localPath, shardLength, bytesToCopy) in resolvedShards)
            {
                if (_options.VerifyChecksumOnRead)
                {
                    var shardLen = (int)shardLength;
                    var verifyBuffer = shardLen > 0 ? ArrayPool<byte>.Shared.Rent(shardLen) : [];
                    try
                    {
                        if (!await ReadExactFromFileAsync(localPath, verifyBuffer.AsMemory(0, shardLen), cancellationToken))
                        {
                            return null;
                        }

                        var actualHash = ComputeSha256Hex(verifyBuffer.AsSpan(0, shardLen));
                        if (!string.Equals(actualHash, shard.ChecksumSha256, StringComparison.OrdinalIgnoreCase))
                        {
                            return null;
                        }

                        if (bytesToCopy > 0)
                        {
                            verifyBuffer.AsSpan(0, (int)bytesToCopy).CopyTo(output.AsSpan(outputOffset, (int)bytesToCopy));
                            outputOffset += (int)bytesToCopy;
                        }
                    }
                    finally
                    {
                        if (verifyBuffer.Length > 0)
                        {
                            ArrayPool<byte>.Shared.Return(verifyBuffer);
                        }
                    }
                }
                else if (bytesToCopy > 0)
                {
                    if (!await ReadExactFromFileAsync(localPath, output.AsMemory(outputOffset, (int)bytesToCopy), cancellationToken))
                    {
                        return null;
                    }

                    outputOffset += (int)bytesToCopy;
                }
            }

            return new MemoryStream(output, 0, output.Length, writable: false, publiclyVisible: true);
        }

        List<ShardReadSegment> segments = [with(capacity: resolvedShards.Count)];
        foreach (var (shard, localPath, _, bytesToCopy) in resolvedShards)
        {
            if (_options.VerifyChecksumOnRead
                && !string.Equals(await ComputeFileSha256Async(localPath, cancellationToken), shard.ChecksumSha256, StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            if (bytesToCopy > 0)
            {
                segments.Add(new ShardReadSegment(localPath, bytesToCopy));
            }
        }

        return new XlCompositeReadStream(segments);
    }

    private async Task<Stream> OpenEncryptedErasureCodedMultipartObjectAsync(
        ObjectInfo info,
        XlObjectManifest manifest,
        CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(TempPath("probe.tmp"))!);
        var plaintextTempPath = TempPath(Guid.NewGuid().ToString("N") + ".ec.dec.read.tmp");
        try
        {
            await using (var plaintextOutput = new FileStream(
                plaintextTempPath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                XlStreamBufferSize,
                FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                foreach (var part in manifest.Parts.OrderBy(part => part.PartNumber))
                {
                    if (part.Encryption is null)
                    {
                        await ReconstructErasureCodedPartToStreamAsync(info, manifest, part, plaintextOutput, cancellationToken);
                        continue;
                    }

                    var partCipherPath = TempPath(Guid.NewGuid().ToString("N") + ".ec.part.tmp");
                    try
                    {
                        await ReconstructErasureCodedPartAsync(info, manifest, part, partCipherPath, cancellationToken);
                        await using var cipherStream = new FileStream(
                            partCipherPath,
                            FileMode.Open,
                            FileAccess.Read,
                            FileShare.Read,
                            XlStreamBufferSize,
                            FileOptions.Asynchronous | FileOptions.SequentialScan);
                        await using var decryptStream = await EncryptionProvider.CreateDecryptStreamAsync(
                            cipherStream,
                            part.Encryption,
                            leaveOpen: true,
                            cancellationToken);
                        await decryptStream.CopyToAsync(plaintextOutput, XlStreamBufferSize, cancellationToken);
                    }
                    finally
                    {
                        DeleteFileQuietly(partCipherPath);
                    }
                }
            }

            return new FileStream(
                plaintextTempPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                XlStreamBufferSize,
                FileOptions.Asynchronous | FileOptions.SequentialScan | FileOptions.DeleteOnClose);
        }
        catch
        {
            DeleteFileQuietly(plaintextTempPath);
            throw;
        }
    }

    private async Task ReconstructErasureCodedMultipartObjectAsync(
        ObjectInfo info,
        XlObjectManifest manifest,
        string destinationPath,
        CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(destinationPath)!);
        await using var output = new FileStream(
            destinationPath,
            FileMode.CreateNew,
            FileAccess.Write,
            FileShare.None,
            XlStreamBufferSize,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        foreach (var part in manifest.Parts.OrderBy(part => part.PartNumber))
        {
            await ReconstructErasureCodedPartToStreamAsync(info, manifest, part, output, cancellationToken);
        }
    }

    private async Task ReconstructErasureCodedPartAsync(
        ObjectInfo info,
        XlObjectManifest manifest,
        XlPartManifest part,
        string destinationPath,
        CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(destinationPath)!);
        await using var output = new FileStream(
            destinationPath,
            FileMode.CreateNew,
            FileAccess.Write,
            FileShare.None,
            ErasureBufferSize,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        await ReconstructErasureCodedPartToStreamAsync(info, manifest, part, output, cancellationToken);
    }

    private async Task ReconstructErasureCodedPartToStreamAsync(
        ObjectInfo info,
        XlObjectManifest manifest,
        XlPartManifest part,
        Stream output,
        CancellationToken cancellationToken)
    {
        var dataShards = manifest.Erasure.DataShards;
        var shardLength = CalculateErasureShardLength(part.Size, dataShards);
        var allShards = part.Shards.ToDictionary(shard => shard.SetIndex);
        var dataShardPaths = new string?[dataShards];
        List<string> temporaryShardPaths = [];
        var detectedLoss = false;
        try
        {
            for (var dataIndex = 0; dataIndex < dataShards; dataIndex++)
            {
                if (!allShards.TryGetValue(dataIndex, out var shard))
                {
                    detectedLoss = true;
                    continue;
                }

                switch (await TryResolveReadableShardPathAsync(shard, cancellationToken))
                {
                    case LocalShardPath local:
                        dataShardPaths[dataIndex] = local.Path;
                        break;
                    case TempShardPath temp:
                        temporaryShardPaths.Add(temp.Path);
                        dataShardPaths[dataIndex] = temp.Path;
                        break;
                    case CorruptShardPath:
                    case MissingShardPath:
                    case null:
                        detectedLoss = true;
                        break;
                }
            }

            IReadOnlyList<ResolvedErasureShard> availableShards;
            byte[][]? decodeMatrix = null;
            if (dataShardPaths.All(path => path is not null))
            {
                availableShards = dataShardPaths
                    .Select((path, index) => new ResolvedErasureShard(index, new LocalShardFile(path!)))
                    .ToArray();
            }
            else
            {
                availableShards = await SelectAvailableErasureShardsAsync(manifest.Erasure, allShards, cancellationToken);
                foreach (var availableShard in availableShards)
                {
                    if (availableShard.Location is TempShardFile temp)
                    {
                        temporaryShardPaths.Add(temp.Path);
                    }
                }

                if (availableShards.Count < dataShards)
                {
                    await QueueHealAsync(info, "ErasureReadQuorumLost", cancellationToken);
                    throw new MeansException(MeansErrorCodes.NoSuchKey, "Object content is not recoverable from EC shards.", 404);
                }

                decodeMatrix = BuildDecodeMatrix(dataShards, availableShards);
            }

            var remainingObjectBytes = part.Size;
            for (var dataIndex = 0; dataIndex < dataShards && remainingObjectBytes > 0; dataIndex++)
            {
                var bytesToWrite = Math.Min(shardLength, remainingObjectBytes);
                if (dataShardPaths[dataIndex] is { } path)
                {
                    await CopyShardToObjectAsync(path, output, bytesToWrite, cancellationToken);
                }
                else
                {
                    await WriteDecodedDataShardAsync(
                        output,
                        dataIndex,
                        availableShards,
                        decodeMatrix!,
                        shardLength,
                        bytesToWrite,
                        cancellationToken);
                }

                remainingObjectBytes -= bytesToWrite;
            }

            if (detectedLoss)
            {
                await QueueHealAsync(info, "ErasureShardMissingOrCorrupt", cancellationToken);
            }
        }
        finally
        {
            foreach (var path in temporaryShardPaths.Distinct(StoragePathComparer))
            {
                DeleteFileQuietly(path);
            }
        }
    }

    private async Task<IReadOnlyList<ResolvedErasureShard>> SelectAvailableErasureShardsAsync(
        XlErasureInfo erasure,
        IReadOnlyDictionary<int, XlShardManifest> allShards,
        CancellationToken cancellationToken)
    {
        List<ResolvedErasureShard> available = [with(capacity: erasure.DataShards)];
        for (var shardIndex = 0; shardIndex < erasure.DataShards + erasure.ParityShards; shardIndex++)
        {
            if (available.Count == erasure.DataShards)
            {
                break;
            }

            if (!allShards.TryGetValue(shardIndex, out var shard))
            {
                continue;
            }

            switch (await TryResolveReadableShardPathAsync(shard, cancellationToken))
            {
                case LocalShardPath local:
                    available.Add(new ResolvedErasureShard(shardIndex, new LocalShardFile(local.Path)));
                    break;
                case TempShardPath temp:
                    available.Add(new ResolvedErasureShard(shardIndex, new TempShardFile(temp.Path)));
                    break;
                case MissingShardPath:
                case CorruptShardPath:
                case null:
                    break;
            }
        }

        return available;
    }

    private static async Task CopyShardToObjectAsync(
        string sourcePath,
        Stream output,
        long bytesToWrite,
        CancellationToken cancellationToken)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(ErasureBufferSize);
        try
        {
            await using var source = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read, ErasureBufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan);
            var remaining = bytesToWrite;
            while (remaining > 0)
            {
                var read = await source.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, remaining)), cancellationToken);
                if (read <= 0)
                {
                    throw new EndOfStreamException("EC data shard ended before the object was reconstructed.");
                }

                await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                remaining -= read;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static async Task WriteDecodedDataShardAsync(
        Stream output,
        int dataIndex,
        IReadOnlyList<ResolvedErasureShard> availableShards,
        byte[][] decodeMatrix,
        long shardLength,
        long bytesToWrite,
        CancellationToken cancellationToken)
    {
        var outputBuffer = ArrayPool<byte>.Shared.Rent(ErasureBufferSize);
        var readBuffers = availableShards.Select(_ => ArrayPool<byte>.Shared.Rent(ErasureBufferSize)).ToArray();
        List<FileStream> streams = [with(capacity: availableShards.Count)];
        try
        {
            foreach (var shard in availableShards)
            {
                streams.Add(new FileStream(shard.Location.Path, FileMode.Open, FileAccess.Read, FileShare.Read, ErasureBufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan));
            }

            var remainingShard = shardLength;
            var remainingWrite = bytesToWrite;
            while (remainingShard > 0)
            {
                var toProcess = (int)Math.Min(outputBuffer.Length, remainingShard);
                Array.Clear(outputBuffer, 0, toProcess);
                for (var shardIndex = 0; shardIndex < streams.Count; shardIndex++)
                {
                    await streams[shardIndex].ReadExactlyAsync(readBuffers[shardIndex].AsMemory(0, toProcess), cancellationToken);
                    XorMultiply(outputBuffer, readBuffers[shardIndex], decodeMatrix[dataIndex][shardIndex], toProcess);
                }

                if (remainingWrite > 0)
                {
                    var toWrite = (int)Math.Min(toProcess, remainingWrite);
                    await output.WriteAsync(outputBuffer.AsMemory(0, toWrite), cancellationToken);
                    remainingWrite -= toWrite;
                }

                remainingShard -= toProcess;
            }
        }
        finally
        {
            foreach (var stream in streams)
            {
                await stream.DisposeAsync();
            }

            ArrayPool<byte>.Shared.Return(outputBuffer);
            foreach (var readBuffer in readBuffers)
            {
                ArrayPool<byte>.Shared.Return(readBuffer);
            }
        }
    }

    private async Task WriteManifestCopiesAsync(
        string bucketName,
        string objectId,
        XlObjectManifest manifest,
        IReadOnlyList<XlShardManifest> shards,
        CancellationToken cancellationToken,
        bool isNewObject = false)
    {
        _manifestCache.TryRemove(objectId, out _);
        var jsonBytes = JsonSerializer.SerializeToUtf8Bytes(manifest, XlJsonContext.Default.XlObjectManifest);
        var checksum = ComputeSha256Hex(jsonBytes);
        var manifestTargets = shards
            .GroupBy(shard => shard.DiskId, StringComparer.Ordinal)
            .Select(group => group.OrderBy(shard => shard.SetIndex).First())
            .ToList();
        if (manifestTargets.All(shard => _disks[shard.DiskId] is null)
            && _disks.FirstOrDefault(disk => disk.Online) is { } localDisk)
        {
            manifestTargets.Add(new XlShardManifest(
                localDisk.DiskId,
                localDisk.SetIndex,
                ObjectManifestRelativePath(bucketName, objectId),
                jsonBytes.Length,
                checksum));
        }

        var manifestRelativePath = ObjectManifestRelativePath(bucketName, objectId);
        var writtenCopies = new ConcurrentBag<XlShardManifest>();
        await Parallel.ForEachAsync(
            manifestTargets,
            new ParallelOptions
            {
                CancellationToken = cancellationToken,
                MaxDegreeOfParallelism = ShardTransferMaxConcurrency
            },
            async (shard, token) =>
            {
                try
                {
                    var disk = _disks[shard.DiskId];
                    if (disk is not null)
                    {
                        var manifestPath = Path.Combine(disk.RootPath, manifestRelativePath);
                        Directory.CreateDirectory(Path.GetDirectoryName(manifestPath)!);
                        if (isNewObject)
                        {
                            await WriteAllBytesCreateNewAsync(manifestPath, jsonBytes, token);
                        }
                        else
                        {
                            var tempManifestPath = manifestPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
                            await File.WriteAllBytesAsync(tempManifestPath, jsonBytes, token);
                            File.Move(tempManifestPath, manifestPath, overwrite: true);
                        }

                        writtenCopies.Add(shard);
                        return;
                    }

                    if (!_shardTransport.Enabled)
                    {
                        throw new MeansException(MeansErrorCodes.InvalidRequest, "Cluster shard transport is not configured for remote manifest replication.", 503);
                    }

                    var node = await TryFindRemoteNodeForDiskAsync(shard.DiskId, token)
                        ?? throw new MeansException(MeansErrorCodes.SlowDown, "Remote manifest target is not online.", 503);
                    using var content = new MemoryStream(jsonBytes);
                    await _shardTransport.WriteManifestAsync(
                        node,
                        shard.DiskId,
                        manifestRelativePath,
                        content,
                        jsonBytes.Length,
                        checksum,
                        token);
                    writtenCopies.Add(shard);
                }
                catch when (!token.IsCancellationRequested)
                {
                }
            });

        var manifestWriteQuorum = Math.Min(manifestTargets.Count, Math.Max(1, manifest.Erasure.WriteQuorum));
        if (writtenCopies.Count < manifestWriteQuorum)
        {
            throw new MeansException(MeansErrorCodes.SlowDown, "Object manifest write quorum was not met.", 503);
        }
    }

    private int ErasureCellSizeBytes => 128 * 1024;

    private static int ErasureBufferSize => 1024 * 1024;

    private static int ErasureWriteQuorum(int dataShards, int parityShards)
    {
        return parityShards == dataShards ? dataShards + 1 : dataShards;
    }

    private static bool CanRecoverErasureData(int dataShards, IEnumerable<int> shardIndexes)
    {
        var available = shardIndexes
            .Distinct()
            .OrderBy(index => index)
            .Take(dataShards)
            .Select(index => new ResolvedErasureShard(index, new LocalShardFile(string.Empty)))
            .ToArray();
        if (available.Length < dataShards)
        {
            return false;
        }

        try
        {
            _ = BuildDecodeMatrix(dataShards, available);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool IsPreparedShardCommitted(PreparedShard shard)
    {
        return shard.Target is LocalShardTarget || shard.RemoteUploaded;
    }

    private static long CalculateErasureShardLength(long contentLength, int dataShards)
    {
        return contentLength == 0 ? 0 : (contentLength + dataShards - 1) / dataShards;
    }

    private static string ErasureDiskScore(string bucketName, string objectId, XlDisk disk)
    {
        var input = string.Join('|', bucketName, objectId, disk.DiskId, disk.SetIndex);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(input)));
    }

    private static string ObjectShardRelativePath(string bucketName, string objectId, int shardIndex)
    {
        return Path.Combine("objects", BucketHash(bucketName), objectId, "shard." + shardIndex.ToString("D2"));
    }

    private string RemoteShardStagingPath(string objectId, int shardIndex)
    {
        return TempPath(objectId + ".shard." + shardIndex.ToString("D2") + "." + Guid.NewGuid().ToString("N") + ".tmp");
    }

    private async Task DeleteShardCopiesQuietlyAsync(
        IReadOnlyList<XlShardManifest> shards,
        CancellationToken cancellationToken)
    {
        foreach (var shard in shards)
        {
            try
            {
                var disk = _disks[shard.DiskId];
                if (disk is not null)
                {
                    DeleteFileQuietly(Path.Combine(disk.RootPath, shard.RelativePath));
                    continue;
                }

                if (!_shardTransport.Enabled)
                {
                    continue;
                }

                var node = await TryFindRemoteNodeForDiskAsync(shard.DiskId, cancellationToken);
                if (node is not null)
                {
                    await _shardTransport.DeleteShardAsync(node, shard.DiskId, shard.RelativePath, cancellationToken);
                }
            }
            catch
            {
            }
        }
    }

    private static byte[][] BuildDecodeMatrix(int dataShards, IReadOnlyList<ResolvedErasureShard> availableShards)
    {
        var matrix = new byte[dataShards][];
        for (var rowIndex = 0; rowIndex < availableShards.Count; rowIndex++)
        {
            var shard = availableShards[rowIndex];
            if (shard.ShardIndex < dataShards)
            {
                var row = new byte[dataShards];
                row[shard.ShardIndex] = 1;
                matrix[rowIndex] = row;
            }
            else
            {
                matrix[rowIndex] = BuildParityRow(dataShards, shard.ShardIndex - dataShards);
            }
        }

        return InvertMatrix(matrix);
    }

    private static byte[] BuildParityRow(int dataShards, int parityIndex)
    {
        var row = new byte[dataShards];
        for (var dataIndex = 0; dataIndex < dataShards; dataIndex++)
        {
            row[dataIndex] = ParityCoefficient(parityIndex, dataIndex);
        }

        return row;
    }

    private static byte ParityCoefficient(int parityIndex, int dataIndex)
    {
        // Use a Cauchy matrix C[i,j] = 1 / (x_i ^ y_j) over GF(2^8) with disjoint sets
        // x_i = 255 - parityIndex and y_j = dataIndex (valid for all dataShards + parityShards <= 255).
        // Every square submatrix of [I; C] is mathematically guaranteed invertible (MDS),
        // ensuring any combination of up to ParityShards losses is always recoverable.
        var x = checked((byte)(255 - parityIndex));
        var y = checked((byte)dataIndex);
        return GfInverse((byte)(x ^ y));
    }

    private static byte[][] InvertMatrix(byte[][] matrix)
    {
        var size = matrix.Length;
        var augmented = new byte[size][];
        for (var row = 0; row < size; row++)
        {
            augmented[row] = new byte[size * 2];
            Array.Copy(matrix[row], augmented[row], size);
            augmented[row][size + row] = 1;
        }

        for (var column = 0; column < size; column++)
        {
            var pivot = column;
            while (pivot < size && augmented[pivot][column] == 0)
            {
                pivot++;
            }

            if (pivot == size)
            {
                throw new MeansException(MeansErrorCodes.NoSuchKey, "EC decode matrix is not invertible.", 404);
            }

            if (pivot != column)
            {
                (augmented[pivot], augmented[column]) = (augmented[column], augmented[pivot]);
            }

            var pivotValue = augmented[column][column];
            if (pivotValue != 1)
            {
                var inverse = GfInverse(pivotValue);
                for (var item = 0; item < size * 2; item++)
                {
                    augmented[column][item] = GfMultiply(augmented[column][item], inverse);
                }
            }

            for (var row = 0; row < size; row++)
            {
                if (row == column)
                {
                    continue;
                }

                var factor = augmented[row][column];
                if (factor == 0)
                {
                    continue;
                }

                for (var item = 0; item < size * 2; item++)
                {
                    augmented[row][item] ^= GfMultiply(factor, augmented[column][item]);
                }
            }
        }

        var inverseMatrix = new byte[size][];
        for (var row = 0; row < size; row++)
        {
            inverseMatrix[row] = new byte[size];
            Array.Copy(augmented[row], size, inverseMatrix[row], 0, size);
        }

        return inverseMatrix;
    }

    private static void XorMultiply(byte[] target, byte[] source, byte coefficient, int length)
    {
        XorMultiply(target.AsSpan(0, length), source.AsSpan(0, length), coefficient);
    }

    private static void XorMultiply(Span<byte> target, ReadOnlySpan<byte> source, byte coefficient)
    {
        var length = target.Length;
        if (coefficient == 0 || length == 0)
        {
            return;
        }

        ref var dstRef = ref MemoryMarshal.GetReference(target);
        ref var srcRef = ref MemoryMarshal.GetReference(source);
        var index = 0;

        if (coefficient == 1)
        {
            if (Vector128.IsHardwareAccelerated && length >= Vector128<byte>.Count)
            {
                var limit = length - Vector128<byte>.Count;
                for (; index <= limit; index += Vector128<byte>.Count)
                {
                    var srcVec = Vector128.LoadUnsafe(ref srcRef, (nuint)index);
                    var dstVec = Vector128.LoadUnsafe(ref dstRef, (nuint)index);
                    Vector128.StoreUnsafe(dstVec ^ srcVec, ref dstRef, (nuint)index);
                }
            }

            for (; index < length; index++)
            {
                Unsafe.Add(ref dstRef, index) ^= Unsafe.Add(ref srcRef, index);
            }

            return;
        }

        if (AdvSimd.Arm64.IsSupported && length >= Vector128<byte>.Count)
        {
            var lowTable = GfMulLowTables[coefficient];
            var highTable = GfMulHighTables[coefficient];
            var lowMask = Vector128.Create((byte)0x0F);
            var limit = length - Vector128<byte>.Count;
            for (; index <= limit; index += Vector128<byte>.Count)
            {
                var srcVec = Vector128.LoadUnsafe(ref srcRef, (nuint)index);
                var dstVec = Vector128.LoadUnsafe(ref dstRef, (nuint)index);
                var lo = AdvSimd.Arm64.VectorTableLookup(lowTable, srcVec & lowMask);
                var hi = AdvSimd.Arm64.VectorTableLookup(highTable, AdvSimd.ShiftRightLogical(srcVec, 4));
                Vector128.StoreUnsafe(dstVec ^ lo ^ hi, ref dstRef, (nuint)index);
            }
        }
        else if (Ssse3.IsSupported && length >= Vector128<byte>.Count)
        {
            var lowTable = GfMulLowTables[coefficient];
            var highTable = GfMulHighTables[coefficient];
            var lowMask = Vector128.Create((byte)0x0F);
            var limit = length - Vector128<byte>.Count;
            for (; index <= limit; index += Vector128<byte>.Count)
            {
                var srcVec = Vector128.LoadUnsafe(ref srcRef, (nuint)index);
                var dstVec = Vector128.LoadUnsafe(ref dstRef, (nuint)index);
                var lo = Ssse3.Shuffle(lowTable, srcVec & lowMask);
                var hi = Ssse3.Shuffle(highTable, Sse2.ShiftRightLogical(srcVec.AsUInt16(), 4).AsByte() & lowMask);
                Vector128.StoreUnsafe(dstVec ^ lo ^ hi, ref dstRef, (nuint)index);
            }
        }

        ref var mulRowRef = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(GfMulFlatTable), coefficient * 256);
        for (; index < length; index++)
        {
            Unsafe.Add(ref dstRef, index) ^= Unsafe.Add(ref mulRowRef, Unsafe.Add(ref srcRef, index));
        }
    }

    private static byte[] CreateGfMulFlatTable()
    {
        var table = new byte[256 * 256];
        for (var coeff = 1; coeff < 256; coeff++)
        {
            var rowOffset = coeff * 256;
            for (var val = 1; val < 256; val++)
            {
                table[rowOffset + val] = GfExp[GfLog[val] + GfLog[coeff]];
            }
        }

        return table;
    }

    private static Vector128<byte>[] CreateGfNibbleTables(bool high)
    {
        var tables = new Vector128<byte>[256];
        Span<byte> lane = stackalloc byte[16];
        for (var coeff = 0; coeff < 256; coeff++)
        {
            for (var nibble = 0; nibble < 16; nibble++)
            {
                var value = (byte)(high ? (nibble << 4) : nibble);
                lane[nibble] = GfMultiply(value, (byte)coeff);
            }

            tables[coeff] = Vector128.Create(lane);
        }

        return tables;
    }

    private static byte GfMultiply(byte left, byte right)
    {
        if (left == 0 || right == 0)
        {
            return 0;
        }

        return GfExp[GfLog[left] + GfLog[right]];
    }

    private static byte GfInverse(byte value)
    {
        if (value == 0)
        {
            throw new DivideByZeroException("Cannot invert zero in GF(256).");
        }

        return GfExp[255 - GfLog[value]];
    }

    private static (byte[] Exp, byte[] Log) CreateGfTables()
    {
        var exp = new byte[512];
        var log = new byte[256];
        var value = 1;
        for (var index = 0; index < 255; index++)
        {
            exp[index] = (byte)value;
            log[value] = (byte)index;
            value <<= 1;
            if ((value & 0x100) != 0)
            {
                value ^= 0x11d;
            }
        }

        for (var index = 255; index < exp.Length; index++)
        {
            exp[index] = exp[index - 255];
        }

        return (exp, log);
    }

    private async Task<ShardOpenResult> TryOpenReadableShardAsync(
        XlShardManifest shard,
        CancellationToken cancellationToken)
    {
        var disk = _disks[shard.DiskId];
        if (disk is null)
        {
            return await TryDownloadRemoteShardToTempPathAsync(shard, cancellationToken) switch
            {
                TempShardPath temp => new OpenedShard(
                    new FileStream(
                        temp.Path,
                        FileMode.Open,
                        FileAccess.Read,
                        FileShare.Read,
                        XlStreamBufferSize,
                        FileOptions.Asynchronous | FileOptions.SequentialScan | FileOptions.DeleteOnClose),
                    temp.Path),
                LocalShardPath local => new OpenedShard(
                    new FileStream(
                        local.Path,
                        FileMode.Open,
                        FileAccess.Read,
                        FileShare.Read,
                        XlStreamBufferSize,
                        FileOptions.Asynchronous | FileOptions.SequentialScan),
                    local.Path),
                CorruptShardPath => new CorruptShard(null),
                MissingShardPath => new MissingShard(null),
                null => new MissingShard(null)
            };
        }

        var path = Path.Combine(disk.RootPath, shard.RelativePath);
        if (!File.Exists(path))
        {
            return new MissingShard(path);
        }

        if (new FileInfo(path).Length != shard.Size)
        {
            return new CorruptShard(path);
        }

        if (_options.VerifyChecksumOnRead
            && !string.Equals(await ComputeFileSha256Async(path, cancellationToken), shard.ChecksumSha256, StringComparison.OrdinalIgnoreCase))
        {
            return new CorruptShard(path);
        }

        return new OpenedShard(
            new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, AdaptiveBufferSize(shard.Size), FileOptions.Asynchronous | FileOptions.SequentialScan),
            path);
    }

    private async Task<ShardPathResult> TryResolveReadableShardPathAsync(
        XlShardManifest shard,
        CancellationToken cancellationToken)
    {
        var disk = _disks[shard.DiskId];
        if (disk is null)
        {
            return await TryDownloadRemoteShardToTempPathAsync(shard, cancellationToken);
        }

        var path = Path.Combine(disk.RootPath, shard.RelativePath);
        if (!File.Exists(path))
        {
            return new MissingShardPath();
        }

        if (new FileInfo(path).Length != shard.Size)
        {
            return new CorruptShardPath();
        }

        if (_options.VerifyChecksumOnRead
            && !string.Equals(await ComputeFileSha256Async(path, cancellationToken), shard.ChecksumSha256, StringComparison.OrdinalIgnoreCase))
        {
            return new CorruptShardPath();
        }

        return new LocalShardPath(path);
    }

    private async Task<ShardPathResult> TryDownloadRemoteShardToTempPathAsync(
        XlShardManifest shard,
        CancellationToken cancellationToken)
    {
        if (!_shardTransport.Enabled)
        {
            return new MissingShardPath();
        }

        var node = await TryFindRemoteNodeForDiskAsync(shard.DiskId, cancellationToken);
        if (node is null)
        {
            return new MissingShardPath();
        }

        var tempPath = TempPath("remote-read." + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            await using var remote = await _shardTransport.OpenShardAsync(
                node,
                shard.DiskId,
                shard.RelativePath,
                cancellationToken);
            var (length, checksum) = await CopyRemoteShardToTempPathAsync(remote.Content, tempPath, cancellationToken);
            if (length != shard.Size
                || (_options.VerifyChecksumOnRead
                    && !string.Equals(checksum, shard.ChecksumSha256, StringComparison.OrdinalIgnoreCase)))
            {
                DeleteFileQuietly(tempPath);
                return new CorruptShardPath();
            }

            return new TempShardPath(tempPath);
        }
        catch (MeansException)
        {
            DeleteFileQuietly(tempPath);
            return new MissingShardPath();
        }
        catch
        {
            DeleteFileQuietly(tempPath);
            throw;
        }
    }

    private async Task<ClusterNodeInfo?> TryFindRemoteNodeForDiskAsync(
        string diskId,
        CancellationToken cancellationToken)
    {
        try
        {
            var topology = await GetClusterTopologyAsync(
                DateTimeOffset.UtcNow.Subtract(TimeSpan.FromSeconds(60)),
                cancellationToken);
            var selfNodeId = ResolveLocalNodeId();
            var localPoolId = ResolveLocalPoolId();
            var onlineRemoteNodes = topology.Nodes
                .Where(node =>
                    string.Equals(node.Status, ClusterNodeStatuses.Online, StringComparison.Ordinal)
                    && (selfNodeId is null || !string.Equals(node.NodeId, selfNodeId, StringComparison.Ordinal)))
                .ToArray();

            if (localPoolId is not null)
            {
                var samePoolNode = onlineRemoteNodes.FirstOrDefault(node => node.Disks.Any(disk =>
                    string.Equals(disk.DiskId, diskId, StringComparison.Ordinal)
                    && string.Equals(disk.PoolId, localPoolId, StringComparison.Ordinal)
                    && string.Equals(disk.Status, StorageDiskStatuses.Online, StringComparison.Ordinal)));
                if (samePoolNode is not null)
                {
                    return samePoolNode;
                }
            }

            // Fallback across pools preserves read/rebalance compatibility for any legacy
            // cross-pool shards written before pool-scoped shard placement was enforced.
            return onlineRemoteNodes.FirstOrDefault(node => node.Disks.Any(disk =>
                string.Equals(disk.DiskId, diskId, StringComparison.Ordinal)
                && string.Equals(disk.Status, StorageDiskStatuses.Online, StringComparison.Ordinal)));
        }
        catch (MeansException)
        {
            return null;
        }
    }

    private static async Task<(long Length, string ChecksumSha256)> CopyRemoteShardToTempPathAsync(
        Stream content,
        string tempPath,
        CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(tempPath)!);
        using var sha256 = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = ArrayPool<byte>.Shared.Rent(XlStreamBufferSize);
        long length = 0;
        try
        {
            await using var output = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, XlStreamBufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan);
            int read;
            while ((read = await content.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken)) > 0)
            {
                await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                sha256.AppendData(buffer.AsSpan(0, read));
                length += read;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        return (length, Convert.ToHexString(sha256.GetHashAndReset()).ToLowerInvariant());
    }

    private readonly record struct OpenedShard(Stream Stream, string Path);

    private readonly record struct MissingShard(string? Path);

    private readonly record struct CorruptShard(string? Path);

    [Union]
    private readonly struct ShardOpenResult : IUnion
    {
        private readonly byte _tag;
        private readonly Stream? _stream;
        private readonly string? _path;

        public ShardOpenResult(OpenedShard opened)
        {
            _tag = 1;
            _stream = opened.Stream;
            _path = opened.Path;
        }

        public ShardOpenResult(MissingShard missing)
        {
            _tag = 2;
            _stream = null;
            _path = missing.Path;
        }

        public ShardOpenResult(CorruptShard corrupt)
        {
            _tag = 3;
            _stream = null;
            _path = corrupt.Path;
        }

        public object? Value => _tag switch
        {
            1 => new OpenedShard(_stream!, _path!),
            2 => new MissingShard(_path),
            3 => new CorruptShard(_path),
            _ => null
        };

        public bool HasValue => _tag != 0;

        public bool TryGetValue(out OpenedShard value)
        {
            value = _tag == 1 ? new OpenedShard(_stream!, _path!) : default;
            return _tag == 1;
        }

        public bool TryGetValue(out MissingShard value)
        {
            value = _tag == 2 ? new MissingShard(_path) : default;
            return _tag == 2;
        }

        public bool TryGetValue(out CorruptShard value)
        {
            value = _tag == 3 ? new CorruptShard(_path) : default;
            return _tag == 3;
        }
    }

    private readonly record struct LocalShardPath(string Path);

    private readonly record struct TempShardPath(string Path);

    private readonly record struct MissingShardPath;

    private readonly record struct CorruptShardPath;

    [Union]
    private readonly struct ShardPathResult : IUnion
    {
        private readonly byte _tag;
        private readonly string? _path;

        public ShardPathResult(LocalShardPath local)
        {
            _tag = 1;
            _path = local.Path;
        }

        public ShardPathResult(TempShardPath temp)
        {
            _tag = 2;
            _path = temp.Path;
        }

        public ShardPathResult(MissingShardPath missing)
        {
            _ = missing;
            _tag = 3;
            _path = null;
        }

        public ShardPathResult(CorruptShardPath corrupt)
        {
            _ = corrupt;
            _tag = 4;
            _path = null;
        }

        public object? Value => _tag switch
        {
            1 => new LocalShardPath(_path!),
            2 => new TempShardPath(_path!),
            3 => new MissingShardPath(),
            4 => new CorruptShardPath(),
            _ => null
        };

        public bool HasValue => _tag != 0;

        public bool TryGetValue(out LocalShardPath value)
        {
            value = _tag == 1 ? new LocalShardPath(_path!) : default;
            return _tag == 1;
        }

        public bool TryGetValue(out TempShardPath value)
        {
            value = _tag == 2 ? new TempShardPath(_path!) : default;
            return _tag == 2;
        }

        public bool TryGetValue(out MissingShardPath value)
        {
            value = default;
            return _tag == 3;
        }

        public bool TryGetValue(out CorruptShardPath value)
        {
            value = default;
            return _tag == 4;
        }
    }

    private sealed record ShardReadSegment(string Path, long Length);

    private readonly record struct LocalShardTarget(string DiskId, XlDisk Disk);

    private readonly record struct RemoteShardTarget(string DiskId, ClusterNodeInfo Node);

    [Union]
    private readonly struct ShardWriteTarget : IUnion
    {
        private readonly byte _tag;
        private readonly string? _diskId;
        private readonly XlDisk? _localDisk;
        private readonly ClusterNodeInfo? _remoteNode;

        public ShardWriteTarget(LocalShardTarget local)
        {
            _tag = 1;
            _diskId = local.DiskId;
            _localDisk = local.Disk;
            _remoteNode = null;
        }

        public ShardWriteTarget(RemoteShardTarget remote)
        {
            _tag = 2;
            _diskId = remote.DiskId;
            _localDisk = null;
            _remoteNode = remote.Node;
        }

        public string DiskId => _diskId ?? string.Empty;

        public object? Value => _tag switch
        {
            1 => new LocalShardTarget(_diskId!, _localDisk!),
            2 => new RemoteShardTarget(_diskId!, _remoteNode!),
            _ => null
        };

        public bool HasValue => _tag != 0;

        public bool TryGetValue(out LocalShardTarget value)
        {
            value = _tag == 1 ? new LocalShardTarget(_diskId!, _localDisk!) : default;
            return _tag == 1;
        }

        public bool TryGetValue(out RemoteShardTarget value)
        {
            value = _tag == 2 ? new RemoteShardTarget(_diskId!, _remoteNode!) : default;
            return _tag == 2;
        }
    }

    private readonly record struct LocalFullCopyTarget(string DiskId, int SetIndex, XlDisk Disk);

    private readonly record struct RemoteFullCopyTarget(string DiskId, int SetIndex, ClusterNodeInfo Node);

    [Union]
    private readonly struct FullCopyWriteTarget : IUnion
    {
        private readonly byte _tag;
        private readonly string? _diskId;
        private readonly int _setIndex;
        private readonly XlDisk? _localDisk;
        private readonly ClusterNodeInfo? _remoteNode;

        public FullCopyWriteTarget(LocalFullCopyTarget local)
        {
            _tag = 1;
            _diskId = local.DiskId;
            _setIndex = local.SetIndex;
            _localDisk = local.Disk;
            _remoteNode = null;
        }

        public FullCopyWriteTarget(RemoteFullCopyTarget remote)
        {
            _tag = 2;
            _diskId = remote.DiskId;
            _setIndex = remote.SetIndex;
            _localDisk = null;
            _remoteNode = remote.Node;
        }

        public string DiskId => _diskId ?? string.Empty;

        public int SetIndex => _setIndex;

        public object? Value => _tag switch
        {
            1 => new LocalFullCopyTarget(_diskId!, _setIndex, _localDisk!),
            2 => new RemoteFullCopyTarget(_diskId!, _setIndex, _remoteNode!),
            _ => null
        };

        public bool HasValue => _tag != 0;

        public bool TryGetValue(out LocalFullCopyTarget value)
        {
            value = _tag == 1 ? new LocalFullCopyTarget(_diskId!, _setIndex, _localDisk!) : default;
            return _tag == 1;
        }

        public bool TryGetValue(out RemoteFullCopyTarget value)
        {
            value = _tag == 2 ? new RemoteFullCopyTarget(_diskId!, _setIndex, _remoteNode!) : default;
            return _tag == 2;
        }
    }

    private readonly record struct LocalShardFile(string Path);

    private readonly record struct TempShardFile(string Path);

    [Union]
    private readonly struct ShardFileLocation : IUnion
    {
        private readonly byte _tag;
        private readonly string? _path;

        public ShardFileLocation(LocalShardFile local)
        {
            _tag = 1;
            _path = local.Path;
        }

        public ShardFileLocation(TempShardFile temp)
        {
            _tag = 2;
            _path = temp.Path;
        }

        public string Path => _path ?? string.Empty;

        public object? Value => _tag switch
        {
            1 => new LocalShardFile(_path!),
            2 => new TempShardFile(_path!),
            _ => null
        };

        public bool HasValue => _tag != 0;

        public bool TryGetValue(out LocalShardFile value)
        {
            value = _tag == 1 ? new LocalShardFile(_path!) : default;
            return _tag == 1;
        }

        public bool TryGetValue(out TempShardFile value)
        {
            value = _tag == 2 ? new TempShardFile(_path!) : default;
            return _tag == 2;
        }
    }

    private sealed class PreparedShard(
        ShardWriteTarget target,
        XlShardManifest manifest,
        string localPath)
    {
        public ShardWriteTarget Target { get; } = target;

        public XlShardManifest Manifest { get; set; } = manifest;

        public string LocalPath { get; } = localPath;

        public bool DeleteLocalAfterUpload => Target is RemoteShardTarget;

        public bool RemoteUploaded { get; set; }
    }

    private sealed record XlErasureWriteResult(XlErasureInfo Erasure, IReadOnlyList<XlShardManifest> Shards, int FailedShardCount);

    private sealed record ResolvedErasureShard(int ShardIndex, ShardFileLocation Location);

    private sealed class XlCompositeReadStream : Stream
    {
        private readonly IReadOnlyList<ShardReadSegment> _segments;
        private readonly long _length;
        private int _segmentIndex;
        private long _segmentOffset;
        private long _position;
        private FileStream? _current;

        public XlCompositeReadStream(IReadOnlyList<ShardReadSegment> segments)
        {
            _segments = segments;
            _length = segments.Sum(segment => segment.Length);
        }

        public override bool CanRead => true;

        public override bool CanSeek => true;

        public override bool CanWrite => false;

        public override long Length => _length;

        public override long Position
        {
            get => _position;
            set => Seek(value, SeekOrigin.Begin);
        }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (count == 0)
            {
                return 0;
            }

            var totalRead = 0;
            while (count > 0 && _segmentIndex < _segments.Count)
            {
                var current = EnsureCurrentStream();
                var read = current.Read(buffer, offset, count);
                if (read == 0)
                {
                    AdvanceSegment();
                    continue;
                }

                totalRead += read;
                offset += read;
                count -= read;
                _position += read;
                _segmentOffset += read;
                if (_segmentOffset >= _segments[_segmentIndex].Length)
                {
                    AdvanceSegment();
                }

                break;
            }

            return totalRead;
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (buffer.Length == 0)
            {
                return 0;
            }

            var totalRead = 0;
            while (buffer.Length > 0 && _segmentIndex < _segments.Count)
            {
                var current = EnsureCurrentStream();
                var max = (int)Math.Min(buffer.Length, _segments[_segmentIndex].Length - _segmentOffset);
                var read = await current.ReadAsync(buffer[..max], cancellationToken);
                if (read == 0)
                {
                    AdvanceSegment();
                    continue;
                }

                totalRead += read;
                _position += read;
                _segmentOffset += read;
                if (_segmentOffset >= _segments[_segmentIndex].Length)
                {
                    AdvanceSegment();
                }

                break;
            }

            return totalRead;
        }

        public override long Seek(long offset, SeekOrigin origin)
        {
            var target = origin switch
            {
                SeekOrigin.Begin => offset,
                SeekOrigin.Current => _position + offset,
                SeekOrigin.End => _length + offset,
                _ => throw new ArgumentOutOfRangeException(nameof(origin))
            };
            if (target < 0)
            {
                throw new IOException("Cannot seek before the beginning of the stream.");
            }

            _current?.Dispose();
            _current = null;
            _position = Math.Min(target, _length);
            _segmentIndex = 0;
            _segmentOffset = 0;
            var remaining = _position;
            while (_segmentIndex < _segments.Count && remaining >= _segments[_segmentIndex].Length)
            {
                remaining -= _segments[_segmentIndex].Length;
                _segmentIndex++;
            }

            _segmentOffset = remaining;
            return _position;
        }

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _current?.Dispose();
            }

            base.Dispose(disposing);
        }

        private FileStream EnsureCurrentStream()
        {
            if (_current is not null)
            {
                return _current;
            }

            var segment = _segments[_segmentIndex];
            _current = new FileStream(segment.Path, FileMode.Open, FileAccess.Read, FileShare.Read, AdaptiveBufferSize(segment.Length), FileOptions.Asynchronous | FileOptions.SequentialScan);
            if (_segmentOffset > 0)
            {
                _current.Seek(_segmentOffset, SeekOrigin.Begin);
            }

            return _current;
        }

        private void AdvanceSegment()
        {
            _current?.Dispose();
            _current = null;
            _segmentIndex++;
            _segmentOffset = 0;
        }
    }

    /// <summary>
    /// Seekable read-only file stream that defers opening the underlying file descriptor until the first read.
    /// Allows multipart decrypt streams to validate DEKs up front without holding all part files open at once.
    /// </summary>
    private sealed class LazyFileReadStream(string path, long length) : Stream
    {
        private FileStream? _inner;
        private long _position;
        private bool _disposed;

        public override bool CanRead => !_disposed;

        public override bool CanSeek => !_disposed;

        public override bool CanWrite => false;

        public override long Length => length;

        public override long Position
        {
            get => _position;
            set => Seek(value, SeekOrigin.Begin);
        }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var stream = EnsureOpen();
            var read = stream.Read(buffer, offset, count);
            _position += read;
            return read;
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var stream = EnsureOpen();
            var read = await stream.ReadAsync(buffer, cancellationToken);
            _position += read;
            return read;
        }

        public override long Seek(long offset, SeekOrigin origin)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var target = origin switch
            {
                SeekOrigin.Begin => offset,
                SeekOrigin.Current => _position + offset,
                SeekOrigin.End => length + offset,
                _ => throw new ArgumentOutOfRangeException(nameof(origin))
            };
            if (target < 0)
            {
                throw new IOException("Cannot seek before the beginning of the stream.");
            }

            _position = Math.Min(target, length);
            if (_inner is not null)
            {
                _inner.Seek(_position, SeekOrigin.Begin);
            }

            return _position;
        }

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (!_disposed && disposing)
            {
                _disposed = true;
                _inner?.Dispose();
                _inner = null;
            }

            base.Dispose(disposing);
        }

        public override async ValueTask DisposeAsync()
        {
            if (!_disposed)
            {
                _disposed = true;
                if (_inner is not null)
                {
                    await _inner.DisposeAsync();
                    _inner = null;
                }
            }

            GC.SuppressFinalize(this);
        }

        private FileStream EnsureOpen()
        {
            if (_inner is not null)
            {
                return _inner;
            }

            _inner = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                XlStreamBufferSize,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            if (_position > 0)
            {
                _inner.Seek(_position, SeekOrigin.Begin);
            }

            return _inner;
        }
    }

    /// <summary>
    /// Seekable composite stream over multiple ordered part streams (e.g., per-part decrypting streams).
    /// Supports Range GET seeking across multipart part boundaries in O(P) / O(1) without buffering.
    /// </summary>
    private sealed class XlCompositeStream : Stream
    {
        private readonly IReadOnlyList<Stream> _parts;
        private readonly long _length;
        private int _partIndex;
        private long _partOffset;
        private long _position;
        private bool _disposed;

        public XlCompositeStream(IReadOnlyList<Stream> parts)
        {
            _parts = parts;
            _length = parts.Sum(part => part.Length);
        }

        public override bool CanRead => !_disposed;

        public override bool CanSeek => !_disposed && _parts.All(part => part.CanSeek);

        public override bool CanWrite => false;

        public override long Length => _length;

        public override long Position
        {
            get => _position;
            set => Seek(value, SeekOrigin.Begin);
        }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (count == 0)
            {
                return 0;
            }

            while (_partIndex < _parts.Count)
            {
                var current = _parts[_partIndex];
                if (current.Position != _partOffset)
                {
                    current.Seek(_partOffset, SeekOrigin.Begin);
                }

                var max = (int)Math.Min(count, current.Length - _partOffset);
                if (max <= 0)
                {
                    _partIndex++;
                    _partOffset = 0;
                    continue;
                }

                var read = current.Read(buffer, offset, max);
                if (read == 0)
                {
                    _partIndex++;
                    _partOffset = 0;
                    continue;
                }

                _position += read;
                _partOffset += read;
                if (_partOffset >= current.Length)
                {
                    _partIndex++;
                    _partOffset = 0;
                }

                return read;
            }

            return 0;
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (buffer.Length == 0)
            {
                return 0;
            }

            while (_partIndex < _parts.Count)
            {
                var current = _parts[_partIndex];
                if (current.Position != _partOffset)
                {
                    current.Seek(_partOffset, SeekOrigin.Begin);
                }

                var max = (int)Math.Min(buffer.Length, current.Length - _partOffset);
                if (max <= 0)
                {
                    _partIndex++;
                    _partOffset = 0;
                    continue;
                }

                var read = await current.ReadAsync(buffer[..max], cancellationToken);
                if (read == 0)
                {
                    _partIndex++;
                    _partOffset = 0;
                    continue;
                }

                _position += read;
                _partOffset += read;
                if (_partOffset >= current.Length)
                {
                    _partIndex++;
                    _partOffset = 0;
                }

                return read;
            }

            return 0;
        }

        public override long Seek(long offset, SeekOrigin origin)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var target = origin switch
            {
                SeekOrigin.Begin => offset,
                SeekOrigin.Current => _position + offset,
                SeekOrigin.End => _length + offset,
                _ => throw new ArgumentOutOfRangeException(nameof(origin))
            };
            if (target < 0)
            {
                throw new IOException("Cannot seek before the beginning of the stream.");
            }

            _position = Math.Min(target, _length);
            _partIndex = 0;
            var remaining = _position;
            while (_partIndex < _parts.Count && remaining >= _parts[_partIndex].Length)
            {
                remaining -= _parts[_partIndex].Length;
                _partIndex++;
            }

            _partOffset = remaining;
            if (_partIndex < _parts.Count)
            {
                _parts[_partIndex].Seek(_partOffset, SeekOrigin.Begin);
            }

            return _position;
        }

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (!_disposed && disposing)
            {
                _disposed = true;
                foreach (var part in _parts)
                {
                    part.Dispose();
                }
            }

            base.Dispose(disposing);
        }

        public override async ValueTask DisposeAsync()
        {
            if (!_disposed)
            {
                _disposed = true;
                foreach (var part in _parts)
                {
                    await part.DisposeAsync();
                }
            }

            GC.SuppressFinalize(this);
        }
    }
}
