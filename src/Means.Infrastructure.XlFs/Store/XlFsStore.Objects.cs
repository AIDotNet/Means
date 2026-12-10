using System.Security.Cryptography;
using System.Text.Json;
using Means.Core;

namespace Means.Infrastructure.XlFs;

public sealed partial class XlFsStore
{
    public async Task<IReadOnlyList<BucketInfo>> ListBucketsAsync(CancellationToken cancellationToken)
    {
        await EnsureInitializedAsync(cancellationToken);
        var rows = await Db.ScanPrefixAsync(Keys.BucketPrefix, 100_000, null, cancellationToken);
        return rows.Select(row => Deserialize<XlBucketRecord>(row.Value))
            .OrderBy(bucket => bucket.Name, StringComparer.Ordinal)
            .Select(bucket => new BucketInfo(bucket.Name, bucket.CreatedAt, bucket.TenantId))
            .ToArray();
    }

    public async Task<BucketInfo> CreateBucketAsync(string bucketName, CancellationToken cancellationToken)
    {
        await EnsureInitializedAsync(cancellationToken);
        if (await BucketExistsAsync(bucketName, cancellationToken))
        {
            throw new MeansException(MeansErrorCodes.BucketAlreadyExists, "Bucket already exists.", 409);
        }

        var bucket = new XlBucketRecord(bucketName, DateTimeOffset.UtcNow);
        await Db.PutJsonAsync(Keys.Bucket(bucketName), bucket, cancellationToken);
        return new BucketInfo(bucket.Name, bucket.CreatedAt, bucket.TenantId);
    }

    public async Task<BucketInfo?> GetBucketAsync(string bucketName, CancellationToken cancellationToken)
    {
        await EnsureInitializedAsync(cancellationToken);
        var bucket = await Db.GetJsonAsync<XlBucketRecord>(Keys.Bucket(bucketName), cancellationToken);
        return bucket is null ? null : new BucketInfo(bucket.Name, bucket.CreatedAt, bucket.TenantId);
    }

    public async Task DeleteBucketAsync(string bucketName, CancellationToken cancellationToken)
    {
        await EnsureBucketAsync(bucketName, cancellationToken);
        if ((await Db.ScanPrefixAsync(Keys.CurrentObjectPrefix(bucketName), 1, null, cancellationToken)).Count > 0
            || (await Db.ScanPrefixAsync(Keys.MultipartUploadPrefix(bucketName), 1, null, cancellationToken)).Count > 0)
        {
            throw new MeansException(MeansErrorCodes.BucketNotEmpty, "Bucket is not empty.", 409);
        }

        await Db.PutBatchAsync([
            new LogDbDelete(Keys.Bucket(bucketName)),
            new LogDbDelete(Keys.BucketEncryption(bucketName)),
            new LogDbDelete(Keys.BucketObjectLock(bucketName)),
            new LogDbDelete(Keys.BucketQuota(bucketName)),
            new LogDbDelete(Keys.BucketTenant(bucketName)),
            new LogDbDelete(Keys.BucketReplication(bucketName))
        ], cancellationToken);
    }

    public async Task<ListObjectsResult> ListObjectsAsync(
        string bucketName,
        ListObjectsOptions options,
        CancellationToken cancellationToken)
    {
        await EnsureBucketAsync(bucketName, cancellationToken);
        var maxKeys = Math.Clamp(options.MaxKeys, 1, 10_000);
        var prefix = options.Prefix ?? string.Empty;
        var dbPrefix = Keys.CurrentObjectPrefix(bucketName) + Escape(prefix);
        List<ListedObject> objects = [];
        SortedSet<string> commonPrefixes = [with(comparer: StringComparer.Ordinal)];
        string? afterKey = DecodeToken(options.ContinuationToken)
            ?? StartAfterExclusiveBound(bucketName, options.StartAfter, options.Delimiter);
        string? nextToken = null;
        // Last key or common prefix handed to the caller, which is what ListObjects (v1) returns as NextMarker.
        string? lastMarker = null;
        // Delimiter listings collapse many object keys into one CommonPrefix. Scan in batches and
        // skip past each collapsed prefix so a large folder cannot hide sibling folders.
        const int scanBatchSize = 256;

        pageLoop:
        while (objects.Count + commonPrefixes.Count < maxKeys)
        {
            var rows = await Db.ScanPrefixJsonAsync<XlObjectRecord>(dbPrefix, scanBatchSize, afterKey, cancellationToken);
            if (rows.Count == 0)
            {
                break;
            }

            foreach (var row in rows)
            {
                if (objects.Count + commonPrefixes.Count >= maxKeys)
                {
                    nextToken = afterKey is null ? null : EncodeToken(afterKey);
                    break pageLoop;
                }

                var record = row.Value;
                if (record.IsDeleteMarker)
                {
                    afterKey = row.Key;
                    continue;
                }

                if (!string.IsNullOrEmpty(options.Delimiter))
                {
                    var rest = record.Key.Length >= prefix.Length ? record.Key[prefix.Length..] : record.Key;
                    var delimiterIndex = rest.IndexOf(options.Delimiter, StringComparison.Ordinal);
                    if (delimiterIndex >= 0)
                    {
                        var commonPrefix = prefix + rest[..(delimiterIndex + options.Delimiter.Length)];
                        commonPrefixes.Add(commonPrefix);
                        lastMarker = commonPrefix;
                        // Jump past every remaining object key under this common prefix.
                        afterKey = CommonPrefixExclusiveUpperBound(bucketName, commonPrefix);
                        continue pageLoop;
                    }
                }

                objects.Add(new ListedObject(
                    record.Key,
                    record.ETag,
                    record.ContentLength,
                    record.LastModified,
                    record.ContentType,
                    NormalizeStorageClass(record.StorageClass)));
                lastMarker = record.Key;
                afterKey = row.Key;
            }

            if (rows.Count < scanBatchSize)
            {
                break;
            }
        }

        if (nextToken is null && objects.Count + commonPrefixes.Count >= maxKeys)
        {
            var peek = await Db.ScanPrefixAsync(dbPrefix, 1, afterKey, cancellationToken);
            if (peek.Count > 0)
            {
                nextToken = afterKey is null ? null : EncodeToken(afterKey);
            }
        }

        return new ListObjectsResult(
            bucketName,
            options.Prefix,
            options.Delimiter,
            objects.Count + commonPrefixes.Count,
            nextToken is not null,
            nextToken,
            objects,
            commonPrefixes.ToArray(),
            maxKeys,
            nextToken is not null ? lastMarker : null);
    }

