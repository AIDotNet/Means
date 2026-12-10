using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Means.Configuration;
using Means.Core;
using Means.Infrastructure.XlFs;
using Means.Serialization;
using Means.Services;
using Microsoft.Extensions.Options;

namespace Means.Endpoints.Cluster;

internal readonly record struct ClusterAuthorized;
internal readonly record struct ClusterAuthDisabled;
internal readonly record struct ClusterAuthUnauthorized;

[Union]
internal readonly struct ClusterAuthDecision : IUnion
{
    private readonly byte _tag;

    public ClusterAuthDecision(ClusterAuthorized value) { _ = value; _tag = 1; }
    public ClusterAuthDecision(ClusterAuthDisabled value) { _ = value; _tag = 2; }
    public ClusterAuthDecision(ClusterAuthUnauthorized value) { _ = value; _tag = 3; }

    public object? Value => _tag switch
    {
        1 => new ClusterAuthorized(),
        2 => new ClusterAuthDisabled(),
        3 => new ClusterAuthUnauthorized(),
        _ => null
    };

    public bool HasValue => _tag != 0;

    public bool TryGetValue(out ClusterAuthorized value) { value = default; return _tag == 1; }
    public bool TryGetValue(out ClusterAuthDisabled value) { value = default; return _tag == 2; }
    public bool TryGetValue(out ClusterAuthUnauthorized value) { value = default; return _tag == 3; }
}

internal closed record class ClusterEndpointFileKind
{
    public static readonly ClusterEndpointFileKind Shard = new ShardEndpointFileKind();
    public static readonly ClusterEndpointFileKind Manifest = new ManifestEndpointFileKind();

    public string ContentType => this switch
    {
        ShardEndpointFileKind => "application/octet-stream",
        ManifestEndpointFileKind => "application/json"
    };
}

internal sealed record ShardEndpointFileKind : ClusterEndpointFileKind;
internal sealed record ManifestEndpointFileKind : ClusterEndpointFileKind;

public static class ClusterInternalEndpointRouteBuilderExtensions
{
    private const string ClusterTokenHeader = "x-means-cluster-token";
    private const string ShardLengthHeader = "x-means-shard-length";
    private const string ShardChecksumHeader = "x-means-shard-sha256";

    public static IEndpointRouteBuilder MapMeansClusterDataPlane(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/internal/cluster");
        group.MapPut("/shards/{diskId}/{**relativePath}", PutShardAsync);
        group.MapGet("/shards/{diskId}/{**relativePath}", GetShardAsync);
        group.MapMethods("/shards/{diskId}/{**relativePath}", [HttpMethods.Head], HeadShardAsync);
        group.MapDelete("/shards/{diskId}/{**relativePath}", DeleteShardAsync);
        group.MapPut("/manifests/{diskId}/{**relativePath}", PutManifestAsync);
        group.MapGet("/manifests/{diskId}/{**relativePath}", GetManifestAsync);
        group.MapMethods("/manifests/{diskId}/{**relativePath}", [HttpMethods.Head], HeadManifestAsync);
        group.MapDelete("/manifests/{diskId}/{**relativePath}", DeleteManifestAsync);

        // Multi-pool peer mesh heartbeat & status
        group.MapPost("/heartbeat", PostHeartbeatAsync);
        group.MapGet("/status", GetStatusAsync);

        // Control-plane metadata replication & sync
        group.MapPost("/control/mutate", PostControlMutateAsync);
        group.MapPost("/control/apply", PostControlApplyAsync);
        group.MapGet("/control/sync", GetControlSyncAsync);

        // Pool-scoped S3 object data-plane RPC (bucket & key passed via query string to avoid RFC 3986 path normalization)
        group.MapGet("/pools/{poolId}/meta", GetPoolObjectMetaAsync);
        group.MapPut("/pools/{poolId}/objects", PutPoolObjectAsync);
        group.MapGet("/pools/{poolId}/objects", GetPoolObjectAsync);
        group.MapDelete("/pools/{poolId}/objects", DeletePoolObjectAsync);
        group.MapPost("/pools/{poolId}/objects/batch-delete", PostPoolBatchDeleteAsync);
        group.MapPost("/pools/{poolId}/list", PostPoolListAsync);

        group.MapPost("/pools/{poolId}/multipart/initiate", PostPoolMultipartInitiateAsync);
        group.MapPut("/pools/{poolId}/multipart/part", PutPoolMultipartPartAsync);
        group.MapPost("/pools/{poolId}/multipart/complete", PostPoolMultipartCompleteAsync);
        group.MapDelete("/pools/{poolId}/multipart/abort", DeletePoolMultipartAbortAsync);
        group.MapGet("/pools/{poolId}/multipart/parts", GetPoolMultipartPartsAsync);

        group.MapGet("/pools/{poolId}/tagging", GetPoolObjectTaggingAsync);
        group.MapPut("/pools/{poolId}/tagging", PutPoolObjectTaggingAsync);
        group.MapDelete("/pools/{poolId}/tagging", DeletePoolObjectTaggingAsync);
        group.MapGet("/pools/{poolId}/retention", GetPoolObjectRetentionAsync);
        group.MapPut("/pools/{poolId}/retention", PutPoolObjectRetentionAsync);
        group.MapGet("/pools/{poolId}/legal-hold", GetPoolObjectLegalHoldAsync);
        group.MapPut("/pools/{poolId}/legal-hold", PutPoolObjectLegalHoldAsync);

        // Cluster observability aggregation
        group.MapGet("/metrics/summary", GetMetricsSummaryAsync);
        return endpoints;
    }

