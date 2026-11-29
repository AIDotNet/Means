using System.Net;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;

namespace Means.ContractTests;

public sealed class SdkSpecTests
{
    [Fact]
    public void MachineContractDeclaresAllRequiredOperations()
    {
        var root = FindRepoRoot();
        var yaml = File.ReadAllText(Path.Combine(root, "SDKs", "spec", "means-sdk-v1.yaml"));

        foreach (var operation in new[]
                 {
                     "listBuckets",
                     "createBucket",
                     "headBucket",
                     "deleteBucket",
                     "getBucketVersioning",
                     "putBucketVersioning",
                     "getBucketLifecycle",
                     "putBucketLifecycle",
                     "deleteBucketLifecycle",
                     "getBucketLocation",
                     "getBucketAcl",
                     "putBucketAcl",
                     "getObjectAcl",
                     "putObjectAcl",
                     "listObjects",
                     "listObjectsV1",
                     "listObjectVersions",
                     "deleteObjects",
                     "putObject",
                     "getObject",
                     "headObject",
                     "deleteObject",
                     "getObjectTagging",
                     "putObjectTagging",
                     "deleteObjectTagging",
                     "copyObject",
                     "getBucketCors",
                     "putBucketCors",
                     "deleteBucketCors",
                     "getBucketNotification",
                     "putBucketNotification",
                     "deleteBucketNotification",
                     "initiateMultipartUpload",
                     "uploadPart",
                     "uploadPartCopy",
                     "completeMultipartUpload",
                     "abortMultipartUpload",
                     "listParts",
                     "listMultipartUploads",
                     "createPresignedGetUrl",
                     "createPresignedPutUrl",
                     "createPresignedUploadPartUrl",
                     "getObjectLockConfiguration",
                     "putObjectLockConfiguration",
                     "getObjectRetention",
                     "putObjectRetention",
                     "getObjectLegalHold",
                     "putObjectLegalHold",
                     "assumeRole",
                     "getSessionToken",
                     "listIamUsers",
                     "createIamUser",
                     "getIamUser",
                     "deleteIamUser",
                     "listIamRoles",
                     "createIamRole",
                     "getIamRole",
                     "deleteIamRole",
                     "listIamPolicies",
                     "getIamPolicy",
                     "putIamPolicy",
                     "deleteIamPolicy",
                     "rotateAccessKey"
                 })
        {
            Assert.Contains(operation + ":", yaml);
        }
    }

    [Fact]
    public void GoldenFixturesExist()
    {
        var root = FindRepoRoot();
        var fixtures = Path.Combine(root, "SDKs", "spec", "fixtures");

        Assert.True(File.Exists(Path.Combine(fixtures, "sigv4-canonical-request.txt")));
        Assert.True(File.Exists(Path.Combine(fixtures, "addressing.json")));
        Assert.True(File.Exists(Path.Combine(fixtures, "list-buckets.xml")));
        Assert.True(File.Exists(Path.Combine(fixtures, "list-objects-v2.xml")));
        Assert.True(File.Exists(Path.Combine(fixtures, "list-object-versions.xml")));
        Assert.True(File.Exists(Path.Combine(fixtures, "bucket-versioning.xml")));
        Assert.True(File.Exists(Path.Combine(fixtures, "bucket-lifecycle.xml")));
        Assert.True(File.Exists(Path.Combine(fixtures, "error-access-denied.xml")));
        Assert.True(File.Exists(Path.Combine(fixtures, "object-lock-configuration.xml")));
        Assert.True(File.Exists(Path.Combine(fixtures, "object-retention.xml")));
        Assert.True(File.Exists(Path.Combine(fixtures, "object-legal-hold.xml")));
        Assert.True(File.Exists(Path.Combine(fixtures, "sts-assume-role.xml")));
        Assert.True(File.Exists(Path.Combine(fixtures, "sts-get-session-token.xml")));
        Assert.True(File.Exists(Path.Combine(fixtures, "bucket-encryption.xml")));
        Assert.True(File.Exists(Path.Combine(fixtures, "bucket-replication.xml")));
    }

