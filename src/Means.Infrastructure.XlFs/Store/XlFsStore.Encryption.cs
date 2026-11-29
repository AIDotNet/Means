using Means.Core;

namespace Means.Infrastructure.XlFs;

public sealed partial class XlFsStore
{
    public async Task<BucketEncryptionConfiguration?> GetBucketEncryptionAsync(
        string bucketName,
        CancellationToken cancellationToken)
    {
        await EnsureBucketAsync(bucketName, cancellationToken);
        return await Db.GetJsonAsync<BucketEncryptionConfiguration>(Keys.BucketEncryption(bucketName), cancellationToken);
    }

    public async Task PutBucketEncryptionAsync(
        string bucketName,
        BucketEncryptionConfiguration configuration,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        await EnsureBucketAsync(bucketName, cancellationToken);

        var normalizedAlgorithm = ServerSideEncryptionAlgorithms.Normalize(configuration.SseAlgorithm);
        var normalizedKeyId = string.IsNullOrWhiteSpace(configuration.KmsMasterKeyId)
            ? null
            : configuration.KmsMasterKeyId.Trim();
        ServerSideEncryptionAlgorithms.Validate(normalizedAlgorithm, normalizedKeyId);

        var normalized = new BucketEncryptionConfiguration(
            normalizedAlgorithm,
            normalizedKeyId,
            configuration.BucketKeyEnabled);
        await Db.PutJsonAsync(Keys.BucketEncryption(bucketName), normalized, cancellationToken);
    }

    public async Task DeleteBucketEncryptionAsync(
        string bucketName,
        CancellationToken cancellationToken)
    {
        await EnsureBucketAsync(bucketName, cancellationToken);
        await Db.PutBatchAsync([new LogDbMutation(Keys.BucketEncryption(bucketName), null, true)], cancellationToken);
    }

    private async Task<(string Algorithm, string? KmsKeyId)?> ResolveEncryptionTargetAsync(
        string bucketName,
        string? requestedAlgorithm,
        string? requestedKmsKeyId,
        CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(requestedAlgorithm))
        {
            var normalizedAlgorithm = ServerSideEncryptionAlgorithms.Normalize(requestedAlgorithm);
            var normalizedKeyId = string.IsNullOrWhiteSpace(requestedKmsKeyId)
                ? null
                : requestedKmsKeyId.Trim();
            ServerSideEncryptionAlgorithms.Validate(normalizedAlgorithm, normalizedKeyId);
            return (normalizedAlgorithm, normalizedKeyId);
        }

        if (!string.IsNullOrWhiteSpace(requestedKmsKeyId))
        {
            throw new MeansException(
                MeansErrorCodes.InvalidArgument,
                "x-amz-server-side-encryption-aws-kms-key-id requires x-amz-server-side-encryption to be aws:kms.",
                400);
        }

        var bucketDefault = await Db.GetJsonAsync<BucketEncryptionConfiguration>(
            Keys.BucketEncryption(bucketName),
            cancellationToken);
        if (bucketDefault is null)
        {
            return null;
        }

        var defaultAlgorithm = ServerSideEncryptionAlgorithms.Normalize(bucketDefault.SseAlgorithm);
        return (defaultAlgorithm, string.IsNullOrWhiteSpace(bucketDefault.KmsMasterKeyId) ? null : bucketDefault.KmsMasterKeyId);
    }

    private async Task<EncryptedStreamResult> WriteEncryptedTempObjectAsync(
        Stream input,
        string path,
        string algorithm,
        string? kmsKeyId,
        CancellationToken cancellationToken)
    {
        await using var output = new FileStream(
            path,
            FileMode.CreateNew,
            FileAccess.Write,
            FileShare.None,
            XlStreamBufferSize,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        return await EncryptionProvider.EncryptAsync(input, output, algorithm, kmsKeyId, cancellationToken);
    }
}
