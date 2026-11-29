using Means.Core;

namespace Means.Infrastructure.XlFs;

public sealed partial class XlFsStore
{
    public async Task<ObjectLockConfiguration?> GetObjectLockConfigurationAsync(
        string bucketName,
        CancellationToken cancellationToken)
    {
        await EnsureBucketAsync(bucketName, cancellationToken);
        return await Db.GetJsonAsync<ObjectLockConfiguration>(Keys.BucketObjectLock(bucketName), cancellationToken);
    }

    public async Task EnableBucketObjectLockAsync(string bucketName, CancellationToken cancellationToken)
    {
        await EnsureBucketAsync(bucketName, cancellationToken);
        var config = new ObjectLockConfiguration(ObjectLockEnabledValues.Enabled);
        await Db.PutBatchAsync([
            new LogDbMutation(Keys.BucketVersioning(bucketName), Serialize(BucketVersioningStatuses.Enabled), false),
            new LogDbMutation(Keys.BucketObjectLock(bucketName), Serialize(config), false)
        ], cancellationToken);
    }

    public async Task PutObjectLockConfigurationAsync(
        string bucketName,
        ObjectLockConfiguration configuration,
        CancellationToken cancellationToken)
    {
        await EnsureBucketAsync(bucketName, cancellationToken);
        var normalized = ValidateAndNormalizeObjectLockConfiguration(configuration);
        var existingConfig = await Db.GetJsonAsync<ObjectLockConfiguration>(Keys.BucketObjectLock(bucketName), cancellationToken);
        if (existingConfig is null)
        {
            var versioningStatus = await GetBucketVersioningStatusAsync(bucketName, cancellationToken);
            if (!string.Equals(versioningStatus, BucketVersioningStatuses.Enabled, StringComparison.Ordinal))
            {
                throw new MeansException(
                    MeansErrorCodes.InvalidBucketState,
                    "Versioning must be 'Enabled' on the bucket to apply an Object Lock configuration.",
                    409);
            }
        }

        await Db.PutJsonAsync(Keys.BucketObjectLock(bucketName), normalized, cancellationToken);
    }

    public async Task<ObjectRetention?> GetObjectRetentionAsync(
        string bucketName,
        string key,
        string? versionId,
        CancellationToken cancellationToken)
    {
        await EnsureBucketObjectLockEnabledAsync(bucketName, cancellationToken);
        var record = await ReadLiveObjectVersionForLockAsync(bucketName, key, versionId, cancellationToken);
        if (string.IsNullOrWhiteSpace(record.VersionId))
        {
            return null;
        }

        return await Db.GetJsonAsync<ObjectRetention>(Keys.ObjectRetention(bucketName, key, record.VersionId), cancellationToken);
    }

    public async Task PutObjectRetentionAsync(
        string bucketName,
        string key,
        string? versionId,
        ObjectRetention retention,
        bool bypassGovernanceRetention,
        CancellationToken cancellationToken)
    {
        await EnsureBucketObjectLockEnabledAsync(bucketName, cancellationToken);
        var record = await ReadLiveObjectVersionForLockAsync(bucketName, key, versionId, cancellationToken);
        if (string.IsNullOrWhiteSpace(record.VersionId))
        {
            throw new MeansException(MeansErrorCodes.InvalidRequest, "Object Lock requires a versioned object.", 400);
        }

        var normalizedMode = NormalizeObjectLockMode(retention.Mode);
        var retainUntilUtc = retention.RetainUntilDate.ToUniversalTime();
        var now = DateTimeOffset.UtcNow;
        var retentionKey = Keys.ObjectRetention(bucketName, key, record.VersionId);
        var existing = await Db.GetJsonAsync<ObjectRetention>(retentionKey, cancellationToken);

        if (existing is not null && existing.RetainUntilDate > now)
        {
            if (string.Equals(existing.Mode, ObjectLockModes.Compliance, StringComparison.Ordinal))
            {
                if (!string.Equals(normalizedMode, ObjectLockModes.Compliance, StringComparison.Ordinal)
                    || retainUntilUtc < existing.RetainUntilDate)
                {
                    throw new MeansException(
                        MeansErrorCodes.AccessDenied,
                        "Access Denied because COMPLIANCE retention cannot be shortened or downgraded.",
                        403);
                }
            }
            else if (string.Equals(existing.Mode, ObjectLockModes.Governance, StringComparison.Ordinal))
            {
                var isShortening = retainUntilUtc < existing.RetainUntilDate;
                if (isShortening && !bypassGovernanceRetention)
                {
                    throw new MeansException(
                        MeansErrorCodes.AccessDenied,
                        "Access Denied because GOVERNANCE retention cannot be shortened without x-amz-bypass-governance-retention.",
                        403);
                }
            }
        }

        var clearingGovernanceWithBypass = existing is not null
            && string.Equals(existing.Mode, ObjectLockModes.Governance, StringComparison.Ordinal)
            && string.Equals(normalizedMode, ObjectLockModes.Governance, StringComparison.Ordinal)
            && bypassGovernanceRetention;

        if (retainUntilUtc <= now && !clearingGovernanceWithBypass)
        {
            throw new MeansException(
                MeansErrorCodes.InvalidArgument,
                "The retain until date must be in the future!",
                400);
        }

        await Db.PutJsonAsync(retentionKey, new ObjectRetention(normalizedMode, retainUntilUtc), cancellationToken);
    }

