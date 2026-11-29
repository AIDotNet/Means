using System.Net;

namespace Means.Security;

/// <summary>
/// Resolves the effective client IP for rate limiting and lockouts.
/// Forwarded headers are only honored by the host when trusted proxies are configured, so this helper
/// normalizes whatever ASP.NET Core resolved: IPv4-mapped IPv6 addresses collapse to plain IPv4 and a
/// missing address uses a stable sentinel instead of creating a new partition per request.
/// </summary>
public static class ClientIpResolver
{
    public const string UnknownClient = "unknown";

    public static string Resolve(HttpContext context)
    {
        var address = context.Connection.RemoteIpAddress;
        if (address is null)
        {
            return UnknownClient;
        }

        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }

        return address.ToString();
    }
}
