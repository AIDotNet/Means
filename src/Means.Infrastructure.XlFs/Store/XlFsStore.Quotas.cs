using Means.Core;

namespace Means.Infrastructure.XlFs;

public sealed partial class XlFsStore
{
    public async Task<BucketQuota?> GetBucketQuotaAsync(string bucketName, CancellationToken cancellationToken)
    {
        await EnsureBucketAsync(bucketName, cancellationToken);
        return await Db.GetJsonAsync<BucketQuota>(Keys.BucketQuota(bucketName), cancellationToken);
    }

    public async Task PutBucketQuotaAsync(string bucketName, BucketQuota quota, CancellationToken cancellationToken)
    {
        await EnsureBucketAsync(bucketName, cancellationToken);
        var normalized = ValidateAndNormalizeBucketQuota(quota);
        await Db.PutJsonAsync(Keys.BucketQuota(bucketName), normalized, cancellationToken);
    }

    public async Task DeleteBucketQuotaAsync(string bucketName, CancellationToken cancellationToken)
    {
        await EnsureBucketAsync(bucketName, cancellationToken);
        await Db.PutBatchAsync([new LogDbDelete(Keys.BucketQuota(bucketName))], cancellationToken);
    }

    public async Task<QuotaUsage> GetBucketUsageAsync(string bucketName, CancellationToken cancellationToken)
    {
        await EnsureBucketAsync(bucketName, cancellationToken);
        return await ComputeBucketUsageCoreAsync(bucketName, cancellationToken);
    }

    public async Task<TenantQuota?> GetTenantQuotaAsync(string tenantId, CancellationToken cancellationToken)
    {
        await EnsureInitializedAsync(cancellationToken);
        var normalizedTenantId = NormalizeTenantId(tenantId);
        return await Db.GetJsonAsync<TenantQuota>(Keys.TenantQuota(normalizedTenantId), cancellationToken);
    }

    public async Task PutTenantQuotaAsync(string tenantId, TenantQuota quota, CancellationToken cancellationToken)
    {
        await EnsureInitializedAsync(cancellationToken);
        var normalizedTenantId = NormalizeTenantId(tenantId);
        var normalized = ValidateAndNormalizeTenantQuota(normalizedTenantId, quota);
        await Db.PutJsonAsync(Keys.TenantQuota(normalizedTenantId), normalized, cancellationToken);
    }

    public async Task DeleteTenantQuotaAsync(string tenantId, CancellationToken cancellationToken)
    {
        await EnsureInitializedAsync(cancellationToken);
        var normalizedTenantId = NormalizeTenantId(tenantId);
        await Db.PutBatchAsync([new LogDbDelete(Keys.TenantQuota(normalizedTenantId))], cancellationToken);
    }

    public async Task<QuotaUsage> GetTenantUsageAsync(string tenantId, CancellationToken cancellationToken)
    {
        await EnsureInitializedAsync(cancellationToken);
        var normalizedTenantId = NormalizeTenantId(tenantId);
        return await ComputeTenantUsageCoreAsync(normalizedTenantId, alwaysIncludeBucket: null, cancellationToken);
    }

    async Task IQuotaStore.SetBucketTenantAsync(string bucketName, string? tenantId, CancellationToken cancellationToken)
    {
        await EnsureBucketAsync(bucketName, cancellationToken);
        if (string.IsNullOrWhiteSpace(tenantId))
        {
            await Db.PutBatchAsync([new LogDbDelete(Keys.BucketTenant(bucketName))], cancellationToken);
            return;
        }

        await Db.PutJsonAsync(Keys.BucketTenant(bucketName), tenantId.Trim(), cancellationToken);
    }

    async Task<string?> IQuotaStore.GetBucketTenantAsync(string bucketName, CancellationToken cancellationToken)
    {
        await EnsureBucketAsync(bucketName, cancellationToken);
        return await ResolveBucketAssignedTenantAsync(bucketName, cancellationToken);
    }

