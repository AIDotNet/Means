using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using Means.Core;
using Means.Endpoints.Console;
using Means.Endpoints.Iam;
using Means.Protocol.S3;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Means.IntegrationTests;

public sealed class IamStsTenancyRbacTests
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private static readonly SigV4SigningCredentials RootCredentials = new("meansadmin", "meansadminsecret");

    [Fact]
    public async Task IamRestApiManagesTenantsPoliciesUsersRolesAndEnforcesAttachedPoliciesOnS3()
    {
        await using var factory = new TestFactory();
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://api.means.local")
        });

        // Anonymous IAM access is rejected.
        var anon = await client.GetAsync("/api/iam/users");
        Assert.Equal(HttpStatusCode.Forbidden, anon.StatusCode);

        // Create tenant via SigV4-signed IAM API (service = "iam").
        var createTenant = await SendJsonSignedAsync(
            client,
            HttpMethod.Post,
            "https://api.means.local/api/iam/tenants",
            new CreateIamTenantRequest("tenant-alpha", "Tenant Alpha", "Alpha namespace"),
            RootCredentials,
            service: "iam");
        Assert.Equal(HttpStatusCode.Created, createTenant.StatusCode);

        // Create managed policy allowing read-only access to alpha-docs/*.
        const string readOnlyPolicy = """
            {
              "Version": "2012-10-17",
              "Statement": [
                {
                  "Effect": "Allow",
                  "Action": ["s3:GetObject", "s3:ListBucket"],
                  "Resource": ["arn:aws:s3:::alpha-docs", "arn:aws:s3:::alpha-docs/*"]
                }
              ]
            }
            """;
        var putPolicy = await SendJsonSignedAsync(
            client,
            HttpMethod.Put,
            "https://api.means.local/api/iam/policies/alpha-readonly",
            new PutIamPolicyRequest(readOnlyPolicy, "tenant-alpha", "Read-only alpha docs"),
            RootCredentials,
            service: "iam");
        Assert.Equal(HttpStatusCode.OK, putPolicy.StatusCode);

        // Create IAM user attached to that policy.
        var createUser = await SendJsonSignedAsync(
            client,
            HttpMethod.Post,
            "https://api.means.local/api/iam/users",
            new CreateIamUserRequest("reader-1", "tenant-alpha", ["alpha-readonly"]),
            RootCredentials,
            service: "iam");
        Assert.Equal(HttpStatusCode.Created, createUser.StatusCode);
        var userDto = await ReadJsonAsync<IamUserDto>(createUser);
        Assert.Equal("reader-1", userDto.UserName);
        Assert.Equal("tenant-alpha", userDto.TenantId);

        // Create access key for user.
        var createKey = await SendJsonSignedAsync(
            client,
            HttpMethod.Post,
            "https://api.means.local/api/iam/users/reader-1/access-keys",
            new CreateUserAccessKeyRequest(),
            RootCredentials,
            service: "iam");
        Assert.Equal(HttpStatusCode.Created, createKey.StatusCode);
        var keyResult = await ReadJsonAsync<AccessKeySecretResult>(createKey);
        var userCreds = new SigV4SigningCredentials(keyResult.AccessKey, keyResult.SecretKey);

        // Root creates bucket and tags it for tenant-alpha, uploads an object.
        Assert.Equal(HttpStatusCode.OK, (await SendSignedAsync(client, new HttpRequestMessage(HttpMethod.Put, "https://api.means.local/alpha-docs"), RootCredentials)).StatusCode);
        var iamStore = factory.Services.GetRequiredService<IIamStore>();
        await iamStore.SetBucketTenantAsync("alpha-docs", "tenant-alpha", CancellationToken.None);

        var putObj = new HttpRequestMessage(HttpMethod.Put, "https://api.means.local/alpha-docs/readme.txt")
        {
            Content = new StringContent("hello-alpha", Encoding.UTF8, "text/plain")
        };
        Assert.Equal(HttpStatusCode.OK, (await SendSignedAsync(client, putObj, RootCredentials)).StatusCode);

        // IAM user can read (allowed by attached managed policy).
        var getAllowed = await SendSignedAsync(client, new HttpRequestMessage(HttpMethod.Get, "https://api.means.local/alpha-docs/readme.txt"), userCreds);
        Assert.Equal(HttpStatusCode.OK, getAllowed.StatusCode);
        Assert.Equal("hello-alpha", await getAllowed.Content.ReadAsStringAsync());

        // IAM user cannot write (denied because policy only allows GetObject & ListBucket).
        var putDenied = new HttpRequestMessage(HttpMethod.Put, "https://api.means.local/alpha-docs/write.txt")
        {
            Content = new StringContent("blocked", Encoding.UTF8, "text/plain")
        };
        var putResponse = await SendSignedAsync(client, putDenied, userCreds);
        Assert.Equal(HttpStatusCode.Forbidden, putResponse.StatusCode);

        // Verify GET /api/iam/users/{userName} and DELETE cleanup.
        var getUser = await SendSignedAsync(client, new HttpRequestMessage(HttpMethod.Get, "https://api.means.local/api/iam/users/reader-1"), RootCredentials, service: "iam");
        Assert.Equal(HttpStatusCode.OK, getUser.StatusCode);

        var deleteUser = await SendSignedAsync(client, new HttpRequestMessage(HttpMethod.Delete, "https://api.means.local/api/iam/users/reader-1"), RootCredentials, service: "iam");
        Assert.Equal(HttpStatusCode.NoContent, deleteUser.StatusCode);

        // Deleted user's key no longer authenticates.
        var afterDelete = await SendSignedAsync(client, new HttpRequestMessage(HttpMethod.Get, "https://api.means.local/alpha-docs/readme.txt"), userCreds);
        Assert.Equal(HttpStatusCode.Forbidden, afterDelete.StatusCode);
    }

    [Fact]
    public async Task StsAssumeRoleAndGetSessionTokenIssueTemporaryCredentialsEnforcedByS3()
    {
        await using var factory = new TestFactory();
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://api.means.local")
        });

        // Create bucket and two objects.
        Assert.Equal(HttpStatusCode.OK, (await SendSignedAsync(client, new HttpRequestMessage(HttpMethod.Put, "https://api.means.local/sts-bucket"), RootCredentials)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await SendSignedAsync(client, new HttpRequestMessage(HttpMethod.Put, "https://api.means.local/sts-bucket/public/a.txt") { Content = new StringContent("public-data") }, RootCredentials)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await SendSignedAsync(client, new HttpRequestMessage(HttpMethod.Put, "https://api.means.local/sts-bucket/private/b.txt") { Content = new StringContent("private-data") }, RootCredentials)).StatusCode);

        // Create role allowing all reads in sts-bucket/*.
        const string trustPolicy = """{"Statement":[{"Effect":"Allow","Principal":{"AWS":"meansadmin"},"Action":"sts:AssumeRole"}]}""";
        const string roleInlinePolicy = """{"Statement":[{"Effect":"Allow","Action":"s3:GetObject","Resource":"arn:aws:s3:::sts-bucket/*"}]}""";
        var createRole = await SendJsonSignedAsync(
            client,
            HttpMethod.Post,
            "https://api.means.local/api/iam/roles",
            new CreateIamRoleRequest("s3-reader-role", trustPolicy, null, null, roleInlinePolicy, 3600),
            RootCredentials,
            service: "iam");
        Assert.Equal(HttpStatusCode.Created, createRole.StatusCode);
        var role = await ReadJsonAsync<IamRole>(createRole);

        // AssumeRole on POST /sts with an inline session policy further restricting to public/*.
        const string sessionPolicy = """{"Statement":[{"Effect":"Allow","Action":"s3:GetObject","Resource":"arn:aws:s3:::sts-bucket/public/*"}]}""";
        var assumeReq = new HttpRequestMessage(HttpMethod.Post, "https://api.means.local/sts")
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["Action"] = "AssumeRole",
                ["Version"] = "2011-06-15",
                ["RoleArn"] = role.Arn!,
                ["RoleSessionName"] = "ci-session",
                ["DurationSeconds"] = "900",
                ["Policy"] = sessionPolicy
            })
        };
        var assumeResp = await SendSignedAsync(client, assumeReq, RootCredentials, service: "sts");
        Assert.Equal(HttpStatusCode.OK, assumeResp.StatusCode);
        var assumeXml = await assumeResp.Content.ReadAsStringAsync();
        Assert.Contains("https://sts.amazonaws.com/doc/2011-06-15/", assumeXml, StringComparison.Ordinal);

        var (ak, sk, token) = ParseStsCredentials(assumeXml);
        Assert.StartsWith("ASIA", ak, StringComparison.Ordinal);
        Assert.False(string.IsNullOrWhiteSpace(sk));
        Assert.False(string.IsNullOrWhiteSpace(token));
        var stsCreds = new SigV4SigningCredentials(ak, sk, token);

        // STS credentials can read public/a.txt (allowed by BOTH role and session policy).
        var readPublic = await SendSignedAsync(client, new HttpRequestMessage(HttpMethod.Get, "https://api.means.local/sts-bucket/public/a.txt"), stsCreds);
        Assert.Equal(HttpStatusCode.OK, readPublic.StatusCode);
        Assert.Equal("public-data", await readPublic.Content.ReadAsStringAsync());

        // STS credentials cannot read private/b.txt (denied by inline session policy intersection).
        var readPrivate = await SendSignedAsync(client, new HttpRequestMessage(HttpMethod.Get, "https://api.means.local/sts-bucket/private/b.txt"), stsCreds);
        Assert.Equal(HttpStatusCode.Forbidden, readPrivate.StatusCode);

        // Tampered security token returns 403 InvalidToken.
        var tamperedCreds = new SigV4SigningCredentials(ak, sk, "invalid-session-token");
        var badTokenResp = await SendSignedAsync(client, new HttpRequestMessage(HttpMethod.Get, "https://api.means.local/sts-bucket/public/a.txt"), tamperedCreds);
        Assert.Equal(HttpStatusCode.Forbidden, badTokenResp.StatusCode);
        Assert.Contains("<Code>InvalidToken</Code>", await badTokenResp.Content.ReadAsStringAsync(), StringComparison.Ordinal);

        // Expired STS session returns 403 ExpiredToken.
        var iamStore = factory.Services.GetRequiredService<IIamStore>();
        var expiredSession = new StsSessionCredential(
            "ASIAEXPIREDTEST00001",
            "expired-secret",
            "expired-session-token",
            DateTimeOffset.UtcNow.AddSeconds(-5),
            "arn:aws:sts::means:assumed-role/s3-reader-role/old",
            "s3-reader-role",
            "old");
        await iamStore.CreateStsSessionAsync(expiredSession, CancellationToken.None);
        var expiredResp = await SendSignedAsync(
            client,
            new HttpRequestMessage(HttpMethod.Get, "https://api.means.local/sts-bucket/public/a.txt"),
            new SigV4SigningCredentials(expiredSession.AccessKeyId, expiredSession.SecretAccessKey, expiredSession.SessionToken));
        Assert.Equal(HttpStatusCode.Forbidden, expiredResp.StatusCode);
        Assert.Contains("<Code>ExpiredToken</Code>", await expiredResp.Content.ReadAsStringAsync(), StringComparison.Ordinal);

        // GetSessionToken intercepted on POST / (AWS STS Query API root endpoint).
        var sessionTokenReq = new HttpRequestMessage(HttpMethod.Post, "https://api.means.local/")
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["Action"] = "GetSessionToken",
                ["Version"] = "2011-06-15",
                ["DurationSeconds"] = "900"
            })
        };
        var sessionTokenResp = await SendSignedAsync(client, sessionTokenReq, RootCredentials, service: "sts");
        Assert.Equal(HttpStatusCode.OK, sessionTokenResp.StatusCode);
        var (stAk, stSk, stToken) = ParseStsCredentials(await sessionTokenResp.Content.ReadAsStringAsync());
        Assert.StartsWith("ASIA", stAk, StringComparison.Ordinal);

        // Presigned URL using STS session credentials works.
        var presigned = SigV4RequestSigner.Presign(
            new Uri("https://api.means.local/sts-bucket/private/b.txt"),
            HttpMethod.Get,
            new SigV4SigningCredentials(stAk, stSk, stToken),
            TimeSpan.FromMinutes(5));
        var presignedResp = await client.GetAsync(presigned);
        Assert.Equal(HttpStatusCode.OK, presignedResp.StatusCode);
        Assert.Equal("private-data", await presignedResp.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task PolicyConditionsAndPerTenantIsolationAreEnforcedEndToEnd()
    {
        await using var factory = new TestFactory();
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://api.means.local")
        });

        var iamStore = factory.Services.GetRequiredService<IIamStore>();
        await iamStore.CreateTenantAsync("tenant-a", "Tenant A", null, CancellationToken.None);
        await iamStore.CreateTenantAsync("tenant-b", "Tenant B", null, CancellationToken.None);

        var keyA = await iamStore.CreateTenantAccessKeyAsync("ak-tenant-a", null, "tenant-a", null, CancellationToken.None);
        var keyB = await iamStore.CreateTenantAccessKeyAsync("ak-tenant-b", null, "tenant-b", null, CancellationToken.None);
        var credsA = new SigV4SigningCredentials(keyA.AccessKey, keyA.SecretKey);
        var credsB = new SigV4SigningCredentials(keyB.AccessKey, keyB.SecretKey);

        // Each tenant creates its own bucket.
        Assert.Equal(HttpStatusCode.OK, (await SendSignedAsync(client, new HttpRequestMessage(HttpMethod.Put, "https://api.means.local/bucket-a"), credsA)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await SendSignedAsync(client, new HttpRequestMessage(HttpMethod.Put, "https://api.means.local/bucket-b"), credsB)).StatusCode);

        // Tenant A puts an object in its bucket.
        Assert.Equal(HttpStatusCode.OK, (await SendSignedAsync(client, new HttpRequestMessage(HttpMethod.Put, "https://api.means.local/bucket-a/doc.txt") { Content = new StringContent("secret-a") }, credsA)).StatusCode);

        // ListBuckets returns only the tenant's own buckets; root sees both.
        var listA = await (await SendSignedAsync(client, new HttpRequestMessage(HttpMethod.Get, "https://api.means.local/"), credsA)).Content.ReadAsStringAsync();
        Assert.Contains("<Name>bucket-a</Name>", listA, StringComparison.Ordinal);
        Assert.DoesNotContain("<Name>bucket-b</Name>", listA, StringComparison.Ordinal);

        var listB = await (await SendSignedAsync(client, new HttpRequestMessage(HttpMethod.Get, "https://api.means.local/"), credsB)).Content.ReadAsStringAsync();
        Assert.Contains("<Name>bucket-b</Name>", listB, StringComparison.Ordinal);
        Assert.DoesNotContain("<Name>bucket-a</Name>", listB, StringComparison.Ordinal);

        var listRoot = await (await SendSignedAsync(client, new HttpRequestMessage(HttpMethod.Get, "https://api.means.local/"), RootCredentials)).Content.ReadAsStringAsync();
        Assert.Contains("<Name>bucket-a</Name>", listRoot, StringComparison.Ordinal);
        Assert.Contains("<Name>bucket-b</Name>", listRoot, StringComparison.Ordinal);

        // Cross-tenant bucket/object access returns 403 AccessDenied.
        var crossGet = await SendSignedAsync(client, new HttpRequestMessage(HttpMethod.Get, "https://api.means.local/bucket-a/doc.txt"), credsB);
        Assert.Equal(HttpStatusCode.Forbidden, crossGet.StatusCode);
        var crossPut = await SendSignedAsync(client, new HttpRequestMessage(HttpMethod.Put, "https://api.means.local/bucket-a/hijack.txt") { Content = new StringContent("nope") }, credsB);
        Assert.Equal(HttpStatusCode.Forbidden, crossPut.StatusCode);
        var crossCreate = await SendSignedAsync(client, new HttpRequestMessage(HttpMethod.Put, "https://api.means.local/bucket-a"), credsB);
        Assert.Equal(HttpStatusCode.Forbidden, crossCreate.StatusCode);

        // Bucket policy Condition on aws:SecureTransport and s3:prefix.
        const string conditionalBucketPolicy = """
            {
              "Version": "2012-10-17",
              "Statement": [
                {
                  "Effect": "Deny",
                  "Principal": "*",
                  "Action": "s3:ListBucket",
                  "Resource": "arn:aws:s3:::bucket-a",
                  "Condition": {
                    "StringLike": { "s3:prefix": "restricted/*" }
                  }
                }
              ]
            }
            """;
        var putPolicyReq = new HttpRequestMessage(HttpMethod.Put, "https://api.means.local/bucket-a?policy")
        {
            Content = new StringContent(conditionalBucketPolicy, Encoding.UTF8, "application/json")
        };
        Assert.Equal(HttpStatusCode.NoContent, (await SendSignedAsync(client, putPolicyReq, credsA)).StatusCode);

        // Listing restricted/* is denied by Condition; listing public/* succeeds.
        var deniedList = await SendSignedAsync(client, new HttpRequestMessage(HttpMethod.Get, "https://api.means.local/bucket-a?list-type=2&prefix=restricted/items"), credsA);
        Assert.Equal(HttpStatusCode.Forbidden, deniedList.StatusCode);

        var allowedList = await SendSignedAsync(client, new HttpRequestMessage(HttpMethod.Get, "https://api.means.local/bucket-a?list-type=2&prefix=public/"), credsA);
        Assert.Equal(HttpStatusCode.OK, allowedList.StatusCode);
    }

    [Fact]
    public async Task AccessKeyRotationAndImmutableAuditVerificationWorkViaApiAndConsole()
    {
        var auditFilePath = Path.Combine(Path.GetTempPath(), "means-audit-it-" + Guid.NewGuid().ToString("N"), "audit.ndjson");
        await using var factory = new TestFactory(new Dictionary<string, string?>
        {
            ["Means:Storage:AuditLogFilePath"] = auditFilePath
        });
        using var s3Client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://api.means.local")
        });
        using var consoleClient = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"),
            HandleCookies = true
        });

        // Login to Console as Admin.
        var login = await consoleClient.PostAsJsonAsync("/api/console/auth/login", new LoginRequest("admin", "meansadmin"));
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);

        // Create a scoped access key via Console.
        var createKeyResp = await consoleClient.PostAsJsonAsync(
            "/api/console/access-keys",
            new CreateAccessKeyRequest("rotate-source-key"));
        Assert.Equal(HttpStatusCode.Created, createKeyResp.StatusCode);
        var originalKey = await ReadJsonAsync<AccessKeySecretResult>(createKeyResp);
        var oldCreds = new SigV4SigningCredentials(originalKey.AccessKey, originalKey.SecretKey);

        // Rotate via IAM API with disableOldKey = true.
        var rotateResp = await SendJsonSignedAsync(
            s3Client,
            HttpMethod.Post,
            $"https://api.means.local/api/iam/access-keys/{originalKey.AccessKey}/rotate",
            new RotateAccessKeyRequest(DisableOldKey: true),
            RootCredentials,
            service: "iam");
        Assert.Equal(HttpStatusCode.OK, rotateResp.StatusCode);
        var rotation = await ReadJsonAsync<AccessKeyRotationResult>(rotateResp);
        Assert.Equal(originalKey.AccessKey, rotation.PreviousAccessKey);
        Assert.True(rotation.PreviousKeyDisabled);
        var newCreds = new SigV4SigningCredentials(rotation.NewKey.AccessKey, rotation.NewKey.SecretKey);

        // Old key is disabled (403); new key works (200).
        Assert.Equal(HttpStatusCode.Forbidden, (await SendSignedAsync(s3Client, new HttpRequestMessage(HttpMethod.Get, "https://api.means.local/"), oldCreds)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await SendSignedAsync(s3Client, new HttpRequestMessage(HttpMethod.Get, "https://api.means.local/"), newCreds)).StatusCode);

        // Rotate the new key via Console API with grace period (disableOldKey = false): both work!
        var consoleRotate = await consoleClient.PostAsJsonAsync(
            $"/api/console/access-keys/{rotation.NewKey.AccessKey}/rotate",
            new RotateAccessKeyRequest(DisableOldKey: false));
        Assert.Equal(HttpStatusCode.OK, consoleRotate.StatusCode);
        var graceRotation = await ReadJsonAsync<AccessKeyRotationResult>(consoleRotate);
        Assert.False(graceRotation.PreviousKeyDisabled);
        var thirdCreds = new SigV4SigningCredentials(graceRotation.NewKey.AccessKey, graceRotation.NewKey.SecretKey);
        Assert.Equal(HttpStatusCode.OK, (await SendSignedAsync(s3Client, new HttpRequestMessage(HttpMethod.Get, "https://api.means.local/"), newCreds)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await SendSignedAsync(s3Client, new HttpRequestMessage(HttpMethod.Get, "https://api.means.local/"), thirdCreds)).StatusCode);

        // Verify immutable audit hash chain via GET /api/console/audit/verify.
        var verifyResp = await consoleClient.GetAsync("/api/console/audit/verify");
        Assert.Equal(HttpStatusCode.OK, verifyResp.StatusCode);
        var verify = await ReadJsonAsync<AuditChainVerificationResult>(verifyResp);
        Assert.True(verify.IsValid);
        Assert.True(verify.TotalEntries >= 4);
        Assert.Equal(verify.TotalEntries, verify.VerifiedEntries);
        Assert.Null(verify.FirstBrokenSequence);

        // Verify NDJSON audit sink file has entries.
        Assert.True(File.Exists(auditFilePath));
        var lines = await File.ReadAllLinesAsync(auditFilePath);
        Assert.Equal(verify.TotalEntries, lines.LongLength);
    }

    [Fact]
    public async Task ConsoleRbacEnforcesAdminOperatorAuditorReadOnlyAndIamBackedUsers()
    {
        await using var factory = new TestFactory(new Dictionary<string, string?>
        {
            ["Means:Console:Users:0:UserName"] = "ops-user",
            ["Means:Console:Users:0:Password"] = "OperatorPass#123",
            ["Means:Console:Users:0:Role"] = "Operator",
            ["Means:Console:Users:1:UserName"] = "audit-user",
            ["Means:Console:Users:1:Password"] = "AuditorPass#123",
            ["Means:Console:Users:1:Role"] = "Auditor",
            ["Means:Console:Users:2:UserName"] = "viewer-user",
            ["Means:Console:Users:2:Password"] = "ViewerPass#123",
            ["Means:Console:Users:2:Role"] = "ReadOnly"
        });

        // 1. ReadOnly user
        using (var viewer = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost"), HandleCookies = true }))
        {
            var login = await viewer.PostAsJsonAsync("/api/console/auth/login", new LoginRequest("viewer-user", "ViewerPass#123"));
            Assert.Equal(HttpStatusCode.OK, login.StatusCode);
            var session = await ReadJsonAsync<SessionResponse>(login);
            Assert.True(session.Authenticated);
            Assert.Equal("viewer-user", session.UserName);
            Assert.Equal("ReadOnly", session.Role);

            Assert.Equal(HttpStatusCode.OK, (await viewer.GetAsync("/api/console/overview")).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await viewer.GetAsync("/api/console/buckets")).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await viewer.PostAsJsonAsync("/api/console/buckets", new CreateBucketRequest("denied-bkt"))).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await viewer.GetAsync("/api/console/audit")).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await viewer.GetAsync("/api/console/audit/verify")).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await viewer.GetAsync("/api/console/settings")).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await viewer.GetAsync("/api/console/access-keys")).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await viewer.GetAsync("/api/console/iam/users")).StatusCode);
        }

        // 2. Auditor user
        using (var auditor = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost"), HandleCookies = true }))
        {
            var login = await auditor.PostAsJsonAsync("/api/console/auth/login", new LoginRequest("audit-user", "AuditorPass#123"));
            Assert.Equal(HttpStatusCode.OK, login.StatusCode);
            var session = await ReadJsonAsync<SessionResponse>(login);
            Assert.Equal("Auditor", session.Role);

            Assert.Equal(HttpStatusCode.OK, (await auditor.GetAsync("/api/console/overview")).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await auditor.GetAsync("/api/console/audit")).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await auditor.GetAsync("/api/console/audit/verify")).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await auditor.PostAsJsonAsync("/api/console/buckets", new CreateBucketRequest("auditor-denied"))).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await auditor.GetAsync("/api/console/settings")).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await auditor.GetAsync("/api/console/iam/users")).StatusCode);
        }

        // 3. Operator user
        using (var op = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost"), HandleCookies = true }))
        {
            var login = await op.PostAsJsonAsync("/api/console/auth/login", new LoginRequest("ops-user", "OperatorPass#123"));
            Assert.Equal(HttpStatusCode.OK, login.StatusCode);
            var session = await ReadJsonAsync<SessionResponse>(login);
            Assert.Equal("Operator", session.Role);

            Assert.Equal(HttpStatusCode.Created, (await op.PostAsJsonAsync("/api/console/buckets", new CreateBucketRequest("ops-bucket"))).StatusCode);
            Assert.Equal(HttpStatusCode.NoContent, (await op.DeleteAsync("/api/console/buckets/ops-bucket")).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await op.GetAsync("/api/console/audit")).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await op.GetAsync("/api/console/settings")).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await op.GetAsync("/api/console/access-keys")).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await op.GetAsync("/api/console/iam/users")).StatusCode);
        }

        // 4. Admin creates an IAM-backed console user with Auditor role, who can log in directly!
        using (var admin = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost"), HandleCookies = true }))
        {
            var login = await admin.PostAsJsonAsync("/api/console/auth/login", new LoginRequest("admin", "meansadmin"));
            Assert.Equal(HttpStatusCode.OK, login.StatusCode);
            var adminSession = await ReadJsonAsync<SessionResponse>(login);
            Assert.Equal("Admin", adminSession.Role);

            var createIamConsoleUser = await admin.PostAsJsonAsync(
                "/api/console/iam/users",
                new CreateIamUserRequest(
                    "iam-auditor",
                    TenantId: null,
                    AttachedPolicies: null,
                    InlinePolicyJson: null,
                    ConsoleRole: ConsoleUserRole.Auditor,
                    ConsolePassword: "IamAuditorPass#2026"));
            Assert.Equal(HttpStatusCode.Created, createIamConsoleUser.StatusCode);
        }

        using (var iamAuditor = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost"), HandleCookies = true }))
        {
            var login = await iamAuditor.PostAsJsonAsync("/api/console/auth/login", new LoginRequest("iam-auditor", "IamAuditorPass#2026"));
            Assert.Equal(HttpStatusCode.OK, login.StatusCode);
            var session = await ReadJsonAsync<SessionResponse>(login);
            Assert.Equal("iam-auditor", session.UserName);
            Assert.Equal("Auditor", session.Role);

            Assert.Equal(HttpStatusCode.OK, (await iamAuditor.GetAsync("/api/console/audit/verify")).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await iamAuditor.GetAsync("/api/console/settings")).StatusCode);
        }
    }

    private static (string AccessKeyId, string SecretAccessKey, string SessionToken) ParseStsCredentials(string xml)
    {
        var doc = XDocument.Parse(xml);
        XNamespace ns = "https://sts.amazonaws.com/doc/2011-06-15/";
        var creds = doc.Descendants(ns + "Credentials").Single();
        return (
            creds.Element(ns + "AccessKeyId")!.Value,
            creds.Element(ns + "SecretAccessKey")!.Value,
            creds.Element(ns + "SessionToken")!.Value);
    }

    private static async Task<HttpResponseMessage> SendSignedAsync(
        HttpClient client,
        HttpRequestMessage request,
        SigV4SigningCredentials credentials,
        string service = "s3")
    {
        SigV4RequestSigner.Sign(request, credentials, service: service);
        return await client.SendAsync(request);
    }

    private static async Task<HttpResponseMessage> SendJsonSignedAsync<T>(
        HttpClient client,
        HttpMethod method,
        string url,
        T payload,
        SigV4SigningCredentials credentials,
        string service = "iam")
    {
        var json = JsonSerializer.Serialize(payload, JsonOptions);
        var request = new HttpRequestMessage(method, url)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };
        SigV4RequestSigner.Sign(request, credentials, service: service);
        return await client.SendAsync(request);
    }

    private static async Task<T> ReadJsonAsync<T>(HttpResponseMessage response)
    {
        var content = await response.Content.ReadAsStringAsync();
        return JsonSerializer.Deserialize<T>(content, JsonOptions)
            ?? throw new InvalidOperationException($"Could not deserialize {typeof(T).Name} from: {content}");
    }

    private sealed class TestFactory : WebApplicationFactory<Program>
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), "means-iam-it-" + Guid.NewGuid().ToString("N"));
        private readonly IReadOnlyDictionary<string, string?> _overrides;

        public TestFactory(IReadOnlyDictionary<string, string?>? overrides = null)
        {
            _overrides = overrides ?? new Dictionary<string, string?>();
        }

        protected override IHost CreateHost(IHostBuilder builder)
        {
            builder.ConfigureAppConfiguration(configuration =>
            {
                var values = new Dictionary<string, string?>
                {
                    ["Means:Storage:ObjectsPath"] = Path.Combine(_root, "objects"),
                    ["Means:Storage:Disks:0"] = Path.Combine(_root, "disk1"),
                    ["Means:Storage:Disks:1"] = Path.Combine(_root, "disk2"),
                    ["Means:Storage:Disks:2"] = Path.Combine(_root, "disk3"),
                    ["Means:Storage:Disks:3"] = Path.Combine(_root, "disk4"),
                    ["Means:Storage:DeploymentId"] = "iam-test-" + Guid.NewGuid().ToString("N"),
                    ["Means:Storage:SetId"] = "set-1",
                    ["Means:Storage:DefaultAccessKey"] = "meansadmin",
                    ["Means:Storage:DefaultSecretKey"] = "meansadminsecret",
                    ["Means:Storage:DiskMinAvailableBytesAfterWrite"] = "4096",
                    ["Means:Storage:DiskMinAvailablePercentAfterWrite"] = "0",
                    ["Means:Storage:PlacementMinFaultDomains"] = "1",
                    ["Means:S3:ServiceHost"] = "api.means.local",
                    ["Means:S3:DomainSuffix"] = "means.local",
                    ["Means:S3:AliasPrefix"] = "/s3",
                    ["Means:Console:FailedAuthenticationDelayMilliseconds"] = "0",
                    ["Means:RateLimits:Enabled"] = "false"
                };
                foreach (var item in _overrides)
                {
                    values[item.Key] = item.Value;
                }

                configuration.AddInMemoryCollection(values);
            });

            return base.CreateHost(builder);
        }

        public override async ValueTask DisposeAsync()
        {
            await base.DisposeAsync();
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
