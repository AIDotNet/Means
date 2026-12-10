using Means.Core;
using Means.Protocol.S3;
using Microsoft.Net.Http.Headers;

namespace Means.Endpoints.S3;

/// <summary>
/// Handles object-key operations.
/// This layer translates HTTP headers/body into storage commands and leaves streaming details to the response writer.
/// </summary>
internal static class S3ObjectEndpoint
{
    public static Task HandleAsync(
        HttpContext context,
        S3ObjectOp operation,
        IObjectStore store,
        IObjectLockStore objectLockStore,
        IStorageClassPolicy storageClassPolicy,
        IReplicationStore replicationStore,
        IConsoleStore consoleStore,
        S3RequestAuthorizer authorizer,
        CancellationToken cancellationToken)
    {
        return operation switch
        {
            ObjectRetentionOp op => HandleObjectRetentionAsync(context, op.BucketName, op.Key, objectLockStore, authorizer, cancellationToken),
            ObjectLegalHoldOp op => HandleObjectLegalHoldAsync(context, op.BucketName, op.Key, objectLockStore, authorizer, cancellationToken),
            ObjectTaggingOp op => HandleObjectTaggingAsync(context, op.BucketName, op.Key, store, authorizer, cancellationToken),
            ObjectAclOp op => HandleObjectAclAsync(context, op.BucketName, op.Key, store, authorizer, cancellationToken),
            UnsupportedObjectSubresourceOp op => HandleUnsupportedSubresourceAsync(context, op.Subresource, authorizer, cancellationToken),
            InitiateMultipartUploadOp op => InitiateMultipartUploadAsync(context, op.BucketName, op.Key, store, storageClassPolicy, authorizer, cancellationToken),
            UploadPartCopyOp op => UploadPartCopyAsync(context, op.BucketName, op.Key, store, authorizer, cancellationToken),
            UploadPartOp op => UploadPartAsync(context, op.BucketName, op.Key, store, authorizer, cancellationToken),
            CompleteMultipartUploadOp op => CompleteMultipartUploadAsync(context, op.BucketName, op.Key, store, authorizer, cancellationToken),
            ListPartsOp op => ListPartsAsync(context, op.BucketName, op.Key, store, authorizer, cancellationToken),
            AbortMultipartUploadOp op => AbortMultipartUploadAsync(context, op.BucketName, op.Key, store, authorizer, cancellationToken),
            CopyObjectOp op => CopyObjectAsync(context, op.BucketName, op.Key, store, storageClassPolicy, authorizer, cancellationToken),
            PutObjectOp op => HandlePutObjectAsync(context, op.BucketName, op.Key, store, storageClassPolicy, authorizer, cancellationToken),
            GetObjectOp op => HandleGetOrHeadObjectAsync(context, op.BucketName, op.Key, op.HeadOnly, store, objectLockStore, consoleStore, authorizer, cancellationToken),
            DeleteObjectOp op => HandleDeleteObjectAsync(context, op.BucketName, op.Key, store, replicationStore, authorizer, cancellationToken),
            UnsupportedObjectOp => throw new MeansException(MeansErrorCodes.InvalidRequest, "Unsupported object operation.", 400)
        };
    }

    private static async Task HandleUnsupportedSubresourceAsync(
        HttpContext context,
        string subresource,
        S3RequestAuthorizer authorizer,
        CancellationToken cancellationToken)
    {
        // Authenticate first so anonymous callers cannot probe which subresources exist.
        await authorizer.RequireAuthenticatedAsync(context, cancellationToken);
        throw new MeansException(
            MeansErrorCodes.NotImplemented,
            $"The object subresource '{subresource}' is not implemented.",
            501);
    }

    private static async Task HandlePutObjectAsync(
        HttpContext context,
        string bucketName,
        string key,
        IObjectStore store,
        IStorageClassPolicy storageClassPolicy,
        S3RequestAuthorizer authorizer,
        CancellationToken cancellationToken)
    {
        await authorizer.AuthorizeAsync(context, S3Actions.PutObject, bucketName, key, requireAuthenticated: false, cancellationToken);
        await EnforceWritePreconditionsAsync(context, bucketName, key, store, cancellationToken);
        await PutObjectAsync(context, bucketName, key, store, storageClassPolicy, authorizer, cancellationToken);
    }

