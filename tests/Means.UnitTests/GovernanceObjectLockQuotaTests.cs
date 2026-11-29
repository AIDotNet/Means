using System.Text;
using Means.Core;
using Means.Infrastructure.XlFs;
using Means.Protocol.S3;
using Microsoft.Extensions.Options;

namespace Means.UnitTests;

public sealed class GovernanceObjectLockQuotaTests
{
    [Fact]
    public void S3XmlRoundTripsObjectLockRetentionAndLegalHold()
    {
        var enabledOnly = new ObjectLockConfiguration(ObjectLockEnabledValues.Enabled);
        var enabledXml = S3Xml.ObjectLockConfiguration(enabledOnly);
        Assert.Contains("http://s3.amazonaws.com/doc/2006-03-01/", enabledXml);
        Assert.Contains("<ObjectLockEnabled>Enabled</ObjectLockEnabled>", enabledXml);
        var parsedEnabled = S3Xml.ParseObjectLockConfiguration(enabledXml);
        Assert.Equal(ObjectLockEnabledValues.Enabled, parsedEnabled.ObjectLockEnabled);
        Assert.Null(parsedEnabled.DefaultRetention);

        var withDays = new ObjectLockConfiguration(
            ObjectLockEnabledValues.Enabled,
            new ObjectLockDefaultRetention(ObjectLockModes.Governance, Days: 30));
        var parsedDays = S3Xml.ParseObjectLockConfiguration(S3Xml.ObjectLockConfiguration(withDays));
        Assert.Equal(ObjectLockModes.Governance, parsedDays.DefaultRetention?.Mode);
        Assert.Equal(30, parsedDays.DefaultRetention?.Days);
        Assert.Null(parsedDays.DefaultRetention?.Years);

        var withYears = new ObjectLockConfiguration(
            ObjectLockEnabledValues.Enabled,
            new ObjectLockDefaultRetention(ObjectLockModes.Compliance, Years: 2));
        var parsedYears = S3Xml.ParseObjectLockConfiguration(S3Xml.ObjectLockConfiguration(withYears));
        Assert.Equal(ObjectLockModes.Compliance, parsedYears.DefaultRetention?.Mode);
        Assert.Equal(2, parsedYears.DefaultRetention?.Years);
        Assert.Null(parsedYears.DefaultRetention?.Days);

        var retainUntil = new DateTimeOffset(2030, 5, 1, 12, 30, 0, TimeSpan.Zero);
        var retentionXml = S3Xml.ObjectRetention(new ObjectRetention(ObjectLockModes.Compliance, retainUntil));
        Assert.Contains("<Mode>COMPLIANCE</Mode>", retentionXml);
        var parsedRetention = S3Xml.ParseObjectRetention(retentionXml);
        Assert.Equal(ObjectLockModes.Compliance, parsedRetention.Mode);
        Assert.Equal(retainUntil, parsedRetention.RetainUntilDate);

        var legalHoldXml = S3Xml.ObjectLegalHold(new ObjectLegalHold(ObjectLegalHoldStatuses.On));
        Assert.Contains("<Status>ON</Status>", legalHoldXml);
        Assert.Equal(ObjectLegalHoldStatuses.On, S3Xml.ParseObjectLegalHold(legalHoldXml).Status);
        Assert.Equal(
            ObjectLegalHoldStatuses.Off,
            S3Xml.ParseObjectLegalHold(S3Xml.ObjectLegalHold(new ObjectLegalHold(ObjectLegalHoldStatuses.Off))).Status);
    }

