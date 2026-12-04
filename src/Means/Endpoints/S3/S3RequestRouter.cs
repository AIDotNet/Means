using Means.Core;
using Means.Protocol.S3;

namespace Means.Endpoints.S3;

/// <summary>
/// Exhaustively dispatches a classified <see cref="S3Operation"/> into service-level,
/// bucket-level, or object-level handlers using C# 15 closed-hierarchy pattern matching.
/// </summary>
internal static class S3RequestRouter
{
    public static Task DispatchAsync(
        HttpContext context,
        S3Operation operation,
        string region,
        string requestId,
        IObjectStore store,
        IBucketEncryptionStore encryptionStore,
        IIamStore iamStore,
        IObjectLockStore objectLockStore,
        IQuotaStore quotaStore,
        IStorageClassPolicy storageClassPolicy,
        IReplicationStore replicationStore,
        IBucketPolicyRepository policies,
        IConsoleStore consoleStore,
        S3RequestAuthorizer authorizer,
        CancellationToken cancellationToken)
    {
        return operation switch
        {
            ListBucketsOp => ListBucketsAsync(context, store, authorizer, cancellationToken),
            UnsupportedServiceOp => throw new MeansException(MeansErrorCodes.InvalidRequest, "Unsupported service-level operation.", 400),
            S3CorsPreflightOp cors => S3Endpoint.HandleCorsPreflightAsync(context, store, cors.BucketName, cancellationToken),
            S3BucketPolicyOp policy => S3PolicyEndpoint.HandleAsync(context, policy.BucketName, policies, authorizer, requestId, cancellationToken),
            S3BucketOp bucketOp => DispatchBucketAsync(
                context,
                bucketOp,
                region,
                store,
                encryptionStore,
                iamStore,
                objectLockStore,
                quotaStore,
                replicationStore,
                authorizer,
                cancellationToken),
            S3ObjectOp objectOp => DispatchObjectAsync(
                context,
                objectOp,
                store,
                objectLockStore,
                storageClassPolicy,
                replicationStore,
                consoleStore,
                authorizer,
                cancellationToken)
        };
    }

    private static Task DispatchBucketAsync(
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
        S3RequestParser.ValidateBucketName(operation.BucketName);
        return S3BucketEndpoint.HandleAsync(
            context,
            operation,
            region,
            store,
            encryptionStore,
            iamStore,
            objectLockStore,
            quotaStore,
            replicationStore,
            authorizer,
            cancellationToken);
    }

    private static Task DispatchObjectAsync(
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
        S3RequestParser.ValidateBucketName(operation.BucketName);
        S3RequestParser.ValidateObjectKey(operation.Key);
        return S3ObjectEndpoint.HandleAsync(
            context,
            operation,
            store,
            objectLockStore,
            storageClassPolicy,
            replicationStore,
            consoleStore,
            authorizer,
            cancellationToken);
    }

    private static async Task ListBucketsAsync(
        HttpContext context,
        IObjectStore store,
        S3RequestAuthorizer authorizer,
        CancellationToken cancellationToken)
    {
        await authorizer.AuthorizeAsync(context, S3Actions.ListAllMyBuckets, null, null, requireAuthenticated: true, cancellationToken);
        var buckets = await store.ListBucketsAsync(cancellationToken);
        if (!string.IsNullOrWhiteSpace(authorizer.CurrentTenantId))
        {
            var tenantId = authorizer.CurrentTenantId;
            buckets = buckets
                .Where(bucket => string.Equals(bucket.TenantId, tenantId, StringComparison.Ordinal))
                .ToArray();
        }

        await S3ResponseWriter.WriteXmlAsync(context, StatusCodes.Status200OK, S3Xml.ListBuckets(buckets), cancellationToken);
    }
}