    private static async Task HandleGetOrHeadObjectAsync(
        HttpContext context,
        string bucketName,
        string key,
        bool headOnly,
        IObjectStore store,
        IObjectLockStore objectLockStore,
        IConsoleStore consoleStore,
        S3RequestAuthorizer authorizer,
        CancellationToken cancellationToken)
    {
        await authorizer.AuthorizeAsync(context, S3Actions.GetObject, bucketName, key, requireAuthenticated: false, cancellationToken);
        var bucketSettings = await consoleStore.GetBucketSettingsAsync(bucketName, cancellationToken);
        await S3ResponseWriter.WriteObjectAsync(
            context,
            store,
            bucketName,
            key,
            context.Request.Query["versionId"].FirstOrDefault(),
            bucketSettings,
            headOnly,
            cancellationToken,
            objectLockStore);
    }

    private static async Task HandleDeleteObjectAsync(
        HttpContext context,
        string bucketName,
        string key,
        IObjectStore store,
        IReplicationStore replicationStore,
        S3RequestAuthorizer authorizer,
        CancellationToken cancellationToken)
    {
        await authorizer.AuthorizeAsync(context, S3Actions.DeleteObject, bucketName, key, requireAuthenticated: false, cancellationToken);
        var versionId = context.Request.Query["versionId"].FirstOrDefault();
        var bypassGovernance = S3RequestParser.ParseBypassGovernanceRetention(context);
        if (bypassGovernance)
        {
            await authorizer.AuthorizeAsync(context, S3Actions.BypassGovernanceRetention, bucketName, key, requireAuthenticated: true, cancellationToken);
        }

        var isReplica = string.Equals(
            S3RequestParser.GetHeader(context, "x-amz-replication-status"),
            ObjectReplicationStatuses.Replica,
            StringComparison.OrdinalIgnoreCase);
        var result = isReplica
            ? await replicationStore.DeleteReplicaObjectAsync(bucketName, key, versionId, cancellationToken)
            : await store.DeleteObjectAsync(bucketName, key, versionId, bypassGovernance, cancellationToken);
        context.Response.StatusCode = StatusCodes.Status204NoContent;
        if (!string.IsNullOrWhiteSpace(result.VersionId))
        {
            context.Response.Headers["x-amz-version-id"] = result.VersionId;
        }

        if (result.DeleteMarker)
        {
            context.Response.Headers["x-amz-delete-marker"] = "true";
        }
    }

    private static async Task InitiateMultipartUploadAsync(
        HttpContext context,
        string bucketName,
        string key,
        IObjectStore store,
        IStorageClassPolicy storageClassPolicy,
        S3RequestAuthorizer authorizer,
        CancellationToken cancellationToken)
    {
        var actor = await authorizer.AuthorizeAsync(context, S3Actions.PutObject, bucketName, key, requireAuthenticated: false, cancellationToken);
        S3RequestParser.EnsureSupportedCannedAcl(context);
        var sse = S3RequestParser.ParseServerSideEncryption(context);
        var storageClass = S3RequestParser.ParseStorageClass(context, storageClassPolicy);
        var (retention, legalHold) = S3RequestParser.ParseObjectLockHeaders(context);
        var upload = await store.InitiateMultipartUploadAsync(
            new InitiateMultipartUploadRequest(
                bucketName,
                key,
                context.Request.ContentType ?? "application/octet-stream",
                S3RequestParser.ExtractMetadata(context),
                S3RequestParser.GetHeader(context, HeaderNames.CacheControl),
                S3RequestParser.GetHeader(context, HeaderNames.ContentDisposition),
                sse?.Algorithm,
                sse?.KmsKeyId,
                storageClass,
                retention,
                legalHold,
                authorizer.CurrentTenantId ?? S3RequestParser.ResolveRequestTenantId(context, actor)),
            cancellationToken);

        S3ResponseWriter.WriteEncryptionHeaders(context, upload.ServerSideEncryption, upload.KmsKeyId);
        await S3ResponseWriter.WriteXmlAsync(context, StatusCodes.Status200OK, S3Xml.InitiateMultipartUploadResult(upload), cancellationToken);
    }

