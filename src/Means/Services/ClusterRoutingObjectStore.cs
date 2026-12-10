using System.Text;
using Means.Configuration;
using Means.Core;
using Means.Infrastructure.XlFs;
using Microsoft.Extensions.Options;

namespace Means.Services;

/// <summary>
/// Peer-to-peer multi-pool S3 routing coordinator implementing IObjectStore and IObjectLockStore.
/// In single-node mode every call passes directly through to the local XlFsStore with zero overhead.
/// In multi-pool mode it performs free-space-weighted pool selection on write, cross-pool fan-out
/// locate & streaming read on GET/HEAD, K-way HLC-deduplicated merge on LIST, and pool-encoded
/// direct routing for multipart uploads.
/// </summary>
public sealed class ClusterRoutingObjectStore : IObjectStore, IObjectLockStore
{
    private const char PoolPrefixSeparator = '~';

    private readonly XlFsStore _localStore;
    private readonly IClusterPeerClient _peerClient;
    private readonly IClusterControlPlaneCoordinator _controlPlane;
    private readonly FreeSpaceWeightedPoolPlanner _poolPlanner;
    private readonly IOptions<ClusterOptions> _clusterOptions;
    private readonly IOptions<XlFsOptions> _storageOptions;
    private readonly ILogger<ClusterRoutingObjectStore> _logger;

    public ClusterRoutingObjectStore(
        XlFsStore localStore,
        IClusterPeerClient peerClient,
        IClusterControlPlaneCoordinator controlPlane,
        FreeSpaceWeightedPoolPlanner poolPlanner,
        IOptions<ClusterOptions> clusterOptions,
        IOptions<XlFsOptions> storageOptions,
        ILogger<ClusterRoutingObjectStore> logger)
    {
        _localStore = localStore;
        _peerClient = peerClient;
        _controlPlane = controlPlane;
        _poolPlanner = poolPlanner;
        _clusterOptions = clusterOptions;
        _storageOptions = storageOptions;
        _logger = logger;
    }

    private bool IsMultiPool => _clusterOptions.Value.IsMultiPoolEnabled;

    private string SelfPoolId => _controlPlane.SelfPoolId;

    // -------------------------------------------------------------------------
    // Bucket & Control-Plane Operations (auto-synced via MeansLogDb interceptor)
    // -------------------------------------------------------------------------

    public Task<IReadOnlyList<BucketInfo>> ListBucketsAsync(CancellationToken cancellationToken) =>
        _localStore.ListBucketsAsync(cancellationToken);

    public Task<BucketInfo> CreateBucketAsync(string bucketName, CancellationToken cancellationToken) =>
        _localStore.CreateBucketAsync(bucketName, cancellationToken);

    public Task<BucketInfo?> GetBucketAsync(string bucketName, CancellationToken cancellationToken) =>
        _localStore.GetBucketAsync(bucketName, cancellationToken);

    public async Task DeleteBucketAsync(string bucketName, CancellationToken cancellationToken)
    {
        if (!IsMultiPool)
        {
            await _localStore.DeleteBucketAsync(bucketName, cancellationToken);
            return;
        }

        // Verify bucket is empty across ALL pools before removing control-plane bucket record.
        var (topology, targets, offlinePools) = await ResolveAllPoolTargetsAsync(cancellationToken);
        if (offlinePools.Count > 0)
        {
            throw new MeansException(
                MeansErrorCodes.SlowDown,
                $"Cannot verify bucket emptiness while storage pool(s) [{string.Join(", ", offlinePools)}] are offline.",
                503);
        }

        var checkTasks = targets.Select(async target =>
        {
            if (target.IsLocal)
            {
                return await _localStore.HasLocalBucketObjectsAsync(bucketName, cancellationToken);
            }

            var list = await _peerClient.ListPoolAsync(
                target.Endpoint,
                target.PoolId,
                new PoolListRequest("versions", bucketName, null, null, null, null, null, null, 1),
                cancellationToken);
            return list.Objects.Count > 0;
        });

        var hasAny = await Task.WhenAll(checkTasks);
        if (hasAny.Any(flag => flag))
        {
            throw new MeansException(MeansErrorCodes.BucketNotEmpty, "The bucket you tried to delete is not empty.", 409);
        }

        await _localStore.DeleteBucketAsync(bucketName, cancellationToken);
    }

    public Task<BucketVersioningInfo> GetBucketVersioningAsync(string bucketName, CancellationToken cancellationToken) =>
        _localStore.GetBucketVersioningAsync(bucketName, cancellationToken);

    public Task<BucketVersioningInfo> PutBucketVersioningAsync(string bucketName, string status, CancellationToken cancellationToken) =>
        _localStore.PutBucketVersioningAsync(bucketName, status, cancellationToken);

    public Task<BucketLifecycleConfiguration?> GetBucketLifecycleAsync(string bucketName, CancellationToken cancellationToken) =>
        _localStore.GetBucketLifecycleAsync(bucketName, cancellationToken);

    public Task PutBucketLifecycleAsync(string bucketName, BucketLifecycleConfiguration configuration, CancellationToken cancellationToken) =>
        _localStore.PutBucketLifecycleAsync(bucketName, configuration, cancellationToken);

    public Task DeleteBucketLifecycleAsync(string bucketName, CancellationToken cancellationToken) =>
        _localStore.DeleteBucketLifecycleAsync(bucketName, cancellationToken);

    public Task<int> ApplyLifecycleRulesAsync(DateTimeOffset nowUtc, int maxItems, CancellationToken cancellationToken) =>
        _localStore.ApplyLifecycleRulesAsync(nowUtc, maxItems, cancellationToken);

    public Task<BucketCorsConfiguration?> GetBucketCorsAsync(string bucketName, CancellationToken cancellationToken) =>
        _localStore.GetBucketCorsAsync(bucketName, cancellationToken);

    public Task PutBucketCorsAsync(string bucketName, BucketCorsConfiguration configuration, CancellationToken cancellationToken) =>
        _localStore.PutBucketCorsAsync(bucketName, configuration, cancellationToken);

    public Task DeleteBucketCorsAsync(string bucketName, CancellationToken cancellationToken) =>
        _localStore.DeleteBucketCorsAsync(bucketName, cancellationToken);

    public Task<BucketNotificationConfiguration?> GetBucketNotificationAsync(string bucketName, CancellationToken cancellationToken) =>
        _localStore.GetBucketNotificationAsync(bucketName, cancellationToken);

    public Task PutBucketNotificationAsync(string bucketName, BucketNotificationConfiguration configuration, CancellationToken cancellationToken) =>
        _localStore.PutBucketNotificationAsync(bucketName, configuration, cancellationToken);

    public Task DeleteBucketNotificationAsync(string bucketName, CancellationToken cancellationToken) =>
        _localStore.DeleteBucketNotificationAsync(bucketName, cancellationToken);

    public Task<ObjectScrubResult> ScrubObjectReplicasAsync(int maxItems, CancellationToken cancellationToken) =>
        _localStore.ScrubObjectReplicasAsync(maxItems, cancellationToken);

    // -------------------------------------------------------------------------
    // Object Write (Free-Space Weighted Pool Selection + In-Place Overwrite)
    // -------------------------------------------------------------------------