    public async Task<ObjectLegalHold?> GetObjectLegalHoldAsync(
        string bucketName,
        string key,
        string? versionId,
        CancellationToken cancellationToken)
    {
        await EnsureBucketObjectLockEnabledAsync(bucketName, cancellationToken);
        var record = await ReadLiveObjectVersionForLockAsync(bucketName, key, versionId, cancellationToken);
        if (string.IsNullOrWhiteSpace(record.VersionId))
        {
            return null;
        }

        return await Db.GetJsonAsync<ObjectLegalHold>(Keys.ObjectLegalHold(bucketName, key, record.VersionId), cancellationToken);
    }

    public async Task PutObjectLegalHoldAsync(
        string bucketName,
        string key,
        string? versionId,
        ObjectLegalHold legalHold,
        CancellationToken cancellationToken)
    {
        await EnsureBucketObjectLockEnabledAsync(bucketName, cancellationToken);
        var record = await ReadLiveObjectVersionForLockAsync(bucketName, key, versionId, cancellationToken);
        if (string.IsNullOrWhiteSpace(record.VersionId))
        {
            throw new MeansException(MeansErrorCodes.InvalidRequest, "Object Lock requires a versioned object.", 400);
        }

        var normalizedStatus = NormalizeLegalHoldStatus(legalHold.Status);
        await Db.PutJsonAsync(
            Keys.ObjectLegalHold(bucketName, key, record.VersionId),
            new ObjectLegalHold(normalizedStatus),
            cancellationToken);
    }

    public async Task<bool> IsVersionProtectedAsync(
        string bucketName,
        string key,
        string? versionId,
        DateTimeOffset utcNow,
        bool bypassGovernanceRetention,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(versionId))
        {
            return false;
        }

        await EnsureInitializedAsync(cancellationToken);
        var legalHold = await Db.GetJsonAsync<ObjectLegalHold>(Keys.ObjectLegalHold(bucketName, key, versionId), cancellationToken);
        if (legalHold is not null && string.Equals(legalHold.Status, ObjectLegalHoldStatuses.On, StringComparison.Ordinal))
        {
            return true;
        }

        var retention = await Db.GetJsonAsync<ObjectRetention>(Keys.ObjectRetention(bucketName, key, versionId), cancellationToken);
        if (retention is not null && retention.RetainUntilDate > utcNow)
        {
            if (string.Equals(retention.Mode, ObjectLockModes.Compliance, StringComparison.Ordinal))
            {
                return true;
            }

            if (string.Equals(retention.Mode, ObjectLockModes.Governance, StringComparison.Ordinal))
            {
                return !bypassGovernanceRetention;
            }
        }

