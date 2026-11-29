using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using Means.Endpoints.Console;
using Means.Protocol.S3;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;

namespace Means.IntegrationTests;

public sealed class SseEncryptionEndpointTests
{
    private static readonly SigV4SigningCredentials Credentials = new("meansadmin", "meansadminsecret");

    [Fact]
    public async Task BucketEncryptionSubresourceSupportsGetPutDeleteAndValidation()
    {
        await using var factory = new SseWebApplicationFactory();
        using var client = CreateS3Client(factory);

        Assert.Equal(HttpStatusCode.OK, (await SendSignedAsync(client, new HttpRequestMessage(HttpMethod.Put, "https://api.means.local/enc-bucket"))).StatusCode);

        // GET before configuration returns 404 ServerSideEncryptionConfigurationNotFoundError.
        var initialGet = await SendSignedAsync(client, new HttpRequestMessage(HttpMethod.Get, "https://api.means.local/enc-bucket?encryption"));
        Assert.Equal(HttpStatusCode.NotFound, initialGet.StatusCode);
        Assert.Contains("ServerSideEncryptionConfigurationNotFoundError", await initialGet.Content.ReadAsStringAsync(), StringComparison.Ordinal);

        // PUT AES256 configuration.
        const string aesXml = """
            <ServerSideEncryptionConfiguration xmlns="http://s3.amazonaws.com/doc/2006-03-01/">
              <Rule>
                <ApplyServerSideEncryptionByDefault>
                  <SSEAlgorithm>AES256</SSEAlgorithm>
                </ApplyServerSideEncryptionByDefault>
              </Rule>
            </ServerSideEncryptionConfiguration>
            """;
        var putAes = new HttpRequestMessage(HttpMethod.Put, "https://api.means.local/enc-bucket?encryption")
        {
            Content = new StringContent(aesXml, Encoding.UTF8, "application/xml")
        };
        Assert.Equal(HttpStatusCode.OK, (await SendSignedAsync(client, putAes)).StatusCode);

        var getAes = await SendSignedAsync(client, new HttpRequestMessage(HttpMethod.Get, "https://api.means.local/enc-bucket?encryption"));
        Assert.Equal(HttpStatusCode.OK, getAes.StatusCode);
        var getAesBody = await getAes.Content.ReadAsStringAsync();
        Assert.Contains("<SSEAlgorithm>AES256</SSEAlgorithm>", getAesBody, StringComparison.Ordinal);
        Assert.DoesNotContain("<KMSMasterKeyID>", getAesBody, StringComparison.Ordinal);

        // PUT aws:kms configuration with KMSMasterKeyID and BucketKeyEnabled.
        const string kmsXml = """
            <ServerSideEncryptionConfiguration xmlns="http://s3.amazonaws.com/doc/2006-03-01/">
              <Rule>
                <ApplyServerSideEncryptionByDefault>
                  <SSEAlgorithm>aws:kms</SSEAlgorithm>
                  <KMSMasterKeyID>arn:aws:kms:us-east-1:123456789012:key/bucket-key</KMSMasterKeyID>
                </ApplyServerSideEncryptionByDefault>
                <BucketKeyEnabled>true</BucketKeyEnabled>
              </Rule>
            </ServerSideEncryptionConfiguration>
            """;
        var putKms = new HttpRequestMessage(HttpMethod.Put, "https://api.means.local/enc-bucket?encryption")
        {
            Content = new StringContent(kmsXml, Encoding.UTF8, "application/xml")
        };
        Assert.Equal(HttpStatusCode.OK, (await SendSignedAsync(client, putKms)).StatusCode);

        var getKms = await SendSignedAsync(client, new HttpRequestMessage(HttpMethod.Get, "https://api.means.local/enc-bucket?encryption"));
        Assert.Equal(HttpStatusCode.OK, getKms.StatusCode);
        var getKmsBody = await getKms.Content.ReadAsStringAsync();
        Assert.Contains("<SSEAlgorithm>aws:kms</SSEAlgorithm>", getKmsBody, StringComparison.Ordinal);
        Assert.Contains("<KMSMasterKeyID>arn:aws:kms:us-east-1:123456789012:key/bucket-key</KMSMasterKeyID>", getKmsBody, StringComparison.Ordinal);
        Assert.Contains("<BucketKeyEnabled>true</BucketKeyEnabled>", getKmsBody, StringComparison.Ordinal);

        // DELETE returns 204 and clears configuration.
        var delete = await SendSignedAsync(client, new HttpRequestMessage(HttpMethod.Delete, "https://api.means.local/enc-bucket?encryption"));
        Assert.Equal(HttpStatusCode.NoContent, delete.StatusCode);

        var afterDelete = await SendSignedAsync(client, new HttpRequestMessage(HttpMethod.Get, "https://api.means.local/enc-bucket?encryption"));
        Assert.Equal(HttpStatusCode.NotFound, afterDelete.StatusCode);
    }

