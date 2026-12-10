using System.Security.Cryptography;
using Means.Core;

namespace Means.Infrastructure.XlFs;

public sealed partial class XlFsStore
{
    public Task<MultipartUploadInfo> InitiateMultipartUploadAsync(
        InitiateMultipartUploadRequest request,
        CancellationToken cancellationToken)
    {
        return InitiateMultipartUploadWithExplicitIdAsync(request, explicitUploadId: null, cancellationToken);
    }

    public async Task<MultipartUploadInfo> InitiateMultipartUploadWithExplicitIdAsync(
        InitiateMultipartUploadRequest request,
        string? explicitUploadId,
        CancellationToken cancellationToken)
    {
        await EnsureBucketAsync(request.BucketName, cancellationToken);
        var encryptionTarget = await ResolveEncryptionTargetAsync(
            request.BucketName,
            request.ServerSideEncryption,
            request.KmsKeyId,
            cancellationToken);
        var (sseAlgorithm, kmsKeyId) = encryptionTarget switch
        {
            ConfiguredEncryption configured => (configured.Spec.Algorithm, configured.Spec.KmsKeyId),
            NoEncryption => ((string?)null, (string?)null),
            null => ((string?)null, (string?)null)
        };
        var storageClass = _storageClassPolicy.ValidateOrDefault(request.StorageClass);
        await ValidateExplicitObjectLockAsync(request.BucketName, request.Retention, request.LegalHold, cancellationToken);

        var uploadId = string.IsNullOrWhiteSpace(explicitUploadId)
            ? Guid.NewGuid().ToString("N")
            : explicitUploadId.Trim();
        var upload = new XlMultipartUploadRecord(
            request.BucketName,
            request.Key,
            uploadId,
            string.IsNullOrWhiteSpace(request.ContentType) ? "application/octet-stream" : request.ContentType,
            DateTimeOffset.UtcNow,
            NormalizeMetadata(request.Metadata),
            request.CacheControl,
            request.ContentDisposition,
            sseAlgorithm,
            kmsKeyId,
            storageClass,
            request.Retention,
            request.LegalHold);

        await Db.PutJsonAsync(Keys.MultipartUpload(upload.BucketName, upload.Key, upload.UploadId), upload, cancellationToken);
        return ToMultipartUploadInfo(upload);
    }

    public async Task<MultipartPartInfo> UploadPartAsync(UploadPartRequest request, CancellationToken cancellationToken)
    {
        await EnsureBucketAsync(request.BucketName, cancellationToken);
        ValidatePartNumber(request.PartNumber);

        var upload = await ReadMultipartUploadAsync(request.BucketName, request.Key, request.UploadId, cancellationToken)
            ?? throw NoSuchUpload();

        var partId = Guid.NewGuid().ToString("N");
        var tempPath = TempPath(partId + ".part.tmp");
        Directory.CreateDirectory(Path.GetDirectoryName(tempPath)!);

        try
        {
            string etag;
            string checksum;
            long plaintextLength;
            long storedLength;
            ObjectEncryptionMetadata? partEncryption = null;

            if (!string.IsNullOrWhiteSpace(upload.ServerSideEncryption))
            {
                var spec = IServerSideEncryptionProvider.ParseSpec(upload.ServerSideEncryption, upload.KmsKeyId);
                var encrypted = await WriteEncryptedTempObjectAsync(
                    request.Content,
                    tempPath,
                    spec,
                    cancellationToken);
                etag = encrypted.PlaintextETag;
                checksum = encrypted.CiphertextSha256;
                plaintextLength = encrypted.Metadata.PlaintextLength;
                storedLength = encrypted.Metadata.CiphertextLength;
                partEncryption = encrypted.Metadata;
            }
            else
            {
                var hash = await WriteTempObjectAsync(request.Content, tempPath, cancellationToken);
                etag = hash.ETag;
                checksum = hash.ChecksumSha256;
                plaintextLength = hash.Length;
                storedLength = hash.Length;
            }

            var erasureWrite = await TryWriteErasureCodedShardsAsync(
                upload.BucketName,
                partId,
                tempPath,
                storedLength,
                cancellationToken);
            var erasure = erasureWrite?.Erasure ?? FullCopyErasureInfo();
            var shards = erasureWrite?.Shards
                ?? await WriteFullCopyShardsAsync(
                    upload.BucketName,
                    MultipartPlacementKey(upload.Key, upload.UploadId, request.PartNumber),
                    partId,
                    tempPath,
                    setIndex => MultipartPartRelativePath(upload.BucketName, upload.UploadId, partId, setIndex),
                    storedLength,
                    checksum,
                    "Insufficient online disks for multipart part write quorum.",
                    cancellationToken);

            var existing = await Db.GetJsonAsync<XlMultipartPartRecord>(
                Keys.MultipartPart(upload.BucketName, upload.Key, upload.UploadId, request.PartNumber),
                cancellationToken);

            var record = new XlMultipartPartRecord(
                upload.BucketName,
                upload.Key,
                upload.UploadId,
                request.PartNumber,
                partId,
                etag,
                plaintextLength,
                DateTimeOffset.UtcNow,
                shards[0].RelativePath,
                checksum,
                shards,
                erasure,
                erasureWrite?.FailedShardCount ?? 0,
                partEncryption);

            await Db.PutJsonAsync(
                Keys.MultipartPart(upload.BucketName, upload.Key, upload.UploadId, request.PartNumber),
                record,
                cancellationToken);

            if (existing is not null)
            {
                await DeleteMultipartPartFilesQuietlyAsync(existing, CancellationToken.None);
            }

            return ToMultipartPartInfo(record);
        }
        finally
        {
            DeleteFileQuietly(tempPath);
        }
    }

