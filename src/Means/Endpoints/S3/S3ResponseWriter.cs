using System.Collections.ObjectModel;
using System.Globalization;
using System.IO.Compression;
using Means.Core;
using Means.Protocol.S3;

namespace Means.Endpoints.S3;

/// <summary>
/// Centralizes S3 response rendering: XML envelopes, error payloads, object headers, Range streaming, and compression.
/// Endpoint handlers call this type instead of directly shaping wire-level responses.
/// </summary>
internal static class S3ResponseWriter
{
    public static void StartTraceHeaders(HttpContext context, string requestId)
    {
        context.Response.Headers["x-amz-request-id"] = requestId;
        context.Response.Headers["x-amz-id-2"] = S3RequestIds.New() + S3RequestIds.New();
    }

    public static void WriteEncryptionHeaders(HttpContext context, string? serverSideEncryption, string? kmsKeyId)
    {
        if (string.IsNullOrWhiteSpace(serverSideEncryption))
        {
            return;
        }

        context.Response.Headers["x-amz-server-side-encryption"] = serverSideEncryption;
        if (string.Equals(serverSideEncryption, IServerSideEncryptionProvider.AwsKms, StringComparison.Ordinal)
            && !string.IsNullOrWhiteSpace(kmsKeyId))
        {
            context.Response.Headers["x-amz-server-side-encryption-aws-kms-key-id"] = kmsKeyId;
        }
    }

    public static async Task WriteXmlAsync(HttpContext context, int statusCode, string xml, CancellationToken cancellationToken)
    {
        context.Response.StatusCode = statusCode;
        context.Response.ContentType = "application/xml";
        await context.Response.WriteAsync(xml, cancellationToken);
    }

    public static async Task WriteErrorAsync(
        HttpContext context,
        int statusCode,
        string code,
        string message,
        string requestId,
        IReadOnlyDictionary<string, string>? responseHeaders,
        CancellationToken cancellationToken)
    {
        if (context.Response.HasStarted)
        {
            return;
        }

        context.Response.Clear();
        context.Response.StatusCode = statusCode;
        context.Response.ContentType = "application/xml";
        context.Response.Headers["x-amz-request-id"] = requestId;
        context.Response.Headers["x-amz-id-2"] = S3RequestIds.New() + S3RequestIds.New();
        foreach (var header in responseHeaders ?? ReadOnlyDictionary<string, string>.Empty)
        {
            context.Response.Headers[header.Key] = header.Value;
        }

        if (!HttpMethods.IsHead(context.Request.Method))
        {
            await context.Response.WriteAsync(S3Xml.Error(code, message, context.Request.Path, requestId), cancellationToken);
        }
    }

    public static async Task WriteObjectAsync(
        HttpContext context,
        IObjectStore store,
        string bucketName,
        string key,
        BucketSettings bucketSettings,
        bool headOnly,
        CancellationToken cancellationToken)
    {
        await WriteObjectAsync(context, store, bucketName, key, versionId: null, bucketSettings, headOnly, cancellationToken);
    }