    [Fact]
    public async Task PutGetHeadAndRangeGetWorkWithSseS3AndEncryptBytesOnDisk()
    {
        await using var factory = new SseWebApplicationFactory();
        using var client = CreateS3Client(factory);

        Assert.Equal(HttpStatusCode.OK, (await SendSignedAsync(client, new HttpRequestMessage(HttpMethod.Put, "https://api.means.local/sse-s3"))).StatusCode);

        // Create a payload spanning multiple 64 KiB chunks with a recognizable repeating marker.
        const string marker = "MEANS-SSE-S3-PLAINTEXT-MARKER-SECRET-PAYLOAD-";
        var sb = new StringBuilder(200_000);
        while (sb.Length < 190_000)
        {
            sb.Append(marker).Append(sb.Length).Append('\n');
        }

        var payloadBytes = Encoding.UTF8.GetBytes(sb.ToString());
        var expectedEtag = Convert.ToHexString(MD5.HashData(payloadBytes)).ToLowerInvariant();

        var put = new HttpRequestMessage(HttpMethod.Put, "https://api.means.local/sse-s3/report.txt")
        {
            Content = new ByteArrayContent(payloadBytes)
        };
        put.Content.Headers.ContentType = new MediaTypeHeaderValue("text/plain");
        put.Headers.TryAddWithoutValidation("x-amz-server-side-encryption", "AES256");

        var putResp = await SendSignedAsync(client, put);
        Assert.Equal(HttpStatusCode.OK, putResp.StatusCode);
        Assert.Equal("AES256", putResp.Headers.GetValues("x-amz-server-side-encryption").Single());
        Assert.False(putResp.Headers.Contains("x-amz-server-side-encryption-aws-kms-key-id"));
        Assert.Equal($"\"{expectedEtag}\"", putResp.Headers.ETag?.Tag);

        // Verify bytes on disk are actually encrypted and do not contain the plaintext marker.
        var shardFiles = FindStoredShardFiles(factory.RootPath);
        Assert.NotEmpty(shardFiles);
        foreach (var shardFile in shardFiles)
        {
            var rawBytes = await File.ReadAllBytesAsync(shardFile);
            Assert.NotEqual(payloadBytes, rawBytes);
            Assert.DoesNotContain(marker, Encoding.UTF8.GetString(rawBytes), StringComparison.Ordinal);
        }

        // HEAD returns plaintext Content-Length and SSE header.
        var headResp = await SendSignedAsync(client, new HttpRequestMessage(HttpMethod.Head, "https://api.means.local/sse-s3/report.txt"));
        Assert.Equal(HttpStatusCode.OK, headResp.StatusCode);
        Assert.Equal(payloadBytes.Length, headResp.Content.Headers.ContentLength);
        Assert.Equal("AES256", headResp.Headers.GetValues("x-amz-server-side-encryption").Single());
        Assert.False(headResp.Headers.Contains("x-amz-server-side-encryption-aws-kms-key-id"));

        // Full GET returns exact plaintext.
        var getResp = await SendSignedAsync(client, new HttpRequestMessage(HttpMethod.Get, "https://api.means.local/sse-s3/report.txt"));
        Assert.Equal(HttpStatusCode.OK, getResp.StatusCode);
        Assert.Equal("AES256", getResp.Headers.GetValues("x-amz-server-side-encryption").Single());
        Assert.Equal(payloadBytes.Length, getResp.Content.Headers.ContentLength);
        Assert.Equal(payloadBytes, await getResp.Content.ReadAsByteArrayAsync());

        // Range GET crossing the 64 KiB and 128 KiB chunk boundaries.
        var rangeStart = 65_500;
        var rangeEnd = 131_200;
        var rangeReq = new HttpRequestMessage(HttpMethod.Get, "https://api.means.local/sse-s3/report.txt");
        rangeReq.Headers.Range = new RangeHeaderValue(rangeStart, rangeEnd);
        var rangeResp = await SendSignedAsync(client, rangeReq);
        Assert.Equal(HttpStatusCode.PartialContent, rangeResp.StatusCode);
        Assert.Equal("AES256", rangeResp.Headers.GetValues("x-amz-server-side-encryption").Single());
        Assert.Equal($"bytes {rangeStart}-{rangeEnd}/{payloadBytes.Length}", rangeResp.Content.Headers.ContentRange?.ToString());
        var expectedSlice = payloadBytes[rangeStart..(rangeEnd + 1)];
        Assert.Equal(expectedSlice, await rangeResp.Content.ReadAsByteArrayAsync());
    }