    public async Task<ObjectInfo> CompleteMultipartUploadAsync(
        CompleteMultipartUploadRequest request,
        CancellationToken cancellationToken)
    {
        await EnsureBucketAsync(request.BucketName, cancellationToken);
        ValidateCompleteParts(request.Parts);

        var upload = await ReadMultipartUploadAsync(request.BucketName, request.Key, request.UploadId, cancellationToken)
            ?? throw NoSuchUpload();
        var storedParts = (await ReadMultipartPartsAsync(upload.BucketName, upload.Key, upload.UploadId, 0, int.MaxValue, cancellationToken))
            .ToDictionary(part => part.PartNumber);

        List<XlMultipartPartRecord> ordered = [with(capacity: request.Parts.Count)];
        for (var index = 0; index < request.Parts.Count; index++)
        {
            var requested = request.Parts[index];
            if (!storedParts.TryGetValue(requested.PartNumber, out var stored)
                || !string.Equals(stored.ETag, NormalizeEtag(requested.ETag), StringComparison.OrdinalIgnoreCase))
            {
                throw new MeansException(MeansErrorCodes.InvalidPart, "One or more of the specified parts could not be found.", 400);
            }

            if (index < request.Parts.Count - 1 && stored.Size < MinimumMultipartPartSize)
            {
                throw new MeansException(MeansErrorCodes.EntityTooSmall, "Your proposed upload is smaller than the minimum allowed object size.", 400);
            }

            ordered.Add(stored);
        }

        var objectId = Guid.NewGuid().ToString("N");
        using var multipartMd5 = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
        long totalLength = 0;
        long totalStoredLength = 0;
        List<XlPartManifest> manifestParts = [with(capacity: ordered.Count)];
        ObjectEncryptionMetadata? firstPartEncryption = null;
        foreach (var part in ordered)
        {
            multipartMd5.AppendData(HexToBytes(part.ETag));
            totalLength += part.Size;
            var storedPartSize = part.Encryption?.CiphertextLength ?? part.Size;
            totalStoredLength += storedPartSize;
            firstPartEncryption ??= part.Encryption;
            manifestParts.Add(new XlPartManifest(
                part.PartNumber,
                "part." + part.PartNumber.ToString("D5"),
                storedPartSize,
                part.ETag,
                part.ChecksumSha256,
                part.Shards,
                part.Encryption));
        }

        ObjectEncryptionMetadata? objectEncryption = firstPartEncryption is null
            ? null
            : firstPartEncryption with
            {
                Algorithm = upload.ServerSideEncryption ?? firstPartEncryption.Algorithm,
                KmsKeyId = firstPartEncryption.KmsKeyId ?? upload.KmsKeyId,
                PlaintextLength = totalLength,
                CiphertextLength = totalStoredLength
            };

        var etag = Convert.ToHexString(multipartMd5.GetHashAndReset()).ToLowerInvariant() + "-" + ordered.Count;
        var now = DateTimeOffset.UtcNow;
        var erasure = ResolveMultipartErasureInfo(ordered);
        var versioningStatus = await GetBucketVersioningStatusAsync(upload.BucketName, cancellationToken);
        var isVersioned = string.Equals(versioningStatus, BucketVersioningStatuses.Enabled, StringComparison.Ordinal);
        var existing = await Db.GetJsonAsync<XlObjectRecord>(Keys.CurrentObject(upload.BucketName, upload.Key), cancellationToken);
        await EnforceWriteQuotaAsync(upload.BucketName, totalLength, existing, isVersioned, request.TenantId, cancellationToken);

        var storageClass = NormalizeStorageClass(upload.StorageClass);
        var (resolvedRetention, resolvedLegalHold) = await ResolveInitialObjectLockAsync(
            upload.BucketName,
            upload.Retention,
            upload.LegalHold,
            now,
            cancellationToken);

        var versionId = isVersioned ? objectId : string.Empty;
        var writeClock = NextWriteClock();
        var poolId = CurrentPoolId();
        var record = new XlObjectRecord(
            upload.BucketName,
            upload.Key,
            versionId,
            objectId,
            etag,
            totalLength,
            upload.ContentType,
            now,
            false,
            upload.Metadata,
            new Dictionary<string, string>(),
            upload.CacheControl,
            upload.ContentDisposition,
            objectEncryption,
            storageClass,
            writeClock,
            poolId);
        var manifest = new XlObjectManifest(
            FormatVersion,
            upload.BucketName,
            upload.Key,
            versionId,
            objectId,
            etag,
            totalLength,
            upload.ContentType,
            now,
            false,
            erasure,
            manifestParts,
            upload.Metadata,
            new Dictionary<string, string>(),
            upload.CacheControl,
            upload.ContentDisposition,
            objectEncryption,
            storageClass,
            writeClock,
            poolId);

        var manifestShards = manifestParts
            .SelectMany(part => part.Shards)
            .GroupBy(shard => shard.DiskId, StringComparer.Ordinal)
            .Select(group => group.OrderBy(shard => shard.SetIndex).First())
            .ToArray();
        await WriteManifestCopiesAsync(upload.BucketName, objectId, manifest, manifestShards, cancellationToken);

        var existingIsProtectedVersion = existing is not null
            && await IsProtectedVersionRecordAsync(existing, cancellationToken);
        List<LogDbMutation> mutations =
        [
            new LogDbPut(Keys.CurrentObject(upload.BucketName, upload.Key), Serialize(record)),
            new LogDbDelete(Keys.MultipartUpload(upload.BucketName, upload.Key, upload.UploadId))
        ];
        if (isVersioned)
        {
            mutations.Add(new LogDbPut(Keys.Version(upload.BucketName, upload.Key, versionId), Serialize(record)));
            if (resolvedRetention is not null)
            {
                mutations.Add(new LogDbPut(Keys.ObjectRetention(upload.BucketName, upload.Key, versionId), Serialize(resolvedRetention)));
            }

            if (resolvedLegalHold is not null)
            {
                mutations.Add(new LogDbPut(Keys.ObjectLegalHold(upload.BucketName, upload.Key, versionId), Serialize(resolvedLegalHold)));
            }
        }

        mutations.AddRange(storedParts.Values.Select(part =>
            (LogDbMutation)new LogDbDelete(Keys.MultipartPart(upload.BucketName, upload.Key, upload.UploadId, part.PartNumber))));
        await Db.PutBatchAsync(mutations, cancellationToken);

        if (existing is not null && !existing.IsDeleteMarker && !existingIsProtectedVersion)
        {
            await DeleteObjectFilesQuietlyAsync(existing, CancellationToken.None);
        }

        if (ordered.Any(part => part.FailedShardCount > 0))
        {
            await TryQueueHealAsync(ToObjectInfo(record), "ErasureWriteDegraded", cancellationToken);
        }

        var completedPartNumbers = ordered.Select(part => part.PartNumber).ToHashSet();
        foreach (var part in storedParts.Values)
        {
            if (!completedPartNumbers.Contains(part.PartNumber))
            {
                await DeleteMultipartPartFilesQuietlyAsync(part, CancellationToken.None);
            }
        }

        var replicationStatus = await EnqueueMatchingReplicationTasksAsync(
            upload.BucketName,
            upload.Key,
            versionId,
            tags: null,
            isDeleteMarker: false,
            now,
            deduplicateExistingRuleTasks: false,
            cancellationToken);

        return ToObjectInfo(record, replicationStatus);
    }

