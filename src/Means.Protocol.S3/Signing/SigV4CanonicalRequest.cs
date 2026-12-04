using System.Text;
using Microsoft.AspNetCore.Http;

namespace Means.Protocol.S3;

internal static class SigV4CanonicalRequest
{
    public static string Build(
        string method,
        string path,
        IQueryCollection query,
        IReadOnlyDictionary<string, string> headers,
        string signedHeaders,
        string payloadHash,
        bool includeSignature)
    {
        var signedHeaderNames = ParseAndSortSignedHeaders(signedHeaders);
        var sb = new StringBuilder(256);
        AppendUpperAscii(sb, method);
        sb.Append('\n');
        sb.Append(CanonicalUri(path)).Append('\n');
        AppendCanonicalQueryString(sb, query, includeSignature);
        sb.Append('\n');
        foreach (var header in signedHeaderNames)
        {
            headers.TryGetValue(header, out var value);
            sb.Append(header).Append(':');
            AppendNormalizedHeaderValue(sb, value ?? string.Empty);
            sb.Append('\n');
        }

        sb.Append('\n');
        for (var i = 0; i < signedHeaderNames.Length; i++)
        {
            if (i > 0)
            {
                sb.Append(';');
            }

            sb.Append(signedHeaderNames[i]);
        }

        sb.Append('\n').Append(payloadHash);
        return sb.ToString();
    }

    /// <summary>
    /// Fast path for request verification: extracts only the signed headers directly from
    /// <see cref="HttpRequest"/> without allocating a full header lookup dictionary.
    /// </summary>
    public static string Build(
        HttpRequest request,
        string signedHeaders,
        string payloadHash,
        bool includeSignature)
    {
        var signedHeaderNames = ParseAndSortSignedHeaders(signedHeaders);
        var sb = new StringBuilder(256);
        AppendUpperAscii(sb, request.Method);
        sb.Append('\n');
        sb.Append(CanonicalUri(request.Path.Value ?? "/")).Append('\n');
        AppendCanonicalQueryString(sb, request.Query, includeSignature);
        sb.Append('\n');

        var requestHeaders = request.Headers;
        foreach (var header in signedHeaderNames)
        {
            sb.Append(header).Append(':');
            if (header == "host")
            {
                var host = request.Host.Value;
                if (!string.IsNullOrEmpty(host))
                {
                    AppendNormalizedLowerAscii(sb, host);
                }
            }
            else if (requestHeaders.TryGetValue(header, out var values) && values.Count > 0)
            {
                if (values.Count == 1)
                {
                    var single = values[0];
                    if (!string.IsNullOrEmpty(single))
                    {
                        AppendNormalizedHeaderValue(sb, single);
                    }
                }
                else
                {
                    var first = true;
                    foreach (var raw in values)
                    {
                        if (string.IsNullOrWhiteSpace(raw))
                        {
                            continue;
                        }

                        if (!first)
                        {
                            sb.Append(',');
                        }

                        AppendNormalizedHeaderValue(sb, raw);
                        first = false;
                    }
                }
            }

            sb.Append('\n');
        }

        sb.Append('\n');
        for (var i = 0; i < signedHeaderNames.Length; i++)
        {
            if (i > 0)
            {
                sb.Append(';');
            }

            sb.Append(signedHeaderNames[i]);
        }

        sb.Append('\n').Append(payloadHash);
        return sb.ToString();
    }

    public static string CanonicalUri(string path)
    {
        if (string.IsNullOrEmpty(path))
        {
            return "/";
        }

        if (IsAlreadyCanonicalUri(path))
        {
            return path;
        }

        // SigV4 canonicalization escapes every path segment but preserves path separators.
        return string.Join('/', path.Split('/').Select(Escape));
    }

    public static Dictionary<string, string> BuildHeaderLookup(HttpRequest request)
    {
        var headers = request.Headers.ToDictionary(
            header => header.Key.ToLowerInvariant(),
            header => string.Join(",", header.Value.Select(value => value?.Trim()).Where(value => !string.IsNullOrEmpty(value))),
            StringComparer.Ordinal);
        headers["host"] = (request.Host.Value ?? "").ToLowerInvariant();
        return headers;
    }

    private static string[] ParseAndSortSignedHeaders(string signedHeaders)
    {
        var parts = signedHeaders.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var sorted = true;
        for (var i = 0; i < parts.Length; i++)
        {
            var current = parts[i];
            if (HasUpperAscii(current))
            {
                current = current.ToLowerInvariant();
                parts[i] = current;
            }

            if (i > 0 && string.CompareOrdinal(parts[i - 1], current) > 0)
            {
                sorted = false;
            }
        }

        if (!sorted)
        {
            Array.Sort(parts, StringComparer.Ordinal);
        }

        return parts;
    }

