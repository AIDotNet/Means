using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using Means.Configuration;
using Means.Core;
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
        context.Response.ContentType = "text/plain; charset=utf-8";
        await context.Response.WriteAsync(exception.Message, cancellationToken);
    }
}
