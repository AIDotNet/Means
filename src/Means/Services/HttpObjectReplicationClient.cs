using System.Net;
using System.Net.Http.Headers;
using Means.Core;
using Means.Protocol.S3;

namespace Means.Services;

/// <summary>
/// Replicates objects and delete markers to a remote S3-compatible Means cluster over HTTP using SigV4 signing.
/// Sends <c>x-amz-replication-status: REPLICA</c> so the target cluster marks the written object as a replica
/// and avoids bidirectional replication loops.
/// </summary>
public sealed class HttpObjectReplicationClient : IObjectReplicationClient, IDisposable
{
    private const string ReplicationStatusHeader = "x-amz-replication-status";
    private const string StorageClassHeader = "x-amz-storage-class";
    private const string TaggingHeader = "x-amz-tagging";

    private readonly HttpClient _httpClient;
    private readonly bool _ownsClient;

    public HttpObjectReplicationClient()
        : this(CreateDefaultClient(), ownsClient: true)
    {
    }

    public HttpObjectReplicationClient(HttpClient httpClient, bool ownsClient = false)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _ownsClient = ownsClient;
    }

    public void Dispose()
    {
        if (_ownsClient)
        {
            _httpClient.Dispose();
        }
    }

    public async Task ReplicateObjectAsync(
        ReplicationDestination destination,
        RemoteReplicationObject sourceObject,
        CancellationToken cancellationToken)
    {
        var uri = BuildObjectUri(destination, sourceObject.Key);
        using var request = new HttpRequestMessage(HttpMethod.Put, uri);
        var streamContent = new StreamContent(sourceObject.Content);
        var contentType = string.IsNullOrWhiteSpace(sourceObject.ContentType)
            ? "application/octet-stream"
            : sourceObject.ContentType;
        if (MediaTypeHeaderValue.TryParse(contentType, out var parsedContentType))
        {
            streamContent.Headers.ContentType = parsedContentType;
        }
        else
        {
            streamContent.Headers.TryAddWithoutValidation("Content-Type", contentType);
        }

        streamContent.Headers.ContentLength = sourceObject.ContentLength;
        if (!string.IsNullOrWhiteSpace(sourceObject.ContentDisposition))
        {
            streamContent.Headers.TryAddWithoutValidation("Content-Disposition", sourceObject.ContentDisposition);
        }

        request.Content = streamContent;

        if (!string.IsNullOrWhiteSpace(sourceObject.CacheControl))
        {
            request.Headers.TryAddWithoutValidation("Cache-Control", sourceObject.CacheControl);
        }

        foreach (var item in sourceObject.Metadata)
        {
            request.Headers.TryAddWithoutValidation("x-amz-meta-" + item.Key, item.Value);
        }

        if (sourceObject.Tags.Count > 0)
        {
            var encodedTags = string.Join(
                '&',
                sourceObject.Tags.Select(tag => Uri.EscapeDataString(tag.Key) + "=" + Uri.EscapeDataString(tag.Value)));
            request.Headers.TryAddWithoutValidation(TaggingHeader, encodedTags);
        }

        if (!string.IsNullOrWhiteSpace(destination.StorageClass))
        {
            request.Headers.TryAddWithoutValidation(StorageClassHeader, destination.StorageClass.Trim());
        }

        request.Headers.TryAddWithoutValidation(ReplicationStatusHeader, ObjectReplicationStatuses.Replica);
        SignIfConfigured(request, destination);

        using var response = await SendAsync(request, destination, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            throw await ToReplicationExceptionAsync(response, destination, "PUT", sourceObject.Key, cancellationToken);
        }
    }

    public async Task ReplicateDeleteMarkerAsync(
        ReplicationDestination destination,
        string key,
        CancellationToken cancellationToken)
    {
        var uri = BuildObjectUri(destination, key);
        using var request = new HttpRequestMessage(HttpMethod.Delete, uri);
        request.Headers.TryAddWithoutValidation(ReplicationStatusHeader, ObjectReplicationStatuses.Replica);
        SignIfConfigured(request, destination);

        using var response = await SendAsync(request, destination, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return;
        }

        if (!response.IsSuccessStatusCode)
        {
            throw await ToReplicationExceptionAsync(response, destination, "DELETE", key, cancellationToken);
        }
    }

    private async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        ReplicationDestination destination,
        CancellationToken cancellationToken)
    {
        try
        {
            return await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new MeansException(
                MeansErrorCodes.SlowDown,
                $"Remote replication request to '{destination.Endpoint}' timed out.",
                504);
        }
        catch (HttpRequestException ex)
        {
            throw new MeansException(
                MeansErrorCodes.SlowDown,
                $"Remote replication request to '{destination.Endpoint}' failed: {ex.Message}",
                503);
        }
    }

    private static void SignIfConfigured(HttpRequestMessage request, ReplicationDestination destination)
    {
        if (string.IsNullOrWhiteSpace(destination.AccessKey) || string.IsNullOrWhiteSpace(destination.SecretKey))
        {
            return;
        }

        var region = string.IsNullOrWhiteSpace(destination.Region) ? "us-east-1" : destination.Region.Trim();
        SigV4RequestSigner.Sign(
            request,
            new SigV4SigningCredentials(destination.AccessKey.Trim(), destination.SecretKey),
            region: region,
            service: "s3",
            payloadHash: "UNSIGNED-PAYLOAD");
    }

    private static Uri BuildObjectUri(ReplicationDestination destination, string key)
    {
        if (string.IsNullOrWhiteSpace(destination.Endpoint))
        {
            throw new MeansException(MeansErrorCodes.InvalidArgument, "Remote replication endpoint is required.", 400);
        }

        var destBucket = destination.ResolveBucketName();
        if (string.IsNullOrWhiteSpace(destBucket))
        {
            throw new MeansException(MeansErrorCodes.InvalidArgument, "Remote replication destination bucket is required.", 400);
        }

        var baseUri = destination.Endpoint.Trim().TrimEnd('/') + "/";
        var escapedKey = string.Join('/', key.Split('/').Select(Uri.EscapeDataString));
        var relativePath = Uri.EscapeDataString(destBucket) + "/" + escapedKey;
        return new Uri(new Uri(baseUri, UriKind.Absolute), relativePath);
    }

    private static async Task<MeansException> ToReplicationExceptionAsync(
        HttpResponseMessage response,
        ReplicationDestination destination,
        string method,
        string key,
        CancellationToken cancellationToken)
    {
        var body = string.Empty;
        try
        {
            var content = await response.Content.ReadAsStringAsync(cancellationToken);
            body = content.Length <= 512 ? content : content[..512];
        }
        catch
        {
        }

        var statusCode = (int)response.StatusCode;
        var message = string.IsNullOrWhiteSpace(body)
            ? $"Remote replication {method} '{key}' to '{destination.Endpoint}' failed with HTTP {statusCode}."
            : $"Remote replication {method} '{key}' to '{destination.Endpoint}' failed with HTTP {statusCode}: {body}";
        return new MeansException(MeansErrorCodes.SlowDown, message, statusCode);
    }

    private static HttpClient CreateDefaultClient()
    {
        var handler = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.None,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            PooledConnectionIdleTimeout = TimeSpan.FromMinutes(2),
            MaxConnectionsPerServer = 64
        };
        return new HttpClient(handler, disposeHandler: true)
        {
            Timeout = TimeSpan.FromSeconds(120)
        };
    }
}
