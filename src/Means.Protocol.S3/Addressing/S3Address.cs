using System.Runtime.CompilerServices;

namespace Means.Protocol.S3;

/// <summary>
/// Service-root S3 address (<c>/</c> or alias root).
/// </summary>
public readonly record struct S3ServiceAddress;

/// <summary>
/// Bucket-level S3 address (path-style or virtual-hosted-style).
/// </summary>
public readonly record struct S3BucketAddress(string BucketName, bool IsVirtualHostedStyle);

/// <summary>
/// Object-level S3 address (path-style or virtual-hosted-style).
/// </summary>
public readonly record struct S3ObjectAddress(string BucketName, string ObjectKey, bool IsVirtualHostedStyle);

/// <summary>
/// Non-boxing C# 15 union representing a normalized S3 request address.
/// Eliminates the impossible <c>(BucketName: null, ObjectKey: non-null)</c> state and enables
/// zero-allocation exhaustive pattern matching across routing, authorization, and logging.
/// </summary>
[Union]
public readonly struct S3Address : IUnion
{
    private readonly byte _tag;
    private readonly string? _bucketName;
    private readonly string? _objectKey;
    private readonly bool _isVirtualHostedStyle;

    public S3Address(S3ServiceAddress value)
    {
        _ = value;
        _tag = 1;
        _bucketName = null;
        _objectKey = null;
        _isVirtualHostedStyle = false;
    }

    public S3Address(S3BucketAddress value)
    {
        _tag = 2;
        _bucketName = value.BucketName;
        _objectKey = null;
        _isVirtualHostedStyle = value.IsVirtualHostedStyle;
    }

    public S3Address(S3ObjectAddress value)
    {
        _tag = 3;
        _bucketName = value.BucketName;
        _objectKey = value.ObjectKey;
        _isVirtualHostedStyle = value.IsVirtualHostedStyle;
    }

    public object? Value => _tag switch
    {
        1 => new S3ServiceAddress(),
        2 => new S3BucketAddress(_bucketName!, _isVirtualHostedStyle),
        3 => new S3ObjectAddress(_bucketName!, _objectKey!, _isVirtualHostedStyle),
        _ => null
    };

    public bool HasValue => _tag != 0;

    public bool TryGetValue(out S3ServiceAddress value)
    {
        value = default;
        return _tag == 1;
    }

    public bool TryGetValue(out S3BucketAddress value)
    {
        value = _tag == 2 ? new S3BucketAddress(_bucketName!, _isVirtualHostedStyle) : default;
        return _tag == 2;
    }

    public bool TryGetValue(out S3ObjectAddress value)
    {
        value = _tag == 3 ? new S3ObjectAddress(_bucketName!, _objectKey!, _isVirtualHostedStyle) : default;
        return _tag == 3;
    }

    public string? BucketName => _tag is 2 or 3 ? _bucketName : null;

    public string? ObjectKey => _tag == 3 ? _objectKey : null;

    public bool IsVirtualHostedStyle => _tag is 2 or 3 && _isVirtualHostedStyle;
}
