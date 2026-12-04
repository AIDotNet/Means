using Means.Protocol.S3;

namespace Means.Endpoints.S3;

/// <summary>
/// C# 15 closed hierarchy modeling every S3 HTTP request classified once from HTTP method,
/// resolved <see cref="S3Address"/>, query subresources, and copy headers.
/// Unifies routing, listing metrics, and structured request logging via exhaustive pattern matching.
/// </summary>
internal closed record class S3Operation
{
    public bool IsListOperation => this switch
    {
        ListBucketsOp => true,
        ListMultipartUploadsOp => true,
        ListObjectVersionsOp => true,
        ListObjectsOp => true,
        ListPartsOp => true,
        _ => false
    };

    public string ToLogOperationName(string method) => this switch
    {
        ListBucketsOp => "ListBuckets",
        UnsupportedServiceOp => "S3Service" + method,
        S3CorsPreflightOp => "CorsPreflight",
        S3BucketPolicyOp => method switch
        {
            "GET" => "GetBucketPolicy",
            "PUT" => "PutBucketPolicy",
            "DELETE" => "DeleteBucketPolicy",
            _ => "BucketPolicy" + method
        },
        S3BucketOp bucketOp => bucketOp switch
        {
            BucketObjectLockOp => HttpMethods.IsPut(method) ? "PutObjectLockConfiguration" : "GetObjectLockConfiguration",
            BucketVersioningOp => HttpMethods.IsPut(method) ? "PutBucketVersioning" : "GetBucketVersioning",
            BucketEncryptionOp => method switch
            {
                "GET" => "GetBucketEncryption",
                "PUT" => "PutBucketEncryption",
                "DELETE" => "DeleteBucketEncryption",
                _ => "BucketEncryption" + method
            },
            BucketLifecycleOp => method switch
            {
                "GET" => "GetBucketLifecycle",
                "PUT" => "PutBucketLifecycle",
                "DELETE" => "DeleteBucketLifecycle",
                _ => "BucketLifecycle" + method
            },
            BucketReplicationOp => method switch
            {
                "GET" => "GetBucketReplication",
                "PUT" => "PutBucketReplication",
                "DELETE" => "DeleteBucketReplication",
                _ => "BucketReplication" + method
            },
            BucketCorsOp => method switch
            {
                "GET" => "GetBucketCors",
                "PUT" => "PutBucketCors",
                "DELETE" => "DeleteBucketCors",
                _ => "BucketCors" + method
            },
            BucketNotificationOp => HttpMethods.IsPut(method) ? "PutBucketNotification" : "GetBucketNotification",
            BucketLocationOp => "GetBucketLocation",
            BucketAclOp => "GetBucketAcl",
            DeleteObjectsOp => HttpMethods.IsPost(method) ? "DeleteObjects" : "S3Bucket" + method,
            UnsupportedBucketSubresourceOp => "S3Bucket" + method,
            CreateBucketOp => "CreateBucket",
            HeadBucketOp => "HeadBucket",
            DeleteBucketOp => "DeleteBucket",
            ListMultipartUploadsOp => "ListMultipartUploads",
            ListObjectVersionsOp => "ListObjectVersions",
            ListObjectsOp list => list.IsV2 ? "ListObjectsV2" : "ListObjects",
            UnsupportedBucketOp => "S3Bucket" + method
        },
        S3ObjectOp objectOp => objectOp switch
        {
            ObjectRetentionOp => HttpMethods.IsPut(method) ? "PutObjectRetention" : "GetObjectRetention",
            ObjectLegalHoldOp => HttpMethods.IsPut(method) ? "PutObjectLegalHold" : "GetObjectLegalHold",
            ObjectTaggingOp => method switch
            {
                "GET" => "GetObjectTagging",
                "PUT" => "PutObjectTagging",
                "DELETE" => "DeleteObjectTagging",
                _ => "ObjectTagging" + method
            },
            ObjectAclOp => "S3Object" + method,
            UnsupportedObjectSubresourceOp => "S3Object" + method,
            InitiateMultipartUploadOp => "CreateMultipartUpload",
            UploadPartCopyOp => "UploadPartCopy",
            UploadPartOp => "UploadPart",
            CompleteMultipartUploadOp => "CompleteMultipartUpload",
            ListPartsOp => "ListParts",
            AbortMultipartUploadOp => "AbortMultipartUpload",
            CopyObjectOp => "CopyObject",
            PutObjectOp => "PutObject",
            GetObjectOp get => get.HeadOnly ? "HeadObject" : "GetObject",
            DeleteObjectOp => "DeleteObject",
            UnsupportedObjectOp => "S3Object" + method
        }
    };
}

internal sealed record ListBucketsOp : S3Operation;
internal sealed record UnsupportedServiceOp : S3Operation;
internal sealed record S3CorsPreflightOp(string BucketName) : S3Operation;
internal sealed record S3BucketPolicyOp(string BucketName) : S3Operation;

