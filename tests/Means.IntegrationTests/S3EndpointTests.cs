using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Means.Protocol.S3;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;

namespace Means.IntegrationTests;

public sealed class S3EndpointTests
{
    [Fact]
    public async Task CreateBucketAcceptsAwsSdkTrailingSlashPaths()
    {
        await using var factory = new MeansWebApplicationFactory();
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://api.means.local")
        });

        var credentials = new SigV4SigningCredentials("meansadmin", "meansadminsecret");

        // AWS SDK for .NET path-style PutBucket issues PUT /{bucket}/ and, when ServiceURL
        // already ends with a slash (for example http://host/s3/), PUT /s3//{bucket}/.
        var pathStyle = await SendSignedAsync(
            client,
            new HttpRequestMessage(HttpMethod.Put, "https://api.means.local/newbucket/"),
            credentials);
        Assert.Equal(HttpStatusCode.OK, pathStyle.StatusCode);

        var aliasStyle = await SendSignedAsync(
            client,
            new HttpRequestMessage(HttpMethod.Put, "https://api.means.local/s3//sdk-bucket/"),
            credentials);
        Assert.Equal(HttpStatusCode.OK, aliasStyle.StatusCode);

        var head = await SendSignedAsync(
            client,
            new HttpRequestMessage(HttpMethod.Head, "https://api.means.local/s3/sdk-bucket/"),
            credentials);
        Assert.Equal(HttpStatusCode.OK, head.StatusCode);
    }

    [Fact]
    public async Task PutObjectDecodesAwsSdkChunkedStreamingUploads()
    {
        await using var factory = new MeansWebApplicationFactory();
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://api.means.local")
        });

        var credentials = new SigV4SigningCredentials("meansadmin", "meansadminsecret");
        await SendSignedAsync(client, new HttpRequestMessage(HttpMethod.Put, "https://api.means.local/aws-sdk"), credentials);

        // Mirrors the official AWS SDK for .NET PutObject framing reported in
        // https://github.com/AIDotNet/Means/issues/3: STREAMING-* payload hash,
        // Content-Encoding: aws-chunked, trailers, and chunk-signature frames.
        const string payload = "Hello from the official AWS SDK for .NET.";
        var encodedBody = new StringBuilder()
            .Append("29;chunk-signature=119647e959407fc595af3ca390407f4eda10a71d15009395d6eac1a445ce1ba8\r\n")
            .Append(payload)
            .Append("\r\n")
            .Append("0;chunk-signature=dc06f087243710e4960118c084d5a8ea2c80476e2cc6b1e3216336c77f5ecce3\r\n")
            .Append("x-amz-checksum-crc32:IgkKYA==\r\n")
            .Append("x-amz-trailer-signature:0b46b3c7ae91b3f1614830d2b9eb3f8cb1199998010b0bb13ee9915623341f6d\r\n")
            .Append("\r\n")
            .ToString();

        var put = new HttpRequestMessage(HttpMethod.Put, "https://api.means.local/aws-sdk/TEST_UPLOAD.txt")
        {
            Content = new ByteArrayContent(Encoding.UTF8.GetBytes(encodedBody))
        };
        put.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("text/plain");
        put.Content.Headers.ContentEncoding.Add("aws-chunked");
        put.Headers.TryAddWithoutValidation("x-amz-decoded-content-length", payload.Length.ToString());
        put.Headers.TryAddWithoutValidation("x-amz-trailer", "x-amz-checksum-crc32");
        put.Headers.TryAddWithoutValidation("x-amz-meta-example", "aws-sdk-dotnet");

        var putResponse = await SendSignedAsync(
            client,
            put,
            credentials,
            payloadHash: "STREAMING-AWS4-HMAC-SHA256-PAYLOAD-TRAILER");
        Assert.Equal(HttpStatusCode.OK, putResponse.StatusCode);

        var get = await SendSignedAsync(
            client,
            new HttpRequestMessage(HttpMethod.Get, "https://api.means.local/aws-sdk/TEST_UPLOAD.txt"),
            credentials);
        Assert.Equal(HttpStatusCode.OK, get.StatusCode);
        var downloaded = await get.Content.ReadAsStringAsync();
        Assert.Equal(payload, downloaded);
        Assert.Equal("aws-sdk-dotnet", get.Headers.GetValues("x-amz-meta-example").Single());
        Assert.DoesNotContain("chunk-signature", downloaded, StringComparison.Ordinal);
        Assert.Equal(payload.Length, get.Content.Headers.ContentLength);

        // Multipart UploadPart uses the same aws-chunked framing by default.
        var uploadId = await InitiateMultipartAsync(client, credentials, "aws-sdk", "chunked-part.bin");
        var partPayload = "part-one";
        var partBody = $"8;chunk-signature=aaaa\r\n{partPayload}\r\n0;chunk-signature=bbbb\r\n\r\n";
        var uploadPart = new HttpRequestMessage(
            HttpMethod.Put,
            $"https://api.means.local/aws-sdk/chunked-part.bin?partNumber=1&uploadId={Uri.EscapeDataString(uploadId)}")
        {
            Content = new ByteArrayContent(Encoding.UTF8.GetBytes(partBody))
        };
        uploadPart.Content.Headers.ContentEncoding.Add("aws-chunked");
        uploadPart.Headers.TryAddWithoutValidation("x-amz-decoded-content-length", partPayload.Length.ToString());
        var partResponse = await SendSignedAsync(
            client,
            uploadPart,
            credentials,
            payloadHash: "STREAMING-AWS4-HMAC-SHA256-PAYLOAD");
        Assert.Equal(HttpStatusCode.OK, partResponse.StatusCode);
        var partEtag = partResponse.Headers.ETag?.Tag.Trim('"')
            ?? throw new InvalidOperationException("Missing part ETag.");

        var complete = await CompleteMultipartAsync(
            client,
            credentials,
            "aws-sdk",
            "chunked-part.bin",
            uploadId,
            (1, partEtag));
        Assert.Equal(HttpStatusCode.OK, complete.StatusCode);

        var assembled = await SendSignedAsync(
            client,
            new HttpRequestMessage(HttpMethod.Get, "https://api.means.local/aws-sdk/chunked-part.bin"),
            credentials);
        Assert.Equal(HttpStatusCode.OK, assembled.StatusCode);
        Assert.Equal(partPayload, await assembled.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task PutObjectVerifiesStreamingUploadIntegrity()
    {
        await using var factory = new MeansWebApplicationFactory();
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://api.means.local")
        });

        var credentials = new SigV4SigningCredentials("meansadmin", "meansadminsecret");
        await SendSignedAsync(client, new HttpRequestMessage(HttpMethod.Put, "https://api.means.local/integrity"), credentials);

        const string payload = "Hello from the official AWS SDK for .NET.";
        const string payloadCrc32 = "IgkKYA==";

        // A matching CRC32 trailer is accepted and echoed so SDK-side upload verification passes.
        var accepted = await SendSignedAsync(
            client,
            ChunkedPut("https://api.means.local/integrity/ok.txt", payload, payload.Length, payloadCrc32),
            credentials,
            payloadHash: "STREAMING-AWS4-HMAC-SHA256-PAYLOAD-TRAILER");
        Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
        Assert.Equal(payloadCrc32, accepted.Headers.GetValues("x-amz-checksum-crc32").Single());

        // A trailer that disagrees with the payload must not be stored.
        var mismatched = await SendSignedAsync(
            client,
            ChunkedPut("https://api.means.local/integrity/bad-checksum.txt", payload, payload.Length, "AAAAAA=="),
            credentials,
            payloadHash: "STREAMING-AWS4-HMAC-SHA256-PAYLOAD-TRAILER");
        Assert.Equal(HttpStatusCode.BadRequest, mismatched.StatusCode);
        Assert.Contains("XAmzContentChecksumMismatch", await mismatched.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        await AssertMissingAsync(client, credentials, "https://api.means.local/integrity/bad-checksum.txt");

        // A body that stops on a frame boundary looks well-formed but is short.
        var truncated = new HttpRequestMessage(HttpMethod.Put, "https://api.means.local/integrity/truncated.txt")
        {
            Content = new ByteArrayContent(Encoding.UTF8.GetBytes($"14;chunk-signature=aaaa\r\n{payload[..20]}\r\n"))
        };
        truncated.Content.Headers.ContentEncoding.Add("aws-chunked");
        truncated.Headers.TryAddWithoutValidation("x-amz-decoded-content-length", payload.Length.ToString());
        var truncatedResponse = await SendSignedAsync(
            client,
            truncated,
            credentials,
            payloadHash: "STREAMING-AWS4-HMAC-SHA256-PAYLOAD");
        Assert.Equal(HttpStatusCode.BadRequest, truncatedResponse.StatusCode);
        Assert.Contains("IncompleteBody", await truncatedResponse.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        await AssertMissingAsync(client, credentials, "https://api.means.local/integrity/truncated.txt");

        // Plain (non-streaming) uploads honour Content-MD5 and x-amz-checksum-* headers too.
        var badMd5 = new HttpRequestMessage(HttpMethod.Put, "https://api.means.local/integrity/bad-md5.txt")
        {
            Content = new ByteArrayContent(Encoding.UTF8.GetBytes(payload))
        };
        badMd5.Content.Headers.ContentMD5 = MD5.HashData("other"u8);
        var badMd5Response = await SendSignedAsync(client, badMd5, credentials);
        Assert.Equal(HttpStatusCode.BadRequest, badMd5Response.StatusCode);
        Assert.Contains("BadDigest", await badMd5Response.Content.ReadAsStringAsync(), StringComparison.Ordinal);

        var badHeaderChecksum = new HttpRequestMessage(HttpMethod.Put, "https://api.means.local/integrity/bad-header.txt")
        {
            Content = new ByteArrayContent(Encoding.UTF8.GetBytes(payload))
        };
        badHeaderChecksum.Headers.TryAddWithoutValidation("x-amz-checksum-crc32", "AAAAAA==");
        var badHeaderResponse = await SendSignedAsync(client, badHeaderChecksum, credentials);
        Assert.Equal(HttpStatusCode.BadRequest, badHeaderResponse.StatusCode);

        // UploadPart validates and echoes part checksums on the same path.
        var uploadId = await InitiateMultipartAsync(client, credentials, "integrity", "checked-part.bin");
        var part = ChunkedPut(
            $"https://api.means.local/integrity/checked-part.bin?partNumber=1&uploadId={Uri.EscapeDataString(uploadId)}",
            payload,
            payload.Length,
            payloadCrc32);
        var partResponse = await SendSignedAsync(client, part, credentials, payloadHash: "STREAMING-AWS4-HMAC-SHA256-PAYLOAD-TRAILER");
        Assert.Equal(HttpStatusCode.OK, partResponse.StatusCode);
        Assert.Equal(payloadCrc32, partResponse.Headers.GetValues("x-amz-checksum-crc32").Single());
    }

    private static HttpRequestMessage ChunkedPut(string url, string payload, int declaredLength, string crc32)
    {
        var encoded = new StringBuilder()
            .Append($"{payload.Length:x};chunk-signature={new string('a', 64)}\r\n")
            .Append(payload)
            .Append("\r\n")
            .Append($"0;chunk-signature={new string('b', 64)}\r\n")
            .Append($"x-amz-checksum-crc32:{crc32}\r\n")
            .Append($"x-amz-trailer-signature:{new string('c', 64)}\r\n")
            .Append("\r\n")
            .ToString();

        var request = new HttpRequestMessage(HttpMethod.Put, url)
        {
            Content = new ByteArrayContent(Encoding.UTF8.GetBytes(encoded))
        };
        request.Content.Headers.ContentEncoding.Add("aws-chunked");
        request.Headers.TryAddWithoutValidation("x-amz-decoded-content-length", declaredLength.ToString());
        request.Headers.TryAddWithoutValidation("x-amz-trailer", "x-amz-checksum-crc32");
        request.Headers.TryAddWithoutValidation("x-amz-sdk-checksum-algorithm", "CRC32");
        return request;
    }

    private static async Task AssertMissingAsync(HttpClient client, SigV4SigningCredentials credentials, string url)
    {
        var response = await SendSignedAsync(client, new HttpRequestMessage(HttpMethod.Get, url), credentials);
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task BucketAndObjectLifecycleWorksAcrossAddressingStyles()
    {
        await using var factory = new MeansWebApplicationFactory();
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://api.means.local")
        });

        var credentials = new SigV4SigningCredentials("meansadmin", "meansadminsecret");

        await SendSignedAsync(client, new HttpRequestMessage(HttpMethod.Put, "https://api.means.local/docs"), credentials);

        var body = "hello " + new string('x', 2048);
        var put = new HttpRequestMessage(HttpMethod.Put, "https://api.means.local/docs/hello.txt")
        {
            Content = new StringContent(body, Encoding.UTF8, "text/plain")
        };
        put.Headers.TryAddWithoutValidation("x-amz-meta-origin", "integration");
        var putResponse = await SendSignedAsync(client, put, credentials);
        Assert.Equal(HttpStatusCode.OK, putResponse.StatusCode);
        Assert.True(putResponse.Headers.ETag is not null);

        var get = new HttpRequestMessage(HttpMethod.Get, "https://docs.means.local/hello.txt");
        var getResponse = await SendSignedAsync(client, get, credentials);
        Assert.Equal(HttpStatusCode.OK, getResponse.StatusCode);
        Assert.Equal(body, await getResponse.Content.ReadAsStringAsync());
        Assert.Equal("integration", getResponse.Headers.GetValues("x-amz-meta-origin").Single());

        var ranged = new HttpRequestMessage(HttpMethod.Get, "https://api.means.local/docs/hello.txt");
        ranged.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(0, 4);
        var rangeResponse = await SendSignedAsync(client, ranged, credentials);
        Assert.Equal(HttpStatusCode.PartialContent, rangeResponse.StatusCode);
        Assert.Equal("hello", await rangeResponse.Content.ReadAsStringAsync());
        Assert.False(rangeResponse.Content.Headers.Contains("Content-Encoding"));

        var compressed = new HttpRequestMessage(HttpMethod.Get, "https://api.means.local/docs/hello.txt");
        compressed.Headers.TryAddWithoutValidation("Accept-Encoding", "br");
        var compressedResponse = await SendSignedAsync(client, compressed, credentials);
        Assert.Equal(HttpStatusCode.OK, compressedResponse.StatusCode);
        Assert.True(compressedResponse.Content.Headers.ContentEncoding.Contains("br"));
        Assert.StartsWith("W/\"", compressedResponse.Headers.ETag?.ToString());

        var copy = new HttpRequestMessage(HttpMethod.Put, "https://api.means.local/docs/copy.txt");
        copy.Headers.TryAddWithoutValidation("x-amz-copy-source", "/docs/hello.txt");
        var copyResponse = await SendSignedAsync(client, copy, credentials);
        Assert.Equal(HttpStatusCode.OK, copyResponse.StatusCode);

        var list = new HttpRequestMessage(HttpMethod.Get, "https://api.means.local/docs?list-type=2&prefix=&delimiter=/");
        var listResponse = await SendSignedAsync(client, list, credentials);
        Assert.Equal(HttpStatusCode.OK, listResponse.StatusCode);
        var listXml = await listResponse.Content.ReadAsStringAsync();
        Assert.Contains("<Key>copy.txt</Key>", listXml);
        Assert.Contains("<Key>hello.txt</Key>", listXml);

        var policy = """
            {
              "Version": "2012-10-17",
              "Statement": [
                {
                  "Effect": "Allow",
                  "Principal": "*",
                  "Action": "s3:GetObject",
                  "Resource": "arn:aws:s3:::docs/*"
                }
              ]
            }
            """;
        var putPolicy = new HttpRequestMessage(HttpMethod.Put, "https://api.means.local/docs?policy")
        {
            Content = new StringContent(policy, Encoding.UTF8, "application/json")
        };
        var policyResponse = await SendSignedAsync(client, putPolicy, credentials);
        Assert.Equal(HttpStatusCode.NoContent, policyResponse.StatusCode);

        var anonymous = await client.GetAsync("https://docs.means.local/hello.txt");
        Assert.Equal(HttpStatusCode.OK, anonymous.StatusCode);
        Assert.Equal(body, await anonymous.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task PresignedPutAndGetAreAccepted()
    {
        await using var factory = new MeansWebApplicationFactory();
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://api.means.local")
        });

        var credentials = new SigV4SigningCredentials("meansadmin", "meansadminsecret");
        await SendSignedAsync(client, new HttpRequestMessage(HttpMethod.Put, "https://api.means.local/media"), credentials);

        var putUri = SigV4RequestSigner.Presign(new Uri("https://api.means.local/media/presigned.txt"), HttpMethod.Put, credentials, TimeSpan.FromMinutes(10), now: DateTimeOffset.UtcNow);
        var putResponse = await client.SendAsync(new HttpRequestMessage(HttpMethod.Put, putUri)
        {
            Content = new StringContent("presigned")
        });
        Assert.Equal(HttpStatusCode.OK, putResponse.StatusCode);

        var getUri = SigV4RequestSigner.Presign(new Uri("https://api.means.local/media/presigned.txt"), HttpMethod.Get, credentials, TimeSpan.FromMinutes(10));
        var getResponse = await client.GetAsync(getUri);
        Assert.Equal(HttpStatusCode.OK, getResponse.StatusCode);
        Assert.Equal("presigned", await getResponse.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task ValidationAndErrorResponsesUseS3XmlContracts()
    {
        await using var factory = new MeansWebApplicationFactory();
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://api.means.local")
        });

        var invalidBucket = await client.GetAsync("https://api.means.local/Bad_Name");
        Assert.Equal(HttpStatusCode.BadRequest, invalidBucket.StatusCode);
        Assert.Contains("<Code>InvalidArgument</Code>", await invalidBucket.Content.ReadAsStringAsync());

        var credentials = new SigV4SigningCredentials("meansadmin", "meansadminsecret");

        // Trailing slash is how AWS SDKs address a bucket; it must resolve as a bucket listing
        // rather than an empty object key, so a missing bucket reports NoSuchBucket instead of
        // rejecting the key.
        var trailingSlashBucket = await SendSignedAsync(
            client,
            new HttpRequestMessage(HttpMethod.Get, "https://api.means.local/valid-bucket/"),
            credentials);
        Assert.Equal(HttpStatusCode.NotFound, trailingSlashBucket.StatusCode);
        Assert.Contains("<Code>NoSuchBucket</Code>", await trailingSlashBucket.Content.ReadAsStringAsync());

        // Listing without credentials or a public policy is denied before bucket existence is revealed.
        var anonymousListing = await client.GetAsync("https://api.means.local/valid-bucket/");
        Assert.Equal(HttpStatusCode.Forbidden, anonymousListing.StatusCode);
        Assert.Contains("<Code>AccessDenied</Code>", await anonymousListing.Content.ReadAsStringAsync());

        await SendSignedAsync(client, new HttpRequestMessage(HttpMethod.Put, "https://api.means.local/ranges"), credentials);
        await SendSignedAsync(client, new HttpRequestMessage(HttpMethod.Put, "https://api.means.local/ranges/file.txt")
        {
            Content = new StringContent("hello", Encoding.UTF8, "text/plain")
        }, credentials);

        var invalidRange = new HttpRequestMessage(HttpMethod.Get, "https://api.means.local/ranges/file.txt");
        invalidRange.Headers.TryAddWithoutValidation("Range", "bytes=999-");
        var invalidRangeResponse = await SendSignedAsync(client, invalidRange, credentials);
        Assert.Equal(HttpStatusCode.RequestedRangeNotSatisfiable, invalidRangeResponse.StatusCode);
        Assert.Equal("bytes */5", invalidRangeResponse.Content.Headers.ContentRange?.ToString());
        Assert.Contains("<Code>InvalidRange</Code>", await invalidRangeResponse.Content.ReadAsStringAsync());

        var missingHead = new HttpRequestMessage(HttpMethod.Head, "https://api.means.local/missing-bucket");
        var missingHeadResponse = await SendSignedAsync(client, missingHead, credentials);
        Assert.Equal(HttpStatusCode.NotFound, missingHeadResponse.StatusCode);
        Assert.Empty(await missingHeadResponse.Content.ReadAsByteArrayAsync());
    }

    [Fact]
    public async Task PresignedGetSupportsResponseContentDispositionOverride()
    {
        await using var factory = new MeansWebApplicationFactory();
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://api.means.local")
        });

        var credentials = new SigV4SigningCredentials("meansadmin", "meansadminsecret");
        await SendSignedAsync(client, new HttpRequestMessage(HttpMethod.Put, "https://api.means.local/download"), credentials);

        var put = new HttpRequestMessage(HttpMethod.Put, "https://api.means.local/download/report.bin")
        {
            Content = new StringContent("download-me", Encoding.UTF8, "application/octet-stream")
        };
        var putResponse = await SendSignedAsync(client, put, credentials);
        Assert.Equal(HttpStatusCode.OK, putResponse.StatusCode);

        var disposition = "attachment; filename=\"custom-report.bin\"";
        var getUri = SigV4RequestSigner.Presign(
            new Uri($"https://api.means.local/download/report.bin?response-content-disposition={Uri.EscapeDataString(disposition)}&response-content-type={Uri.EscapeDataString("text/plain")}"),
            HttpMethod.Get,
            credentials,
            TimeSpan.FromMinutes(10));

        var getResponse = await client.GetAsync(getUri);
        Assert.Equal(HttpStatusCode.OK, getResponse.StatusCode);
        Assert.Equal("download-me", await getResponse.Content.ReadAsStringAsync());
        var contentDisposition = getResponse.Content.Headers.ContentDisposition?.ToString();
        if (contentDisposition is null
            && getResponse.Headers.TryGetValues("Content-Disposition", out var dispositionValues))
        {
            contentDisposition = dispositionValues.FirstOrDefault();
        }
        if (contentDisposition is null
            && getResponse.Content.Headers.TryGetValues("Content-Disposition", out var contentDispositionValues))
        {
            contentDisposition = contentDispositionValues.FirstOrDefault();
        }
        Assert.Contains("attachment", contentDisposition ?? "", StringComparison.OrdinalIgnoreCase);
        Assert.Contains("custom-report.bin", contentDisposition ?? "", StringComparison.OrdinalIgnoreCase);
        Assert.Equal("text/plain", getResponse.Content.Headers.ContentType?.MediaType);

        // Appending response overrides after signing must fail signature verification.
        var plainGetUri = SigV4RequestSigner.Presign(
            new Uri("https://api.means.local/download/report.bin"),
            HttpMethod.Get,
            credentials,
            TimeSpan.FromMinutes(10));
        var tamperedUri = plainGetUri + "&response-content-disposition=" + Uri.EscapeDataString(disposition);
        var tamperedResponse = await client.GetAsync(tamperedUri);
        Assert.Equal(HttpStatusCode.Forbidden, tamperedResponse.StatusCode);
        var tamperedBody = await tamperedResponse.Content.ReadAsStringAsync();
        Assert.Contains("SignatureDoesNotMatch", tamperedBody);
    }

    [Fact]
    public async Task PresignedUrlRejectsWrongMethodAndExcessiveExpiration()
    {
        await using var factory = new MeansWebApplicationFactory();
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://api.means.local")
        });

        var credentials = new SigV4SigningCredentials("meansadmin", "meansadminsecret");
        await SendSignedAsync(client, new HttpRequestMessage(HttpMethod.Put, "https://api.means.local/presign-rules"), credentials);

        var putOnlyUri = SigV4RequestSigner.Presign(new Uri("https://api.means.local/presign-rules/wrong-method.txt"), HttpMethod.Put, credentials, TimeSpan.FromMinutes(10));
        var wrongMethodResponse = await client.GetAsync(putOnlyUri);
        Assert.Equal(HttpStatusCode.Forbidden, wrongMethodResponse.StatusCode);
        Assert.Contains("<Code>SignatureDoesNotMatch</Code>", await wrongMethodResponse.Content.ReadAsStringAsync());

        var excessiveUri = SigV4RequestSigner.Presign(new Uri("https://api.means.local/presign-rules/too-long.txt"), HttpMethod.Put, credentials, TimeSpan.FromDays(8));
        var excessiveResponse = await client.SendAsync(new HttpRequestMessage(HttpMethod.Put, excessiveUri)
        {
            Content = new StringContent("too long")
        });
        Assert.Equal(HttpStatusCode.Forbidden, excessiveResponse.StatusCode);
        Assert.Contains("<Code>AccessDenied</Code>", await excessiveResponse.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task MultipartUploadLifecycleSupportsSignedRequests()
    {
        await using var factory = new MeansWebApplicationFactory();
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://api.means.local")
        });

        var credentials = new SigV4SigningCredentials("meansadmin", "meansadminsecret");
        await SendSignedAsync(client, new HttpRequestMessage(HttpMethod.Put, "https://api.means.local/multipart"), credentials);

        var initiate = new HttpRequestMessage(HttpMethod.Post, "https://api.means.local/multipart/big.bin?uploads");
        initiate.Headers.TryAddWithoutValidation("x-amz-meta-origin", "multipart-test");
        initiate.Content = new ByteArrayContent([]);
        initiate.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/octet-stream");
        var initiateResponse = await SendSignedAsync(client, initiate, credentials);
        Assert.Equal(HttpStatusCode.OK, initiateResponse.StatusCode);
        var uploadId = ReadXmlTag(await initiateResponse.Content.ReadAsStringAsync(), "UploadId");
        Assert.False(string.IsNullOrWhiteSpace(uploadId));

        var firstPart = Encoding.ASCII.GetBytes(new string('a', 5 * 1024 * 1024));
        var secondPart = Encoding.ASCII.GetBytes("tail");
        var firstEtag = await UploadPartAsync(client, credentials, "multipart", "big.bin", uploadId!, 1, firstPart);
        _ = await UploadPartAsync(client, credentials, "multipart", "big.bin", uploadId!, 1, Encoding.ASCII.GetBytes(new string('b', 5 * 1024 * 1024)));
        firstEtag = await UploadPartAsync(client, credentials, "multipart", "big.bin", uploadId!, 1, firstPart);
        var secondEtag = await UploadPartAsync(client, credentials, "multipart", "big.bin", uploadId!, 2, secondPart);

        var listParts = new HttpRequestMessage(HttpMethod.Get, $"https://api.means.local/multipart/big.bin?uploadId={Uri.EscapeDataString(uploadId!)}");
        var listPartsResponse = await SendSignedAsync(client, listParts, credentials);
        Assert.Equal(HttpStatusCode.OK, listPartsResponse.StatusCode);
        var listPartsXml = await listPartsResponse.Content.ReadAsStringAsync();
        Assert.Contains("<PartNumber>1</PartNumber>", listPartsXml);
        Assert.Contains("<PartNumber>2</PartNumber>", listPartsXml);

        var listUploads = new HttpRequestMessage(HttpMethod.Get, "https://api.means.local/multipart?uploads");
        var listUploadsResponse = await SendSignedAsync(client, listUploads, credentials);
        Assert.Equal(HttpStatusCode.OK, listUploadsResponse.StatusCode);
        Assert.Contains(uploadId!, await listUploadsResponse.Content.ReadAsStringAsync());

        var complete = new HttpRequestMessage(HttpMethod.Post, $"https://api.means.local/multipart/big.bin?uploadId={Uri.EscapeDataString(uploadId!)}")
        {
            Content = new StringContent(CompleteMultipartXml((1, firstEtag), (2, secondEtag)), Encoding.UTF8, "application/xml")
        };
        var completeResponse = await SendSignedAsync(client, complete, credentials);
        Assert.Equal(HttpStatusCode.OK, completeResponse.StatusCode);
        var completeXml = await completeResponse.Content.ReadAsStringAsync();
        var multipartEtag = ReadXmlTag(completeXml, "ETag")!.Trim('"');
        Assert.EndsWith("-2", multipartEtag, StringComparison.Ordinal);

        var get = new HttpRequestMessage(HttpMethod.Get, "https://api.means.local/multipart/big.bin");
        var getResponse = await SendSignedAsync(client, get, credentials);
        Assert.Equal(HttpStatusCode.OK, getResponse.StatusCode);
        Assert.Equal(firstPart.Length + secondPart.Length, (await getResponse.Content.ReadAsByteArrayAsync()).Length);
        Assert.Equal("multipart-test", getResponse.Headers.GetValues("x-amz-meta-origin").Single());
        Assert.Equal("\"" + multipartEtag + "\"", getResponse.Headers.ETag?.ToString());

        var list = new HttpRequestMessage(HttpMethod.Get, "https://api.means.local/multipart?list-type=2");
        var listResponse = await SendSignedAsync(client, list, credentials);
        Assert.Equal(HttpStatusCode.OK, listResponse.StatusCode);
        var listXml = await listResponse.Content.ReadAsStringAsync();
        Assert.Contains("<Key>big.bin</Key>", listXml);
        Assert.Contains("<ETag>\"" + multipartEtag + "\"</ETag>", listXml);
    }

    [Fact]
    public async Task MultipartUploadRejectsInvalidCompleteRequestsAndSupportsAbort()
    {
        await using var factory = new MeansWebApplicationFactory();
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://api.means.local")
        });

        var credentials = new SigV4SigningCredentials("meansadmin", "meansadminsecret");
        await SendSignedAsync(client, new HttpRequestMessage(HttpMethod.Put, "https://api.means.local/multipart-errors"), credentials);

        var uploadId = await InitiateMultipartAsync(client, credentials, "multipart-errors", "bad.bin");
        var deleteNonEmptyBucket = new HttpRequestMessage(HttpMethod.Delete, "https://api.means.local/multipart-errors");
        var deleteNonEmptyBucketResponse = await SendSignedAsync(client, deleteNonEmptyBucket, credentials);
        Assert.Equal(HttpStatusCode.Conflict, deleteNonEmptyBucketResponse.StatusCode);
        Assert.Contains("<Code>BucketNotEmpty</Code>", await deleteNonEmptyBucketResponse.Content.ReadAsStringAsync());

        var firstEtag = await UploadPartAsync(client, credentials, "multipart-errors", "bad.bin", uploadId, 1, Encoding.ASCII.GetBytes("small"));
        var secondEtag = await UploadPartAsync(client, credentials, "multipart-errors", "bad.bin", uploadId, 2, Encoding.ASCII.GetBytes("tail"));

        var outOfOrder = await CompleteMultipartAsync(client, credentials, "multipart-errors", "bad.bin", uploadId, (2, secondEtag), (1, firstEtag));
        Assert.Equal(HttpStatusCode.BadRequest, outOfOrder.StatusCode);
        Assert.Contains("<Code>InvalidPartOrder</Code>", await outOfOrder.Content.ReadAsStringAsync());

        var wrongEtag = await CompleteMultipartAsync(client, credentials, "multipart-errors", "bad.bin", uploadId, (1, "00000000000000000000000000000000"), (2, secondEtag));
        Assert.Equal(HttpStatusCode.BadRequest, wrongEtag.StatusCode);
        Assert.Contains("<Code>InvalidPart</Code>", await wrongEtag.Content.ReadAsStringAsync());

        var tooSmall = await CompleteMultipartAsync(client, credentials, "multipart-errors", "bad.bin", uploadId, (1, firstEtag), (2, secondEtag));
        Assert.Equal(HttpStatusCode.BadRequest, tooSmall.StatusCode);
        Assert.Contains("<Code>EntityTooSmall</Code>", await tooSmall.Content.ReadAsStringAsync());

        var abort = new HttpRequestMessage(HttpMethod.Delete, $"https://api.means.local/multipart-errors/bad.bin?uploadId={Uri.EscapeDataString(uploadId)}");
        var abortResponse = await SendSignedAsync(client, abort, credentials);
        Assert.Equal(HttpStatusCode.NoContent, abortResponse.StatusCode);

        var listAfterAbort = new HttpRequestMessage(HttpMethod.Get, $"https://api.means.local/multipart-errors/bad.bin?uploadId={Uri.EscapeDataString(uploadId)}");
        var listAfterAbortResponse = await SendSignedAsync(client, listAfterAbort, credentials);
        Assert.Equal(HttpStatusCode.NotFound, listAfterAbortResponse.StatusCode);
        Assert.Contains("<Code>NoSuchUpload</Code>", await listAfterAbortResponse.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task PresignedMultipartPartUrlIncludesUploadQueryInSignature()
    {
        await using var factory = new MeansWebApplicationFactory();
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://api.means.local")
        });

        var credentials = new SigV4SigningCredentials("meansadmin", "meansadminsecret");
        await SendSignedAsync(client, new HttpRequestMessage(HttpMethod.Put, "https://api.means.local/presigned-multipart"), credentials);
        var uploadId = await InitiateMultipartAsync(client, credentials, "presigned-multipart", "part.bin");

        var signedPart = SigV4RequestSigner.Presign(
            new Uri($"https://api.means.local/presigned-multipart/part.bin?partNumber=1&uploadId={Uri.EscapeDataString(uploadId)}"),
            HttpMethod.Put,
            credentials,
            TimeSpan.FromMinutes(10));
        var putResponse = await client.SendAsync(new HttpRequestMessage(HttpMethod.Put, signedPart)
        {
            Content = new ByteArrayContent(Encoding.ASCII.GetBytes("part"))
        });
        Assert.Equal(HttpStatusCode.OK, putResponse.StatusCode);

        var tampered = new Uri(signedPart.ToString().Replace("partNumber=1", "partNumber=2", StringComparison.Ordinal));
        var tamperedResponse = await client.SendAsync(new HttpRequestMessage(HttpMethod.Put, tampered)
        {
            Content = new ByteArrayContent(Encoding.ASCII.GetBytes("part"))
        });
        Assert.Equal(HttpStatusCode.Forbidden, tamperedResponse.StatusCode);
        Assert.Contains("<Code>SignatureDoesNotMatch</Code>", await tamperedResponse.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task VersioningTaggingAndConditionalHeadersFollowS3Semantics()
    {
        await using var factory = new MeansWebApplicationFactory();
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://api.means.local")
        });

        var credentials = new SigV4SigningCredentials("meansadmin", "meansadminsecret");
        await SendSignedAsync(client, new HttpRequestMessage(HttpMethod.Put, "https://api.means.local/versioned"), credentials);
        var putVersioning = new HttpRequestMessage(HttpMethod.Put, "https://api.means.local/versioned?versioning")
        {
            Content = new StringContent("<VersioningConfiguration><Status>Enabled</Status></VersioningConfiguration>", Encoding.UTF8, "application/xml")
        };
        Assert.Equal(HttpStatusCode.OK, (await SendSignedAsync(client, putVersioning, credentials)).StatusCode);

        var firstPut = await SendSignedAsync(client, new HttpRequestMessage(HttpMethod.Put, "https://api.means.local/versioned/doc.txt")
        {
            Content = new StringContent("first", Encoding.UTF8, "text/plain")
        }, credentials);
        var firstVersion = firstPut.Headers.GetValues("x-amz-version-id").Single();
        var firstEtag = firstPut.Headers.ETag?.Tag ?? throw new InvalidOperationException("Missing ETag.");

        var secondPut = await SendSignedAsync(client, new HttpRequestMessage(HttpMethod.Put, "https://api.means.local/versioned/doc.txt")
        {
            Content = new StringContent("second", Encoding.UTF8, "text/plain")
        }, credentials);
        var secondVersion = secondPut.Headers.GetValues("x-amz-version-id").Single();
        Assert.NotEqual(firstVersion, secondVersion);

        var oldVersion = await SendSignedAsync(client, new HttpRequestMessage(HttpMethod.Get, $"https://api.means.local/versioned/doc.txt?versionId={firstVersion}"), credentials);
        Assert.Equal(HttpStatusCode.OK, oldVersion.StatusCode);
        Assert.Equal("first", await oldVersion.Content.ReadAsStringAsync());

        var notModified = new HttpRequestMessage(HttpMethod.Get, $"https://api.means.local/versioned/doc.txt?versionId={firstVersion}");
        notModified.Headers.TryAddWithoutValidation("If-None-Match", firstEtag);
        Assert.Equal(HttpStatusCode.NotModified, (await SendSignedAsync(client, notModified, credentials)).StatusCode);

        var failedMatch = new HttpRequestMessage(HttpMethod.Get, "https://api.means.local/versioned/doc.txt");
        failedMatch.Headers.TryAddWithoutValidation("If-Match", "\"00000000000000000000000000000000\"");
        var failedMatchResponse = await SendSignedAsync(client, failedMatch, credentials);
        Assert.Equal(HttpStatusCode.PreconditionFailed, failedMatchResponse.StatusCode);

        var noOverwrite = new HttpRequestMessage(HttpMethod.Put, "https://api.means.local/versioned/doc.txt")
        {
            Content = new StringContent("blocked", Encoding.UTF8, "text/plain")
        };
        noOverwrite.Headers.TryAddWithoutValidation("If-None-Match", "*");
        Assert.Equal(HttpStatusCode.PreconditionFailed, (await SendSignedAsync(client, noOverwrite, credentials)).StatusCode);

        var putTags = new HttpRequestMessage(HttpMethod.Put, $"https://api.means.local/versioned/doc.txt?tagging&versionId={firstVersion}")
        {
            Content = new StringContent("<Tagging><TagSet><Tag><Key>kind</Key><Value>old</Value></Tag></TagSet></Tagging>", Encoding.UTF8, "application/xml")
        };
        Assert.Equal(HttpStatusCode.OK, (await SendSignedAsync(client, putTags, credentials)).StatusCode);
        var getTags = await SendSignedAsync(client, new HttpRequestMessage(HttpMethod.Get, $"https://api.means.local/versioned/doc.txt?tagging&versionId={firstVersion}"), credentials);
        Assert.Equal(HttpStatusCode.OK, getTags.StatusCode);
        Assert.Contains("<Key>kind</Key><Value>old</Value>", await getTags.Content.ReadAsStringAsync());

        var deleteCurrent = await SendSignedAsync(client, new HttpRequestMessage(HttpMethod.Delete, "https://api.means.local/versioned/doc.txt"), credentials);
        Assert.Equal(HttpStatusCode.NoContent, deleteCurrent.StatusCode);
        Assert.Equal("true", deleteCurrent.Headers.GetValues("x-amz-delete-marker").Single());
        var deleteMarkerVersion = deleteCurrent.Headers.GetValues("x-amz-version-id").Single();

        var listVersions = await SendSignedAsync(client, new HttpRequestMessage(HttpMethod.Get, "https://api.means.local/versioned?versions&prefix=doc.txt&max-keys=2"), credentials);
        Assert.Equal(HttpStatusCode.OK, listVersions.StatusCode);
        var listVersionsXml = await listVersions.Content.ReadAsStringAsync();
        Assert.Contains("<DeleteMarker><Key>doc.txt</Key><VersionId>" + deleteMarkerVersion + "</VersionId><IsLatest>true</IsLatest>", listVersionsXml);
        Assert.Contains("<VersionId>" + secondVersion + "</VersionId><IsLatest>false</IsLatest>", listVersionsXml);
        Assert.Contains("<IsTruncated>true</IsTruncated>", listVersionsXml);
        Assert.Contains("<NextKeyMarker>doc.txt</NextKeyMarker>", listVersionsXml);

        var listVersionsNext = await SendSignedAsync(
            client,
            new HttpRequestMessage(HttpMethod.Get, $"https://api.means.local/versioned?versions&prefix=doc.txt&key-marker=doc.txt&version-id-marker={secondVersion}"),
            credentials);
        Assert.Equal(HttpStatusCode.OK, listVersionsNext.StatusCode);
        var listVersionsNextXml = await listVersionsNext.Content.ReadAsStringAsync();
        Assert.Contains("<VersionId>" + firstVersion + "</VersionId><IsLatest>false</IsLatest>", listVersionsNextXml);
        Assert.DoesNotContain("<VersionId>" + secondVersion + "</VersionId>", listVersionsNextXml);

        var currentAfterDelete = await SendSignedAsync(client, new HttpRequestMessage(HttpMethod.Get, "https://api.means.local/versioned/doc.txt"), credentials);
        Assert.Equal(HttpStatusCode.NotFound, currentAfterDelete.StatusCode);
        var oldAfterDelete = await SendSignedAsync(client, new HttpRequestMessage(HttpMethod.Get, $"https://api.means.local/versioned/doc.txt?versionId={secondVersion}"), credentials);
        Assert.Equal(HttpStatusCode.OK, oldAfterDelete.StatusCode);

        var removeDeleteMarker = await SendSignedAsync(client, new HttpRequestMessage(HttpMethod.Delete, $"https://api.means.local/versioned/doc.txt?versionId={deleteMarkerVersion}"), credentials);
        Assert.Equal(HttpStatusCode.NoContent, removeDeleteMarker.StatusCode);
        var restoredCurrent = await SendSignedAsync(client, new HttpRequestMessage(HttpMethod.Get, "https://api.means.local/versioned/doc.txt"), credentials);
        Assert.Equal(HttpStatusCode.OK, restoredCurrent.StatusCode);
        Assert.Equal("second", await restoredCurrent.Content.ReadAsStringAsync());

        Assert.Equal(HttpStatusCode.OK, (await SendSignedAsync(client, new HttpRequestMessage(HttpMethod.Put, "https://api.means.local/versioned/folder/a.txt")
        {
            Content = new StringContent("nested", Encoding.UTF8, "text/plain")
        }, credentials)).StatusCode);
        var versionsWithDelimiter = await SendSignedAsync(client, new HttpRequestMessage(HttpMethod.Get, "https://api.means.local/versioned?versions&delimiter=/"), credentials);
        Assert.Equal(HttpStatusCode.OK, versionsWithDelimiter.StatusCode);
        Assert.Contains("<CommonPrefixes><Prefix>folder/</Prefix></CommonPrefixes>", await versionsWithDelimiter.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task VersioningOffAndSuspendedDoNotCreateVersionsOrReturnVersionHeaders()
    {
        await using var factory = new MeansWebApplicationFactory();
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://api.means.local")
        });

        var credentials = new SigV4SigningCredentials("meansadmin", "meansadminsecret");
        await SendSignedAsync(client, new HttpRequestMessage(HttpMethod.Put, "https://api.means.local/unversioned"), credentials);

        var put1 = await SendSignedAsync(client, new HttpRequestMessage(HttpMethod.Put, "https://api.means.local/unversioned/doc.txt")
        {
            Content = new StringContent("first", Encoding.UTF8, "text/plain")
        }, credentials);
        Assert.Equal(HttpStatusCode.OK, put1.StatusCode);
        Assert.False(put1.Headers.Contains("x-amz-version-id"));

        var put2 = await SendSignedAsync(client, new HttpRequestMessage(HttpMethod.Put, "https://api.means.local/unversioned/doc.txt")
        {
            Content = new StringContent("second", Encoding.UTF8, "text/plain")
        }, credentials);
        Assert.Equal(HttpStatusCode.OK, put2.StatusCode);
        Assert.False(put2.Headers.Contains("x-amz-version-id"));

        var copy = new HttpRequestMessage(HttpMethod.Put, "https://api.means.local/unversioned/copy.txt");
        copy.Headers.TryAddWithoutValidation("x-amz-copy-source", "/unversioned/doc.txt");
        var copyResponse = await SendSignedAsync(client, copy, credentials);
        Assert.Equal(HttpStatusCode.OK, copyResponse.StatusCode);
        Assert.False(copyResponse.Headers.Contains("x-amz-version-id"));

        var uploadId = await InitiateMultipartAsync(client, credentials, "unversioned", "multi.bin");
        var partEtag = await UploadPartAsync(client, credentials, "unversioned", "multi.bin", uploadId, 1, Encoding.UTF8.GetBytes("part"));
        var completeResponse = await CompleteMultipartAsync(client, credentials, "unversioned", "multi.bin", uploadId, (1, partEtag));
        Assert.Equal(HttpStatusCode.OK, completeResponse.StatusCode);
        Assert.False(completeResponse.Headers.Contains("x-amz-version-id"));

        var getResponse = await SendSignedAsync(client, new HttpRequestMessage(HttpMethod.Get, "https://api.means.local/unversioned/doc.txt"), credentials);
        Assert.Equal(HttpStatusCode.OK, getResponse.StatusCode);
        Assert.Equal("second", await getResponse.Content.ReadAsStringAsync());
        Assert.False(getResponse.Headers.Contains("x-amz-version-id"));

        var headResponse = await SendSignedAsync(client, new HttpRequestMessage(HttpMethod.Head, "https://api.means.local/unversioned/doc.txt"), credentials);
        Assert.Equal(HttpStatusCode.OK, headResponse.StatusCode);
        Assert.False(headResponse.Headers.Contains("x-amz-version-id"));

        var putTags = new HttpRequestMessage(HttpMethod.Put, "https://api.means.local/unversioned/doc.txt?tagging")
        {
            Content = new StringContent("<Tagging><TagSet><Tag><Key>k</Key><Value>v</Value></Tag></TagSet></Tagging>", Encoding.UTF8, "application/xml")
        };
        Assert.Equal(HttpStatusCode.OK, (await SendSignedAsync(client, putTags, credentials)).StatusCode);

        var listVersionsOff = await SendSignedAsync(client, new HttpRequestMessage(HttpMethod.Get, "https://api.means.local/unversioned?versions"), credentials);
        Assert.Equal(HttpStatusCode.OK, listVersionsOff.StatusCode);
        var listVersionsOffXml = await listVersionsOff.Content.ReadAsStringAsync();
        Assert.DoesNotContain("<Version>", listVersionsOffXml);
        Assert.DoesNotContain("<DeleteMarker>", listVersionsOffXml);

        // Enable versioning: Put, Copy, Multipart, and Get should now return x-amz-version-id.
        var enableVersioning = new HttpRequestMessage(HttpMethod.Put, "https://api.means.local/unversioned?versioning")
        {
            Content = new StringContent("<VersioningConfiguration><Status>Enabled</Status></VersioningConfiguration>", Encoding.UTF8, "application/xml")
        };
        Assert.Equal(HttpStatusCode.OK, (await SendSignedAsync(client, enableVersioning, credentials)).StatusCode);

        var enabledPut = await SendSignedAsync(client, new HttpRequestMessage(HttpMethod.Put, "https://api.means.local/unversioned/doc.txt")
        {
            Content = new StringContent("versioned-body", Encoding.UTF8, "text/plain")
        }, credentials);
        Assert.Equal(HttpStatusCode.OK, enabledPut.StatusCode);
        var savedVersionId = enabledPut.Headers.GetValues("x-amz-version-id").Single();

        var enabledCopy = new HttpRequestMessage(HttpMethod.Put, "https://api.means.local/unversioned/copy-versioned.txt");
        enabledCopy.Headers.TryAddWithoutValidation("x-amz-copy-source", "/unversioned/doc.txt");
        var enabledCopyResponse = await SendSignedAsync(client, enabledCopy, credentials);
        Assert.Equal(HttpStatusCode.OK, enabledCopyResponse.StatusCode);
        Assert.True(enabledCopyResponse.Headers.Contains("x-amz-version-id"));

        var versionedUploadId = await InitiateMultipartAsync(client, credentials, "unversioned", "multi-versioned.bin");
        var versionedPartEtag = await UploadPartAsync(client, credentials, "unversioned", "multi-versioned.bin", versionedUploadId, 1, Encoding.UTF8.GetBytes("part"));
        var versionedComplete = await CompleteMultipartAsync(client, credentials, "unversioned", "multi-versioned.bin", versionedUploadId, (1, versionedPartEtag));
        Assert.Equal(HttpStatusCode.OK, versionedComplete.StatusCode);
        Assert.True(versionedComplete.Headers.Contains("x-amz-version-id"));

        var enabledGet = await SendSignedAsync(client, new HttpRequestMessage(HttpMethod.Get, "https://api.means.local/unversioned/doc.txt"), credentials);
        Assert.Equal(savedVersionId, enabledGet.Headers.GetValues("x-amz-version-id").Single());

        // Suspend versioning: new writes do not create versions, while previous protected versions stay readable.
        var suspendVersioning = new HttpRequestMessage(HttpMethod.Put, "https://api.means.local/unversioned?versioning")
        {
            Content = new StringContent("<VersioningConfiguration><Status>Suspended</Status></VersioningConfiguration>", Encoding.UTF8, "application/xml")
        };
        Assert.Equal(HttpStatusCode.OK, (await SendSignedAsync(client, suspendVersioning, credentials)).StatusCode);

        var suspendedPut = await SendSignedAsync(client, new HttpRequestMessage(HttpMethod.Put, "https://api.means.local/unversioned/doc.txt")
        {
            Content = new StringContent("suspended-body", Encoding.UTF8, "text/plain")
        }, credentials);
        Assert.Equal(HttpStatusCode.OK, suspendedPut.StatusCode);
        Assert.False(suspendedPut.Headers.Contains("x-amz-version-id"));

        var listVersionsSuspended = await SendSignedAsync(client, new HttpRequestMessage(HttpMethod.Get, "https://api.means.local/unversioned?versions&prefix=doc.txt"), credentials);
        var listVersionsSuspendedXml = await listVersionsSuspended.Content.ReadAsStringAsync();
        Assert.Contains("<VersionId>" + savedVersionId + "</VersionId><IsLatest>false</IsLatest>", listVersionsSuspendedXml);
        Assert.Equal(1, listVersionsSuspendedXml.Split("<Version>", StringSplitOptions.None).Length - 1);

        var oldProtectedRead = await SendSignedAsync(client, new HttpRequestMessage(HttpMethod.Get, $"https://api.means.local/unversioned/doc.txt?versionId={savedVersionId}"), credentials);
        Assert.Equal(HttpStatusCode.OK, oldProtectedRead.StatusCode);
        Assert.Equal("versioned-body", await oldProtectedRead.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task CopyObjectMetadataDirectiveAndUploadPartCopyWork()
    {
        await using var factory = new MeansWebApplicationFactory();
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://api.means.local")
        });

        var credentials = new SigV4SigningCredentials("meansadmin", "meansadminsecret");
        await SendSignedAsync(client, new HttpRequestMessage(HttpMethod.Put, "https://api.means.local/copyplus"), credentials);
        var putSource = new HttpRequestMessage(HttpMethod.Put, "https://api.means.local/copyplus/source.txt")
        {
            Content = new StringContent("copy-source-body", Encoding.UTF8, "text/plain")
        };
        putSource.Headers.TryAddWithoutValidation("x-amz-meta-original", "yes");
        Assert.Equal(HttpStatusCode.OK, (await SendSignedAsync(client, putSource, credentials)).StatusCode);

        var copyReplace = new HttpRequestMessage(HttpMethod.Put, "https://api.means.local/copyplus/replaced.txt");
        copyReplace.Headers.TryAddWithoutValidation("x-amz-copy-source", "/copyplus/source.txt");
        copyReplace.Headers.TryAddWithoutValidation("x-amz-metadata-directive", "REPLACE");
        copyReplace.Headers.TryAddWithoutValidation("x-amz-meta-replaced", "true");
        copyReplace.Content = new ByteArrayContent([]);
        copyReplace.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/octet-stream");
        Assert.Equal(HttpStatusCode.OK, (await SendSignedAsync(client, copyReplace, credentials)).StatusCode);
        var copied = await SendSignedAsync(client, new HttpRequestMessage(HttpMethod.Get, "https://api.means.local/copyplus/replaced.txt"), credentials);
        Assert.Equal("copy-source-body", await copied.Content.ReadAsStringAsync());
        Assert.Equal("true", copied.Headers.GetValues("x-amz-meta-replaced").Single());
        Assert.False(copied.Headers.Contains("x-amz-meta-original"));

        var uploadId = await InitiateMultipartAsync(client, credentials, "copyplus", "assembled.txt");
        var partCopy = new HttpRequestMessage(HttpMethod.Put, $"https://api.means.local/copyplus/assembled.txt?partNumber=1&uploadId={Uri.EscapeDataString(uploadId)}");
        partCopy.Headers.TryAddWithoutValidation("x-amz-copy-source", "/copyplus/source.txt");
        partCopy.Headers.TryAddWithoutValidation("x-amz-copy-source-range", "bytes=0-3");
        var partCopyResponse = await SendSignedAsync(client, partCopy, credentials);
        Assert.Equal(HttpStatusCode.OK, partCopyResponse.StatusCode);
        var partEtag = ReadXmlTag(await partCopyResponse.Content.ReadAsStringAsync(), "ETag")!.Trim('"');

        var complete = await CompleteMultipartAsync(client, credentials, "copyplus", "assembled.txt", uploadId, (1, partEtag));
        Assert.Equal(HttpStatusCode.OK, complete.StatusCode);
        var assembled = await SendSignedAsync(client, new HttpRequestMessage(HttpMethod.Get, "https://api.means.local/copyplus/assembled.txt"), credentials);
        Assert.Equal("copy", await assembled.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task BucketCorsLifecycleAndNotificationSubresourcesRoundTrip()
    {
        await using var factory = new MeansWebApplicationFactory();
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://api.means.local")
        });

        var credentials = new SigV4SigningCredentials("meansadmin", "meansadminsecret");
        await SendSignedAsync(client, new HttpRequestMessage(HttpMethod.Put, "https://api.means.local/controls"), credentials);

        var corsXml = """
            <CORSConfiguration>
              <CORSRule>
                <AllowedOrigin>https://console.example</AllowedOrigin>
                <AllowedMethod>PUT</AllowedMethod>
                <AllowedHeader>*</AllowedHeader>
                <ExposeHeader>ETag</ExposeHeader>
                <MaxAgeSeconds>600</MaxAgeSeconds>
              </CORSRule>
            </CORSConfiguration>
            """;
        var putCors = new HttpRequestMessage(HttpMethod.Put, "https://api.means.local/controls?cors")
        {
            Content = new StringContent(corsXml, Encoding.UTF8, "application/xml")
        };
        Assert.Equal(HttpStatusCode.OK, (await SendSignedAsync(client, putCors, credentials)).StatusCode);
        var preflight = new HttpRequestMessage(HttpMethod.Options, "https://api.means.local/controls/object.txt");
        preflight.Headers.TryAddWithoutValidation("Origin", "https://console.example");
        preflight.Headers.TryAddWithoutValidation("Access-Control-Request-Method", "PUT");
        var preflightResponse = await client.SendAsync(preflight);
        Assert.Equal(HttpStatusCode.OK, preflightResponse.StatusCode);
        Assert.Equal("https://console.example", preflightResponse.Headers.GetValues("Access-Control-Allow-Origin").Single());

        var lifecycleXml = """
            <LifecycleConfiguration>
              <Rule>
                <ID>expire-temp</ID>
                <Status>Enabled</Status>
                <Filter><Prefix>tmp/</Prefix></Filter>
                <Expiration><Days>1</Days></Expiration>
                <NoncurrentVersionExpiration><NoncurrentDays>1</NoncurrentDays></NoncurrentVersionExpiration>
                <AbortIncompleteMultipartUpload><DaysAfterInitiation>1</DaysAfterInitiation></AbortIncompleteMultipartUpload>
              </Rule>
            </LifecycleConfiguration>
            """;
        var putLifecycle = new HttpRequestMessage(HttpMethod.Put, "https://api.means.local/controls?lifecycle")
        {
            Content = new StringContent(lifecycleXml, Encoding.UTF8, "application/xml")
        };
        Assert.Equal(HttpStatusCode.OK, (await SendSignedAsync(client, putLifecycle, credentials)).StatusCode);
        var getLifecycle = await SendSignedAsync(client, new HttpRequestMessage(HttpMethod.Get, "https://api.means.local/controls?lifecycle"), credentials);
        Assert.Equal(HttpStatusCode.OK, getLifecycle.StatusCode);
        Assert.Contains("<ID>expire-temp</ID>", await getLifecycle.Content.ReadAsStringAsync());

        var notificationXml = "<NotificationConfiguration><TopicConfiguration><Id>reserve</Id><Topic>arn:means:topic</Topic><Event>s3:ObjectCreated:*</Event></TopicConfiguration></NotificationConfiguration>";
        var putNotification = new HttpRequestMessage(HttpMethod.Put, "https://api.means.local/controls?notification")
        {
            Content = new StringContent(notificationXml, Encoding.UTF8, "application/xml")
        };
        Assert.Equal(HttpStatusCode.OK, (await SendSignedAsync(client, putNotification, credentials)).StatusCode);
        var getNotification = await SendSignedAsync(client, new HttpRequestMessage(HttpMethod.Get, "https://api.means.local/controls?notification"), credentials);
        Assert.Equal(HttpStatusCode.OK, getNotification.StatusCode);
        Assert.Contains("<Topic>arn:means:topic</Topic>", await getNotification.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task AccessKeyPolicyRestrictsSignedRequestsAndLeavesAnonymousBucketPolicyIntact()
    {
        await using var factory = new MeansWebApplicationFactory();
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://api.means.local")
        });

        var admin = new SigV4SigningCredentials("meansadmin", "meansadminsecret");
        await SendSignedAsync(client, new HttpRequestMessage(HttpMethod.Put, "https://api.means.local/chats"), admin);
        await SendSignedAsync(client, new HttpRequestMessage(HttpMethod.Put, "https://api.means.local/other"), admin);

        const string publicReadPolicy = """
            {
              "Version": "2012-10-17",
              "Statement": [
                {
                  "Effect": "Allow",
                  "Principal": "*",
                  "Action": "s3:GetObject",
                  "Resource": "arn:aws:s3:::chats/*"
                }
              ]
            }
            """;
        var putBucketPolicy = new HttpRequestMessage(HttpMethod.Put, "https://api.means.local/chats?policy")
        {
            Content = new StringContent(publicReadPolicy, Encoding.UTF8, "application/json")
        };
        Assert.Equal(HttpStatusCode.NoContent, (await SendSignedAsync(client, putBucketPolicy, admin)).StatusCode);

        const string accessKeyPolicy = """
            {
              "Version": "2012-10-17",
              "Statement": [
                {
                  "Effect": "Allow",
                  "Action": ["s3:ListBucket", "s3:GetObject", "s3:PutObject"],
                  "Resource": ["arn:aws:s3:::chats", "arn:aws:s3:::chats/*"]
                }
              ]
            }
            """;

        using var consoleClient = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"),
            HandleCookies = true
        });
        var login = await consoleClient.PostAsJsonAsync(
            "/api/console/auth/login",
            new { userName = "admin", password = "meansadmin" });
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);

        var createKey = await consoleClient.PostAsJsonAsync(
            "/api/console/access-keys",
            new { accessKey = "scoped-key", policy = accessKeyPolicy });
        Assert.Equal(HttpStatusCode.Created, createKey.StatusCode);
        using var createDocument = JsonDocument.Parse(await createKey.Content.ReadAsStringAsync());
        var secretKey = createDocument.RootElement.GetProperty("secretKey").GetString();
        Assert.False(string.IsNullOrWhiteSpace(secretKey));
        Assert.True(createDocument.RootElement.GetProperty("hasPolicy").GetBoolean());

        var scoped = new SigV4SigningCredentials("scoped-key", secretKey!);
        var allowedPut = new HttpRequestMessage(HttpMethod.Put, "https://api.means.local/chats/thread-1.json")
        {
            Content = new StringContent("{\"ok\":true}", Encoding.UTF8, "application/json")
        };
        Assert.Equal(HttpStatusCode.OK, (await SendSignedAsync(client, allowedPut, scoped)).StatusCode);

        var deniedOtherBucket = new HttpRequestMessage(HttpMethod.Put, "https://api.means.local/other/file.txt")
        {
            Content = new StringContent("nope", Encoding.UTF8, "text/plain")
        };
        var deniedOtherResponse = await SendSignedAsync(client, deniedOtherBucket, scoped);
        Assert.Equal(HttpStatusCode.Forbidden, deniedOtherResponse.StatusCode);
        Assert.Contains("<Code>AccessDenied</Code>", await deniedOtherResponse.Content.ReadAsStringAsync());

        var deniedDelete = new HttpRequestMessage(HttpMethod.Delete, "https://api.means.local/chats/thread-1.json");
        var deniedDeleteResponse = await SendSignedAsync(client, deniedDelete, scoped);
        Assert.Equal(HttpStatusCode.Forbidden, deniedDeleteResponse.StatusCode);

        var unrestrictedCreate = await consoleClient.PostAsJsonAsync(
            "/api/console/access-keys",
            new { accessKey = "open-key" });
        Assert.Equal(HttpStatusCode.Created, unrestrictedCreate.StatusCode);
        using var openDocument = JsonDocument.Parse(await unrestrictedCreate.Content.ReadAsStringAsync());
        var openSecret = openDocument.RootElement.GetProperty("secretKey").GetString();
        Assert.False(openDocument.RootElement.GetProperty("hasPolicy").GetBoolean());
        var open = new SigV4SigningCredentials("open-key", openSecret!);
        var openPut = new HttpRequestMessage(HttpMethod.Put, "https://api.means.local/other/open.txt")
        {
            Content = new StringContent("open", Encoding.UTF8, "text/plain")
        };
        Assert.Equal(HttpStatusCode.OK, (await SendSignedAsync(client, openPut, open)).StatusCode);

        const string bucketDenyPolicy = """
            {
              "Version": "2012-10-17",
              "Statement": [
                {
                  "Effect": "Allow",
                  "Principal": "*",
                  "Action": "s3:GetObject",
                  "Resource": "arn:aws:s3:::chats/*"
                },
                {
                  "Effect": "Deny",
                  "Principal": "*",
                  "Action": "s3:GetObject",
                  "Resource": "arn:aws:s3:::chats/secret/*"
                }
              ]
            }
            """;
        var replaceBucketPolicy = new HttpRequestMessage(HttpMethod.Put, "https://api.means.local/chats?policy")
        {
            Content = new StringContent(bucketDenyPolicy, Encoding.UTF8, "application/json")
        };
        Assert.Equal(HttpStatusCode.NoContent, (await SendSignedAsync(client, replaceBucketPolicy, admin)).StatusCode);

        var secretPut = new HttpRequestMessage(HttpMethod.Put, "https://api.means.local/chats/secret/hidden.txt")
        {
            Content = new StringContent("hidden", Encoding.UTF8, "text/plain")
        };
        Assert.Equal(HttpStatusCode.OK, (await SendSignedAsync(client, secretPut, admin)).StatusCode);

        var secretGet = new HttpRequestMessage(HttpMethod.Get, "https://api.means.local/chats/secret/hidden.txt");
        var secretGetResponse = await SendSignedAsync(client, secretGet, scoped);
        Assert.Equal(HttpStatusCode.Forbidden, secretGetResponse.StatusCode);
        Assert.Contains("bucket policy", await secretGetResponse.Content.ReadAsStringAsync());

        var anonymousAllowed = await client.GetAsync("https://api.means.local/chats/thread-1.json");
        Assert.Equal(HttpStatusCode.OK, anonymousAllowed.StatusCode);
    }

    [Fact]
    public async Task ListObjectsV1PaginatesWithMarkerAndCollapsesDelimiters()
    {
        await using var factory = new MeansWebApplicationFactory();
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://api.means.local")
        });

        var credentials = new SigV4SigningCredentials("meansadmin", "meansadminsecret");
        await SendSignedAsync(client, new HttpRequestMessage(HttpMethod.Put, "https://api.means.local/listing"), credentials);
        foreach (var key in new[] { "a.txt", "b.txt", "c.txt", "folder/one.txt", "folder/two.txt" })
        {
            var put = new HttpRequestMessage(HttpMethod.Put, "https://api.means.local/listing/" + key)
            {
                Content = new StringContent("payload", Encoding.UTF8, "text/plain")
            };
            Assert.Equal(HttpStatusCode.OK, (await SendSignedAsync(client, put, credentials)).StatusCode);
        }

        // No list-type parameter selects the original ListObjects, which is what s3fs sends by default.
        var firstPage = await SendSignedAsync(
            client,
            new HttpRequestMessage(HttpMethod.Get, "https://api.means.local/listing?delimiter=/&max-keys=2"),
            credentials);
        Assert.Equal(HttpStatusCode.OK, firstPage.StatusCode);
        var firstXml = await firstPage.Content.ReadAsStringAsync();
        Assert.Contains("<Key>a.txt</Key>", firstXml);
        Assert.Contains("<Key>b.txt</Key>", firstXml);
        Assert.DoesNotContain("<Key>c.txt</Key>", firstXml);
        Assert.Contains("<IsTruncated>true</IsTruncated>", firstXml);
        Assert.Contains("<MaxKeys>2</MaxKeys>", firstXml);
        Assert.Equal("b.txt", ReadXmlTag(firstXml, "NextMarker"));

        var secondPage = await SendSignedAsync(
            client,
            new HttpRequestMessage(HttpMethod.Get, "https://api.means.local/listing?delimiter=/&max-keys=2&marker=b.txt"),
            credentials);
        var secondXml = await secondPage.Content.ReadAsStringAsync();
        Assert.Equal("b.txt", ReadXmlTag(secondXml, "Marker"));
        Assert.Contains("<Key>c.txt</Key>", secondXml);
        Assert.Contains("<Prefix>folder/</Prefix>", secondXml);
        Assert.Contains("<IsTruncated>false</IsTruncated>", secondXml);

        // Resuming from a returned CommonPrefix must skip that whole prefix instead of repeating it.
        var afterPrefix = await SendSignedAsync(
            client,
            new HttpRequestMessage(HttpMethod.Get, "https://api.means.local/listing?delimiter=/&marker=folder/"),
            credentials);
        var afterPrefixXml = await afterPrefix.Content.ReadAsStringAsync();
        Assert.DoesNotContain("<Contents>", afterPrefixXml);
        Assert.DoesNotContain("<CommonPrefixes>", afterPrefixXml);
    }

    [Fact]
    public async Task ListObjectsV2SupportsStartAfterAndUrlEncoding()
    {
        await using var factory = new MeansWebApplicationFactory();
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://api.means.local")
        });

        var credentials = new SigV4SigningCredentials("meansadmin", "meansadminsecret");
        await SendSignedAsync(client, new HttpRequestMessage(HttpMethod.Put, "https://api.means.local/listing-v2"), credentials);
        foreach (var key in new[] { "a.txt", "b.txt", "folder/one.txt" })
        {
            var put = new HttpRequestMessage(HttpMethod.Put, "https://api.means.local/listing-v2/" + key)
            {
                Content = new StringContent("payload", Encoding.UTF8, "text/plain")
            };
            Assert.Equal(HttpStatusCode.OK, (await SendSignedAsync(client, put, credentials)).StatusCode);
        }

        var startAfter = await SendSignedAsync(
            client,
            new HttpRequestMessage(HttpMethod.Get, "https://api.means.local/listing-v2?list-type=2&start-after=a.txt"),
            credentials);
        var startAfterXml = await startAfter.Content.ReadAsStringAsync();
        Assert.DoesNotContain("<Key>a.txt</Key>", startAfterXml);
        Assert.Contains("<Key>b.txt</Key>", startAfterXml);
        Assert.Contains("<StartAfter>a.txt</StartAfter>", startAfterXml);
        // MaxKeys echoes the request limit rather than the number of returned keys.
        Assert.Contains("<MaxKeys>1000</MaxKeys>", startAfterXml);
        Assert.Contains("<KeyCount>2</KeyCount>", startAfterXml);

        var encoded = await SendSignedAsync(
            client,
            new HttpRequestMessage(HttpMethod.Get, "https://api.means.local/listing-v2?list-type=2&encoding-type=url&prefix=folder/"),
            credentials);
        var encodedXml = await encoded.Content.ReadAsStringAsync();
        Assert.Contains("<EncodingType>url</EncodingType>", encodedXml);
        Assert.Contains("<Key>folder%2Fone.txt</Key>", encodedXml);
        Assert.Contains("<Prefix>folder%2F</Prefix>", encodedXml);

        var invalidEncoding = await SendSignedAsync(
            client,
            new HttpRequestMessage(HttpMethod.Get, "https://api.means.local/listing-v2?list-type=2&encoding-type=base64"),
            credentials);
        Assert.Equal(HttpStatusCode.BadRequest, invalidEncoding.StatusCode);
        Assert.Contains("<Code>InvalidArgument</Code>", await invalidEncoding.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task GetBucketLocationReportsConfiguredRegion()
    {
        await using var factory = new MeansWebApplicationFactory(new Dictionary<string, string?>
        {
            ["Means:S3:Region"] = "cn-hangzhou"
        });
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://api.means.local")
        });

        var credentials = new SigV4SigningCredentials("meansadmin", "meansadminsecret");
        var create = await SendSignedAsync(client, new HttpRequestMessage(HttpMethod.Put, "https://api.means.local/regional"), credentials);
        Assert.Equal("cn-hangzhou", create.Headers.GetValues("x-amz-bucket-region").Single());

        var head = await SendSignedAsync(client, new HttpRequestMessage(HttpMethod.Head, "https://api.means.local/regional"), credentials);
        Assert.Equal("cn-hangzhou", head.Headers.GetValues("x-amz-bucket-region").Single());

        var location = await SendSignedAsync(client, new HttpRequestMessage(HttpMethod.Get, "https://api.means.local/regional?location"), credentials);
        Assert.Equal(HttpStatusCode.OK, location.StatusCode);
        var locationXml = await location.Content.ReadAsStringAsync();
        Assert.Contains("<LocationConstraint", locationXml);
        Assert.Contains("cn-hangzhou", locationXml);

        var missing = await SendSignedAsync(client, new HttpRequestMessage(HttpMethod.Get, "https://api.means.local/absent-bucket?location"), credentials);
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        Assert.Contains("<Code>NoSuchBucket</Code>", await missing.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task DeleteObjectsRemovesManyKeysInOneRequest()
    {
        await using var factory = new MeansWebApplicationFactory();
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://api.means.local")
        });

        var credentials = new SigV4SigningCredentials("meansadmin", "meansadminsecret");
        await SendSignedAsync(client, new HttpRequestMessage(HttpMethod.Put, "https://api.means.local/bulk"), credentials);
        foreach (var key in new[] { "one.txt", "two.txt", "three.txt" })
        {
            var put = new HttpRequestMessage(HttpMethod.Put, "https://api.means.local/bulk/" + key)
            {
                Content = new StringContent("payload", Encoding.UTF8, "text/plain")
            };
            Assert.Equal(HttpStatusCode.OK, (await SendSignedAsync(client, put, credentials)).StatusCode);
        }

        // A key that never existed is reported as deleted, matching S3.
        var delete = new HttpRequestMessage(HttpMethod.Post, "https://api.means.local/bulk?delete")
        {
            Content = new StringContent(
                "<Delete><Object><Key>one.txt</Key></Object><Object><Key>two.txt</Key></Object><Object><Key>absent.txt</Key></Object></Delete>",
                Encoding.UTF8,
                "application/xml")
        };
        var deleteResponse = await SendSignedAsync(client, delete, credentials);
        Assert.Equal(HttpStatusCode.OK, deleteResponse.StatusCode);
        var deleteXml = await deleteResponse.Content.ReadAsStringAsync();
        Assert.Contains("<Key>one.txt</Key>", deleteXml);
        Assert.Contains("<Key>two.txt</Key>", deleteXml);
        Assert.Contains("<Key>absent.txt</Key>", deleteXml);
        Assert.DoesNotContain("<Error>", deleteXml);

        var deletedGet = await SendSignedAsync(client, new HttpRequestMessage(HttpMethod.Get, "https://api.means.local/bulk/one.txt"), credentials);
        Assert.Equal(HttpStatusCode.NotFound, deletedGet.StatusCode);
        var survivorGet = await SendSignedAsync(client, new HttpRequestMessage(HttpMethod.Get, "https://api.means.local/bulk/three.txt"), credentials);
        Assert.Equal(HttpStatusCode.OK, survivorGet.StatusCode);

        var quiet = new HttpRequestMessage(HttpMethod.Post, "https://api.means.local/bulk?delete")
        {
            Content = new StringContent(
                "<Delete><Quiet>true</Quiet><Object><Key>three.txt</Key></Object></Delete>",
                Encoding.UTF8,
                "application/xml")
        };
        var quietXml = await (await SendSignedAsync(client, quiet, credentials)).Content.ReadAsStringAsync();
        Assert.DoesNotContain("<Deleted>", quietXml);

        var emptyDelete = new HttpRequestMessage(HttpMethod.Post, "https://api.means.local/bulk?delete")
        {
            Content = new StringContent("<Delete></Delete>", Encoding.UTF8, "application/xml")
        };
        var emptyResponse = await SendSignedAsync(client, emptyDelete, credentials);
        Assert.Equal(HttpStatusCode.BadRequest, emptyResponse.StatusCode);
        Assert.Contains("<Code>MalformedXML</Code>", await emptyResponse.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task AclSubresourcesReflectPolicyAndRejectUnsupportedGrants()
    {
        await using var factory = new MeansWebApplicationFactory();
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://api.means.local")
        });

        var credentials = new SigV4SigningCredentials("meansadmin", "meansadminsecret");
        await SendSignedAsync(client, new HttpRequestMessage(HttpMethod.Put, "https://api.means.local/acls"), credentials);
        var put = new HttpRequestMessage(HttpMethod.Put, "https://api.means.local/acls/report.txt")
        {
            Content = new StringContent("payload", Encoding.UTF8, "text/plain")
        };
        put.Headers.TryAddWithoutValidation("x-amz-acl", "private");
        Assert.Equal(HttpStatusCode.OK, (await SendSignedAsync(client, put, credentials)).StatusCode);

        var bucketAcl = await SendSignedAsync(client, new HttpRequestMessage(HttpMethod.Get, "https://api.means.local/acls?acl"), credentials);
        Assert.Equal(HttpStatusCode.OK, bucketAcl.StatusCode);
        var bucketAclXml = await bucketAcl.Content.ReadAsStringAsync();
        Assert.Contains("<Permission>FULL_CONTROL</Permission>", bucketAclXml);
        Assert.DoesNotContain("AllUsers", bucketAclXml);

        var objectAcl = await SendSignedAsync(client, new HttpRequestMessage(HttpMethod.Get, "https://api.means.local/acls/report.txt?acl"), credentials);
        Assert.DoesNotContain("AllUsers", await objectAcl.Content.ReadAsStringAsync());

        var policy = """
            {
              "Statement": [
                {
                  "Effect": "Allow",
                  "Principal": "*",
                  "Action": "s3:GetObject",
                  "Resource": "arn:aws:s3:::acls/*"
                }
              ]
            }
            """;
        var putPolicy = new HttpRequestMessage(HttpMethod.Put, "https://api.means.local/acls?policy")
        {
            Content = new StringContent(policy, Encoding.UTF8, "application/json")
        };
        Assert.Equal(HttpStatusCode.NoContent, (await SendSignedAsync(client, putPolicy, credentials)).StatusCode);

        // A policy that grants anonymous reads must surface as a public-read grant.
        var publicAcl = await SendSignedAsync(client, new HttpRequestMessage(HttpMethod.Get, "https://api.means.local/acls/report.txt?acl"), credentials);
        var publicAclXml = await publicAcl.Content.ReadAsStringAsync();
        Assert.Contains("AllUsers", publicAclXml);
        Assert.Contains("<Permission>READ</Permission>", publicAclXml);

        var acceptedAcl = new HttpRequestMessage(HttpMethod.Put, "https://api.means.local/acls?acl");
        acceptedAcl.Headers.TryAddWithoutValidation("x-amz-acl", "private");
        Assert.Equal(HttpStatusCode.OK, (await SendSignedAsync(client, acceptedAcl, credentials)).StatusCode);

        var rejectedAcl = new HttpRequestMessage(HttpMethod.Put, "https://api.means.local/acls?acl");
        rejectedAcl.Headers.TryAddWithoutValidation("x-amz-acl", "public-read");
        var rejectedResponse = await SendSignedAsync(client, rejectedAcl, credentials);
        Assert.Equal(HttpStatusCode.NotImplemented, rejectedResponse.StatusCode);
        Assert.Contains("<Code>NotImplemented</Code>", await rejectedResponse.Content.ReadAsStringAsync());

        var rejectedWrite = new HttpRequestMessage(HttpMethod.Put, "https://api.means.local/acls/public.txt")
        {
            Content = new StringContent("payload", Encoding.UTF8, "text/plain")
        };
        rejectedWrite.Headers.TryAddWithoutValidation("x-amz-acl", "public-read-write");
        Assert.Equal(HttpStatusCode.NotImplemented, (await SendSignedAsync(client, rejectedWrite, credentials)).StatusCode);

        var missingObjectAcl = await SendSignedAsync(
            client,
            new HttpRequestMessage(HttpMethod.Get, "https://api.means.local/acls/absent.txt?acl"),
            credentials);
        Assert.Equal(HttpStatusCode.NotFound, missingObjectAcl.StatusCode);
    }

    [Fact]
    public async Task UnimplementedSubresourcesReportNotImplemented()
    {
        await using var factory = new MeansWebApplicationFactory();
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://api.means.local")
        });

        var credentials = new SigV4SigningCredentials("meansadmin", "meansadminsecret");
        await SendSignedAsync(client, new HttpRequestMessage(HttpMethod.Put, "https://api.means.local/probes"), credentials);

        var website = await SendSignedAsync(client, new HttpRequestMessage(HttpMethod.Get, "https://api.means.local/probes?website"), credentials);
        Assert.Equal(HttpStatusCode.NotImplemented, website.StatusCode);
        Assert.Contains("<Code>NotImplemented</Code>", await website.Content.ReadAsStringAsync());

        var torrent = await SendSignedAsync(client, new HttpRequestMessage(HttpMethod.Get, "https://api.means.local/probes/any.txt?torrent"), credentials);
        Assert.Equal(HttpStatusCode.NotImplemented, torrent.StatusCode);

        // Probing an unimplemented subresource must not be usable without credentials.
        var anonymous = await client.GetAsync("https://api.means.local/probes?replication");
        Assert.Equal(HttpStatusCode.Forbidden, anonymous.StatusCode);
    }

    [Fact]
    public async Task DirectoryPlaceholderObjectsBehaveLikeFuseMounts()
    {
        await using var factory = new MeansWebApplicationFactory();
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://api.means.local")
        });

        var credentials = new SigV4SigningCredentials("meansadmin", "meansadminsecret");
        await SendSignedAsync(client, new HttpRequestMessage(HttpMethod.Put, "https://api.means.local/fsmount"), credentials);

        // s3fs represents a directory as a zero-byte object whose key ends with a slash and whose
        // POSIX mode travels in user metadata.
        var makeDirectory = new HttpRequestMessage(HttpMethod.Put, "https://api.means.local/fsmount/dir/")
        {
            Content = new ByteArrayContent([])
        };
        makeDirectory.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/x-directory");
        makeDirectory.Headers.TryAddWithoutValidation("x-amz-meta-mode", "16893");
        Assert.Equal(HttpStatusCode.OK, (await SendSignedAsync(client, makeDirectory, credentials)).StatusCode);

        var writeFile = new HttpRequestMessage(HttpMethod.Put, "https://api.means.local/fsmount/dir/file.txt")
        {
            Content = new StringContent("contents", Encoding.UTF8, "text/plain")
        };
        writeFile.Headers.TryAddWithoutValidation("x-amz-meta-mode", "33188");
        Assert.Equal(HttpStatusCode.OK, (await SendSignedAsync(client, writeFile, credentials)).StatusCode);

        var stat = await SendSignedAsync(client, new HttpRequestMessage(HttpMethod.Head, "https://api.means.local/fsmount/dir/"), credentials);
        Assert.Equal(HttpStatusCode.OK, stat.StatusCode);
        Assert.Equal("16893", stat.Headers.GetValues("x-amz-meta-mode").Single());

        var rootListing = await SendSignedAsync(
            client,
            new HttpRequestMessage(HttpMethod.Get, "https://api.means.local/fsmount?delimiter=/"),
            credentials);
        Assert.Contains("<Prefix>dir/</Prefix>", await rootListing.Content.ReadAsStringAsync());

        var directoryListing = await SendSignedAsync(
            client,
            new HttpRequestMessage(HttpMethod.Get, "https://api.means.local/fsmount?delimiter=/&prefix=dir/"),
            credentials);
        var directoryXml = await directoryListing.Content.ReadAsStringAsync();
        Assert.Contains("<Key>dir/</Key>", directoryXml);
        Assert.Contains("<Key>dir/file.txt</Key>", directoryXml);

        // Renaming is copy-then-delete, which is how s3fs implements mv.
        var rename = new HttpRequestMessage(HttpMethod.Put, "https://api.means.local/fsmount/dir/renamed.txt");
        rename.Headers.TryAddWithoutValidation("x-amz-copy-source", "/fsmount/dir/file.txt");
        Assert.Equal(HttpStatusCode.OK, (await SendSignedAsync(client, rename, credentials)).StatusCode);
        var removeOriginal = await SendSignedAsync(
            client,
            new HttpRequestMessage(HttpMethod.Delete, "https://api.means.local/fsmount/dir/file.txt"),
            credentials);
        Assert.Equal(HttpStatusCode.NoContent, removeOriginal.StatusCode);

        var renamed = await SendSignedAsync(
            client,
            new HttpRequestMessage(HttpMethod.Get, "https://api.means.local/fsmount/dir/renamed.txt"),
            credentials);
        Assert.Equal("contents", await renamed.Content.ReadAsStringAsync());
        Assert.Equal("33188", renamed.Headers.GetValues("x-amz-meta-mode").Single());
    }

    private static async Task<HttpResponseMessage> SendSignedAsync(
        HttpClient client,
        HttpRequestMessage request,
        SigV4SigningCredentials credentials,
        string payloadHash = "UNSIGNED-PAYLOAD")
    {
        SigV4RequestSigner.Sign(
            request,
            credentials,
            now: DateTimeOffset.UtcNow,
            payloadHash: payloadHash);
        return await client.SendAsync(request);
    }

    private static async Task<string> InitiateMultipartAsync(HttpClient client, SigV4SigningCredentials credentials, string bucketName, string key)
    {
        var initiate = new HttpRequestMessage(HttpMethod.Post, $"https://api.means.local/{bucketName}/{key}?uploads")
        {
            Content = new ByteArrayContent([])
        };
        var response = await SendSignedAsync(client, initiate, credentials);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return ReadXmlTag(await response.Content.ReadAsStringAsync(), "UploadId")
            ?? throw new InvalidOperationException("Missing UploadId.");
    }

    private static async Task<string> UploadPartAsync(
        HttpClient client,
        SigV4SigningCredentials credentials,
        string bucketName,
        string key,
        string uploadId,
        int partNumber,
        byte[] content)
    {
        var uploadPart = new HttpRequestMessage(
            HttpMethod.Put,
            $"https://api.means.local/{bucketName}/{key}?partNumber={partNumber}&uploadId={Uri.EscapeDataString(uploadId)}")
        {
            Content = new ByteArrayContent(content)
        };
        var response = await SendSignedAsync(client, uploadPart, credentials);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return response.Headers.ETag?.Tag.Trim('"') ?? Convert.ToHexString(MD5.HashData(content)).ToLowerInvariant();
    }

    private static async Task<HttpResponseMessage> CompleteMultipartAsync(
        HttpClient client,
        SigV4SigningCredentials credentials,
        string bucketName,
        string key,
        string uploadId,
        params (int PartNumber, string ETag)[] parts)
    {
        var complete = new HttpRequestMessage(HttpMethod.Post, $"https://api.means.local/{bucketName}/{key}?uploadId={Uri.EscapeDataString(uploadId)}")
        {
            Content = new StringContent(CompleteMultipartXml(parts), Encoding.UTF8, "application/xml")
        };
        return await SendSignedAsync(client, complete, credentials);
    }

    private static string CompleteMultipartXml(params (int PartNumber, string ETag)[] parts)
    {
        var body = new StringBuilder("<CompleteMultipartUpload>");
        foreach (var part in parts)
        {
            body.Append("<Part><PartNumber>")
                .Append(part.PartNumber)
                .Append("</PartNumber><ETag>\"")
                .Append(part.ETag.Trim('"'))
                .Append("\"</ETag></Part>");
        }

        body.Append("</CompleteMultipartUpload>");
        return body.ToString();
    }

    private static string? ReadXmlTag(string xml, string tag)
    {
        var start = xml.IndexOf("<" + tag + ">", StringComparison.Ordinal);
        if (start < 0)
        {
            return null;
        }

        start += tag.Length + 2;
        var end = xml.IndexOf("</" + tag + ">", start, StringComparison.Ordinal);
        return end < 0 ? null : xml[start..end];
    }

    private sealed class MeansWebApplicationFactory(IReadOnlyDictionary<string, string?>? overrides = null)
        : WebApplicationFactory<Program>
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), "means-tests", Guid.NewGuid().ToString("N"));

        protected override IHost CreateHost(IHostBuilder builder)
        {
            builder.ConfigureAppConfiguration(configuration =>
            {
                configuration.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Means:Storage:ObjectsPath"] = Path.Combine(_root, "objects"),
                    ["Means:Storage:Disks:0"] = Path.Combine(_root, "disk1"),
                    ["Means:Storage:Disks:1"] = Path.Combine(_root, "disk2"),
                    ["Means:Storage:Disks:2"] = Path.Combine(_root, "disk3"),
                    ["Means:Storage:Disks:3"] = Path.Combine(_root, "disk4"),
                    ["Means:Storage:DeploymentId"] = "s3-test-" + Guid.NewGuid().ToString("N"),
                    ["Means:Storage:SetId"] = "set-1",
                    ["Means:Storage:DefaultAccessKey"] = "meansadmin",
                    ["Means:Storage:DefaultSecretKey"] = "meansadminsecret",
                    ["Means:S3:ServiceHost"] = "api.means.local",
                    ["Means:S3:DomainSuffix"] = "means.local"
                });

                if (overrides is not null)
                {
                    configuration.AddInMemoryCollection(overrides);
                }
            });

            return base.CreateHost(builder);
        }
    }
}
