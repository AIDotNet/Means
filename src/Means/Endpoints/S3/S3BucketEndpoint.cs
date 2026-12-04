using Means.Core;
using Means.Protocol.S3;

namespace Means.Endpoints.S3;

/// <summary>
/// Handles bucket-scoped S3 operations such as create, head, delete, ACL, location, and listings.
/// Object-key operations are handled separately so bucket behavior remains easy to scan.
/// </summary>
internal static class S3BucketEndpoint
{
    public static Task HandleAsync(
        HttpContext context,
        S3BucketOp operation,
        string region,
        IObjectStore store,
        IBucketEncryptionStore encryptionStore,
        IIamStore iamStore,
        IObjectLockStore objectLockStore,
        IQuotaStore quotaStore,
        IReplicationStore replicationStore,
        S3RequestAuthorizer authorizer,
        CancellationToken cancellationToken)
    {
        return operation switch
        {
            BucketObjectLockOp op => HandleObjectLockAsync(context, op.BucketName, objectLockStore, authorizer, cancellationToken),
            BucketVersioningOp op => HandleVersioningAsync(context, op.BucketName, store, authorizer, cancellationToken),
            BucketEncryptionOp op => HandleEncryptionAsync(context, op.BucketName, encryptionStore, authorizer, cancellationToken),
            BucketLifecycleOp op => HandleLifecycleAsync(context, op.BucketName, store, authorizer, cancellationToken),
            BucketReplicationOp op => HandleReplicationAsync(context, op.BucketName, replicationStore, authorizer, cancellationToken),
            BucketCorsOp op => HandleCorsAsync(context, op.BucketName, store, authorizer, cancellationToken),
            BucketNotificationOp op => HandleNotificationAsync(context, op.BucketName, store, authorizer, cancellationToken),
            BucketLocationOp op => HandleLocationAsync(context, op.BucketName, region, store, authorizer, cancellationToken),
            BucketAclOp op => HandleAclAsync(context, op.BucketName, store, authorizer, cancellationToken),
            DeleteObjectsOp op => HandleDeleteObjectsAsync(context, op.BucketName, store, authorizer, cancellationToken),
            UnsupportedBucketSubresourceOp op => HandleUnsupportedSubresourceAsync(context, op.Subresource, authorizer, cancellationToken),
            CreateBucketOp op => HandleCreateBucketAsync(context, op.BucketName, region, store, iamStore, objectLockStore, quotaStore, authorizer, cancellationToken),
            HeadBucketOp op => HandleHeadBucketAsync(context, op.BucketName, region, store, authorizer, cancellationToken),
            DeleteBucketOp op => HandleDeleteBucketAsync(context, op.BucketName, store, authorizer, cancellationToken),
            ListMultipartUploadsOp op => HandleListMultipartUploadsAsync(context, op.BucketName, store, authorizer, cancellationToken),
            ListObjectVersionsOp op => HandleListObjectVersionsAsync(context, op.BucketName, store, authorizer, cancellationToken),
            ListObjectsOp op => HandleListObjectsAsync(context, op.BucketName, op.IsV2, store, authorizer, cancellationToken),
            UnsupportedBucketOp => throw new MeansException(MeansErrorCodes.InvalidRequest, "Unsupported bucket operation.", 400)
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
            $"The bucket subresource '{subresource}' is not implemented.",
            501);
    }