    private static string CommonPrefixExclusiveUpperBound(string bucketName, string commonPrefix)
    {
        // Hex encoding preserves lexicographic order, so appending U+FFFF yields an exclusive upper bound
        // for every object key that starts with the common prefix.
        return Keys.CurrentObjectPrefix(bucketName) + Escape(commonPrefix) + '\uffff';
    }

    private static string? StartAfterExclusiveBound(string bucketName, string? startAfter, string? delimiter)
    {
        if (string.IsNullOrEmpty(startAfter))
        {
            return null;
        }

        // A marker naming an already-returned common prefix must skip that whole prefix range.
        // Resuming immediately after the prefix string itself would re-collapse it into the same
        // CommonPrefix on every page and never advance.
        return !string.IsNullOrEmpty(delimiter) && startAfter.EndsWith(delimiter, StringComparison.Ordinal)
            ? CommonPrefixExclusiveUpperBound(bucketName, startAfter)
            : Keys.CurrentObject(bucketName, startAfter);
    }

    public async Task<ListObjectVersionsResult> ListObjectVersionsAsync(
        string bucketName,
        ListObjectVersionsOptions options,
        CancellationToken cancellationToken)
    {
        await EnsureBucketAsync(bucketName, cancellationToken);
        var maxKeys = Math.Clamp(options.MaxKeys, 1, 1000);
        var prefix = options.Prefix ?? string.Empty;
        var dbPrefix = Keys.VersionPrefix(bucketName) + Escape(prefix);
        var rows = await Db.ScanPrefixAsync(dbPrefix, 100_000, null, cancellationToken);
        var page = ApplyVersionMarker(
                rows.Select(row => Deserialize<XlObjectRecord>(row.Value))
                    .GroupBy(record => record.Key, StringComparer.Ordinal)
                    .OrderBy(group => group.Key, StringComparer.Ordinal)
                    .SelectMany(group => group.OrderByDescending(record => record.LastModified)),
                options.KeyMarker,
                options.VersionIdMarker)
            .Take(maxKeys + 1)
            .ToList();

        SortedSet<string> commonPrefixes = [with(comparer: StringComparer.Ordinal)];
        List<XlObjectRecord> visiblePage = [with(capacity: maxKeys)];
        foreach (var record in page)
        {
            if (visiblePage.Count + commonPrefixes.Count >= maxKeys)
            {
                break;
            }

            if (!string.IsNullOrEmpty(options.Delimiter))
            {
                var rest = record.Key.Length >= prefix.Length ? record.Key[prefix.Length..] : record.Key;
                var delimiterIndex = rest.IndexOf(options.Delimiter, StringComparison.Ordinal);
                if (delimiterIndex >= 0)
                {
                    commonPrefixes.Add(prefix + rest[..(delimiterIndex + options.Delimiter.Length)]);
                    continue;
                }
            }

            visiblePage.Add(record);
        }

        var visible = visiblePage.ToArray();
        Dictionary<string, string> current = [with(comparer: StringComparer.Ordinal)];
        foreach (var key in visible.Select(row => row.Key).Distinct(StringComparer.Ordinal))
        {
            var currentRecord = await Db.GetJsonAsync<XlObjectRecord>(Keys.CurrentObject(bucketName, key), cancellationToken);
            if (currentRecord is not null && !string.IsNullOrWhiteSpace(currentRecord.VersionId))
            {
                current[key] = currentRecord.VersionId;
            }
        }

        var isTruncated = page.Count > maxKeys;
        var lastReturned = visible.LastOrDefault();
        return new ListObjectVersionsResult(
            bucketName,
            options.Prefix,
            options.Delimiter,
            options.KeyMarker,
            options.VersionIdMarker,
            maxKeys,
            isTruncated,
            isTruncated ? lastReturned?.Key : null,
            isTruncated ? lastReturned?.VersionId : null,
            visible.Select(row => new ListedObjectVersion(
                row.Key,
                row.VersionId,
                current.TryGetValue(row.Key, out var latest) && latest == row.VersionId,
                row.IsDeleteMarker,
                row.ETag,
                row.ContentLength,
                row.LastModified,
                NormalizeStorageClass(row.StorageClass))).ToArray(),
            commonPrefixes.ToArray());
    }

    private static IEnumerable<XlObjectRecord> ApplyVersionMarker(
        IEnumerable<XlObjectRecord> records,
        string? keyMarker,
        string? versionIdMarker)
    {
        if (string.IsNullOrWhiteSpace(keyMarker))
        {
            foreach (var record in records)
            {
                yield return record;
            }

            yield break;
        }

        var markerSeen = false;
        foreach (var record in records)
        {
            var keyComparison = string.CompareOrdinal(record.Key, keyMarker);
            if (keyComparison < 0)
            {
                continue;
            }

            if (keyComparison > 0)
            {
                yield return record;
                continue;
            }

            if (string.IsNullOrWhiteSpace(versionIdMarker))
            {
                continue;
            }

            if (markerSeen)
            {
                yield return record;
                continue;
            }

            if (string.Equals(record.VersionId, versionIdMarker, StringComparison.Ordinal))
            {
                markerSeen = true;
            }
        }
    }