    [Fact]
    public void NewGoldenXmlFixturesAreWellFormedWithExpectedRoots()
    {
        var fixtures = Path.Combine(FindRepoRoot(), "SDKs", "spec", "fixtures");

        var expected = new (string FileName, string RootName, string NamespaceUri)[]
        {
            ("object-lock-configuration.xml", "ObjectLockConfiguration", "http://s3.amazonaws.com/doc/2006-03-01/"),
            ("object-retention.xml", "Retention", "http://s3.amazonaws.com/doc/2006-03-01/"),
            ("object-legal-hold.xml", "LegalHold", "http://s3.amazonaws.com/doc/2006-03-01/"),
            ("sts-assume-role.xml", "AssumeRoleResponse", "https://sts.amazonaws.com/doc/2011-06-15/"),
            ("sts-get-session-token.xml", "GetSessionTokenResponse", "https://sts.amazonaws.com/doc/2011-06-15/"),
            ("bucket-encryption.xml", "ServerSideEncryptionConfiguration", "http://s3.amazonaws.com/doc/2006-03-01/"),
            ("bucket-replication.xml", "ReplicationConfiguration", "http://s3.amazonaws.com/doc/2006-03-01/")
        };

        foreach (var (fileName, rootName, ns) in expected)
        {
            var document = XDocument.Parse(File.ReadAllText(Path.Combine(fixtures, fileName)));
            Assert.NotNull(document.Root);
            Assert.Equal(rootName, document.Root!.Name.LocalName);
            Assert.Equal(ns, document.Root.Name.NamespaceName);
        }
    }

    [Fact]
    public void MachineContractDeclaresNamingAndPresignLimits()
    {
        var root = FindRepoRoot();
        var yaml = File.ReadAllText(Path.Combine(root, "SDKs", "spec", "means-sdk-v1.yaml"));

        Assert.Contains("maxExpiresSeconds: 604800", yaml);
        Assert.Contains("maxUtf8Bytes: 1024", yaml);
        Assert.Contains("rejectIpv4AddressShape: true", yaml);
        Assert.Contains("contentRange: \"bytes */{object-length}\"", yaml);
        Assert.Contains("minimumNonFinalPartBytes: 5242880", yaml);
        Assert.Contains("defaultSdkPartBytes: 16777216", yaml);
        Assert.Contains("deleteMarker: true", yaml);
        Assert.Contains("AbortIncompleteMultipartUpload.DaysAfterInitiation", yaml);
        Assert.Contains("accessKeyPolicy:", yaml);
        Assert.Contains("evaluationOrder:", yaml);
        Assert.Contains("optional: true", yaml);
        Assert.Contains("sessionTokenHeader: x-amz-security-token", yaml);
        Assert.Contains("sessionTokenQueryParam: X-Amz-Security-Token", yaml);
        Assert.Contains("objectLock:", yaml);
        Assert.Contains("sts:", yaml);
        Assert.Contains("iam:", yaml);
    }

    [Fact]
    public async Task CSharpSdkSignsSessionTokenInHeadersAndPresignedUrls()
    {
        HttpRequestMessage? captured = null;
        using var handler = new StubHttpMessageHandler(request =>
        {
            captured = request;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(ReadFixture("list-buckets.xml"), Encoding.UTF8, "application/xml")
            };
        });
        using var httpClient = new HttpClient(handler);
        var credentials = new MeansCredentials("ASIAEXAMPLE123", "secret-key", "FwoGZXIvYXdzTOKEN==");
        using var client = new MeansClient(httpClient, new MeansClientOptions(new Uri("https://api.means.local"), credentials));

        var buckets = await client.ListBucketsAsync();
        Assert.Single(buckets);
        Assert.NotNull(captured);
        Assert.Equal("FwoGZXIvYXdzTOKEN==", captured!.Headers.GetValues("x-amz-security-token").Single());
        var auth = captured.Headers.GetValues("Authorization").Single();
        Assert.Contains("x-amz-security-token", auth);