    public async Task<ObjectInfo> PutObjectAsync(PutObjectRequest request, CancellationToken cancellationToken)
    {
        if (!IsMultiPool)
        {
            return await _localStore.PutObjectAsync(request, cancellationToken);
        }

        // Validate bucket exists via local synced control-plane metadata.
        var bucket = await _localStore.GetBucketAsync(request.BucketName, cancellationToken);
        if (bucket is null)
        {
            throw new MeansException(MeansErrorCodes.NoSuchBucket, "The specified bucket does not exist.", 404);
        }

        var versioning = await _localStore.GetBucketVersioningAsync(request.BucketName, cancellationToken);
        var isVersioned = string.Equals(versioning.Status, BucketVersioningStatuses.Enabled, StringComparison.Ordinal);

        string? existingPoolId = null;
        if (!isVersioned)
        {
            var (located, _) = await LocateBestAcrossPoolsAsync(request.BucketName, request.Key, versionId: null, cancellationToken);
            if (located is { Found: true, IsDeleteMarker: false })
            {
                existingPoolId = located.PoolId;
            }
        }

        var contentLength = request.ExpectedContentLength is >= 0
            ? request.ExpectedContentLength.Value
            : request.Content.CanSeek
                ? Math.Max(0, request.Content.Length - request.Content.Position)
                : 0L;
        var topology = await GetCurrentTopologyAsync(cancellationToken);
        var targetPoolId = SelectTargetPoolForWrite(topology, contentLength, preferredPoolId: existingPoolId, excludedPoolIds: null);
        var result = await PutObjectToExplicitPoolAsync(targetPoolId, request, topology, cancellationToken);

        // If an unversioned overwrite had to spill from a full/draining pool to a new pool, clean up the stale copy.
        if (!isVersioned
            && !string.IsNullOrWhiteSpace(existingPoolId)
            && !string.Equals(existingPoolId, targetPoolId, StringComparison.Ordinal))
        {
            var cleanupClock = _controlPlane.NextClock().Format();
            try
            {
                await DeleteOnSpecificPoolAsync(
                    existingPoolId,
                    request.BucketName,
                    request.Key,
                    versionId: null,
                    bypassGovernanceRetention: true,
                    onlyIfOlderThanClock: cleanupClock,
                    topology,
                    cancellationToken);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                _logger.LogWarning(
                    ex,
                    "Failed to delete superseded copy of {Bucket}/{Key} from pool {OldPoolId} after moving to {NewPoolId}; HLC ordering protects reads.",
                    request.BucketName,
                    request.Key,
                    existingPoolId,
                    targetPoolId);
            }
        }

        return result;
    }

    public async Task<ObjectInfo> PutObjectToExplicitPoolAsync(
        string targetPoolId,
        PutObjectRequest request,
        ClusterTopology? topology,
        CancellationToken cancellationToken)
    {
        if (string.Equals(targetPoolId, SelfPoolId, StringComparison.Ordinal))
        {
            return await _localStore.PutObjectAsync(request, cancellationToken);
        }

        topology ??= await GetCurrentTopologyAsync(cancellationToken);
        var endpoint = ResolvePoolNodeEndpoint(targetPoolId, topology, request.BucketName, request.Key)
            ?? throw new MeansException(MeansErrorCodes.SlowDown, $"No online node available for storage pool '{targetPoolId}'.", 503);
        return await _peerClient.PutObjectAsync(endpoint, targetPoolId, request, cancellationToken);
    }

    // -------------------------------------------------------------------------
    // Object Read & Head (Cross-Pool Fan-out Locate + HLC Resolution)
    // -------------------------------------------------------------------------

    public Task<ObjectData> GetObjectAsync(string bucketName, string key, CancellationToken cancellationToken) =>
        GetObjectAsync(bucketName, key, versionId: null, cancellationToken);

    public async Task<ObjectData> GetObjectAsync(string bucketName, string key, string? versionId, CancellationToken cancellationToken)
    {
        if (!IsMultiPool)
        {
            return await _localStore.GetObjectAsync(bucketName, key, versionId, cancellationToken);
        }

        var (located, offlinePools) = await LocateBestAcrossPoolsAsync(bucketName, key, versionId, cancellationToken);
        if (located is null || !located.Found)
        {
            ThrowNotFoundOrDegraded(offlinePools, versionId);
        }

        if (located!.IsDeleteMarker && string.IsNullOrWhiteSpace(versionId))
        {
            throw new MeansException(MeansErrorCodes.NoSuchKey, "The specified key does not exist.", 404);
        }

        if (string.Equals(located.PoolId, SelfPoolId, StringComparison.Ordinal))
        {
            return await _localStore.GetObjectAsync(bucketName, key, versionId, cancellationToken);
        }

        var topology = await GetCurrentTopologyAsync(cancellationToken);
        var endpoint = ResolveNodeEndpointById(located.NodeId, topology)
            ?? ResolvePoolNodeEndpoint(located.PoolId, topology, bucketName, key)
            ?? throw new MeansException(MeansErrorCodes.SlowDown, $"Storage pool '{located.PoolId}' is currently unreachable.", 503);
        return await _peerClient.GetObjectAsync(endpoint, located.PoolId, bucketName, key, versionId, cancellationToken);
    }

    public Task<ObjectInfo> HeadObjectAsync(string bucketName, string key, CancellationToken cancellationToken) =>
        HeadObjectAsync(bucketName, key, versionId: null, cancellationToken);

    public async Task<ObjectInfo> HeadObjectAsync(string bucketName, string key, string? versionId, CancellationToken cancellationToken)
    {
        if (!IsMultiPool)
        {
            return await _localStore.HeadObjectAsync(bucketName, key, versionId, cancellationToken);
        }

        var (located, offlinePools) = await LocateBestAcrossPoolsAsync(bucketName, key, versionId, cancellationToken);
        if (located is null || !located.Found)
        {
            ThrowNotFoundOrDegraded(offlinePools, versionId);
        }

        if (located!.IsDeleteMarker && string.IsNullOrWhiteSpace(versionId))
        {
            throw new MeansException(MeansErrorCodes.NoSuchKey, "The specified key does not exist.", 404);
        }

        return ToObjectInfo(bucketName, key, located);
    }

    // -------------------------------------------------------------------------
    // ListObjects / ListObjectVersions / ListMultipartUploads (K-Way Merge)
    // -------------------------------------------------------------------------

