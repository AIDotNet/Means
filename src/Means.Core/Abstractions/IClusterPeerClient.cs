namespace Means.Core;

/// <summary>
/// Internal peer-to-peer HTTP/2 RPC client for multi-pool heartbeat, control-plane sync,
/// pool-scoped S3 data-plane routing, and cluster observability aggregation.
/// </summary>
public interface IClusterPeerClient
{
    bool Enabled { get; }

    Task<PeerHeartbeatExchangeResponse> ExchangeHeartbeatAsync(
        string nodeEndpoint,
        PeerHeartbeatExchangeRequest request,
        CancellationToken cancellationToken);

    Task<ClusterControlMutateResponse> MutateControlPlaneAsync(
        string leaderEndpoint,
        ClusterControlMutateRequest request,
        CancellationToken cancellationToken);

    Task ApplyControlBatchAsync(
        string peerEndpoint,
        ClusterControlMutationBatch batch,
        CancellationToken cancellationToken);

    Task<ClusterControlSyncResponse> SyncControlPlaneAsync(
        string leaderEndpoint,
        long sinceRevision,
        CancellationToken cancellationToken);

    Task<PoolObjectLocateResult> LocateObjectAsync(
        string nodeEndpoint,
        string poolId,
        string bucketName,
        string key,
        string? versionId,
        CancellationToken cancellationToken);

    Task<ObjectInfo> PutObjectAsync(
        string nodeEndpoint,
        string poolId,
        PutObjectRequest request,
        CancellationToken cancellationToken);

    Task<ObjectData> GetObjectAsync(
        string nodeEndpoint,
        string poolId,
        string bucketName,
        string key,
        string? versionId,
        CancellationToken cancellationToken);

    Task<DeleteObjectResult> DeleteObjectAsync(
        string nodeEndpoint,
        string poolId,
        string bucketName,
        string key,
        string? versionId,
        bool bypassGovernanceRetention,
        string? onlyIfOlderThanClock,
        CancellationToken cancellationToken);

    Task<BatchDeleteResult> DeleteObjectsAsync(
        string nodeEndpoint,
        string poolId,
        PoolBatchDeleteRequest request,
        CancellationToken cancellationToken);

    Task<PoolListResponse> ListPoolAsync(
        string nodeEndpoint,
        string poolId,
        PoolListRequest request,
        CancellationToken cancellationToken);

    Task<MultipartUploadInfo> InitiateMultipartUploadAsync(
        string nodeEndpoint,
        string poolId,
        PoolMultipartInitiateRequest request,
        CancellationToken cancellationToken);

    Task<MultipartPartInfo> UploadPartAsync(
        string nodeEndpoint,
        string poolId,
        UploadPartRequest request,
        CancellationToken cancellationToken);

    Task<ObjectInfo> CompleteMultipartUploadAsync(
        string nodeEndpoint,
        string poolId,
        PoolMultipartCompleteRequest request,
        CancellationToken cancellationToken);

    Task AbortMultipartUploadAsync(
        string nodeEndpoint,
        string poolId,
        string bucketName,
        string key,
        string uploadId,
        CancellationToken cancellationToken);

    Task<ListPartsResult> ListPartsAsync(
        string nodeEndpoint,
        string poolId,
        string bucketName,
        string key,
        string uploadId,
        int partNumberMarker,
        int maxParts,
        CancellationToken cancellationToken);

    Task<ObjectInfo> CopyObjectToPoolAsync(
        string destinationNodeEndpoint,
        string destinationPoolId,
        PoolCopyObjectRequest request,
        CancellationToken cancellationToken);

    Task<ObjectTagSet> GetObjectTaggingAsync(
        string nodeEndpoint,
        string poolId,
        string bucketName,
        string key,
        string? versionId,
        CancellationToken cancellationToken);

    Task PutObjectTaggingAsync(
        string nodeEndpoint,
        string poolId,
        string bucketName,
        string key,
        string? versionId,
        ObjectTagSet tags,
        CancellationToken cancellationToken);

    Task DeleteObjectTaggingAsync(
        string nodeEndpoint,
        string poolId,
        string bucketName,
        string key,
        string? versionId,
        CancellationToken cancellationToken);

    Task<ObjectRetention?> GetObjectRetentionAsync(
        string nodeEndpoint,
        string poolId,
        string bucketName,
        string key,
        string? versionId,
        CancellationToken cancellationToken);

    Task PutObjectRetentionAsync(
        string nodeEndpoint,
        string poolId,
        string bucketName,
        string key,
        string? versionId,
        ObjectRetention retention,
        bool bypassGovernanceRetention,
        CancellationToken cancellationToken);

    Task<ObjectLegalHold?> GetObjectLegalHoldAsync(
        string nodeEndpoint,
        string poolId,
        string bucketName,
        string key,
        string? versionId,
        CancellationToken cancellationToken);

    Task PutObjectLegalHoldAsync(
        string nodeEndpoint,
        string poolId,
        string bucketName,
        string key,
        string? versionId,
        ObjectLegalHold legalHold,
        CancellationToken cancellationToken);

    Task<ClusterMetricsSummaryResponse> GetMetricsSummaryAsync(
        string nodeEndpoint,
        CancellationToken cancellationToken);
}