    private static async Task HandleCreateBucketAsync(
        HttpContext context,
        string bucketName,
        string region,
        IObjectStore store,
        IIamStore iamStore,
        IObjectLockStore objectLockStore,
        IQuotaStore quotaStore,
        S3RequestAuthorizer authorizer,
        CancellationToken cancellationToken)
    {
        var actor = await authorizer.AuthorizeAsync(context, S3Actions.CreateBucket, bucketName, null, requireAuthenticated: true, cancellationToken);
        S3RequestParser.EnsureSupportedCannedAcl(context);
        var objectLockEnabled = S3RequestParser.ParseBucketObjectLockEnabled(context);
        await store.CreateBucketAsync(bucketName, cancellationToken);
        if (objectLockEnabled)
        {
            await objectLockStore.EnableBucketObjectLockAsync(bucketName, cancellationToken);
        }

        if (!string.IsNullOrWhiteSpace(authorizer.CurrentTenantId))
        {
            await iamStore.SetBucketTenantAsync(bucketName, authorizer.CurrentTenantId, cancellationToken);
        }

        var quotaTenantId = authorizer.CurrentTenantId ?? S3RequestParser.ResolveRequestTenantId(context, actor);
        if (!string.IsNullOrWhiteSpace(quotaTenantId))
        {
            await quotaStore.SetBucketTenantAsync(bucketName, quotaTenantId, cancellationToken);
        }

        context.Response.StatusCode = StatusCodes.Status200OK;
        context.Response.Headers.Location = "/" + bucketName;
        context.Response.Headers["x-amz-bucket-region"] = region;
    }

    private static async Task HandleHeadBucketAsync(
        HttpContext context,
        string bucketName,
        string region,
        IObjectStore store,
        S3RequestAuthorizer authorizer,
        CancellationToken cancellationToken)
    {
        await authorizer.AuthorizeAsync(context, S3Actions.ListBucket, bucketName, null, requireAuthenticated: false, cancellationToken);
        await EnsureBucketExistsAsync(store, bucketName, cancellationToken);
        context.Response.StatusCode = StatusCodes.Status200OK;
        // Clients such as s3fs and the AWS SDKs read the bucket region from HeadBucket to pick a signing region.
        context.Response.Headers["x-amz-bucket-region"] = region;
    }

    private static async Task HandleDeleteBucketAsync(
        HttpContext context,
        string bucketName,
        IObjectStore store,
        S3RequestAuthorizer authorizer,
        CancellationToken cancellationToken)
    {
        await authorizer.AuthorizeAsync(context, S3Actions.DeleteBucket, bucketName, null, requireAuthenticated: true, cancellationToken);
        await store.DeleteBucketAsync(bucketName, cancellationToken);
        context.Response.StatusCode = StatusCodes.Status204NoContent;
    }

    private static async Task HandleListMultipartUploadsAsync(
        HttpContext context,
        string bucketName,
        IObjectStore store,
        S3RequestAuthorizer authorizer,
        CancellationToken cancellationToken)
    {
        await authorizer.AuthorizeAsync(context, S3Actions.ListBucket, bucketName, null, requireAuthenticated: false, cancellationToken);
        var options = new ListMultipartUploadsOptions(
            context.Request.Query["prefix"].FirstOrDefault(),
            context.Request.Query["delimiter"].FirstOrDefault(),
            context.Request.Query["key-marker"].FirstOrDefault(),
            context.Request.Query["upload-id-marker"].FirstOrDefault(),
            S3RequestParser.ParseMaxUploads(context.Request.Query["max-uploads"].FirstOrDefault()));
        var result = await store.ListMultipartUploadsAsync(bucketName, options, cancellationToken);
        await S3ResponseWriter.WriteXmlAsync(context, StatusCodes.Status200OK, S3Xml.ListMultipartUploads(result), cancellationToken);
    }

    private static async Task HandleListObjectVersionsAsync(
        HttpContext context,
        string bucketName,
        IObjectStore store,
        S3RequestAuthorizer authorizer,
        CancellationToken cancellationToken)
    {
        await authorizer.AuthorizeAsync(context, S3Actions.ListBucketVersions, bucketName, null, requireAuthenticated: false, cancellationToken);
        var options = new ListObjectVersionsOptions(
            context.Request.Query["prefix"].FirstOrDefault(),
            context.Request.Query["delimiter"].FirstOrDefault(),
            context.Request.Query["key-marker"].FirstOrDefault(),
            context.Request.Query["version-id-marker"].FirstOrDefault(),
            S3RequestParser.ParseMaxKeys(context.Request.Query["max-keys"].FirstOrDefault()));
        var result = await store.ListObjectVersionsAsync(bucketName, options, cancellationToken);
        await S3ResponseWriter.WriteXmlAsync(context, StatusCodes.Status200OK, S3Xml.ListObjectVersions(result), cancellationToken);
    }

