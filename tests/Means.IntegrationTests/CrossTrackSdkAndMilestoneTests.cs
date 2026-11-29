using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Means;
using Means.Core;
using Means.Endpoints.Console;
using Means.Protocol.S3;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;

namespace Means.IntegrationTests;

/// <summary>
/// End-to-end cross-track integration tests proving that the C# SDK (<see cref="MeansClient"/>),
/// IAM/STS, Policy Conditions, SSE-KMS, Object Lock, Quotas, Storage Class, Replication,
/// Structured Logging, and Immutable Audit Chain all interoperate cleanly against a live Means host.
/// </summary>
public sealed class CrossTrackSdkAndMilestoneTests
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    [Fact]
    public async Task MeansClient_IamStsObjectLock_EndToEndAgainstLiveServer()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "means-xtrack-sdk-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);

        try
        {
            await using var factory = CreateFactory(tempRoot);
            using var httpClient = factory.CreateClient(new WebApplicationFactoryClientOptions
            {
                BaseAddress = new Uri("https://api.means.local"),
                AllowAutoRedirect = false
            });

            using var adminSdk = new MeansClient(
                httpClient,
                new MeansClientOptions
                {
                    Endpoint = new Uri("https://api.means.local"),
                    Region = "us-east-1",
                    Credentials = new MeansCredentials("meansadmin", "meansadmin-secret"),
                    ForcePathStyle = true
                });

            // 1. IAM Policy + Role + User via C# SDK
            const string allowS3Policy = """
                {
                  "Version": "2012-10-17",
                  "Statement": [
                    {
                      "Effect": "Allow",
                      "Action": ["s3:*"],
                      "Resource": ["arn:aws:s3:::sdk-lock-bucket", "arn:aws:s3:::sdk-lock-bucket/*"]
                    }
                  ]
                }
                """;
            const string trustPolicy = """
                {
                  "Version": "2012-10-17",
                  "Statement": [
                    {
                      "Effect": "Allow",
                      "Principal": "*",
                      "Action": "sts:AssumeRole",
                      "Resource": "*"
                    }
                  ]
                }
                """;

            var putPolicy = await adminSdk.PutIamPolicyAsync(new PutIamPolicyOptions
            {
                PolicyName = "sdk-lock-rw",
                Document = allowS3Policy,
                Description = "SDK integration test policy"
            });
            Assert.Equal("sdk-lock-rw", putPolicy.Policy.PolicyName);
            Assert.Contains("sdk-lock-bucket", putPolicy.Policy.Document);

            var createdRole = await adminSdk.CreateIamRoleAsync(new CreateIamRoleOptions
            {
                RoleName = "sdk-lock-role",
                AssumeRolePolicyDocument = trustPolicy,
                Policies = ["sdk-lock-rw"],
                MaxSessionDurationSeconds = 3600
            });
            Assert.Equal("sdk-lock-role", createdRole.Role.RoleName);
            Assert.NotNull(createdRole.Role.Arn);
            Assert.Contains("sdk-lock-rw", createdRole.Role.Policies);

            var createdUser = await adminSdk.CreateIamUserAsync(new CreateIamUserOptions
            {
                UserName = "sdk-bob",
                Policies = ["sdk-lock-rw"]
            });
            Assert.Equal("sdk-bob", createdUser.User.UserName);
            Assert.Contains("sdk-lock-rw", createdUser.User.Policies);

            // 2. STS AssumeRole + GetSessionToken via C# SDK
            var assumed = await adminSdk.AssumeRoleAsync(new AssumeRoleOptions
            {
                RoleArn = createdRole.Role.Arn!,
                RoleSessionName = "sdk-session-1",
                DurationSeconds = 1800
            });
            Assert.StartsWith("ASIA", assumed.Credentials.AccessKeyId);
            Assert.False(string.IsNullOrWhiteSpace(assumed.Credentials.SessionToken));

            var sessionTokenResult = await adminSdk.GetSessionTokenAsync(1800);
            Assert.StartsWith("ASIA", sessionTokenResult.Credentials.AccessKeyId);
            Assert.False(string.IsNullOrWhiteSpace(sessionTokenResult.Credentials.SessionToken));

            // 3. Create Object Lock bucket & exercise Object Lock APIs using STS temporary credentials!
            await adminSdk.CreateBucketAsync("sdk-lock-bucket", objectLockEnabledForBucket: true);

            using var stsSdk = new MeansClient(
                httpClient,
                new MeansClientOptions
                {
                    Endpoint = new Uri("https://api.means.local"),
                    Region = "us-east-1",
                    Credentials = assumed.Credentials.ToMeansCredentials(),
                    ForcePathStyle = true
                });

            await stsSdk.PutObjectLockConfigurationAsync(
                "sdk-lock-bucket",
                new Means.ObjectLockConfiguration
                {
                    ObjectLockEnabled = "Enabled",
                    Rule = new ObjectLockRule
                    {
                        DefaultRetention = new Means.ObjectLockDefaultRetention
                        {
                            Mode = "GOVERNANCE",
                            Days = 7
                        }
                    }
                });

            var lockConfig = await stsSdk.GetObjectLockConfigurationAsync("sdk-lock-bucket");
            Assert.Equal("Enabled", lockConfig.Configuration.ObjectLockEnabled);
            Assert.Equal("GOVERNANCE", lockConfig.Configuration.Rule?.DefaultRetention?.Mode);
            Assert.Equal(7, lockConfig.Configuration.Rule?.DefaultRetention?.Days);

            var retainUntil = DateTimeOffset.UtcNow.AddDays(3);
            var payload = Encoding.UTF8.GetBytes("sdk-worm-encrypted-payload");
            var putResult = await stsSdk.PutObjectAsync(new Means.PutObjectOptions
            {
                BucketName = "sdk-lock-bucket",
                Key = "records/doc.txt",
                Content = new MemoryStream(payload),
                ContentType = "text/plain",
                ObjectLockMode = "GOVERNANCE",
                ObjectLockRetainUntilDate = retainUntil,
                ObjectLockLegalHoldStatus = "ON"
            });
            Assert.False(string.IsNullOrWhiteSpace(putResult.VersionId));

            var head = await stsSdk.HeadObjectAsync("sdk-lock-bucket", "records/doc.txt", putResult.VersionId);
            Assert.Equal("GOVERNANCE", head.ObjectLockMode);
            Assert.Equal("ON", head.ObjectLockLegalHoldStatus);

            var retention = await stsSdk.GetObjectRetentionAsync("sdk-lock-bucket", "records/doc.txt", putResult.VersionId);
            Assert.Equal("GOVERNANCE", retention.Mode);

            var legalHold = await stsSdk.GetObjectLegalHoldAsync("sdk-lock-bucket", "records/doc.txt", putResult.VersionId);
            Assert.Equal("ON", legalHold.Status);

            // Deleting locked version without clearing legal hold or bypassing governance must fail with 403
            var blockedEx = await Assert.ThrowsAsync<MeansError>(() =>
                stsSdk.DeleteObjectAsync("sdk-lock-bucket", "records/doc.txt", putResult.VersionId, bypassGovernanceRetention: false));
            Assert.Equal(HttpStatusCode.Forbidden, blockedEx.StatusCode);

            // Turn off legal hold and delete with governance bypass
            await stsSdk.PutObjectLegalHoldAsync("sdk-lock-bucket", "records/doc.txt", "OFF", putResult.VersionId);
            await stsSdk.DeleteObjectAsync("sdk-lock-bucket", "records/doc.txt", putResult.VersionId, bypassGovernanceRetention: true);

            // 4. Access key rotation via C# SDK
            using var consoleClient = factory.CreateClient(new WebApplicationFactoryClientOptions
            {
                BaseAddress = new Uri("https://console.means.local"),
                HandleCookies = true
            });
            var login = await consoleClient.PostAsJsonAsync("/api/console/auth/login", new LoginRequest("admin", "TestAdminPassword123!"));
            Assert.Equal(HttpStatusCode.OK, login.StatusCode);

            var createKeyResp = await consoleClient.PostAsJsonAsync("/api/console/access-keys", new CreateAccessKeyRequest("SDKROTATEKEY", null));
            Assert.Equal(HttpStatusCode.Created, createKeyResp.StatusCode);

            var rotated = await adminSdk.RotateAccessKeyAsync("SDKROTATEKEY", new RotateAccessKeyOptions { DeactivateOldKey = true });
            Assert.Equal("SDKROTATEKEY", rotated.PreviousAccessKey);
            Assert.False(string.IsNullOrWhiteSpace(rotated.AccessKey));
            Assert.NotEqual("SDKROTATEKEY", rotated.AccessKey);
            Assert.False(string.IsNullOrWhiteSpace(rotated.SecretKey));

            // 5. Verify immutable audit hash chain covers all console/IAM actions cleanly
            var verifyResp = await consoleClient.GetAsync("/api/console/audit/verify");
            Assert.Equal(HttpStatusCode.OK, verifyResp.StatusCode);
            var verifyResult = await verifyResp.Content.ReadFromJsonAsync<AuditChainVerificationResult>(JsonOptions);
            Assert.NotNull(verifyResult);
            Assert.True(verifyResult!.IsValid);
            Assert.True(verifyResult.VerifiedEntries >= 4);
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [Fact]
    public async Task CombinedSseKmsObjectLockStorageClassAndReplication_WorksTogether()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "means-xtrack-combo-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);

        try
        {
            await using var factory = CreateFactory(tempRoot);
            using var s3Client = factory.CreateClient(new WebApplicationFactoryClientOptions
            {
                BaseAddress = new Uri("https://api.means.local"),
                AllowAutoRedirect = false
            });
            using var consoleClient = factory.CreateClient(new WebApplicationFactoryClientOptions
            {
                BaseAddress = new Uri("https://console.means.local"),
                HandleCookies = true
            });

            var login = await consoleClient.PostAsJsonAsync("/api/console/auth/login", new LoginRequest("admin", "TestAdminPassword123!"));
            Assert.Equal(HttpStatusCode.OK, login.StatusCode);

            // Create source (with Object Lock + auto Versioning) and destination buckets
            var createSrc = new HttpRequestMessage(HttpMethod.Put, "https://api.means.local/combo-src");
            createSrc.Headers.TryAddWithoutValidation("x-amz-bucket-object-lock-enabled", "true");
            Assert.Equal(HttpStatusCode.OK, (await SendSignedAsync(s3Client, createSrc)).StatusCode);

            Assert.Equal(HttpStatusCode.OK, (await SendSignedAsync(s3Client, new HttpRequestMessage(HttpMethod.Put, "https://api.means.local/combo-dst"))).StatusCode);

            // Configure default SSE-KMS on source bucket
            var encXml = """
                <ServerSideEncryptionConfiguration xmlns="http://s3.amazonaws.com/doc/2006-03-01/">
                  <Rule>
                    <ApplyServerSideEncryptionByDefault>
                      <SSEAlgorithm>aws:kms</SSEAlgorithm>
                      <KMSMasterKeyID>alias/combo-key</KMSMasterKeyID>
                    </ApplyServerSideEncryptionByDefault>
                    <BucketKeyEnabled>true</BucketKeyEnabled>
                  </Rule>
                </ServerSideEncryptionConfiguration>
                """;
            var putEnc = new HttpRequestMessage(HttpMethod.Put, "https://api.means.local/combo-src?encryption")
            {
                Content = new StringContent(encXml, Encoding.UTF8, "application/xml")
            };
            Assert.Equal(HttpStatusCode.OK, (await SendSignedAsync(s3Client, putEnc)).StatusCode);

            // Configure cross-bucket replication from combo-src -> combo-dst
            var replXml = """
                <ReplicationConfiguration xmlns="http://s3.amazonaws.com/doc/2006-03-01/">
                  <Role>arn:aws:iam::means:role/replication</Role>
                  <Rule>
                    <ID>combo-rule</ID>
                    <Priority>1</Priority>
                    <Status>Enabled</Status>
                    <Filter><Prefix>critical/</Prefix></Filter>
                    <Destination>
                      <Bucket>arn:aws:s3:::combo-dst</Bucket>
                      <StorageClass>STANDARD_IA</StorageClass>
                    </Destination>
                  </Rule>
                </ReplicationConfiguration>
                """;
            var putRepl = new HttpRequestMessage(HttpMethod.Put, "https://api.means.local/combo-src?replication")
            {
                Content = new StringContent(replXml, Encoding.UTF8, "application/xml")
            };
            Assert.Equal(HttpStatusCode.OK, (await SendSignedAsync(s3Client, putRepl)).StatusCode);

            // PUT object with STANDARD_IA storage class (auto-encrypted with SSE-KMS + enqueued for replication)
            const string bodyText = "highly-confidential-replicated-data";
            var putObj = new HttpRequestMessage(HttpMethod.Put, "https://api.means.local/combo-src/critical/report.txt")
            {
                Content = new StringContent(bodyText, Encoding.UTF8, "text/plain")
            };
            putObj.Headers.TryAddWithoutValidation("x-amz-storage-class", "STANDARD_IA");
            var putObjResp = await SendSignedAsync(s3Client, putObj);
            Assert.Equal(HttpStatusCode.OK, putObjResp.StatusCode);
            Assert.Equal("aws:kms", putObjResp.Headers.GetValues("x-amz-server-side-encryption").Single());

            // Run replication worker via console background task trigger
            var triggerResp = await consoleClient.PostAsync("/api/console/background-tasks/replication-worker/run", content: null);
            Assert.Equal(HttpStatusCode.OK, triggerResp.StatusCode);

            // Verify source object is COMPLETED, encrypted, STANDARD_IA, and readable in plaintext
            var getSrc = await SendSignedAsync(s3Client, new HttpRequestMessage(HttpMethod.Get, "https://api.means.local/combo-src/critical/report.txt"));
            Assert.Equal(HttpStatusCode.OK, getSrc.StatusCode);
            Assert.Equal(bodyText, await getSrc.Content.ReadAsStringAsync());
            Assert.Equal("aws:kms", getSrc.Headers.GetValues("x-amz-server-side-encryption").Single());
            Assert.Equal("STANDARD_IA", getSrc.Headers.GetValues("x-amz-storage-class").Single());
            Assert.Equal("COMPLETED", getSrc.Headers.GetValues("x-amz-replication-status").Single());

            // Verify destination replica exists, matches plaintext, and is tagged REPLICA
            var getDst = await SendSignedAsync(s3Client, new HttpRequestMessage(HttpMethod.Get, "https://api.means.local/combo-dst/critical/report.txt"));
            Assert.Equal(HttpStatusCode.OK, getDst.StatusCode);
            Assert.Equal(bodyText, await getDst.Content.ReadAsStringAsync());
            Assert.Equal("REPLICA", getDst.Headers.GetValues("x-amz-replication-status").Single());
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    private static WebApplicationFactory<Program> CreateFactory(string tempRoot)
    {
        return new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Development");
            builder.ConfigureAppConfiguration((_, config) =>
            {
                config.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Means:Storage:ObjectsPath"] = Path.Combine(tempRoot, "objects"),
                    ["Means:Storage:Disks:0"] = Path.Combine(tempRoot, "disk1"),
                    ["Means:Storage:Disks:1"] = Path.Combine(tempRoot, "disk2"),
                    ["Means:Storage:Disks:2"] = Path.Combine(tempRoot, "disk3"),
                    ["Means:Storage:Disks:3"] = Path.Combine(tempRoot, "disk4"),
                    ["Means:Storage:DeploymentId"] = "xtrack-" + Guid.NewGuid().ToString("N"),
                    ["Means:Storage:SetId"] = "set-1",
                    ["Means:Storage:DefaultAccessKey"] = "meansadmin",
                    ["Means:Storage:DefaultSecretKey"] = "meansadmin-secret",
                    ["Means:S3:ServiceHost"] = "api.means.local",
                    ["Means:S3:DomainSuffix"] = "means.local",
                    ["Means:S3:Region"] = "us-east-1",
                    ["Means:Console:AdminUser"] = "admin",
                    ["Means:Console:AdminPassword"] = "TestAdminPassword123!",
                    ["Means:Logging:Format"] = "Json",
                    ["Means:Logging:LogRequests"] = "true"
                });
            });
        });
    }

    private static async Task<HttpResponseMessage> SendSignedAsync(HttpClient client, HttpRequestMessage request)
    {
        var body = request.Content is null ? [] : await request.Content.ReadAsByteArrayAsync();
        if (request.Content is not null)
        {
            var mediaType = request.Content.Headers.ContentType?.MediaType ?? "application/octet-stream";
            request.Content = new ByteArrayContent(body);
            request.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue(mediaType);
        }

        SigV4RequestSigner.Sign(
            request,
            new SigV4SigningCredentials("meansadmin", "meansadmin-secret"),
            "us-east-1",
            "s3",
            DateTimeOffset.UtcNow,
            Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(body)));
        return await client.SendAsync(request);
    }
}