    public async Task<ListObjectsResult> ListObjectsAsync(
        string bucketName,
        ListObjectsOptions options,
        CancellationToken cancellationToken)
    {
        if (!IsMultiPool)
        {
            return await _localStore.ListObjectsAsync(bucketName, options, cancellationToken);
        }

        var bucket = await _localStore.GetBucketAsync(bucketName, cancellationToken);
        if (bucket is null)
        {
            throw new MeansException(MeansErrorCodes.NoSuchBucket, "The specified bucket does not exist.", 404);
        }

        var (_, targets, offlinePools) = await ResolveAllPoolTargetsAsync(cancellationToken);
        if (offlinePools.Count > 0)
        {
            throw new MeansException(
                MeansErrorCodes.SlowDown,
                $"Cannot list objects while storage pool(s) [{string.Join(", ", offlinePools)}] are offline.",
                503);
        }

        var maxKeys = Math.Clamp(options.MaxKeys, 1, 1000);
        var resumeAfter = DecodeContinuationToken(options.ContinuationToken) ?? options.StartAfter;
        var delimiter = string.IsNullOrEmpty(options.Delimiter) ? null : options.Delimiter;
        var perPoolLimit = Math.Min(1000, maxKeys + 1);
        var listReq = new PoolListRequest(
            Kind: "objects",
            BucketName: bucketName,
            Prefix: options.Prefix,
            Delimiter: delimiter,
            StartAfter: resumeAfter,
            KeyMarker: null,
            VersionIdMarker: null,
            UploadIdMarker: null,
            MaxKeys: perPoolLimit);

        var responses = await Task.WhenAll(targets.Select(target =>
            target.IsLocal
                ? _localStore.ListLocalPoolAsync(listReq, cancellationToken)
                : _peerClient.ListPoolAsync(target.Endpoint, target.PoolId, listReq, cancellationToken)));

        // K-way deduplication by Key keeping highest HLC clock.
        Dictionary<string, PoolListedObjectItem> bestByKey = [with(comparer: StringComparer.Ordinal)];
        SortedSet<string> mergedCommonPrefixes = [with(comparer: StringComparer.Ordinal)];
        foreach (var response in responses)
        {
            foreach (var cp in response.CommonPrefixes)
            {
                if (!string.IsNullOrEmpty(resumeAfter) && string.CompareOrdinal(cp, resumeAfter) <= 0)
                {
                    continue;
                }

                mergedCommonPrefixes.Add(cp);
            }

            foreach (var item in response.Objects)
            {
                if (!string.IsNullOrEmpty(resumeAfter) && string.CompareOrdinal(item.Key, resumeAfter) <= 0)
                {
                    continue;
                }

                if (!bestByKey.TryGetValue(item.Key, out var existing)
                    || HlcTimestamp.CompareStrings(item.WriteClock, item.LastModified, existing.WriteClock, existing.LastModified) > 0)
                {
                    bestByKey[item.Key] = item;
                }
            }
        }

        var orderedObjects = bestByKey.Values
            .Where(item => !item.IsDeleteMarker)
            .OrderBy(item => item.Key, StringComparer.Ordinal)
            .ToArray();
        var orderedPrefixes = mergedCommonPrefixes.ToArray();

        // Interleaved K-way merge of Objects and CommonPrefixes in strict ordinal order up to maxKeys.
        List<ListedObject> pageObjects = [];
        List<string> commonPrefixes = [];
        var objIdx = 0;
        var prefixIdx = 0;
        string? lastReturnedMarker = null;
        while ((objIdx < orderedObjects.Length || prefixIdx < orderedPrefixes.Length)
               && (pageObjects.Count + commonPrefixes.Count) < maxKeys)
        {
            var takePrefix = prefixIdx < orderedPrefixes.Length
                && (objIdx >= orderedObjects.Length
                    || string.CompareOrdinal(orderedPrefixes[prefixIdx], orderedObjects[objIdx].Key) <= 0);
            if (takePrefix)
            {
                var cp = orderedPrefixes[prefixIdx++];
                commonPrefixes.Add(cp);
                lastReturnedMarker = cp;
            }
            else
            {
                var item = orderedObjects[objIdx++];
                pageObjects.Add(new ListedObject(
                    item.Key,
                    item.ETag,
                    item.ContentLength,
                    item.LastModified,
                    item.ContentType ?? "application/octet-stream",
                    item.StorageClass));
                lastReturnedMarker = item.Key;
            }
        }

        var hasMoreMerged = objIdx < orderedObjects.Length || prefixIdx < orderedPrefixes.Length;
        var isTruncated = hasMoreMerged || responses.Any(r => r.IsTruncated);
        if (isTruncated && lastReturnedMarker is null)
        {
            // All returned entries were delete markers while a pool still has more keys; advance past max raw key.
            lastReturnedMarker = bestByKey.Keys.OrderBy(k => k, StringComparer.Ordinal).LastOrDefault();
        }

        var nextToken = isTruncated && lastReturnedMarker is not null ? EncodeContinuationToken(lastReturnedMarker) : null;
        return new ListObjectsResult(
            bucketName,
            options.Prefix,
            options.Delimiter,
            pageObjects.Count + commonPrefixes.Count,
            isTruncated,
            nextToken,
            pageObjects,
            commonPrefixes,
            maxKeys,
            isTruncated ? lastReturnedMarker : null);
    }

    public async Task<ListObjectVersionsResult> ListObjectVersionsAsync(
        string bucketName,
        ListObjectVersionsOptions options,
        CancellationToken cancellationToken)
    {
        if (!IsMultiPool)
        {
            return await _localStore.ListObjectVersionsAsync(bucketName, options, cancellationToken);
        }

        var bucket = await _localStore.GetBucketAsync(bucketName, cancellationToken);
        if (bucket is null)
        {
            throw new MeansException(MeansErrorCodes.NoSuchBucket, "The specified bucket does not exist.", 404);
        }

        var (_, targets, offlinePools) = await ResolveAllPoolTargetsAsync(cancellationToken);
        if (offlinePools.Count > 0)
        {
            throw new MeansException(
                MeansErrorCodes.SlowDown,
                $"Cannot list object versions while storage pool(s) [{string.Join(", ", offlinePools)}] are offline.",
                503);
        }

        var maxKeys = Math.Clamp(options.MaxKeys, 1, 1000);
        var listReq = new PoolListRequest(
            Kind: "versions",
            BucketName: bucketName,
            Prefix: options.Prefix,
            Delimiter: options.Delimiter,
            StartAfter: null,
            KeyMarker: options.KeyMarker,
            VersionIdMarker: options.VersionIdMarker,
            UploadIdMarker: null,
            MaxKeys: maxKeys);

        var responses = await Task.WhenAll(targets.Select(target =>
            target.IsLocal
                ? _localStore.ListLocalPoolAsync(listReq, cancellationToken)
                : _peerClient.ListPoolAsync(target.Endpoint, target.PoolId, listReq, cancellationToken)));

        // Merge versions across pools, compute global IsLatest per key by highest WriteClock.
        var allVersions = responses
            .SelectMany(r => r.Objects)
            .GroupBy(item => (item.Key, item.VersionId))
            .Select(g => g.OrderByDescending(x => x.WriteClock, StringComparer.Ordinal).First())
            .ToArray();

        var latestByKey = allVersions
            .GroupBy(item => item.Key, StringComparer.Ordinal)
            .ToDictionary(
                g => g.Key,
                g => g.OrderByDescending(x => x.WriteClock, StringComparer.Ordinal).First().VersionId,
                StringComparer.Ordinal);

        var ordered = allVersions
            .OrderBy(item => item.Key, StringComparer.Ordinal)
            .ThenByDescending(item => item.WriteClock, StringComparer.Ordinal)
            .Select(item => new ListedObjectVersion(
                item.Key,
                item.VersionId,
                string.Equals(latestByKey[item.Key], item.VersionId, StringComparison.Ordinal),
                item.IsDeleteMarker,
                item.ETag,
                item.ContentLength,
                item.LastModified,
                item.StorageClass))
            .ToArray();

        var commonPrefixes = responses
            .SelectMany(r => r.CommonPrefixes)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(p => p, StringComparer.Ordinal)
            .ToArray();

        var truncated = ordered.Length > maxKeys || responses.Any(r => r.IsTruncated);
        var page = ordered.Take(maxKeys).ToArray();
        var last = page.Length > 0 ? page[^1] : null;
        return new ListObjectVersionsResult(
            bucketName,
            options.Prefix,
            options.Delimiter,
            options.KeyMarker,
            options.VersionIdMarker,
            maxKeys,
            truncated,
            truncated ? last?.Key : null,
            truncated ? last?.VersionId : null,
            page,
            commonPrefixes);
    }