    public async Task<ObjectInfo> PutObjectAsync(PutObjectRequest request, CancellationToken cancellationToken)
    {
        await EnsureBucketAsync(request.BucketName, cancellationToken);
        var encryptionTarget = await ResolveEncryptionTargetAsync(
            request.BucketName,
            request.ServerSideEncryption,
            request.KmsKeyId,
            cancellationToken);
        var storageClass = _storageClassPolicy.ValidateOrDefault(request.StorageClass);
        await ValidateExplicitObjectLockAsync(request.BucketName, request.Retention, request.LegalHold, cancellationToken);
        var objectId = Guid.NewGuid().ToString("N");
        var contentType = string.IsNullOrWhiteSpace(request.ContentType) ? "application/octet-stream" : request.ContentType;
        var normalizedMetadata = NormalizeMetadata(request.Metadata);

        // Fast path for unencrypted objects <= 2 MiB: hash, EC-encode, and write shards directly
        // from a pooled memory buffer with zero .put.tmp disk I/O and zero shard re-reads.
        if (encryptionTarget is not ConfiguredEncryption configured)
        {
            var buffered = await TryReadUpToInMemoryLimitAsync(request.Content, InMemoryObjectThresholdBytes, cancellationToken);
            if (buffered.FitInMemory)
            {
                try
                {
                    var span = buffered.Buffer.AsSpan(0, buffered.Length);
                    Span<byte> md5Bytes = stackalloc byte[16];
                    Span<byte> sha256Bytes = stackalloc byte[32];
                    MD5.HashData(span, md5Bytes);
                    SHA256.HashData(span, sha256Bytes);
                    var etag = Convert.ToHexStringLower(md5Bytes);
                    var checksum = Convert.ToHexStringLower(sha256Bytes);
                    return await CommitObjectFromMemoryAsync(
                        request.BucketName,
                        request.Key,
                        objectId,
                        buffered.Buffer.AsMemory(0, buffered.Length),
                        etag,
                        checksum,
                        contentType,
                        normalizedMetadata,
                        request.CacheControl,
                        request.ContentDisposition,
                        storageClass,
                        request.Retention,
                        request.LegalHold,
                        request.TenantId,
                        request.Tags,
                        request.IsReplica,
                        cancellationToken);
                }
                finally
                {
                    if (buffered.Buffer.Length > 0)
                    {
                        System.Buffers.ArrayPool<byte>.Shared.Return(buffered.Buffer);
                    }
                }
            }

            // Stream exceeded 2 MiB: spill buffered prefix + remaining stream into temp file seamlessly.
            var spillTempPath = TempPath(objectId + ".put.tmp");
            Directory.CreateDirectory(Path.GetDirectoryName(spillTempPath)!);
            try
            {
                (string ETag, string ChecksumSha256, long Length) hash;
                try
                {
                    hash = await WriteTempObjectWithPrefixAsync(
                        buffered.Buffer.AsMemory(0, buffered.Length),
                        request.Content,
                        spillTempPath,
                        cancellationToken);
                }
                finally
                {
                    if (buffered.Buffer.Length > 0)
                    {
                        System.Buffers.ArrayPool<byte>.Shared.Return(buffered.Buffer);
                    }
                }

                return await CommitObjectFromFileAsync(
                    request.BucketName,
                    request.Key,
                    objectId,
                    spillTempPath,
                    hash.ETag,
                    hash.ChecksumSha256,
                    hash.Length,
                    hash.Length,
                    contentType,
                    normalizedMetadata,
                    request.CacheControl,
                    request.ContentDisposition,
                    encryption: null,
                    storageClass,
                    request.Retention,
                    request.LegalHold,
                    request.TenantId,
                    request.Tags,
                    request.IsReplica,
                    cancellationToken);
            }
            finally
            {
                DeleteFileQuietly(spillTempPath);
            }
        }

        var tempPath = TempPath(objectId + ".put.tmp");
        Directory.CreateDirectory(Path.GetDirectoryName(tempPath)!);
        try
        {
            var encrypted = await WriteEncryptedTempObjectAsync(
                request.Content,
                tempPath,
                configured.Spec,
                cancellationToken);

            return await CommitObjectFromFileAsync(
                request.BucketName,
                request.Key,
                objectId,
                tempPath,
                encrypted.PlaintextETag,
                encrypted.CiphertextSha256,
                encrypted.Metadata.PlaintextLength,
                encrypted.Metadata.CiphertextLength,
                contentType,
                normalizedMetadata,
                request.CacheControl,
                request.ContentDisposition,
                encrypted.Metadata,
                storageClass,
                request.Retention,
                request.LegalHold,
                request.TenantId,
                request.Tags,
                request.IsReplica,
                cancellationToken);
        }
        finally
        {
            DeleteFileQuietly(tempPath);
        }
    }

    private readonly record struct BufferedPayload(byte[] Buffer, int Length, bool FitInMemory);

    private static async Task<BufferedPayload> TryReadUpToInMemoryLimitAsync(
        Stream input,
        int limitBytes,
        CancellationToken cancellationToken)
    {
        var initialCapacity = input.CanSeek && input.Length >= 0 && input.Length <= limitBytes
            ? (int)input.Length
            : 64 * 1024;
        if (initialCapacity == 0 && input.CanSeek && input.Length == 0)
        {
            return new BufferedPayload([], 0, FitInMemory: true);
        }

        var buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(Math.Max(4096, initialCapacity));
        var total = 0;
        try
        {
            while (true)
            {
                if (total == buffer.Length)
                {
                    if (total > limitBytes)
                    {
                        return new BufferedPayload(buffer, total, FitInMemory: false);
                    }

                    var nextSize = Math.Min(limitBytes + 1, buffer.Length * 2);
                    var grown = System.Buffers.ArrayPool<byte>.Shared.Rent(nextSize);
                    buffer.AsSpan(0, total).CopyTo(grown);
                    System.Buffers.ArrayPool<byte>.Shared.Return(buffer);
                    buffer = grown;
                }

                var maxToRead = Math.Min(buffer.Length - total, (limitBytes + 1) - total);
                var read = await input.ReadAsync(buffer.AsMemory(total, maxToRead), cancellationToken);
                if (read == 0)
                {
                    return new BufferedPayload(buffer, total, FitInMemory: true);
                }

                total += read;
                if (total > limitBytes)
                {
                    return new BufferedPayload(buffer, total, FitInMemory: false);
                }
            }
        }
        catch
        {
            System.Buffers.ArrayPool<byte>.Shared.Return(buffer);
            throw;
        }
    }

    private async Task<(string ETag, string ChecksumSha256, long Length)> WriteTempObjectWithPrefixAsync(
        ReadOnlyMemory<byte> prefix,
        Stream input,
        string path,
        CancellationToken cancellationToken)
    {
        await using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, XlStreamBufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan);
        using var md5 = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
        using var sha256 = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        long length = 0;
        if (prefix.Length > 0)
        {
            await output.WriteAsync(prefix, cancellationToken);
            md5.AppendData(prefix.Span);
            sha256.AppendData(prefix.Span);
            length += prefix.Length;
        }