    public async Task AbortMultipartUploadAsync(
        string bucketName,
        string key,
        string uploadId,
        CancellationToken cancellationToken)
    {
        await EnsureBucketAsync(bucketName, cancellationToken);
        var upload = await ReadMultipartUploadAsync(bucketName, key, uploadId, cancellationToken)
            ?? throw NoSuchUpload();
        var parts = await ReadMultipartPartsAsync(bucketName, key, uploadId, 0, int.MaxValue, cancellationToken);
        List<LogDbMutation> mutations =
        [
            new LogDbDelete(Keys.MultipartUpload(upload.BucketName, upload.Key, upload.UploadId))
        ];
        mutations.AddRange(parts.Select(part =>
            (LogDbMutation)new LogDbDelete(Keys.MultipartPart(upload.BucketName, upload.Key, upload.UploadId, part.PartNumber))));
        await Db.PutBatchAsync(mutations, cancellationToken);

        foreach (var part in parts)
        {
            await DeleteMultipartPartFilesQuietlyAsync(part, CancellationToken.None);
        }
    }

    public async Task<ListPartsResult> ListPartsAsync(
        string bucketName,
        string key,
        string uploadId,
        int partNumberMarker,
        int maxParts,
        CancellationToken cancellationToken)
    {
        await EnsureBucketAsync(bucketName, cancellationToken);
        var upload = await ReadMultipartUploadAsync(bucketName, key, uploadId, cancellationToken)
            ?? throw NoSuchUpload();
        var effectiveMaxParts = maxParts <= 0 ? 1000 : Math.Min(maxParts, 1000);
        var parts = await ReadMultipartPartsAsync(bucketName, key, uploadId, Math.Max(0, partNumberMarker), effectiveMaxParts + 1, cancellationToken);
        var visible = parts.Take(effectiveMaxParts).Select(ToMultipartPartInfo).ToArray();
        var isTruncated = parts.Count > effectiveMaxParts;
        return new ListPartsResult(
            upload.BucketName,
            upload.Key,
            upload.UploadId,
            upload.InitiatedAt,
            partNumberMarker,
            isTruncated && visible.Length > 0 ? visible[^1].PartNumber : 0,
            effectiveMaxParts,
            isTruncated,
            visible,
            NormalizeStorageClass(upload.StorageClass));
    }