    private static async Task UploadPartAsync(
        HttpContext context,
        string bucketName,
        string key,
        IObjectStore store,
        S3RequestAuthorizer authorizer,
        CancellationToken cancellationToken)
    {
        await authorizer.AuthorizeAsync(context, S3Actions.PutObject, bucketName, key, requireAuthenticated: false, cancellationToken);
        var uploadId = S3RequestParser.ParseUploadId(context.Request.Query["uploadId"].FirstOrDefault());
        var partNumber = S3RequestParser.ParsePartNumber(context.Request.Query["partNumber"].FirstOrDefault());
        await using var content = S3RequestParser.OpenUploadBody(context);
        var part = await store.UploadPartAsync(new UploadPartRequest(bucketName, key, uploadId, partNumber, content), cancellationToken);

        context[S3MetricKind.IngressBytes] = part.Size;
        context.Response.StatusCode = StatusCodes.Status200OK;
        context.Response.Headers.ETag = S3Xml.QuoteEtag(part.ETag);
        S3ResponseWriter.WriteEncryptionHeaders(context, part.ServerSideEncryption, part.KmsKeyId);
        content.ApplyChecksumHeaders(context.Response);
    }

    private static async Task UploadPartCopyAsync(
        HttpContext context,
        string bucketName,
        string key,
        IObjectStore store,
        S3RequestAuthorizer authorizer,
        CancellationToken cancellationToken)
    {
        await authorizer.AuthorizeAsync(context, S3Actions.PutObject, bucketName, key, requireAuthenticated: false, cancellationToken);
        var uploadId = S3RequestParser.ParseUploadId(context.Request.Query["uploadId"].FirstOrDefault());
        var partNumber = S3RequestParser.ParsePartNumber(context.Request.Query["partNumber"].FirstOrDefault());
        var (sourceBucket, sourceKey, sourceVersionId) = S3RequestParser.ParseCopySource(context.Request.Headers["x-amz-copy-source"].ToString());
        await authorizer.AuthorizeAsync(context, S3Actions.GetObject, sourceBucket, sourceKey, requireAuthenticated: false, cancellationToken);

        await using var source = await store.GetObjectAsync(sourceBucket, sourceKey, sourceVersionId, cancellationToken);
        var range = S3RequestParser.ParseCopySourceRange(S3RequestParser.GetHeader(context, "x-amz-copy-source-range"), source.Info.ContentLength);
        Stream content = source.Content;
        if (range is not null)
        {
            content = new BoundedReadStream(source.Content, range.Value.Start, range.Value.End - range.Value.Start + 1);
        }

        await using (content == source.Content ? null : content)
        {
            var part = await store.UploadPartAsync(new UploadPartRequest(bucketName, key, uploadId, partNumber, content), cancellationToken);
            await S3ResponseWriter.WriteXmlAsync(context, StatusCodes.Status200OK, S3Xml.CopyPartResult(part), cancellationToken);
        }
    }

    private static async Task CompleteMultipartUploadAsync(
        HttpContext context,
        string bucketName,
        string key,
        IObjectStore store,
        S3RequestAuthorizer authorizer,
        CancellationToken cancellationToken)
    {
        var actor = await authorizer.AuthorizeAsync(context, S3Actions.PutObject, bucketName, key, requireAuthenticated: false, cancellationToken);
        var uploadId = S3RequestParser.ParseUploadId(context.Request.Query["uploadId"].FirstOrDefault());
        var parts = await S3RequestParser.ParseCompleteMultipartUploadAsync(context.Request.Body, cancellationToken);
        var completed = await store.CompleteMultipartUploadAsync(
            new CompleteMultipartUploadRequest(
                bucketName,
                key,
                uploadId,
                parts,
                S3RequestParser.GetHeader(context, "x-means-idempotency-key"),
                S3RequestParser.ResolveRequestTenantId(context, actor)),
            cancellationToken);

        if (!string.IsNullOrWhiteSpace(completed.VersionId))
        {
            context.Response.Headers["x-amz-version-id"] = completed.VersionId;
        }

        S3ResponseWriter.WriteEncryptionHeaders(context, completed.ServerSideEncryption, completed.KmsKeyId);
        await S3ResponseWriter.WriteXmlAsync(context, StatusCodes.Status200OK, S3Xml.CompleteMultipartUploadResult(completed), cancellationToken);
    }

