using System.Text.Json;
using Means.Core;

namespace Means.Infrastructure.XlFs;

public sealed partial class XlFsStore
{
    public async Task<BucketVersioningInfo> GetBucketVersioningAsync(string bucketName, CancellationToken cancellationToken)
    {
        await EnsureBucketAsync(bucketName, cancellationToken);
        return new BucketVersioningInfo(bucketName, await GetBucketVersioningStatusAsync(bucketName, cancellationToken));
    }

    public async Task<BucketVersioningInfo> PutBucketVersioningAsync(
        string bucketName,
        string status,
        CancellationToken cancellationToken)
    {
        await EnsureBucketAsync(bucketName, cancellationToken);
        var normalized = NormalizeVersioningStatus(status);
        if (!string.Equals(normalized, BucketVersioningStatuses.Enabled, StringComparison.Ordinal)
            && await IsBucketObjectLockEnabledAsync(bucketName, cancellationToken))
        {
            throw new MeansException(
                MeansErrorCodes.InvalidBucketState,
                "An Object Lock configuration is present on this bucket, so the versioning state cannot be changed.",
                409);
        }

        await Db.PutJsonAsync(Keys.BucketVersioning(bucketName), normalized, cancellationToken);
        return new BucketVersioningInfo(bucketName, normalized);
    }

    public async Task<ObjectTagSet> GetObjectTaggingAsync(
        string bucketName,
        string key,
        string? versionId,
        CancellationToken cancellationToken)
    {
        var record = await ReadObjectRecordAsync(bucketName, key, versionId, cancellationToken);
        if (record.IsDeleteMarker)
        {
            throw new MeansException(MeansErrorCodes.NoSuchKey, "Object does not exist.", 404);
        }

        return new ObjectTagSet(record.Tags);
    }

    public async Task PutObjectTaggingAsync(
        string bucketName,
        string key,
        string? versionId,
        ObjectTagSet tags,
        CancellationToken cancellationToken)
    {
        var record = await ReadObjectRecordAsync(bucketName, key, versionId, cancellationToken);
        if (record.IsDeleteMarker)
        {
            throw new MeansException(MeansErrorCodes.NoSuchKey, "Object does not exist.", 404);
        }

        var normalized = NormalizeMetadata(tags.Tags);
        var updated = record with { Tags = normalized };
        List<LogDbMutation> mutations = [];
        if (!string.IsNullOrWhiteSpace(record.VersionId))
        {
            mutations.Add(new LogDbPut(Keys.Version(bucketName, key, record.VersionId), Serialize(updated)));
        }

        var current = await Db.GetJsonAsync<XlObjectRecord>(Keys.CurrentObject(bucketName, key), cancellationToken);
        if (current is not null && string.Equals(current.ObjectId, record.ObjectId, StringComparison.Ordinal))
        {
            mutations.Add(new LogDbPut(Keys.CurrentObject(bucketName, key), Serialize(updated)));
        }

        await Db.PutBatchAsync(mutations, cancellationToken);
        await UpdateManifestTagsAsync(updated, normalized, cancellationToken);
        await EnqueueMatchingReplicationTasksAsync(
            bucketName,
            key,
            record.VersionId,
            normalized,
            isDeleteMarker: false,
            DateTimeOffset.UtcNow,
            deduplicateExistingRuleTasks: true,
            cancellationToken);
    }

    public Task DeleteObjectTaggingAsync(
        string bucketName,
        string key,
        string? versionId,
        CancellationToken cancellationToken)
    {
        Dictionary<string, string> emptyTags = [with(comparer: StringComparer.OrdinalIgnoreCase)];
        return PutObjectTaggingAsync(
            bucketName,
            key,
            versionId,
            new ObjectTagSet(emptyTags),
            cancellationToken);
    }

    public async Task<BucketLifecycleConfiguration?> GetBucketLifecycleAsync(
        string bucketName,
        CancellationToken cancellationToken)
    {
        await EnsureBucketAsync(bucketName, cancellationToken);
        return await Db.GetJsonAsync<BucketLifecycleConfiguration>(Keys.Lifecycle(bucketName), cancellationToken);
    }