internal closed record class S3BucketOp(string BucketName) : S3Operation;
internal sealed record BucketObjectLockOp(string BucketName) : S3BucketOp(BucketName);
internal sealed record BucketVersioningOp(string BucketName) : S3BucketOp(BucketName);
internal sealed record BucketEncryptionOp(string BucketName) : S3BucketOp(BucketName);
internal sealed record BucketLifecycleOp(string BucketName) : S3BucketOp(BucketName);
internal sealed record BucketReplicationOp(string BucketName) : S3BucketOp(BucketName);
internal sealed record BucketCorsOp(string BucketName) : S3BucketOp(BucketName);
internal sealed record BucketNotificationOp(string BucketName) : S3BucketOp(BucketName);
internal sealed record BucketLocationOp(string BucketName) : S3BucketOp(BucketName);
internal sealed record BucketAclOp(string BucketName) : S3BucketOp(BucketName);
internal sealed record DeleteObjectsOp(string BucketName) : S3BucketOp(BucketName);
internal sealed record UnsupportedBucketSubresourceOp(string BucketName, string Subresource) : S3BucketOp(BucketName);
internal sealed record CreateBucketOp(string BucketName) : S3BucketOp(BucketName);
internal sealed record HeadBucketOp(string BucketName) : S3BucketOp(BucketName);
internal sealed record DeleteBucketOp(string BucketName) : S3BucketOp(BucketName);
internal sealed record ListMultipartUploadsOp(string BucketName) : S3BucketOp(BucketName);
internal sealed record ListObjectVersionsOp(string BucketName) : S3BucketOp(BucketName);
internal sealed record ListObjectsOp(string BucketName, bool IsV2) : S3BucketOp(BucketName);
internal sealed record UnsupportedBucketOp(string BucketName) : S3BucketOp(BucketName);

internal closed record class S3ObjectOp(string BucketName, string Key) : S3Operation;
internal sealed record ObjectRetentionOp(string BucketName, string Key) : S3ObjectOp(BucketName, Key);
internal sealed record ObjectLegalHoldOp(string BucketName, string Key) : S3ObjectOp(BucketName, Key);
internal sealed record ObjectTaggingOp(string BucketName, string Key) : S3ObjectOp(BucketName, Key);
internal sealed record ObjectAclOp(string BucketName, string Key) : S3ObjectOp(BucketName, Key);
internal sealed record UnsupportedObjectSubresourceOp(string BucketName, string Key, string Subresource) : S3ObjectOp(BucketName, Key);
internal sealed record InitiateMultipartUploadOp(string BucketName, string Key) : S3ObjectOp(BucketName, Key);
internal sealed record UploadPartCopyOp(string BucketName, string Key) : S3ObjectOp(BucketName, Key);
internal sealed record UploadPartOp(string BucketName, string Key) : S3ObjectOp(BucketName, Key);
internal sealed record CompleteMultipartUploadOp(string BucketName, string Key) : S3ObjectOp(BucketName, Key);
internal sealed record ListPartsOp(string BucketName, string Key) : S3ObjectOp(BucketName, Key);
internal sealed record AbortMultipartUploadOp(string BucketName, string Key) : S3ObjectOp(BucketName, Key);
internal sealed record CopyObjectOp(string BucketName, string Key) : S3ObjectOp(BucketName, Key);
internal sealed record PutObjectOp(string BucketName, string Key) : S3ObjectOp(BucketName, Key);
internal sealed record GetObjectOp(string BucketName, string Key, bool HeadOnly) : S3ObjectOp(BucketName, Key);
internal sealed record DeleteObjectOp(string BucketName, string Key) : S3ObjectOp(BucketName, Key);
internal sealed record UnsupportedObjectOp(string BucketName, string Key) : S3ObjectOp(BucketName, Key);

internal static class S3OperationResolver
{
    private static readonly string[] UnsupportedBucketSubresources =
    [
        "accelerate",
        "analytics",
        "intelligent-tiering",
        "inventory",
        "logging",
        "metrics",
        "ownershipControls",
        "publicAccessBlock",
        "requestPayment",
        "tagging",
        "website"
    ];

    private static readonly string[] UnsupportedObjectSubresources =
    [
        "attributes",
        "restore",
        "select",
        "torrent"
    ];

    public static S3Operation Resolve(HttpContext context, S3Address address)
    {
        var method = context.Request.Method;
        var query = context.Request.Query;

        return address switch
        {
            S3ServiceAddress => HttpMethods.IsGet(method)
                ? new ListBucketsOp()
                : new UnsupportedServiceOp(),

            S3BucketAddress bucket => ResolveBucket(method, query, bucket.BucketName),

            S3ObjectAddress obj => ResolveObject(context, method, query, obj.BucketName, obj.ObjectKey)
        };
    }

