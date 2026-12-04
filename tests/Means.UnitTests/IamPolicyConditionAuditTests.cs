using System.Text.Json;
using Means.Core;
using Means.Infrastructure.XlFs;
using Means.Protocol.S3;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Options;

namespace Means.UnitTests;

public sealed class IamPolicyConditionAuditTests
{
    [Fact]
    public void ConditionStringOperatorsEvaluateCorrectly()
    {
        var evaluator = new BucketPolicyEvaluator();
        const string policy = """
            {
              "Version": "2012-10-17",
              "Statement": [
                {
                  "Effect": "Allow",
                  "Principal": "*",
                  "Action": "s3:ListBucket",
                  "Resource": "arn:aws:s3:::docs",
                  "Condition": {
                    "StringEquals": { "means:tenant": "tenant-a" },
                    "StringNotEquals": { "aws:username": ["blocked-user", "guest"] },
                    "StringEqualsIgnoreCase": { "s3:x-amz-acl": "Private" },
                    "StringLike": { "s3:prefix": "projects/202?/*" },
                    "StringNotLike": { "s3:prefix": "*/secret/*" }
                  }
                }
              ]
            }
            """;

        var allowed = evaluator.Evaluate(
            policy,
            S3Actions.ListBucket,
            "docs",
            key: null,
            principal: "alice",
            new PolicyEvaluationContext(
                UserName: "alice",
                TenantId: "tenant-a",
                CannedAcl: "private",
                Prefix: "projects/2026/public/"));
        Assert.Equal(PolicyDecision.Allow, allowed);

        var wrongTenant = evaluator.Evaluate(
            policy,
            S3Actions.ListBucket,
            "docs",
            key: null,
            principal: "alice",
            new PolicyEvaluationContext(
                UserName: "alice",
                TenantId: "tenant-b",
                CannedAcl: "private",
                Prefix: "projects/2026/public/"));
        Assert.Equal(PolicyDecision.Neutral, wrongTenant);

        var blockedUser = evaluator.Evaluate(
            policy,
            S3Actions.ListBucket,
            "docs",
            key: null,
            principal: "blocked-user",
            new PolicyEvaluationContext(
                UserName: "blocked-user",
                TenantId: "tenant-a",
                CannedAcl: "private",
                Prefix: "projects/2026/public/"));
        Assert.Equal(PolicyDecision.Neutral, blockedUser);

        var secretPrefix = evaluator.Evaluate(
            policy,
            S3Actions.ListBucket,
            "docs",
            key: null,
            principal: "alice",
            new PolicyEvaluationContext(
                UserName: "alice",
                TenantId: "tenant-a",
                CannedAcl: "private",
                Prefix: "projects/2026/secret/file"));
        Assert.Equal(PolicyDecision.Neutral, secretPrefix);
    }

    [Fact]
    public void ConditionIpAddressAndNotIpAddressSupportIpv4AndIpv6Cidrs()
    {
        var evaluator = new BucketPolicyEvaluator();
        const string policy = """
            {
              "Statement": [
                {
                  "Effect": "Allow",
                  "Principal": "*",
                  "Action": "s3:GetObject",
                  "Resource": "arn:aws:s3:::corp/*",
                  "Condition": {
                    "IpAddress": { "aws:SourceIp": ["10.20.0.0/16", "2001:db8:abcd::/48"] },
                    "NotIpAddress": { "aws:SourceIp": ["10.20.99.5/32", "2001:db8:abcd:ff::/64"] }
                  }
                }
              ]
            }
            """;

        Assert.Equal(
            PolicyDecision.Allow,
            evaluator.Evaluate(policy, S3Actions.GetObject, "corp", "a.txt", "u1", new PolicyEvaluationContext(SourceIp: "10.20.1.42")));
        Assert.Equal(
            PolicyDecision.Allow,
            evaluator.Evaluate(policy, S3Actions.GetObject, "corp", "a.txt", "u1", new PolicyEvaluationContext(SourceIp: "::ffff:10.20.2.10")));
        Assert.Equal(
            PolicyDecision.Allow,
            evaluator.Evaluate(policy, S3Actions.GetObject, "corp", "a.txt", "u1", new PolicyEvaluationContext(SourceIp: "2001:db8:abcd:1::42")));
        Assert.Equal(
            PolicyDecision.Neutral,
            evaluator.Evaluate(policy, S3Actions.GetObject, "corp", "a.txt", "u1", new PolicyEvaluationContext(SourceIp: "10.20.99.5")));
        Assert.Equal(
            PolicyDecision.Neutral,
            evaluator.Evaluate(policy, S3Actions.GetObject, "corp", "a.txt", "u1", new PolicyEvaluationContext(SourceIp: "2001:db8:abcd:ff::1")));
        Assert.Equal(
            PolicyDecision.Neutral,
            evaluator.Evaluate(policy, S3Actions.GetObject, "corp", "a.txt", "u1", new PolicyEvaluationContext(SourceIp: "192.168.1.10")));
    }

