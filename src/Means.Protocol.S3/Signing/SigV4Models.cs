using System.Runtime.CompilerServices;

namespace Means.Protocol.S3;

/// <summary>
/// Request carried no SigV4 header or presigned query credentials.
/// </summary>
public readonly record struct SigV4Anonymous;

/// <summary>
/// Request passed SigV4 signature and credential verification for <see cref="AccessKey"/>.
/// </summary>
public readonly record struct SigV4Authenticated(string AccessKey);

/// <summary>
/// Request attempted SigV4 authentication and failed with an S3-compatible error code and message.
/// </summary>
public readonly record struct SigV4AuthFailure(string ErrorCode, string ErrorMessage);

/// <summary>
/// Non-boxing C# 15 union representing the outcome of SigV4 header or presigned-URL verification.
/// Eliminates mutually exclusive boolean/nullable fields and enforces exhaustive handling.
/// </summary>
[Union]
public readonly struct SigV4AuthResult : IUnion
{
    private readonly byte _tag;
    private readonly string? _first;
    private readonly string? _second;

    public SigV4AuthResult(SigV4Anonymous value)
    {
        _ = value;
        _tag = 1;
        _first = null;
        _second = null;
    }

    public SigV4AuthResult(SigV4Authenticated value)
    {
        _tag = 2;
        _first = value.AccessKey;
        _second = null;
    }

    public SigV4AuthResult(SigV4AuthFailure value)
    {
        _tag = 3;
        _first = value.ErrorCode;
        _second = value.ErrorMessage;
    }

    public object? Value => _tag switch
    {
        1 => new SigV4Anonymous(),
        2 => new SigV4Authenticated(_first!),
        3 => new SigV4AuthFailure(_first!, _second!),
        _ => null
    };

    public bool HasValue => _tag != 0;

    public bool TryGetValue(out SigV4Anonymous value)
    {
        value = default;
        return _tag == 1;
    }

    public bool TryGetValue(out SigV4Authenticated value)
    {
        value = _tag == 2 ? new SigV4Authenticated(_first!) : default;
        return _tag == 2;
    }

    public bool TryGetValue(out SigV4AuthFailure value)
    {
        value = _tag == 3 ? new SigV4AuthFailure(_first!, _second!) : default;
        return _tag == 3;
    }
}

/// <summary>
/// Access key material used by server tests and SDK helpers when creating signed requests.
/// </summary>
public sealed record SigV4SigningCredentials(string AccessKey, string SecretKey, string? SessionToken = null);

/// <summary>
/// Parsed AWS credential scope: access key, date, region, service, and terminal aws4_request marker.
/// Means v1 accepts the standard S3 SigV4 scope shape while keeping region single-site by convention.
/// </summary>
internal sealed record SigV4CredentialScope(string AccessKey, string Date, string Region, string Service)
{
    public static SigV4CredentialScope? Parse(string value)
    {
        var parts = value.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 5 || parts[4] != "aws4_request")
        {
            return null;
        }

        return new SigV4CredentialScope(parts[0], parts[1], parts[2], parts[3]);
    }
}