    // -------------------------------------------------------------------------
    // Multipart Uploads (Pool-Encoded UploadId => O(1) Direct Route)
    // -------------------------------------------------------------------------

    public async Task<MultipartUploadInfo> InitiateMultipartUploadAsync(
        InitiateMultipartUploadRequest request,
        CancellationToken cancellationToken)
    {
        if (!IsMultiPool)
        {
            return await _localStore.InitiateMultipartUploadAsync(request, cancellationToken);
        }

        var bucket = await _localStore.GetBucketAsync(request.BucketName, cancellationToken);
        if (bucket is null)
        {
            throw new MeansException(MeansErrorCodes.NoSuchBucket, "The specified bucket does not exist.", 404);
        }

        var topology = await GetCurrentTopologyAsync(cancellationToken);
        var targetPoolId = SelectTargetPoolForWrite(topology, contentLength: 0, preferredPoolId: null, excludedPoolIds: null);
        var encodedUploadId = EncodePoolUploadId(targetPoolId, Guid.NewGuid().ToString("N"));

        if (string.Equals(targetPoolId, SelfPoolId, StringComparison.Ordinal))
        {
            return await _localStore.InitiateMultipartUploadWithExplicitIdAsync(request, encodedUploadId, cancellationToken);
        }

        var endpoint = ResolvePoolNodeEndpoint(targetPoolId, topology, request.BucketName, request.Key)
            ?? throw new MeansException(MeansErrorCodes.SlowDown, $"No online node available for storage pool '{targetPoolId}'.", 503);
        return await _peerClient.InitiateMultipartUploadAsync(
            endpoint,
            targetPoolId,
            new PoolMultipartInitiateRequest(
                request.BucketName,
                request.Key,
                request.ContentType,
                request.Metadata,
                request.CacheControl,
                request.ContentDisposition,
                request.ServerSideEncryption,
                request.KmsKeyId,
                request.StorageClass,
                request.Retention,
                request.LegalHold,
                encodedUploadId),
            cancellationToken);
    }

    public async Task<MultipartPartInfo> UploadPartAsync(UploadPartRequest request, CancellationToken cancellationToken)
    {
        if (!IsMultiPool)
        {
            return await _localStore.UploadPartAsync(request, cancellationToken);
        }

        var targetPoolId = ResolvePoolFromUploadId(request.UploadId);
        if (string.Equals(targetPoolId, SelfPoolId, StringComparison.Ordinal))
        {
            return await _localStore.UploadPartAsync(request, cancellationToken);
        }

        var topology = await GetCurrentTopologyAsync(cancellationToken);
        var endpoint = ResolvePoolNodeEndpoint(targetPoolId, topology, request.BucketName, request.Key)
            ?? throw new MeansException(MeansErrorCodes.SlowDown, $"Storage pool '{targetPoolId}' is currently unreachable.", 503);
        return await _peerClient.UploadPartAsync(endpoint, targetPoolId, request, cancellationToken);
    }

    public async Task<ObjectInfo> CompleteMultipartUploadAsync(
        CompleteMultipartUploadRequest request,
        CancellationToken cancellationToken)
    {
        if (!IsMultiPool)
        {
            return await _localStore.CompleteMultipartUploadAsync(request, cancellationToken);
        }

        var targetPoolId = ResolvePoolFromUploadId(request.UploadId);
        var versioning = await _localStore.GetBucketVersioningAsync(request.BucketName, cancellationToken);
        var isVersioned = string.Equals(versioning.Status, BucketVersioningStatuses.Enabled, StringComparison.Ordinal);
        string? existingPoolId = null;
        if (!isVersioned)
        {
            var (located, _) = await LocateBestAcrossPoolsAsync(request.BucketName, request.Key, null, cancellationToken);
            if (located is { Found: true, IsDeleteMarker: false })
            {
                existingPoolId = located.PoolId;
            }
        }

        ObjectInfo result;
        var topology = await GetCurrentTopologyAsync(cancellationToken);
        if (string.Equals(targetPoolId, SelfPoolId, StringComparison.Ordinal))
        {
            result = await _localStore.CompleteMultipartUploadAsync(request, cancellationToken);
        }
        else
        {
            var endpoint = ResolvePoolNodeEndpoint(targetPoolId, topology, request.BucketName, request.Key)
                ?? throw new MeansException(MeansErrorCodes.SlowDown, $"Storage pool '{targetPoolId}' is currently unreachable.", 503);
            result = await _peerClient.CompleteMultipartUploadAsync(
                endpoint,
                targetPoolId,
                new PoolMultipartCompleteRequest(request.BucketName, request.Key, request.UploadId, request.Parts),
                cancellationToken);
        }

        if (!isVersioned
            && !string.IsNullOrWhiteSpace(existingPoolId)
            && !string.Equals(existingPoolId, targetPoolId, StringComparison.Ordinal))
        {
            try
            {
                await DeleteOnSpecificPoolAsync(
                    existingPoolId,
                    request.BucketName,
                    request.Key,
                    null,
                    bypassGovernanceRetention: true,
                    onlyIfOlderThanClock: _controlPlane.NextClock().Format(),
                    topology,
                    cancellationToken);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                _logger.LogWarning(ex, "Failed to clean up older copy of {Bucket}/{Key} on pool {OldPoolId} after multipart completion.", request.BucketName, request.Key, existingPoolId);
            }
        }

        return result;
    }

    public async Task AbortMultipartUploadAsync(string bucketName, string key, string uploadId, CancellationToken cancellationToken)
    {
        if (!IsMultiPool)
        {
            await _localStore.AbortMultipartUploadAsync(bucketName, key, uploadId, cancellationToken);
            return;
        }

        var targetPoolId = ResolvePoolFromUploadId(uploadId);
        if (string.Equals(targetPoolId, SelfPoolId, StringComparison.Ordinal))
        {
            await _localStore.AbortMultipartUploadAsync(bucketName, key, uploadId, cancellationToken);
            return;
        }

        var topology = await GetCurrentTopologyAsync(cancellationToken);
        var endpoint = ResolvePoolNodeEndpoint(targetPoolId, topology, bucketName, key)
            ?? throw new MeansException(MeansErrorCodes.SlowDown, $"Storage pool '{targetPoolId}' is currently unreachable.", 503);
        await _peerClient.AbortMultipartUploadAsync(endpoint, targetPoolId, bucketName, key, uploadId, cancellationToken);
    }

    public async Task<ListPartsResult> ListPartsAsync(
        string bucketName,
        string key,
        string uploadId,
        int partNumberMarker,
        int maxParts,
        CancellationToken cancellationToken)
    {
        if (!IsMultiPool)
        {
            return await _localStore.ListPartsAsync(bucketName, key, uploadId, partNumberMarker, maxParts, cancellationToken);
        }

        var targetPoolId = ResolvePoolFromUploadId(uploadId);
        if (string.Equals(targetPoolId, SelfPoolId, StringComparison.Ordinal))
        {
            return await _localStore.ListPartsAsync(bucketName, key, uploadId, partNumberMarker, maxParts, cancellationToken);
        }

        var topology = await GetCurrentTopologyAsync(cancellationToken);
        var endpoint = ResolvePoolNodeEndpoint(targetPoolId, topology, bucketName, key)
            ?? throw new MeansException(MeansErrorCodes.SlowDown, $"Storage pool '{targetPoolId}' is currently unreachable.", 503);
        return await _peerClient.ListPartsAsync(endpoint, targetPoolId, bucketName, key, uploadId, partNumberMarker, maxParts, cancellationToken);
    }