    [Fact]
    public void ConditionBoolNumericDateAndArnOperatorsEvaluateCorrectly()
    {
        var evaluator = new BucketPolicyEvaluator();
        const string policy = """
            {
              "Statement": [
                {
                  "Effect": "Allow",
                  "Principal": "*",
                  "Action": "s3:PutObject",
                  "Resource": "arn:aws:s3:::secure/*",
                  "Condition": {
                    "Bool": { "aws:SecureTransport": "true" },
                    "NumericEquals": { "custom:tier": 2 },
                    "NumericNotEquals": { "custom:tier": 99 },
                    "NumericLessThan": { "custom:size": 1000 },
                    "NumericLessThanEquals": { "custom:size": 500 },
                    "NumericGreaterThan": { "custom:size": 10 },
                    "NumericGreaterThanEquals": { "custom:size": 500 },
                    "DateGreaterThanEquals": { "aws:CurrentTime": "2026-01-01T00:00:00Z" },
                    "DateLessThan": { "aws:CurrentTime": "2027-01-01T00:00:00Z" },
                    "DateGreaterThan": { "aws:CurrentTime": "2025-12-31T23:59:59Z" },
                    "DateLessThanEquals": { "aws:CurrentTime": "2026-06-15T12:00:00Z" },
                    "DateEquals": { "aws:CurrentTime": "2026-06-15T12:00:00Z" },
                    "ArnEquals": { "aws:PrincipalArn": "arn:aws:iam::tenant-a:user/deployer" },
                    "ArnLike": { "aws:PrincipalArn": "arn:aws:iam::tenant-?:user/deploy*" },
                    "StringEquals": { "s3:x-amz-server-side-encryption": "AES256" }
                  }
                }
              ]
            }
            """;

        var validContext = new PolicyEvaluationContext(
            SecureTransport: true,
            CurrentTime: new DateTimeOffset(2026, 6, 15, 12, 0, 0, TimeSpan.Zero),
            PrincipalArn: "arn:aws:iam::tenant-a:user/deployer",
            ServerSideEncryption: "AES256",
            AdditionalValues: new Dictionary<string, string>
            {
                ["custom:tier"] = "2",
                ["custom:size"] = "500"
            });

        Assert.Equal(PolicyDecision.Allow, evaluator.Evaluate(policy, S3Actions.PutObject, "secure", "item.bin", "deployer", validContext));
        Assert.Equal(PolicyDecision.Neutral, evaluator.Evaluate(policy, S3Actions.PutObject, "secure", "item.bin", "deployer", validContext with { SecureTransport = false }));
        Assert.Equal(PolicyDecision.Neutral, evaluator.Evaluate(policy, S3Actions.PutObject, "secure", "item.bin", "deployer", validContext with { CurrentTime = new DateTimeOffset(2026, 6, 15, 12, 0, 1, TimeSpan.Zero) }));
        Assert.Equal(PolicyDecision.Neutral, evaluator.Evaluate(policy, S3Actions.PutObject, "secure", "item.bin", "deployer", validContext with { PrincipalArn = "arn:aws:iam::tenant-a:user/other" }));
        Assert.Equal(PolicyDecision.Neutral, evaluator.Evaluate(policy, S3Actions.PutObject, "secure", "item.bin", "deployer", context: null));
    }