    private static Task PutShardAsync(HttpContext context, string diskId, string relativePath, IClusterShardStore store, IOptions<ClusterOptions> options, CancellationToken cancellationToken) =>
        PutFileAsync(context, ClusterEndpointFileKind.Shard, diskId, relativePath, store, options.Value, cancellationToken);

    private static Task GetShardAsync(HttpContext context, string diskId, string relativePath, IClusterShardStore store, IOptions<ClusterOptions> options, CancellationToken cancellationToken) =>
        GetFileAsync(context, ClusterEndpointFileKind.Shard, diskId, relativePath, store, options.Value, cancellationToken);

    private static Task HeadShardAsync(HttpContext context, string diskId, string relativePath, IClusterShardStore store, IOptions<ClusterOptions> options, CancellationToken cancellationToken) =>
        HeadFileAsync(context, ClusterEndpointFileKind.Shard, diskId, relativePath, store, options.Value, cancellationToken);

    private static Task DeleteShardAsync(HttpContext context, string diskId, string relativePath, IClusterShardStore store, IOptions<ClusterOptions> options, CancellationToken cancellationToken) =>
        DeleteFileAsync(context, ClusterEndpointFileKind.Shard, diskId, relativePath, store, options.Value, cancellationToken);

    private static Task PutManifestAsync(HttpContext context, string diskId, string relativePath, IClusterShardStore store, IOptions<ClusterOptions> options, CancellationToken cancellationToken) =>
        PutFileAsync(context, ClusterEndpointFileKind.Manifest, diskId, relativePath, store, options.Value, cancellationToken);

    private static Task GetManifestAsync(HttpContext context, string diskId, string relativePath, IClusterShardStore store, IOptions<ClusterOptions> options, CancellationToken cancellationToken) =>
        GetFileAsync(context, ClusterEndpointFileKind.Manifest, diskId, relativePath, store, options.Value, cancellationToken);

    private static Task HeadManifestAsync(HttpContext context, string diskId, string relativePath, IClusterShardStore store, IOptions<ClusterOptions> options, CancellationToken cancellationToken) =>
        HeadFileAsync(context, ClusterEndpointFileKind.Manifest, diskId, relativePath, store, options.Value, cancellationToken);

    private static Task DeleteManifestAsync(HttpContext context, string diskId, string relativePath, IClusterShardStore store, IOptions<ClusterOptions> options, CancellationToken cancellationToken) =>
        DeleteFileAsync(context, ClusterEndpointFileKind.Manifest, diskId, relativePath, store, options.Value, cancellationToken);

    private static async Task PutFileAsync(
        HttpContext context,
        ClusterEndpointFileKind kind,
        string diskId,
        string relativePath,
        IClusterShardStore store,
        ClusterOptions options,
        CancellationToken cancellationToken)
    {
        if (!TryApplyAuthorization(context, options))
        {
            return;
        }

        var maxBytes = Math.Max(1, options.MaxShardTransferBytes);
        if (context.Request.ContentLength is not null && context.Request.ContentLength > maxBytes)
        {
            context.Response.StatusCode = StatusCodes.Status413PayloadTooLarge;
            return;
        }

        try
        {
            var expectedLength = ReadExpectedLength(context) ?? context.Request.ContentLength;
            var expectedChecksum = context.Request.Headers[ShardChecksumHeader].FirstOrDefault();
            var result = await (kind switch
            {
                ShardEndpointFileKind => store.WriteShardAsync(diskId, relativePath, context.Request.Body, expectedLength, expectedChecksum, maxBytes, cancellationToken),
                ManifestEndpointFileKind => store.WriteManifestAsync(diskId, relativePath, context.Request.Body, expectedLength, expectedChecksum, maxBytes, cancellationToken)
            });

            context.Response.StatusCode = StatusCodes.Status204NoContent;
            context.Response.Headers[ShardLengthHeader] = result.Length.ToString(System.Globalization.CultureInfo.InvariantCulture);
            context.Response.Headers[ShardChecksumHeader] = result.ChecksumSha256;
        }
        catch (MeansException ex)
        {
            await WriteInternalErrorAsync(context, ex, cancellationToken);
        }
    }

    private static async Task GetFileAsync(
        HttpContext context,
        ClusterEndpointFileKind kind,
        string diskId,
        string relativePath,
        IClusterShardStore store,
        ClusterOptions options,
        CancellationToken cancellationToken)
    {
        if (!TryApplyAuthorization(context, options))
        {
            return;
        }

        try
        {
            await using var file = await (kind switch
            {
                ShardEndpointFileKind => store.OpenShardAsync(diskId, relativePath, cancellationToken),
                ManifestEndpointFileKind => store.OpenManifestAsync(diskId, relativePath, cancellationToken)
            });

            context.Response.StatusCode = StatusCodes.Status200OK;
            context.Response.ContentType = kind.ContentType;
            context.Response.ContentLength = file.Length;
            context.Response.Headers[ShardLengthHeader] = file.Length.ToString(System.Globalization.CultureInfo.InvariantCulture);
            if (!string.IsNullOrWhiteSpace(file.ContentPath))
            {
                await context.Response.SendFileAsync(file.ContentPath, 0, file.Length, cancellationToken);
                return;
            }

            await file.Content.CopyToAsync(context.Response.Body, cancellationToken);
        }
        catch (MeansException ex)
        {
            await WriteInternalErrorAsync(context, ex, cancellationToken);
        }
    }

