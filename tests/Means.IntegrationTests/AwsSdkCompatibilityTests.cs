using System.Net;
using System.Security.Cryptography;
using System.Text;
using Amazon.S3;
using Amazon.S3.Model;
using Amazon.S3.Util;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using S3LifecycleRule = Amazon.S3.Model.LifecycleRule;
using S3ObjectLockConfiguration = Amazon.S3.Model.ObjectLockConfiguration;
using S3ObjectLockRule = Amazon.S3.Model.ObjectLockRule;
using S3Protocol = Amazon.S3.Protocol;

namespace Means.IntegrationTests;

/// <summary>
/// End-to-end compatibility suite using the official AWS SDK for .NET (AWSSDK.S3)
/// over real TCP/HTTP against a live Kestrel-hosted Means instance.
/// </summary>
public sealed class AwsSdkCompatibilityTests(AwsSdkCompatibilityTests.KestrelMeansFixture fixture)
    : IClassFixture<AwsSdkCompatibilityTests.KestrelMeansFixture>
{
    private const string AccessKey = "meansadmin";
    private const string SecretKey = "meansadminsecret";
    private const string Region = "us-east-1";

    private AmazonS3Client CreateS3Client() => fixture.CreateS3Client();

    [Fact]
    public async Task BucketLifecyclePutEnsureLocationListAclAndDelete()
    {
        using var s3 = CreateS3Client();
        var bucket = NewBucketName("lifecycle");

        // EnsureBucketExists before creation -> false.
        Assert.False(await AmazonS3Util.DoesS3BucketExistV2Async(s3, bucket));

        // PutBucketAsync
        var putResponse = await s3.PutBucketAsync(new PutBucketRequest
        {
            BucketName = bucket
        });
        Assert.Equal(HttpStatusCode.OK, putResponse.HttpStatusCode);

        // EnsureBucketExists after creation -> true.
        Assert.True(await AmazonS3Util.DoesS3BucketExistV2Async(s3, bucket));

        // GetBucketLocationAsync
        var location = await s3.GetBucketLocationAsync(new GetBucketLocationRequest
        {
            BucketName = bucket
        });
        Assert.Equal(HttpStatusCode.OK, location.HttpStatusCode);

        // ListBucketsAsync
        var list = await s3.ListBucketsAsync();
        Assert.Equal(HttpStatusCode.OK, list.HttpStatusCode);
        Assert.Contains(list.Buckets, b => b.BucketName == bucket);

        // GetBucketAclAsync
        var acl = await s3.GetBucketAclAsync(new GetBucketAclRequest
        {
            BucketName = bucket
        });
        Assert.Equal(HttpStatusCode.OK, acl.HttpStatusCode);
        Assert.NotNull(acl.Owner);

        // DeleteBucketAsync
        var delete = await s3.DeleteBucketAsync(new DeleteBucketRequest
        {
            BucketName = bucket
        });
        Assert.Equal(HttpStatusCode.NoContent, delete.HttpStatusCode);

        Assert.False(await AmazonS3Util.DoesS3BucketExistV2Async(s3, bucket));
    }

    [Fact]
    public async Task ObjectCrudStreamingRangeConditionalsAndCopyDirectives()
    {
        using var s3 = CreateS3Client();
        var bucket = NewBucketName("crud");
        await s3.PutBucketAsync(bucket);

        // 1. Small text object with custom metadata and content-type.
        const string smallText = "Hello from official AWSSDK.S3 over real Kestrel TCP!";
        var smallPut = new PutObjectRequest
        {
            BucketName = bucket,
            Key = "docs/small.txt",
            ContentBody = smallText,
            ContentType = "text/plain; charset=utf-8"
        };
        smallPut.Metadata["author"] = "means-matrix";
        smallPut.Metadata["suite"] = "awssdk-v4";
        var smallPutResp = await s3.PutObjectAsync(smallPut);
        Assert.Equal(HttpStatusCode.OK, smallPutResp.HttpStatusCode);
        Assert.False(string.IsNullOrWhiteSpace(smallPutResp.ETag));

        using (var getResp = await s3.GetObjectAsync(bucket, "docs/small.txt"))
        using (var reader = new StreamReader(getResp.ResponseStream, Encoding.UTF8))
        {
            Assert.Equal(HttpStatusCode.OK, getResp.HttpStatusCode);
            Assert.Equal(smallText, await reader.ReadToEndAsync());
            Assert.Equal("means-matrix", getResp.Metadata["x-amz-meta-author"]);
            Assert.Equal("awssdk-v4", getResp.Metadata["x-amz-meta-suite"]);
            Assert.Equal(smallPutResp.ETag, getResp.ETag);
        }

        // HEAD (GetObjectMetadataAsync)
        var meta = await s3.GetObjectMetadataAsync(bucket, "docs/small.txt");
        Assert.Equal(HttpStatusCode.OK, meta.HttpStatusCode);
        Assert.Equal(Encoding.UTF8.GetByteCount(smallText), meta.ContentLength);
        Assert.Equal(smallPutResp.ETag, meta.ETag);
        Assert.Equal("means-matrix", meta.Metadata["x-amz-meta-author"]);

        // 2. Empty (0-byte) object.
        var emptyPut = await s3.PutObjectAsync(new PutObjectRequest
        {
            BucketName = bucket,
            Key = "empty.bin",
            InputStream = new MemoryStream(Array.Empty<byte>()),
            ContentType = "application/octet-stream"
        });
        Assert.Equal(HttpStatusCode.OK, emptyPut.HttpStatusCode);
        using (var emptyGet = await s3.GetObjectAsync(bucket, "empty.bin"))
        {
            var emptyBytes = await ReadAllBytesAsync(emptyGet.ResponseStream);
            Assert.Empty(emptyBytes);
        }

        // 3. Binary object covering all 256 byte values.
        var binaryData = new byte[4096];
        for (var i = 0; i < binaryData.Length; i++)
        {
            binaryData[i] = (byte)(i & 0xFF);
        }

        await s3.PutObjectAsync(new PutObjectRequest
        {
            BucketName = bucket,
            Key = "bin/pattern.dat",
            InputStream = new MemoryStream(binaryData),
            ContentType = "application/octet-stream"
        });
        using (var binGet = await s3.GetObjectAsync(bucket, "bin/pattern.dat"))
        {
            var downloaded = await ReadAllBytesAsync(binGet.ResponseStream);
            Assert.Equal(binaryData, downloaded);
        }

        // 4. Large object (> 256 KiB) exercising streaming/chunked upload & download.
        var largeData = new byte[384 * 1024 + 137];
        RandomNumberGenerator.Fill(largeData);
        var expectedLargeMd5 = Convert.ToHexString(MD5.HashData(largeData)).ToLowerInvariant();
        var largePut = await s3.PutObjectAsync(new PutObjectRequest
        {
            BucketName = bucket,
            Key = "large/blob.bin",
            InputStream = new MemoryStream(largeData),
            ContentType = "application/octet-stream"
        });
        Assert.Equal(HttpStatusCode.OK, largePut.HttpStatusCode);
        Assert.Equal($"\"{expectedLargeMd5}\"", largePut.ETag);

        using (var largeGet = await s3.GetObjectAsync(bucket, "large/blob.bin"))
        {
            var downloaded = await ReadAllBytesAsync(largeGet.ResponseStream);
            Assert.Equal(largeData, downloaded);
        }

        // 5. Range GET (ByteRange).
        using (var rangeGet = await s3.GetObjectAsync(new GetObjectRequest
        {
            BucketName = bucket,
            Key = "large/blob.bin",
            ByteRange = new ByteRange(1024, 2047)
        }))
        {
            Assert.Equal(HttpStatusCode.PartialContent, rangeGet.HttpStatusCode);
            var slice = await ReadAllBytesAsync(rangeGet.ResponseStream);
            Assert.Equal(1024, slice.Length);
            Assert.Equal(largeData[1024..2048], slice);
        }

        // 6. Conditional GET: If-Match & If-None-Match.
        using (var ifMatchOk = await s3.GetObjectAsync(new GetObjectRequest
        {
            BucketName = bucket,
            Key = "docs/small.txt",
            EtagToMatch = smallPutResp.ETag
        }))
        {
            Assert.Equal(HttpStatusCode.OK, ifMatchOk.HttpStatusCode);
        }

        var ifMatchFail = await Assert.ThrowsAsync<AmazonS3Exception>(() =>
            s3.GetObjectAsync(new GetObjectRequest
            {
                BucketName = bucket,
                Key = "docs/small.txt",
                EtagToMatch = "\"00000000000000000000000000000000\""
            }));
        Assert.Equal(HttpStatusCode.PreconditionFailed, ifMatchFail.StatusCode);

        var ifNoneMatchHit = await Assert.ThrowsAsync<AmazonS3Exception>(() =>
            s3.GetObjectAsync(new GetObjectRequest
            {
                BucketName = bucket,
                Key = "docs/small.txt",
                EtagToNotMatch = smallPutResp.ETag
            }));
        Assert.Equal(HttpStatusCode.NotModified, ifNoneMatchHit.StatusCode);

        using (var ifNoneMatchMiss = await s3.GetObjectAsync(new GetObjectRequest
        {
            BucketName = bucket,
            Key = "docs/small.txt",
            EtagToNotMatch = "\"ffffffffffffffffffffffffffffffff\""
        }))
        {
            Assert.Equal(HttpStatusCode.OK, ifNoneMatchMiss.HttpStatusCode);
        }

        // 7. CopyObjectAsync with COPY directive (preserves metadata).
        var copyPreserve = await s3.CopyObjectAsync(new CopyObjectRequest
        {
            SourceBucket = bucket,
            SourceKey = "docs/small.txt",
            DestinationBucket = bucket,
            DestinationKey = "copies/preserved.txt",
            MetadataDirective = S3MetadataDirective.COPY
        });
        Assert.Equal(HttpStatusCode.OK, copyPreserve.HttpStatusCode);

        var preservedMeta = await s3.GetObjectMetadataAsync(bucket, "copies/preserved.txt");
        Assert.Equal("means-matrix", preservedMeta.Metadata["x-amz-meta-author"]);
        Assert.Equal("awssdk-v4", preservedMeta.Metadata["x-amz-meta-suite"]);

        // 8. CopyObjectAsync with REPLACE directive (replaces metadata and content-type).
        var replaceReq = new CopyObjectRequest
        {
            SourceBucket = bucket,
            SourceKey = "docs/small.txt",
            DestinationBucket = bucket,
            DestinationKey = "copies/replaced.json",
            MetadataDirective = S3MetadataDirective.REPLACE,
            ContentType = "application/json"
        };
        replaceReq.Metadata["replaced"] = "yes";
        var copyReplace = await s3.CopyObjectAsync(replaceReq);
        Assert.Equal(HttpStatusCode.OK, copyReplace.HttpStatusCode);

        var replacedMeta = await s3.GetObjectMetadataAsync(bucket, "copies/replaced.json");
        Assert.Equal("application/json", replacedMeta.Headers.ContentType);
        Assert.Equal("yes", replacedMeta.Metadata["x-amz-meta-replaced"]);
        Assert.Null(replacedMeta.Metadata["x-amz-meta-author"]);
    }

    [Fact]
    public async Task ListingsV1V2PaginationAndVersions()
    {
        using var s3 = CreateS3Client();
        var bucket = NewBucketName("listings");
        await s3.PutBucketAsync(bucket);
        await s3.PutBucketVersioningAsync(new PutBucketVersioningRequest
        {
            BucketName = bucket,
            VersioningConfig = new S3BucketVersioningConfig { Status = VersionStatus.Enabled }
        });

        var keys = new[]
        {
            "a/1.txt",
            "a/2.txt",
            "a/sub/3.txt",
            "b/1.txt",
            "root-1.txt",
            "root-2.txt",
            "root-3.txt"
        };
        foreach (var key in keys)
        {
            await s3.PutObjectAsync(new PutObjectRequest
            {
                BucketName = bucket,
                Key = key,
                ContentBody = $"content:{key}"
            });
        }

        // Create a second version and a delete marker for ListVersionsAsync verification.
        await s3.PutObjectAsync(new PutObjectRequest
        {
            BucketName = bucket,
            Key = "root-1.txt",
            ContentBody = "content:root-1-v2"
        });
        await s3.DeleteObjectAsync(bucket, "root-2.txt");

        // ListObjectsAsync (v1) with delimiter.
        var v1Root = await s3.ListObjectsAsync(new ListObjectsRequest
        {
            BucketName = bucket,
            Delimiter = "/"
        });
        Assert.Equal(HttpStatusCode.OK, v1Root.HttpStatusCode);
        Assert.Contains("a/", v1Root.CommonPrefixes);
        Assert.Contains("b/", v1Root.CommonPrefixes);
        Assert.Contains(v1Root.S3Objects, o => o.Key == "root-1.txt");
        Assert.DoesNotContain(v1Root.S3Objects, o => o.Key == "root-2.txt");

        // ListObjectsAsync (v1) pagination with marker.
        var v1Page1 = await s3.ListObjectsAsync(new ListObjectsRequest
        {
            BucketName = bucket,
            Prefix = "a/",
            MaxKeys = 2
        });
        Assert.Equal(2, v1Page1.S3Objects.Count);
        Assert.True(v1Page1.IsTruncated);
        var marker = !string.IsNullOrEmpty(v1Page1.NextMarker)
            ? v1Page1.NextMarker
            : v1Page1.S3Objects[^1].Key;

        var v1Page2 = await s3.ListObjectsAsync(new ListObjectsRequest
        {
            BucketName = bucket,
            Prefix = "a/",
            Marker = marker,
            MaxKeys = 2
        });
        Assert.Single(v1Page2.S3Objects);
        Assert.False(v1Page2.IsTruncated);
        Assert.Equal("a/sub/3.txt", v1Page2.S3Objects[0].Key);

        // ListObjectsV2Async with prefix + delimiter.
        var v2Delim = await s3.ListObjectsV2Async(new ListObjectsV2Request
        {
            BucketName = bucket,
            Prefix = "a/",
            Delimiter = "/"
        });
        Assert.Equal(2, v2Delim.S3Objects.Count);
        Assert.Contains("a/sub/", v2Delim.CommonPrefixes);

        // ListObjectsV2Async with MaxKeys pagination across all remaining live keys (6 keys total).
        var collected = new List<string>();
        string? continuationToken = null;
        do
        {
            var page = await s3.ListObjectsV2Async(new ListObjectsV2Request
            {
                BucketName = bucket,
                MaxKeys = 2,
                ContinuationToken = continuationToken
            });
            collected.AddRange(page.S3Objects.Select(o => o.Key));
            continuationToken = page.IsTruncated == true ? page.NextContinuationToken : null;
        }
        while (continuationToken is not null);

        Assert.Equal(6, collected.Count);
        Assert.Equal(
            new[] { "a/1.txt", "a/2.txt", "a/sub/3.txt", "b/1.txt", "root-1.txt", "root-3.txt" },
            collected);

        // ListObjectsV2Async with StartAfter.
        var v2StartAfter = await s3.ListObjectsV2Async(new ListObjectsV2Request
        {
            BucketName = bucket,
            StartAfter = "b/1.txt"
        });
        Assert.Equal(new[] { "root-1.txt", "root-3.txt" }, v2StartAfter.S3Objects.Select(o => o.Key).ToArray());

        // ListVersionsAsync includes both versions of root-1.txt and the delete marker for root-2.txt.
        var versions = await s3.ListVersionsAsync(new ListVersionsRequest
        {
            BucketName = bucket,
            Prefix = "root-"
        });
        Assert.Equal(HttpStatusCode.OK, versions.HttpStatusCode);
        Assert.Equal(2, versions.Versions.Count(v => v.Key == "root-1.txt" && v.IsDeleteMarker != true));
        Assert.Single(versions.Versions, v => v.Key == "root-2.txt" && v.IsDeleteMarker == true);
    }

    [Fact]
    public async Task MultipartUploadCopyPartListCompleteAndAbort()
    {
        using var s3 = CreateS3Client();
        var bucket = NewBucketName("multipart");
        await s3.PutBucketAsync(bucket);

        // Seed a source object for CopyPartAsync (UploadPartCopy).
        var copySourceBytes = Encoding.UTF8.GetBytes("0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz");
        await s3.PutObjectAsync(new PutObjectRequest
        {
            BucketName = bucket,
            Key = "seed/source.bin",
            InputStream = new MemoryStream(copySourceBytes)
        });

        // 1. InitiateMultipartUploadAsync
        var initReq = new InitiateMultipartUploadRequest
        {
            BucketName = bucket,
            Key = "assembled/output.bin",
            ContentType = "application/octet-stream"
        };
        initReq.Metadata["origin"] = "multipart-matrix";
        var init = await s3.InitiateMultipartUploadAsync(initReq);
        Assert.Equal(HttpStatusCode.OK, init.HttpStatusCode);
        Assert.False(string.IsNullOrWhiteSpace(init.UploadId));

        // 2. UploadPartAsync (part 1 - S3 requires >= 5 MiB for non-final multipart parts)
        var part1Bytes = new byte[5 * 1024 * 1024];
        RandomNumberGenerator.Fill(part1Bytes);
        var part1 = await s3.UploadPartAsync(new UploadPartRequest
        {
            BucketName = bucket,
            Key = "assembled/output.bin",
            UploadId = init.UploadId,
            PartNumber = 1,
            InputStream = new MemoryStream(part1Bytes),
            PartSize = part1Bytes.Length
        });
        Assert.Equal(HttpStatusCode.OK, part1.HttpStatusCode);
        Assert.False(string.IsNullOrWhiteSpace(part1.ETag));

        // 3. CopyPartAsync (part 2, using byte range from seed/source.bin)
        var part2Copy = await s3.CopyPartAsync(new CopyPartRequest
        {
            SourceBucket = bucket,
            SourceKey = "seed/source.bin",
            DestinationBucket = bucket,
            DestinationKey = "assembled/output.bin",
            UploadId = init.UploadId,
            PartNumber = 2,
            FirstByte = 10,
            LastByte = 35 // "ABCDEFGHIJKLMNOPQRSTUVWXYZ" (26 bytes)
        });
        Assert.Equal(HttpStatusCode.OK, part2Copy.HttpStatusCode);
        Assert.False(string.IsNullOrWhiteSpace(part2Copy.ETag));

        // 4. ListPartsAsync
        var listedParts = await s3.ListPartsAsync(new ListPartsRequest
        {
            BucketName = bucket,
            Key = "assembled/output.bin",
            UploadId = init.UploadId
        });
        Assert.Equal(HttpStatusCode.OK, listedParts.HttpStatusCode);
        Assert.Equal(2, listedParts.Parts.Count);
        Assert.Equal(part1Bytes.Length, listedParts.Parts[0].Size);
        Assert.Equal(26, listedParts.Parts[1].Size);

        // 5. ListMultipartUploadsAsync
        var listedUploads = await s3.ListMultipartUploadsAsync(new ListMultipartUploadsRequest
        {
            BucketName = bucket
        });
        Assert.Equal(HttpStatusCode.OK, listedUploads.HttpStatusCode);
        Assert.Contains(listedUploads.MultipartUploads, u => u.UploadId == init.UploadId && u.Key == "assembled/output.bin");

        // 6. CompleteMultipartUploadAsync
        var complete = await s3.CompleteMultipartUploadAsync(new CompleteMultipartUploadRequest
        {
            BucketName = bucket,
            Key = "assembled/output.bin",
            UploadId = init.UploadId,
            PartETags =
            [
                new PartETag(1, part1.ETag),
                new PartETag(2, part2Copy.ETag)
            ]
        });
        Assert.Equal(HttpStatusCode.OK, complete.HttpStatusCode);
        Assert.False(string.IsNullOrWhiteSpace(complete.ETag));

        // Verify assembled content and metadata.
        var expectedAssembled = new byte[part1Bytes.Length + 26];
        Buffer.BlockCopy(part1Bytes, 0, expectedAssembled, 0, part1Bytes.Length);
        Buffer.BlockCopy(copySourceBytes, 10, expectedAssembled, part1Bytes.Length, 26);

        using (var downloaded = await s3.GetObjectAsync(bucket, "assembled/output.bin"))
        {
            var actual = await ReadAllBytesAsync(downloaded.ResponseStream);
            Assert.Equal(expectedAssembled, actual);
            Assert.Equal("multipart-matrix", downloaded.Metadata["x-amz-meta-origin"]);
        }

        // 7. AbortMultipartUploadAsync
        var abortedInit = await s3.InitiateMultipartUploadAsync(bucket, "assembled/aborted.bin");
        await s3.UploadPartAsync(new UploadPartRequest
        {
            BucketName = bucket,
            Key = "assembled/aborted.bin",
            UploadId = abortedInit.UploadId,
            PartNumber = 1,
            InputStream = new MemoryStream(Encoding.UTF8.GetBytes("discard-me"))
        });

        var abortResp = await s3.AbortMultipartUploadAsync(new AbortMultipartUploadRequest
        {
            BucketName = bucket,
            Key = "assembled/aborted.bin",
            UploadId = abortedInit.UploadId
        });
        Assert.Equal(HttpStatusCode.NoContent, abortResp.HttpStatusCode);

        var afterAbort = await s3.ListMultipartUploadsAsync(new ListMultipartUploadsRequest
        {
            BucketName = bucket
        });
        Assert.DoesNotContain(afterAbort.MultipartUploads ?? [], u => u.UploadId == abortedInit.UploadId);
    }

    [Fact]
    public async Task BatchDeleteQuietFalseAndQuietTrue()
    {
        using var s3 = CreateS3Client();
        var bucket = NewBucketName("batchdel");
        await s3.PutBucketAsync(bucket);

        foreach (var key in new[] { "k1.txt", "k2.txt", "k3.txt", "k4.txt" })
        {
            await s3.PutObjectAsync(new PutObjectRequest
            {
                BucketName = bucket,
                Key = key,
                ContentBody = key
            });
        }

        // Quiet = false returns deleted items.
        var verboseDelete = await s3.DeleteObjectsAsync(new DeleteObjectsRequest
        {
            BucketName = bucket,
            Quiet = false,
            Objects =
            [
                new KeyVersion { Key = "k1.txt" },
                new KeyVersion { Key = "k2.txt" }
            ]
        });
        Assert.Equal(HttpStatusCode.OK, verboseDelete.HttpStatusCode);
        Assert.Equal(2, verboseDelete.DeletedObjects.Count);
        Assert.Contains(verboseDelete.DeletedObjects, d => d.Key == "k1.txt");
        Assert.Contains(verboseDelete.DeletedObjects, d => d.Key == "k2.txt");

        // Quiet = true succeeds with no DeletedObjects entries (AWSSDK v4 leaves empty lists null by default).
        var quietDelete = await s3.DeleteObjectsAsync(new DeleteObjectsRequest
        {
            BucketName = bucket,
            Quiet = true,
            Objects =
            [
                new KeyVersion { Key = "k3.txt" },
                new KeyVersion { Key = "k4.txt" }
            ]
        });
        Assert.Equal(HttpStatusCode.OK, quietDelete.HttpStatusCode);
        Assert.True(quietDelete.DeletedObjects is null or { Count: 0 });

        var remaining = await s3.ListObjectsV2Async(new ListObjectsV2Request { BucketName = bucket });
        Assert.True(remaining.S3Objects is null or { Count: 0 });
    }

    [Fact]
    public async Task VersioningMultipleVersionsDeleteMarkersAndVersionedGetDelete()
    {
        using var s3 = CreateS3Client();
        var bucket = NewBucketName("versioning");
        await s3.PutBucketAsync(bucket);

        // Enable versioning.
        await s3.PutBucketVersioningAsync(new PutBucketVersioningRequest
        {
            BucketName = bucket,
            VersioningConfig = new S3BucketVersioningConfig { Status = VersionStatus.Enabled }
        });

        var status = await s3.GetBucketVersioningAsync(bucket);
        Assert.Equal(VersionStatus.Enabled, status.VersioningConfig.Status);

        // Put two versions of the same key.
        var v1 = await s3.PutObjectAsync(new PutObjectRequest
        {
            BucketName = bucket,
            Key = "doc.txt",
            ContentBody = "version-one"
        });
        var v2 = await s3.PutObjectAsync(new PutObjectRequest
        {
            BucketName = bucket,
            Key = "doc.txt",
            ContentBody = "version-two"
        });
        Assert.False(string.IsNullOrWhiteSpace(v1.VersionId));
        Assert.False(string.IsNullOrWhiteSpace(v2.VersionId));
        Assert.NotEqual(v1.VersionId, v2.VersionId);

        // Delete without VersionId creates a delete marker.
        var softDelete = await s3.DeleteObjectAsync(bucket, "doc.txt");
        Assert.Equal(HttpStatusCode.NoContent, softDelete.HttpStatusCode);
        Assert.Equal("true", softDelete.DeleteMarker);
        Assert.False(string.IsNullOrWhiteSpace(softDelete.VersionId));

        // Latest GET returns 404.
        var notFound = await Assert.ThrowsAnyAsync<AmazonS3Exception>(() => s3.GetObjectAsync(bucket, "doc.txt"));
        Assert.Equal(HttpStatusCode.NotFound, notFound.StatusCode);

        // GET by explicit VersionId still retrieves v1 and v2.
        using (var getV1 = await s3.GetObjectAsync(new GetObjectRequest
        {
            BucketName = bucket,
            Key = "doc.txt",
            VersionId = v1.VersionId
        }))
        using (var reader = new StreamReader(getV1.ResponseStream, Encoding.UTF8))
        {
            Assert.Equal("version-one", await reader.ReadToEndAsync());
        }

        // Delete the delete marker by VersionId -> restores v2 as current.
        await s3.DeleteObjectAsync(new DeleteObjectRequest
        {
            BucketName = bucket,
            Key = "doc.txt",
            VersionId = softDelete.VersionId
        });

        using (var restored = await s3.GetObjectAsync(bucket, "doc.txt"))
        using (var reader = new StreamReader(restored.ResponseStream, Encoding.UTF8))
        {
            Assert.Equal("version-two", await reader.ReadToEndAsync());
        }

        // Permanently delete v1 by VersionId -> GET v1 now returns 404.
        await s3.DeleteObjectAsync(new DeleteObjectRequest
        {
            BucketName = bucket,
            Key = "doc.txt",
            VersionId = v1.VersionId
        });

        var v1Gone = await Assert.ThrowsAnyAsync<AmazonS3Exception>(() => s3.GetObjectAsync(new GetObjectRequest
        {
            BucketName = bucket,
            Key = "doc.txt",
            VersionId = v1.VersionId
        }));
        Assert.Equal(HttpStatusCode.NotFound, v1Gone.StatusCode);
    }

    [Fact]
    public async Task TaggingBucketPolicyLifecycleAndCorsRoundTrip()
    {
        using var s3 = CreateS3Client();
        var bucket = NewBucketName("config");
        await s3.PutBucketAsync(bucket);
        await s3.PutObjectAsync(new PutObjectRequest
        {
            BucketName = bucket,
            Key = "tagged.txt",
            ContentBody = "hello-tags"
        });

        // 1. Object Tagging: Put / Get / Delete
        await s3.PutObjectTaggingAsync(new PutObjectTaggingRequest
        {
            BucketName = bucket,
            Key = "tagged.txt",
            Tagging = new Tagging
            {
                TagSet =
                [
                    new Tag { Key = "env", Value = "prod" },
                    new Tag { Key = "tier", Value = "hot" }
                ]
            }
        });

        var tags = await s3.GetObjectTaggingAsync(new GetObjectTaggingRequest
        {
            BucketName = bucket,
            Key = "tagged.txt"
        });
        Assert.Equal(2, tags.Tagging.Count);
        Assert.Contains(tags.Tagging, t => t.Key == "env" && t.Value == "prod");
        Assert.Contains(tags.Tagging, t => t.Key == "tier" && t.Value == "hot");

        await s3.DeleteObjectTaggingAsync(new DeleteObjectTaggingRequest
        {
            BucketName = bucket,
            Key = "tagged.txt"
        });

        var emptyTags = await s3.GetObjectTaggingAsync(new GetObjectTaggingRequest
        {
            BucketName = bucket,
            Key = "tagged.txt"
        });
        Assert.True(emptyTags.Tagging is null or { Count: 0 });

        // 2. Bucket Policy: Put / Get / Delete
        var policyJson = $$"""
            {
              "Version": "2012-10-17",
              "Statement": [
                {
                  "Sid": "AllowPublicReadLogs",
                  "Effect": "Allow",
                  "Principal": "*",
                  "Action": ["s3:GetObject"],
                  "Resource": ["arn:aws:s3:::{{bucket}}/public/*"]
                }
              ]
            }
            """;
        await s3.PutBucketPolicyAsync(new PutBucketPolicyRequest
        {
            BucketName = bucket,
            Policy = policyJson
        });

        var gotPolicy = await s3.GetBucketPolicyAsync(bucket);
        Assert.Contains("AllowPublicReadLogs", gotPolicy.Policy, StringComparison.Ordinal);

        await s3.DeleteBucketPolicyAsync(bucket);
        var noPolicy = await s3.GetBucketPolicyAsync(bucket);
        Assert.Equal(HttpStatusCode.NotFound, noPolicy.HttpStatusCode);
        Assert.Contains("NoSuchBucketPolicy", noPolicy.Policy ?? string.Empty, StringComparison.Ordinal);

        // 3. Bucket Lifecycle: Put / Get / Delete
        await s3.PutLifecycleConfigurationAsync(new PutLifecycleConfigurationRequest
        {
            BucketName = bucket,
            Configuration = new LifecycleConfiguration
            {
                Rules =
                [
                    new S3LifecycleRule
                    {
                        Id = "expire-temp",
                        Status = LifecycleRuleStatus.Enabled,
                        Filter = new LifecycleFilter
                        {
                            LifecycleFilterPredicate = new LifecyclePrefixPredicate { Prefix = "tmp/" }
                        },
                        Expiration = new LifecycleRuleExpiration { Days = 7 }
                    }
                ]
            }
        });

        var lifecycle = await s3.GetLifecycleConfigurationAsync(bucket);
        Assert.Single(lifecycle.Configuration.Rules);
        Assert.Equal("expire-temp", lifecycle.Configuration.Rules[0].Id);
        Assert.Equal(7, lifecycle.Configuration.Rules[0].Expiration.Days);

        await s3.DeleteLifecycleConfigurationAsync(bucket);
        var noLifecycle = await s3.GetLifecycleConfigurationAsync(bucket);
        Assert.Equal(HttpStatusCode.NotFound, noLifecycle.HttpStatusCode);
        Assert.True(noLifecycle.Configuration?.Rules is null or { Count: 0 });

        // 4. Bucket CORS: Put / Get / Delete
        await s3.PutCORSConfigurationAsync(new PutCORSConfigurationRequest
        {
            BucketName = bucket,
            Configuration = new CORSConfiguration
            {
                Rules =
                [
                    new CORSRule
                    {
                        Id = "web-app",
                        AllowedOrigins = ["https://app.example.com"],
                        AllowedMethods = ["GET", "PUT"],
                        AllowedHeaders = ["*"],
                        ExposeHeaders = ["ETag"],
                        MaxAgeSeconds = 600
                    }
                ]
            }
        });

        var cors = await s3.GetCORSConfigurationAsync(bucket);
        Assert.Single(cors.Configuration.Rules);
        Assert.Contains("https://app.example.com", cors.Configuration.Rules[0].AllowedOrigins);
        Assert.Contains("GET", cors.Configuration.Rules[0].AllowedMethods);
        Assert.Equal(600, cors.Configuration.Rules[0].MaxAgeSeconds);

        await s3.DeleteCORSConfigurationAsync(bucket);
        var noCors = await Assert.ThrowsAnyAsync<AmazonS3Exception>(() => s3.GetCORSConfigurationAsync(bucket));
        Assert.Equal(HttpStatusCode.NotFound, noCors.StatusCode);
    }

    [Fact]
    public async Task ServerSideEncryptionBucketConfigAndObjectAes256AndKms()
    {
        using var s3 = CreateS3Client();
        var bucket = NewBucketName("sse");
        await s3.PutBucketAsync(bucket);

        // Bucket encryption configuration: Put / Get / Delete
        await s3.PutBucketEncryptionAsync(new PutBucketEncryptionRequest
        {
            BucketName = bucket,
            ServerSideEncryptionConfiguration = new ServerSideEncryptionConfiguration
            {
                ServerSideEncryptionRules =
                [
                    new ServerSideEncryptionRule
                    {
                        ServerSideEncryptionByDefault = new ServerSideEncryptionByDefault
                        {
                            ServerSideEncryptionAlgorithm = ServerSideEncryptionMethod.AES256
                        }
                    }
                ]
            }
        });

        var gotEnc = await s3.GetBucketEncryptionAsync(new GetBucketEncryptionRequest { BucketName = bucket });
        var rule = Assert.Single(gotEnc.ServerSideEncryptionConfiguration.ServerSideEncryptionRules);
        Assert.Equal(ServerSideEncryptionMethod.AES256, rule.ServerSideEncryptionByDefault.ServerSideEncryptionAlgorithm);

        await s3.DeleteBucketEncryptionAsync(new DeleteBucketEncryptionRequest { BucketName = bucket });
        var noEnc = await s3.GetBucketEncryptionAsync(new GetBucketEncryptionRequest { BucketName = bucket });
        Assert.Equal(HttpStatusCode.NotFound, noEnc.HttpStatusCode);
        Assert.True(noEnc.ServerSideEncryptionConfiguration?.ServerSideEncryptionRules is null or { Count: 0 });

        // PutObject with explicit AES256
        const string aesPlaintext = "Encrypted with SSE-S3 AES256 via AWSSDK.S3.";
        var aesPut = await s3.PutObjectAsync(new PutObjectRequest
        {
            BucketName = bucket,
            Key = "secrets/aes.txt",
            ContentBody = aesPlaintext,
            ServerSideEncryptionMethod = ServerSideEncryptionMethod.AES256
        });
        Assert.Equal(ServerSideEncryptionMethod.AES256, aesPut.ServerSideEncryptionMethod);

        var aesMeta = await s3.GetObjectMetadataAsync(bucket, "secrets/aes.txt");
        Assert.Equal(ServerSideEncryptionMethod.AES256, aesMeta.ServerSideEncryptionMethod);

        using (var aesGet = await s3.GetObjectAsync(bucket, "secrets/aes.txt"))
        using (var reader = new StreamReader(aesGet.ResponseStream, Encoding.UTF8))
        {
            Assert.Equal(ServerSideEncryptionMethod.AES256, aesGet.ServerSideEncryptionMethod);
            Assert.Equal(aesPlaintext, await reader.ReadToEndAsync());
        }

        // PutObject with explicit AWSKMS
        const string kmsPlaintext = "Encrypted with SSE-KMS via AWSSDK.S3.";
        const string kmsKeyId = "arn:aws:kms:us-east-1:123456789012:key/compat-matrix-key";
        var kmsPut = await s3.PutObjectAsync(new PutObjectRequest
        {
            BucketName = bucket,
            Key = "secrets/kms.txt",
            ContentBody = kmsPlaintext,
            ServerSideEncryptionMethod = ServerSideEncryptionMethod.AWSKMS,
            ServerSideEncryptionKeyManagementServiceKeyId = kmsKeyId
        });
        Assert.Equal(ServerSideEncryptionMethod.AWSKMS, kmsPut.ServerSideEncryptionMethod);
        Assert.Equal(kmsKeyId, kmsPut.ServerSideEncryptionKeyManagementServiceKeyId);

        var kmsMeta = await s3.GetObjectMetadataAsync(bucket, "secrets/kms.txt");
        Assert.Equal(ServerSideEncryptionMethod.AWSKMS, kmsMeta.ServerSideEncryptionMethod);
        Assert.Equal(kmsKeyId, kmsMeta.ServerSideEncryptionKeyManagementServiceKeyId);

        using (var kmsGet = await s3.GetObjectAsync(bucket, "secrets/kms.txt"))
        using (var reader = new StreamReader(kmsGet.ResponseStream, Encoding.UTF8))
        {
            Assert.Equal(ServerSideEncryptionMethod.AWSKMS, kmsGet.ServerSideEncryptionMethod);
            Assert.Equal(kmsKeyId, kmsGet.ServerSideEncryptionKeyManagementServiceKeyId);
            Assert.Equal(kmsPlaintext, await reader.ReadToEndAsync());
        }
    }

    [Fact]
    public async Task ObjectLockRetentionLegalHoldAndGovernanceBypass()
    {
        using var s3 = CreateS3Client();
        var bucket = NewBucketName("objlock");

        // Create bucket with Object Lock enabled.
        await s3.PutBucketAsync(new PutBucketRequest
        {
            BucketName = bucket,
            ObjectLockEnabledForBucket = true
        });

        // Put & Get Object Lock default configuration.
        await s3.PutObjectLockConfigurationAsync(new PutObjectLockConfigurationRequest
        {
            BucketName = bucket,
            ObjectLockConfiguration = new S3ObjectLockConfiguration
            {
                ObjectLockEnabled = ObjectLockEnabled.Enabled,
                Rule = new S3ObjectLockRule
                {
                    DefaultRetention = new DefaultRetention
                    {
                        Mode = ObjectLockRetentionMode.Governance,
                        Days = 3
                    }
                }
            }
        });

        var lockConfig = await s3.GetObjectLockConfigurationAsync(new GetObjectLockConfigurationRequest
        {
            BucketName = bucket
        });
        Assert.Equal(ObjectLockEnabled.Enabled, lockConfig.ObjectLockConfiguration.ObjectLockEnabled);
        Assert.Equal(ObjectLockRetentionMode.Governance, lockConfig.ObjectLockConfiguration.Rule.DefaultRetention.Mode);
        Assert.Equal(3, lockConfig.ObjectLockConfiguration.Rule.DefaultRetention.Days);

        // PutObject with explicit Governance retention and Legal Hold ON.
        var retainUntil = DateTime.UtcNow.AddDays(5);
        var put = await s3.PutObjectAsync(new PutObjectRequest
        {
            BucketName = bucket,
            Key = "worm/record.txt",
            ContentBody = "immutable-payload",
            ObjectLockMode = ObjectLockMode.Governance,
            ObjectLockRetainUntilDate = retainUntil,
            ObjectLockLegalHoldStatus = ObjectLockLegalHoldStatus.On
        });
        Assert.False(string.IsNullOrWhiteSpace(put.VersionId));

        // GetObjectRetentionAsync & GetObjectLegalHoldAsync
        var retention = await s3.GetObjectRetentionAsync(new GetObjectRetentionRequest
        {
            BucketName = bucket,
            Key = "worm/record.txt",
            VersionId = put.VersionId
        });
        Assert.Equal(ObjectLockRetentionMode.Governance, retention.Retention.Mode);
        Assert.NotNull(retention.Retention.RetainUntilDate);

        var legalHold = await s3.GetObjectLegalHoldAsync(new GetObjectLegalHoldRequest
        {
            BucketName = bucket,
            Key = "worm/record.txt",
            VersionId = put.VersionId
        });
        Assert.Equal(ObjectLockLegalHoldStatus.On, legalHold.LegalHold.Status);

        // Deleting without bypass -> 403 Forbidden.
        var blockedNoBypass = await Assert.ThrowsAsync<AmazonS3Exception>(() =>
            s3.DeleteObjectAsync(new DeleteObjectRequest
            {
                BucketName = bucket,
                Key = "worm/record.txt",
                VersionId = put.VersionId
            }));
        Assert.Equal(HttpStatusCode.Forbidden, blockedNoBypass.StatusCode);

        // Deleting WITH bypass while Legal Hold is ON -> still 403 Forbidden.
        var blockedLegalHold = await Assert.ThrowsAsync<AmazonS3Exception>(() =>
            s3.DeleteObjectAsync(new DeleteObjectRequest
            {
                BucketName = bucket,
                Key = "worm/record.txt",
                VersionId = put.VersionId,
                BypassGovernanceRetention = true
            }));
        Assert.Equal(HttpStatusCode.Forbidden, blockedLegalHold.StatusCode);

        // Turn Legal Hold OFF.
        await s3.PutObjectLegalHoldAsync(new PutObjectLegalHoldRequest
        {
            BucketName = bucket,
            Key = "worm/record.txt",
            VersionId = put.VersionId,
            LegalHold = new ObjectLockLegalHold { Status = ObjectLockLegalHoldStatus.Off }
        });

        // Still blocked without bypass due to Governance retention.
        var stillBlocked = await Assert.ThrowsAsync<AmazonS3Exception>(() =>
            s3.DeleteObjectAsync(new DeleteObjectRequest
            {
                BucketName = bucket,
                Key = "worm/record.txt",
                VersionId = put.VersionId
            }));
        Assert.Equal(HttpStatusCode.Forbidden, stillBlocked.StatusCode);

        // Delete with BypassGovernanceRetention = true succeeds.
        var deleted = await s3.DeleteObjectAsync(new DeleteObjectRequest
        {
            BucketName = bucket,
            Key = "worm/record.txt",
            VersionId = put.VersionId,
            BypassGovernanceRetention = true
        });
        Assert.Equal(HttpStatusCode.NoContent, deleted.HttpStatusCode);
    }

    [Fact]
    public async Task StorageClassPreservedInMetadataAndListObjectsV2()
    {
        using var s3 = CreateS3Client();
        var bucket = NewBucketName("storageclass");
        await s3.PutBucketAsync(bucket);

        await s3.PutObjectAsync(new PutObjectRequest
        {
            BucketName = bucket,
            Key = "archive/cold.txt",
            ContentBody = "infrequent-access-payload",
            StorageClass = S3StorageClass.StandardInfrequentAccess
        });

        var head = await s3.GetObjectMetadataAsync(bucket, "archive/cold.txt");
        Assert.Equal(S3StorageClass.StandardInfrequentAccess, head.StorageClass);

        var list = await s3.ListObjectsV2Async(new ListObjectsV2Request
        {
            BucketName = bucket,
            Prefix = "archive/"
        });
        var item = Assert.Single(list.S3Objects);
        Assert.Equal(S3StorageClass.StandardInfrequentAccess, item.StorageClass);
    }

    [Fact]
    public async Task BucketReplicationConfigurationPutGetAndDelete()
    {
        using var s3 = CreateS3Client();
        var sourceBucket = NewBucketName("rep-src");
        var destBucket = NewBucketName("rep-dst");
        await s3.PutBucketAsync(sourceBucket);
        await s3.PutBucketAsync(destBucket);

        await s3.PutBucketVersioningAsync(new PutBucketVersioningRequest
        {
            BucketName = sourceBucket,
            VersioningConfig = new S3BucketVersioningConfig { Status = VersionStatus.Enabled }
        });
        await s3.PutBucketVersioningAsync(new PutBucketVersioningRequest
        {
            BucketName = destBucket,
            VersioningConfig = new S3BucketVersioningConfig { Status = VersionStatus.Enabled }
        });

        await s3.PutBucketReplicationAsync(new PutBucketReplicationRequest
        {
            BucketName = sourceBucket,
            Configuration = new ReplicationConfiguration
            {
                Role = "arn:aws:iam::123456789012:role/means-replication",
                Rules =
                [
                    new ReplicationRule
                    {
                        Id = "replicate-events",
                        Priority = 1,
                        Status = ReplicationRuleStatus.Enabled,
                        Filter = new ReplicationRuleFilter { Prefix = "events/" },
                        DeleteMarkerReplication = new DeleteMarkerReplication
                        {
                            Status = DeleteMarkerReplicationStatus.Enabled
                        },
                        Destination = new ReplicationDestination
                        {
                            BucketArn = $"arn:aws:s3:::{destBucket}",
                            StorageClass = S3StorageClass.Standard
                        }
                    }
                ]
            }
        });

        var got = await s3.GetBucketReplicationAsync(new GetBucketReplicationRequest { BucketName = sourceBucket });
        Assert.Equal("arn:aws:iam::123456789012:role/means-replication", got.Configuration.Role);
        var rule = Assert.Single(got.Configuration.Rules);
        Assert.Equal("replicate-events", rule.Id);
        Assert.Equal(ReplicationRuleStatus.Enabled, rule.Status);
        Assert.Equal($"arn:aws:s3:::{destBucket}", rule.Destination.BucketArn);
        Assert.Equal("events/", rule.Filter.Prefix);

        var deleteResp = await s3.DeleteBucketReplicationAsync(new DeleteBucketReplicationRequest { BucketName = sourceBucket });
        Assert.Equal(HttpStatusCode.NoContent, deleteResp.HttpStatusCode);

        var afterDelete = await s3.GetBucketReplicationAsync(new GetBucketReplicationRequest { BucketName = sourceBucket });
        Assert.Equal(HttpStatusCode.NotFound, afterDelete.HttpStatusCode);
        Assert.True(afterDelete.Configuration?.Rules is null or { Count: 0 });
    }

    [Fact]
    public async Task PresignedUrlsPutAndGetOverPlainHttpClient()
    {
        using var s3 = CreateS3Client();
        var bucket = NewBucketName("presign");
        await s3.PutBucketAsync(bucket);

        const string key = "uploads/presigned-file.txt";
        const string payload = "Uploaded and downloaded via real AWS SDK presigned URLs!";

        var putUrl = s3.GetPreSignedURL(new GetPreSignedUrlRequest
        {
            BucketName = bucket,
            Key = key,
            Verb = HttpVerb.PUT,
            Expires = DateTime.UtcNow.AddMinutes(10),
            Protocol = S3Protocol.HTTP
        });

        using var http = new HttpClient();
        using var putRequest = new HttpRequestMessage(HttpMethod.Put, putUrl)
        {
            Content = new ByteArrayContent(Encoding.UTF8.GetBytes(payload))
        };
        using var putResponse = await http.SendAsync(putRequest);
        Assert.Equal(HttpStatusCode.OK, putResponse.StatusCode);

        var getUrl = s3.GetPreSignedURL(new GetPreSignedUrlRequest
        {
            BucketName = bucket,
            Key = key,
            Verb = HttpVerb.GET,
            Expires = DateTime.UtcNow.AddMinutes(10),
            Protocol = S3Protocol.HTTP
        });

        using var getResponse = await http.GetAsync(getUrl);
        Assert.Equal(HttpStatusCode.OK, getResponse.StatusCode);
        Assert.Equal(payload, await getResponse.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task SpecialCharacterKeysCopyPresignAndChecksumAlgorithms()
    {
        using var s3 = CreateS3Client();
        var bucket = NewBucketName("edge");
        await s3.PutBucketAsync(bucket);

        // Object key with spaces, plus sign, parentheses, percent, and Unicode characters.
        const string trickyKey = "folder with spaces/report + 100% (中文).txt";
        const string payload = "Special key payload with SHA256 checksum!";

        var putResp = await s3.PutObjectAsync(new PutObjectRequest
        {
            BucketName = bucket,
            Key = trickyKey,
            ContentBody = payload,
            ContentType = "text/plain; charset=utf-8",
            ChecksumAlgorithm = ChecksumAlgorithm.SHA256
        });
        Assert.Equal(HttpStatusCode.OK, putResp.HttpStatusCode);

        using (var getResp = await s3.GetObjectAsync(bucket, trickyKey))
        using (var reader = new StreamReader(getResp.ResponseStream, Encoding.UTF8))
        {
            Assert.Equal(payload, await reader.ReadToEndAsync());
        }

        // CopyObject from a key containing spaces/special characters.
        const string copiedKey = "folder with spaces/copied + 100% (中文).txt";
        var copyResp = await s3.CopyObjectAsync(new CopyObjectRequest
        {
            SourceBucket = bucket,
            SourceKey = trickyKey,
            DestinationBucket = bucket,
            DestinationKey = copiedKey
        });
        Assert.Equal(HttpStatusCode.OK, copyResp.HttpStatusCode);

        using (var getCopy = await s3.GetObjectAsync(bucket, copiedKey))
        using (var reader = new StreamReader(getCopy.ResponseStream, Encoding.UTF8))
        {
            Assert.Equal(payload, await reader.ReadToEndAsync());
        }

        // ListObjectsV2 with EncodingType.Url.
        var urlEncodedList = await s3.ListObjectsV2Async(new ListObjectsV2Request
        {
            BucketName = bucket,
            Prefix = "folder with spaces/",
            Encoding = EncodingType.Url
        });
        Assert.Equal(2, urlEncodedList.S3Objects.Count);
        Assert.Contains(urlEncodedList.S3Objects, o => Uri.UnescapeDataString(o.Key) == trickyKey);
        Assert.Contains(urlEncodedList.S3Objects, o => Uri.UnescapeDataString(o.Key) == copiedKey);

        // Presigned GET for a key with spaces & Unicode.
        var presignedGet = s3.GetPreSignedURL(new GetPreSignedUrlRequest
        {
            BucketName = bucket,
            Key = trickyKey,
            Verb = HttpVerb.GET,
            Expires = DateTime.UtcNow.AddMinutes(5),
            Protocol = S3Protocol.HTTP
        });
        using var http = new HttpClient();
        using var resp = await http.GetAsync(presignedGet);
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        Assert.Equal(payload, await resp.Content.ReadAsStringAsync());

        // Checksum CRC32 upload.
        var crcResp = await s3.PutObjectAsync(new PutObjectRequest
        {
            BucketName = bucket,
            Key = "checksums/crc32.txt",
            ContentBody = "crc32 verified payload",
            ChecksumAlgorithm = ChecksumAlgorithm.CRC32
        });
        Assert.Equal(HttpStatusCode.OK, crcResp.HttpStatusCode);
    }

    [Fact]
    public async Task EndpointWithoutTrailingSlashWorksForListBucketsCrudAndPresign()
    {
        using var s3 = fixture.CreateS3Client(trailingSlash: false);
        var bucket = NewBucketName("noslash");

        await s3.PutBucketAsync(bucket);
        var buckets = await s3.ListBucketsAsync();
        Assert.Contains(buckets.Buckets, b => b.BucketName == bucket);

        await s3.PutObjectAsync(new PutObjectRequest
        {
            BucketName = bucket,
            Key = "hello.txt",
            ContentBody = "no-trailing-slash"
        });

        var getUrl = s3.GetPreSignedURL(new GetPreSignedUrlRequest
        {
            BucketName = bucket,
            Key = "hello.txt",
            Verb = HttpVerb.GET,
            Expires = DateTime.UtcNow.AddMinutes(5),
            Protocol = S3Protocol.HTTP
        });
        using var http = new HttpClient();
        using var resp = await http.GetAsync(getUrl);
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        Assert.Equal("no-trailing-slash", await resp.Content.ReadAsStringAsync());
    }

    private static string NewBucketName(string prefix)
        => $"awssdk-{prefix}-{Guid.NewGuid().ToString("N")[..10]}";

    private static async Task<byte[]> ReadAllBytesAsync(Stream stream)
    {
        using var ms = new MemoryStream();
        await stream.CopyToAsync(ms);
        return ms.ToArray();
    }

    public sealed class KestrelMeansFixture : IAsyncLifetime
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), "means-awssdk-tests", Guid.NewGuid().ToString("N"));
        private KestrelWebApplicationFactory? _factory;

        public string ServiceUrl { get; private set; } = string.Empty;

        public Task InitializeAsync()
        {
            _factory = new KestrelWebApplicationFactory(_root);
            _factory.UseKestrel(0);
            _factory.StartServer();

            var addresses = _factory.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()?.Addresses;
            var baseUrl = addresses?.FirstOrDefault()
                ?? throw new InvalidOperationException("Kestrel server did not publish a listening address.");

            ServiceUrl = $"{baseUrl.TrimEnd('/')}/s3/";
            return Task.CompletedTask;
        }

        public AmazonS3Client CreateS3Client(bool trailingSlash = true)
        {
            var url = trailingSlash ? ServiceUrl : ServiceUrl.TrimEnd('/');
            return new AmazonS3Client(
                AccessKey,
                SecretKey,
                new AmazonS3Config
                {
                    ServiceURL = url,
                    AuthenticationRegion = Region,
                    ForcePathStyle = true,
                    UseHttp = true
                });
        }

        public async Task DisposeAsync()
        {
            if (_factory is not null)
            {
                await _factory.DisposeAsync();
            }

            try
            {
                if (Directory.Exists(_root))
                {
                    Directory.Delete(_root, recursive: true);
                }
            }
            catch
            {
            }
        }

        private sealed class KestrelWebApplicationFactory(string root) : WebApplicationFactory<Program>
        {
            protected override void ConfigureWebHost(IWebHostBuilder builder)
            {
                builder.UseUrls("http://127.0.0.1:0");
            }

            protected override IHost CreateHost(IHostBuilder builder)
            {
                builder.ConfigureAppConfiguration(configuration =>
                {
                    configuration.AddInMemoryCollection(new Dictionary<string, string?>
                    {
                        ["Means:Storage:ObjectsPath"] = Path.Combine(root, "objects"),
                        ["Means:Storage:Disks:0"] = Path.Combine(root, "disk1"),
                        ["Means:Storage:Disks:1"] = Path.Combine(root, "disk2"),
                        ["Means:Storage:Disks:2"] = Path.Combine(root, "disk3"),
                        ["Means:Storage:Disks:3"] = Path.Combine(root, "disk4"),
                        ["Means:Storage:DeploymentId"] = "awssdk-test-" + Guid.NewGuid().ToString("N"),
                        ["Means:Storage:SetId"] = "set-1",
                        ["Means:Storage:DefaultAccessKey"] = AccessKey,
                        ["Means:Storage:DefaultSecretKey"] = SecretKey,
                        ["Means:S3:ServiceHost"] = "api.means.local",
                        ["Means:S3:DomainSuffix"] = "means.local",
                        ["Means:S3:Region"] = Region
                    });
                });

                return base.CreateHost(builder);
            }
        }
    }
}