    public async Task PutBucketLifecycleAsync(
        string bucketName,
        BucketLifecycleConfiguration configuration,
        CancellationToken cancellationToken)
    {
        await EnsureBucketAsync(bucketName, cancellationToken);
        await Db.PutJsonAsync(Keys.Lifecycle(bucketName), configuration, cancellationToken);
    }

    public async Task DeleteBucketLifecycleAsync(string bucketName, CancellationToken cancellationToken)
    {
        await EnsureBucketAsync(bucketName, cancellationToken);
        await Db.PutBatchAsync([new LogDbDelete(Keys.Lifecycle(bucketName))], cancellationToken);
    }

    public async Task<int> ApplyLifecycleRulesAsync(
        DateTimeOffset nowUtc,
        int maxItems,
        CancellationToken cancellationToken)
    {
        await EnsureInitializedAsync(cancellationToken);
        var limit = Math.Clamp(maxItems, 1, 100_000);
        var applied = 0;
        foreach (var bucket in await ListBucketsAsync(cancellationToken))
        {
            var config = await GetBucketLifecycleAsync(bucket.Name, cancellationToken);
            if (config is null)
            {
                continue;
            }

            foreach (var rule in config.Rules.Where(rule => string.Equals(rule.Status, "Enabled", StringComparison.OrdinalIgnoreCase)))
            {
                if (rule.ExpirationDays is int expirationDays)
                {
                    var cutoff = nowUtc.ToUniversalTime().Subtract(TimeSpan.FromDays(expirationDays));
                    var rows = await Db.ScanPrefixAsync(Keys.CurrentObjectPrefix(bucket.Name) + Escape(rule.Prefix ?? string.Empty), limit, null, cancellationToken);
                    foreach (var row in rows)
                    {
                        if (applied >= limit)
                        {
                            return applied;
                        }

                        var record = Deserialize<XlObjectRecord>(row.Value);
                        if (!record.IsDeleteMarker && record.LastModified <= cutoff)
                        {
                            await DeleteObjectAsync(record.BucketName, record.Key, cancellationToken);
                            applied++;
                        }
                    }
                }

                if (rule.NoncurrentVersionExpirationDays is int noncurrentDays)
                {
                    var current = (await Db.ScanPrefixAsync(Keys.CurrentObjectPrefix(bucket.Name), 100_000, null, cancellationToken))
                        .Select(row => Deserialize<XlObjectRecord>(row.Value))
                        .Where(row => !string.IsNullOrWhiteSpace(row.VersionId))
                        .ToDictionary(row => row.Key, row => row.VersionId, StringComparer.Ordinal);
                    var cutoff = nowUtc.ToUniversalTime().Subtract(TimeSpan.FromDays(noncurrentDays));
                    var versionRows = await Db.ScanPrefixAsync(Keys.VersionPrefix(bucket.Name), 100_000, null, cancellationToken);
                    foreach (var row in versionRows)
                    {
                        if (applied >= limit)
                        {
                            return applied;
                        }

                        var record = Deserialize<XlObjectRecord>(row.Value);
                        if ((rule.Prefix is null || record.Key.StartsWith(rule.Prefix, StringComparison.Ordinal))
                            && record.LastModified <= cutoff
                            && (!current.TryGetValue(record.Key, out var currentVersion) || currentVersion != record.VersionId))
                        {
                            if (!record.IsDeleteMarker
                                && await IsVersionProtectedAsync(
                                    record.BucketName,
                                    record.Key,
                                    record.VersionId,
                                    nowUtc,
                                    bypassGovernanceRetention: false,
                                    cancellationToken))
                            {
                                continue;
                            }

                            await Db.PutBatchAsync([
                                new LogDbDelete(Keys.Version(record.BucketName, record.Key, record.VersionId)),
                                new LogDbDelete(Keys.ObjectRetention(record.BucketName, record.Key, record.VersionId)),
                                new LogDbDelete(Keys.ObjectLegalHold(record.BucketName, record.Key, record.VersionId))
                            ], cancellationToken);
                            if (!record.IsDeleteMarker)
                            {
                                await DeleteObjectFilesQuietlyAsync(record, CancellationToken.None);
                            }

                            applied++;
                        }
                    }
                }

                if (rule.AbortIncompleteMultipartUploadDays is int abortDays)
                {
                    var cutoff = nowUtc.ToUniversalTime().Subtract(TimeSpan.FromDays(abortDays));
                    var uploads = await Db.ScanPrefixAsync(Keys.MultipartUploadPrefix(bucket.Name) + Escape(rule.Prefix ?? string.Empty), 100_000, null, cancellationToken);
                    foreach (var row in uploads)
                    {
                        if (applied >= limit)
                        {
                            return applied;
                        }

                        var upload = Deserialize<XlMultipartUploadRecord>(row.Value);
                        if (upload.InitiatedAt <= cutoff)
                        {
                            await AbortMultipartUploadAsync(upload.BucketName, upload.Key, upload.UploadId, cancellationToken);
                            applied++;
                        }
                    }
                }
            }
        }

        return applied;
    }

