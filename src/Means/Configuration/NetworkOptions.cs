namespace Means.Configuration;

/// <summary>
/// Reverse-proxy trust configuration for client IP resolution.
/// Forwarded headers are only honored when at least one trusted proxy or network is configured, so a
/// direct client cannot spoof X-Forwarded-For to escape per-IP rate limiting and lockouts.
/// </summary>
public sealed class NetworkOptions
{
    /// <summary>
    /// Trust every X-Forwarded-* header regardless of source. Only enable this when a trusted edge proxy
    /// always overwrites the headers; otherwise clients can forge their source address.
    /// </summary>
    public bool TrustAllProxies { get; set; }

    /// <summary>Exact proxy IP addresses allowed to supply forwarded headers.</summary>
    public string[] TrustedProxies { get; set; } = [];

    /// <summary>CIDR ranges allowed to supply forwarded headers (for example <c>10.0.0.0/8</c>).</summary>
    public string[] TrustedNetworks { get; set; } = [];
}