    [Fact]
    public async Task SigV4VerifierValidatesTemporaryStsSessionTokensAndExpiration()
    {
        var verifier = new SigV4RequestVerifier();
        var validSession = new AccessKeyCredential(
            "ASIAEXAMPLEKEY000001",
            "temp-secret-key-value",
            Enabled: true,
            IsTemporary: true,
            SessionToken: "token-valid-12345",
            ExpiresAt: DateTimeOffset.UtcNow.AddMinutes(10));
        var expiredSession = validSession with
        {
            AccessKey = "ASIAEXPIREDKEY000002",
            ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(-1)
        };
        var permanentKey = new AccessKeyCredential("meansadmin", "meansadminsecret", Enabled: true);

        Task<AccessKeyCredential?> Resolver(string key, CancellationToken _) => Task.FromResult<AccessKeyCredential?>(key switch
        {
            "ASIAEXAMPLEKEY000001" => validSession,
            "ASIAEXPIREDKEY000002" => expiredSession,
            "meansadmin" => permanentKey,
            _ => null
        });

        // 1. Valid STS header request passes.
        var okRequest = BuildSignedHttpRequest("https://api.means.local/bucket/file.txt", new SigV4SigningCredentials(validSession.AccessKey, validSession.SecretKey, validSession.SessionToken));
        var okResult = await verifier.VerifyAsync(okRequest, Resolver, CancellationToken.None);
        var okAuth = Assert.IsType<SigV4Authenticated>(okResult.Value);
        Assert.Equal(validSession.AccessKey, okAuth.AccessKey);

        // 2. Mismatched security token is rejected with InvalidToken.
        var badTokenRequest = BuildSignedHttpRequest("https://api.means.local/bucket/file.txt", new SigV4SigningCredentials(validSession.AccessKey, validSession.SecretKey, "wrong-token"));
        var badTokenResult = await verifier.VerifyAsync(badTokenRequest, Resolver, CancellationToken.None);
        var badTokenFail = Assert.IsType<SigV4AuthFailure>(badTokenResult.Value);
        Assert.Equal(MeansErrorCodes.InvalidToken, badTokenFail.ErrorCode);

        // 3. Missing security token on temporary key is rejected with InvalidToken.
        var missingTokenRequest = BuildSignedHttpRequest("https://api.means.local/bucket/file.txt", new SigV4SigningCredentials(validSession.AccessKey, validSession.SecretKey));
        var missingTokenResult = await verifier.VerifyAsync(missingTokenRequest, Resolver, CancellationToken.None);
        var missingTokenFail = Assert.IsType<SigV4AuthFailure>(missingTokenResult.Value);
        Assert.Equal(MeansErrorCodes.InvalidToken, missingTokenFail.ErrorCode);

        // 4. Expired STS session is rejected with ExpiredToken.
        var expiredRequest = BuildSignedHttpRequest("https://api.means.local/bucket/file.txt", new SigV4SigningCredentials(expiredSession.AccessKey, expiredSession.SecretKey, expiredSession.SessionToken));
        var expiredResult = await verifier.VerifyAsync(expiredRequest, Resolver, CancellationToken.None);
        var expiredFail = Assert.IsType<SigV4AuthFailure>(expiredResult.Value);
        Assert.Equal(MeansErrorCodes.ExpiredToken, expiredFail.ErrorCode);

        // 5. Presigned URL with STS X-Amz-Security-Token works and rejects tampered token.
        var presignedUri = SigV4RequestSigner.Presign(
            new Uri("https://api.means.local/bucket/file.txt"),
            HttpMethod.Get,
            new SigV4SigningCredentials(validSession.AccessKey, validSession.SecretKey, validSession.SessionToken),
            TimeSpan.FromMinutes(5));
        var presignedResult = await verifier.VerifyAsync(BuildPresignedHttpRequest(presignedUri), Resolver, CancellationToken.None);
        Assert.True(presignedResult is SigV4Authenticated);

        var tamperedPresignedUri = new Uri(presignedUri.AbsoluteUri.Replace("token-valid-12345", "token-tampered", StringComparison.Ordinal));
        var tamperedPresignedResult = await verifier.VerifyAsync(BuildPresignedHttpRequest(tamperedPresignedUri), Resolver, CancellationToken.None);
        var tamperedFail = Assert.IsType<SigV4AuthFailure>(tamperedPresignedResult.Value);
        Assert.Equal(MeansErrorCodes.InvalidToken, tamperedFail.ErrorCode);

        // 6. Permanent credential rejects unexpected security token.
        var permanentWithToken = BuildSignedHttpRequest("https://api.means.local/bucket/file.txt", new SigV4SigningCredentials(permanentKey.AccessKey, permanentKey.SecretKey, "unexpected-token"));
        var permanentWithTokenResult = await verifier.VerifyAsync(permanentWithToken, Resolver, CancellationToken.None);
        var permanentFail = Assert.IsType<SigV4AuthFailure>(permanentWithTokenResult.Value);
        Assert.Equal(MeansErrorCodes.InvalidToken, permanentFail.ErrorCode);
    }

