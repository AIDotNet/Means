using System.Runtime.CompilerServices;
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

        var spec = IServerSideEncryptionProvider.ParseSpec(configuration.SseAlgorithm, configuration.KmsMasterKeyId);
        var normalized = new BucketEncryptionConfiguration(
            spec.Algorithm,
            spec.KmsKeyId,
            configuration.BucketKeyEnabled);
        await Db.PutJsonAsync(Keys.BucketEncryption(bucketName), normalized, cancellationToken);
    }

    public async Task DeleteBucketEncryptionAsync(
        string bucketName,
        CancellationToken cancellationToken)
    {
        await EnsureBucketAsync(bucketName, cancellationToken);
        await Db.PutBatchAsync([new LogDbDelete(Keys.BucketEncryption(bucketName))], cancellationToken);
    }

    private async Task<EncryptionTarget> ResolveEncryptionTargetAsync(
        string bucketName,
        string? requestedAlgorithm,
        string? requestedKmsKeyId,
        CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(requestedAlgorithm))
        {
            return new ConfiguredEncryption(
                IServerSideEncryptionProvider.ParseSpec(requestedAlgorithm, requestedKmsKeyId));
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
            return new NoEncryption();
        }

        return new ConfiguredEncryption(bucketDefault.ToSpec());
    }

    private async Task<EncryptedStreamResult> WriteEncryptedTempObjectAsync(
        Stream input,
        string path,
        ServerSideEncryptionSpec encryption,
        CancellationToken cancellationToken)
    {
        await using var output = new FileStream(
            path,
            FileMode.CreateNew,
            FileAccess.Write,
            FileShare.None,
            XlStreamBufferSize,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        return await EncryptionProvider.EncryptAsync(input, output, encryption, cancellationToken);
    }

    private readonly record struct NoEncryption;

    private readonly record struct ConfiguredEncryption(ServerSideEncryptionSpec Spec);

    [Union]
    private readonly struct EncryptionTarget : IUnion
    {
        private readonly byte _tag;
        private readonly ServerSideEncryptionSpec _spec;

        public EncryptionTarget(NoEncryption value)
        {
            _ = value;
            _tag = 1;
            _spec = default;
        }

        public EncryptionTarget(ConfiguredEncryption value)
        {
            _tag = 2;
            _spec = value.Spec;
        }

        public object? Value => _tag switch
        {
            1 => new NoEncryption(),
            2 => new ConfiguredEncryption(_spec),
            _ => null
        };

        public bool HasValue => _tag != 0;

        public bool TryGetValue(out NoEncryption value)
        {
            value = default;
            return _tag == 1;
        }

        public bool TryGetValue(out ConfiguredEncryption value)
        {
            value = _tag == 2 ? new ConfiguredEncryption(_spec) : default;
            return _tag == 2;
        }
    }
}
