namespace Means.Core;

/// <summary>
/// Persists bucket-level default server-side encryption configurations.
/// </summary>
public interface IBucketEncryptionStore
{
    Task<BucketEncryptionConfiguration?> GetBucketEncryptionAsync(
        string bucketName,
        CancellationToken cancellationToken);

    Task PutBucketEncryptionAsync(
        string bucketName,
        BucketEncryptionConfiguration configuration,
        CancellationToken cancellationToken);

    Task DeleteBucketEncryptionAsync(
        string bucketName,
        CancellationToken cancellationToken);
}