    /// <summary>
    /// Serves both listing generations: <c>list-type=2</c> selects ListObjectsV2, and its absence
    /// selects the original ListObjects, which is what s3fs and older SDKs send by default.
    /// </summary>
    private static async Task HandleListObjectsAsync(
        HttpContext context,
        string bucketName,
        bool isV2,
        IObjectStore store,
        S3RequestAuthorizer authorizer,
        CancellationToken cancellationToken)
    {
        await authorizer.AuthorizeAsync(context, S3Actions.ListBucket, bucketName, null, requireAuthenticated: false, cancellationToken);
        var prefix = context.Request.Query["prefix"].FirstOrDefault();
        var delimiter = context.Request.Query["delimiter"].FirstOrDefault();
        var maxKeys = S3RequestParser.ParseMaxKeys(context.Request.Query["max-keys"].FirstOrDefault());
        var encodingType = S3RequestParser.ParseEncodingType(context.Request.Query["encoding-type"].FirstOrDefault());

        if (isV2)
        {
            var continuationToken = context.Request.Query["continuation-token"].FirstOrDefault();
            var startAfter = context.Request.Query["start-after"].FirstOrDefault();
            var result = await store.ListObjectsAsync(
                bucketName,
                new ListObjectsOptions(prefix, delimiter, continuationToken, maxKeys, startAfter),
                cancellationToken);
            await S3ResponseWriter.WriteXmlAsync(
                context,
                StatusCodes.Status200OK,
                S3Xml.ListObjectsV2(result, continuationToken, startAfter, encodingType),
                cancellationToken);
            return;
        }

        var marker = context.Request.Query["marker"].FirstOrDefault();
        var listing = await store.ListObjectsAsync(
            bucketName,
            new ListObjectsOptions(prefix, delimiter, null, maxKeys, marker),
            cancellationToken);
        await S3ResponseWriter.WriteXmlAsync(
            context,
            StatusCodes.Status200OK,
            S3Xml.ListObjects(listing, marker, encodingType),
            cancellationToken);
    }

    private static async Task HandleLocationAsync(
        HttpContext context,
        string bucketName,
        string region,
        IObjectStore store,
        S3RequestAuthorizer authorizer,
        CancellationToken cancellationToken)
    {
        if (!HttpMethods.IsGet(context.Request.Method))
        {
            throw new MeansException(MeansErrorCodes.InvalidRequest, "Unsupported location operation.", 400);
        }

        await authorizer.AuthorizeAsync(context, S3Actions.GetBucketLocation, bucketName, null, requireAuthenticated: false, cancellationToken);
        await EnsureBucketExistsAsync(store, bucketName, cancellationToken);
        context.Response.Headers["x-amz-bucket-region"] = region;
        await S3ResponseWriter.WriteXmlAsync(context, StatusCodes.Status200OK, S3Xml.BucketLocation(region), cancellationToken);
    }

    private static async Task HandleAclAsync(
        HttpContext context,
        string bucketName,
        IObjectStore store,
        S3RequestAuthorizer authorizer,
        CancellationToken cancellationToken)
    {
        if (HttpMethods.IsGet(context.Request.Method))
        {
            await authorizer.AuthorizeAsync(context, S3Actions.GetBucketAcl, bucketName, null, requireAuthenticated: true, cancellationToken);
            await EnsureBucketExistsAsync(store, bucketName, cancellationToken);
            var publicRead = await authorizer.IsAnonymousAllowedAsync(S3Actions.ListBucket, bucketName, null, cancellationToken);
            await S3ResponseWriter.WriteXmlAsync(
                context,
                StatusCodes.Status200OK,
                S3Xml.AccessControlPolicy(S3AccessControlPolicy.ForDeploymentOwner(publicRead)),
                cancellationToken);
            return;
        }

        if (HttpMethods.IsPut(context.Request.Method))
        {
            await authorizer.AuthorizeAsync(context, S3Actions.PutBucketAcl, bucketName, null, requireAuthenticated: true, cancellationToken);
            await EnsureBucketExistsAsync(store, bucketName, cancellationToken);
            await EnsureOwnerOnlyAclAsync(context, cancellationToken);
            context.Response.StatusCode = StatusCodes.Status200OK;
            return;
        }

        throw new MeansException(MeansErrorCodes.InvalidRequest, "Unsupported ACL operation.", 400);
    }

