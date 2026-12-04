using System.Security.Cryptography;
using Means.Core;
using Microsoft.AspNetCore.Http;
using Microsoft.Net.Http.Headers;

namespace Means.Protocol.S3;

internal readonly record struct NoUploadChecksum;

internal readonly record struct HeaderUploadChecksum(S3ChecksumCalculator Calculator, string ExpectedValue);

internal readonly record struct TrailerUploadChecksum(S3ChecksumCalculator Calculator, string TrailerName);

internal union UploadChecksumPlan(NoUploadChecksum, HeaderUploadChecksum, TrailerUploadChecksum)
{
    public S3ChecksumCalculator? Calculator => this switch
    {
        NoUploadChecksum => null,
        HeaderUploadChecksum header => header.Calculator,
        TrailerUploadChecksum trailer => trailer.Calculator,
        null => null
    };
}

/// <summary>
/// The payload stream for <c>PutObject</c> and <c>UploadPart</c>: it strips <c>aws-chunked</c>
/// framing when present and verifies the integrity values the client attached to the upload.
/// </summary>
public sealed class S3UploadBodyStream : Stream
{
    private readonly Stream _inner;
    private readonly AwsChunkedStream? _chunked;
    private readonly UploadChecksumPlan _checksumPlan;
    private readonly Md5Verifier? _md5Verifier;
    private bool _validated;

    private S3UploadBodyStream(
        Stream inner,
        AwsChunkedStream? chunked,
        UploadChecksumPlan checksumPlan,
        Md5Verifier? md5Verifier)
    {
        _inner = inner;
        _chunked = chunked;
        _checksumPlan = checksumPlan;
        _md5Verifier = md5Verifier;
    }

    /// <summary>The checksum header to echo on the response, available once the body is consumed.</summary>
    public string? ChecksumHeaderName => _checksumPlan.Calculator?.HeaderName;

    /// <summary>The computed base64 checksum, available once the body is consumed.</summary>
    public string? ChecksumValue => _validated ? _checksumPlan.Calculator?.ToBase64() : null;

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

    /// <summary>
    /// Builds the payload stream for an upload request, wiring up chunk decoding and whichever
    /// integrity values the client negotiated.
    /// </summary>
    public static S3UploadBodyStream Create(HttpRequest request)
    {
        var chunked = AwsChunkedStream.IsChunkedUpload(request)
            ? new AwsChunkedStream(request.Body, AwsChunkedStream.GetDecodedContentLength(request))
            : null;

        var checksumPlan = ResolveChecksum(request);
        var expectedMd5 = ParseContentMd5(request);
        var md5Verifier = expectedMd5 is null ? null : new Md5Verifier(expectedMd5);
        return new S3UploadBodyStream(
            chunked ?? request.Body,
            chunked,
            checksumPlan,
            md5Verifier);
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        var read = await _inner.ReadAsync(buffer, cancellationToken);
        if (read > 0)
        {
            var span = buffer.Span[..read];
            _checksumPlan.Calculator?.Append(span);
            _md5Verifier?.Append(span);
            return read;
        }

        Validate();
        return 0;
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        return ReadAsync(new Memory<byte>(buffer, offset, count), CancellationToken.None).AsTask().GetAwaiter().GetResult();
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
    {
        return ReadAsync(new Memory<byte>(buffer, offset, count), cancellationToken).AsTask();
    }

    public override void Flush()
    {
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    /// <summary>Echoes the negotiated checksum so SDK-side upload verification can complete.</summary>
    public void ApplyChecksumHeaders(HttpResponse response)
    {
        if (ChecksumValue is { } value && ChecksumHeaderName is { } header)
        {
            response.Headers[header] = value;
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _checksumPlan.Calculator?.Dispose();
            _md5Verifier?.Dispose();
            _chunked?.Dispose();
        }

        base.Dispose(disposing);
    }

    private void Validate()
    {
        if (_validated)
        {
            return;
        }

        _validated = true;

        if (_md5Verifier is not null && !_md5Verifier.Matches())
        {
            throw new MeansException(
                MeansErrorCodes.BadDigest,
                "The Content-MD5 header does not match the uploaded payload.",
                400);
        }

        var verification = _checksumPlan switch
        {
            NoUploadChecksum => ((S3ChecksumCalculator Calculator, string Expected)?)null,
            HeaderUploadChecksum header => (header.Calculator, header.ExpectedValue),
            TrailerUploadChecksum trailer => _chunked?[trailer.TrailerName] is { } trailerValue
                ? (trailer.Calculator, trailerValue)
                : null,
            null => null
        };

        if (verification is not { } target)
        {
            return;
        }

        if (!string.Equals(target.Expected, target.Calculator.ToBase64(), StringComparison.Ordinal))
        {
            throw new MeansException(
                MeansErrorCodes.XAmzContentChecksumMismatch,
                $"The {S3Checksums.Name(target.Calculator.Algorithm)} checksum sent with the request does not match the uploaded payload.",
                400);
        }
    }

    /// <summary>
    /// Determines which checksum to compute, and the expected value when the client already sent it
    /// as a header. Algorithms Means does not recognise are ignored rather than rejected so that a
    /// newer client still uploads successfully, just without server-side verification.
    /// </summary>
    private static UploadChecksumPlan ResolveChecksum(HttpRequest request)
    {
        foreach (var header in request.Headers)
        {
            if (header.Key.StartsWith("x-amz-checksum-", StringComparison.OrdinalIgnoreCase)
                && S3Checksums.TryParse(header.Key, out var headerAlgorithm))
            {
                var value = header.Value.ToString();
                if (!string.IsNullOrWhiteSpace(value))
                {
                    return new HeaderUploadChecksum(S3Checksums.CreateCalculator(headerAlgorithm), value.Trim());
                }
            }
        }

        if (S3Checksums.TryParseTrailerList(request.Headers[S3Checksums.TrailerHeader].ToString(), out var trailerName, out var trailerAlgorithm))
        {
            return new TrailerUploadChecksum(S3Checksums.CreateCalculator(trailerAlgorithm), trailerName);
        }

        if (S3Checksums.TryParse(request.Headers[S3Checksums.SdkAlgorithmHeader].ToString(), out var sdkAlgorithm))
        {
            return new TrailerUploadChecksum(S3Checksums.CreateCalculator(sdkAlgorithm), S3Checksums.HeaderName(sdkAlgorithm));
        }

        return new NoUploadChecksum();
    }

    private static byte[]? ParseContentMd5(HttpRequest request)
    {
        var value = request.Headers[HeaderNames.ContentMD5].ToString();
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        Span<byte> digest = stackalloc byte[16];
        return Convert.TryFromBase64String(value.Trim(), digest, out var written) && written == digest.Length
            ? digest.ToArray()
            : throw new MeansException(
                MeansErrorCodes.InvalidDigest,
                "The Content-MD5 header is not a base64-encoded 128-bit digest.",
                400);
    }

    private sealed class Md5Verifier(byte[] expected) : IDisposable
    {
        private readonly IncrementalHash _hash = IncrementalHash.CreateHash(HashAlgorithmName.MD5);

        public void Append(ReadOnlySpan<byte> data) => _hash.AppendData(data);

        public bool Matches() => CryptographicOperations.FixedTimeEquals(_hash.GetCurrentHash(), expected);

        public void Dispose() => _hash.Dispose();
    }
}