    public async Task<ListMultipartUploadsResult> ListMultipartUploadsAsync(
        string bucketName,
        ListMultipartUploadsOptions options,
        CancellationToken cancellationToken)
    {
        if (!IsMultiPool)
        {
            return await _localStore.ListMultipartUploadsAsync(bucketName, options, cancellationToken);
        }

        var (_, targets, offlinePools) = await ResolveAllPoolTargetsAsync(cancellationToken);
        if (offlinePools.Count > 0)
        {
            throw new MeansException(
                MeansErrorCodes.SlowDown,
                $"Cannot list multipart uploads while storage pool(s) [{string.Join(", ", offlinePools)}] are offline.",
                503);
        }

        var maxUploads = Math.Clamp(options.MaxUploads, 1, 1000);
        var listReq = new PoolListRequest(
            Kind: "multiparts",
            BucketName: bucketName,
            Prefix: options.Prefix,
            Delimiter: options.Delimiter,
            StartAfter: null,
            KeyMarker: options.KeyMarker,
            VersionIdMarker: null,
            UploadIdMarker: options.UploadIdMarker,
            MaxKeys: maxUploads);

        var responses = await Task.WhenAll(targets.Select(target =>
            target.IsLocal
                ? _localStore.ListLocalPoolAsync(listReq, cancellationToken)
                : _peerClient.ListPoolAsync(target.Endpoint, target.PoolId, listReq, cancellationToken)));

        var uploads = responses
            .SelectMany(r => r.MultipartUploads)
            .OrderBy(u => u.Key, StringComparer.Ordinal)
            .ThenBy(u => u.UploadId, StringComparer.Ordinal)
            .ToArray();
        var commonPrefixes = responses
            .SelectMany(r => r.CommonPrefixes)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(p => p, StringComparer.Ordinal)
            .ToArray();
        var isTruncated = uploads.Length > maxUploads || responses.Any(r => r.IsTruncated);
        var page = uploads.Take(maxUploads).ToArray();
        var last = page.Length > 0 ? page[^1] : null;
        return new ListMultipartUploadsResult(
            bucketName,
            options.Prefix,
            options.Delimiter,
            options.KeyMarker,
            options.UploadIdMarker,
            maxUploads,
            isTruncated,
            isTruncated ? last?.Key : null,
            isTruncated ? last?.UploadId : null,
            page,
            commonPrefixes);
    }

    // -------------------------------------------------------------------------
    // Delete & Copy
    // -------------------------------------------------------------------------

    public async Task DeleteObjectAsync(string bucketName, string key, CancellationToken cancellationToken)
    {
        await DeleteObjectAsync(bucketName, key, versionId: null, bypassGovernanceRetention: false, cancellationToken);
    }

    public Task<DeleteObjectResult> DeleteObjectAsync(string bucketName, string key, string? versionId, CancellationToken cancellationToken) =>
        DeleteObjectAsync(bucketName, key, versionId, bypassGovernanceRetention: false, cancellationToken);

    public async Task<DeleteObjectResult> DeleteObjectAsync(
        string bucketName,
        string key,
        string? versionId,
        bool bypassGovernanceRetention,
        CancellationToken cancellationToken)
    {
        if (!IsMultiPool)
        {
            return await _localStore.DeleteObjectAsync(bucketName, key, versionId, bypassGovernanceRetention, cancellationToken);
        }

        var (topology, targets, offlinePools) = await ResolveAllPoolTargetsAsync(cancellationToken);
        var versioning = await _localStore.GetBucketVersioningAsync(bucketName, cancellationToken);
        var isVersioned = string.Equals(versioning.Status, BucketVersioningStatuses.Enabled, StringComparison.Ordinal);

        if (!string.IsNullOrWhiteSpace(versionId))
        {
            var (located, _) = await LocateBestAcrossPoolsAsync(bucketName, key, versionId, cancellationToken);
            if (located is null || !located.Found)
            {
                if (offlinePools.Count > 0)
                {
                    throw new MeansException(MeansErrorCodes.SlowDown, "Cannot delete object version while one or more pools are offline.", 503);
                }

                return new DeleteObjectResult(bucketName, key, versionId, false);
            }

            return await DeleteOnSpecificPoolAsync(
                located.PoolId,
                bucketName,
                key,
                versionId,
                bypassGovernanceRetention,
                onlyIfOlderThanClock: null,
                topology,
                cancellationToken);
        }

        if (isVersioned)
        {
            // Place delete marker on the pool currently holding the latest version (or any active pool).
            var (located, _) = await LocateBestAcrossPoolsAsync(bucketName, key, null, cancellationToken);
            var targetPoolId = located is { Found: true }
                ? located.PoolId
                : SelectTargetPoolForWrite(topology, 0, preferredPoolId: SelfPoolId, excludedPoolIds: null);
            return await DeleteOnSpecificPoolAsync(
                targetPoolId,
                bucketName,
                key,
                versionId: null,
                bypassGovernanceRetention,
                onlyIfOlderThanClock: null,
                topology,
                cancellationToken);
        }

        // Non-versioned delete: remove from every pool that holds the key so no stale copy survives.
        var allMatches = await LocateAllMatchesAsync(bucketName, key, versionId: null, targets, cancellationToken);
        if (allMatches.Count == 0)
        {
            if (offlinePools.Count > 0)
            {
                throw new MeansException(MeansErrorCodes.SlowDown, "Cannot delete object while one or more pools are offline.", 503);
            }

            return new DeleteObjectResult(bucketName, key, null, false);
        }

        DeleteObjectResult? lastResult = null;
        foreach (var match in allMatches)
        {
            lastResult = await DeleteOnSpecificPoolAsync(
                match.PoolId,
                bucketName,
                key,
                versionId: null,
                bypassGovernanceRetention,
                onlyIfOlderThanClock: null,
                topology,
                cancellationToken);
        }

        return lastResult ?? new DeleteObjectResult(bucketName, key, null, false);
    }

    public Task<BatchDeleteResult> DeleteObjectsAsync(
        string bucketName,
        IReadOnlyList<BatchDeleteObjectIdentifier> objects,
        CancellationToken cancellationToken) =>
        DeleteObjectsAsync(bucketName, objects, bypassGovernanceRetention: false, cancellationToken);

    public async Task<BatchDeleteResult> DeleteObjectsAsync(
        string bucketName,
        IReadOnlyList<BatchDeleteObjectIdentifier> objects,
        bool bypassGovernanceRetention,
        CancellationToken cancellationToken)
    {
        if (!IsMultiPool)
        {
            return await _localStore.DeleteObjectsAsync(bucketName, objects, bypassGovernanceRetention, cancellationToken);
        }

        List<DeleteObjectResult> deleted = [];
        List<BatchDeleteError> errors = [];
        foreach (var item in objects)
        {
            try
            {
                var result = await DeleteObjectAsync(
                    bucketName,
                    item.Key,
                    item.VersionId,
                    bypassGovernanceRetention,
                    cancellationToken);
                deleted.Add(result);
            }
            catch (MeansException ex)
            {
                errors.Add(new BatchDeleteError(item.Key, item.VersionId, ex.Code, ex.Message));
            }
        }

        return new BatchDeleteResult(bucketName, deleted, errors);
    }