    public async Task<ListMultipartUploadsResult> ListMultipartUploadsAsync(
        string bucketName,
        ListMultipartUploadsOptions options,
        CancellationToken cancellationToken)
    {
        await EnsureBucketAsync(bucketName, cancellationToken);
        var maxUploads = options.MaxUploads <= 0 ? 1000 : Math.Min(options.MaxUploads, 1000);
        var prefix = options.Prefix ?? string.Empty;
        var delimiter = options.Delimiter ?? string.Empty;
        var dbPrefix = Keys.MultipartUploadPrefix(bucketName) + Escape(prefix);
        List<MultipartUploadSummary> uploads = [];
        SortedSet<string> commonPrefixes = [with(comparer: StringComparer.Ordinal)];
        string? lastReturnedKey = null;
        string? lastReturnedUploadId = null;
        var returned = 0;
        var scanAfter = MultipartUploadScanAfterKey(bucketName, options.KeyMarker, options.UploadIdMarker);
        var isTruncated = false;
        scanLoop:
        while (true)
        {
            var batchSize = Math.Min(Math.Max(maxUploads * 4, 128), 4096);
            var rows = await Db.ScanPrefixAsync(dbPrefix, batchSize, scanAfter, cancellationToken);
            if (rows.Count == 0)
            {
                break;
            }

            foreach (var row in rows)
            {
                scanAfter = row.Key;
                var upload = Deserialize<XlMultipartUploadRecord>(row.Value);

                if (!string.IsNullOrEmpty(delimiter))
                {
                    var rest = upload.Key.Length >= prefix.Length ? upload.Key[prefix.Length..] : upload.Key;
                    var delimiterIndex = rest.IndexOf(delimiter, StringComparison.Ordinal);
                    if (delimiterIndex >= 0)
                    {
                        if (commonPrefixes.Add(prefix + rest[..(delimiterIndex + delimiter.Length)]))
                        {
                            if (returned >= maxUploads)
                            {
                                isTruncated = true;
                                break scanLoop;
                            }

                            lastReturnedKey = upload.Key;
                            lastReturnedUploadId = upload.UploadId;
                            returned++;
                        }

                        continue;
                    }
                }

                if (returned >= maxUploads)
                {
                    isTruncated = true;
                    break scanLoop;
                }

                uploads.Add(new MultipartUploadSummary(upload.Key, upload.UploadId, upload.InitiatedAt, NormalizeStorageClass(upload.StorageClass)));
                lastReturnedKey = upload.Key;
                lastReturnedUploadId = upload.UploadId;
                returned++;
            }

            if (rows.Count < batchSize)
            {
                break;
            }
        }

        return new ListMultipartUploadsResult(
            bucketName,
            options.Prefix,
            options.Delimiter,
            options.KeyMarker,
            options.UploadIdMarker,
            maxUploads,
            isTruncated,
            isTruncated ? lastReturnedKey : null,
            isTruncated ? lastReturnedUploadId : null,
            uploads,
            commonPrefixes.ToArray());
    }