    [Fact]
    public void S3XmlRejectsMalformedObjectLockPayloads()
    {
        var bothDaysAndYears = """
            <ObjectLockConfiguration xmlns="http://s3.amazonaws.com/doc/2006-03-01/">
              <ObjectLockEnabled>Enabled</ObjectLockEnabled>
              <Rule><DefaultRetention><Mode>GOVERNANCE</Mode><Days>10</Days><Years>1</Years></DefaultRetention></Rule>
            </ObjectLockConfiguration>
            """;
        var ex1 = Assert.Throws<MeansException>(() => S3Xml.ParseObjectLockConfiguration(bothDaysAndYears));
        Assert.Equal(MeansErrorCodes.MalformedXML, ex1.Code);

        var zeroDays = """
            <ObjectLockConfiguration xmlns="http://s3.amazonaws.com/doc/2006-03-01/">
              <ObjectLockEnabled>Enabled</ObjectLockEnabled>
              <Rule><DefaultRetention><Mode>GOVERNANCE</Mode><Days>0</Days></DefaultRetention></Rule>
            </ObjectLockConfiguration>
            """;
        var ex2 = Assert.Throws<MeansException>(() => S3Xml.ParseObjectLockConfiguration(zeroDays));
        Assert.Equal(MeansErrorCodes.InvalidRetentionPeriod, ex2.Code);

        var badLegalHold = """<LegalHold xmlns="http://s3.amazonaws.com/doc/2006-03-01/"><Status>MAYBE</Status></LegalHold>""";
        var ex3 = Assert.Throws<MeansException>(() => S3Xml.ParseObjectLegalHold(badLegalHold));
        Assert.Equal(MeansErrorCodes.MalformedXML, ex3.Code);

        var badRetention = """<Retention xmlns="http://s3.amazonaws.com/doc/2006-03-01/"><Mode>UNKNOWN</Mode><RetainUntilDate>2030-01-01T00:00:00Z</RetainUntilDate></Retention>""";
        var ex4 = Assert.Throws<MeansException>(() => S3Xml.ParseObjectRetention(badRetention));
        Assert.Equal(MeansErrorCodes.MalformedXML, ex4.Code);
    }

    [Fact]
    public void S3XmlEmitsActualStorageClassesInListings()
    {
        var now = DateTimeOffset.UtcNow;
        var listResult = new ListObjectsResult(
            "sc-bucket",
            null,
            null,
            2,
            false,
            null,
            [
                new ListedObject("a.txt", "etag1", 10, now, "text/plain", StorageClasses.Glacier),
                new ListedObject("b.txt", "etag2", 20, now, "text/plain")
            ],
            [],
            1000);

        var v2Xml = S3Xml.ListObjectsV2(listResult);
        Assert.Contains("<StorageClass>GLACIER</StorageClass>", v2Xml);
        Assert.Contains("<StorageClass>STANDARD</StorageClass>", v2Xml);

        var v1Xml = S3Xml.ListObjects(listResult, null);
        Assert.Contains("<StorageClass>GLACIER</StorageClass>", v1Xml);
        Assert.Contains("<StorageClass>STANDARD</StorageClass>", v1Xml);

        var versionsXml = S3Xml.ListObjectVersions(new ListObjectVersionsResult(
            "sc-bucket",
            null,
            null,
            null,
            null,
            1000,
            false,
            null,
            null,
            [new ListedObjectVersion("a.txt", "v1", true, false, "etag1", 10, now, StorageClasses.DeepArchive)],
            []));
        Assert.Contains("<StorageClass>DEEP_ARCHIVE</StorageClass>", versionsXml);
    }

