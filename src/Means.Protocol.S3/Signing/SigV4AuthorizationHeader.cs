using System.Runtime.CompilerServices;

namespace Means.Protocol.S3;

internal readonly record struct ParsedSigV4Header(string Credential, string SignedHeaders, string Signature);

internal readonly record struct UnsupportedAuthScheme;

internal readonly record struct MalformedAuthHeader;

[Union]
internal readonly struct SigV4AuthHeaderParseResult : IUnion
{
    private readonly byte _tag;
    private readonly string? _credential;
    private readonly string? _signedHeaders;
    private readonly string? _signature;

    public SigV4AuthHeaderParseResult(ParsedSigV4Header value)
    {
        _tag = 1;
        _credential = value.Credential;
        _signedHeaders = value.SignedHeaders;
        _signature = value.Signature;
    }

    public SigV4AuthHeaderParseResult(UnsupportedAuthScheme value)
    {
        _ = value;
        _tag = 2;
        _credential = null;
        _signedHeaders = null;
        _signature = null;
    }

    public SigV4AuthHeaderParseResult(MalformedAuthHeader value)
    {
        _ = value;
        _tag = 3;
        _credential = null;
        _signedHeaders = null;
        _signature = null;
    }

    public object? Value => _tag switch
    {
        1 => new ParsedSigV4Header(_credential!, _signedHeaders!, _signature!),
        2 => new UnsupportedAuthScheme(),
        3 => new MalformedAuthHeader(),
        _ => null
    };

    public bool HasValue => _tag != 0;

    public bool TryGetValue(out ParsedSigV4Header value)
    {
        value = _tag == 1 ? new ParsedSigV4Header(_credential!, _signedHeaders!, _signature!) : default;
        return _tag == 1;
    }

    public bool TryGetValue(out UnsupportedAuthScheme value)
    {
        value = default;
        return _tag == 2;
    }

    public bool TryGetValue(out MalformedAuthHeader value)
    {
        value = default;
        return _tag == 3;
    }
}

internal static class SigV4AuthorizationHeader
{
    private const string Scheme = "AWS4-HMAC-SHA256 ";

    public static SigV4AuthHeaderParseResult Parse(string value)
    {
        if (!value.StartsWith(Scheme, StringComparison.Ordinal))
        {
            return new UnsupportedAuthScheme();
        }

        string? credential = null;
        string? signedHeaders = null;
        string? signature = null;

        foreach (var part in value[Scheme.Length..].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var eq = part.IndexOf('=');
            if (eq <= 0)
            {
                return new UnsupportedAuthScheme();
            }

            var key = part[..eq];
            var fieldValue = part[(eq + 1)..];
            switch (key)
            {
                case "Credential":
                    if (credential is not null)
                    {
                        return new UnsupportedAuthScheme();
                    }

                    credential = fieldValue;
                    break;
                case "SignedHeaders":
                    if (signedHeaders is not null)
                    {
                        return new UnsupportedAuthScheme();
                    }

                    signedHeaders = fieldValue;
                    break;
                case "Signature":
                    if (signature is not null)
                    {
                        return new UnsupportedAuthScheme();
                    }

                    signature = fieldValue;
                    break;
            }
        }

        if (credential is null || signedHeaders is null || signature is null)
        {
            return new MalformedAuthHeader();
        }

        return new ParsedSigV4Header(credential, signedHeaders, signature);
    }
}