    public async Task<int> CleanupMultipartUploadsAsync(DateTimeOffset olderThanUtc, CancellationToken cancellationToken)
    {
        await EnsureInitializedAsync(cancellationToken);
        var deleted = 0;
        string? afterKey = null;
        while (true)
        {
            var rows = await Db.ScanPrefixAsync(Keys.MultipartUploadGlobalPrefix, 1024, afterKey, cancellationToken);
            if (rows.Count == 0)
            {
                break;
            }

            foreach (var row in rows)
            {
                afterKey = row.Key;
                var upload = Deserialize<XlMultipartUploadRecord>(row.Value);
                if (upload.InitiatedAt >= olderThanUtc)
                {
                    continue;
                }

                var parts = await ReadMultipartPartsAsync(upload.BucketName, upload.Key, upload.UploadId, 0, int.MaxValue, cancellationToken);
                List<LogDbMutation> mutations = [new LogDbDelete(row.Key)];
                mutations.AddRange(parts.Select(part =>
                    (LogDbMutation)new LogDbDelete(Keys.MultipartPart(upload.BucketName, upload.Key, upload.UploadId, part.PartNumber))));
                await Db.PutBatchAsync(mutations, cancellationToken);
                foreach (var part in parts)
                {
                    await DeleteMultipartPartFilesQuietlyAsync(part, CancellationToken.None);
                }

                deleted++;
            }
        }

        return deleted;
    }

    private async Task<XlMultipartUploadRecord?> ReadMultipartUploadAsync(
        string bucketName,
        string key,
        string uploadId,
        CancellationToken cancellationToken)
    {
        return await Db.GetJsonAsync<XlMultipartUploadRecord>(Keys.MultipartUpload(bucketName, key, uploadId), cancellationToken);
    }

    private async Task<IReadOnlyList<XlMultipartPartRecord>> ReadMultipartPartsAsync(
        string bucketName,
        string key,
        string uploadId,
        int partNumberMarker,
        int limit,
        CancellationToken cancellationToken)
    {
        var rows = await Db.ScanPrefixAsync(
            Keys.MultipartPartPrefix(bucketName, key, uploadId),
            Math.Clamp(limit, 1, 100_000),
            partNumberMarker <= 0 ? null : Keys.MultipartPart(bucketName, key, uploadId, partNumberMarker),
            cancellationToken);
        return rows.Select(row => Deserialize<XlMultipartPartRecord>(row.Value))
            .ToArray();
    }

    private static string? MultipartUploadScanAfterKey(string bucketName, string? keyMarker, string? uploadIdMarker)
    {
        if (string.IsNullOrWhiteSpace(keyMarker))
        {
            return null;
        }

        return string.IsNullOrWhiteSpace(uploadIdMarker)
            ? Keys.MultipartUploadPrefix(bucketName) + Escape(keyMarker) + ":\uffff"
            : Keys.MultipartUpload(bucketName, keyMarker, uploadIdMarker);
    }

    private async Task<Stream> OpenReadableMultipartPartAsync(XlMultipartPartRecord part, CancellationToken cancellationToken)
    {
        foreach (var shard in part.Shards.OrderBy(shard => shard.SetIndex))
        {
            if (await TryOpenReadableShardAsync(shard, cancellationToken) is OpenedShard opened)
            {
                return opened.Stream;
            }
        }

        throw new MeansException(MeansErrorCodes.InvalidPart, "One or more uploaded part files are missing.", 400);
    }

