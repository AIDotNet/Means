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
            new LogDbMutation(Keys.Bucket(bucketName), null, true),
            new LogDbMutation(Keys.BucketEncryption(bucketName), null, true),
            new LogDbMutation(Keys.BucketObjectLock(bucketName), null, true),
            new LogDbMutation(Keys.BucketQuota(bucketName), null, true),
            new LogDbMutation(Keys.BucketTenant(bucketName), null, true),
            new LogDbMutation(Keys.BucketReplication(bucketName), null, true)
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
        var objects = new List<ListedObject>();
        var commonPrefixes = new SortedSet<string>(StringComparer.Ordinal);
        string? afterKey = DecodeToken(options.ContinuationToken)
            ?? StartAfterExclusiveBound(bucketName, options.StartAfter, options.Delimiter);
        string? nextToken = null;
        // Last key or common prefix handed to the caller, which is what ListObjects (v1) returns as NextMarker.
        string? lastMarker = null;
        // Delimiter listings collapse many object keys into one CommonPrefix. Scan in batches and
        // skip past each collapsed prefix so a large folder cannot hide sibling folders.
        const int scanBatchSize = 256;

        while (objects.Count + commonPrefixes.Count < maxKeys)
        {
            var rows = await Db.ScanPrefixAsync(dbPrefix, scanBatchSize, afterKey, cancellationToken);
            if (rows.Count == 0)
            {
                break;
            }

            var advancedPastCommonPrefix = false;
            foreach (var row in rows)
            {
                if (objects.Count + commonPrefixes.Count >= maxKeys)
                {
                    nextToken = afterKey is null ? null : EncodeToken(afterKey);
                    advancedPastCommonPrefix = true;
                    break;
                }

                var record = Deserialize<XlObjectRecord>(row.Value);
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
                        advancedPastCommonPrefix = true;
                        break;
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

            if (objects.Count + commonPrefixes.Count >= maxKeys)
            {
                var peek = await Db.ScanPrefixAsync(dbPrefix, 1, afterKey, cancellationToken);
                if (peek.Count > 0)
                {
                    nextToken = afterKey is null ? null : EncodeToken(afterKey);
                }

                break;
            }

            if (!advancedPastCommonPrefix && rows.Count < scanBatchSize)
            {
                break;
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

        var commonPrefixes = new SortedSet<string>(StringComparer.Ordinal);
        var visiblePage = new List<XlObjectRecord>(maxKeys);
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
        var current = new Dictionary<string, string>(StringComparer.Ordinal);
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
        var tempPath = TempPath(objectId + ".put.tmp");
        Directory.CreateDirectory(Path.GetDirectoryName(tempPath)!);
        try
        {
            string etag;
            string checksum;
            long plaintextLength;
            long storedLength;
            ObjectEncryptionMetadata? encryption = null;

            if (encryptionTarget is not null)
            {
                var encrypted = await WriteEncryptedTempObjectAsync(
                    request.Content,
                    tempPath,
                    encryptionTarget.Value.Algorithm,
                    encryptionTarget.Value.KmsKeyId,
                    cancellationToken);
                etag = encrypted.PlaintextETag;
                checksum = encrypted.CiphertextSha256;
                plaintextLength = encrypted.Metadata.PlaintextLength;
                storedLength = encrypted.Metadata.CiphertextLength;
                encryption = encrypted.Metadata;
            }
            else
            {
                var hash = await WriteTempObjectAsync(request.Content, tempPath, cancellationToken);
                etag = hash.ETag;
                checksum = hash.ChecksumSha256;
                plaintextLength = hash.Length;
                storedLength = hash.Length;
            }

            return await CommitObjectFromFileAsync(
                request.BucketName,
                request.Key,
                objectId,
                tempPath,
                etag,
                checksum,
                plaintextLength,
                storedLength,
                string.IsNullOrWhiteSpace(request.ContentType) ? "application/octet-stream" : request.ContentType,
                NormalizeMetadata(request.Metadata),
                request.CacheControl,
                request.ContentDisposition,
                encryption,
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

    public Task<ObjectData> GetObjectAsync(string bucketName, string key, CancellationToken cancellationToken)
    {
        return GetObjectAsync(bucketName, key, null, cancellationToken);
    }

    public async Task<ObjectData> GetObjectAsync(string bucketName, string key, string? versionId, CancellationToken cancellationToken)
    {
        var info = await HeadObjectAsync(bucketName, key, versionId, cancellationToken);
        var manifest = await ReadManifestAsync(info, cancellationToken);
        var isEncrypted = manifest.Encryption is not null || manifest.Parts.Any(part => part.Encryption is not null);
        if (IsReedSolomonErasure(manifest))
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

        if (manifest.Parts.Count == 1)
        {
            foreach (var shard in manifest.Parts[0].Shards.OrderBy(shard => shard.SetIndex))
            {
                var opened = await TryOpenReadableShardAsync(shard, cancellationToken);
                if (opened.ChecksumMismatch)
                {
                    await QueueHealAsync(info, "ShardChecksumMismatch", cancellationToken);
                    continue;
                }

                if (opened.Stream is not null)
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

            await QueueHealAsync(info, "NoReadableShard", cancellationToken);
            throw new MeansException(MeansErrorCodes.NoSuchKey, "Object content is missing.", 404);
        }

        var segments = new List<ShardReadSegment>(manifest.Parts.Count);
        var orderedParts = manifest.Parts.OrderBy(part => part.PartNumber).ToArray();
        foreach (var part in orderedParts)
        {
            var resolved = false;
            foreach (var shard in part.Shards.OrderBy(shard => shard.SetIndex))
            {
                var path = await TryResolveReadableShardPathAsync(shard, cancellationToken);
                if (path.ChecksumMismatch)
                {
                    await QueueHealAsync(info, "ShardChecksumMismatch", cancellationToken);
                    continue;
                }

                if (path.Path is not null)
                {
                    segments.Add(new ShardReadSegment(path.Path, part.Size));
                    resolved = true;
                    break;
                }
            }

            if (!resolved)
            {
                await QueueHealAsync(info, "NoReadableMultipartPartShard", cancellationToken);
                throw new MeansException(MeansErrorCodes.NoSuchKey, "Object content is missing.", 404);
            }
        }

        if (!isEncrypted)
        {
            return new ObjectData(info, new XlCompositeReadStream(segments));
        }

        var partStreams = new List<Stream>(orderedParts.Length);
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
            var mutations = new List<LogDbMutation>
            {
                new(Keys.Version(bucketName, key, versionId), null, true),
                new(Keys.ObjectRetention(bucketName, key, versionId), null, true),
                new(Keys.ObjectLegalHold(bucketName, key, versionId), null, true)
            };
            if (current?.VersionId == versionId)
            {
                var replacement = await FindLatestObjectVersionAsync(bucketName, key, versionId, cancellationToken);
                mutations.Add(
                    replacement is null
                        ? new LogDbMutation(Keys.CurrentObject(bucketName, key), null, true)
                        : new LogDbMutation(Keys.CurrentObject(bucketName, key), Serialize(replacement), false));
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
            var marker = new XlObjectRecord(bucketName, key, markerId, markerId, string.Empty, 0, "application/octet-stream", now, true, new Dictionary<string, string>(), new Dictionary<string, string>(), null, null);
            await Db.PutBatchAsync([
                new LogDbMutation(Keys.Version(bucketName, key, markerId), Serialize(marker), false),
                new LogDbMutation(Keys.CurrentObject(bucketName, key), Serialize(marker), false)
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
        var deleteMutations = new List<LogDbMutation> { new(Keys.CurrentObject(bucketName, key), null, true) };
        if (existing is not null && !isSuspended && !string.IsNullOrWhiteSpace(existing.VersionId))
        {
            deleteMutations.Add(new LogDbMutation(Keys.Version(bucketName, key, existing.VersionId), null, true));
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
        var deleted = new List<DeleteObjectResult>(objects.Count);
        var errors = new List<BatchDeleteError>();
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

        var versionId = isVersioned ? objectId : string.Empty;
        var normalizedTags = tags is { Count: > 0 }
            ? NormalizeMetadata(tags)
            : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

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
            storageClass);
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
            erasureWrite?.Erasure ?? new XlErasureInfo(FullCopyAlgorithm, Math.Max(1, _options.ErasureDataShards), Math.Max(0, _options.ErasureParityShards), 128 * 1024, WriteQuorum, ReadQuorum),
            [new XlPartManifest(1, "part.0", storedLength, etag, checksum, shards, encryption)],
            metadata,
            normalizedTags,
            cacheControl,
            contentDisposition,
            encryption,
            storageClass);
        try
        {
            await WriteManifestCopiesAsync(bucketName, objectId, manifest, shards, cancellationToken);

            var existingIsProtectedVersion = existing is not null
                && await IsProtectedVersionRecordAsync(existing, cancellationToken);
            var mutations = new List<LogDbMutation>
            {
                new(Keys.CurrentObject(bucketName, key), Serialize(record), false)
            };
            if (isVersioned)
            {
                mutations.Add(new(Keys.Version(bucketName, key, versionId), Serialize(record), false));
                if (resolvedRetention is not null)
                {
                    mutations.Add(new(Keys.ObjectRetention(bucketName, key, versionId), Serialize(resolvedRetention), false));
                }

                if (resolvedLegalHold is not null)
                {
                    mutations.Add(new(Keys.ObjectLegalHold(bucketName, key, versionId), Serialize(resolvedLegalHold), false));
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

    private async Task<bool> IsProtectedVersionRecordAsync(XlObjectRecord record, CancellationToken cancellationToken)
    {
        return !string.IsNullOrWhiteSpace(record.VersionId)
            && await Db.GetAsync(Keys.Version(record.BucketName, record.Key, record.VersionId), cancellationToken) is not null;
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
        var manifests = new List<XlObjectManifest>();
        var localShardPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var remoteShards = new Dictionary<string, XlShardManifest>(StringComparer.Ordinal);
        var manifestRelativePath = ObjectManifestRelativePath(record.BucketName, record.ObjectId);
        foreach (var disk in _disks)
        {
            var manifestPath = Path.Combine(disk.RootPath, manifestRelativePath);
            try
            {
                if (File.Exists(manifestPath))
                {
                    var manifest = JsonSerializer.Deserialize(File.ReadAllText(manifestPath), XlJsonContext.Default.XlObjectManifest);
                    if (manifest is not null)
                    {
                        manifests.Add(manifest);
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
                var shardDisk = _disks.FirstOrDefault(item => item.DiskId == shard.DiskId);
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
        var remoteDiskIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var shard in manifest.Parts.SelectMany(part => part.Shards))
        {
            var disk = _disks.FirstOrDefault(item => item.DiskId == shard.DiskId);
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
