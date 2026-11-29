namespace Means.Core;

/// <summary>
/// Persistence and enforcement store for bucket-level and user/tenant-level storage quotas.
/// </summary>
public interface IQuotaStore
{
    Task<BucketQuota?> GetBucketQuotaAsync(string bucketName, CancellationToken cancellationToken);

    Task PutBucketQuotaAsync(string bucketName, BucketQuota quota, CancellationToken cancellationToken);

    Task DeleteBucketQuotaAsync(string bucketName, CancellationToken cancellationToken);

    Task<QuotaUsage> GetBucketUsageAsync(string bucketName, CancellationToken cancellationToken);

    Task<TenantQuota?> GetTenantQuotaAsync(string tenantId, CancellationToken cancellationToken);

    Task PutTenantQuotaAsync(string tenantId, TenantQuota quota, CancellationToken cancellationToken);

    Task DeleteTenantQuotaAsync(string tenantId, CancellationToken cancellationToken);

    Task<QuotaUsage> GetTenantUsageAsync(string tenantId, CancellationToken cancellationToken);

    Task SetBucketTenantAsync(string bucketName, string? tenantId, CancellationToken cancellationToken);

    Task<string?> GetBucketTenantAsync(string bucketName, CancellationToken cancellationToken);

    Task<QuotaCheckResult> EvaluateWriteQuotaAsync(
        string bucketName,
        long additionalBytes,
        long additionalObjects,
        string? tenantId,
        CancellationToken cancellationToken);
}
