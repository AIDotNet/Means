using System.Collections.Concurrent;
using System.Net;
using Means.Configuration;
using Microsoft.Extensions.Options;

namespace Means.Services;

/// <summary>
/// Provides pooled HTTP/2 clients for cluster peer RPC calls.
/// Tests can replace this service to route inter-node traffic through in-memory TestServers.
/// </summary>
public interface IClusterHttpClientFactory
{
    HttpClient GetClient(string nodeEndpoint);
}

public sealed class DefaultClusterHttpClientFactory : IClusterHttpClientFactory, IDisposable
{
    private readonly HttpClient _sharedClient;

    public DefaultClusterHttpClientFactory(IOptions<ClusterOptions> options)
    {
        var value = options.Value;
        var handler = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.None,
            EnableMultipleHttp2Connections = true,
            MaxConnectionsPerServer = Math.Clamp(value.ShardRpcMaxConnectionsPerNode, 1, 1024),
            PooledConnectionLifetime = TimeSpan.FromSeconds(Math.Clamp(value.ShardRpcPooledConnectionLifetimeSeconds, 30, 86_400)),
            PooledConnectionIdleTimeout = TimeSpan.FromMinutes(2)
        };
        _sharedClient = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(Math.Clamp(value.ShardRpcRequestTimeoutSeconds, 5, 86_400))
        };
    }

    public HttpClient GetClient(string nodeEndpoint) => _sharedClient;

    public void Dispose()
    {
        _sharedClient.Dispose();
    }
}