    private async Task DeleteMultipartPartFilesQuietlyAsync(
        XlMultipartPartRecord part,
        CancellationToken cancellationToken)
    {
        foreach (var shard in part.Shards)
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
    }

    private static MultipartUploadInfo ToMultipartUploadInfo(XlMultipartUploadRecord record)
    {
        return new MultipartUploadInfo(
            record.BucketName,
            record.Key,
            record.UploadId,
            record.ContentType,
            record.InitiatedAt,
            record.Metadata,
            record.CacheControl,
            record.ContentDisposition,
            record.ServerSideEncryption,
            record.KmsKeyId,
            NormalizeStorageClass(record.StorageClass));
    }

    private static MultipartPartInfo ToMultipartPartInfo(XlMultipartPartRecord record)
    {
        return new MultipartPartInfo(
            record.BucketName,
            record.Key,
            record.UploadId,
            record.PartNumber,
            record.PartId,
            record.ETag,
            record.Size,
            record.LastModified,
            record.Encryption?.Algorithm,
            record.Encryption?.KmsKeyId);
    }

    private XlErasureInfo ResolveMultipartErasureInfo(IReadOnlyList<XlMultipartPartRecord> parts)
    {
        var erasure = parts[0].Erasure ?? FullCopyErasureInfo();
        var layout = XlStorageLayout.From(erasure);
        foreach (var part in parts.Skip(1))
        {
            var partLayout = XlStorageLayout.From(part.Erasure ?? FullCopyErasureInfo());
            if (!SameStorageLayout(layout, partLayout))
            {
                throw new MeansException(
                    MeansErrorCodes.InvalidPart,
                    "Multipart parts were uploaded with mixed storage layouts and cannot be completed together.",
                    400);
            }
        }

        return erasure;
    }

    private XlErasureInfo FullCopyErasureInfo()
    {
        return new XlErasureInfo(
            XlStorageLayout.FullCopyAlgorithm,
            Math.Max(1, _options.ErasureDataShards),
            Math.Max(0, _options.ErasureParityShards),
            128 * 1024,
            WriteQuorum,
            ReadQuorum);
    }

    private static bool SameStorageLayout(XlStorageLayout left, XlStorageLayout right) => (left, right) switch
    {
        (FullCopyLayout, FullCopyLayout) => true,
        (ReedSolomonLayout l, ReedSolomonLayout r) => l == r,
        _ => false
    };

    private static string MultipartPartRelativePath(string bucketName, string uploadId, string partId, int setIndex)
    {
        return Path.Combine("objects", BucketHash(bucketName), "multipart-" + uploadId, partId, "part." + setIndex.ToString("D2"));
    }

    private static string MultipartPlacementKey(string key, string uploadId, int partNumber)
    {
        return key + "#multipart/" + uploadId + "/" + partNumber.ToString("D5");
    }

    private static void ValidatePartNumber(int partNumber)
    {
        if (partNumber is < 1 or > 10000)
        {
            throw new MeansException(MeansErrorCodes.InvalidArgument, "Part number must be between 1 and 10000.", 400);
        }
    }

    private static void ValidateCompleteParts(IReadOnlyList<CompletedMultipartPart> parts)
    {
        if (parts.Count == 0)
        {
            throw new MeansException(MeansErrorCodes.MalformedXML, "CompleteMultipartUpload requires at least one part.", 400);
        }

        var previous = 0;
        foreach (var part in parts)
        {
            ValidatePartNumber(part.PartNumber);
            if (part.PartNumber <= previous)
            {
                throw new MeansException(MeansErrorCodes.InvalidPartOrder, "Parts must be specified in ascending order.", 400);
            }

            if (string.IsNullOrWhiteSpace(NormalizeEtag(part.ETag)))
            {
                throw new MeansException(MeansErrorCodes.MalformedXML, "Each completed part must include an ETag.", 400);
            }

            previous = part.PartNumber;
        }
    }

    private static byte[] HexToBytes(string hex) => Convert.FromHexString(hex);

    private static MeansException NoSuchUpload()
    {
        return new MeansException(MeansErrorCodes.NoSuchUpload, "The specified multipart upload does not exist.", 404);
    }
}