    [Fact]
    public async Task ObjectLockEnforcesRetentionLegalHoldBypassAndLifecycle()
    {
        var root = CreateTempRoot();
        try
        {
            await using var store = CreateStore(root);
            await store.CreateBucketAsync("worm-bucket", CancellationToken.None);

            // Enabling Object Lock on an unversioned bucket via PutObjectLockConfiguration fails with InvalidBucketState.
            var unversionedEx = await Assert.ThrowsAsync<MeansException>(() =>
                store.PutObjectLockConfigurationAsync(
                    "worm-bucket",
                    new ObjectLockConfiguration(ObjectLockEnabledValues.Enabled),
                    CancellationToken.None));
            Assert.Equal(MeansErrorCodes.InvalidBucketState, unversionedEx.Code);

            // EnableBucketObjectLockAsync enables Versioning automatically.
            await store.EnableBucketObjectLockAsync("worm-bucket", CancellationToken.None);
            var versioning = await store.GetBucketVersioningAsync("worm-bucket", CancellationToken.None);
            Assert.Equal(BucketVersioningStatuses.Enabled, versioning.Status);

            // Cannot suspend versioning while Object Lock is enabled.
            var suspendEx = await Assert.ThrowsAsync<MeansException>(() =>
                store.PutBucketVersioningAsync("worm-bucket", BucketVersioningStatuses.Suspended, CancellationToken.None));
            Assert.Equal(MeansErrorCodes.InvalidBucketState, suspendEx.Code);

            // Configure default retention of 7 days in GOVERNANCE mode.
            await store.PutObjectLockConfigurationAsync(
                "worm-bucket",
                new ObjectLockConfiguration(
                    ObjectLockEnabledValues.Enabled,
                    new ObjectLockDefaultRetention(ObjectLockModes.Governance, Days: 7)),
                CancellationToken.None);

            // PutObject without explicit headers inherits bucket default retention.
            var govObj = await PutTextAsync(store, "worm-bucket", "gov.txt", "governance-data");
            Assert.NotNull(govObj.VersionId);
            var inherited = await store.GetObjectRetentionAsync("worm-bucket", "gov.txt", govObj.VersionId, CancellationToken.None);
            Assert.NotNull(inherited);
            Assert.Equal(ObjectLockModes.Governance, inherited.Mode);
            Assert.True(inherited.RetainUntilDate > DateTimeOffset.UtcNow.AddDays(6));

            // Deleting specific GOVERNANCE version fails without bypass.
            var deleteGovDenied = await Assert.ThrowsAsync<MeansException>(() =>
                store.DeleteObjectAsync("worm-bucket", "gov.txt", govObj.VersionId, bypassGovernanceRetention: false, CancellationToken.None));
            Assert.Equal(403, deleteGovDenied.StatusCode);
            Assert.Equal(MeansErrorCodes.AccessDenied, deleteGovDenied.Code);

            // Deleting without versionId creates a delete marker while preserving locked version.
            var marker = await store.DeleteObjectAsync("worm-bucket", "gov.txt", versionId: null, CancellationToken.None);
            Assert.True(marker.DeleteMarker);
            var stillThere = await store.HeadObjectAsync("worm-bucket", "gov.txt", govObj.VersionId, CancellationToken.None);
            Assert.Equal(govObj.VersionId, stillThere.VersionId);

            // Shortening GOVERNANCE retention fails without bypass, succeeds with bypass.
            var shorterDate = DateTimeOffset.UtcNow.AddDays(1);
            var shortenDenied = await Assert.ThrowsAsync<MeansException>(() =>
                store.PutObjectRetentionAsync(
                    "worm-bucket",
                    "gov.txt",
                    govObj.VersionId,
                    new ObjectRetention(ObjectLockModes.Governance, shorterDate),
                    bypassGovernanceRetention: false,
                    CancellationToken.None));
            Assert.Equal(403, shortenDenied.StatusCode);

            await store.PutObjectRetentionAsync(
                "worm-bucket",
                "gov.txt",
                govObj.VersionId,
                new ObjectRetention(ObjectLockModes.Governance, shorterDate),
                bypassGovernanceRetention: true,
                CancellationToken.None);
            var shortened = await store.GetObjectRetentionAsync("worm-bucket", "gov.txt", govObj.VersionId, CancellationToken.None);
            Assert.Equal(shorterDate.ToUniversalTime(), shortened?.RetainUntilDate);

            // Put COMPLIANCE object and Legal Hold object.
            var complianceUntil = DateTimeOffset.UtcNow.AddDays(10);
            var complianceObj = await store.PutObjectAsync(
                new PutObjectRequest(
                    "worm-bucket",
                    "comp.txt",
                    new MemoryStream(Encoding.UTF8.GetBytes("compliance-data")),
                    "text/plain",
                    new Dictionary<string, string>(),
                    null,
                    null,
                    Retention: new ObjectRetention(ObjectLockModes.Compliance, complianceUntil),
                    LegalHold: new ObjectLegalHold(ObjectLegalHoldStatuses.On)),
                CancellationToken.None);

            // COMPLIANCE cannot be shortened or downgraded even with bypass.
            var compShorten = await Assert.ThrowsAsync<MeansException>(() =>
                store.PutObjectRetentionAsync(
                    "worm-bucket",
                    "comp.txt",
                    complianceObj.VersionId,
                    new ObjectRetention(ObjectLockModes.Compliance, DateTimeOffset.UtcNow.AddDays(2)),
                    bypassGovernanceRetention: true,
                    CancellationToken.None));
            Assert.Equal(403, compShorten.StatusCode);

            var compDowngrade = await Assert.ThrowsAsync<MeansException>(() =>
                store.PutObjectRetentionAsync(
                    "worm-bucket",
                    "comp.txt",
                    complianceObj.VersionId,
                    new ObjectRetention(ObjectLockModes.Governance, DateTimeOffset.UtcNow.AddDays(20)),
                    bypassGovernanceRetention: true,
                    CancellationToken.None));
            Assert.Equal(403, compDowngrade.StatusCode);

            // Extending COMPLIANCE retention is allowed.
            var extendedUntil = DateTimeOffset.UtcNow.AddDays(30);
            await store.PutObjectRetentionAsync(
                "worm-bucket",
                "comp.txt",
                complianceObj.VersionId,
                new ObjectRetention(ObjectLockModes.Compliance, extendedUntil),
                bypassGovernanceRetention: false,
                CancellationToken.None);

            // COMPLIANCE version cannot be deleted even with bypass.
            var compDelete = await Assert.ThrowsAsync<MeansException>(() =>
                store.DeleteObjectAsync("worm-bucket", "comp.txt", complianceObj.VersionId, bypassGovernanceRetention: true, CancellationToken.None));
            Assert.Equal(403, compDelete.StatusCode);

            // Legal Hold ON blocks deletion of GOVERNANCE object even with bypass.
            await store.PutObjectLegalHoldAsync("worm-bucket", "gov.txt", govObj.VersionId, new ObjectLegalHold(ObjectLegalHoldStatuses.On), CancellationToken.None);
            var legalHoldDelete = await Assert.ThrowsAsync<MeansException>(() =>
                store.DeleteObjectAsync("worm-bucket", "gov.txt", govObj.VersionId, bypassGovernanceRetention: true, CancellationToken.None));
            Assert.Equal(403, legalHoldDelete.StatusCode);

            // Lifecycle noncurrent cleanup skips locked versions (both active retention and legal hold).
            await store.PutBucketLifecycleAsync(
                "worm-bucket",
                new BucketLifecycleConfiguration([
                    new LifecycleRule("cleanup-noncurrent", "Enabled", "", null, NoncurrentVersionExpirationDays: 1, null)
                ]),
                CancellationToken.None);

            // Create a newer version of comp.txt so complianceObj becomes noncurrent.
            _ = await PutTextAsync(store, "worm-bucket", "comp.txt", "newer");
            // Run lifecycle at +5 days: gov.txt retention (1 day) expired, but legal hold is ON -> must be skipped!
            // comp.txt retention (30 days) is still active -> must be skipped!
            var appliedAt5Days = await store.ApplyLifecycleRulesAsync(DateTimeOffset.UtcNow.AddDays(5), 100, CancellationToken.None);
            Assert.Equal(0, appliedAt5Days);
            Assert.NotNull(await store.HeadObjectAsync("worm-bucket", "gov.txt", govObj.VersionId, CancellationToken.None));
            Assert.NotNull(await store.HeadObjectAsync("worm-bucket", "comp.txt", complianceObj.VersionId, CancellationToken.None));

            // Turn Legal Hold OFF on gov.txt -> now lifecycle at +5 days deletes expired noncurrent gov.txt version!
            await store.PutObjectLegalHoldAsync("worm-bucket", "gov.txt", govObj.VersionId, new ObjectLegalHold(ObjectLegalHoldStatuses.Off), CancellationToken.None);
            var appliedAfterRelease = await store.ApplyLifecycleRulesAsync(DateTimeOffset.UtcNow.AddDays(5), 100, CancellationToken.None);
            Assert.Equal(1, appliedAfterRelease);
            await Assert.ThrowsAsync<MeansException>(() =>
                store.HeadObjectAsync("worm-bucket", "gov.txt", govObj.VersionId, CancellationToken.None));
            // comp.txt is still protected by COMPLIANCE retention + Legal Hold ON.
            Assert.NotNull(await store.HeadObjectAsync("worm-bucket", "comp.txt", complianceObj.VersionId, CancellationToken.None));
        }
        finally
        {
            DeleteTempRoot(root);
        }
    }