    public async Task<ObjectInfo> CopyObjectAsync(CopyObjectRequest request, CancellationToken cancellationToken)
    {
        if (!IsMultiPool)
        {
            return await _localStore.CopyObjectAsync(request, cancellationToken);
        }

        var (source, offlinePools) = await LocateBestAcrossPoolsAsync(
            request.SourceBucket,
            request.SourceKey,
            request.SourceVersionId,
            cancellationToken);
        if (source is null || !source.Found || (source.IsDeleteMarker && string.IsNullOrWhiteSpace(request.SourceVersionId)))
        {
            ThrowNotFoundOrDegraded(offlinePools, request.SourceVersionId);
        }

        var topology = await GetCurrentTopologyAsync(cancellationToken);
        var replaceMetadata = string.Equals(request.MetadataDirective, "REPLACE", StringComparison.OrdinalIgnoreCase);
        var destMetadata = replaceMetadata
            ? request.Metadata
            : (source!.Metadata ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase));
        var destContentType = replaceMetadata && !string.IsNullOrWhiteSpace(request.ContentType)
            ? request.ContentType!
            : (source!.ContentType ?? "application/octet-stream");
        var destCacheControl = replaceMetadata ? request.CacheControl : source!.CacheControl;
        var destContentDisposition = replaceMetadata ? request.ContentDisposition : source!.ContentDisposition;
        var destStorageClass = !string.IsNullOrWhiteSpace(request.StorageClass) ? request.StorageClass : source!.StorageClass;

        // Stream directly from source pool into PutObjectAsync (which chooses optimal target pool).
        await using var sourceData = await GetObjectAsync(
            request.SourceBucket,
            request.SourceKey,
            request.SourceVersionId,
            cancellationToken);

