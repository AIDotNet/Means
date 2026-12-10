using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Means.Configuration;
using Means.Core;
using Means.Serialization;
using Microsoft.Extensions.Options;

namespace Means.Services;

public sealed class HttpClusterPeerClient : IClusterPeerClient
{
    public const string ClusterTokenHeader = "x-means-cluster-token";
    public const string HlcHeader = "x-means-hlc";
    public const string PutMetaHeader = "x-means-put-meta";
    public const string ObjectInfoHeader = "x-means-object-info";

    private readonly IClusterHttpClientFactory _clientFactory;
    private readonly IOptions<ClusterOptions> _options;
    private readonly HybridLogicalClock _clock;

    public HttpClusterPeerClient(
        IClusterHttpClientFactory clientFactory,
        IOptions<ClusterOptions> options,
        HybridLogicalClock clock)
    {
        _clientFactory = clientFactory;
        _options = options;
        _clock = clock;
    }

    public bool Enabled => !string.IsNullOrWhiteSpace(_options.Value.InternalAuthToken);

    public Task<PeerHeartbeatExchangeResponse> ExchangeHeartbeatAsync(
        string nodeEndpoint,
        PeerHeartbeatExchangeRequest request,
        CancellationToken cancellationToken) =>
        SendJsonAsync(
            nodeEndpoint,
            HttpMethod.Post,
            "api/internal/cluster/heartbeat",
            request,
            MeansJsonContext.Default.PeerHeartbeatExchangeRequest,
            MeansJsonContext.Default.PeerHeartbeatExchangeResponse,
            cancellationToken);

    public Task<ClusterControlMutateResponse> MutateControlPlaneAsync(
        string leaderEndpoint,
        ClusterControlMutateRequest request,
        CancellationToken cancellationToken) =>
        SendJsonAsync(
            leaderEndpoint,
            HttpMethod.Post,
            "api/internal/cluster/control/mutate",
            request,
            MeansJsonContext.Default.ClusterControlMutateRequest,
            MeansJsonContext.Default.ClusterControlMutateResponse,
            cancellationToken);