    public static async Task WriteObjectAsync(
        HttpContext context,
        IObjectStore store,
        string bucketName,
        string key,
        string? versionId,
        BucketSettings bucketSettings,
        bool headOnly,
        CancellationToken cancellationToken,
        IObjectLockStore? objectLockStore = null)
    {
        if (headOnly)
        {
            var headInfo = await store.HeadObjectAsync(bucketName, key, versionId, cancellationToken);
            WriteObjectHeaders(context, headInfo, bucketSettings);
            await WriteObjectLockHeadersAsync(context, objectLockStore, bucketName, key, headInfo.VersionId, cancellationToken);
            if (!string.IsNullOrWhiteSpace(headInfo.VersionId))
            {
                context.Response.Headers["x-amz-version-id"] = headInfo.VersionId;
            }

            if (TryWriteConditionalResponse(context, headInfo, headOnly: true))
            {
                return;
            }

            if (context.Request.Headers.Range.Count > 0)
            {
                var headRange = context.Request.Headers.Range.ToString();
                if (!string.IsNullOrWhiteSpace(headRange))
                {
                    await WriteRangeAsync(context, Stream.Null, contentPath: null, headInfo.ContentLength, headRange, headOnly: true, cancellationToken);
                    return;
                }
            }

            if (context.Request.Headers.AcceptEncoding.Count > 0)
            {
                var headEncoding = S3Compression.Negotiate(context.Request.Headers.AcceptEncoding.ToString(), headInfo.ContentType, headInfo.ContentLength, hasRangeHeader: false);
                if (headEncoding is not null)
                {
                    await WriteCompressedAsync(context, Stream.Null, headInfo.ETag, headEncoding, headOnly: true, cancellationToken);
                    return;
                }
            }

            context.Response.StatusCode = StatusCodes.Status200OK;
            context.Response.ContentLength = headInfo.ContentLength;
            return;
        }

        await using var data = await store.GetObjectAsync(bucketName, key, versionId, cancellationToken);
        var info = data.Info;
        WriteObjectHeaders(context, info, bucketSettings);
        await WriteObjectLockHeadersAsync(context, objectLockStore, bucketName, key, info.VersionId, cancellationToken);
        if (!string.IsNullOrWhiteSpace(info.VersionId))
        {
            context.Response.Headers["x-amz-version-id"] = info.VersionId;
        }

        if (TryWriteConditionalResponse(context, info, headOnly))
        {
            return;
        }

        if (context.Request.Headers.Range.Count > 0)
        {
            var rangeHeader = context.Request.Headers.Range.ToString();
            if (!string.IsNullOrWhiteSpace(rangeHeader))
            {
                await WriteRangeAsync(context, data.Content, data.ContentPath, info.ContentLength, rangeHeader, headOnly, cancellationToken);
                return;
            }
        }

        if (context.Request.Headers.AcceptEncoding.Count > 0)
        {
            var encoding = S3Compression.Negotiate(context.Request.Headers.AcceptEncoding.ToString(), info.ContentType, info.ContentLength, hasRangeHeader: false);
            if (encoding is not null)
            {
                await WriteCompressedAsync(context, data.Content, info.ETag, encoding, headOnly, cancellationToken);
                return;
            }
        }

        context.Response.StatusCode = StatusCodes.Status200OK;
        context.Response.ContentLength = info.ContentLength;
        if (!headOnly)
        {
            context[S3MetricKind.EgressBytes] = info.ContentLength;
            if (!string.IsNullOrWhiteSpace(data.ContentPath))
            {
                await context.Response.SendFileAsync(data.ContentPath, 0, info.ContentLength, cancellationToken);
                return;
            }

            if (data.Content is MemoryStream memoryStream && memoryStream.TryGetBuffer(out var bufferSegment))
            {
                var remaining = bufferSegment.Count - (int)memoryStream.Position;
                if (remaining > 0)
                {
                    await context.Response.Body.WriteAsync(
                        bufferSegment.AsMemory((int)memoryStream.Position, remaining),
                        cancellationToken);
                }

                return;
            }

            await data.Content.CopyToAsync(context.Response.Body, cancellationToken);
        }
    }

    private static async Task WriteCompressedAsync(HttpContext context, Stream input, string sourceEtag, string encoding, bool headOnly, CancellationToken cancellationToken)
    {
        context.Response.StatusCode = StatusCodes.Status200OK;
        context.Response.Headers.ContentEncoding = encoding;
        context.Response.Headers.Vary = "Accept-Encoding";
        context.Response.Headers.ETag = $"W/\"{sourceEtag}-{encoding}\"";
        if (!headOnly)
        {
            await CompressAsync(input, context.Response.Body, encoding, cancellationToken);
        }
    }