    /// <summary>
    /// Deletes up to 1000 keys in one request. Authorization is evaluated per key so a denied key is
    /// reported as an entry-level error, matching how S3 reports partial failures.
    /// </summary>
    private static async Task HandleDeleteObjectsAsync(
        HttpContext context,
        string bucketName,
        IObjectStore store,
        S3RequestAuthorizer authorizer,
        CancellationToken cancellationToken)
    {
        if (!HttpMethods.IsPost(context.Request.Method))
        {
            throw new MeansException(MeansErrorCodes.InvalidRequest, "DeleteObjects requires POST.", 400);
        }

        var bypassGovernance = S3RequestParser.ParseBypassGovernanceRetention(context);
        var (requested, quiet) = await S3RequestParser.ParseDeleteObjectsAsync(context.Request.Body, cancellationToken);
        List<BatchDeleteObjectIdentifier> authorized = [with(capacity: requested.Count)];
        List<BatchDeleteError> rejected = [];
        foreach (var identifier in requested)
        {
            try
            {
                S3RequestParser.ValidateObjectKey(identifier.Key);
            }
            catch (MeansException ex)
            {
                rejected.Add(new BatchDeleteError(identifier.Key, identifier.VersionId, ex.Code, ex.Message));
                continue;
            }

            if (await authorizer.EvaluateAuthorizationAsync(context, S3Actions.DeleteObject, bucketName, identifier.Key, requireAuthenticated: false, cancellationToken)
                is S3AuthDenied deleteDenied)
            {
                rejected.Add(new BatchDeleteError(identifier.Key, identifier.VersionId, deleteDenied.ErrorCode, deleteDenied.Message));
                continue;
            }

            if (bypassGovernance
                && await authorizer.EvaluateAuthorizationAsync(context, S3Actions.BypassGovernanceRetention, bucketName, identifier.Key, requireAuthenticated: true, cancellationToken)
                    is S3AuthDenied bypassDenied)
            {
                rejected.Add(new BatchDeleteError(identifier.Key, identifier.VersionId, bypassDenied.ErrorCode, bypassDenied.Message));
                continue;
            }

            authorized.Add(identifier);
        }

        var result = await store.DeleteObjectsAsync(bucketName, authorized, bypassGovernance, cancellationToken);
        if (rejected.Count > 0)
        {
            result = result with { Errors = [.. result.Errors, .. rejected] };
        }

        await S3ResponseWriter.WriteXmlAsync(context, StatusCodes.Status200OK, S3Xml.DeleteResult(result, quiet), cancellationToken);
    }

    private static async Task HandleObjectLockAsync(
        HttpContext context,
        string bucketName,
        IObjectLockStore objectLockStore,
        S3RequestAuthorizer authorizer,
        CancellationToken cancellationToken)
    {
        if (HttpMethods.IsGet(context.Request.Method))
        {
            await authorizer.AuthorizeAsync(context, S3Actions.GetBucketObjectLockConfiguration, bucketName, null, requireAuthenticated: false, cancellationToken);
            var configuration = await objectLockStore.GetObjectLockConfigurationAsync(bucketName, cancellationToken)
                ?? throw new MeansException(
                    MeansErrorCodes.ObjectLockConfigurationNotFoundError,
                    "Object Lock configuration does not exist for this bucket.",
                    404);
            await S3ResponseWriter.WriteXmlAsync(context, StatusCodes.Status200OK, S3Xml.ObjectLockConfiguration(configuration), cancellationToken);
            return;
        }

        if (HttpMethods.IsPut(context.Request.Method))
        {
            await authorizer.AuthorizeAsync(context, S3Actions.PutBucketObjectLockConfiguration, bucketName, null, requireAuthenticated: true, cancellationToken);
            var configuration = await S3RequestParser.ParseObjectLockConfigurationAsync(context.Request.Body, cancellationToken);
            await objectLockStore.PutObjectLockConfigurationAsync(bucketName, configuration, cancellationToken);
            context.Response.StatusCode = StatusCodes.Status200OK;
            return;
        }

        throw new MeansException(MeansErrorCodes.InvalidRequest, "Unsupported object-lock operation.", 400);
    }