    public async Task<QuotaCheckResult> EvaluateWriteQuotaAsync(
        string bucketName,
        long additionalBytes,
        long additionalObjects,
        string? tenantId,
        CancellationToken cancellationToken)
    {
        await EnsureBucketAsync(bucketName, cancellationToken);
        var bucketUsage = await ComputeBucketUsageCoreAsync(bucketName, cancellationToken);
        var softExceeded = false;
        string? softReason = null;

        var bucketQuota = await Db.GetJsonAsync<BucketQuota>(Keys.BucketQuota(bucketName), cancellationToken);
        if (bucketQuota is not null)
        {
            var projectedBytes = Math.Max(0, bucketUsage.UsedBytes + additionalBytes);
            var projectedObjects = Math.Max(0, bucketUsage.UsedObjects + additionalObjects);
            var violation = DescribeQuotaViolation(
                $"Bucket '{bucketName}'",
                bucketQuota.MaxBytes,
                bucketQuota.MaxObjects,
                projectedBytes,
                projectedObjects);
            if (violation is not null)
            {
                if (string.Equals(bucketQuota.Mode, QuotaModes.Hard, StringComparison.OrdinalIgnoreCase))
                {
                    return new QuotaCheckResult(
                        Allowed: false,
                        SoftLimitExceeded: false,
                        Reason: violation,
                        CurrentBytes: bucketUsage.UsedBytes,
                        CurrentObjects: bucketUsage.UsedObjects);
                }

                softExceeded = true;
                softReason = violation;
            }
        }

        var candidateTenants = await ResolveCandidateTenantsAsync(bucketName, tenantId, cancellationToken);
        foreach (var candidateTenant in candidateTenants)
        {
            var tenantQuota = await Db.GetJsonAsync<TenantQuota>(Keys.TenantQuota(candidateTenant), cancellationToken);
            if (tenantQuota is null)
            {
                continue;
            }

            var tenantUsage = await ComputeTenantUsageCoreAsync(candidateTenant, alwaysIncludeBucket: bucketName, cancellationToken);
            var projectedBytes = Math.Max(0, tenantUsage.UsedBytes + additionalBytes);
            var projectedObjects = Math.Max(0, tenantUsage.UsedObjects + additionalObjects);
            var violation = DescribeQuotaViolation(
                $"Tenant '{candidateTenant}'",
                tenantQuota.MaxBytes,
                tenantQuota.MaxObjects,
                projectedBytes,
                projectedObjects);
            if (violation is not null)
            {
                if (string.Equals(tenantQuota.Mode, QuotaModes.Hard, StringComparison.OrdinalIgnoreCase))
                {
                    return new QuotaCheckResult(
                        Allowed: false,
                        SoftLimitExceeded: false,
                        Reason: violation,
                        CurrentBytes: tenantUsage.UsedBytes,
                        CurrentObjects: tenantUsage.UsedObjects);
                }

                softExceeded = true;
                softReason = softReason is null ? violation : softReason + "; " + violation;
            }
        }

        return new QuotaCheckResult(
            Allowed: true,
            SoftLimitExceeded: softExceeded,
            Reason: softReason,
            CurrentBytes: bucketUsage.UsedBytes,
            CurrentObjects: bucketUsage.UsedObjects);
    }

    private async Task EnforceWriteQuotaAsync(
        string bucketName,
        long newObjectBytes,
        XlObjectRecord? existingCurrent,
        bool isVersioned,
        string? tenantId,
        CancellationToken cancellationToken)
    {
        // Fast path: when neither this bucket nor any tenant has a quota configured,
        // avoid an O(N) full-bucket object/version scan on every write.
        if (!Db.ContainsKey(Keys.BucketQuota(bucketName)) && !Db.HasPrefix("tenants/"))
        {
            return;
        }

        var replacingExistingLive = !isVersioned && existingCurrent is not null && !existingCurrent.IsDeleteMarker;
        var deltaBytes = replacingExistingLive ? newObjectBytes - existingCurrent!.ContentLength : newObjectBytes;
        var deltaObjects = replacingExistingLive ? 0L : 1L;

        var result = await EvaluateWriteQuotaAsync(bucketName, deltaBytes, deltaObjects, tenantId, cancellationToken);
        if (!result.Allowed)
        {
            throw new MeansException(
                MeansErrorCodes.QuotaExceeded,
                result.Reason ?? "Storage quota exceeded.",
                403);
        }

        if (result.SoftLimitExceeded)
        {
            await AppendAuditAsync(
                new AuditEntry(
                    0,
                    DateTimeOffset.UtcNow,
                    string.IsNullOrWhiteSpace(tenantId) ? "system" : tenantId.Trim(),
                    "quota.soft_limit_exceeded",
                    bucketName,
                    "warning",
                    result.Reason),
                cancellationToken);
        }
    }