    [Fact]
    public async Task QuotasEnforceHardAndSoftLimitsForBucketsAndTenants()
    {
        var root = CreateTempRoot();
        try
        {
            await using var store = CreateStore(root);
            await store.CreateBucketAsync("q-bucket", CancellationToken.None);
            await store.PutBucketQuotaAsync("q-bucket", new BucketQuota(MaxBytes: 15, MaxObjects: 2, Mode: QuotaModes.Hard), CancellationToken.None);

            _ = await PutTextAsync(store, "q-bucket", "a.txt", "1234567890"); // 10 bytes, 1 obj

            // 10 + 6 = 16 > 15 bytes -> rejected before commit.
            var byteExceeded = await Assert.ThrowsAsync<MeansException>(() => PutTextAsync(store, "q-bucket", "b.txt", "123456"));
            Assert.Equal(MeansErrorCodes.QuotaExceeded, byteExceeded.Code);
            Assert.Equal(403, byteExceeded.StatusCode);

            // 10 + 5 = 15 <= 15 bytes, 2 <= 2 objs -> allowed.
            _ = await PutTextAsync(store, "q-bucket", "b.txt", "12345");

            // 3rd object (0 bytes) exceeds MaxObjects=2 -> rejected.
            var countExceeded = await Assert.ThrowsAsync<MeansException>(() => PutTextAsync(store, "q-bucket", "c.txt", ""));
            Assert.Equal(MeansErrorCodes.QuotaExceeded, countExceeded.Code);

            // Overwriting existing key "a.txt" with 8 bytes reduces usage to 13 bytes and keeps object count at 2 -> allowed!
            _ = await PutTextAsync(store, "q-bucket", "a.txt", "12345678");
            var usageAfterOverwrite = await store.GetBucketUsageAsync("q-bucket", CancellationToken.None);
            Assert.Equal(13, usageAfterOverwrite.UsedBytes);
            Assert.Equal(2, usageAfterOverwrite.UsedObjects);

            // Multipart upload completion respects Hard quota.
            var mpu = await store.InitiateMultipartUploadAsync(
                new InitiateMultipartUploadRequest("q-bucket", "m.bin", "application/octet-stream", new Dictionary<string, string>(), null, null),
                CancellationToken.None);
            var part = await store.UploadPartAsync(
                new UploadPartRequest("q-bucket", "m.bin", mpu.UploadId, 1, new MemoryStream(Encoding.UTF8.GetBytes("1234"))),
                CancellationToken.None);
            var mpuExceeded = await Assert.ThrowsAsync<MeansException>(() =>
                store.CompleteMultipartUploadAsync(
                    new CompleteMultipartUploadRequest("q-bucket", "m.bin", mpu.UploadId, [new CompletedMultipartPart(1, part.ETag)]),
                    CancellationToken.None));
            Assert.Equal(MeansErrorCodes.QuotaExceeded, mpuExceeded.Code);
            await store.AbortMultipartUploadAsync("q-bucket", "m.bin", mpu.UploadId, CancellationToken.None);

            // Soft quota allows writes and records an audit warning.
            await store.PutBucketQuotaAsync("q-bucket", new BucketQuota(MaxBytes: 15, MaxObjects: 2, Mode: QuotaModes.Soft), CancellationToken.None);
            _ = await PutTextAsync(store, "q-bucket", "c.txt", "1234567890");
            var audits = await store.ListAuditAsync(50, CancellationToken.None);
            Assert.Contains(audits, entry => entry.Action == "quota.soft_limit_exceeded" && entry.Resource == "q-bucket" && entry.Status == "warning");

            // Tenant Hard quota spans multiple buckets.
            await store.CreateBucketAsync("acme-one", CancellationToken.None);
            await store.CreateBucketAsync("acme-two", CancellationToken.None);
            await store.PutTenantQuotaAsync("acme", new TenantQuota("acme", MaxBytes: 10, MaxObjects: 5, Mode: QuotaModes.Hard), CancellationToken.None);

            _ = await PutTextAsync(store, "acme-one", "f1.txt", "123456"); // 6 bytes
            var tenantExceeded = await Assert.ThrowsAsync<MeansException>(() => PutTextAsync(store, "acme-two", "f2.txt", "12345")); // +5 = 11 > 10
            Assert.Equal(MeansErrorCodes.QuotaExceeded, tenantExceeded.Code);

            var tenantUsage = await store.GetTenantUsageAsync("acme", CancellationToken.None);
            Assert.Equal(6, tenantUsage.UsedBytes);
            Assert.Equal(1, tenantUsage.UsedObjects);
        }
        finally
        {
            DeleteTempRoot(root);
        }
    }