    private static async Task ListPartsAsync(
        HttpContext context,
        string bucketName,
        string key,
        IObjectStore store,
        S3RequestAuthorizer authorizer,
        CancellationToken cancellationToken)
    {
        await authorizer.AuthorizeAsync(context, S3Actions.ListMultipartUploadParts, bucketName, key, requireAuthenticated: false, cancellationToken);
        var uploadId = S3RequestParser.ParseUploadId(context.Request.Query["uploadId"].FirstOrDefault());
        var partNumberMarker = int.TryParse(context.Request.Query["part-number-marker"].FirstOrDefault(), out var parsedMarker) ? parsedMarker : 0;
        var maxParts = S3RequestParser.ParseMaxParts(context.Request.Query["max-parts"].FirstOrDefault());
        var result = await store.ListPartsAsync(bucketName, key, uploadId, partNumberMarker, maxParts, cancellationToken);
        await S3ResponseWriter.WriteXmlAsync(context, StatusCodes.Status200OK, S3Xml.ListParts(result), cancellationToken);
    }

    private static async Task AbortMultipartUploadAsync(
        HttpContext context,
        string bucketName,
        string key,
        IObjectStore store,
        S3RequestAuthorizer authorizer,
        CancellationToken cancellationToken)
    {
        await authorizer.AuthorizeAsync(context, S3Actions.AbortMultipartUpload, bucketName, key, requireAuthenticated: false, cancellationToken);
        var uploadId = S3RequestParser.ParseUploadId(context.Request.Query["uploadId"].FirstOrDefault());
        await store.AbortMultipartUploadAsync(bucketName, key, uploadId, cancellationToken);
        context.Response.StatusCode = StatusCodes.Status204NoContent;
    }

    private static async Task PutObjectAsync(
        HttpContext context,
        string bucketName,
        string key,
        IObjectStore store,
        IStorageClassPolicy storageClassPolicy,
        S3RequestAuthorizer authorizer,
        CancellationToken cancellationToken)
    {
        var actor = await authorizer.AuthorizeAsync(context, S3Actions.PutObject, bucketName, key, requireAuthenticated: false, cancellationToken);
        S3RequestParser.EnsureSupportedCannedAcl(context);
        var sse = S3RequestParser.ParseServerSideEncryption(context);
        var storageClass = S3RequestParser.ParseStorageClass(context, storageClassPolicy);
        var (retention, legalHold) = S3RequestParser.ParseObjectLockHeaders(context);
        await using var content = S3RequestParser.OpenUploadBody(context);
        var isReplica = string.Equals(
            S3RequestParser.GetHeader(context, "x-amz-replication-status"),
            ObjectReplicationStatuses.Replica,
            StringComparison.OrdinalIgnoreCase);
        var expectedLength = long.TryParse(
                S3RequestParser.GetHeader(context, "x-amz-decoded-content-length"),
                System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture,
                out var decodedLength)
            ? decodedLength
            : context.Request.ContentLength;
        var info = await store.PutObjectAsync(
            new PutObjectRequest(
                bucketName,
                key,
                content,
                context.Request.ContentType ?? "application/octet-stream",
                S3RequestParser.ExtractMetadata(context),
                S3RequestParser.GetHeader(context, HeaderNames.CacheControl),
                S3RequestParser.GetHeader(context, HeaderNames.ContentDisposition),
                S3RequestParser.GetHeader(context, "x-means-idempotency-key"),
                sse?.Algorithm,
                sse?.KmsKeyId,
                storageClass,
                retention,
                legalHold,
                authorizer.CurrentTenantId ?? S3RequestParser.ResolveRequestTenantId(context, actor),
                S3RequestParser.ExtractTagging(context),
                isReplica,
                expectedLength),
            cancellationToken);

        context[S3MetricKind.IngressBytes] = info.ContentLength;
        context.Response.StatusCode = StatusCodes.Status200OK;
        context.Response.Headers.ETag = S3Xml.QuoteEtag(info.ETag);
        if (!string.IsNullOrWhiteSpace(info.VersionId))
        {
            context.Response.Headers["x-amz-version-id"] = info.VersionId;
        }

        S3ResponseWriter.WriteEncryptionHeaders(context, info.ServerSideEncryption, info.KmsKeyId);
        content.ApplyChecksumHeaders(context.Response);
    }