    private async Task<QuotaUsage> ComputeBucketUsageCoreAsync(string bucketName, CancellationToken cancellationToken)
    {
        long usedBytes = 0;
        long usedObjects = 0;
        HashSet<string> seenObjectIds = [with(comparer: StringComparer.Ordinal)];

        var versionRows = await Db.ScanAllPrefixAsync(Keys.VersionPrefix(bucketName), cancellationToken);
        foreach (var row in versionRows)
        {
            var record = Deserialize<XlObjectRecord>(row.Value);
            if (record.IsDeleteMarker)
            {
                continue;
            }

            if (seenObjectIds.Add(record.ObjectId))
            {
                usedBytes += record.ContentLength;
                usedObjects++;
            }
        }

        var currentRows = await Db.ScanAllPrefixAsync(Keys.CurrentObjectPrefix(bucketName), cancellationToken);
        foreach (var row in currentRows)
        {
            var record = Deserialize<XlObjectRecord>(row.Value);
            if (record.IsDeleteMarker)
            {
                continue;
            }

            if (seenObjectIds.Add(record.ObjectId))
            {
                usedBytes += record.ContentLength;
                usedObjects++;
            }
        }

        return new QuotaUsage(usedBytes, usedObjects);
    }

    private async Task<QuotaUsage> ComputeTenantUsageCoreAsync(
        string tenantId,
        string? alwaysIncludeBucket,
        CancellationToken cancellationToken)
    {
        long usedBytes = 0;
        long usedObjects = 0;
        var buckets = await ListBucketsAsync(cancellationToken);
        foreach (var bucket in buckets)
        {
            var include = string.Equals(bucket.Name, alwaysIncludeBucket, StringComparison.Ordinal)
                || await BucketBelongsToTenantAsync(bucket.Name, tenantId, cancellationToken);
            if (!include)
            {
                continue;
            }

            var usage = await ComputeBucketUsageCoreAsync(bucket.Name, cancellationToken);
            usedBytes += usage.UsedBytes;
            usedObjects += usage.UsedObjects;
        }

        return new QuotaUsage(usedBytes, usedObjects);
    }

    private async Task<bool> BucketBelongsToTenantAsync(
        string bucketName,
        string tenantId,
        CancellationToken cancellationToken)
    {
        var assigned = await ResolveBucketAssignedTenantAsync(bucketName, cancellationToken);
        if (!string.IsNullOrWhiteSpace(assigned))
        {
            return string.Equals(assigned, tenantId, StringComparison.OrdinalIgnoreCase);
        }

        if (bucketName.StartsWith(tenantId + "-", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return string.Equals(tenantId, "default", StringComparison.OrdinalIgnoreCase);
    }

    private async Task<string?> ResolveBucketAssignedTenantAsync(string bucketName, CancellationToken cancellationToken)
    {
        var explicitTenant = await Db.GetJsonAsync<string>(Keys.BucketTenant(bucketName), cancellationToken);
        if (!string.IsNullOrWhiteSpace(explicitTenant))
        {
            return explicitTenant.Trim();
        }

        var bucket = await Db.GetJsonAsync<XlBucketRecord>(Keys.Bucket(bucketName), cancellationToken);
        if (!string.IsNullOrWhiteSpace(bucket?.TenantId))
        {
            return bucket.TenantId.Trim();
        }

        var settings = await Db.GetJsonAsync<BucketSettings>(Keys.BucketSettings(bucketName), cancellationToken);
        if (!string.IsNullOrWhiteSpace(settings?.TenantId))
        {
            return settings.TenantId.Trim();
        }

        if (settings?.DefaultMetadata is not null
            && settings.DefaultMetadata.TryGetValue("tenant-id", out var metadataTenant)
            && !string.IsNullOrWhiteSpace(metadataTenant))
        {
            return metadataTenant.Trim();
        }

        return null;
    }

    private async Task<IReadOnlyList<string>> ResolveCandidateTenantsAsync(
        string bucketName,
        string? explicitTenantId,
        CancellationToken cancellationToken)
    {
        List<string> tenants = [];
        HashSet<string> seen = [with(comparer: StringComparer.OrdinalIgnoreCase)];

        void AddCandidate(string? value)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return;
            }

            var trimmed = value.Trim();
            if (seen.Add(trimmed))
            {
                tenants.Add(trimmed);
            }
        }

        AddCandidate(explicitTenantId);
        var assigned = await ResolveBucketAssignedTenantAsync(bucketName, cancellationToken);
        AddCandidate(assigned);

        var quotaRows = await Db.ScanAllPrefixAsync("tenants/", cancellationToken);
        foreach (var row in quotaRows)
        {
            if (!row.Key.EndsWith("/quota", StringComparison.Ordinal))
            {
                continue;
            }

            var rowTenantId = row.Key["tenants/".Length..^"/quota".Length];
            if (string.IsNullOrWhiteSpace(rowTenantId))
            {
                continue;
            }

            if (bucketName.StartsWith(rowTenantId + "-", StringComparison.OrdinalIgnoreCase))
            {
                AddCandidate(rowTenantId);
            }
            else if (string.IsNullOrWhiteSpace(assigned)
                && string.Equals(rowTenantId, "default", StringComparison.OrdinalIgnoreCase))
            {
                AddCandidate(rowTenantId);
            }
        }

        return tenants;
    }