    public async Task ApplyControlBatchAsync(
        string peerEndpoint,
        ClusterControlMutationBatch batch,
        CancellationToken cancellationToken)
    {
        using var request = CreateRequest(peerEndpoint, HttpMethod.Post, "api/internal/cluster/control/apply");
        request.Content = CreateJsonContent(batch, MeansJsonContext.Default.ClusterControlMutationBatch);
        using var response = await SendAsync(peerEndpoint, request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        await EnsureSuccessAsync(response, peerEndpoint, cancellationToken);
    }

    public Task<ClusterControlSyncResponse> SyncControlPlaneAsync(
        string leaderEndpoint,
        long sinceRevision,
        CancellationToken cancellationToken) =>
        GetJsonAsync(
            leaderEndpoint,
            $"api/internal/cluster/control/sync?sinceRevision={sinceRevision.ToString(CultureInfo.InvariantCulture)}",
            MeansJsonContext.Default.ClusterControlSyncResponse,
            cancellationToken);

    public Task<PoolObjectLocateResult> LocateObjectAsync(
        string nodeEndpoint,
        string poolId,
        string bucketName,
        string key,
        string? versionId,
        CancellationToken cancellationToken)
    {
        var path = BuildPoolSubresourcePath(poolId, "meta", bucketName, key, versionId);
        return GetJsonAsync(nodeEndpoint, path, MeansJsonContext.Default.PoolObjectLocateResult, cancellationToken);
    }

    public async Task<ObjectInfo> PutObjectAsync(
        string nodeEndpoint,
        string poolId,
        PutObjectRequest putRequest,
        CancellationToken cancellationToken)
    {
        var metaPayload = new PoolPutObjectMetadata(
            putRequest.ContentType,
            putRequest.Metadata is Dictionary<string, string> dict ? dict : new Dictionary<string, string>(putRequest.Metadata, StringComparer.OrdinalIgnoreCase),
            putRequest.CacheControl,
            putRequest.ContentDisposition,
            putRequest.IdempotencyKey,
            putRequest.ServerSideEncryption,
            putRequest.KmsKeyId,
            putRequest.StorageClass,
            putRequest.Retention,
            putRequest.LegalHold,
            putRequest.TenantId,
            putRequest.Tags is null ? null : new Dictionary<string, string>(putRequest.Tags, StringComparer.Ordinal),
            putRequest.IsReplica);

        var path = BuildPoolObjectPath(poolId, putRequest.BucketName, putRequest.Key);
        using var request = CreateRequest(nodeEndpoint, HttpMethod.Put, path);
        var metaJson = JsonSerializer.SerializeToUtf8Bytes(metaPayload, MeansJsonContext.Default.PoolPutObjectMetadata);
        request.Headers.TryAddWithoutValidation(PutMetaHeader, Convert.ToBase64String(metaJson));
        request.Content = new StreamContent(putRequest.Content);
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        if (putRequest.Content.CanSeek)
        {
            request.Content.Headers.ContentLength = putRequest.Content.Length - putRequest.Content.Position;
        }
        else if (putRequest.ExpectedContentLength is >= 0)
        {
            request.Content.Headers.ContentLength = putRequest.ExpectedContentLength.Value;
        }

        using var response = await SendAsync(nodeEndpoint, request, HttpCompletionOption.ResponseHeadersRead, isStreamingTransfer: true, cancellationToken);
        await EnsureSuccessAsync(response, nodeEndpoint, cancellationToken);
        await using var responseStream = await response.Content.ReadAsStreamAsync(cancellationToken);
        return await JsonSerializer.DeserializeAsync(responseStream, MeansJsonContext.Default.ObjectInfo, cancellationToken)
            ?? throw new MeansException(MeansErrorCodes.InternalError, "Empty ObjectInfo response from remote pool.", 502);
    }

    public async Task<ObjectData> GetObjectAsync(
        string nodeEndpoint,
        string poolId,
        string bucketName,
        string key,
        string? versionId,
        CancellationToken cancellationToken)
    {
        var path = BuildPoolObjectPath(poolId, bucketName, key, versionId);
        using var request = CreateRequest(nodeEndpoint, HttpMethod.Get, path);
        var response = await SendAsync(nodeEndpoint, request, HttpCompletionOption.ResponseHeadersRead, isStreamingTransfer: true, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            using (response)
            {
                await EnsureSuccessAsync(response, nodeEndpoint, cancellationToken);
            }
        }

        if (!response.Headers.TryGetValues(ObjectInfoHeader, out var infoValues))
        {
            response.Dispose();
            throw new MeansException(MeansErrorCodes.InternalError, "Missing object info header from remote pool.", 502);
        }

        var encodedInfo = infoValues.FirstOrDefault() ?? string.Empty;
        var infoBytes = Convert.FromBase64String(encodedInfo);
        var info = JsonSerializer.Deserialize(infoBytes, MeansJsonContext.Default.ObjectInfo)
            ?? throw new MeansException(MeansErrorCodes.InternalError, "Invalid object info header from remote pool.", 502);
        var innerStream = await response.Content.ReadAsStreamAsync(cancellationToken);
        return new ObjectData(info, new ResponseOwnedStream(innerStream, response));
    }

    public async Task<DeleteObjectResult> DeleteObjectAsync(
        string nodeEndpoint,
        string poolId,
        string bucketName,
        string key,
        string? versionId,
        bool bypassGovernanceRetention,
        string? onlyIfOlderThanClock,
        CancellationToken cancellationToken)
    {
        var path = BuildPoolSubresourcePath(poolId, "objects", bucketName, key, versionId);
        if (bypassGovernanceRetention)
        {
            path += "&bypassGovernance=true";
        }

        if (!string.IsNullOrWhiteSpace(onlyIfOlderThanClock))
        {
            path += "&olderThanClock=" + Uri.EscapeDataString(onlyIfOlderThanClock);
        }

        using var request = CreateRequest(nodeEndpoint, HttpMethod.Delete, path);
        using var response = await SendAsync(nodeEndpoint, request, HttpCompletionOption.ResponseHeadersRead, isStreamingTransfer: false, cancellationToken);
        await EnsureSuccessAsync(response, nodeEndpoint, cancellationToken);
        await using var responseStream = await response.Content.ReadAsStreamAsync(cancellationToken);
        return await JsonSerializer.DeserializeAsync(responseStream, MeansJsonContext.Default.DeleteObjectResult, cancellationToken)
            ?? new DeleteObjectResult(bucketName, key, versionId, false);
    }

    public Task<BatchDeleteResult> DeleteObjectsAsync(
        string nodeEndpoint,
        string poolId,
        PoolBatchDeleteRequest request,
        CancellationToken cancellationToken) =>
        SendJsonAsync(
            nodeEndpoint,
            HttpMethod.Post,
            $"api/internal/cluster/pools/{Uri.EscapeDataString(poolId)}/objects/batch-delete",
            request,
            MeansJsonContext.Default.PoolBatchDeleteRequest,
            MeansJsonContext.Default.BatchDeleteResult,
            cancellationToken);

    public Task<PoolListResponse> ListPoolAsync(
        string nodeEndpoint,
        string poolId,
        PoolListRequest request,
        CancellationToken cancellationToken) =>
        SendJsonAsync(
            nodeEndpoint,
            HttpMethod.Post,
            $"api/internal/cluster/pools/{Uri.EscapeDataString(poolId)}/list",
            request,
            MeansJsonContext.Default.PoolListRequest,
            MeansJsonContext.Default.PoolListResponse,
            cancellationToken);

    public Task<MultipartUploadInfo> InitiateMultipartUploadAsync(
        string nodeEndpoint,
        string poolId,
        PoolMultipartInitiateRequest request,
        CancellationToken cancellationToken) =>
        SendJsonAsync(
            nodeEndpoint,
            HttpMethod.Post,
            $"api/internal/cluster/pools/{Uri.EscapeDataString(poolId)}/multipart/initiate",
            request,
            MeansJsonContext.Default.PoolMultipartInitiateRequest,
            MeansJsonContext.Default.MultipartUploadInfo,
            cancellationToken);

    public async Task<MultipartPartInfo> UploadPartAsync(
        string nodeEndpoint,
        string poolId,
        UploadPartRequest uploadRequest,
        CancellationToken cancellationToken)
    {
        var path = $"api/internal/cluster/pools/{Uri.EscapeDataString(poolId)}/multipart/part"
            + $"?bucket={Uri.EscapeDataString(uploadRequest.BucketName)}"
            + $"&key={Uri.EscapeDataString(uploadRequest.Key)}"
            + $"&uploadId={Uri.EscapeDataString(uploadRequest.UploadId)}"
            + $"&partNumber={uploadRequest.PartNumber.ToString(CultureInfo.InvariantCulture)}";
        using var request = CreateRequest(nodeEndpoint, HttpMethod.Put, path);
        request.Content = new StreamContent(uploadRequest.Content);
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        if (uploadRequest.Content.CanSeek)
        {
            request.Content.Headers.ContentLength = uploadRequest.Content.Length - uploadRequest.Content.Position;
        }

        using var response = await SendAsync(nodeEndpoint, request, HttpCompletionOption.ResponseHeadersRead, isStreamingTransfer: true, cancellationToken);
        await EnsureSuccessAsync(response, nodeEndpoint, cancellationToken);
        await using var responseStream = await response.Content.ReadAsStreamAsync(cancellationToken);
        return await JsonSerializer.DeserializeAsync(responseStream, MeansJsonContext.Default.MultipartPartInfo, cancellationToken)
            ?? throw new MeansException(MeansErrorCodes.InternalError, "Empty MultipartPartInfo response from remote pool.", 502);
    }

    public Task<ObjectInfo> CompleteMultipartUploadAsync(
        string nodeEndpoint,
        string poolId,
        PoolMultipartCompleteRequest request,
        CancellationToken cancellationToken) =>
        SendJsonAsync(
            nodeEndpoint,
            HttpMethod.Post,
            $"api/internal/cluster/pools/{Uri.EscapeDataString(poolId)}/multipart/complete",
            request,
            MeansJsonContext.Default.PoolMultipartCompleteRequest,
            MeansJsonContext.Default.ObjectInfo,
            cancellationToken);

    public async Task AbortMultipartUploadAsync(
        string nodeEndpoint,
        string poolId,
        string bucketName,
        string key,
        string uploadId,
        CancellationToken cancellationToken)
    {
        var path = $"api/internal/cluster/pools/{Uri.EscapeDataString(poolId)}/multipart/abort"
            + $"?bucket={Uri.EscapeDataString(bucketName)}"
            + $"&key={Uri.EscapeDataString(key)}"
            + $"&uploadId={Uri.EscapeDataString(uploadId)}";
        using var request = CreateRequest(nodeEndpoint, HttpMethod.Delete, path);
        using var response = await SendAsync(nodeEndpoint, request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        await EnsureSuccessAsync(response, nodeEndpoint, cancellationToken);
    }

    public Task<ListPartsResult> ListPartsAsync(
        string nodeEndpoint,
        string poolId,
        string bucketName,
        string key,
        string uploadId,
        int partNumberMarker,
        int maxParts,
        CancellationToken cancellationToken)
    {
        var path = $"api/internal/cluster/pools/{Uri.EscapeDataString(poolId)}/multipart/parts"
            + $"?bucket={Uri.EscapeDataString(bucketName)}"
            + $"&key={Uri.EscapeDataString(key)}"
            + $"&uploadId={Uri.EscapeDataString(uploadId)}"
            + $"&partNumberMarker={partNumberMarker.ToString(CultureInfo.InvariantCulture)}"
            + $"&maxParts={maxParts.ToString(CultureInfo.InvariantCulture)}";
        return GetJsonAsync(nodeEndpoint, path, MeansJsonContext.Default.ListPartsResult, cancellationToken);
    }

    public Task<ObjectInfo> CopyObjectToPoolAsync(
        string destinationNodeEndpoint,
        string destinationPoolId,
        PoolCopyObjectRequest request,
        CancellationToken cancellationToken) =>
        SendJsonAsync(
            destinationNodeEndpoint,
            HttpMethod.Post,
            $"api/internal/cluster/pools/{Uri.EscapeDataString(destinationPoolId)}/copy-from",
            request,
            MeansJsonContext.Default.PoolCopyObjectRequest,
            MeansJsonContext.Default.ObjectInfo,
            cancellationToken);

    public Task<ObjectTagSet> GetObjectTaggingAsync(
        string nodeEndpoint,
        string poolId,
        string bucketName,
        string key,
        string? versionId,
        CancellationToken cancellationToken) =>
        GetJsonAsync(
            nodeEndpoint,
            BuildPoolSubresourcePath(poolId, "tagging", bucketName, key, versionId),
            MeansJsonContext.Default.ObjectTagSet,
            cancellationToken);

    public async Task PutObjectTaggingAsync(
        string nodeEndpoint,
        string poolId,
        string bucketName,
        string key,
        string? versionId,
        ObjectTagSet tags,
        CancellationToken cancellationToken)
    {
        var path = BuildPoolSubresourcePath(poolId, "tagging", bucketName, key, versionId);
        using var request = CreateRequest(nodeEndpoint, HttpMethod.Put, path);
        request.Content = CreateJsonContent(tags, MeansJsonContext.Default.ObjectTagSet);
        using var response = await SendAsync(nodeEndpoint, request, HttpCompletionOption.ResponseHeadersRead, isStreamingTransfer: false, cancellationToken);
        await EnsureSuccessAsync(response, nodeEndpoint, cancellationToken);
    }

    public async Task DeleteObjectTaggingAsync(
        string nodeEndpoint,
        string poolId,
        string bucketName,
        string key,
        string? versionId,
        CancellationToken cancellationToken)
    {
        var path = BuildPoolSubresourcePath(poolId, "tagging", bucketName, key, versionId);
        using var request = CreateRequest(nodeEndpoint, HttpMethod.Delete, path);
        using var response = await SendAsync(nodeEndpoint, request, HttpCompletionOption.ResponseHeadersRead, isStreamingTransfer: false, cancellationToken);
        await EnsureSuccessAsync(response, nodeEndpoint, cancellationToken);
    }

    public async Task<ObjectRetention?> GetObjectRetentionAsync(
        string nodeEndpoint,
        string poolId,
        string bucketName,
        string key,
        string? versionId,
        CancellationToken cancellationToken)
    {
        var path = BuildPoolSubresourcePath(poolId, "retention", bucketName, key, versionId);
        using var request = CreateRequest(nodeEndpoint, HttpMethod.Get, path);
        using var response = await SendAsync(nodeEndpoint, request, HttpCompletionOption.ResponseHeadersRead, isStreamingTransfer: false, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NoContent)
        {
            return null;
        }

        await EnsureSuccessAsync(response, nodeEndpoint, cancellationToken);
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        return await JsonSerializer.DeserializeAsync(stream, MeansJsonContext.Default.ObjectRetention, cancellationToken);
    }

    public async Task PutObjectRetentionAsync(
        string nodeEndpoint,
        string poolId,
        string bucketName,
        string key,
        string? versionId,
        ObjectRetention retention,
        bool bypassGovernanceRetention,
        CancellationToken cancellationToken)
    {
        var path = BuildPoolSubresourcePath(poolId, "retention", bucketName, key, versionId)
            + "&bypassGovernance=" + (bypassGovernanceRetention ? "true" : "false");
        using var request = CreateRequest(nodeEndpoint, HttpMethod.Put, path);
        request.Content = CreateJsonContent(retention, MeansJsonContext.Default.ObjectRetention);
        using var response = await SendAsync(nodeEndpoint, request, HttpCompletionOption.ResponseHeadersRead, isStreamingTransfer: false, cancellationToken);
        await EnsureSuccessAsync(response, nodeEndpoint, cancellationToken);
    }

    public async Task<ObjectLegalHold?> GetObjectLegalHoldAsync(
        string nodeEndpoint,
        string poolId,
        string bucketName,
        string key,
        string? versionId,
        CancellationToken cancellationToken)
    {
        var path = BuildPoolSubresourcePath(poolId, "legal-hold", bucketName, key, versionId);
        using var request = CreateRequest(nodeEndpoint, HttpMethod.Get, path);
        using var response = await SendAsync(nodeEndpoint, request, HttpCompletionOption.ResponseHeadersRead, isStreamingTransfer: false, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NoContent)
        {
            return null;
        }

        await EnsureSuccessAsync(response, nodeEndpoint, cancellationToken);
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        return await JsonSerializer.DeserializeAsync(stream, MeansJsonContext.Default.ObjectLegalHold, cancellationToken);
    }

    public async Task PutObjectLegalHoldAsync(
        string nodeEndpoint,
        string poolId,
        string bucketName,
        string key,
        string? versionId,
        ObjectLegalHold legalHold,
        CancellationToken cancellationToken)
    {
        var path = BuildPoolSubresourcePath(poolId, "legal-hold", bucketName, key, versionId);
        using var request = CreateRequest(nodeEndpoint, HttpMethod.Put, path);
        request.Content = CreateJsonContent(legalHold, MeansJsonContext.Default.ObjectLegalHold);
        using var response = await SendAsync(nodeEndpoint, request, HttpCompletionOption.ResponseHeadersRead, isStreamingTransfer: false, cancellationToken);
        await EnsureSuccessAsync(response, nodeEndpoint, cancellationToken);
    }

    public Task<ClusterMetricsSummaryResponse> GetMetricsSummaryAsync(
        string nodeEndpoint,
        CancellationToken cancellationToken) =>
        GetJsonAsync(
            nodeEndpoint,
            "api/internal/cluster/metrics/summary",
            MeansJsonContext.Default.ClusterMetricsSummaryResponse,
            cancellationToken);

    private async Task<TResponse> SendJsonAsync<TRequest, TResponse>(
        string nodeEndpoint,
        HttpMethod method,
        string relativePath,
        TRequest payload,
        JsonTypeInfo<TRequest> requestTypeInfo,
        JsonTypeInfo<TResponse> responseTypeInfo,
        CancellationToken cancellationToken)
    {
        using var request = CreateRequest(nodeEndpoint, method, relativePath);
        request.Content = CreateJsonContent(payload, requestTypeInfo);
        using var response = await SendAsync(nodeEndpoint, request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        await EnsureSuccessAsync(response, nodeEndpoint, cancellationToken);
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        return await JsonSerializer.DeserializeAsync(stream, responseTypeInfo, cancellationToken)
            ?? throw new MeansException(MeansErrorCodes.InternalError, $"Empty RPC response from {nodeEndpoint}.", 502);
    }

    private async Task<TResponse> GetJsonAsync<TResponse>(
        string nodeEndpoint,
        string relativePath,
        JsonTypeInfo<TResponse> responseTypeInfo,
        CancellationToken cancellationToken)
    {
        using var request = CreateRequest(nodeEndpoint, HttpMethod.Get, relativePath);
        using var response = await SendAsync(nodeEndpoint, request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        await EnsureSuccessAsync(response, nodeEndpoint, cancellationToken);
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        return await JsonSerializer.DeserializeAsync(stream, responseTypeInfo, cancellationToken)
            ?? throw new MeansException(MeansErrorCodes.InternalError, $"Empty RPC response from {nodeEndpoint}.", 502);
    }

    private HttpRequestMessage CreateRequest(string nodeEndpoint, HttpMethod method, string relativePath)
    {
        if (!Enabled)
        {
            throw new MeansException(MeansErrorCodes.InvalidRequest, "Cluster internal authentication token is not configured.", 503);
        }

        var baseUri = new Uri(nodeEndpoint.TrimEnd('/') + "/", UriKind.Absolute);
        var request = new HttpRequestMessage(method, new Uri(baseUri, relativePath));
        request.Headers.TryAddWithoutValidation(ClusterTokenHeader, _options.Value.InternalAuthToken);
        request.Headers.TryAddWithoutValidation(HlcHeader, _clock.Next().Format());
        return request;
    }

    private static ByteArrayContent CreateJsonContent<T>(T value, JsonTypeInfo<T> typeInfo)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(value, typeInfo);
        var content = new ByteArrayContent(bytes);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        return content;
    }

    private Task<HttpResponseMessage> SendAsync(
        string nodeEndpoint,
        HttpRequestMessage request,
        HttpCompletionOption completionOption,
        CancellationToken cancellationToken) =>
        SendAsync(nodeEndpoint, request, completionOption, isStreamingTransfer: false, cancellationToken);

    private async Task<HttpResponseMessage> SendAsync(
        string nodeEndpoint,
        HttpRequestMessage request,
        HttpCompletionOption completionOption,
        bool isStreamingTransfer,
        CancellationToken cancellationToken)
    {
        CancellationTokenSource? timeoutCts = null;
        var effectiveToken = cancellationToken;
        if (!isStreamingTransfer)
        {
            timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(_options.Value.PeerRequestTimeoutSeconds, 2, 300)));
            effectiveToken = timeoutCts.Token;
        }

        try
        {
            var client = _clientFactory.GetClient(nodeEndpoint);
            var response = await client.SendAsync(request, completionOption, effectiveToken);
            if (response.Headers.TryGetValues(HlcHeader, out var hlcValues))
            {
                _clock.Receive(hlcValues.FirstOrDefault());
            }

            return response;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new MeansException(MeansErrorCodes.SlowDown, $"Cluster RPC to {nodeEndpoint} timed out.", 504);
        }
        catch (HttpRequestException ex)
        {
            throw new MeansException(MeansErrorCodes.SlowDown, $"Cluster RPC to {nodeEndpoint} failed: {ex.Message}", 503);
        }
        finally
        {
            timeoutCts?.Dispose();
        }
    }

    private static async Task EnsureSuccessAsync(HttpResponseMessage response, string nodeEndpoint, CancellationToken cancellationToken)
    {
        if (response.IsSuccessStatusCode)
        {
            return;
        }

        var statusCode = (int)response.StatusCode;
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        var errorCode = response.Headers.TryGetValues("x-means-error-code", out var codes)
            ? codes.FirstOrDefault() ?? MapErrorCode(statusCode)
            : MapErrorCode(statusCode);
        var message = string.IsNullOrWhiteSpace(body)
            ? $"Cluster RPC to {nodeEndpoint} failed with HTTP {statusCode}."
            : body;
        throw new MeansException(errorCode, message, statusCode);
    }

    private static string MapErrorCode(int statusCode) => statusCode switch
    {
        400 => MeansErrorCodes.InvalidArgument,
        403 => MeansErrorCodes.AccessDenied,
        404 => MeansErrorCodes.NoSuchKey,
        409 => MeansErrorCodes.BucketNotEmpty,
        412 => MeansErrorCodes.PreconditionFailed,
        _ => MeansErrorCodes.SlowDown
    };

    private static string BuildPoolObjectPath(string poolId, string bucketName, string key, string? versionId = null) =>
        BuildPoolSubresourcePath(poolId, "objects", bucketName, key, versionId);

    private static string BuildPoolSubresourcePath(string poolId, string resource, string bucketName, string key, string? versionId = null)
    {
        var path = $"api/internal/cluster/pools/{Uri.EscapeDataString(poolId)}/{resource}"
            + $"?bucket={Uri.EscapeDataString(bucketName)}"
            + $"&key={Uri.EscapeDataString(key)}";
        if (!string.IsNullOrWhiteSpace(versionId))
        {
            path += "&versionId=" + Uri.EscapeDataString(versionId);
        }

        return path;
    }

    private sealed class ResponseOwnedStream(Stream inner, HttpResponseMessage response) : Stream
    {
        public override bool CanRead => inner.CanRead;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => inner.Flush();
        public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => inner.ReadAsync(buffer, cancellationToken);
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => inner.ReadAsync(buffer, offset, count, cancellationToken);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                inner.Dispose();
                response.Dispose();
            }

            base.Dispose(disposing);
        }

        public override async ValueTask DisposeAsync()
        {
            await inner.DisposeAsync();
            response.Dispose();
        }
    }
}

public sealed record PoolPutObjectMetadata(
    string ContentType,
    Dictionary<string, string> Metadata,
    string? CacheControl,
    string? ContentDisposition,
    string? IdempotencyKey,
    string? ServerSideEncryption,
    string? KmsKeyId,
    string? StorageClass,
    ObjectRetention? Retention,
    ObjectLegalHold? LegalHold,
    string? TenantId,
    Dictionary<string, string>? Tags,
    bool IsReplica);