    [Fact]
    public async Task StorageClassPolicyValidatesPersistsAndReadsLegacyRecords()
    {
        var policy = DefaultStorageClassPolicy.Instance;
        var profiles = policy.ListProfiles();
        Assert.Equal(7, profiles.Count);
        Assert.Equal(StorageClasses.Standard, policy.ValidateOrDefault(null));
        Assert.Equal(StorageClasses.Glacier, policy.ValidateOrDefault("glacier"));
        var invalidEx = Assert.Throws<MeansException>(() => policy.ValidateOrDefault("NON_EXISTENT_CLASS"));
        Assert.Equal(MeansErrorCodes.InvalidStorageClass, invalidEx.Code);
        Assert.Equal(400, invalidEx.StatusCode);

        var root = CreateTempRoot();
        try
        {
            await using var store = CreateStore(root);
            await store.CreateBucketAsync("sc-bucket", CancellationToken.None);
            await store.PutBucketVersioningAsync("sc-bucket", BucketVersioningStatuses.Enabled, CancellationToken.None);

            var put = await store.PutObjectAsync(
                new PutObjectRequest(
                    "sc-bucket",
                    "archive.bin",
                    new MemoryStream(Encoding.UTF8.GetBytes("cold-bytes")),
                    "application/octet-stream",
                    new Dictionary<string, string>(),
                    null,
                    null,
                    StorageClass: StorageClasses.Glacier),
                CancellationToken.None);
            Assert.Equal(StorageClasses.Glacier, put.StorageClass);

            var head = await store.HeadObjectAsync("sc-bucket", "archive.bin", CancellationToken.None);
            Assert.Equal(StorageClasses.Glacier, head.StorageClass);

            var copied = await store.CopyObjectAsync(
                new CopyObjectRequest(
                    "sc-bucket",
                    "archive.bin",
                    null,
                    "sc-bucket",
                    "warm.bin",
                    new Dictionary<string, string>(),
                    CopyMetadataDirectives.Copy,
                    null,
                    null,
                    null,
                    StorageClass: StorageClasses.StandardIa),
                CancellationToken.None);
            Assert.Equal(StorageClasses.StandardIa, copied.StorageClass);

            var listed = await store.ListObjectsAsync("sc-bucket", new ListObjectsOptions(null, null, null, 100), CancellationToken.None);
            Assert.Equal(StorageClasses.Glacier, listed.Objects.Single(item => item.Key == "archive.bin").StorageClass);
            Assert.Equal(StorageClasses.StandardIa, listed.Objects.Single(item => item.Key == "warm.bin").StorageClass);

            var versions = await store.ListObjectVersionsAsync("sc-bucket", new ListObjectVersionsOptions(null, null, null, null, 100), CancellationToken.None);
            Assert.Equal(StorageClasses.Glacier, versions.Versions.Single(item => item.Key == "archive.bin").StorageClass);
            Assert.Equal(StorageClasses.StandardIa, versions.Versions.Single(item => item.Key == "warm.bin").StorageClass);

            // Reject invalid storage class on PutObject.
            var badPut = await Assert.ThrowsAsync<MeansException>(() =>
                store.PutObjectAsync(
                    new PutObjectRequest(
                        "sc-bucket",
                        "bad.bin",
                        new MemoryStream(Encoding.UTF8.GetBytes("x")),
                        "application/octet-stream",
                        new Dictionary<string, string>(),
                        null,
                        null,
                        StorageClass: "BOGUS"),
                    CancellationToken.None));
            Assert.Equal(MeansErrorCodes.InvalidStorageClass, badPut.Code);
        }
        finally
        {
            DeleteTempRoot(root);
        }
    }