    private static async Task HandleVersioningAsync(
        HttpContext context,
        string bucketName,
        IObjectStore store,
        S3RequestAuthorizer authorizer,
        CancellationToken cancellationToken)
    {
        if (HttpMethods.IsGet(context.Request.Method))
        {
            await authorizer.AuthorizeAsync(context, S3Actions.GetBucketVersioning, bucketName, null, requireAuthenticated: false, cancellationToken);
            var versioning = await store.GetBucketVersioningAsync(bucketName, cancellationToken);
            await S3ResponseWriter.WriteXmlAsync(context, StatusCodes.Status200OK, S3Xml.BucketVersioning(versioning), cancellationToken);
            return;
        }

        if (HttpMethods.IsPut(context.Request.Method))
        {
            await authorizer.AuthorizeAsync(context, S3Actions.PutBucketVersioning, bucketName, null, requireAuthenticated: true, cancellationToken);
            var status = await S3RequestParser.ParseBucketVersioningStatusAsync(context.Request.Body, cancellationToken);
            await store.PutBucketVersioningAsync(bucketName, status, cancellationToken);
            context.Response.StatusCode = StatusCodes.Status200OK;
            return;
        }

        throw new MeansException(MeansErrorCodes.InvalidRequest, "Unsupported versioning operation.", 400);
    }

    private static async Task HandleEncryptionAsync(
        HttpContext context,
        string bucketName,
        IBucketEncryptionStore encryptionStore,
        S3RequestAuthorizer authorizer,
        CancellationToken cancellationToken)
    {
        if (HttpMethods.IsGet(context.Request.Method))
        {
            await authorizer.AuthorizeAsync(context, S3Actions.GetBucketEncryption, bucketName, null, requireAuthenticated: false, cancellationToken);
            var encryption = await encryptionStore.GetBucketEncryptionAsync(bucketName, cancellationToken)
                ?? throw new MeansException(
                    MeansErrorCodes.ServerSideEncryptionConfigurationNotFoundError,
                    "The server side encryption configuration was not found.",
                    404);
            await S3ResponseWriter.WriteXmlAsync(context, StatusCodes.Status200OK, S3Xml.BucketEncryption(encryption), cancellationToken);
            return;
        }

        if (HttpMethods.IsPut(context.Request.Method))
        {
            await authorizer.AuthorizeAsync(context, S3Actions.PutBucketEncryption, bucketName, null, requireAuthenticated: true, cancellationToken);
            var configuration = await S3RequestParser.ParseBucketEncryptionAsync(context.Request.Body, cancellationToken);
            await encryptionStore.PutBucketEncryptionAsync(bucketName, configuration, cancellationToken);
            context.Response.StatusCode = StatusCodes.Status200OK;
            return;
        }

        if (HttpMethods.IsDelete(context.Request.Method))
        {
            await authorizer.AuthorizeAsync(context, S3Actions.PutBucketEncryption, bucketName, null, requireAuthenticated: true, cancellationToken);
            await encryptionStore.DeleteBucketEncryptionAsync(bucketName, cancellationToken);
            context.Response.StatusCode = StatusCodes.Status204NoContent;
            return;
        }

        throw new MeansException(MeansErrorCodes.InvalidRequest, "Unsupported encryption operation.", 400);
    }