    private static async Task CopyObjectAsync(
        HttpContext context,
        string bucketName,
        string key,
        IObjectStore store,
        IStorageClassPolicy storageClassPolicy,
        S3RequestAuthorizer authorizer,
        CancellationToken cancellationToken)
    {
        var actor = await authorizer.AuthorizeAsync(context, S3Actions.PutObject, bucketName, key, requireAuthenticated: false, cancellationToken);
        S3RequestParser.EnsureSupportedCannedAcl(context);
        var sse = S3RequestParser.ParseServerSideEncryption(context);
        var storageClass = S3RequestParser.ParseStorageClass(context, storageClassPolicy);
        var (retention, legalHold) = S3RequestParser.ParseObjectLockHeaders(context);
        var (sourceBucket, sourceKey, sourceVersionId) = S3RequestParser.ParseCopySource(context.Request.Headers["x-amz-copy-source"].ToString());
        await authorizer.AuthorizeAsync(context, S3Actions.GetObject, sourceBucket, sourceKey, requireAuthenticated: false, cancellationToken);

        var copied = await store.CopyObjectAsync(
            new CopyObjectRequest(
                sourceBucket,
                sourceKey,
                sourceVersionId,
                bucketName,
                key,
                S3RequestParser.ExtractMetadata(context),
                S3RequestParser.ParseMetadataDirective(context),
                context.Request.ContentType,
                S3RequestParser.GetHeader(context, HeaderNames.CacheControl),
                S3RequestParser.GetHeader(context, HeaderNames.ContentDisposition),
                sse?.Algorithm,
                sse?.KmsKeyId,
                storageClass,
                retention,
                legalHold,
                authorizer.CurrentTenantId ?? S3RequestParser.ResolveRequestTenantId(context, actor)),
            cancellationToken);

        if (!string.IsNullOrWhiteSpace(copied.VersionId))
        {
            context.Response.Headers["x-amz-version-id"] = copied.VersionId;
        }

        S3ResponseWriter.WriteEncryptionHeaders(context, copied.ServerSideEncryption, copied.KmsKeyId);
        await S3ResponseWriter.WriteXmlAsync(context, StatusCodes.Status200OK, S3Xml.CopyObjectResult(copied), cancellationToken);
    }

    private static async Task HandleObjectRetentionAsync(
        HttpContext context,
        string bucketName,
        string key,
        IObjectLockStore objectLockStore,
        S3RequestAuthorizer authorizer,
        CancellationToken cancellationToken)
    {
        var versionId = context.Request.Query["versionId"].FirstOrDefault();
        if (HttpMethods.IsGet(context.Request.Method))
        {
            await authorizer.AuthorizeAsync(context, S3Actions.GetObjectRetention, bucketName, key, requireAuthenticated: false, cancellationToken);
            var retention = await objectLockStore.GetObjectRetentionAsync(bucketName, key, versionId, cancellationToken)
                ?? throw new MeansException(
                    MeansErrorCodes.NoSuchObjectLockConfiguration,
                    "The specified object does not have an Object Lock retention configuration.",
                    404);
            await S3ResponseWriter.WriteXmlAsync(context, StatusCodes.Status200OK, S3Xml.ObjectRetention(retention), cancellationToken);
            return;
        }

        if (HttpMethods.IsPut(context.Request.Method))
        {
            await authorizer.AuthorizeAsync(context, S3Actions.PutObjectRetention, bucketName, key, requireAuthenticated: true, cancellationToken);
            var bypassGovernance = S3RequestParser.ParseBypassGovernanceRetention(context);
            if (bypassGovernance)
            {
                await authorizer.AuthorizeAsync(context, S3Actions.BypassGovernanceRetention, bucketName, key, requireAuthenticated: true, cancellationToken);
            }

            var retention = await S3RequestParser.ParseObjectRetentionAsync(context.Request.Body, cancellationToken);
            await objectLockStore.PutObjectRetentionAsync(bucketName, key, versionId, retention, bypassGovernance, cancellationToken);
            context.Response.StatusCode = StatusCodes.Status200OK;
            return;
        }

        throw new MeansException(MeansErrorCodes.InvalidRequest, "Unsupported object retention operation.", 400);
    }