        var buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(XlStreamBufferSize);
        try
        {
            int read;
            while ((read = await input.ReadAsync(buffer.AsMemory(0, XlStreamBufferSize), cancellationToken)) > 0)
            {
                await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                md5.AppendData(buffer.AsSpan(0, read));
                sha256.AppendData(buffer.AsSpan(0, read));
                length += read;
            }

            return (
                Convert.ToHexStringLower(md5.GetHashAndReset()),
                Convert.ToHexStringLower(sha256.GetHashAndReset()),
                length);
        }
        finally
        {
            System.Buffers.ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    public Task<ObjectData> GetObjectAsync(string bucketName, string key, CancellationToken cancellationToken)
    {
        return GetObjectAsync(bucketName, key, null, cancellationToken);
    }

    public async Task<ObjectData> GetObjectAsync(string bucketName, string key, string? versionId, CancellationToken cancellationToken)
    {
        var info = await HeadObjectAsync(bucketName, key, versionId, cancellationToken);
        var manifest = await ReadManifestAsync(info, cancellationToken);
        var isEncrypted = manifest.Encryption is not null || manifest.Parts.Any(part => part.Encryption is not null);
        switch (XlStorageLayout.From(manifest))
        {
            case ReedSolomonLayout:
            {
                if (!isEncrypted)
                {
                    return new ObjectData(info, await OpenErasureCodedObjectAsync(info, manifest, cancellationToken));
                }

                if (manifest.Parts.Count == 1)
                {
                    var partEncryption = manifest.Parts[0].Encryption ?? manifest.Encryption!;
                    var cipherStream = await OpenErasureCodedObjectAsync(info, manifest, cancellationToken);
                    try
                    {
                        var decrypted = await EncryptionProvider.CreateDecryptStreamAsync(
                            cipherStream,
                            partEncryption,
                            leaveOpen: false,
                            cancellationToken);
                        return new ObjectData(info, decrypted);
                    }
                    catch
                    {
                        await cipherStream.DisposeAsync();
                        throw;
                    }
                }

                return new ObjectData(info, await OpenEncryptedErasureCodedMultipartObjectAsync(info, manifest, cancellationToken));
            }
            case FullCopyLayout:
                break;
        }

        if (manifest.Parts.Count == 1)
        {
            foreach (var shard in manifest.Parts[0].Shards.OrderBy(shard => shard.SetIndex))
            {
                switch (await TryOpenReadableShardAsync(shard, cancellationToken))
                {
                    case CorruptShard:
                        await QueueHealAsync(info, "ShardChecksumMismatch", cancellationToken);
                        continue;
                    case MissingShard:
                    case null:
                        continue;
                    case OpenedShard opened:
                    {
                        if (!isEncrypted)
                        {
                            return new ObjectData(info, opened.Stream, opened.Path);
                        }

                        var partEncryption = manifest.Parts[0].Encryption ?? manifest.Encryption!;
                        try
                        {
                            var decrypted = await EncryptionProvider.CreateDecryptStreamAsync(
                                opened.Stream,
                                partEncryption,
                                leaveOpen: false,
                                cancellationToken);
                            return new ObjectData(info, decrypted);
                        }
                        catch
                        {
                            await opened.Stream.DisposeAsync();
                            throw;
                        }
                    }
                }
            }

            await QueueHealAsync(info, "NoReadableShard", cancellationToken);
            throw new MeansException(MeansErrorCodes.NoSuchKey, "Object content is missing.", 404);
        }

        List<ShardReadSegment> segments = [with(capacity: manifest.Parts.Count)];
        var orderedParts = manifest.Parts.OrderBy(part => part.PartNumber).ToArray();
        partLoop:
        foreach (var part in orderedParts)
        {
            foreach (var shard in part.Shards.OrderBy(shard => shard.SetIndex))
            {
                switch (await TryResolveReadableShardPathAsync(shard, cancellationToken))
                {
                    case CorruptShardPath:
                        await QueueHealAsync(info, "ShardChecksumMismatch", cancellationToken);
                        continue;
                    case LocalShardPath local:
                        segments.Add(new ShardReadSegment(local.Path, part.Size));
                        continue partLoop;
                    case TempShardPath temp:
                        segments.Add(new ShardReadSegment(temp.Path, part.Size));
                        continue partLoop;
                    case MissingShardPath:
                    case null:
                        continue;
                }
            }

            await QueueHealAsync(info, "NoReadableMultipartPartShard", cancellationToken);
            throw new MeansException(MeansErrorCodes.NoSuchKey, "Object content is missing.", 404);
        }

        if (!isEncrypted)
        {
            return new ObjectData(info, new XlCompositeReadStream(segments));
        }

        List<Stream> partStreams = [with(capacity: orderedParts.Length)];
        try
        {
            for (var index = 0; index < orderedParts.Length; index++)
            {
                var part = orderedParts[index];
                var segment = segments[index];
                Stream baseStream = new LazyFileReadStream(segment.Path, segment.Length);
                if (part.Encryption is not null)
                {
                    try
                    {
                        baseStream = await EncryptionProvider.CreateDecryptStreamAsync(
                            baseStream,
                            part.Encryption,
                            leaveOpen: false,
                            cancellationToken);
                    }
                    catch
                    {
                        await baseStream.DisposeAsync();
                        throw;
                    }
                }

                partStreams.Add(baseStream);
            }

            return new ObjectData(info, new XlCompositeStream(partStreams));
        }
        catch
        {
            foreach (var stream in partStreams)
            {
                await stream.DisposeAsync();
            }

            throw;
        }
    }

    public Task<ObjectInfo> HeadObjectAsync(string bucketName, string key, CancellationToken cancellationToken)
    {
        return HeadObjectAsync(bucketName, key, null, cancellationToken);
    }

    public async Task<ObjectInfo> HeadObjectAsync(string bucketName, string key, string? versionId, CancellationToken cancellationToken)
    {
        await EnsureBucketAsync(bucketName, cancellationToken);
        var record = string.IsNullOrWhiteSpace(versionId)
            ? await Db.GetJsonAsync<XlObjectRecord>(Keys.CurrentObject(bucketName, key), cancellationToken)
            : await Db.GetJsonAsync<XlObjectRecord>(Keys.Version(bucketName, key, versionId), cancellationToken);
        if (record is null || record.IsDeleteMarker)
        {
            throw new MeansException(string.IsNullOrWhiteSpace(versionId) ? MeansErrorCodes.NoSuchKey : MeansErrorCodes.NoSuchVersion, "Object does not exist.", 404);
        }

        var replicationStatus = await Db.GetJsonAsync<ObjectReplicationStatus>(
            Keys.ReplicationStatus(record.BucketName, record.Key, record.VersionId),
            cancellationToken);
        return ToObjectInfo(record, replicationStatus?.Status);
    }

    public async Task DeleteObjectAsync(string bucketName, string key, CancellationToken cancellationToken)
    {
        _ = await DeleteObjectAsync(bucketName, key, null, bypassGovernanceRetention: false, cancellationToken);
    }

    public Task<DeleteObjectResult> DeleteObjectAsync(string bucketName, string key, string? versionId, CancellationToken cancellationToken)
    {
        return DeleteObjectAsync(bucketName, key, versionId, bypassGovernanceRetention: false, cancellationToken);
    }

    public Task<DeleteObjectResult> DeleteObjectAsync(
        string bucketName,
        string key,
        string? versionId,
        bool bypassGovernanceRetention,
        CancellationToken cancellationToken)
    {
        return DeleteObjectInternalAsync(bucketName, key, versionId, isReplica: false, cancellationToken, bypassGovernanceRetention);
    }

    private async Task<DeleteObjectResult> DeleteObjectInternalAsync(
        string bucketName,
        string key,
        string? versionId,
        bool isReplica,
        CancellationToken cancellationToken,
        bool bypassGovernanceRetention = false)
    {
        await EnsureBucketAsync(bucketName, cancellationToken);
        if (!string.IsNullOrWhiteSpace(versionId))
        {
            var record = await Db.GetJsonAsync<XlObjectRecord>(Keys.Version(bucketName, key, versionId), cancellationToken)
                ?? throw new MeansException(MeansErrorCodes.NoSuchVersion, "Object version does not exist.", 404);
            if (!record.IsDeleteMarker)
            {
                await EnsureCanDeleteVersionAsync(bucketName, key, versionId, bypassGovernanceRetention, cancellationToken);
            }

            var current = await Db.GetJsonAsync<XlObjectRecord>(Keys.CurrentObject(bucketName, key), cancellationToken);
            List<LogDbMutation> mutations =
            [
                new LogDbDelete(Keys.Version(bucketName, key, versionId)),
                new LogDbDelete(Keys.ObjectRetention(bucketName, key, versionId)),
                new LogDbDelete(Keys.ObjectLegalHold(bucketName, key, versionId))
            ];
            if (current?.VersionId == versionId)
            {
                var replacement = await FindLatestObjectVersionAsync(bucketName, key, versionId, cancellationToken);
                mutations.Add(
                    replacement is null
                        ? new LogDbDelete(Keys.CurrentObject(bucketName, key))
                        : new LogDbPut(Keys.CurrentObject(bucketName, key), Serialize(replacement)));
            }

            await Db.PutBatchAsync(mutations, cancellationToken);

            if (!record.IsDeleteMarker)
            {
                await DeleteObjectFilesQuietlyAsync(record, CancellationToken.None);
            }

            return new DeleteObjectResult(bucketName, key, versionId, record.IsDeleteMarker);
        }

        var versioningStatus = await GetBucketVersioningStatusAsync(bucketName, cancellationToken);
        if (string.Equals(versioningStatus, BucketVersioningStatuses.Enabled, StringComparison.Ordinal))
        {
            var existingBeforeMarker = await Db.GetJsonAsync<XlObjectRecord>(Keys.CurrentObject(bucketName, key), cancellationToken);
            var existingBeforeMarkerProtected = existingBeforeMarker is not null
                && await IsProtectedVersionRecordAsync(existingBeforeMarker, cancellationToken);
            var markerId = Guid.NewGuid().ToString("N");
            var now = DateTimeOffset.UtcNow;
            var markerClock = NextWriteClock();
            var marker = new XlObjectRecord(bucketName, key, markerId, markerId, string.Empty, 0, "application/octet-stream", now, true, new Dictionary<string, string>(), new Dictionary<string, string>(), null, null, WriteClock: markerClock, PoolId: CurrentPoolId());
            await Db.PutBatchAsync([
                new LogDbPut(Keys.Version(bucketName, key, markerId), Serialize(marker)),
                new LogDbPut(Keys.CurrentObject(bucketName, key), Serialize(marker))
            ], cancellationToken);
            if (existingBeforeMarker is not null && !existingBeforeMarker.IsDeleteMarker && !existingBeforeMarkerProtected)
            {
                await DeleteObjectFilesQuietlyAsync(existingBeforeMarker, CancellationToken.None);
            }

            if (isReplica)
            {
                await RecordReplicaStatusAsync(bucketName, key, markerId, now, cancellationToken);
            }
            else
            {
                await EnqueueMatchingReplicationTasksAsync(
                    bucketName,
                    key,
                    markerId,
                    tags: null,
                    isDeleteMarker: true,
                    now,
                    deduplicateExistingRuleTasks: false,
                    cancellationToken);
            }

            return new DeleteObjectResult(bucketName, key, markerId, true);
        }

        var existing = await Db.GetJsonAsync<XlObjectRecord>(Keys.CurrentObject(bucketName, key), cancellationToken);
        var existingIsProtectedVersion = existing is not null
            && await IsProtectedVersionRecordAsync(existing, cancellationToken);
        var isSuspended = string.Equals(versioningStatus, BucketVersioningStatuses.Suspended, StringComparison.Ordinal);
        List<LogDbMutation> deleteMutations = [new LogDbDelete(Keys.CurrentObject(bucketName, key))];
        if (existing is not null && !isSuspended && !string.IsNullOrWhiteSpace(existing.VersionId))
        {
            deleteMutations.Add(new LogDbDelete(Keys.Version(bucketName, key, existing.VersionId)));
        }

        await Db.PutBatchAsync(deleteMutations, cancellationToken);
        if (existing is not null
            && !existing.IsDeleteMarker
            && (!isSuspended || !existingIsProtectedVersion))
        {
            await DeleteObjectFilesQuietlyAsync(existing, CancellationToken.None);
        }

        return new DeleteObjectResult(bucketName, key, null, false);
    }

    public Task<BatchDeleteResult> DeleteObjectsAsync(
        string bucketName,
        IReadOnlyList<BatchDeleteObjectIdentifier> objects,
        CancellationToken cancellationToken)
    {
        return DeleteObjectsAsync(bucketName, objects, bypassGovernanceRetention: false, cancellationToken);
    }

    public async Task<BatchDeleteResult> DeleteObjectsAsync(
        string bucketName,
        IReadOnlyList<BatchDeleteObjectIdentifier> objects,
        bool bypassGovernanceRetention,
        CancellationToken cancellationToken)
    {
        await EnsureBucketAsync(bucketName, cancellationToken);
        List<DeleteObjectResult> deleted = [with(capacity: objects.Count)];
        List<BatchDeleteError> errors = [];
        if (objects.Count == 0)
        {
            return new BatchDeleteResult(bucketName, deleted, errors);
        }

        var versioningStatus = await GetBucketVersioningStatusAsync(bucketName, cancellationToken);
        if (!string.Equals(versioningStatus, BucketVersioningStatuses.Enabled, StringComparison.Ordinal))
        {
            var isSuspended = string.Equals(versioningStatus, BucketVersioningStatuses.Suspended, StringComparison.Ordinal);
            List<LogDbMutation> batchMutations = [with(capacity: objects.Count * 2)];
            List<XlObjectRecord> filesToDelete = [with(capacity: objects.Count)];
            List<BatchDeleteObjectIdentifier> versionedItems = [];

            foreach (var identifier in objects)
            {
                if (!string.IsNullOrWhiteSpace(identifier.VersionId))
                {
                    versionedItems.Add(identifier);
                    continue;
                }

                var existing = await Db.GetJsonAsync<XlObjectRecord>(Keys.CurrentObject(bucketName, identifier.Key), cancellationToken);
                var existingIsProtectedVersion = existing is not null
                    && await IsProtectedVersionRecordAsync(existing, cancellationToken);
                batchMutations.Add(new LogDbDelete(Keys.CurrentObject(bucketName, identifier.Key)));
                if (existing is not null && !isSuspended && !string.IsNullOrWhiteSpace(existing.VersionId))
                {
                    batchMutations.Add(new LogDbDelete(Keys.Version(bucketName, identifier.Key, existing.VersionId)));
                }

                if (existing is not null
                    && !existing.IsDeleteMarker
                    && (!isSuspended || !existingIsProtectedVersion))
                {
                    filesToDelete.Add(existing);
                }

                deleted.Add(new DeleteObjectResult(bucketName, identifier.Key, null, false));
            }

            if (batchMutations.Count > 0)
            {
                await Db.PutBatchAsync(batchMutations, cancellationToken);
            }

            if (filesToDelete.Count > 0)
            {
                await Parallel.ForEachAsync(
                    filesToDelete,
                    new ParallelOptions
                    {
                        CancellationToken = CancellationToken.None,
                        MaxDegreeOfParallelism = ShardTransferMaxConcurrency
                    },
                    async (record, token) => await DeleteObjectFilesQuietlyAsync(record, token));
            }

            foreach (var identifier in versionedItems)
            {
                try
                {
                    var result = await DeleteObjectAsync(bucketName, identifier.Key, identifier.VersionId, bypassGovernanceRetention, cancellationToken);
                    deleted.Add(result);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (MeansException ex) when (ex.StatusCode == 404)
                {
                    deleted.Add(new DeleteObjectResult(bucketName, identifier.Key, identifier.VersionId, false));
                }
                catch (Exception ex)
                {
                    errors.Add(new BatchDeleteError(identifier.Key, identifier.VersionId, ex is MeansException me ? me.Code : "InternalError", ex.Message));
                }
            }

            return new BatchDeleteResult(bucketName, deleted, errors);
        }

        foreach (var identifier in objects)
        {
            try
            {
                var result = await DeleteObjectAsync(bucketName, identifier.Key, identifier.VersionId, bypassGovernanceRetention, cancellationToken);
                deleted.Add(result);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (MeansException ex) when (ex.StatusCode == 404)
            {
                deleted.Add(new DeleteObjectResult(bucketName, identifier.Key, identifier.VersionId, false));
            }
            catch (Exception ex)
            {
                errors.Add(new BatchDeleteError(identifier.Key, identifier.VersionId, ex is MeansException me ? me.Code : "InternalError", ex.Message));
            }
        }

        return new BatchDeleteResult(bucketName, deleted, errors);
    }

    public async Task<ObjectInfo> CopyObjectAsync(CopyObjectRequest request, CancellationToken cancellationToken)
    {
        var storageClass = _storageClassPolicy.ValidateOrDefault(request.StorageClass);
        await EnsureBucketAsync(request.DestinationBucket, cancellationToken);
        await ValidateExplicitObjectLockAsync(request.DestinationBucket, request.Retention, request.LegalHold, cancellationToken);
        await using var source = await GetObjectAsync(request.SourceBucket, request.SourceKey, request.SourceVersionId, cancellationToken);
        var sourceTags = await GetObjectTaggingAsync(request.SourceBucket, request.SourceKey, request.SourceVersionId, cancellationToken);
        var replace = string.Equals(request.MetadataDirective, CopyMetadataDirectives.Replace, StringComparison.OrdinalIgnoreCase);
        return await PutObjectAsync(new PutObjectRequest(
            request.DestinationBucket,
            request.DestinationKey,
            source.Content,
            string.IsNullOrWhiteSpace(request.ContentType) ? source.Info.ContentType : request.ContentType,
            replace ? request.Metadata : source.Info.Metadata,
            replace ? request.CacheControl : request.CacheControl ?? source.Info.CacheControl,
            replace ? request.ContentDisposition : request.ContentDisposition ?? source.Info.ContentDisposition,
            IdempotencyKey: null,
            ServerSideEncryption: request.ServerSideEncryption,
            KmsKeyId: request.KmsKeyId,
            StorageClass: storageClass,
            Retention: request.Retention,
            LegalHold: request.LegalHold,
            TenantId: request.TenantId,
            Tags: sourceTags.Tags), cancellationToken);
    }

    private async Task<ObjectInfo> CommitObjectFromMemoryAsync(
        string bucketName,
        string key,
        string objectId,
        ReadOnlyMemory<byte> payload,
        string etag,
        string checksum,
        string contentType,
        IReadOnlyDictionary<string, string> metadata,
        string? cacheControl,
        string? contentDisposition,
        string storageClass,
        ObjectRetention? explicitRetention,
        ObjectLegalHold? explicitLegalHold,
        string? tenantId,
        IReadOnlyDictionary<string, string>? tags,
        bool isReplica,
        CancellationToken cancellationToken)
    {
        var length = payload.Length;
        var versioningStatus = await GetBucketVersioningStatusAsync(bucketName, cancellationToken);
        var isVersioned = string.Equals(versioningStatus, BucketVersioningStatuses.Enabled, StringComparison.Ordinal);
        var existing = await Db.GetJsonAsync<XlObjectRecord>(Keys.CurrentObject(bucketName, key), cancellationToken);

        await EnforceWriteQuotaAsync(bucketName, length, existing, isVersioned, tenantId, cancellationToken);

        var now = DateTimeOffset.UtcNow;
        var (resolvedRetention, resolvedLegalHold) = await ResolveInitialObjectLockAsync(
            bucketName,
            explicitRetention,
            explicitLegalHold,
            now,
            cancellationToken);

        var erasureWrite = await TryWriteErasureCodedShardsFromMemoryAsync(
            bucketName,
            objectId,
            payload,
            cancellationToken);
        var shards = erasureWrite?.Shards
            ?? await WriteFullCopyShardsFromMemoryAsync(
                bucketName,
                key,
                objectId,
                payload,
                setIndex => ObjectRelativePath(bucketName, objectId, setIndex),
                checksum,
                "Insufficient online disks for write quorum.",
                cancellationToken);

        return await FinalizeCommittedObjectAsync(
            bucketName,
            key,
            objectId,
            etag,
            checksum,
            length,
            length,
            contentType,
            metadata,
            cacheControl,
            contentDisposition,
            encryption: null,
            storageClass,
            resolvedRetention,
            resolvedLegalHold,
            tags,
            isReplica,
            isVersioned,
            existing,
            now,
            erasureWrite,
            shards,
            cancellationToken);
    }

    private async Task<ObjectInfo> CommitObjectFromFileAsync(
        string bucketName,
        string key,
        string objectId,
        string sourcePath,
        string etag,
        string checksum,
        long plaintextLength,
        long storedLength,
        string contentType,
        IReadOnlyDictionary<string, string> metadata,
        string? cacheControl,
        string? contentDisposition,
        ObjectEncryptionMetadata? encryption,
        string storageClass,
        ObjectRetention? explicitRetention,
        ObjectLegalHold? explicitLegalHold,
        string? tenantId,
        IReadOnlyDictionary<string, string>? tags,
        bool isReplica,
        CancellationToken cancellationToken)
    {
        var versioningStatus = await GetBucketVersioningStatusAsync(bucketName, cancellationToken);
        var isVersioned = string.Equals(versioningStatus, BucketVersioningStatuses.Enabled, StringComparison.Ordinal);
        var existing = await Db.GetJsonAsync<XlObjectRecord>(Keys.CurrentObject(bucketName, key), cancellationToken);

        await EnforceWriteQuotaAsync(bucketName, plaintextLength, existing, isVersioned, tenantId, cancellationToken);

        var now = DateTimeOffset.UtcNow;
        var (resolvedRetention, resolvedLegalHold) = await ResolveInitialObjectLockAsync(
            bucketName,
            explicitRetention,
            explicitLegalHold,
            now,
            cancellationToken);

        var erasureWrite = await TryWriteErasureCodedShardsAsync(
            bucketName,
            objectId,
            sourcePath,
            storedLength,
            cancellationToken);
        var shards = erasureWrite?.Shards
            ?? await WriteFullCopyShardsAsync(
                bucketName,
                key,
                objectId,
                sourcePath,
                setIndex => ObjectRelativePath(bucketName, objectId, setIndex),
                storedLength,
                checksum,
                "Insufficient online disks for write quorum.",
                cancellationToken);

        return await FinalizeCommittedObjectAsync(
            bucketName,
            key,
            objectId,
            etag,
            checksum,
            plaintextLength,
            storedLength,
            contentType,
            metadata,
            cacheControl,
            contentDisposition,
            encryption,
            storageClass,
            resolvedRetention,
            resolvedLegalHold,
            tags,
            isReplica,
            isVersioned,
            existing,
            now,
            erasureWrite,
            shards,
            cancellationToken);
    }

    private async Task<ObjectInfo> FinalizeCommittedObjectAsync(
        string bucketName,
        string key,
        string objectId,
        string etag,
        string checksum,
        long plaintextLength,
        long storedLength,
        string contentType,
        IReadOnlyDictionary<string, string> metadata,
        string? cacheControl,
        string? contentDisposition,
        ObjectEncryptionMetadata? encryption,
        string storageClass,
        ObjectRetention? resolvedRetention,
        ObjectLegalHold? resolvedLegalHold,
        IReadOnlyDictionary<string, string>? tags,
        bool isReplica,
        bool isVersioned,
        XlObjectRecord? existing,
        DateTimeOffset now,
        XlErasureWriteResult? erasureWrite,
        IReadOnlyList<XlShardManifest> shards,
        CancellationToken cancellationToken)
    {
        var versionId = isVersioned ? objectId : string.Empty;
        IReadOnlyDictionary<string, string> normalizedTags = tags is { Count: > 0 }
            ? NormalizeMetadata(tags)
            : EmptyCaseInsensitiveMetadata;

        var writeClock = NextWriteClock();
        var poolId = CurrentPoolId();
        var record = new XlObjectRecord(
            bucketName,
            key,
            versionId,
            objectId,
            etag,
            plaintextLength,
            contentType,
            now,
            false,
            metadata,
            normalizedTags,
            cacheControl,
            contentDisposition,
            encryption,
            storageClass,
            writeClock,
            poolId);
        var manifest = new XlObjectManifest(
            FormatVersion,
            bucketName,
            key,
            versionId,
            objectId,
            etag,
            plaintextLength,
            contentType,
            now,
            false,
            erasureWrite?.Erasure ?? new XlErasureInfo(XlStorageLayout.FullCopyAlgorithm, Math.Max(1, _options.ErasureDataShards), Math.Max(0, _options.ErasureParityShards), 128 * 1024, WriteQuorum, ReadQuorum),
            [new XlPartManifest(1, "part.0", storedLength, etag, checksum, shards, encryption)],
            metadata,
            normalizedTags,
            cacheControl,
            contentDisposition,
            encryption,
            storageClass,
            writeClock,
            poolId);
        try
        {
            await WriteManifestCopiesAsync(bucketName, objectId, manifest, shards, cancellationToken, isNewObject: true);

            var existingIsProtectedVersion = existing is not null
                && await IsProtectedVersionRecordAsync(existing, cancellationToken);
            List<LogDbMutation> mutations = [new LogDbPut(Keys.CurrentObject(bucketName, key), Serialize(record))];
            if (isVersioned)
            {
                mutations.Add(new LogDbPut(Keys.Version(bucketName, key, versionId), Serialize(record)));
                if (resolvedRetention is not null)
                {
                    mutations.Add(new LogDbPut(Keys.ObjectRetention(bucketName, key, versionId), Serialize(resolvedRetention)));
                }

                if (resolvedLegalHold is not null)
                {
                    mutations.Add(new LogDbPut(Keys.ObjectLegalHold(bucketName, key, versionId), Serialize(resolvedLegalHold)));
                }
            }

            await Db.PutBatchAsync(mutations, cancellationToken);
            if (existing is not null && !existing.IsDeleteMarker && !existingIsProtectedVersion)
            {
                await DeleteObjectFilesQuietlyAsync(existing, CancellationToken.None);
            }

            if (erasureWrite is { FailedShardCount: > 0 })
            {
                await TryQueueHealAsync(ToObjectInfo(record), "ErasureWriteDegraded", cancellationToken);
            }

            string? replicationStatus;
            if (isReplica)
            {
                await RecordReplicaStatusAsync(bucketName, key, versionId, now, cancellationToken);
                replicationStatus = ObjectReplicationStatuses.Replica;
            }
            else
            {
                replicationStatus = await EnqueueMatchingReplicationTasksAsync(
                    bucketName,
                    key,
                    versionId,
                    normalizedTags,
                    isDeleteMarker: false,
                    now,
                    deduplicateExistingRuleTasks: false,
                    cancellationToken);
            }

            return ToObjectInfo(record, replicationStatus);
        }
        catch
        {
            await DeleteManifestShardFilesQuietlyAsync(manifest, CancellationToken.None);
            await DeleteObjectFilesQuietlyAsync(record, CancellationToken.None);
            throw;
        }
    }

    private async Task<(string ETag, string ChecksumSha256, long Length)> WriteTempObjectAsync(Stream input, string path, CancellationToken cancellationToken)
    {
        await using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, XlStreamBufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan);
        using var md5 = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
        using var sha256 = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(XlStreamBufferSize);
        try
        {
            long length = 0;
            int read;
            while ((read = await input.ReadAsync(buffer.AsMemory(0, XlStreamBufferSize), cancellationToken)) > 0)
            {
                await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                md5.AppendData(buffer.AsSpan(0, read));
                sha256.AppendData(buffer.AsSpan(0, read));
                length += read;
            }

            return (
                Convert.ToHexString(md5.GetHashAndReset()).ToLowerInvariant(),
                Convert.ToHexString(sha256.GetHashAndReset()).ToLowerInvariant(),
                length);
        }
        finally
        {
            System.Buffers.ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private async Task TryQueueHealAsync(ObjectInfo info, string reason, CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return;
        }

        try
        {
            await QueueHealAsync(info, reason, cancellationToken);
        }
        catch
        {
        }
    }

    private async Task<string> GetBucketVersioningStatusAsync(string bucketName, CancellationToken cancellationToken)
    {
        return await Db.GetJsonAsync<string>(Keys.BucketVersioning(bucketName), cancellationToken) ?? BucketVersioningStatuses.Off;
    }

    private Task<bool> IsProtectedVersionRecordAsync(XlObjectRecord record, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(
            !string.IsNullOrWhiteSpace(record.VersionId)
            && Db.ContainsKey(Keys.Version(record.BucketName, record.Key, record.VersionId)));
    }

    private async Task<XlObjectRecord?> FindLatestObjectVersionAsync(
        string bucketName,
        string key,
        string excludedVersionId,
        CancellationToken cancellationToken)
    {
        var rows = await Db.ScanAllPrefixAsync(Keys.VersionPrefix(bucketName) + Escape(key) + ":", cancellationToken);
        return rows.Select(row => Deserialize<XlObjectRecord>(row.Value))
            .Where(record => !string.Equals(record.VersionId, excludedVersionId, StringComparison.Ordinal))
            .OrderByDescending(record => record.LastModified)
            .FirstOrDefault();
    }

    private async Task DeleteObjectFilesQuietlyAsync(XlObjectRecord record, CancellationToken cancellationToken)
    {
        _manifestCache.TryRemove(record.ObjectId, out _);
        List<XlObjectManifest> manifests = [];
        HashSet<string> localShardPaths = [with(comparer: StringComparer.OrdinalIgnoreCase)];
        Dictionary<string, XlShardManifest> remoteShards = [with(comparer: StringComparer.Ordinal)];
        var manifestRelativePath = ObjectManifestRelativePath(record.BucketName, record.ObjectId);
        foreach (var disk in _disks)
        {
            var manifestPath = Path.Combine(disk.RootPath, manifestRelativePath);
            try
            {
                if (File.Exists(manifestPath))
                {
                    var manifest = JsonSerializer.Deserialize(File.ReadAllBytes(manifestPath), XlJsonContext.Default.XlObjectManifest);
                    if (manifest is not null)
                    {
                        manifests.Add(manifest);
                        if (!_shardTransport.Enabled)
                        {
                            break;
                        }
                    }
                }
            }
            catch
            {
            }
        }

        foreach (var manifest in manifests)
        {
            foreach (var shard in manifest.Parts.SelectMany(part => part.Shards))
            {
                var shardDisk = _disks[shard.DiskId];
                if (shardDisk is not null)
                {
                    localShardPaths.Add(Path.Combine(shardDisk.RootPath, shard.RelativePath));
                }
                else
                {
                    remoteShards[shard.DiskId + "|" + shard.RelativePath] = shard;
                }
            }
        }

        foreach (var path in localShardPaths)
        {
            DeleteFileQuietly(path);
        }

        foreach (var disk in _disks)
        {
            DeleteFileQuietly(Path.Combine(disk.RootPath, manifestRelativePath));
        }

        foreach (var shard in remoteShards.Values)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var node = await TryFindRemoteNodeForDiskAsync(shard.DiskId, cancellationToken);
            if (node is null)
            {
                continue;
            }

            try
            {
                await _shardTransport.DeleteShardAsync(node, shard.DiskId, shard.RelativePath, cancellationToken);
                await _shardTransport.DeleteManifestAsync(node, shard.DiskId, manifestRelativePath, cancellationToken);
            }
            catch
            {
            }
        }

        if (manifests.Count > 0)
        {
            return;
        }

        foreach (var disk in _disks)
        {
            DeleteDirectoryQuietly(Path.Combine(disk.RootPath, "objects", BucketHash(record.BucketName), record.ObjectId));
        }
    }

    private async Task DeleteManifestShardFilesQuietlyAsync(
        XlObjectManifest manifest,
        CancellationToken cancellationToken)
    {
        var manifestRelativePath = ObjectManifestRelativePath(manifest.BucketName, manifest.ObjectId);
        HashSet<string> remoteDiskIds = [with(comparer: StringComparer.Ordinal)];
        foreach (var shard in manifest.Parts.SelectMany(part => part.Shards))
        {
            var disk = _disks[shard.DiskId];
            if (disk is not null)
            {
                DeleteFileQuietly(Path.Combine(disk.RootPath, shard.RelativePath));
                continue;
            }

            remoteDiskIds.Add(shard.DiskId);
            var node = await TryFindRemoteNodeForDiskAsync(shard.DiskId, cancellationToken);
            if (node is null)
            {
                continue;
            }

            try
            {
                await _shardTransport.DeleteShardAsync(node, shard.DiskId, shard.RelativePath, cancellationToken);
            }
            catch
            {
            }
        }

        foreach (var disk in _disks)
        {
            DeleteFileQuietly(Path.Combine(disk.RootPath, manifestRelativePath));
        }

        foreach (var diskId in remoteDiskIds)
        {
            var node = await TryFindRemoteNodeForDiskAsync(diskId, cancellationToken);
            if (node is null)
            {
                continue;
            }

            try
            {
                await _shardTransport.DeleteManifestAsync(node, diskId, manifestRelativePath, cancellationToken);
            }
            catch
            {
            }
        }
    }

    private static void DeleteDirectoryQuietly(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch
        {
        }
    }
}