    private static async Task DeleteFileAsync(
        HttpContext context,
        ClusterEndpointFileKind kind,
        string diskId,
        string relativePath,
        IClusterShardStore store,
        ClusterOptions options,
        CancellationToken cancellationToken)
    {
        if (!TryApplyAuthorization(context, options))
        {
            return;
        }

        try
        {
            var deleted = await (kind switch
            {
                ShardEndpointFileKind => store.DeleteShardAsync(diskId, relativePath, cancellationToken),
                ManifestEndpointFileKind => store.DeleteManifestAsync(diskId, relativePath, cancellationToken)
            });
            context.Response.StatusCode = deleted ? StatusCodes.Status204NoContent : StatusCodes.Status404NotFound;
        }
        catch (MeansException ex)
        {
            await WriteInternalErrorAsync(context, ex, cancellationToken);
        }
    }

    private static async Task HeadFileAsync(
        HttpContext context,
        ClusterEndpointFileKind kind,
        string diskId,
        string relativePath,
        IClusterShardStore store,
        ClusterOptions options,
        CancellationToken cancellationToken)
    {
        if (!TryApplyAuthorization(context, options))
        {
            return;
        }

        try
        {
            var stat = await (kind switch
            {
                ShardEndpointFileKind => store.StatShardAsync(diskId, relativePath, cancellationToken),
                ManifestEndpointFileKind => store.StatManifestAsync(diskId, relativePath, cancellationToken)
            });
            WriteStatHeaders(context, stat);
        }
        catch (MeansException ex)
        {
            await WriteInternalErrorAsync(context, ex, cancellationToken);
        }
    }

    private static void WriteStatHeaders(HttpContext context, ClusterShardStatResult stat)
    {
        context.Response.StatusCode = StatusCodes.Status200OK;
        context.Response.ContentLength = stat.Length;
        context.Response.Headers[ShardLengthHeader] = stat.Length.ToString(System.Globalization.CultureInfo.InvariantCulture);
        context.Response.Headers[ShardChecksumHeader] = stat.ChecksumSha256;
    }

    private static bool TryApplyAuthorization(HttpContext context, ClusterOptions options)
    {
        var decision = EvaluateAuthorization(context, options);
        switch (decision)
        {
            case ClusterAuthorized:
                return true;
            case ClusterAuthDisabled:
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                return false;
            case ClusterAuthUnauthorized:
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                return false;
            default:
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                return false;
        }
    }

    private static ClusterAuthDecision EvaluateAuthorization(HttpContext context, ClusterOptions options)
    {
        if (string.IsNullOrWhiteSpace(options.InternalAuthToken))
        {
            return new ClusterAuthDisabled();
        }

        var supplied = context.Request.Headers[ClusterTokenHeader].FirstOrDefault();
        return string.IsNullOrWhiteSpace(supplied) || !FixedTimeEquals(supplied, options.InternalAuthToken)
            ? new ClusterAuthUnauthorized()
            : new ClusterAuthorized();
    }

    private static bool FixedTimeEquals(string left, string right)
    {
        var leftBytes = Encoding.UTF8.GetBytes(left);
        var rightBytes = Encoding.UTF8.GetBytes(right);
        return leftBytes.Length == rightBytes.Length
            && CryptographicOperations.FixedTimeEquals(leftBytes, rightBytes);
    }

    private static long? ReadExpectedLength(HttpContext context)
    {
        var value = context.Request.Headers[ShardLengthHeader].FirstOrDefault();
        return long.TryParse(value, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var length)
            ? length
            : null;
    }

    private static async Task WriteInternalErrorAsync(
        HttpContext context,
        MeansException exception,
        CancellationToken cancellationToken)
    {
        if (context.Response.HasStarted)
        {
            return;
        }

        context.Response.Clear();
        context.Response.StatusCode = exception.StatusCode;
        context.Response.Headers["x-means-error-code"] = exception.Code;
        context.Response.ContentType = "text/plain; charset=utf-8";
        await context.Response.WriteAsync(exception.Message, cancellationToken);
    }

    private static void ExchangeHlcHeaders(HttpContext context, IClusterControlPlaneCoordinator controlPlane)
    {
        var incoming = context.Request.Headers[HttpClusterPeerClient.HlcHeader].FirstOrDefault();
        var updated = controlPlane.ObserveClock(incoming);
        context.Response.Headers[HttpClusterPeerClient.HlcHeader] = updated.Format();
    }

    private static async Task WriteJsonAsync<T>(
        HttpContext context,
        int statusCode,
        T value,
        System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> typeInfo,
        CancellationToken cancellationToken)
    {
        context.Response.StatusCode = statusCode;
        context.Response.ContentType = "application/json; charset=utf-8";
        await JsonSerializer.SerializeAsync(context.Response.Body, value, typeInfo, cancellationToken);
    }

    private static async Task PostHeartbeatAsync(
        HttpContext context,
        XlFsStore localStore,
        LocalClusterNodeHeartbeatService heartbeatService,
        IClusterControlPlaneCoordinator controlPlane,
        IOptions<ClusterOptions> options,
        CancellationToken cancellationToken)
    {
        if (!TryApplyAuthorization(context, options.Value))
        {
            return;
        }

        ExchangeHlcHeaders(context, controlPlane);
        try
        {
            var payload = await JsonSerializer.DeserializeAsync(
                context.Request.Body,
                MeansJsonContext.Default.PeerHeartbeatExchangeRequest,
                cancellationToken);
            if (payload is null)
            {
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                return;
            }

            await heartbeatService.RecordRemoteHeartbeatAsync(
                payload.Node,
                payload.ControlRevision,
                payload.ObjectCount,
                payload.UsedBytes,
                payload.BucketUsages ?? [],
                cancellationToken);

            var now = DateTimeOffset.UtcNow;
            var selfReg = heartbeatService.CreateLocalRegistration(now);
            var (objCount, usedBytes, usages) = await localStore.GetLocalUsageSummaryAsync(cancellationToken);
            var rev = await localStore.GetControlRevisionAsync(cancellationToken);
            var poolState = await localStore.GetPoolStateAsync(selfReg.PoolId, cancellationToken);
            var drainProgress = await localStore.GetPoolDrainProgressAsync(selfReg.PoolId, cancellationToken);
            var leader = options.Value.ResolveSystemLeader();

            var response = new PeerHeartbeatExchangeResponse(
                selfReg,
                rev,
                controlPlane.NextClock().Format(),
                options.Value.ResolveSystemPoolId(),
                leader?.NodeId,
                objCount,
                usedBytes,
                poolState,
                drainProgress,
                usages);
            await WriteJsonAsync(context, StatusCodes.Status200OK, response, MeansJsonContext.Default.PeerHeartbeatExchangeResponse, cancellationToken);
        }
        catch (MeansException ex)
        {
            await WriteInternalErrorAsync(context, ex, cancellationToken);
        }
    }