    private static async Task HandleObjectLegalHoldAsync(
        HttpContext context,
        string bucketName,
        string key,
        IObjectLockStore objectLockStore,
        S3RequestAuthorizer authorizer,
        CancellationToken cancellationToken)
    {
        var versionId = context.Request.Query["versionId"].FirstOrDefault();
        if (HttpMethods.IsGet(context.Request.Method))
        {
            await authorizer.AuthorizeAsync(context, S3Actions.GetObjectLegalHold, bucketName, key, requireAuthenticated: false, cancellationToken);
            var legalHold = await objectLockStore.GetObjectLegalHoldAsync(bucketName, key, versionId, cancellationToken)
                ?? throw new MeansException(
                    MeansErrorCodes.NoSuchObjectLockConfiguration,
                    "The specified object does not have an Object Lock legal hold configuration.",
                    404);
            await S3ResponseWriter.WriteXmlAsync(context, StatusCodes.Status200OK, S3Xml.ObjectLegalHold(legalHold), cancellationToken);
            return;
        }

        if (HttpMethods.IsPut(context.Request.Method))
        {
            await authorizer.AuthorizeAsync(context, S3Actions.PutObjectLegalHold, bucketName, key, requireAuthenticated: true, cancellationToken);
            var legalHold = await S3RequestParser.ParseObjectLegalHoldAsync(context.Request.Body, cancellationToken);
            await objectLockStore.PutObjectLegalHoldAsync(bucketName, key, versionId, legalHold, cancellationToken);
            context.Response.StatusCode = StatusCodes.Status200OK;
            return;
        }

        throw new MeansException(MeansErrorCodes.InvalidRequest, "Unsupported object legal-hold operation.", 400);
    }

    private static async Task HandleObjectAclAsync(
        HttpContext context,
        string bucketName,
        string key,
        IObjectStore store,
        S3RequestAuthorizer authorizer,
        CancellationToken cancellationToken)
    {
        var versionId = context.Request.Query["versionId"].FirstOrDefault();
        if (HttpMethods.IsGet(context.Request.Method))
        {
            await authorizer.AuthorizeAsync(context, S3Actions.GetObjectAcl, bucketName, key, requireAuthenticated: true, cancellationToken);
            // HeadObject surfaces NoSuchKey/NoSuchVersion so the ACL response cannot describe a missing object.
            _ = await store.HeadObjectAsync(bucketName, key, versionId, cancellationToken);
            var publicRead = await authorizer.IsAnonymousAllowedAsync(S3Actions.GetObject, bucketName, key, cancellationToken);
            await S3ResponseWriter.WriteXmlAsync(
                context,
                StatusCodes.Status200OK,
                S3Xml.AccessControlPolicy(S3AccessControlPolicy.ForDeploymentOwner(publicRead)),
                cancellationToken);
            return;
        }

        if (HttpMethods.IsPut(context.Request.Method))
        {
            await authorizer.AuthorizeAsync(context, S3Actions.PutObjectAcl, bucketName, key, requireAuthenticated: true, cancellationToken);
            _ = await store.HeadObjectAsync(bucketName, key, versionId, cancellationToken);
            await S3BucketEndpoint.EnsureOwnerOnlyAclAsync(context, cancellationToken);
            context.Response.StatusCode = StatusCodes.Status200OK;
            return;
        }

        throw new MeansException(MeansErrorCodes.InvalidRequest, "Unsupported ACL operation.", 400);
    }

    private static async Task HandleObjectTaggingAsync(
        HttpContext context,
        string bucketName,
        string key,
        IObjectStore store,
        S3RequestAuthorizer authorizer,
        CancellationToken cancellationToken)
    {
        var versionId = context.Request.Query["versionId"].FirstOrDefault();
        if (HttpMethods.IsGet(context.Request.Method))
        {
            await authorizer.AuthorizeAsync(context, S3Actions.GetObjectTagging, bucketName, key, requireAuthenticated: false, cancellationToken);
            var tags = await store.GetObjectTaggingAsync(bucketName, key, versionId, cancellationToken);
            await S3ResponseWriter.WriteXmlAsync(context, StatusCodes.Status200OK, S3Xml.ObjectTagging(tags), cancellationToken);
            return;
        }

        if (HttpMethods.IsPut(context.Request.Method))
        {
            await authorizer.AuthorizeAsync(context, S3Actions.PutObjectTagging, bucketName, key, requireAuthenticated: false, cancellationToken);
            var tags = await S3RequestParser.ParseTaggingAsync(context.Request.Body, cancellationToken);
            await store.PutObjectTaggingAsync(bucketName, key, versionId, tags, cancellationToken);
            context.Response.StatusCode = StatusCodes.Status200OK;
            return;
        }

        if (HttpMethods.IsDelete(context.Request.Method))
        {
            await authorizer.AuthorizeAsync(context, S3Actions.DeleteObjectTagging, bucketName, key, requireAuthenticated: false, cancellationToken);
            await store.DeleteObjectTaggingAsync(bucketName, key, versionId, cancellationToken);
            context.Response.StatusCode = StatusCodes.Status204NoContent;
            return;
        }

        throw new MeansException(MeansErrorCodes.InvalidRequest, "Unsupported object tagging operation.", 400);
    }