    private static string? DescribeQuotaViolation(
        string scopeLabel,
        long? maxBytes,
        long? maxObjects,
        long projectedBytes,
        long projectedObjects)
    {
        if (maxBytes is long bytesLimit && projectedBytes > bytesLimit)
        {
            return $"{scopeLabel} byte quota exceeded ({projectedBytes} > {bytesLimit} bytes).";
        }

        if (maxObjects is long objectsLimit && projectedObjects > objectsLimit)
        {
            return $"{scopeLabel} object count quota exceeded ({projectedObjects} > {objectsLimit} objects).";
        }

        return null;
    }

    private static BucketQuota ValidateAndNormalizeBucketQuota(BucketQuota quota)
    {
        var mode = NormalizeQuotaMode(quota.Mode);
        ValidateQuotaLimits(quota.MaxBytes, quota.MaxObjects);
        return new BucketQuota(quota.MaxBytes, quota.MaxObjects, mode);
    }

    private static TenantQuota ValidateAndNormalizeTenantQuota(string tenantId, TenantQuota quota)
    {
        var mode = NormalizeQuotaMode(quota.Mode);
        ValidateQuotaLimits(quota.MaxBytes, quota.MaxObjects);
        return new TenantQuota(tenantId, quota.MaxBytes, quota.MaxObjects, mode);
    }

    private static void ValidateQuotaLimits(long? maxBytes, long? maxObjects)
    {
        if (maxBytes is < 0)
        {
            throw new MeansException(MeansErrorCodes.InvalidArgument, "MaxBytes must be non-negative.", 400);
        }

        if (maxObjects is < 0)
        {
            throw new MeansException(MeansErrorCodes.InvalidArgument, "MaxObjects must be non-negative.", 400);
        }
    }

    private static string NormalizeQuotaMode(string? mode)
    {
        if (string.IsNullOrWhiteSpace(mode) || string.Equals(mode.Trim(), QuotaModes.Hard, StringComparison.OrdinalIgnoreCase))
        {
            return QuotaModes.Hard;
        }

        if (string.Equals(mode.Trim(), QuotaModes.Soft, StringComparison.OrdinalIgnoreCase))
        {
            return QuotaModes.Soft;
        }

        throw new MeansException(MeansErrorCodes.InvalidArgument, "Quota Mode must be 'Hard' or 'Soft'.", 400);
    }

    private static string NormalizeTenantId(string? tenantId)
    {
        if (string.IsNullOrWhiteSpace(tenantId))
        {
            throw new MeansException(MeansErrorCodes.InvalidArgument, "TenantId is required.", 400);
        }

        var trimmed = tenantId.Trim();
        if (trimmed.Contains('/') || trimmed.Contains('\\'))
        {
            throw new MeansException(MeansErrorCodes.InvalidArgument, "TenantId cannot contain path separators.", 400);
        }

        return trimmed;
    }
}