    private static async Task HandleLifecycleAsync(
        HttpContext context,
        string bucketName,
        IObjectStore store,
        S3RequestAuthorizer authorizer,
        CancellationToken cancellationToken)
    {
        if (HttpMethods.IsGet(context.Request.Method))
        {
            await authorizer.AuthorizeAsync(context, S3Actions.GetLifecycleConfiguration, bucketName, null, requireAuthenticated: false, cancellationToken);
            var lifecycle = await store.GetBucketLifecycleAsync(bucketName, cancellationToken)
                ?? throw new MeansException(MeansErrorCodes.NoSuchLifecycleConfiguration, "Lifecycle configuration does not exist.", 404);
            await S3ResponseWriter.WriteXmlAsync(context, StatusCodes.Status200OK, S3Xml.BucketLifecycle(lifecycle), cancellationToken);
            return;
        }

        if (HttpMethods.IsPut(context.Request.Method))
        {
            await authorizer.AuthorizeAsync(context, S3Actions.PutLifecycleConfiguration, bucketName, null, requireAuthenticated: true, cancellationToken);
            var lifecycle = await S3RequestParser.ParseLifecycleAsync(context.Request.Body, cancellationToken);
            await store.PutBucketLifecycleAsync(bucketName, lifecycle, cancellationToken);
            context.Response.StatusCode = StatusCodes.Status200OK;
            return;
        }

        if (HttpMethods.IsDelete(context.Request.Method))
        {
            await authorizer.AuthorizeAsync(context, S3Actions.PutLifecycleConfiguration, bucketName, null, requireAuthenticated: true, cancellationToken);
            await store.DeleteBucketLifecycleAsync(bucketName, cancellationToken);
            context.Response.StatusCode = StatusCodes.Status204NoContent;
            return;
        }

        throw new MeansException(MeansErrorCodes.InvalidRequest, "Unsupported lifecycle operation.", 400);
    }

    private static async Task HandleReplicationAsync(
        HttpContext context,
        string bucketName,
        IReplicationStore replicationStore,
        S3RequestAuthorizer authorizer,
        CancellationToken cancellationToken)
    {
        if (HttpMethods.IsGet(context.Request.Method))
        {
            await authorizer.AuthorizeAsync(context, S3Actions.GetReplicationConfiguration, bucketName, null, requireAuthenticated: true, cancellationToken);
            var replication = await replicationStore.GetBucketReplicationAsync(bucketName, cancellationToken)
                ?? throw new MeansException(
                    MeansErrorCodes.ReplicationConfigurationNotFoundError,
                    "The replication configuration was not found.",
                    404);
            await S3ResponseWriter.WriteXmlAsync(context, StatusCodes.Status200OK, S3Xml.BucketReplication(replication), cancellationToken);
            return;
        }

        if (HttpMethods.IsPut(context.Request.Method))
        {
            await authorizer.AuthorizeAsync(context, S3Actions.PutReplicationConfiguration, bucketName, null, requireAuthenticated: true, cancellationToken);
            var replication = await S3RequestParser.ParseReplicationAsync(context.Request.Body, cancellationToken);
            await replicationStore.PutBucketReplicationAsync(bucketName, replication, cancellationToken);
            context.Response.StatusCode = StatusCodes.Status200OK;
            return;
        }

        if (HttpMethods.IsDelete(context.Request.Method))
        {
            await authorizer.AuthorizeAsync(context, S3Actions.PutReplicationConfiguration, bucketName, null, requireAuthenticated: true, cancellationToken);
            await replicationStore.DeleteBucketReplicationAsync(bucketName, cancellationToken);
            context.Response.StatusCode = StatusCodes.Status204NoContent;
            return;
        }

        throw new MeansException(MeansErrorCodes.InvalidRequest, "Unsupported replication operation.", 400);
    }