    private static S3Operation ResolveBucket(string method, IQueryCollection query, string bucketName)
    {
        if (HttpMethods.IsOptions(method))
        {
            return new S3CorsPreflightOp(bucketName);
        }

        if (query.ContainsKey("policy"))
        {
            return new S3BucketPolicyOp(bucketName);
        }

        if (query.ContainsKey("object-lock"))
        {
            return new BucketObjectLockOp(bucketName);
        }

        if (query.ContainsKey("versioning"))
        {
            return new BucketVersioningOp(bucketName);
        }

        if (query.ContainsKey("encryption"))
        {
            return new BucketEncryptionOp(bucketName);
        }

        if (query.ContainsKey("lifecycle"))
        {
            return new BucketLifecycleOp(bucketName);
        }

        if (query.ContainsKey("replication"))
        {
            return new BucketReplicationOp(bucketName);
        }

        if (query.ContainsKey("cors"))
        {
            return new BucketCorsOp(bucketName);
        }

        if (query.ContainsKey("notification"))
        {
            return new BucketNotificationOp(bucketName);
        }

        if (query.ContainsKey("location"))
        {
            return new BucketLocationOp(bucketName);
        }

        if (query.ContainsKey("acl"))
        {
            return new BucketAclOp(bucketName);
        }

        if (query.ContainsKey("delete"))
        {
            return new DeleteObjectsOp(bucketName);
        }

        var unsupported = UnsupportedBucketSubresources.FirstOrDefault(query.ContainsKey);
        if (unsupported is not null)
        {
            return new UnsupportedBucketSubresourceOp(bucketName, unsupported);
        }

        if (HttpMethods.IsPut(method))
        {
            return new CreateBucketOp(bucketName);
        }

        if (HttpMethods.IsHead(method))
        {
            return new HeadBucketOp(bucketName);
        }

        if (HttpMethods.IsDelete(method))
        {
            return new DeleteBucketOp(bucketName);
        }

        if (HttpMethods.IsGet(method) && query.ContainsKey("uploads"))
        {
            return new ListMultipartUploadsOp(bucketName);
        }

        if (HttpMethods.IsGet(method) && query.ContainsKey("versions"))
        {
            return new ListObjectVersionsOp(bucketName);
        }

        if (HttpMethods.IsGet(method))
        {
            return new ListObjectsOp(bucketName, string.Equals(query["list-type"].ToString(), "2", StringComparison.Ordinal));
        }

        return new UnsupportedBucketOp(bucketName);
    }

    private static S3Operation ResolveObject(
        HttpContext context,
        string method,
        IQueryCollection query,
        string bucketName,
        string key)
    {
        if (HttpMethods.IsOptions(method))
        {
            return new S3CorsPreflightOp(bucketName);
        }

        if (query.ContainsKey("policy"))
        {
            return new S3BucketPolicyOp(bucketName);
        }

        if (query.ContainsKey("retention"))
        {
            return new ObjectRetentionOp(bucketName, key);
        }

        if (query.ContainsKey("legal-hold"))
        {
            return new ObjectLegalHoldOp(bucketName, key);
        }

        if (query.ContainsKey("tagging"))
        {
            return new ObjectTaggingOp(bucketName, key);
        }

        if (query.ContainsKey("acl"))
        {
            return new ObjectAclOp(bucketName, key);
        }

        var unsupported = UnsupportedObjectSubresources.FirstOrDefault(query.ContainsKey);
        if (unsupported is not null)
        {
            return new UnsupportedObjectSubresourceOp(bucketName, key, unsupported);
        }

        if (HttpMethods.IsPost(method) && query.ContainsKey("uploads"))
        {
            return new InitiateMultipartUploadOp(bucketName, key);
        }

        if (query.ContainsKey("uploadId"))
        {
            if (HttpMethods.IsPut(method))
            {
                return context.Request.Headers.ContainsKey("x-amz-copy-source")
                    ? new UploadPartCopyOp(bucketName, key)
                    : new UploadPartOp(bucketName, key);
            }

            if (HttpMethods.IsPost(method))
            {
                return new CompleteMultipartUploadOp(bucketName, key);
            }

            if (HttpMethods.IsGet(method))
            {
                return new ListPartsOp(bucketName, key);
            }

            if (HttpMethods.IsDelete(method))
            {
                return new AbortMultipartUploadOp(bucketName, key);
            }
        }

        if (HttpMethods.IsPut(method))
        {
            return context.Request.Headers.ContainsKey("x-amz-copy-source")
                ? new CopyObjectOp(bucketName, key)
                : new PutObjectOp(bucketName, key);
        }

        if (HttpMethods.IsGet(method))
        {
            return new GetObjectOp(bucketName, key, HeadOnly: false);
        }

        if (HttpMethods.IsHead(method))
        {
            return new GetObjectOp(bucketName, key, HeadOnly: true);
        }

        if (HttpMethods.IsDelete(method))
        {
            return new DeleteObjectOp(bucketName, key);
        }

        return new UnsupportedObjectOp(bucketName, key);
    }
}