    private static async Task GetStatusAsync(
        HttpContext context,
        XlFsStore localStore,
        LocalClusterNodeHeartbeatService heartbeatService,
        IClusterControlPlaneCoordinator controlPlane,
        IOptions<ClusterOptions> options,
        CancellationToken cancellationToken)
    {
        if (!TryApplyAuthorization(context, options.Value))
        {
            return;
        }

        ExchangeHlcHeaders(context, controlPlane);
        var now = DateTimeOffset.UtcNow;
        var selfReg = heartbeatService.CreateLocalRegistration(now);
        var (objCount, usedBytes, usages) = await localStore.GetLocalUsageSummaryAsync(cancellationToken);
        var rev = await localStore.GetControlRevisionAsync(cancellationToken);
        var poolState = await localStore.GetPoolStateAsync(selfReg.PoolId, cancellationToken);
        var drainProgress = await localStore.GetPoolDrainProgressAsync(selfReg.PoolId, cancellationToken);
        var leader = options.Value.ResolveSystemLeader();
        var response = new PeerHeartbeatExchangeResponse(
            selfReg,
            rev,
            controlPlane.NextClock().Format(),
            options.Value.ResolveSystemPoolId(),
            leader?.NodeId,
            objCount,
            usedBytes,
            poolState,
            drainProgress,
            usages);
        await WriteJsonAsync(context, StatusCodes.Status200OK, response, MeansJsonContext.Default.PeerHeartbeatExchangeResponse, cancellationToken);
    }

    private static async Task PostControlMutateAsync(
        HttpContext context,
        IClusterControlPlaneCoordinator controlPlane,
        IOptions<ClusterOptions> options,
        CancellationToken cancellationToken)
    {
        if (!TryApplyAuthorization(context, options.Value))
        {
            return;
        }

        ExchangeHlcHeaders(context, controlPlane);
        try
        {
            var payload = await JsonSerializer.DeserializeAsync(
                context.Request.Body,
                MeansJsonContext.Default.ClusterControlMutateRequest,
                cancellationToken);
            if (payload is null)
            {
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                return;
            }

            var result = await controlPlane.AcceptFollowerMutationAsync(payload, cancellationToken);
            await WriteJsonAsync(context, StatusCodes.Status200OK, result, MeansJsonContext.Default.ClusterControlMutateResponse, cancellationToken);
        }
        catch (MeansException ex)
        {
            await WriteInternalErrorAsync(context, ex, cancellationToken);
        }
    }

    private static async Task PostControlApplyAsync(
        HttpContext context,
        IClusterControlPlaneCoordinator controlPlane,
        IOptions<ClusterOptions> options,
        CancellationToken cancellationToken)
    {
        if (!TryApplyAuthorization(context, options.Value))
        {
            return;
        }

        ExchangeHlcHeaders(context, controlPlane);
        try
        {
            var payload = await JsonSerializer.DeserializeAsync(
                context.Request.Body,
                MeansJsonContext.Default.ClusterControlMutationBatch,
                cancellationToken);
            if (payload is null)
            {
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                return;
            }

            await controlPlane.ApplyReplicatedBatchAsync(payload, cancellationToken);
            context.Response.StatusCode = StatusCodes.Status204NoContent;
        }
        catch (MeansException ex)
        {
            await WriteInternalErrorAsync(context, ex, cancellationToken);
        }
    }

    private static async Task GetControlSyncAsync(
        HttpContext context,
        IClusterControlPlaneCoordinator controlPlane,
        IOptions<ClusterOptions> options,
        CancellationToken cancellationToken)
    {
        if (!TryApplyAuthorization(context, options.Value))
        {
            return;
        }

        ExchangeHlcHeaders(context, controlPlane);
        try
        {
            var sinceRaw = context.Request.Query["sinceRevision"].FirstOrDefault();
            var sinceRevision = long.TryParse(sinceRaw, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var parsed)
                ? parsed
                : 0L;
            var result = await controlPlane.ExportSyncAsync(sinceRevision, cancellationToken);
            await WriteJsonAsync(context, StatusCodes.Status200OK, result, MeansJsonContext.Default.ClusterControlSyncResponse, cancellationToken);
        }
        catch (MeansException ex)
        {
            await WriteInternalErrorAsync(context, ex, cancellationToken);
        }
    }