    private static bool HasUpperAscii(string value)
    {
        foreach (var ch in value)
        {
            if (ch is >= 'A' and <= 'Z')
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsAlreadyCanonicalUri(string path)
    {
        foreach (var ch in path)
        {
            if ((ch >= 'A' && ch <= 'Z')
                || (ch >= 'a' && ch <= 'z')
                || (ch >= '0' && ch <= '9')
                || ch == '/'
                || ch == '-'
                || ch == '_'
                || ch == '.'
                || ch == '~')
            {
                continue;
            }

            return false;
        }

        return true;
    }

    private static void AppendCanonicalQueryString(StringBuilder sb, IQueryCollection query, bool includeSignature)
    {
        if (query.Count == 0)
        {
            return;
        }

        List<(string Key, string Value)> pairs = [with(capacity: query.Count)];
        foreach (var item in query)
        {
            if (!includeSignature && item.Key.Equals("X-Amz-Signature", StringComparison.Ordinal))
            {
                continue;
            }

            var escapedKey = Escape(item.Key);
            foreach (var value in item.Value)
            {
                pairs.Add((escapedKey, Escape(value ?? string.Empty)));
            }
        }

        if (pairs.Count == 0)
        {
            return;
        }

        if (pairs.Count > 1)
        {
            pairs.Sort(static (a, b) =>
            {
                var keyCmp = string.CompareOrdinal(a.Key, b.Key);
                return keyCmp != 0 ? keyCmp : string.CompareOrdinal(a.Value, b.Value);
            });
        }

        for (var i = 0; i < pairs.Count; i++)
        {
            if (i > 0)
            {
                sb.Append('&');
            }

            sb.Append(pairs[i].Key).Append('=').Append(pairs[i].Value);
        }
    }

    private static void AppendUpperAscii(StringBuilder sb, string value)
    {
        var needsUpper = false;
        foreach (var ch in value)
        {
            if (ch is >= 'a' and <= 'z')
            {
                needsUpper = true;
                break;
            }
        }

        sb.Append(needsUpper ? value.ToUpperInvariant() : value);
    }

    private static void AppendNormalizedLowerAscii(StringBuilder sb, string value)
    {
        var trimmed = value.AsSpan().Trim();
        var prevSpace = false;
        foreach (var ch in trimmed)
        {
            if (char.IsWhiteSpace(ch))
            {
                if (!prevSpace)
                {
                    sb.Append(' ');
                    prevSpace = true;
                }
            }
            else
            {
                sb.Append(ch is >= 'A' and <= 'Z' ? (char)(ch + 32) : ch);
                prevSpace = false;
            }
        }
    }

    private static void AppendNormalizedHeaderValue(StringBuilder sb, string value)
    {
        var trimmed = value.AsSpan().Trim();
        if (trimmed.IsEmpty)
        {
            return;
        }

        var needsCollapse = false;
        var prevSpace = false;
        foreach (var ch in trimmed)
        {
            if (char.IsWhiteSpace(ch))
            {
                if (ch != ' ' || prevSpace)
                {
                    needsCollapse = true;
                    break;
                }

                prevSpace = true;
            }
            else
            {
                prevSpace = false;
            }
        }

        if (!needsCollapse)
        {
            sb.Append(trimmed);
            return;
        }

        prevSpace = false;
        foreach (var ch in trimmed)
        {
            if (char.IsWhiteSpace(ch))
            {
                if (!prevSpace)
                {
                    sb.Append(' ');
                    prevSpace = true;
                }
            }
            else
            {
                sb.Append(ch);
                prevSpace = false;
            }
        }
    }

    public static string Escape(string value)
    {
        if (value.Length == 0 || IsAlreadyUnreserved(value))
        {
            return value;
        }

        return Uri.EscapeDataString(value).Replace("%7E", "~", StringComparison.Ordinal);
    }

    private static bool IsAlreadyUnreserved(string value)
    {
        foreach (var ch in value)
        {
            if ((ch >= 'A' && ch <= 'Z')
                || (ch >= 'a' && ch <= 'z')
                || (ch >= '0' && ch <= '9')
                || ch == '-'
                || ch == '_'
                || ch == '.'
                || ch == '~')
            {
                continue;
            }

            return false;
        }

        return true;
    }
}