        var presigned = client.CreatePresignedGetUrl("photos", "cat.jpg", TimeSpan.FromMinutes(15));
        Assert.Contains("X-Amz-Security-Token=FwoGZXIvYXdzTOKEN%3D%3D", presigned.Url.Query);
        Assert.Contains("X-Amz-Signature=", presigned.Url.Query);
    }

    [Fact]
    public async Task CSharpSdkParsesAndSerializesStsOperations()
    {
        var requests = new List<(HttpMethod Method, Uri Uri, string? ContentType, string Body)>();
        using var handler = new StubHttpMessageHandler(async request =>
        {
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync();
            requests.Add((request.Method, request.RequestUri!, request.Content?.Headers.ContentType?.MediaType, body));

            var fixture = body.Contains("Action=AssumeRole", StringComparison.Ordinal)
                ? "sts-assume-role.xml"
                : "sts-get-session-token.xml";
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(ReadFixture(fixture), Encoding.UTF8, "application/xml")
            };
        });
        using var httpClient = new HttpClient(handler);
        using var client = new MeansClient(
            httpClient,
            new MeansClientOptions(new Uri("https://api.means.local"), new MeansCredentials("AKIAKEY", "SECRET")));

        var assumed = await client.AssumeRoleAsync(
            "arn:aws:iam::means:role/readonly-role",
            "analytics-session",
            durationSeconds: 3600,
            policy: "{\"Version\":\"2012-10-17\",\"Statement\":[]}");

        Assert.Equal("ASIAEXAMPLE123456789", assumed.Credentials.AccessKeyId);
        Assert.Equal("wJalrXUtnFEMI/K7MDENG/bPxRfiCYEXAMPLEKEY", assumed.Credentials.SecretAccessKey);
        Assert.Equal("FwoGZXIvYXdzEBYaDEXAMPLETOKEN==", assumed.Credentials.SessionToken);
        Assert.Equal(DateTimeOffset.Parse("2026-05-08T01:00:00Z"), assumed.Credentials.Expiration);
        Assert.Equal("AROAEXAMPLE123456:analytics-session", assumed.AssumedRoleUser.AssumedRoleId);
        Assert.Equal("arn:aws:sts::means:assumed-role/readonly-role/analytics-session", assumed.AssumedRoleUser.Arn);
        Assert.Equal("00000000-0000-0000-0000-000000000001", assumed.RequestId);

        var session = await client.GetSessionTokenAsync(durationSeconds: 1800);
        Assert.Equal("ASIAEXAMPLE987654321", session.Credentials.AccessKeyId);
        Assert.Equal("FwoGZXIvYXdzEBYaDEXAMPLESESSIONTOKEN==", session.Credentials.SessionToken);
        Assert.Equal("00000000-0000-0000-0000-000000000002", session.RequestId);
        Assert.Equal("FwoGZXIvYXdzEBYaDEXAMPLESESSIONTOKEN==", session.Credentials.ToMeansCredentials().SessionToken);

        Assert.Equal(2, requests.Count);
        Assert.Equal(HttpMethod.Post, requests[0].Method);
        Assert.Equal("/sts", requests[0].Uri.AbsolutePath);
        Assert.Equal("application/x-www-form-urlencoded", requests[0].ContentType);
        Assert.Contains("Action=AssumeRole", requests[0].Body);
        Assert.Contains("Version=2011-06-15", requests[0].Body);
        Assert.Contains("DurationSeconds=3600", requests[0].Body);
        Assert.Contains("Action=GetSessionToken", requests[1].Body);
        Assert.Contains("DurationSeconds=1800", requests[1].Body);
    }

    [Fact]
    public async Task CSharpSdkParsesAndSerializesObjectLockOperations()
    {
        var requests = new List<(HttpMethod Method, Uri Uri, Dictionary<string, string> Headers, string Body)>();
        using var handler = new StubHttpMessageHandler(async request =>
        {
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync();
            var headers = request.Headers.ToDictionary(
                h => h.Key,
                h => string.Join(",", h.Value),
                StringComparer.OrdinalIgnoreCase);
            requests.Add((request.Method, request.RequestUri!, headers, body));

            if (request.Method == HttpMethod.Get && request.RequestUri!.Query.Contains("object-lock", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(ReadFixture("object-lock-configuration.xml"), Encoding.UTF8, "application/xml")
                };
            }

            if (request.Method == HttpMethod.Get && request.RequestUri!.Query.Contains("retention", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(ReadFixture("object-retention.xml"), Encoding.UTF8, "application/xml")
                };
            }

            if (request.Method == HttpMethod.Get && request.RequestUri!.Query.Contains("legal-hold", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(ReadFixture("object-legal-hold.xml"), Encoding.UTF8, "application/xml")
                };
            }

            return new HttpResponseMessage(HttpStatusCode.OK);
        });
        using var httpClient = new HttpClient(handler);
        using var client = new MeansClient(
            httpClient,
            new MeansClientOptions(new Uri("https://api.means.local"), new MeansCredentials("AKIAKEY", "SECRET")));

        await client.CreateBucketAsync("worm-bucket", objectLockEnabledForBucket: true);
        Assert.Equal("true", requests[^1].Headers["x-amz-bucket-object-lock-enabled"]);

        var lockConfig = await client.GetObjectLockConfigurationAsync("worm-bucket");
        Assert.Equal("Enabled", lockConfig.Configuration.ObjectLockEnabled);
        Assert.Equal("GOVERNANCE", lockConfig.Configuration.Rule?.DefaultRetention?.Mode);
        Assert.Equal(30, lockConfig.Configuration.Rule?.DefaultRetention?.Days);

        await client.PutObjectLockConfigurationAsync("worm-bucket", lockConfig.Configuration);
        var putLockDoc = XDocument.Parse(requests[^1].Body);
        Assert.Equal("ObjectLockConfiguration", putLockDoc.Root!.Name.LocalName);
        Assert.Equal("http://s3.amazonaws.com/doc/2006-03-01/", putLockDoc.Root.Name.NamespaceName);
        Assert.Contains("object-lock=", requests[^1].Uri.Query);

        var retainUntil = DateTimeOffset.Parse("2026-06-07T00:00:00Z");
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes("immutable-body"));
        await client.PutObjectAsync(new PutObjectOptions
        {
            BucketName = "worm-bucket",
            Key = "docs/audit.log",
            Content = stream,
            ContentType = "text/plain",
            ObjectLockMode = "GOVERNANCE",
            ObjectLockRetainUntilDate = retainUntil,
            ObjectLockLegalHoldStatus = "ON"
        });
        Assert.Equal("GOVERNANCE", requests[^1].Headers["x-amz-object-lock-mode"]);
        Assert.Equal("2026-06-07T00:00:00.000Z", requests[^1].Headers["x-amz-object-lock-retain-until-date"]);
        Assert.Equal("ON", requests[^1].Headers["x-amz-object-lock-legal-hold"]);

        var retention = await client.GetObjectRetentionAsync("worm-bucket", "docs/audit.log", versionId: "v1");
        Assert.Equal("GOVERNANCE", retention.Mode);
        Assert.Equal(retainUntil, retention.RetainUntilDate);
        Assert.Contains("retention=", requests[^1].Uri.Query);
        Assert.Contains("versionId=v1", requests[^1].Uri.Query);

        await client.PutObjectRetentionAsync(
            "worm-bucket",
            "docs/audit.log",
            new ObjectRetention { Mode = "COMPLIANCE", RetainUntilDate = retainUntil },
            versionId: "v1",
            bypassGovernanceRetention: true);
        Assert.Equal("true", requests[^1].Headers["x-amz-bypass-governance-retention"]);
        var putRetentionDoc = XDocument.Parse(requests[^1].Body);
        Assert.Equal("Retention", putRetentionDoc.Root!.Name.LocalName);

        var legalHold = await client.GetObjectLegalHoldAsync("worm-bucket", "docs/audit.log", versionId: "v1");
        Assert.Equal("ON", legalHold.Status);

        await client.PutObjectLegalHoldAsync("worm-bucket", "docs/audit.log", "OFF", versionId: "v1");
        var putLegalHoldDoc = XDocument.Parse(requests[^1].Body);
        Assert.Equal("LegalHold", putLegalHoldDoc.Root!.Name.LocalName);
        Assert.Equal("OFF", putLegalHoldDoc.Root.Elements().Single().Value);

        await client.DeleteObjectAsync("worm-bucket", "docs/audit.log", versionId: "v1", bypassGovernanceRetention: true);
        Assert.Equal("true", requests[^1].Headers["x-amz-bypass-governance-retention"]);
        Assert.Contains("versionId=v1", requests[^1].Uri.Query);
    }

    [Fact]
    public async Task CSharpSdkCallsIamManagementEndpointsWithSigV4Json()
    {
        var requests = new List<(HttpMethod Method, string Path, string? Auth, string Body)>();
        using var handler = new StubHttpMessageHandler(async request =>
        {
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync();
            var auth = request.Headers.TryGetValues("Authorization", out var values) ? values.FirstOrDefault() : null;
            var path = request.RequestUri!.AbsolutePath;
            requests.Add((request.Method, path, auth, body));

            var responseJson = (request.Method.Method, path) switch
            {
                ("GET", "/api/iam/users") => """{"users":[{"userName":"alice","tenantId":"t1","enabled":true,"policies":["readonly"]}]}""",
                ("POST", "/api/iam/users") => """{"userName":"alice","tenantId":"t1","enabled":true,"policies":["readonly"]}""",
                ("GET", "/api/iam/users/alice") => """{"userName":"alice","tenantId":"t1","enabled":true,"policies":["readonly"]}""",
                ("GET", "/api/iam/roles") => """[{"roleName":"reader","assumeRolePolicyDocument":"{}","policies":["readonly"]}]""",
                ("POST", "/api/iam/roles") => """{"roleName":"reader","assumeRolePolicyDocument":"{}","policies":["readonly"]}""",
                ("GET", "/api/iam/roles/reader") => """{"roleName":"reader","assumeRolePolicyDocument":"{}","policies":["readonly"]}""",
                ("GET", "/api/iam/policies") => """{"policies":[{"policyName":"readonly","document":"{\"Version\":\"2012-10-17\"}"}]}""",
                ("GET", "/api/iam/policies/readonly") => """{"policyName":"readonly","document":"{\"Version\":\"2012-10-17\"}"}""",
                ("PUT", "/api/iam/policies/readonly") => """{"policyName":"readonly","document":"{\"Version\":\"2012-10-17\"}"}""",
                ("POST", "/api/iam/access-keys/AKIAOLD/rotate") => """{"accessKey":"AKIANEW","secretKey":"SECRETNEW","previousAccessKey":"AKIAOLD","gracePeriodExpiresAt":"2026-05-09T00:00:00Z"}""",
                _ => ""
            };

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(responseJson, Encoding.UTF8, "application/json")
            };
        });
        using var httpClient = new HttpClient(handler);
        using var client = new MeansClient(
            httpClient,
            new MeansClientOptions(new Uri("https://api.means.local"), new MeansCredentials("AKIAADMIN", "SECRET")));

        var createdUser = await client.CreateIamUserAsync(new CreateIamUserOptions { UserName = "alice", TenantId = "t1", Policies = new[] { "readonly" } });
        Assert.Equal("alice", createdUser.User.UserName);
        Assert.Single((await client.ListIamUsersAsync()).Users);
        Assert.Equal("alice", (await client.GetIamUserAsync("alice")).User.UserName);
        await client.DeleteIamUserAsync("alice");

        var createdRole = await client.CreateIamRoleAsync(new CreateIamRoleOptions { RoleName = "reader", AssumeRolePolicyDocument = "{}" });
        Assert.Equal("reader", createdRole.Role.RoleName);
        Assert.Single((await client.ListIamRolesAsync()).Roles);
        Assert.Equal("reader", (await client.GetIamRoleAsync("reader")).Role.RoleName);
        await client.DeleteIamRoleAsync("reader");

        var savedPolicy = await client.PutIamPolicyAsync("readonly", "{\"Version\":\"2012-10-17\"}");
        Assert.Equal("readonly", savedPolicy.Policy.PolicyName);
        Assert.Single((await client.ListIamPoliciesAsync()).Policies);
        Assert.Equal("readonly", (await client.GetIamPolicyAsync("readonly")).Policy.PolicyName);
        await client.DeleteIamPolicyAsync("readonly");

        var rotated = await client.RotateAccessKeyAsync("AKIAOLD", new RotateAccessKeyOptions { GracePeriodSeconds = 3600 });
        Assert.Equal("AKIANEW", rotated.AccessKey);
        Assert.Equal("SECRETNEW", rotated.SecretKey);
        Assert.Equal("AKIAOLD", rotated.PreviousAccessKey);
        using var rotatePayload = JsonDocument.Parse(requests[^1].Body);
        Assert.Equal(3600, rotatePayload.RootElement.GetProperty("gracePeriodSeconds").GetInt32());

        Assert.All(requests, item => Assert.StartsWith("AWS4-HMAC-SHA256 ", item.Auth));
    }

    private static string ReadFixture(string name)
    {
        return File.ReadAllText(Path.Combine(FindRepoRoot(), "SDKs", "spec", "fixtures", name));
    }

    private static string FindRepoRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "Means.slnx")))
            {
                return directory.FullName;
            }

            directory = directory.Parent;
        }

        throw new InvalidOperationException("Could not locate repository root.");
    }

    private sealed class StubHttpMessageHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, Task<HttpResponseMessage>> _handler;

        public StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> handler)
            : this(request => Task.FromResult(handler(request)))
        {
        }

        public StubHttpMessageHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> handler)
        {
            _handler = handler;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            return _handler(request);
        }
    }
}