    private static async Task HandleCorsAsync(
        HttpContext context,
        string bucketName,
        IObjectStore store,
        S3RequestAuthorizer authorizer,
        CancellationToken cancellationToken)
    {
        if (HttpMethods.IsGet(context.Request.Method))
        {
            await authorizer.AuthorizeAsync(context, S3Actions.GetBucketCORS, bucketName, null, requireAuthenticated: false, cancellationToken);
            var cors = await store.GetBucketCorsAsync(bucketName, cancellationToken)
                ?? throw new MeansException(MeansErrorCodes.NoSuchCORSConfiguration, "CORS configuration does not exist.", 404);
            await S3ResponseWriter.WriteXmlAsync(context, StatusCodes.Status200OK, cors.Xml, cancellationToken);
            return;
        }

        if (HttpMethods.IsPut(context.Request.Method))
        {
            await authorizer.AuthorizeAsync(context, S3Actions.PutBucketCORS, bucketName, null, requireAuthenticated: true, cancellationToken);
            var xml = await S3RequestParser.ReadAndValidateXmlAsync(context.Request.Body, "CORSConfiguration", cancellationToken);
            await store.PutBucketCorsAsync(bucketName, new BucketCorsConfiguration(xml), cancellationToken);
            context.Response.StatusCode = StatusCodes.Status200OK;
            return;
        }

        if (HttpMethods.IsDelete(context.Request.Method))
        {
            await authorizer.AuthorizeAsync(context, S3Actions.PutBucketCORS, bucketName, null, requireAuthenticated: true, cancellationToken);
            await store.DeleteBucketCorsAsync(bucketName, cancellationToken);
            context.Response.StatusCode = StatusCodes.Status204NoContent;
            return;
        }

        throw new MeansException(MeansErrorCodes.InvalidRequest, "Unsupported CORS operation.", 400);
    }

    private static async Task HandleNotificationAsync(
        HttpContext context,
        string bucketName,
        IObjectStore store,
        S3RequestAuthorizer authorizer,
        CancellationToken cancellationToken)
    {
        if (HttpMethods.IsGet(context.Request.Method))
        {
            await authorizer.AuthorizeAsync(context, S3Actions.GetBucketNotification, bucketName, null, requireAuthenticated: false, cancellationToken);
            var notification = await store.GetBucketNotificationAsync(bucketName, cancellationToken)
                ?? new BucketNotificationConfiguration("<NotificationConfiguration xmlns=\"http://s3.amazonaws.com/doc/2006-03-01/\" />");
            await S3ResponseWriter.WriteXmlAsync(context, StatusCodes.Status200OK, notification.Xml, cancellationToken);
            return;
        }

        if (HttpMethods.IsPut(context.Request.Method))
        {
            await authorizer.AuthorizeAsync(context, S3Actions.PutBucketNotification, bucketName, null, requireAuthenticated: true, cancellationToken);
            var xml = await S3RequestParser.ReadAndValidateXmlAsync(context.Request.Body, "NotificationConfiguration", cancellationToken);
            await store.PutBucketNotificationAsync(bucketName, new BucketNotificationConfiguration(xml), cancellationToken);
            context.Response.StatusCode = StatusCodes.Status200OK;
            return;
        }

        if (HttpMethods.IsDelete(context.Request.Method))
        {
            await authorizer.AuthorizeAsync(context, S3Actions.PutBucketNotification, bucketName, null, requireAuthenticated: true, cancellationToken);
            await store.DeleteBucketNotificationAsync(bucketName, cancellationToken);
            context.Response.StatusCode = StatusCodes.Status204NoContent;
            return;
        }

        throw new MeansException(MeansErrorCodes.InvalidRequest, "Unsupported notification operation.", 400);
    }

    internal static async Task EnsureOwnerOnlyAclAsync(HttpContext context, CancellationToken cancellationToken)
    {
        if (!await S3RequestParser.ParseAclRequestIsOwnerOnlyAsync(context, cancellationToken))
        {
            throw new MeansException(
                MeansErrorCodes.NotImplemented,
                "Only owner-only ACLs are supported. Use a bucket policy to grant anonymous access.",
                501);
        }
    }

    private static async Task EnsureBucketExistsAsync(IObjectStore store, string bucketName, CancellationToken cancellationToken)
    {
        if (await store.GetBucketAsync(bucketName, cancellationToken) is null)
        {
            throw new MeansException(MeansErrorCodes.NoSuchBucket, "Bucket does not exist.", 404);
        }
    }
}