    private static async Task WriteRangeAsync(
        HttpContext context,
        Stream content,
        string? contentPath,
        long contentLength,
        string rangeHeader,
        bool headOnly,
        CancellationToken cancellationToken)
    {
        var range = S3RequestParser.ParseRange(rangeHeader, contentLength);
        if (range is not ByteRangeValid validRange)
        {
            throw new MeansException(
                MeansErrorCodes.InvalidRange,
                "Invalid range.",
                416,
                new Dictionary<string, string> { ["Content-Range"] = $"bytes */{contentLength}" });
        }

        var (start, end) = validRange;
        var length = end - start + 1;
        context.Response.StatusCode = StatusCodes.Status206PartialContent;
        context.Response.Headers.ContentRange = $"bytes {start}-{end}/{contentLength}";
        context.Response.ContentLength = length;
        if (headOnly)
        {
            return;
        }

        context[S3MetricKind.EgressBytes] = length;
        if (!string.IsNullOrWhiteSpace(contentPath))
        {
            await context.Response.SendFileAsync(contentPath, start, length, cancellationToken);
            return;
        }

        var buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(1024 * 64);
        try
        {
            if (start > 0)
            {
                if (content.CanSeek)
                {
                    content.Seek(start, SeekOrigin.Begin);
                }
                else
                {
                    var toSkip = start;
                    while (toSkip > 0)
                    {
                        var skipped = await content.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, toSkip)), cancellationToken);
                        if (skipped == 0)
                        {
                            return;
                        }

                        toSkip -= skipped;
                    }
                }
            }

            var remaining = length;
            while (remaining > 0)
            {
                var read = await content.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, remaining)), cancellationToken);
                if (read == 0)
                {
                    break;
                }

                await context.Response.Body.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                remaining -= read;
            }
        }
        finally
        {
            System.Buffers.ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static void WriteObjectHeaders(HttpContext context, ObjectInfo info, BucketSettings bucketSettings)
    {
        // S3 response-content-* query overrides are only allowed on authenticated/presigned requests.
        var allowOverrides = context.Request.Headers.Authorization.Count > 0
            || context.Request.Query.ContainsKey("X-Amz-Algorithm");
        var overrideContentType = allowOverrides ? GetResponseOverride(context, "response-content-type") : null;
        var overrideContentLanguage = allowOverrides ? GetResponseOverride(context, "response-content-language") : null;
        var overrideExpires = allowOverrides ? GetResponseOverride(context, "response-expires") : null;
        var overrideCacheControl = allowOverrides ? GetResponseOverride(context, "response-cache-control") : null;
        var overrideContentDisposition = allowOverrides ? GetResponseOverride(context, "response-content-disposition") : null;
        var overrideContentEncoding = allowOverrides ? GetResponseOverride(context, "response-content-encoding") : null;

        context.Response.ContentType = overrideContentType ?? info.ContentType;
        context.Response.Headers.ETag = S3Xml.QuoteEtag(info.ETag);
        context.Response.Headers.LastModified = info.LastModified.UtcDateTime.ToString("R", CultureInfo.InvariantCulture);
        context.Response.Headers.AcceptRanges = "bytes";

        if (!string.IsNullOrWhiteSpace(overrideCacheControl))
        {
            context.Response.Headers.CacheControl = overrideCacheControl;
        }
        else if (!string.IsNullOrWhiteSpace(info.CacheControl))
        {
            context.Response.Headers.CacheControl = info.CacheControl;
        }
        else if (bucketSettings["Cache-Control"] is { } defaultCacheControl)
        {
            context.Response.Headers.CacheControl = defaultCacheControl;
        }

        if (!string.IsNullOrWhiteSpace(overrideContentDisposition))
        {
            context.Response.Headers.ContentDisposition = overrideContentDisposition;
        }
        else if (!string.IsNullOrWhiteSpace(info.ContentDisposition))
        {
            context.Response.Headers.ContentDisposition = info.ContentDisposition;
        }
        else if (bucketSettings["Content-Disposition"] is { } defaultContentDisposition)
        {
            context.Response.Headers.ContentDisposition = defaultContentDisposition;
        }

        if (!string.IsNullOrWhiteSpace(overrideContentLanguage))
        {
            context.Response.Headers["Content-Language"] = overrideContentLanguage;
        }
        else if (bucketSettings["Content-Language"] is { } contentLanguage)
        {
            context.Response.Headers["Content-Language"] = contentLanguage;
        }

        if (!string.IsNullOrWhiteSpace(overrideExpires))
        {
            context.Response.Headers["Expires"] = overrideExpires;
        }
        else if (bucketSettings["Expires"] is { } expires)
        {
            context.Response.Headers["Expires"] = expires;
        }

        if (!string.IsNullOrWhiteSpace(overrideContentEncoding))
        {
            context.Response.Headers.ContentEncoding = overrideContentEncoding;
        }

        if (bucketSettings.DefaultMetadata.Count == 0)
        {
            foreach (var item in info.Metadata)
            {
                context.Response.Headers["x-amz-meta-" + item.Key] = item.Value;
            }
        }
        else if (info.Metadata.Count == 0)
        {
            foreach (var item in bucketSettings.DefaultMetadata)
            {
                context.Response.Headers["x-amz-meta-" + item.Key] = item.Value;
            }
        }
        else
        {
            Dictionary<string, string> metadata = [with(bucketSettings.DefaultMetadata, StringComparer.OrdinalIgnoreCase)];
            foreach (var item in info.Metadata)
            {
                metadata[item.Key] = item.Value;
            }

            foreach (var item in metadata)
            {
                context.Response.Headers["x-amz-meta-" + item.Key] = item.Value;
            }
        }

        WriteEncryptionHeaders(context, info.ServerSideEncryption, info.KmsKeyId);
        var storageClass = string.IsNullOrWhiteSpace(info.StorageClass) ? StorageClasses.Standard : info.StorageClass;
        context.Response.Headers["x-amz-storage-class"] = storageClass;
        if (!string.IsNullOrWhiteSpace(info.ReplicationStatus))
        {
            context.Response.Headers["x-amz-replication-status"] = info.ReplicationStatus;
        }
    }

    private static async Task WriteObjectLockHeadersAsync(
        HttpContext context,
        IObjectLockStore? objectLockStore,
        string bucketName,
        string key,
        string? versionId,
        CancellationToken cancellationToken)
    {
        if (objectLockStore is null || string.IsNullOrWhiteSpace(versionId))
        {
            return;
        }

        var lockConfig = await objectLockStore.GetObjectLockConfigurationAsync(bucketName, cancellationToken);
        if (lockConfig is null)
        {
            return;
        }

        var retention = await objectLockStore.GetObjectRetentionAsync(bucketName, key, versionId, cancellationToken);
        if (retention is not null)
        {
            context.Response.Headers["x-amz-object-lock-mode"] = retention.Mode;
            context.Response.Headers["x-amz-object-lock-retain-until-date"] =
                retention.RetainUntilDate.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);
        }

        var legalHold = await objectLockStore.GetObjectLegalHoldAsync(bucketName, key, versionId, cancellationToken);
        if (legalHold is not null)
        {
            context.Response.Headers["x-amz-object-lock-legal-hold"] = legalHold.Status;
        }
    }

    private static bool TryWriteConditionalResponse(HttpContext context, ObjectInfo info, bool headOnly)
    {
        if (context.Request.Headers.IfMatch.Count > 0)
        {
            var ifMatch = context.Request.Headers.IfMatch.ToString();
            if (!string.IsNullOrWhiteSpace(ifMatch) && !EtagConditionMatches(ifMatch, info.ETag))
            {
                throw new MeansException(MeansErrorCodes.PreconditionFailed, "At least one precondition failed.", StatusCodes.Status412PreconditionFailed);
            }
        }

        if (context.Request.Headers.IfNoneMatch.Count > 0)
        {
            var ifNoneMatch = context.Request.Headers.IfNoneMatch.ToString();
            if (!string.IsNullOrWhiteSpace(ifNoneMatch) && EtagConditionMatches(ifNoneMatch, info.ETag))
            {
                context.Response.StatusCode = StatusCodes.Status304NotModified;
                context.Response.ContentLength = 0;
                return true;
            }
        }

        return false;
    }

    private static bool EtagConditionMatches(string condition, string etag)
    {
        if (condition.Trim() == "*")
        {
            return true;
        }

        return condition.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Any(candidate => string.Equals(candidate.Trim().Trim('"'), etag.Trim('"'), StringComparison.OrdinalIgnoreCase));
    }


    private static string? GetResponseOverride(HttpContext context, string queryName)
    {
        var value = context.Request.Query[queryName].FirstOrDefault();
        return string.IsNullOrWhiteSpace(value) ? null : value;
    }

    private static async Task CompressAsync(Stream input, Stream output, string encoding, CancellationToken cancellationToken)
    {
        Stream compressor = encoding == "br"
            ? new BrotliStream(output, CompressionLevel.Fastest, leaveOpen: true)
            : new GZipStream(output, CompressionLevel.Fastest, leaveOpen: true);
        await using (compressor)
        {
            await input.CopyToAsync(compressor, cancellationToken);
        }
    }
}