    public async Task<BucketCorsConfiguration?> GetBucketCorsAsync(string bucketName, CancellationToken cancellationToken)
    {
        await EnsureBucketAsync(bucketName, cancellationToken);
        return await Db.GetJsonAsync<BucketCorsConfiguration>(Keys.Cors(bucketName), cancellationToken);
    }

    public async Task PutBucketCorsAsync(
        string bucketName,
        BucketCorsConfiguration configuration,
        CancellationToken cancellationToken)
    {
        await EnsureBucketAsync(bucketName, cancellationToken);
        await Db.PutJsonAsync(Keys.Cors(bucketName), configuration, cancellationToken);
    }

    public async Task DeleteBucketCorsAsync(string bucketName, CancellationToken cancellationToken)
    {
        await EnsureBucketAsync(bucketName, cancellationToken);
        await Db.PutBatchAsync([new LogDbDelete(Keys.Cors(bucketName))], cancellationToken);
    }

    public async Task<BucketNotificationConfiguration?> GetBucketNotificationAsync(
        string bucketName,
        CancellationToken cancellationToken)
    {
        await EnsureBucketAsync(bucketName, cancellationToken);
        return await Db.GetJsonAsync<BucketNotificationConfiguration>(Keys.Notification(bucketName), cancellationToken);
    }

    public async Task PutBucketNotificationAsync(
        string bucketName,
        BucketNotificationConfiguration configuration,
        CancellationToken cancellationToken)
    {
        await EnsureBucketAsync(bucketName, cancellationToken);
        await Db.PutJsonAsync(Keys.Notification(bucketName), configuration, cancellationToken);
    }

    public async Task DeleteBucketNotificationAsync(string bucketName, CancellationToken cancellationToken)
    {
        await EnsureBucketAsync(bucketName, cancellationToken);
        await Db.PutBatchAsync([new LogDbDelete(Keys.Notification(bucketName))], cancellationToken);
    }

    private async Task UpdateManifestTagsAsync(
        XlObjectRecord record,
        IReadOnlyDictionary<string, string> tags,
        CancellationToken cancellationToken)
    {
        _manifestCache.TryRemove(record.ObjectId, out _);
        foreach (var disk in _disks)
        {
            var path = Path.Combine(disk.RootPath, ObjectManifestRelativePath(record.BucketName, record.ObjectId));
            if (!File.Exists(path))
            {
                continue;
            }

            var manifest = JsonSerializer.Deserialize(await File.ReadAllTextAsync(path, cancellationToken), XlJsonContext.Default.XlObjectManifest);
            if (manifest is null)
            {
                continue;
            }

            var updated = manifest with { Tags = tags };
            await File.WriteAllTextAsync(path, JsonSerializer.Serialize(updated, XlJsonContext.Default.XlObjectManifest), cancellationToken);
        }
    }
}