        return await PutObjectAsync(
            new PutObjectRequest(
                request.DestinationBucket,
                request.DestinationKey,
                sourceData.Content,
                destContentType,
                destMetadata,
                destCacheControl,
                destContentDisposition,
                ServerSideEncryption: request.ServerSideEncryption,
                KmsKeyId: request.KmsKeyId,
                StorageClass: destStorageClass,
                Retention: request.Retention,
                LegalHold: request.LegalHold,
                TenantId: request.TenantId,
                Tags: source!.Tags),
            cancellationToken);
    }

    // -------------------------------------------------------------------------
    // Tagging & Object Lock
    // -------------------------------------------------------------------------

    public async Task<ObjectTagSet> GetObjectTaggingAsync(string bucketName, string key, string? versionId, CancellationToken cancellationToken)
    {
        if (!IsMultiPool)
        {
            return await _localStore.GetObjectTaggingAsync(bucketName, key, versionId, cancellationToken);
        }

        var located = await RequireLocatedObjectAsync(bucketName, key, versionId, cancellationToken);
        if (string.Equals(located.PoolId, SelfPoolId, StringComparison.Ordinal))
        {
            return await _localStore.GetObjectTaggingAsync(bucketName, key, versionId, cancellationToken);
        }

        var endpoint = await RequireNodeEndpointAsync(located, bucketName, key, cancellationToken);
        return await _peerClient.GetObjectTaggingAsync(endpoint, located.PoolId, bucketName, key, versionId, cancellationToken);
    }

    public async Task PutObjectTaggingAsync(string bucketName, string key, string? versionId, ObjectTagSet tags, CancellationToken cancellationToken)
    {
        if (!IsMultiPool)
        {
            await _localStore.PutObjectTaggingAsync(bucketName, key, versionId, tags, cancellationToken);
            return;
        }

        var located = await RequireLocatedObjectAsync(bucketName, key, versionId, cancellationToken);
        if (string.Equals(located.PoolId, SelfPoolId, StringComparison.Ordinal))
        {
            await _localStore.PutObjectTaggingAsync(bucketName, key, versionId, tags, cancellationToken);
            return;
        }

        var endpoint = await RequireNodeEndpointAsync(located, bucketName, key, cancellationToken);
        await _peerClient.PutObjectTaggingAsync(endpoint, located.PoolId, bucketName, key, versionId, tags, cancellationToken);
    }

    public async Task DeleteObjectTaggingAsync(string bucketName, string key, string? versionId, CancellationToken cancellationToken)
    {
        if (!IsMultiPool)
        {
            await _localStore.DeleteObjectTaggingAsync(bucketName, key, versionId, cancellationToken);
            return;
        }

        var located = await RequireLocatedObjectAsync(bucketName, key, versionId, cancellationToken);
        if (string.Equals(located.PoolId, SelfPoolId, StringComparison.Ordinal))
        {
            await _localStore.DeleteObjectTaggingAsync(bucketName, key, versionId, cancellationToken);
            return;
        }

        var endpoint = await RequireNodeEndpointAsync(located, bucketName, key, cancellationToken);
        await _peerClient.DeleteObjectTaggingAsync(endpoint, located.PoolId, bucketName, key, versionId, cancellationToken);
    }

    public Task<ObjectLockConfiguration?> GetObjectLockConfigurationAsync(string bucketName, CancellationToken cancellationToken) =>
        _localStore.GetObjectLockConfigurationAsync(bucketName, cancellationToken);

    public Task PutObjectLockConfigurationAsync(string bucketName, ObjectLockConfiguration configuration, CancellationToken cancellationToken) =>
        _localStore.PutObjectLockConfigurationAsync(bucketName, configuration, cancellationToken);

    public Task EnableBucketObjectLockAsync(string bucketName, CancellationToken cancellationToken) =>
        _localStore.EnableBucketObjectLockAsync(bucketName, cancellationToken);

    public async Task<ObjectRetention?> GetObjectRetentionAsync(string bucketName, string key, string? versionId, CancellationToken cancellationToken)
    {
        if (!IsMultiPool)
        {
            return await _localStore.GetObjectRetentionAsync(bucketName, key, versionId, cancellationToken);
        }

        var located = await RequireLocatedObjectAsync(bucketName, key, versionId, cancellationToken);
        if (string.Equals(located.PoolId, SelfPoolId, StringComparison.Ordinal))
        {
            return await _localStore.GetObjectRetentionAsync(bucketName, key, versionId, cancellationToken);
        }

        var endpoint = await RequireNodeEndpointAsync(located, bucketName, key, cancellationToken);
        return await _peerClient.GetObjectRetentionAsync(endpoint, located.PoolId, bucketName, key, versionId, cancellationToken);
    }

    public async Task PutObjectRetentionAsync(
        string bucketName,
        string key,
        string? versionId,
        ObjectRetention retention,
        bool bypassGovernanceRetention,
        CancellationToken cancellationToken)
    {
        if (!IsMultiPool)
        {
            await _localStore.PutObjectRetentionAsync(bucketName, key, versionId, retention, bypassGovernanceRetention, cancellationToken);
            return;
        }

        var located = await RequireLocatedObjectAsync(bucketName, key, versionId, cancellationToken);
        if (string.Equals(located.PoolId, SelfPoolId, StringComparison.Ordinal))
        {
            await _localStore.PutObjectRetentionAsync(bucketName, key, versionId, retention, bypassGovernanceRetention, cancellationToken);
            return;
        }

        var endpoint = await RequireNodeEndpointAsync(located, bucketName, key, cancellationToken);
        await _peerClient.PutObjectRetentionAsync(endpoint, located.PoolId, bucketName, key, versionId, retention, bypassGovernanceRetention, cancellationToken);
    }

    public async Task<ObjectLegalHold?> GetObjectLegalHoldAsync(string bucketName, string key, string? versionId, CancellationToken cancellationToken)
    {
        if (!IsMultiPool)
        {
            return await _localStore.GetObjectLegalHoldAsync(bucketName, key, versionId, cancellationToken);
        }

        var located = await RequireLocatedObjectAsync(bucketName, key, versionId, cancellationToken);
        if (string.Equals(located.PoolId, SelfPoolId, StringComparison.Ordinal))
        {
            return await _localStore.GetObjectLegalHoldAsync(bucketName, key, versionId, cancellationToken);
        }

        var endpoint = await RequireNodeEndpointAsync(located, bucketName, key, cancellationToken);
        return await _peerClient.GetObjectLegalHoldAsync(endpoint, located.PoolId, bucketName, key, versionId, cancellationToken);
    }

    public async Task PutObjectLegalHoldAsync(
        string bucketName,
        string key,
        string? versionId,
        ObjectLegalHold legalHold,
        CancellationToken cancellationToken)
    {
        if (!IsMultiPool)
        {
            await _localStore.PutObjectLegalHoldAsync(bucketName, key, versionId, legalHold, cancellationToken);
            return;
        }

        var located = await RequireLocatedObjectAsync(bucketName, key, versionId, cancellationToken);
        if (string.Equals(located.PoolId, SelfPoolId, StringComparison.Ordinal))
        {
            await _localStore.PutObjectLegalHoldAsync(bucketName, key, versionId, legalHold, cancellationToken);
            return;
        }

        var endpoint = await RequireNodeEndpointAsync(located, bucketName, key, cancellationToken);
        await _peerClient.PutObjectLegalHoldAsync(endpoint, located.PoolId, bucketName, key, versionId, legalHold, cancellationToken);
    }

    public async Task<bool> IsVersionProtectedAsync(
        string bucketName,
        string key,
        string? versionId,
        DateTimeOffset utcNow,
        bool bypassGovernanceRetention,
        CancellationToken cancellationToken)
    {
        if (!IsMultiPool)
        {
            return await _localStore.IsVersionProtectedAsync(bucketName, key, versionId, utcNow, bypassGovernanceRetention, cancellationToken);
        }

        var lockConfig = await _localStore.GetObjectLockConfigurationAsync(bucketName, cancellationToken);
        if (lockConfig is null
            || !string.Equals(lockConfig.ObjectLockEnabled, ObjectLockEnabledValues.Enabled, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var retention = await GetObjectRetentionAsync(bucketName, key, versionId, cancellationToken);
        var legalHold = await GetObjectLegalHoldAsync(bucketName, key, versionId, cancellationToken);
        if (legalHold is not null && string.Equals(legalHold.Status, ObjectLegalHoldStatuses.On, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (retention is not null && retention.RetainUntilDate > utcNow)
        {
            if (string.Equals(retention.Mode, ObjectLockModes.Compliance, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (string.Equals(retention.Mode, ObjectLockModes.Governance, StringComparison.OrdinalIgnoreCase) && !bypassGovernanceRetention)
            {
                return true;
            }
        }

        return false;
    }

    // -------------------------------------------------------------------------
    // Internal Helpers
    // -------------------------------------------------------------------------

    public string SelectTargetPoolForWrite(
        ClusterTopology topology,
        long contentLength,
        string? preferredPoolId,
        IReadOnlySet<string>? excludedPoolIds)
    {
        var storage = _storageOptions.Value;
        var selected = _poolPlanner.SelectTargetPool(
            topology,
            contentLength,
            storage.DiskMinAvailableBytesAfterWrite,
            storage.DiskMinAvailablePercentAfterWrite,
            storage.PlacementMinFaultDomains,
            requiredReplicasOverride: null,
            preferredPoolId: preferredPoolId,
            excludedPoolIds: excludedPoolIds);
        return selected ?? throw new MeansException(
            MeansErrorCodes.SlowDown,
            "No active storage pool has sufficient available capacity for this write.",
            503);
    }

    public Task<ClusterTopology> GetCurrentTopologyAsync(CancellationToken cancellationToken)
    {
        var offlineBefore = DateTimeOffset.UtcNow.Subtract(TimeSpan.FromSeconds(Math.Max(5, _clusterOptions.Value.OfflineAfterSeconds)));
        return _localStore.GetClusterTopologyAsync(offlineBefore, cancellationToken);
    }

    public string? ResolvePoolNodeEndpoint(string poolId, ClusterTopology topology, string bucketName, string key)
    {
        var onlineNodes = topology.Nodes
            .Where(node =>
                string.Equals(node.Status, ClusterNodeStatuses.Online, StringComparison.Ordinal)
                && node.Disks.Any(disk =>
                    string.Equals(disk.PoolId, poolId, StringComparison.Ordinal)
                    && string.Equals(disk.Status, StorageDiskStatuses.Online, StringComparison.Ordinal)))
            .OrderBy(node => node.NodeId, StringComparer.Ordinal)
            .ToArray();
        if (onlineNodes.Length > 0)
        {
            var index = onlineNodes.Length == 1
                ? 0
                : Math.Abs(HashCode.Combine(bucketName, key)) % onlineNodes.Length;
            return onlineNodes[index].Endpoint;
        }

        // Fallback to static config if heartbeat hasn't populated yet.
        var configuredPool = _clusterOptions.Value.FindPool(poolId);
        return configuredPool?.Nodes.FirstOrDefault(n => !string.IsNullOrWhiteSpace(n.Endpoint))?.Endpoint;
    }

    private static string? ResolveNodeEndpointById(string nodeId, ClusterTopology topology)
    {
        return topology.Nodes
            .FirstOrDefault(n =>
                string.Equals(n.NodeId, nodeId, StringComparison.Ordinal)
                && string.Equals(n.Status, ClusterNodeStatuses.Online, StringComparison.Ordinal))
            ?.Endpoint;
    }

    private async Task<(ClusterTopology Topology, IReadOnlyList<PoolRouteTarget> OnlineTargets, IReadOnlyList<string> OfflinePools)> ResolveAllPoolTargetsAsync(
        CancellationToken cancellationToken)
    {
        var topology = await GetCurrentTopologyAsync(cancellationToken);
        var options = _clusterOptions.Value;
        var configuredPoolIds = options.Pools
            .Where(p => !string.IsNullOrWhiteSpace(p.PoolId))
            .Select(p => p.PoolId.Trim())
            .Union(topology.Pools.Select(p => p.PoolId), StringComparer.Ordinal)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(id => id, StringComparer.Ordinal)
            .ToArray();

        List<PoolRouteTarget> online = [];
        List<string> offline = [];
        foreach (var poolId in configuredPoolIds)
        {
            if (string.Equals(poolId, SelfPoolId, StringComparison.Ordinal))
            {
                online.Add(new PoolRouteTarget(poolId, IsLocal: true, options.ResolveSelfNodeEndpoint()));
                continue;
            }

            var onlineNode = topology.Nodes
                .Where(node =>
                    string.Equals(node.Status, ClusterNodeStatuses.Online, StringComparison.Ordinal)
                    && node.Disks.Any(d => string.Equals(d.PoolId, poolId, StringComparison.Ordinal)))
                .OrderBy(node => node.NodeId, StringComparer.Ordinal)
                .FirstOrDefault();
            if (onlineNode is not null)
            {
                online.Add(new PoolRouteTarget(poolId, IsLocal: false, onlineNode.Endpoint));
                continue;
            }

            // If node hasn't timed out yet or heartbeat hasn't run, try configured endpoint once before calling offline.
            var configuredEndpoint = options.FindPool(poolId)?.Nodes.FirstOrDefault()?.Endpoint;
            if (!string.IsNullOrWhiteSpace(configuredEndpoint) && topology.Nodes.Count <= 1)
            {
                online.Add(new PoolRouteTarget(poolId, IsLocal: false, configuredEndpoint));
            }
            else
            {
                offline.Add(poolId);
            }
        }

        return (topology, online, offline);
    }

    private async Task<(PoolObjectLocateResult? Best, IReadOnlyList<string> OfflinePools)> LocateBestAcrossPoolsAsync(
        string bucketName,
        string key,
        string? versionId,
        CancellationToken cancellationToken)
    {
        var (_, targets, offlinePools) = await ResolveAllPoolTargetsAsync(cancellationToken);
        var mutableOffline = offlinePools.ToList();
        var probeTasks = targets.Select(async target =>
        {
            try
            {
                return target.IsLocal
                    ? await _localStore.LocateLocalObjectAsync(bucketName, key, versionId, cancellationToken)
                    : await _peerClient.LocateObjectAsync(target.Endpoint, target.PoolId, bucketName, key, versionId, cancellationToken);
            }
            catch (MeansException ex) when (ex.StatusCode is 503 or 504)
            {
                lock (mutableOffline)
                {
                    if (!mutableOffline.Contains(target.PoolId, StringComparer.Ordinal))
                    {
                        mutableOffline.Add(target.PoolId);
                    }
                }

                return null;
            }
        });

        var results = await Task.WhenAll(probeTasks);
        PoolObjectLocateResult? best = null;
        foreach (var candidate in results)
        {
            if (candidate is null || !candidate.Found)
            {
                continue;
            }

            if (best is null
                || HlcTimestamp.CompareStrings(candidate.WriteClock, candidate.LastModified, best.WriteClock, best.LastModified) > 0)
            {
                best = candidate;
            }
        }

        return (best, mutableOffline);
    }

    private async Task<IReadOnlyList<PoolObjectLocateResult>> LocateAllMatchesAsync(
        string bucketName,
        string key,
        string? versionId,
        IReadOnlyList<PoolRouteTarget> targets,
        CancellationToken cancellationToken)
    {
        var tasks = targets.Select(async target =>
        {
            try
            {
                return target.IsLocal
                    ? await _localStore.LocateLocalObjectAsync(bucketName, key, versionId, cancellationToken)
                    : await _peerClient.LocateObjectAsync(target.Endpoint, target.PoolId, bucketName, key, versionId, cancellationToken);
            }
            catch (MeansException ex) when (ex.StatusCode is 503 or 504)
            {
                return null;
            }
        });

        var results = await Task.WhenAll(tasks);
        return results.Where(r => r is { Found: true }).Select(r => r!).ToArray();
    }

    private async Task<PoolObjectLocateResult> RequireLocatedObjectAsync(
        string bucketName,
        string key,
        string? versionId,
        CancellationToken cancellationToken)
    {
        var (located, offlinePools) = await LocateBestAcrossPoolsAsync(bucketName, key, versionId, cancellationToken);
        if (located is null || !located.Found || (located.IsDeleteMarker && string.IsNullOrWhiteSpace(versionId)))
        {
            ThrowNotFoundOrDegraded(offlinePools, versionId);
        }

        return located!;
    }

    private async Task<string> RequireNodeEndpointAsync(
        PoolObjectLocateResult located,
        string bucketName,
        string key,
        CancellationToken cancellationToken)
    {
        var topology = await GetCurrentTopologyAsync(cancellationToken);
        return ResolveNodeEndpointById(located.NodeId, topology)
            ?? ResolvePoolNodeEndpoint(located.PoolId, topology, bucketName, key)
            ?? throw new MeansException(MeansErrorCodes.SlowDown, $"Storage pool '{located.PoolId}' is currently unreachable.", 503);
    }

    private async Task<DeleteObjectResult> DeleteOnSpecificPoolAsync(
        string poolId,
        string bucketName,
        string key,
        string? versionId,
        bool bypassGovernanceRetention,
        string? onlyIfOlderThanClock,
        ClusterTopology topology,
        CancellationToken cancellationToken)
    {
        if (string.Equals(poolId, SelfPoolId, StringComparison.Ordinal))
        {
            return await _localStore.DeleteLocalObjectIfOlderThanAsync(
                bucketName,
                key,
                versionId,
                bypassGovernanceRetention,
                onlyIfOlderThanClock,
                cancellationToken);
        }

        var endpoint = ResolvePoolNodeEndpoint(poolId, topology, bucketName, key)
            ?? throw new MeansException(MeansErrorCodes.SlowDown, $"Storage pool '{poolId}' is currently unreachable.", 503);
        return await _peerClient.DeleteObjectAsync(
            endpoint,
            poolId,
            bucketName,
            key,
            versionId,
            bypassGovernanceRetention,
            onlyIfOlderThanClock,
            cancellationToken);
    }

    private static void ThrowNotFoundOrDegraded(IReadOnlyList<string> offlinePools, string? versionId)
    {
        if (offlinePools.Count > 0)
        {
            throw new MeansException(
                MeansErrorCodes.SlowDown,
                $"Storage pool(s) [{string.Join(", ", offlinePools)}] are offline; object presence cannot be verified.",
                503);
        }

        throw new MeansException(
            string.IsNullOrWhiteSpace(versionId) ? MeansErrorCodes.NoSuchKey : MeansErrorCodes.NoSuchVersion,
            string.IsNullOrWhiteSpace(versionId) ? "The specified key does not exist." : "The specified version does not exist.",
            404);
    }

    private static ObjectInfo ToObjectInfo(string bucketName, string key, PoolObjectLocateResult located)
    {
        return new ObjectInfo(
            bucketName,
            key,
            located.VersionId ?? string.Empty,
            located.ETag ?? string.Empty,
            located.ContentLength,
            located.ContentType ?? "application/octet-stream",
            located.LastModified,
            located.Metadata ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
            located.CacheControl,
            located.ContentDisposition,
            located.VersionId,
            located.Encryption?.Algorithm,
            located.Encryption?.KmsKeyId,
            located.StorageClass);
    }

    public static string EncodePoolUploadId(string poolId, string rawUploadId) =>
        $"{poolId}{PoolPrefixSeparator}{rawUploadId}";

    private string ResolvePoolFromUploadId(string uploadId)
    {
        if (!string.IsNullOrWhiteSpace(uploadId))
        {
            var sep = uploadId.IndexOf(PoolPrefixSeparator);
            if (sep > 0)
            {
                return uploadId[..sep];
            }
        }

        return SelfPoolId;
    }

    private static string EncodeContinuationToken(string key) =>
        Convert.ToBase64String(Encoding.UTF8.GetBytes(key));

    private static string? DecodeContinuationToken(string? token)
    {
        if (string.IsNullOrWhiteSpace(token))
        {
            return null;
        }

        try
        {
            return Encoding.UTF8.GetString(Convert.FromBase64String(token));
        }
        catch (FormatException)
        {
            return token;
        }
    }

    private readonly record struct PoolRouteTarget(string PoolId, bool IsLocal, string Endpoint);
}