    [Fact]
    public async Task PutGetHeadCopyAndBucketDefaultWorkWithSseKmsAndRejectInvalidHeaders()
    {
        var kmsKey1 = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        var kmsKey2 = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        const string keyId1 = "arn:aws:kms:us-east-1:123456789012:key/primary";
        const string keyId2 = "arn:aws:kms:us-east-1:123456789012:key/secondary";

        await using var factory = new SseWebApplicationFactory(new Dictionary<string, string?>
        {
            [$"Means:Encryption:KmsKeys:{keyId1}"] = kmsKey1,
            [$"Means:Encryption:KmsKeys:{keyId2}"] = kmsKey2,
            ["Means:Encryption:DefaultKmsKeyId"] = keyId1
        });
        using var client = CreateS3Client(factory);

        Assert.Equal(HttpStatusCode.OK, (await SendSignedAsync(client, new HttpRequestMessage(HttpMethod.Put, "https://api.means.local/kms-bucket"))).StatusCode);

        // Unsupported encryption algorithm rejected with 400 InvalidArgument.
        var invalidPut = new HttpRequestMessage(HttpMethod.Put, "https://api.means.local/kms-bucket/bad.txt")
        {
            Content = new StringContent("data", Encoding.UTF8, "text/plain")
        };
        invalidPut.Headers.TryAddWithoutValidation("x-amz-server-side-encryption", "aws:kms:dsse");
        var invalidResp = await SendSignedAsync(client, invalidPut);
        Assert.Equal(HttpStatusCode.BadRequest, invalidResp.StatusCode);
        Assert.Contains("InvalidArgument", await invalidResp.Content.ReadAsStringAsync(), StringComparison.Ordinal);

        // KMS key ID paired with AES256 rejected with 400 InvalidArgument.
        var invalidCombo = new HttpRequestMessage(HttpMethod.Put, "https://api.means.local/kms-bucket/bad2.txt")
        {
            Content = new StringContent("data", Encoding.UTF8, "text/plain")
        };
        invalidCombo.Headers.TryAddWithoutValidation("x-amz-server-side-encryption", "AES256");
        invalidCombo.Headers.TryAddWithoutValidation("x-amz-server-side-encryption-aws-kms-key-id", keyId1);
        var comboResp = await SendSignedAsync(client, invalidCombo);
        Assert.Equal(HttpStatusCode.BadRequest, comboResp.StatusCode);
        Assert.Contains("InvalidArgument", await comboResp.Content.ReadAsStringAsync(), StringComparison.Ordinal);

        // Configure bucket default encryption to aws:kms with keyId1.
        var defaultEncXml = $"""
            <ServerSideEncryptionConfiguration xmlns="http://s3.amazonaws.com/doc/2006-03-01/">
              <Rule>
                <ApplyServerSideEncryptionByDefault>
                  <SSEAlgorithm>aws:kms</SSEAlgorithm>
                  <KMSMasterKeyID>{keyId1}</KMSMasterKeyID>
                </ApplyServerSideEncryptionByDefault>
                <BucketKeyEnabled>true</BucketKeyEnabled>
              </Rule>
            </ServerSideEncryptionConfiguration>
            """;
        var putDefault = new HttpRequestMessage(HttpMethod.Put, "https://api.means.local/kms-bucket?encryption")
        {
            Content = new StringContent(defaultEncXml, Encoding.UTF8, "application/xml")
        };
        Assert.Equal(HttpStatusCode.OK, (await SendSignedAsync(client, putDefault)).StatusCode);

        // Upload WITHOUT SSE headers: bucket default KMS encryption applies automatically.
        const string secretText = "KMS-BUCKET-DEFAULT-CONFIDENTIAL-PAYLOAD-12345";
        var autoPut = new HttpRequestMessage(HttpMethod.Put, "https://api.means.local/kms-bucket/auto.txt")
        {
            Content = new StringContent(secretText, Encoding.UTF8, "text/plain")
        };
        var autoPutResp = await SendSignedAsync(client, autoPut);
        Assert.Equal(HttpStatusCode.OK, autoPutResp.StatusCode);
        Assert.Equal("aws:kms", autoPutResp.Headers.GetValues("x-amz-server-side-encryption").Single());
        Assert.Equal(keyId1, autoPutResp.Headers.GetValues("x-amz-server-side-encryption-aws-kms-key-id").Single());

        var autoGet = await SendSignedAsync(client, new HttpRequestMessage(HttpMethod.Get, "https://api.means.local/kms-bucket/auto.txt"));
        Assert.Equal(HttpStatusCode.OK, autoGet.StatusCode);
        Assert.Equal("aws:kms", autoGet.Headers.GetValues("x-amz-server-side-encryption").Single());
        Assert.Equal(keyId1, autoGet.Headers.GetValues("x-amz-server-side-encryption-aws-kms-key-id").Single());
        Assert.Equal(secretText, await autoGet.Content.ReadAsStringAsync());

        // Verify disk contains only ciphertext.
        var kmsShards = FindStoredShardFiles(factory.RootPath);
        Assert.NotEmpty(kmsShards);
        foreach (var shardFile in kmsShards)
        {
            var raw = Encoding.UTF8.GetString(await File.ReadAllBytesAsync(shardFile));
            Assert.DoesNotContain(secretText, raw, StringComparison.Ordinal);
        }

        // CopyObject re-encrypting with keyId2.
        var copyReq = new HttpRequestMessage(HttpMethod.Put, "https://api.means.local/kms-bucket/copied.txt");
        copyReq.Headers.TryAddWithoutValidation("x-amz-copy-source", "/kms-bucket/auto.txt");
        copyReq.Headers.TryAddWithoutValidation("x-amz-server-side-encryption", "aws:kms");
        copyReq.Headers.TryAddWithoutValidation("x-amz-server-side-encryption-aws-kms-key-id", keyId2);
        var copyResp = await SendSignedAsync(client, copyReq);
        Assert.Equal(HttpStatusCode.OK, copyResp.StatusCode);
        Assert.Equal("aws:kms", copyResp.Headers.GetValues("x-amz-server-side-encryption").Single());
        Assert.Equal(keyId2, copyResp.Headers.GetValues("x-amz-server-side-encryption-aws-kms-key-id").Single());

        var copiedHead = await SendSignedAsync(client, new HttpRequestMessage(HttpMethod.Head, "https://api.means.local/kms-bucket/copied.txt"));
        Assert.Equal(HttpStatusCode.OK, copiedHead.StatusCode);
        Assert.Equal("aws:kms", copiedHead.Headers.GetValues("x-amz-server-side-encryption").Single());
        Assert.Equal(keyId2, copiedHead.Headers.GetValues("x-amz-server-side-encryption-aws-kms-key-id").Single());

        var copiedGet = await SendSignedAsync(client, new HttpRequestMessage(HttpMethod.Get, "https://api.means.local/kms-bucket/copied.txt"));
        Assert.Equal(secretText, await copiedGet.Content.ReadAsStringAsync());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MultipartUploadSupportsSseKmsAndCrossPartRangeReads(bool useFullCopy)
    {
        const string keyId = "alias/multipart-kms-key";
        var overrides = useFullCopy
            ? new Dictionary<string, string?>
            {
                ["Means:Storage:ErasureDataShards"] = "1",
                ["Means:Storage:ErasureParityShards"] = "0"
            }
            : null;
        await using var factory = new SseWebApplicationFactory(overrides);
        using var client = CreateS3Client(factory);

        Assert.Equal(HttpStatusCode.OK, (await SendSignedAsync(client, new HttpRequestMessage(HttpMethod.Put, "https://api.means.local/mp-enc"))).StatusCode);

        // Initiate multipart upload with SSE-KMS.
        var initiate = new HttpRequestMessage(HttpMethod.Post, "https://api.means.local/mp-enc/archive.bin?uploads")
        {
            Content = new ByteArrayContent([])
        };
        initiate.Headers.TryAddWithoutValidation("x-amz-server-side-encryption", "aws:kms");
        initiate.Headers.TryAddWithoutValidation("x-amz-server-side-encryption-aws-kms-key-id", keyId);
        var initResp = await SendSignedAsync(client, initiate);
        Assert.Equal(HttpStatusCode.OK, initResp.StatusCode);
        Assert.Equal("aws:kms", initResp.Headers.GetValues("x-amz-server-side-encryption").Single());
        Assert.Equal(keyId, initResp.Headers.GetValues("x-amz-server-side-encryption-aws-kms-key-id").Single());
        var uploadId = ReadXmlTag(await initResp.Content.ReadAsStringAsync(), "UploadId")
            ?? throw new InvalidOperationException("Missing UploadId.");

        // Part 1 must be >= 5 MiB for S3 multipart rules; embed a recognizable marker to verify encryption on disk.
        const string partMarker = "MULTIPART-SECRET-MARKER-NOT-ON-DISK-";
        var part1 = new byte[5 * 1024 * 1024];
        var markerBytes = Encoding.UTF8.GetBytes(partMarker);
        for (var i = 0; i < part1.Length; i++)
        {
            part1[i] = markerBytes[i % markerBytes.Length];
        }

        var part2 = RandomNumberGenerator.GetBytes(150_000);
        Buffer.BlockCopy(markerBytes, 0, part2, 0, markerBytes.Length);

        var p1Req = new HttpRequestMessage(HttpMethod.Put, $"https://api.means.local/mp-enc/archive.bin?partNumber=1&uploadId={Uri.EscapeDataString(uploadId)}")
        {
            Content = new ByteArrayContent(part1)
        };
        var p1Resp = await SendSignedAsync(client, p1Req);
        Assert.Equal(HttpStatusCode.OK, p1Resp.StatusCode);
        Assert.Equal("aws:kms", p1Resp.Headers.GetValues("x-amz-server-side-encryption").Single());
        var etag1 = p1Resp.Headers.ETag!.Tag.Trim('"');

        var p2Req = new HttpRequestMessage(HttpMethod.Put, $"https://api.means.local/mp-enc/archive.bin?partNumber=2&uploadId={Uri.EscapeDataString(uploadId)}")
        {
            Content = new ByteArrayContent(part2)
        };
        var p2Resp = await SendSignedAsync(client, p2Req);
        Assert.Equal(HttpStatusCode.OK, p2Resp.StatusCode);
        var etag2 = p2Resp.Headers.ETag!.Tag.Trim('"');

        var completeXml = $"<CompleteMultipartUpload><Part><PartNumber>1</PartNumber><ETag>\"{etag1}\"</ETag></Part><Part><PartNumber>2</PartNumber><ETag>\"{etag2}\"</ETag></Part></CompleteMultipartUpload>";
        var completeReq = new HttpRequestMessage(HttpMethod.Post, $"https://api.means.local/mp-enc/archive.bin?uploadId={Uri.EscapeDataString(uploadId)}")
        {
            Content = new StringContent(completeXml, Encoding.UTF8, "application/xml")
        };
        var completeResp = await SendSignedAsync(client, completeReq);
        Assert.Equal(HttpStatusCode.OK, completeResp.StatusCode);
        Assert.Equal("aws:kms", completeResp.Headers.GetValues("x-amz-server-side-encryption").Single());
        Assert.Equal(keyId, completeResp.Headers.GetValues("x-amz-server-side-encryption-aws-kms-key-id").Single());

        // Verify disk shards do NOT contain plaintext marker.
        var shardFiles = FindStoredShardFiles(factory.RootPath);
        Assert.NotEmpty(shardFiles);
        foreach (var shardFile in shardFiles)
        {
            var raw = await File.ReadAllBytesAsync(shardFile);
            Assert.DoesNotContain(partMarker, Encoding.UTF8.GetString(raw), StringComparison.Ordinal);
        }

        // Verify HEAD reports total plaintext size and KMS headers.
        var totalSize = part1.Length + part2.Length;
        var head = await SendSignedAsync(client, new HttpRequestMessage(HttpMethod.Head, "https://api.means.local/mp-enc/archive.bin"));
        Assert.Equal(HttpStatusCode.OK, head.StatusCode);
        Assert.Equal(totalSize, head.Content.Headers.ContentLength);
        Assert.Equal("aws:kms", head.Headers.GetValues("x-amz-server-side-encryption").Single());
        Assert.Equal(keyId, head.Headers.GetValues("x-amz-server-side-encryption-aws-kms-key-id").Single());

        // Range GET crossing the boundary between part 1 and part 2!
        var rangeStart = part1.Length - 1024;
        var rangeEnd = part1.Length + 2047;
        var rangeReq = new HttpRequestMessage(HttpMethod.Get, "https://api.means.local/mp-enc/archive.bin");
        rangeReq.Headers.Range = new RangeHeaderValue(rangeStart, rangeEnd);
        var rangeResp = await SendSignedAsync(client, rangeReq);
        Assert.Equal(HttpStatusCode.PartialContent, rangeResp.StatusCode);
        Assert.Equal("aws:kms", rangeResp.Headers.GetValues("x-amz-server-side-encryption").Single());
        Assert.Equal(keyId, rangeResp.Headers.GetValues("x-amz-server-side-encryption-aws-kms-key-id").Single());

        var expectedCrossPart = new byte[1024 + 2048];
        Buffer.BlockCopy(part1, part1.Length - 1024, expectedCrossPart, 0, 1024);
        Buffer.BlockCopy(part2, 0, expectedCrossPart, 1024, 2048);
        Assert.Equal(expectedCrossPart, await rangeResp.Content.ReadAsByteArrayAsync());

        // Full GET matches exact combined bytes.
        var fullGet = await SendSignedAsync(client, new HttpRequestMessage(HttpMethod.Get, "https://api.means.local/mp-enc/archive.bin"));
        Assert.Equal(HttpStatusCode.OK, fullGet.StatusCode);
        var downloaded = await fullGet.Content.ReadAsByteArrayAsync();
        Assert.Equal(totalSize, downloaded.Length);
        Assert.Equal(part1, downloaded[..part1.Length]);
        Assert.Equal(part2, downloaded[part1.Length..]);
    }

    [Fact]
    public async Task ConsoleApiManagesBucketEncryption()
    {
        await using var factory = new SseWebApplicationFactory();
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://console.means.local"),
            HandleCookies = true
        });