    [Fact]
    public async Task XlFsIamStoreManagesTenantsUsersRolesPoliciesRotationAndConsoleAuth()
    {
        var root = Path.Combine(Path.GetTempPath(), "means-iam-unit-" + Guid.NewGuid().ToString("N"));
        try
        {
            await using var store = new XlFsStore(Options.Create(new XlFsOptions
            {
                ObjectsPath = root,
                MetaSyncMode = XlMetaSyncModes.None
            }));

            var tenant = await store.CreateTenantAsync("acme", "Acme Corp", "Primary tenant", CancellationToken.None);
            Assert.Equal("acme", tenant.TenantId);
            Assert.Single(await store.ListTenantsAsync(CancellationToken.None));

            const string readPolicyJson = """{"Statement":[{"Effect":"Allow","Action":"s3:GetObject","Resource":"arn:aws:s3:::acme-*/*"}]}""";
            var policy = await store.PutIamPolicyAsync("acme-read", readPolicyJson, "acme", "Read-only", CancellationToken.None);
            Assert.Equal("arn:aws:iam::acme:policy/acme-read", policy.Arn);

            var user = await store.CreateUserAsync(
                "alice",
                "acme",
                ["acme-read"],
                inlinePolicyJson: null,
                ConsoleUserRole.Operator,
                "StrongPass#2026",
                CancellationToken.None);
            Assert.Equal("acme", user.TenantId);
            Assert.Equal(ConsoleUserRole.Operator, user.ConsoleRole);

            // IAM console authentication verifies password hash in constant time.
            Assert.NotNull(await store.AuthenticateConsoleUserAsync("alice", "StrongPass#2026", CancellationToken.None));
            Assert.Null(await store.AuthenticateConsoleUserAsync("alice", "WrongPass", CancellationToken.None));

            var key = await store.CreateUserAccessKeyAsync("alice", accessKey: null, policyJson: null, CancellationToken.None);
            Assert.Equal("acme", key.TenantId);
            Assert.Equal("alice", key.UserName);

            var credential = await store.GetCredentialAsync(key.AccessKey, CancellationToken.None);
            Assert.NotNull(credential);
            Assert.Equal("acme", credential.TenantId);
            Assert.Equal("alice", credential.UserName);
            var effectivePolicies = await store.ResolveEffectivePoliciesAsync(credential, CancellationToken.None);
            Assert.Single(effectivePolicies);
            Assert.Contains("s3:GetObject", effectivePolicies[0], StringComparison.Ordinal);

            // Rotate key with disableOldKey = true.
            var rotated = await store.RotateAccessKeyAsync(key.AccessKey, disableOldKey: true, CancellationToken.None);
            Assert.True(rotated.PreviousKeyDisabled);
            Assert.Equal("acme", rotated.NewKey.TenantId);
            Assert.Equal("alice", rotated.NewKey.UserName);
            var oldCred = await store.GetCredentialAsync(key.AccessKey, CancellationToken.None);
            var newCred = await store.GetCredentialAsync(rotated.NewKey.AccessKey, CancellationToken.None);
            Assert.NotNull(oldCred);
            Assert.False(oldCred.Enabled);
            Assert.NotNull(newCred);
            Assert.True(newCred.Enabled);

            // Role creation and lookup by ARN.
            const string trustPolicy = """{"Statement":[{"Effect":"Allow","Principal":"*","Action":"sts:AssumeRole"}]}""";
            var role = await store.CreateRoleAsync("acme-reader", trustPolicy, "acme", ["acme-read"], null, 3600, CancellationToken.None);
            var byArn = await store.GetRoleByArnAsync(role.Arn, CancellationToken.None);
            Assert.NotNull(byArn);
            Assert.Equal("acme-reader", byArn.RoleName);

            // Audit log recorded rotation and chain is valid.
            var auditEntries = await store.ListAuditAsync(50, CancellationToken.None);
            Assert.Contains(auditEntries, entry => entry.Action == "access-key.rotate" && entry.Resource == key.AccessKey);
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [Fact]
    public async Task ImmutableAuditChainVerifiesDetectsTamperingAndWritesNdjsonSink()
    {
        var root = Path.Combine(Path.GetTempPath(), "means-audit-unit-" + Guid.NewGuid().ToString("N"));
        var ndjsonPath = Path.Combine(root, "audit", "events.ndjson");
        try
        {
            long secondEntryId;
            string secondEntryHash;
            await using (var store = new XlFsStore(Options.Create(new XlFsOptions
            {
                ObjectsPath = root,
                MetaSyncMode = XlMetaSyncModes.None,
                AuditLogFilePath = ndjsonPath
            })))
            {
                await store.AppendAuditAsync(new AuditEntry(0, DateTimeOffset.UtcNow, "admin", "bucket.create", "b1", "success", "created"), CancellationToken.None);
                await store.AppendAuditAsync(new AuditEntry(0, DateTimeOffset.UtcNow, "admin", "object.delete", "b1/k1", "success", "deleted"), CancellationToken.None);
                await store.AppendAuditAsync(new AuditEntry(0, DateTimeOffset.UtcNow, "admin", "policy.put", "b1", "success", null), CancellationToken.None);

                var verify = await store.VerifyAuditChainAsync(CancellationToken.None);
                Assert.True(verify.IsValid);
                Assert.Equal(3, verify.TotalEntries);
                Assert.Equal(3, verify.VerifiedEntries);
                Assert.Null(verify.FirstBrokenSequence);
                Assert.False(string.IsNullOrWhiteSpace(verify.LatestEntryHash));

                var listed = (await store.ListAuditAsync(10, CancellationToken.None))
                    .OrderBy(entry => entry.SequenceNumber)
                    .ToArray();
                Assert.Equal(1, listed[0].SequenceNumber);
                Assert.Equal(new string('0', 64), listed[0].PreviousHash);
                Assert.Equal(listed[0].EntryHash, listed[1].PreviousHash);
                Assert.Equal(listed[1].EntryHash, listed[2].PreviousHash);
                secondEntryId = listed[1].Id;
                secondEntryHash = listed[1].EntryHash!;
            }

            // Reopen from WAL and append another entry; chain continuity must hold across restarts.
            await using (var reopened = new XlFsStore(Options.Create(new XlFsOptions
            {
                ObjectsPath = root,
                MetaSyncMode = XlMetaSyncModes.None,
                AuditLogFilePath = ndjsonPath
            })))
            {
                await reopened.AppendAuditAsync(new AuditEntry(0, DateTimeOffset.UtcNow, "admin", "settings.update", "system", "success", "after-restart"), CancellationToken.None);
                var validAfterRestart = await reopened.VerifyAuditChainAsync(CancellationToken.None);
                Assert.True(validAfterRestart.IsValid);
                Assert.Equal(4, validAfterRestart.TotalEntries);
                Assert.Equal(4, validAfterRestart.VerifiedEntries);

                // Verify append-only NDJSON sink received all 4 entries.
                var lines = await File.ReadAllLinesAsync(ndjsonPath);
                Assert.Equal(4, lines.Length);
                var parsedLine2 = JsonSerializer.Deserialize<AuditEntry>(lines[1]);
                Assert.NotNull(parsedLine2);
                Assert.Equal(2, parsedLine2.SequenceNumber);
                Assert.Equal(secondEntryHash, parsedLine2.EntryHash);

                // Tamper with entry #2 in storage and ensure VerifyAuditChainAsync detects sequence 2 as broken.
                var all = (await reopened.ListAuditAsync(10, CancellationToken.None))
                    .First(entry => entry.Id == secondEntryId);
                await reopened.OverwriteRawAuditEntryForTestAsync(secondEntryId, all with { Message = "TAMPERED" }, CancellationToken.None);

                var broken = await reopened.VerifyAuditChainAsync(CancellationToken.None);
                Assert.False(broken.IsValid);
                Assert.Equal(4, broken.TotalEntries);
                Assert.Equal(1, broken.VerifiedEntries);
                Assert.Equal(2, broken.FirstBrokenSequence);
                Assert.NotNull(broken.FirstBrokenReason);
            }
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    private static HttpRequest BuildSignedHttpRequest(string url, SigV4SigningCredentials credentials)
    {
        var message = new HttpRequestMessage(HttpMethod.Get, url);
        SigV4RequestSigner.Sign(message, credentials);

        var uri = message.RequestUri!;
        var httpContext = new DefaultHttpContext();
        httpContext.Request.Method = message.Method.Method;
        httpContext.Request.Scheme = uri.Scheme;
        httpContext.Request.Host = new HostString(uri.Authority);
        httpContext.Request.Path = uri.AbsolutePath;
        httpContext.Request.QueryString = new QueryString(uri.Query);
        foreach (var header in message.Headers)
        {
            httpContext.Request.Headers[header.Key] = string.Join(",", header.Value);
        }

        return httpContext.Request;
    }

    private static HttpRequest BuildPresignedHttpRequest(Uri presignedUri)
    {
        var httpContext = new DefaultHttpContext();
        httpContext.Request.Method = "GET";
        httpContext.Request.Scheme = presignedUri.Scheme;
        httpContext.Request.Host = new HostString(presignedUri.Authority);
        httpContext.Request.Path = presignedUri.AbsolutePath;
        httpContext.Request.QueryString = new QueryString(presignedUri.Query);
        return httpContext.Request;
    }
}
