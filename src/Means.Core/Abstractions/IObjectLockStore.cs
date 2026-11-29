namespace Means.Core;

/// <summary>
/// Persistence and WORM enforcement store for S3 Object Lock, object retention, and legal hold.
/// </summary>
public interface IObjectLockStore
{
    Task<ObjectLockConfiguration?> GetObjectLockConfigurationAsync(string bucketName, CancellationToken cancellationToken);

    Task PutObjectLockConfigurationAsync(string bucketName, ObjectLockConfiguration configuration, CancellationToken cancellationToken);

    Task EnableBucketObjectLockAsync(string bucketName, CancellationToken cancellationToken);

    Task<ObjectRetention?> GetObjectRetentionAsync(string bucketName, string key, string? versionId, CancellationToken cancellationToken);

    Task PutObjectRetentionAsync(
        string bucketName,
        string key,
        string? versionId,
        ObjectRetention retention,
        bool bypassGovernanceRetention,
        CancellationToken cancellationToken);

    Task<ObjectLegalHold?> GetObjectLegalHoldAsync(string bucketName, string key, string? versionId, CancellationToken cancellationToken);

    Task PutObjectLegalHoldAsync(
        string bucketName,
        string key,
        string? versionId,
        ObjectLegalHold legalHold,
        CancellationToken cancellationToken);

    Task<bool> IsVersionProtectedAsync(
        string bucketName,
        string key,
        string? versionId,
        DateTimeOffset utcNow,
        bool bypassGovernanceRetention,
        CancellationToken cancellationToken);
}
