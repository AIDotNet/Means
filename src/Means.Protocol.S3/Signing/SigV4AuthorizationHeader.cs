namespace Means.Protocol.S3;

internal static class SigV4AuthorizationHeader
{
    private const string Scheme = "AWS4-HMAC-SHA256 ";

    public static bool TryParse(string value, out Dictionary<string, string> fields)
    {
        fields = new Dictionary<string, string>(StringComparer.Ordinal);
        if (!value.StartsWith(Scheme, StringComparison.Ordinal))
        {
            return false;
        }

        foreach (var part in value[Scheme.Length..].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var parts = part.Split('=', 2);
            if (parts.Length != 2 || !fields.TryAdd(parts[0], parts[1]))
            {
                return false;
            }
        }

        return true;
    }
}