        return false;
    }

    private async Task<bool> IsBucketObjectLockEnabledAsync(string bucketName, CancellationToken cancellationToken)
    {
        var config = await Db.GetJsonAsync<ObjectLockConfiguration>(Keys.BucketObjectLock(bucketName), cancellationToken);
        return config is not null
            && string.Equals(config.ObjectLockEnabled, ObjectLockEnabledValues.Enabled, StringComparison.Ordinal);
    }

    private async Task<ObjectLockConfiguration> EnsureBucketObjectLockEnabledAsync(
        string bucketName,
        CancellationToken cancellationToken)
    {
        await EnsureBucketAsync(bucketName, cancellationToken);
        var config = await Db.GetJsonAsync<ObjectLockConfiguration>(Keys.BucketObjectLock(bucketName), cancellationToken);
        if (config is null || !string.Equals(config.ObjectLockEnabled, ObjectLockEnabledValues.Enabled, StringComparison.Ordinal))
        {
            throw new MeansException(
                MeansErrorCodes.InvalidRequest,
                "Bucket is missing Object Lock Configuration.",
                400);
        }

        return config;
    }

    private async Task<XlObjectRecord> ReadLiveObjectVersionForLockAsync(
        string bucketName,
        string key,
        string? versionId,
        CancellationToken cancellationToken)
    {
        var record = await ReadObjectRecordAsync(bucketName, key, versionId, cancellationToken);
        if (record.IsDeleteMarker)
        {
            throw new MeansException(
                string.IsNullOrWhiteSpace(versionId) ? MeansErrorCodes.NoSuchKey : MeansErrorCodes.NoSuchVersion,
                "Object does not exist.",
                404);
        }

        return record;
    }

    private async Task EnsureCanDeleteVersionAsync(
        string bucketName,
        string key,
        string versionId,
        bool bypassGovernanceRetention,
        CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;
        var legalHold = await Db.GetJsonAsync<ObjectLegalHold>(Keys.ObjectLegalHold(bucketName, key, versionId), cancellationToken);
        if (legalHold is not null && string.Equals(legalHold.Status, ObjectLegalHoldStatuses.On, StringComparison.Ordinal))
        {
            throw new MeansException(
                MeansErrorCodes.AccessDenied,
                "Access Denied because object is protected by a legal hold.",
                403);
        }

        var retention = await Db.GetJsonAsync<ObjectRetention>(Keys.ObjectRetention(bucketName, key, versionId), cancellationToken);
        if (retention is not null && retention.RetainUntilDate > now)
        {
            if (string.Equals(retention.Mode, ObjectLockModes.Compliance, StringComparison.Ordinal))
            {
                throw new MeansException(
                    MeansErrorCodes.AccessDenied,
                    "Access Denied because object is locked under COMPLIANCE retention.",
                    403);
            }

            if (string.Equals(retention.Mode, ObjectLockModes.Governance, StringComparison.Ordinal)
                && !bypassGovernanceRetention)
            {
                throw new MeansException(
                    MeansErrorCodes.AccessDenied,
                    "Access Denied because object is locked under GOVERNANCE retention.",
                    403);
            }
        }
    }

    private async Task ValidateExplicitObjectLockAsync(
        string bucketName,
        ObjectRetention? retention,
        ObjectLegalHold? legalHold,
        CancellationToken cancellationToken)
    {
        if (retention is null && legalHold is null)
        {
            return;
        }

        await EnsureBucketObjectLockEnabledAsync(bucketName, cancellationToken);

        if (retention is not null)
        {
            _ = NormalizeObjectLockMode(retention.Mode);
            if (retention.RetainUntilDate.ToUniversalTime() <= DateTimeOffset.UtcNow)
            {
                throw new MeansException(
                    MeansErrorCodes.InvalidArgument,
                    "The retain until date must be in the future!",
                    400);
            }
        }

        if (legalHold is not null)
        {
            _ = NormalizeLegalHoldStatus(legalHold.Status);
        }
    }

    private async Task<(ObjectRetention? Retention, ObjectLegalHold? LegalHold)> ResolveInitialObjectLockAsync(
        string bucketName,
        ObjectRetention? explicitRetention,
        ObjectLegalHold? explicitLegalHold,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken)
    {
        var config = await Db.GetJsonAsync<ObjectLockConfiguration>(Keys.BucketObjectLock(bucketName), cancellationToken);
        var lockEnabled = config is not null
            && string.Equals(config.ObjectLockEnabled, ObjectLockEnabledValues.Enabled, StringComparison.Ordinal);

        if ((explicitRetention is not null || explicitLegalHold is not null) && !lockEnabled)
        {
            throw new MeansException(
                MeansErrorCodes.InvalidRequest,
                "Bucket is missing Object Lock Configuration.",
                400);
        }

        if (!lockEnabled)
        {
            return (null, null);
        }

        ObjectRetention? resolvedRetention = null;
        if (explicitRetention is not null)
        {
            var mode = NormalizeObjectLockMode(explicitRetention.Mode);
            var retainUntilUtc = explicitRetention.RetainUntilDate.ToUniversalTime();
            if (retainUntilUtc <= DateTimeOffset.UtcNow)
            {
                throw new MeansException(
                    MeansErrorCodes.InvalidArgument,
                    "The retain until date must be in the future!",
                    400);
            }

            resolvedRetention = new ObjectRetention(mode, retainUntilUtc);
        }
        else if (config!.DefaultRetention is ObjectLockDefaultRetention defaultRetention)
        {
            var retainUntilUtc = defaultRetention.Days is int days
                ? nowUtc.AddDays(days)
                : nowUtc.AddYears(defaultRetention.Years!.Value);
            resolvedRetention = new ObjectRetention(defaultRetention.Mode, retainUntilUtc);
        }

        ObjectLegalHold? resolvedLegalHold = explicitLegalHold is null
            ? null
            : new ObjectLegalHold(NormalizeLegalHoldStatus(explicitLegalHold.Status));

        return (resolvedRetention, resolvedLegalHold);
    }

    private static ObjectLockConfiguration ValidateAndNormalizeObjectLockConfiguration(ObjectLockConfiguration configuration)
    {
        if (!string.Equals(configuration.ObjectLockEnabled, ObjectLockEnabledValues.Enabled, StringComparison.Ordinal))
        {
            throw new MeansException(MeansErrorCodes.MalformedXML, "ObjectLockEnabled must be 'Enabled'.", 400);
        }

        if (configuration.DefaultRetention is null)
        {
            return new ObjectLockConfiguration(ObjectLockEnabledValues.Enabled);
        }

        var mode = NormalizeObjectLockMode(configuration.DefaultRetention.Mode);
        var days = configuration.DefaultRetention.Days;
        var years = configuration.DefaultRetention.Years;
        if (days.HasValue && years.HasValue)
        {
            throw new MeansException(MeansErrorCodes.MalformedXML, "DefaultRetention cannot specify both Days and Years.", 400);
        }

        if (!days.HasValue && !years.HasValue)
        {
            throw new MeansException(MeansErrorCodes.MalformedXML, "DefaultRetention must specify Days or Years.", 400);
        }

        if (days is <= 0 || years is <= 0)
        {
            throw new MeansException(MeansErrorCodes.InvalidRetentionPeriod, "DefaultRetention period must be a positive integer.", 400);
        }

        return new ObjectLockConfiguration(
            ObjectLockEnabledValues.Enabled,
            new ObjectLockDefaultRetention(mode, days, years));
    }

    private static string NormalizeObjectLockMode(string? mode)
    {
        if (string.Equals(mode, ObjectLockModes.Governance, StringComparison.Ordinal))
        {
            return ObjectLockModes.Governance;
        }

        if (string.Equals(mode, ObjectLockModes.Compliance, StringComparison.Ordinal))
        {
            return ObjectLockModes.Compliance;
        }

        throw new MeansException(MeansErrorCodes.MalformedXML, "Retention Mode must be 'GOVERNANCE' or 'COMPLIANCE'.", 400);
    }

    private static string NormalizeLegalHoldStatus(string? status)
    {
        if (string.Equals(status, ObjectLegalHoldStatuses.On, StringComparison.Ordinal))
        {
            return ObjectLegalHoldStatuses.On;
        }

        if (string.Equals(status, ObjectLegalHoldStatuses.Off, StringComparison.Ordinal))
        {
            return ObjectLegalHoldStatuses.Off;
        }

        throw new MeansException(MeansErrorCodes.MalformedXML, "LegalHold Status must be 'ON' or 'OFF'.", 400);
    }
}