    private static bool TryAuthorizePoolRequest(
        HttpContext context,
        string poolId,
        IClusterControlPlaneCoordinator controlPlane,
        ClusterOptions options)
    {
        if (!TryApplyAuthorization(context, options))
        {
            return false;
        }

        ExchangeHlcHeaders(context, controlPlane);
        if (!string.Equals(poolId, controlPlane.SelfPoolId, StringComparison.Ordinal))
        {
            context.Response.StatusCode = StatusCodes.Status409Conflict;
            context.Response.Headers["x-means-error-code"] = MeansErrorCodes.InvalidArgument;
            return false;
        }

        return true;
    }

    private static bool TryReadBucketAndKey(HttpContext context, out string bucket, out string key)
    {
        bucket = context.Request.Query["bucket"].FirstOrDefault() ?? string.Empty;
        key = context.Request.Query["key"].FirstOrDefault() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(bucket) || string.IsNullOrEmpty(key))
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            context.Response.Headers["x-means-error-code"] = MeansErrorCodes.InvalidArgument;
            return false;
        }

        return true;
    }

    private static async Task GetPoolObjectMetaAsync(
        HttpContext context,
        string poolId,
        XlFsStore localStore,
        IClusterControlPlaneCoordinator controlPlane,
        IOptions<ClusterOptions> options,
        CancellationToken cancellationToken)
    {
        if (!TryAuthorizePoolRequest(context, poolId, controlPlane, options.Value)
            || !TryReadBucketAndKey(context, out var bucket, out var key))
        {
            return;
        }

        try
        {
            var versionId = context.Request.Query["versionId"].FirstOrDefault();
            var located = await localStore.LocateLocalObjectAsync(bucket, key, versionId, cancellationToken);
            await WriteJsonAsync(context, StatusCodes.Status200OK, located, MeansJsonContext.Default.PoolObjectLocateResult, cancellationToken);
        }
        catch (MeansException ex)
        {
            await WriteInternalErrorAsync(context, ex, cancellationToken);
        }
    }

    private static async Task PutPoolObjectAsync(
        HttpContext context,
        string poolId,
        XlFsStore localStore,
        IClusterControlPlaneCoordinator controlPlane,
        IOptions<ClusterOptions> options,
        CancellationToken cancellationToken)
    {
        if (!TryAuthorizePoolRequest(context, poolId, controlPlane, options.Value)
            || !TryReadBucketAndKey(context, out var bucket, out var key))
        {
            return;
        }

        try
        {
            var encodedMeta = context.Request.Headers[HttpClusterPeerClient.PutMetaHeader].FirstOrDefault();
            PoolPutObjectMetadata? meta = null;
            if (!string.IsNullOrWhiteSpace(encodedMeta))
            {
                try
                {
                    var bytes = Convert.FromBase64String(encodedMeta);
                    meta = JsonSerializer.Deserialize(bytes, MeansJsonContext.Default.PoolPutObjectMetadata);
                }
                catch (Exception ex) when (ex is FormatException or JsonException)
                {
                    throw new MeansException(MeansErrorCodes.InvalidArgument, "Malformed cluster put metadata header.", 400);
                }
            }

            var request = new PutObjectRequest(
                bucket,
                key,
                context.Request.Body,
                meta?.ContentType ?? "application/octet-stream",
                meta?.Metadata ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
                meta?.CacheControl,
                meta?.ContentDisposition,
                meta?.IdempotencyKey,
                meta?.ServerSideEncryption,
                meta?.KmsKeyId,
                meta?.StorageClass,
                meta?.Retention,
                meta?.LegalHold,
                meta?.TenantId,
                meta?.Tags,
                meta?.IsReplica ?? false,
                context.Request.ContentLength);

            var info = await localStore.PutObjectAsync(request, cancellationToken);
            await WriteJsonAsync(context, StatusCodes.Status200OK, info, MeansJsonContext.Default.ObjectInfo, cancellationToken);
        }
        catch (MeansException ex)
        {
            await WriteInternalErrorAsync(context, ex, cancellationToken);
        }
    }

    private static async Task GetPoolObjectAsync(
        HttpContext context,
        string poolId,
        XlFsStore localStore,
        IClusterControlPlaneCoordinator controlPlane,
        IOptions<ClusterOptions> options,
        CancellationToken cancellationToken)
    {
        if (!TryAuthorizePoolRequest(context, poolId, controlPlane, options.Value)
            || !TryReadBucketAndKey(context, out var bucket, out var key))
        {
            return;
        }

        try
        {
            var versionId = context.Request.Query["versionId"].FirstOrDefault();
            await using var data = await localStore.GetObjectAsync(bucket, key, versionId, cancellationToken);
            var infoBytes = JsonSerializer.SerializeToUtf8Bytes(data.Info, MeansJsonContext.Default.ObjectInfo);
            context.Response.StatusCode = StatusCodes.Status200OK;
            context.Response.ContentType = "application/octet-stream";
            context.Response.ContentLength = data.Info.ContentLength;
            context.Response.Headers[HttpClusterPeerClient.ObjectInfoHeader] = Convert.ToBase64String(infoBytes);
            if (!string.IsNullOrWhiteSpace(data.ContentPath) && File.Exists(data.ContentPath))
            {
                await context.Response.SendFileAsync(data.ContentPath, 0, data.Info.ContentLength, cancellationToken);
                return;
            }

            await data.Content.CopyToAsync(context.Response.Body, cancellationToken);
        }
        catch (MeansException ex)
        {
            await WriteInternalErrorAsync(context, ex, cancellationToken);
        }
    }

    private static async Task DeletePoolObjectAsync(
        HttpContext context,
        string poolId,
        XlFsStore localStore,
        IClusterControlPlaneCoordinator controlPlane,
        IOptions<ClusterOptions> options,
        CancellationToken cancellationToken)
    {
        if (!TryAuthorizePoolRequest(context, poolId, controlPlane, options.Value)
            || !TryReadBucketAndKey(context, out var bucket, out var key))
        {
            return;
        }

        try
        {
            var versionId = context.Request.Query["versionId"].FirstOrDefault();
            var bypass = string.Equals(context.Request.Query["bypassGovernance"].FirstOrDefault(), "true", StringComparison.OrdinalIgnoreCase);
            var olderThanClock = context.Request.Query["olderThanClock"].FirstOrDefault();
            var result = await localStore.DeleteLocalObjectIfOlderThanAsync(bucket, key, versionId, bypass, olderThanClock, cancellationToken);
            await WriteJsonAsync(context, StatusCodes.Status200OK, result, MeansJsonContext.Default.DeleteObjectResult, cancellationToken);
        }
        catch (MeansException ex)
        {
            await WriteInternalErrorAsync(context, ex, cancellationToken);
        }
    }

    private static async Task PostPoolBatchDeleteAsync(
        HttpContext context,
        string poolId,
        XlFsStore localStore,
        IClusterControlPlaneCoordinator controlPlane,
        IOptions<ClusterOptions> options,
        CancellationToken cancellationToken)
    {
        if (!TryAuthorizePoolRequest(context, poolId, controlPlane, options.Value))
        {
            return;
        }

        try
        {
            var payload = await JsonSerializer.DeserializeAsync(
                context.Request.Body,
                MeansJsonContext.Default.PoolBatchDeleteRequest,
                cancellationToken);
            if (payload is null)
            {
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                return;
            }

            var result = await localStore.DeleteObjectsAsync(payload.BucketName, payload.Objects, payload.BypassGovernanceRetention, cancellationToken);
            await WriteJsonAsync(context, StatusCodes.Status200OK, result, MeansJsonContext.Default.BatchDeleteResult, cancellationToken);
        }
        catch (MeansException ex)
        {
            await WriteInternalErrorAsync(context, ex, cancellationToken);
        }
    }

    private static async Task PostPoolListAsync(
        HttpContext context,
        string poolId,
        XlFsStore localStore,
        IClusterControlPlaneCoordinator controlPlane,
        IOptions<ClusterOptions> options,
        CancellationToken cancellationToken)
    {
        if (!TryAuthorizePoolRequest(context, poolId, controlPlane, options.Value))
        {
            return;
        }

        try
        {
            var payload = await JsonSerializer.DeserializeAsync(
                context.Request.Body,
                MeansJsonContext.Default.PoolListRequest,
                cancellationToken);
            if (payload is null)
            {
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                return;
            }

            var result = await localStore.ListLocalPoolAsync(payload, cancellationToken);
            await WriteJsonAsync(context, StatusCodes.Status200OK, result, MeansJsonContext.Default.PoolListResponse, cancellationToken);
        }
        catch (MeansException ex)
        {
            await WriteInternalErrorAsync(context, ex, cancellationToken);
        }
    }

    private static async Task PostPoolMultipartInitiateAsync(
        HttpContext context,
        string poolId,
        XlFsStore localStore,
        IClusterControlPlaneCoordinator controlPlane,
        IOptions<ClusterOptions> options,
        CancellationToken cancellationToken)
    {
        if (!TryAuthorizePoolRequest(context, poolId, controlPlane, options.Value))
        {
            return;
        }

        try
        {
            var payload = await JsonSerializer.DeserializeAsync(
                context.Request.Body,
                MeansJsonContext.Default.PoolMultipartInitiateRequest,
                cancellationToken);
            if (payload is null)
            {
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                return;
            }

            var result = await localStore.InitiateMultipartUploadWithExplicitIdAsync(
                new InitiateMultipartUploadRequest(
                    payload.BucketName,
                    payload.Key,
                    payload.ContentType,
                    payload.Metadata ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
                    payload.CacheControl,
                    payload.ContentDisposition,
                    payload.ServerSideEncryption,
                    payload.KmsKeyId,
                    payload.StorageClass,
                    payload.Retention,
                    payload.LegalHold),
                payload.ExplicitUploadId,
                cancellationToken);
            await WriteJsonAsync(context, StatusCodes.Status200OK, result, MeansJsonContext.Default.MultipartUploadInfo, cancellationToken);
        }
        catch (MeansException ex)
        {
            await WriteInternalErrorAsync(context, ex, cancellationToken);
        }
    }

    private static async Task PutPoolMultipartPartAsync(
        HttpContext context,
        string poolId,
        XlFsStore localStore,
        IClusterControlPlaneCoordinator controlPlane,
        IOptions<ClusterOptions> options,
        CancellationToken cancellationToken)
    {
        if (!TryAuthorizePoolRequest(context, poolId, controlPlane, options.Value))
        {
            return;
        }

        try
        {
            var bucket = context.Request.Query["bucket"].FirstOrDefault() ?? string.Empty;
            var key = context.Request.Query["key"].FirstOrDefault() ?? string.Empty;
            var uploadId = context.Request.Query["uploadId"].FirstOrDefault() ?? string.Empty;
            var partNumber = int.TryParse(context.Request.Query["partNumber"].FirstOrDefault(), out var pn) ? pn : 0;
            var result = await localStore.UploadPartAsync(
                new UploadPartRequest(bucket, key, uploadId, partNumber, context.Request.Body),
                cancellationToken);
            await WriteJsonAsync(context, StatusCodes.Status200OK, result, MeansJsonContext.Default.MultipartPartInfo, cancellationToken);
        }
        catch (MeansException ex)
        {
            await WriteInternalErrorAsync(context, ex, cancellationToken);
        }
    }

    private static async Task PostPoolMultipartCompleteAsync(
        HttpContext context,
        string poolId,
        XlFsStore localStore,
        IClusterControlPlaneCoordinator controlPlane,
        IOptions<ClusterOptions> options,
        CancellationToken cancellationToken)
    {
        if (!TryAuthorizePoolRequest(context, poolId, controlPlane, options.Value))
        {
            return;
        }

        try
        {
            var payload = await JsonSerializer.DeserializeAsync(
                context.Request.Body,
                MeansJsonContext.Default.PoolMultipartCompleteRequest,
                cancellationToken);
            if (payload is null)
            {
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                return;
            }

            var result = await localStore.CompleteMultipartUploadAsync(
                new CompleteMultipartUploadRequest(payload.BucketName, payload.Key, payload.UploadId, payload.Parts),
                cancellationToken);
            await WriteJsonAsync(context, StatusCodes.Status200OK, result, MeansJsonContext.Default.ObjectInfo, cancellationToken);
        }
        catch (MeansException ex)
        {
            await WriteInternalErrorAsync(context, ex, cancellationToken);
        }
    }

    private static async Task DeletePoolMultipartAbortAsync(
        HttpContext context,
        string poolId,
        XlFsStore localStore,
        IClusterControlPlaneCoordinator controlPlane,
        IOptions<ClusterOptions> options,
        CancellationToken cancellationToken)
    {
        if (!TryAuthorizePoolRequest(context, poolId, controlPlane, options.Value))
        {
            return;
        }

        try
        {
            var bucket = context.Request.Query["bucket"].FirstOrDefault() ?? string.Empty;
            var key = context.Request.Query["key"].FirstOrDefault() ?? string.Empty;
            var uploadId = context.Request.Query["uploadId"].FirstOrDefault() ?? string.Empty;
            await localStore.AbortMultipartUploadAsync(bucket, key, uploadId, cancellationToken);
            context.Response.StatusCode = StatusCodes.Status204NoContent;
        }
        catch (MeansException ex)
        {
            await WriteInternalErrorAsync(context, ex, cancellationToken);
        }
    }

    private static async Task GetPoolMultipartPartsAsync(
        HttpContext context,
        string poolId,
        XlFsStore localStore,
        IClusterControlPlaneCoordinator controlPlane,
        IOptions<ClusterOptions> options,
        CancellationToken cancellationToken)
    {
        if (!TryAuthorizePoolRequest(context, poolId, controlPlane, options.Value))
        {
            return;
        }

        try
        {
            var bucket = context.Request.Query["bucket"].FirstOrDefault() ?? string.Empty;
            var key = context.Request.Query["key"].FirstOrDefault() ?? string.Empty;
            var uploadId = context.Request.Query["uploadId"].FirstOrDefault() ?? string.Empty;
            var marker = int.TryParse(context.Request.Query["partNumberMarker"].FirstOrDefault(), out var m) ? m : 0;
            var maxParts = int.TryParse(context.Request.Query["maxParts"].FirstOrDefault(), out var mp) ? mp : 1000;
            var result = await localStore.ListPartsAsync(bucket, key, uploadId, marker, maxParts, cancellationToken);
            await WriteJsonAsync(context, StatusCodes.Status200OK, result, MeansJsonContext.Default.ListPartsResult, cancellationToken);
        }
        catch (MeansException ex)
        {
            await WriteInternalErrorAsync(context, ex, cancellationToken);
        }
    }

    private static async Task GetPoolObjectTaggingAsync(
        HttpContext context,
        string poolId,
        XlFsStore localStore,
        IClusterControlPlaneCoordinator controlPlane,
        IOptions<ClusterOptions> options,
        CancellationToken cancellationToken)
    {
        if (!TryAuthorizePoolRequest(context, poolId, controlPlane, options.Value)
            || !TryReadBucketAndKey(context, out var bucket, out var key))
        {
            return;
        }

        try
        {
            var versionId = context.Request.Query["versionId"].FirstOrDefault();
            var result = await localStore.GetObjectTaggingAsync(bucket, key, versionId, cancellationToken);
            await WriteJsonAsync(context, StatusCodes.Status200OK, result, MeansJsonContext.Default.ObjectTagSet, cancellationToken);
        }
        catch (MeansException ex)
        {
            await WriteInternalErrorAsync(context, ex, cancellationToken);
        }
    }

    private static async Task PutPoolObjectTaggingAsync(
        HttpContext context,
        string poolId,
        XlFsStore localStore,
        IClusterControlPlaneCoordinator controlPlane,
        IOptions<ClusterOptions> options,
        CancellationToken cancellationToken)
    {
        if (!TryAuthorizePoolRequest(context, poolId, controlPlane, options.Value)
            || !TryReadBucketAndKey(context, out var bucket, out var key))
        {
            return;
        }

        try
        {
            var versionId = context.Request.Query["versionId"].FirstOrDefault();
            var payload = await JsonSerializer.DeserializeAsync(context.Request.Body, MeansJsonContext.Default.ObjectTagSet, cancellationToken);
            if (payload is null)
            {
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                return;
            }

            await localStore.PutObjectTaggingAsync(bucket, key, versionId, payload, cancellationToken);
            context.Response.StatusCode = StatusCodes.Status204NoContent;
        }
        catch (MeansException ex)
        {
            await WriteInternalErrorAsync(context, ex, cancellationToken);
        }
    }

    private static async Task DeletePoolObjectTaggingAsync(
        HttpContext context,
        string poolId,
        XlFsStore localStore,
        IClusterControlPlaneCoordinator controlPlane,
        IOptions<ClusterOptions> options,
        CancellationToken cancellationToken)
    {
        if (!TryAuthorizePoolRequest(context, poolId, controlPlane, options.Value)
            || !TryReadBucketAndKey(context, out var bucket, out var key))
        {
            return;
        }

        try
        {
            var versionId = context.Request.Query["versionId"].FirstOrDefault();
            await localStore.DeleteObjectTaggingAsync(bucket, key, versionId, cancellationToken);
            context.Response.StatusCode = StatusCodes.Status204NoContent;
        }
        catch (MeansException ex)
        {
            await WriteInternalErrorAsync(context, ex, cancellationToken);
        }
    }

    private static async Task GetPoolObjectRetentionAsync(
        HttpContext context,
        string poolId,
        XlFsStore localStore,
        IClusterControlPlaneCoordinator controlPlane,
        IOptions<ClusterOptions> options,
        CancellationToken cancellationToken)
    {
        if (!TryAuthorizePoolRequest(context, poolId, controlPlane, options.Value)
            || !TryReadBucketAndKey(context, out var bucket, out var key))
        {
            return;
        }

        try
        {
            var versionId = context.Request.Query["versionId"].FirstOrDefault();
            var result = await localStore.GetObjectRetentionAsync(bucket, key, versionId, cancellationToken);
            if (result is null)
            {
                context.Response.StatusCode = StatusCodes.Status204NoContent;
                return;
            }

            await WriteJsonAsync(context, StatusCodes.Status200OK, result, MeansJsonContext.Default.ObjectRetention, cancellationToken);
        }
        catch (MeansException ex)
        {
            await WriteInternalErrorAsync(context, ex, cancellationToken);
        }
    }

    private static async Task PutPoolObjectRetentionAsync(
        HttpContext context,
        string poolId,
        XlFsStore localStore,
        IClusterControlPlaneCoordinator controlPlane,
        IOptions<ClusterOptions> options,
        CancellationToken cancellationToken)
    {
        if (!TryAuthorizePoolRequest(context, poolId, controlPlane, options.Value)
            || !TryReadBucketAndKey(context, out var bucket, out var key))
        {
            return;
        }

        try
        {
            var versionId = context.Request.Query["versionId"].FirstOrDefault();
            var bypass = string.Equals(context.Request.Query["bypassGovernance"].FirstOrDefault(), "true", StringComparison.OrdinalIgnoreCase);
            var payload = await JsonSerializer.DeserializeAsync(context.Request.Body, MeansJsonContext.Default.ObjectRetention, cancellationToken);
            if (payload is null)
            {
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                return;
            }

            await localStore.PutObjectRetentionAsync(bucket, key, versionId, payload, bypass, cancellationToken);
            context.Response.StatusCode = StatusCodes.Status204NoContent;
        }
        catch (MeansException ex)
        {
            await WriteInternalErrorAsync(context, ex, cancellationToken);
        }
    }

    private static async Task GetPoolObjectLegalHoldAsync(
        HttpContext context,
        string poolId,
        XlFsStore localStore,
        IClusterControlPlaneCoordinator controlPlane,
        IOptions<ClusterOptions> options,
        CancellationToken cancellationToken)
    {
        if (!TryAuthorizePoolRequest(context, poolId, controlPlane, options.Value)
            || !TryReadBucketAndKey(context, out var bucket, out var key))
        {
            return;
        }

        try
        {
            var versionId = context.Request.Query["versionId"].FirstOrDefault();
            var result = await localStore.GetObjectLegalHoldAsync(bucket, key, versionId, cancellationToken);
            if (result is null)
            {
                context.Response.StatusCode = StatusCodes.Status204NoContent;
                return;
            }

            await WriteJsonAsync(context, StatusCodes.Status200OK, result, MeansJsonContext.Default.ObjectLegalHold, cancellationToken);
        }
        catch (MeansException ex)
        {
            await WriteInternalErrorAsync(context, ex, cancellationToken);
        }
    }

    private static async Task PutPoolObjectLegalHoldAsync(
        HttpContext context,
        string poolId,
        XlFsStore localStore,
        IClusterControlPlaneCoordinator controlPlane,
        IOptions<ClusterOptions> options,
        CancellationToken cancellationToken)
    {
        if (!TryAuthorizePoolRequest(context, poolId, controlPlane, options.Value)
            || !TryReadBucketAndKey(context, out var bucket, out var key))
        {
            return;
        }

        try
        {
            var versionId = context.Request.Query["versionId"].FirstOrDefault();
            var payload = await JsonSerializer.DeserializeAsync(context.Request.Body, MeansJsonContext.Default.ObjectLegalHold, cancellationToken);
            if (payload is null)
            {
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                return;
            }

            await localStore.PutObjectLegalHoldAsync(bucket, key, versionId, payload, cancellationToken);
            context.Response.StatusCode = StatusCodes.Status204NoContent;
        }
        catch (MeansException ex)
        {
            await WriteInternalErrorAsync(context, ex, cancellationToken);
        }
    }

    private static async Task GetMetricsSummaryAsync(
        HttpContext context,
        XlFsStore localStore,
        IClusterControlPlaneCoordinator controlPlane,
        IOptions<ClusterOptions> options,
        CancellationToken cancellationToken)
    {
        if (!TryApplyAuthorization(context, options.Value))
        {
            return;
        }

        ExchangeHlcHeaders(context, controlPlane);
        var summary = await localStore.GetLocalMetricsSummaryAsync(
            controlPlane.SelfNodeId,
            controlPlane.SelfPoolId,
            cancellationToken);
        await WriteJsonAsync(context, StatusCodes.Status200OK, summary, MeansJsonContext.Default.ClusterMetricsSummaryResponse, cancellationToken);
    }
}