    [Fact]
    public async Task LogDbDeserializesLegacyObjectRecordWithoutStorageClass()
    {
        var root = CreateTempRoot();
        try
        {
            const string legacyObjectJson = """
                {
                  "BucketName": "legacy-bucket",
                  "Key": "old.txt",
                  "VersionId": "",
                  "ObjectId": "obj-1",
                  "ETag": "abc123",
                  "ContentLength": 5,
                  "ContentType": "text/plain",
                  "LastModified": "2026-01-01T00:00:00Z",
                  "IsDeleteMarker": false,
                  "Metadata": {},
                  "Tags": {},
                  "CacheControl": null,
                  "ContentDisposition": null
                }
                """;
            await using var db = await MeansLogDb.OpenAsync(root, CancellationToken.None);
            await db.PutBatchAsync(
                [new LogDbMutation("legacy-obj", Encoding.UTF8.GetBytes(legacyObjectJson), false)],
                CancellationToken.None);

            var deserialized = await db.GetJsonAsync<XlObjectRecord>("legacy-obj", CancellationToken.None);
            Assert.NotNull(deserialized);
            Assert.Equal("old.txt", deserialized.Key);
            Assert.Null(deserialized.StorageClass);
        }
        finally
        {
            DeleteTempRoot(root);
        }
    }

    private static async Task<ObjectInfo> PutTextAsync(XlFsStore store, string bucket, string key, string body)
    {
        return await store.PutObjectAsync(
            new PutObjectRequest(
                bucket,
                key,
                new MemoryStream(Encoding.UTF8.GetBytes(body)),
                "text/plain",
                new Dictionary<string, string>(),
                null,
                null),
            CancellationToken.None);
    }

    private static XlFsStore CreateStore(string root)
    {
        var options = Options.Create(new XlFsOptions
        {
            ObjectsPath = Path.Combine(root, "objects"),
            Disks = [Path.Combine(root, "disk0"), Path.Combine(root, "disk1")],
            DeploymentId = "gov-test-" + Guid.NewGuid().ToString("N"),
            SetId = "set-1"
        });
        return new XlFsStore(options);
    }

    private static string CreateTempRoot() => Path.Combine(Path.GetTempPath(), "means-gov-unit", Guid.NewGuid().ToString("N"));

    private static void DeleteTempRoot(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch
        {
        }
    }
}
