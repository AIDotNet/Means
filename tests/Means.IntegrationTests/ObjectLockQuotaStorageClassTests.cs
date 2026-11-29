using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Means.Core;
using Means.Endpoints.Console;
using Means.Protocol.S3;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;

namespace Means.IntegrationTests;

public sealed class ObjectLockQuotaStorageClassTests
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private static readonly SigV4SigningCredentials AdminCredentials = new("meansadmin", "meansadminsecret");

    [Fact]
    public async Task ObjectLockEndpointsSupportRetentionLegalHoldAndWormProtection()
    {
        await using var factory = new GovernanceWebApplicationFactory();
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://api.means.local")
        });

        // Create bucket with Object Lock enabled.
        var createBucket = new HttpRequestMessage(HttpMethod.Put, "https://api.means.local/locked-bucket");
        createBucket.Headers.TryAddWithoutValidation("x-amz-bucket-object-lock-enabled", "true");
        var createResponse = await SendSignedAsync(client, createBucket);
        Assert.Equal(HttpStatusCode.OK, createResponse.StatusCode);

        // Versioning must be automatically enabled.
        var versioningResponse = await SendSignedAsync(client, new HttpRequestMessage(HttpMethod.Get, "https://api.means.local/locked-bucket?versioning"));
        Assert.Equal(HttpStatusCode.OK, versioningResponse.StatusCode);
        Assert.Contains("<Status>Enabled</Status>", await versioningResponse.Content.ReadAsStringAsync());

        // GET ?object-lock returns Enabled.
        var getLockResponse = await SendSignedAsync(client, new HttpRequestMessage(HttpMethod.Get, "https://api.means.local/locked-bucket?object-lock"));
        Assert.Equal(HttpStatusCode.OK, getLockResponse.StatusCode);
        Assert.Contains("<ObjectLockEnabled>Enabled</ObjectLockEnabled>", await getLockResponse.Content.ReadAsStringAsync());

        // PUT ?object-lock sets default GOVERNANCE retention of 5 days.
        var putLock = new HttpRequestMessage(HttpMethod.Put, "https://api.means.local/locked-bucket?object-lock")
        {
            Content = new StringContent(
                S3Xml.ObjectLockConfiguration(new Means.Core.ObjectLockConfiguration(
                    ObjectLockEnabledValues.Enabled,
                    new Means.Core.ObjectLockDefaultRetention(ObjectLockModes.Governance, Days: 5))),
                Encoding.UTF8,
                "application/xml")
        };
        Assert.Equal(HttpStatusCode.OK, (await SendSignedAsync(client, putLock)).StatusCode);

        var updatedLockXml = await (await SendSignedAsync(client, new HttpRequestMessage(HttpMethod.Get, "https://api.means.local/locked-bucket?object-lock"))).Content.ReadAsStringAsync();
        Assert.Contains("<Mode>GOVERNANCE</Mode>", updatedLockXml);
        Assert.Contains("<Days>5</Days>", updatedLockXml);

        // PutObject without lock headers inherits default retention; HEAD & GET return lock headers.
        var putDefault = new HttpRequestMessage(HttpMethod.Put, "https://api.means.local/locked-bucket/default.txt")
        {
            Content = new StringContent("default-protected", Encoding.UTF8, "text/plain")
        };
        var putDefaultResp = await SendSignedAsync(client, putDefault);
        Assert.Equal(HttpStatusCode.OK, putDefaultResp.StatusCode);
        var defaultVersionId = putDefaultResp.Headers.GetValues("x-amz-version-id").Single();

        var headDefault = await SendSignedAsync(client, new HttpRequestMessage(HttpMethod.Head, $"https://api.means.local/locked-bucket/default.txt?versionId={Uri.EscapeDataString(defaultVersionId)}"));
        Assert.Equal(HttpStatusCode.OK, headDefault.StatusCode);
        Assert.Equal(ObjectLockModes.Governance, headDefault.Headers.GetValues("x-amz-object-lock-mode").Single());
        Assert.True(headDefault.Headers.Contains("x-amz-object-lock-retain-until-date"));

        var getRetention = await SendSignedAsync(client, new HttpRequestMessage(HttpMethod.Get, $"https://api.means.local/locked-bucket/default.txt?retention&versionId={Uri.EscapeDataString(defaultVersionId)}"));
        Assert.Equal(HttpStatusCode.OK, getRetention.StatusCode);
        Assert.Contains("<Mode>GOVERNANCE</Mode>", await getRetention.Content.ReadAsStringAsync());

        // PutObject with explicit COMPLIANCE retention + Legal Hold ON.
        var complianceDate = DateTimeOffset.UtcNow.AddDays(30).ToUniversalTime();
        var putComp = new HttpRequestMessage(HttpMethod.Put, "https://api.means.local/locked-bucket/compliance.txt")
        {
            Content = new StringContent("strict-worm", Encoding.UTF8, "text/plain")
        };
        putComp.Headers.TryAddWithoutValidation("x-amz-object-lock-mode", ObjectLockModes.Compliance);
        putComp.Headers.TryAddWithoutValidation("x-amz-object-lock-retain-until-date", complianceDate.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'"));
        putComp.Headers.TryAddWithoutValidation("x-amz-object-lock-legal-hold", ObjectLegalHoldStatuses.On);
        var putCompResp = await SendSignedAsync(client, putComp);
        Assert.Equal(HttpStatusCode.OK, putCompResp.StatusCode);
        var compVersionId = putCompResp.Headers.GetValues("x-amz-version-id").Single();

        var getComp = await SendSignedAsync(client, new HttpRequestMessage(HttpMethod.Get, "https://api.means.local/locked-bucket/compliance.txt"));
        Assert.Equal(HttpStatusCode.OK, getComp.StatusCode);
        Assert.Equal(ObjectLockModes.Compliance, getComp.Headers.GetValues("x-amz-object-lock-mode").Single());
        Assert.Equal(ObjectLegalHoldStatuses.On, getComp.Headers.GetValues("x-amz-object-lock-legal-hold").Single());

        var getLegalHold = await SendSignedAsync(client, new HttpRequestMessage(HttpMethod.Get, $"https://api.means.local/locked-bucket/compliance.txt?legal-hold&versionId={Uri.EscapeDataString(compVersionId)}"));
        Assert.Equal(HttpStatusCode.OK, getLegalHold.StatusCode);
        Assert.Contains("<Status>ON</Status>", await getLegalHold.Content.ReadAsStringAsync());

        // Deleting without versionId creates a delete marker (204) while preserving the locked version.
        var softDelete = await SendSignedAsync(client, new HttpRequestMessage(HttpMethod.Delete, "https://api.means.local/locked-bucket/default.txt"));
        Assert.Equal(HttpStatusCode.NoContent, softDelete.StatusCode);
        Assert.Equal("true", softDelete.Headers.GetValues("x-amz-delete-marker").Single());

        // Deleting specific GOVERNANCE version without bypass -> 403 AccessDenied.
        var deleteGovBlocked = await SendSignedAsync(
            client,
            new HttpRequestMessage(HttpMethod.Delete, $"https://api.means.local/locked-bucket/default.txt?versionId={Uri.EscapeDataString(defaultVersionId)}"));
        Assert.Equal(HttpStatusCode.Forbidden, deleteGovBlocked.StatusCode);
        Assert.Contains("<Code>AccessDenied</Code>", await deleteGovBlocked.Content.ReadAsStringAsync());

        // Deleting specific GOVERNANCE version WITH bypass -> 204 NoContent.
        var deleteGovBypass = new HttpRequestMessage(HttpMethod.Delete, $"https://api.means.local/locked-bucket/default.txt?versionId={Uri.EscapeDataString(defaultVersionId)}");
        deleteGovBypass.Headers.TryAddWithoutValidation("x-amz-bypass-governance-retention", "true");
        Assert.Equal(HttpStatusCode.NoContent, (await SendSignedAsync(client, deleteGovBypass)).StatusCode);

        // Deleting COMPLIANCE version WITH bypass -> still 403 AccessDenied.
        var deleteCompBypass = new HttpRequestMessage(HttpMethod.Delete, $"https://api.means.local/locked-bucket/compliance.txt?versionId={Uri.EscapeDataString(compVersionId)}");
        deleteCompBypass.Headers.TryAddWithoutValidation("x-amz-bypass-governance-retention", "true");
        Assert.Equal(HttpStatusCode.Forbidden, (await SendSignedAsync(client, deleteCompBypass)).StatusCode);

        // PUT ?legal-hold toggles Legal Hold OFF.
        var putLegalHoldOff = new HttpRequestMessage(HttpMethod.Put, $"https://api.means.local/locked-bucket/compliance.txt?legal-hold&versionId={Uri.EscapeDataString(compVersionId)}")
        {
            Content = new StringContent(S3Xml.ObjectLegalHold(new ObjectLegalHold(ObjectLegalHoldStatuses.Off)), Encoding.UTF8, "application/xml")
        };
        Assert.Equal(HttpStatusCode.OK, (await SendSignedAsync(client, putLegalHoldOff)).StatusCode);
        var getLegalHoldAfter = await SendSignedAsync(client, new HttpRequestMessage(HttpMethod.Get, $"https://api.means.local/locked-bucket/compliance.txt?legal-hold&versionId={Uri.EscapeDataString(compVersionId)}"));
        Assert.Contains("<Status>OFF</Status>", await getLegalHoldAfter.Content.ReadAsStringAsync());

        // Batch DeleteObjects reports AccessDenied error for COMPLIANCE version.
        var batchDelete = new HttpRequestMessage(HttpMethod.Post, "https://api.means.local/locked-bucket?delete")
        {
            Content = new StringContent(
                $"<Delete><Object><Key>compliance.txt</Key><VersionId>{compVersionId}</VersionId></Object></Delete>",
                Encoding.UTF8,
                "application/xml")
        };
        var batchResponse = await SendSignedAsync(client, batchDelete);
        Assert.Equal(HttpStatusCode.OK, batchResponse.StatusCode);
        var batchXml = await batchResponse.Content.ReadAsStringAsync();
        Assert.Contains("<Error>", batchXml);
        Assert.Contains("<Code>AccessDenied</Code>", batchXml);

        // PUT ?retention cannot shorten COMPLIANCE retention even with bypass header.
        var shortenComp = new HttpRequestMessage(HttpMethod.Put, $"https://api.means.local/locked-bucket/compliance.txt?retention&versionId={Uri.EscapeDataString(compVersionId)}")
        {
            Content = new StringContent(
                S3Xml.ObjectRetention(new Means.Core.ObjectRetention(ObjectLockModes.Compliance, DateTimeOffset.UtcNow.AddDays(1))),
                Encoding.UTF8,
                "application/xml")
        };
        shortenComp.Headers.TryAddWithoutValidation("x-amz-bypass-governance-retention", "true");
        Assert.Equal(HttpStatusCode.Forbidden, (await SendSignedAsync(client, shortenComp)).StatusCode);

        // Non-object-lock bucket returns 404 ObjectLockConfigurationNotFoundError on GET ?object-lock.
        Assert.Equal(HttpStatusCode.OK, (await SendSignedAsync(client, new HttpRequestMessage(HttpMethod.Put, "https://api.means.local/plain-bucket"))).StatusCode);
        var plainLock = await SendSignedAsync(client, new HttpRequestMessage(HttpMethod.Get, "https://api.means.local/plain-bucket?object-lock"));
        Assert.Equal(HttpStatusCode.NotFound, plainLock.StatusCode);
        Assert.Contains("<Code>ObjectLockConfigurationNotFoundError</Code>", await plainLock.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task QuotaConsoleApiAndS3EnforcementWorkEndToEnd()
    {
        await using var factory = new GovernanceWebApplicationFactory();
        using var consoleClient = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"),
            HandleCookies = true
        });
        using var s3Client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://api.means.local")
        });

        await LoginConsoleAsync(consoleClient);

        // Create buckets via S3 (owned by meansadmin).
        Assert.Equal(HttpStatusCode.OK, (await SendSignedAsync(s3Client, new HttpRequestMessage(HttpMethod.Put, "https://api.means.local/quota-b1"))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await SendSignedAsync(s3Client, new HttpRequestMessage(HttpMethod.Put, "https://api.means.local/quota-b2"))).StatusCode);

        // Configure bucket Hard quota via Console API: MaxBytes=10, MaxObjects=2.
        var putQuotaResp = await consoleClient.PutAsJsonAsync(
            "/api/console/buckets/quota-b1/quota",
            new BucketQuotaConsoleRequest(MaxBytes: 10, MaxObjects: 2, Mode: QuotaModes.Hard));
        Assert.Equal(HttpStatusCode.OK, putQuotaResp.StatusCode);
        var bucketQuotaDto = await putQuotaResp.Content.ReadFromJsonAsync<BucketQuotaConsoleResponse>(JsonOptions);
        Assert.Equal(10, bucketQuotaDto?.Quota?.MaxBytes);
        Assert.Equal(QuotaModes.Hard, bucketQuotaDto?.Quota?.Mode);

        // Upload 6 bytes -> OK.
        Assert.Equal(
            HttpStatusCode.OK,
            (await SendSignedAsync(s3Client, new HttpRequestMessage(HttpMethod.Put, "https://api.means.local/quota-b1/ok.txt")
            {
                Content = new StringContent("123456", Encoding.UTF8, "text/plain")
            })).StatusCode);

        // Upload 6 more bytes (total 12 > 10) -> 403 QuotaExceeded.
        var exceededResp = await SendSignedAsync(s3Client, new HttpRequestMessage(HttpMethod.Put, "https://api.means.local/quota-b1/too-big.txt")
        {
            Content = new StringContent("123456", Encoding.UTF8, "text/plain")
        });
        Assert.Equal(HttpStatusCode.Forbidden, exceededResp.StatusCode);
        Assert.Contains("<Code>QuotaExceeded</Code>", await exceededResp.Content.ReadAsStringAsync());

        // CopyObject into quota-b1 that exceeds quota -> 403 QuotaExceeded.
        var copyExceeded = new HttpRequestMessage(HttpMethod.Put, "https://api.means.local/quota-b1/copied.txt");
        copyExceeded.Headers.TryAddWithoutValidation("x-amz-copy-source", "/quota-b1/ok.txt");
        var copyResp = await SendSignedAsync(s3Client, copyExceeded);
        Assert.Equal(HttpStatusCode.Forbidden, copyResp.StatusCode);
        Assert.Contains("<Code>QuotaExceeded</Code>", await copyResp.Content.ReadAsStringAsync());

        // Switch bucket quota to Soft -> write succeeds and logs audit warning.
        Assert.Equal(
            HttpStatusCode.OK,
            (await consoleClient.PutAsJsonAsync(
                "/api/console/buckets/quota-b1/quota",
                new BucketQuotaConsoleRequest(MaxBytes: 10, MaxObjects: 2, Mode: QuotaModes.Soft))).StatusCode);
        Assert.Equal(
            HttpStatusCode.OK,
            (await SendSignedAsync(s3Client, new HttpRequestMessage(HttpMethod.Put, "https://api.means.local/quota-b1/soft-ok.txt")
            {
                Content = new StringContent("123456", Encoding.UTF8, "text/plain")
            })).StatusCode);

        // Delete bucket quota via Console API.
        Assert.Equal(HttpStatusCode.NoContent, (await consoleClient.DeleteAsync("/api/console/buckets/quota-b1/quota")).StatusCode);
        var afterDeleteQuota = await consoleClient.GetFromJsonAsync<BucketQuotaConsoleResponse>("/api/console/buckets/quota-b1/quota", JsonOptions);
        Assert.Null(afterDeleteQuota?.Quota);
        Assert.Equal(12, afterDeleteQuota?.Usage.UsedBytes);

        // Tenant Hard quota for meansadmin across quota-b1 (12 bytes) + quota-b2.
        var putTenantQuota = await consoleClient.PutAsJsonAsync(
            "/api/console/tenants/meansadmin/quota",
            new TenantQuotaConsoleRequest(MaxBytes: 15, MaxObjects: 10, Mode: QuotaModes.Hard));
        Assert.Equal(HttpStatusCode.OK, putTenantQuota.StatusCode);
        var tenantQuotaDto = await consoleClient.GetFromJsonAsync<TenantQuotaConsoleResponse>("/api/console/tenants/meansadmin/quota", JsonOptions);
        Assert.Equal(15, tenantQuotaDto?.Quota?.MaxBytes);
        Assert.Equal(12, tenantQuotaDto?.Usage.UsedBytes);

        // Upload 5 bytes into quota-b2 -> total 17 > 15 -> 403 QuotaExceeded.
        var tenantBlocked = await SendSignedAsync(s3Client, new HttpRequestMessage(HttpMethod.Put, "https://api.means.local/quota-b2/over.txt")
        {
            Content = new StringContent("12345", Encoding.UTF8, "text/plain")
        });
        Assert.Equal(HttpStatusCode.Forbidden, tenantBlocked.StatusCode);
        Assert.Contains("<Code>QuotaExceeded</Code>", await tenantBlocked.Content.ReadAsStringAsync());

        // Delete tenant quota -> upload now succeeds.
        Assert.Equal(HttpStatusCode.NoContent, (await consoleClient.DeleteAsync("/api/console/tenants/meansadmin/quota")).StatusCode);
        Assert.Equal(
            HttpStatusCode.OK,
            (await SendSignedAsync(s3Client, new HttpRequestMessage(HttpMethod.Put, "https://api.means.local/quota-b2/over.txt")
            {
                Content = new StringContent("12345", Encoding.UTF8, "text/plain")
            })).StatusCode);
    }

    [Fact]
    public async Task StorageClassesWorkAcrossS3AndConsoleEndpoints()
    {
        await using var factory = new GovernanceWebApplicationFactory();
        using var consoleClient = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"),
            HandleCookies = true
        });
        using var s3Client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://api.means.local")
        });

        await LoginConsoleAsync(consoleClient);

        // Console API returns all 7 standard S3 storage classes.
        var profiles = await consoleClient.GetFromJsonAsync<IReadOnlyList<StorageClassProfile>>("/api/console/storage-classes", JsonOptions);
        Assert.NotNull(profiles);
        Assert.Contains(profiles, p => p.Name == StorageClasses.Standard);
        Assert.Contains(profiles, p => p.Name == StorageClasses.StandardIa);
        Assert.Contains(profiles, p => p.Name == StorageClasses.OnezoneIa);
        Assert.Contains(profiles, p => p.Name == StorageClasses.Glacier);
        Assert.Contains(profiles, p => p.Name == StorageClasses.DeepArchive);
        Assert.Contains(profiles, p => p.Name == StorageClasses.ReducedRedundancy);
        Assert.Contains(profiles, p => p.Name == StorageClasses.IntelligentTiering);

        // Create versioned bucket.
        Assert.Equal(HttpStatusCode.OK, (await SendSignedAsync(s3Client, new HttpRequestMessage(HttpMethod.Put, "https://api.means.local/sc-test"))).StatusCode);
        var enableVersioning = new HttpRequestMessage(HttpMethod.Put, "https://api.means.local/sc-test?versioning")
        {
            Content = new StringContent("<VersioningConfiguration><Status>Enabled</Status></VersioningConfiguration>", Encoding.UTF8, "application/xml")
        };
        Assert.Equal(HttpStatusCode.OK, (await SendSignedAsync(s3Client, enableVersioning)).StatusCode);

        // Invalid storage class returns 400 InvalidStorageClass.
        var badPut = new HttpRequestMessage(HttpMethod.Put, "https://api.means.local/sc-test/bad.txt")
        {
            Content = new StringContent("bad", Encoding.UTF8, "text/plain")
        };
        badPut.Headers.TryAddWithoutValidation("x-amz-storage-class", "QUANTUM_TAPE");
        var badPutResp = await SendSignedAsync(s3Client, badPut);
        Assert.Equal(HttpStatusCode.BadRequest, badPutResp.StatusCode);
        Assert.Contains("<Code>InvalidStorageClass</Code>", await badPutResp.Content.ReadAsStringAsync());

        // PutObject with GLACIER.
        var putGlacier = new HttpRequestMessage(HttpMethod.Put, "https://api.means.local/sc-test/cold.txt")
        {
            Content = new StringContent("cold-data", Encoding.UTF8, "text/plain")
        };
        putGlacier.Headers.TryAddWithoutValidation("x-amz-storage-class", StorageClasses.Glacier);
        Assert.Equal(HttpStatusCode.OK, (await SendSignedAsync(s3Client, putGlacier)).StatusCode);

        // CopyObject with STANDARD_IA.
        var copyWarm = new HttpRequestMessage(HttpMethod.Put, "https://api.means.local/sc-test/warm.txt");
        copyWarm.Headers.TryAddWithoutValidation("x-amz-copy-source", "/sc-test/cold.txt");
        copyWarm.Headers.TryAddWithoutValidation("x-amz-storage-class", StorageClasses.StandardIa);
        Assert.Equal(HttpStatusCode.OK, (await SendSignedAsync(s3Client, copyWarm)).StatusCode);

        // Multipart upload with DEEP_ARCHIVE.
        var initMpu = new HttpRequestMessage(HttpMethod.Post, "https://api.means.local/sc-test/deep.bin?uploads")
        {
            Content = new ByteArrayContent([])
        };
        initMpu.Headers.TryAddWithoutValidation("x-amz-storage-class", StorageClasses.DeepArchive);
        var initResp = await SendSignedAsync(s3Client, initMpu);
        Assert.Equal(HttpStatusCode.OK, initResp.StatusCode);
        var uploadId = ReadXmlTag(await initResp.Content.ReadAsStringAsync(), "UploadId")!;

        var partBytes = Encoding.UTF8.GetBytes("deep-archive-body");
        var uploadPart = new HttpRequestMessage(HttpMethod.Put, $"https://api.means.local/sc-test/deep.bin?partNumber=1&uploadId={Uri.EscapeDataString(uploadId)}")
        {
            Content = new ByteArrayContent(partBytes)
        };
        var partResp = await SendSignedAsync(s3Client, uploadPart);
        Assert.Equal(HttpStatusCode.OK, partResp.StatusCode);
        var partEtag = partResp.Headers.ETag?.Tag.Trim('"') ?? Convert.ToHexString(MD5.HashData(partBytes)).ToLowerInvariant();

        var complete = new HttpRequestMessage(HttpMethod.Post, $"https://api.means.local/sc-test/deep.bin?uploadId={Uri.EscapeDataString(uploadId)}")
        {
            Content = new StringContent(
                $"<CompleteMultipartUpload><Part><PartNumber>1</PartNumber><ETag>\"{partEtag}\"</ETag></Part></CompleteMultipartUpload>",
                Encoding.UTF8,
                "application/xml")
        };
        Assert.Equal(HttpStatusCode.OK, (await SendSignedAsync(s3Client, complete)).StatusCode);

        // HEAD and GET return x-amz-storage-class header.
        var headGlacier = await SendSignedAsync(s3Client, new HttpRequestMessage(HttpMethod.Head, "https://api.means.local/sc-test/cold.txt"));
        Assert.Equal(StorageClasses.Glacier, headGlacier.Headers.GetValues("x-amz-storage-class").Single());

        var getDeep = await SendSignedAsync(s3Client, new HttpRequestMessage(HttpMethod.Get, "https://api.means.local/sc-test/deep.bin"));
        Assert.Equal(StorageClasses.DeepArchive, getDeep.Headers.GetValues("x-amz-storage-class").Single());

        // ListObjectsV2, ListObjects (v1), and ListObjectVersions emit actual StorageClass values.
        var listV2Xml = await (await SendSignedAsync(s3Client, new HttpRequestMessage(HttpMethod.Get, "https://api.means.local/sc-test?list-type=2"))).Content.ReadAsStringAsync();
        Assert.Contains("<StorageClass>GLACIER</StorageClass>", listV2Xml);
        Assert.Contains("<StorageClass>STANDARD_IA</StorageClass>", listV2Xml);
        Assert.Contains("<StorageClass>DEEP_ARCHIVE</StorageClass>", listV2Xml);

        var listV1Xml = await (await SendSignedAsync(s3Client, new HttpRequestMessage(HttpMethod.Get, "https://api.means.local/sc-test"))).Content.ReadAsStringAsync();
        Assert.Contains("<StorageClass>GLACIER</StorageClass>", listV1Xml);
        Assert.Contains("<StorageClass>STANDARD_IA</StorageClass>", listV1Xml);
        Assert.Contains("<StorageClass>DEEP_ARCHIVE</StorageClass>", listV1Xml);

        var versionsXml = await (await SendSignedAsync(s3Client, new HttpRequestMessage(HttpMethod.Get, "https://api.means.local/sc-test?versions"))).Content.ReadAsStringAsync();
        Assert.Contains("<StorageClass>GLACIER</StorageClass>", versionsXml);
        Assert.Contains("<StorageClass>STANDARD_IA</StorageClass>", versionsXml);
        Assert.Contains("<StorageClass>DEEP_ARCHIVE</StorageClass>", versionsXml);
    }

    private static async Task LoginConsoleAsync(HttpClient client)
    {
        var response = await client.PostAsJsonAsync("/api/console/auth/login", new LoginRequest("admin", "meansadmin"));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    private static async Task<HttpResponseMessage> SendSignedAsync(
        HttpClient client,
        HttpRequestMessage request,
        string payloadHash = "UNSIGNED-PAYLOAD")
    {
        SigV4RequestSigner.Sign(
            request,
            AdminCredentials,
            now: DateTimeOffset.UtcNow,
            payloadHash: payloadHash);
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

    private sealed class GovernanceWebApplicationFactory : WebApplicationFactory<Program>
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), "means-gov-int", Guid.NewGuid().ToString("N"));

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
                    ["Means:Storage:DeploymentId"] = "gov-int-" + Guid.NewGuid().ToString("N"),
                    ["Means:Storage:SetId"] = "set-1",
                    ["Means:Storage:DefaultAccessKey"] = "meansadmin",
                    ["Means:Storage:DefaultSecretKey"] = "meansadminsecret",
                    ["Means:S3:ServiceHost"] = "api.means.local",
                    ["Means:S3:DomainSuffix"] = "means.local"
                });
            });

            return base.CreateHost(builder);
        }

        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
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
    }
}