        var login = await client.PostAsJsonAsync("/api/console/auth/login", new LoginRequest("admin", "meansadmin"));
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);

        var create = await client.PostAsJsonAsync("/api/console/buckets", new CreateBucketRequest("console-enc"));
        Assert.Equal(HttpStatusCode.Created, create.StatusCode);

        var initial = await client.GetFromJsonAsync<BucketEncryptionConsoleResponse>("/api/console/buckets/console-enc/encryption");
        Assert.NotNull(initial);
        Assert.False(initial.Enabled);

        var putResp = await client.PutAsJsonAsync(
            "/api/console/buckets/console-enc/encryption",
            new BucketEncryptionConsoleRequest("aws:kms", "alias/console-key", true));
        Assert.Equal(HttpStatusCode.OK, putResp.StatusCode);
        var saved = await putResp.Content.ReadFromJsonAsync<BucketEncryptionConsoleResponse>();
        Assert.NotNull(saved);
        Assert.True(saved.Enabled);
        Assert.Equal("aws:kms", saved.SseAlgorithm);
        Assert.Equal("alias/console-key", saved.KmsMasterKeyId);
        Assert.True(saved.BucketKeyEnabled);

        var fetched = await client.GetFromJsonAsync<BucketEncryptionConsoleResponse>("/api/console/buckets/console-enc/encryption");
        Assert.Equal(saved, fetched);

        var deleteResp = await client.DeleteAsync("/api/console/buckets/console-enc/encryption");
        Assert.Equal(HttpStatusCode.NoContent, deleteResp.StatusCode);

        var afterDelete = await client.GetFromJsonAsync<BucketEncryptionConsoleResponse>("/api/console/buckets/console-enc/encryption");
        Assert.NotNull(afterDelete);
        Assert.False(afterDelete.Enabled);
    }

    private static string[] FindStoredShardFiles(string rootPath)
    {
        return Directory.GetFiles(rootPath, "part.*", SearchOption.AllDirectories)
            .Concat(Directory.GetFiles(rootPath, "shard.*", SearchOption.AllDirectories))
            .ToArray();
    }

    private static HttpClient CreateS3Client(WebApplicationFactory<Program> factory)
    {
        return factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://api.means.local")
        });
    }

    private static async Task<HttpResponseMessage> SendSignedAsync(
        HttpClient client,
        HttpRequestMessage request,
        string payloadHash = "UNSIGNED-PAYLOAD")
    {
        SigV4RequestSigner.Sign(request, Credentials, now: DateTimeOffset.UtcNow, payloadHash: payloadHash);
        return await client.SendAsync(request);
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

    private sealed class SseWebApplicationFactory(IReadOnlyDictionary<string, string?>? overrides = null)
        : WebApplicationFactory<Program>
    {
        public string RootPath { get; } = Path.Combine(Path.GetTempPath(), "means-sse-tests", Guid.NewGuid().ToString("N"));

        protected override IHost CreateHost(IHostBuilder builder)
        {
            builder.ConfigureAppConfiguration(configuration =>
            {
                configuration.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Means:Storage:ObjectsPath"] = Path.Combine(RootPath, "objects"),
                    ["Means:Storage:Disks:0"] = Path.Combine(RootPath, "disk1"),
                    ["Means:Storage:Disks:1"] = Path.Combine(RootPath, "disk2"),
                    ["Means:Storage:Disks:2"] = Path.Combine(RootPath, "disk3"),
                    ["Means:Storage:Disks:3"] = Path.Combine(RootPath, "disk4"),
                    ["Means:Storage:DeploymentId"] = "sse-test-" + Guid.NewGuid().ToString("N"),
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

        public override async ValueTask DisposeAsync()
        {
            await base.DisposeAsync();
            try
            {
                if (Directory.Exists(RootPath))
                {
                    Directory.Delete(RootPath, recursive: true);
                }
            }
            catch
            {
            }
        }
    }
}