    private static async Task EnforceWritePreconditionsAsync(
        HttpContext context,
        string bucketName,
        string key,
        IObjectStore store,
        CancellationToken cancellationToken)
    {
        var ifMatch = S3RequestParser.GetHeader(context, HeaderNames.IfMatch);
        var ifNoneMatch = S3RequestParser.GetHeader(context, HeaderNames.IfNoneMatch);
        if (ifMatch is null && ifNoneMatch is null)
        {
            return;
        }

        ObjectInfo? current = null;
        try
        {
            current = await store.HeadObjectAsync(bucketName, key, cancellationToken);
        }
        catch (MeansException ex) when (ex.Code == MeansErrorCodes.NoSuchKey)
        {
        }

        if (ifMatch is not null && (current is null || !EtagConditionMatches(ifMatch, current.ETag)))
        {
            throw new MeansException(MeansErrorCodes.PreconditionFailed, "At least one precondition failed.", StatusCodes.Status412PreconditionFailed);
        }

        if (ifNoneMatch is not null && current is not null && EtagConditionMatches(ifNoneMatch, current.ETag))
        {
            throw new MeansException(MeansErrorCodes.PreconditionFailed, "At least one precondition failed.", StatusCodes.Status412PreconditionFailed);
        }
    }

    private static bool EtagConditionMatches(string condition, string etag)
    {
        if (condition.Trim() == "*")
        {
            return true;
        }

        return condition.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Any(candidate => string.Equals(candidate.Trim('"'), etag.Trim('"'), StringComparison.OrdinalIgnoreCase));
    }

    private sealed class BoundedReadStream : Stream
    {
        private readonly Stream _inner;
        private long _skipRemaining;
        private long _remaining;

        public BoundedReadStream(Stream inner, long start, long length)
        {
            _inner = inner;
            if (start > 0 && _inner.CanSeek)
            {
                _inner.Seek(start, SeekOrigin.Begin);
                _skipRemaining = 0;
            }
            else
            {
                _skipRemaining = Math.Max(0, start);
            }

            _remaining = length;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_skipRemaining > 0)
            {
                var skipBuf = System.Buffers.ArrayPool<byte>.Shared.Rent(64 * 1024);
                try
                {
                    while (_skipRemaining > 0)
                    {
                        var skipped = _inner.Read(skipBuf, 0, (int)Math.Min(skipBuf.Length, _skipRemaining));
                        if (skipped == 0)
                        {
                            _remaining = 0;
                            return 0;
                        }

                        _skipRemaining -= skipped;
                    }
                }
                finally
                {
                    System.Buffers.ArrayPool<byte>.Shared.Return(skipBuf);
                }
            }

            if (_remaining <= 0)
            {
                return 0;
            }

            var read = _inner.Read(buffer, offset, (int)Math.Min(count, _remaining));
            _remaining -= read;
            return read;
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_skipRemaining > 0)
            {
                var skipBuf = System.Buffers.ArrayPool<byte>.Shared.Rent(64 * 1024);
                try
                {
                    while (_skipRemaining > 0)
                    {
                        var skipped = await _inner.ReadAsync(skipBuf.AsMemory(0, (int)Math.Min(skipBuf.Length, _skipRemaining)), cancellationToken);
                        if (skipped == 0)
                        {
                            _remaining = 0;
                            return 0;
                        }

                        _skipRemaining -= skipped;
                    }
                }
                finally
                {
                    System.Buffers.ArrayPool<byte>.Shared.Return(skipBuf);
                }
            }

            if (_remaining <= 0)
            {
                return 0;
            }

            var read = await _inner.ReadAsync(buffer[..(int)Math.Min(buffer.Length, _remaining)], cancellationToken);
            _remaining -= read;
            return read;
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
