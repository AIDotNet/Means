using System.Security.Cryptography;
using System.Text;
using Means.Core;
using Means.Infrastructure.XlFs;
using Means.Protocol.S3;
using Microsoft.Extensions.Options;

namespace Means.UnitTests;

public sealed class ServerSideEncryptionTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(17)]
    [InlineData(4096)]
    [InlineData(4097)]
    [InlineData(8192)]
    [InlineData(65536)]
    [InlineData(65537)]
    [InlineData(200_000)]
    public async Task ChunkedAesGcmEncryptsAndDecryptsAcrossSizes(int plaintextSize)
    {
        var kms = new LocalKmsKeyProvider(Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)));
        var provider = new ChunkedAesGcmEncryptionProvider(kms, chunkSizeBytes: 4096);
        var plaintext = RandomNumberGenerator.GetBytes(plaintextSize);

        using var input = new MemoryStream(plaintext);
        using var cipher = new MemoryStream();
        var result = await provider.EncryptAsync(
            input,
            cipher,
            ServerSideEncryptionAlgorithms.Aes256,
            kmsKeyId: null,
            CancellationToken.None);

        Assert.Equal(ServerSideEncryptionAlgorithms.Aes256, result.Metadata.Algorithm);
        Assert.Null(result.Metadata.KmsKeyId);
        Assert.Equal(plaintextSize, result.Metadata.PlaintextLength);
        Assert.Equal(cipher.Length, result.Metadata.CiphertextLength);
        Assert.Equal(4096, result.Metadata.ChunkSizeBytes);
        Assert.Equal(Convert.ToHexString(MD5.HashData(plaintext)).ToLowerInvariant(), result.PlaintextETag);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(cipher.ToArray())).ToLowerInvariant(), result.CiphertextSha256);

        if (plaintextSize >= 16)
        {
            Assert.NotEqual(plaintext, cipher.ToArray());
        }

        cipher.Position = 0;
        await using var decryptStream = await provider.CreateDecryptStreamAsync(cipher, result.Metadata, leaveOpen: true);
        Assert.True(decryptStream.CanSeek);
        Assert.Equal(plaintextSize, decryptStream.Length);

        using var output = new MemoryStream();
        await decryptStream.CopyToAsync(output);
        Assert.Equal(plaintext, output.ToArray());
    }

    [Fact]
    public async Task ChunkedAesGcmSupportsRandomAccessRangeReadsAcrossChunkBoundaries()
    {
        var kms = new LocalKmsKeyProvider(Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)));
        var provider = new ChunkedAesGcmEncryptionProvider(kms, chunkSizeBytes: 4096);
        var plaintext = RandomNumberGenerator.GetBytes(4096 * 4 + 1234);

        using var cipher = new MemoryStream();
        var encrypted = await provider.EncryptAsync(
            new MemoryStream(plaintext),
            cipher,
            ServerSideEncryptionAlgorithms.AwsKms,
            "alias/test-key",
            CancellationToken.None);

        Assert.Equal(ServerSideEncryptionAlgorithms.AwsKms, encrypted.Metadata.Algorithm);
        Assert.Equal("alias/test-key", encrypted.Metadata.KmsKeyId);

        cipher.Position = 0;
        await using var decrypt = await provider.CreateDecryptStreamAsync(cipher, encrypted.Metadata, leaveOpen: true);

        var ranges = new (int Start, int Length)[]
        {
            (0, 100),
            (4090, 20),             // Crosses chunk 0 -> chunk 1 boundary
            (4096, 4096),           // Exact chunk 1
            (3000, 9500),           // Crosses chunk 0 -> 1 -> 2 -> 3
            (plaintext.Length - 500, 500), // Tail of final chunk
            (10, 50),               // Backward seek back to chunk 0
            (4096 * 4 + 1230, 4)    // Last 4 bytes
        };

        foreach (var (start, length) in ranges)
        {
            // Async read path
            decrypt.Seek(start, SeekOrigin.Begin);
            var asyncBuf = new byte[length];
            var totalAsync = 0;
            while (totalAsync < length)
            {
                var read = await decrypt.ReadAsync(asyncBuf.AsMemory(totalAsync, length - totalAsync));
                if (read == 0)
                {
                    break;
                }

                totalAsync += read;
            }

            Assert.Equal(length, totalAsync);
            Assert.Equal(plaintext.AsSpan(start, length).ToArray(), asyncBuf);

            // Sync read path
            decrypt.Seek(start, SeekOrigin.Begin);
            var syncBuf = new byte[length];
            var totalSync = 0;
            while (totalSync < length)
            {
                var read = decrypt.Read(syncBuf, totalSync, length - totalSync);
                if (read == 0)
                {
                    break;
                }

                totalSync += read;
            }

            Assert.Equal(length, totalSync);
            Assert.Equal(plaintext.AsSpan(start, length).ToArray(), syncBuf);
        }

        // Seeking via SeekOrigin.End works too.
        decrypt.Seek(-16, SeekOrigin.End);
        var tail = new byte[16];
        var tailRead = await decrypt.ReadAsync(tail);
        Assert.Equal(16, tailRead);
        Assert.Equal(plaintext[^16..], tail);
    }

    [Fact]
    public async Task ChunkedAesGcmDetectsCiphertextTagSwapTruncationAndMetadataTampering()
    {
        var kms = new LocalKmsKeyProvider(Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)));
        var provider = new ChunkedAesGcmEncryptionProvider(kms, chunkSizeBytes: 4096);
        var plaintext = RandomNumberGenerator.GetBytes(4096 * 2 + 512);

        using var cipherStream = new MemoryStream();
        var encrypted = await provider.EncryptAsync(
            new MemoryStream(plaintext),
            cipherStream,
            ServerSideEncryptionAlgorithms.Aes256,
            null,
            CancellationToken.None);
        var validCiphertext = cipherStream.ToArray();

        // 1. Flip a byte inside chunk 0 ciphertext.
        var tamperedCipher = (byte[])validCiphertext.Clone();
        tamperedCipher[100] ^= 0x01;
        await using (var stream = await provider.CreateDecryptStreamAsync(new MemoryStream(tamperedCipher), encrypted.Metadata))
        {
            await Assert.ThrowsAnyAsync<CryptographicException>(async () => await stream.CopyToAsync(Stream.Null));
        }

        // 2. Flip a byte inside chunk 0 GCM authentication tag.
        var tamperedTag = (byte[])validCiphertext.Clone();
        tamperedTag[4096 + 5] ^= 0x80;
        await using (var stream = await provider.CreateDecryptStreamAsync(new MemoryStream(tamperedTag), encrypted.Metadata))
        {
            await Assert.ThrowsAnyAsync<CryptographicException>(async () => await stream.CopyToAsync(Stream.Null));
        }

        // 3. Swap chunk 0 and chunk 1 frames (AAD + nonce chunkIndex prevents reordering).
        var frameSize = 4096 + 16;
        var swapped = (byte[])validCiphertext.Clone();
        Buffer.BlockCopy(validCiphertext, frameSize, swapped, 0, frameSize);
        Buffer.BlockCopy(validCiphertext, 0, swapped, frameSize, frameSize);
        await using (var stream = await provider.CreateDecryptStreamAsync(new MemoryStream(swapped), encrypted.Metadata))
        {
            await Assert.ThrowsAnyAsync<CryptographicException>(async () => await stream.CopyToAsync(Stream.Null));
        }

        // 4. Truncated ciphertext file.
        var truncated = validCiphertext[..(validCiphertext.Length - 10)];
        await using (var stream = await provider.CreateDecryptStreamAsync(new MemoryStream(truncated), encrypted.Metadata))
        {
            await Assert.ThrowsAnyAsync<CryptographicException>(async () => await stream.CopyToAsync(Stream.Null));
        }

        // 5. Tampered metadata envelope (PlaintextLength altered).
        var tamperedMetadata = encrypted.Metadata with { PlaintextLength = encrypted.Metadata.PlaintextLength - 1, CiphertextLength = encrypted.Metadata.CiphertextLength - 1 };
        await Assert.ThrowsAnyAsync<CryptographicException>(async () =>
            await provider.CreateDecryptStreamAsync(new MemoryStream(validCiphertext), tamperedMetadata));

        // 6. Tampered envelope TagBase64.
        var badEnvelopeTagBytes = Convert.FromBase64String(encrypted.Metadata.TagBase64);
        badEnvelopeTagBytes[0] ^= 0xFF;
        var badTagMetadata = encrypted.Metadata with { TagBase64 = Convert.ToBase64String(badEnvelopeTagBytes) };
        await Assert.ThrowsAnyAsync<CryptographicException>(async () =>
            await provider.CreateDecryptStreamAsync(new MemoryStream(validCiphertext), badTagMetadata));
    }

    [Fact]
    public async Task LocalKmsKeyProviderWrapsUnwrapsAndRejectsWrongKeys()
    {
        var masterKeyA = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        var masterKeyB = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        var namedKey1 = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        var namedKey2 = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));

        var kmsA = new LocalKmsKeyProvider(
            masterKeyA,
            new Dictionary<string, string>
            {
                ["arn:aws:kms:us-east-1:111122223333:key/app-1"] = namedKey1,
                ["arn:aws:kms:us-east-1:111122223333:key/app-2"] = namedKey2
            });
        var kmsB = new LocalKmsKeyProvider(masterKeyB);

        // Named key roundtrip.
        var (keyId, plaintextDek, encryptedDek) = await kmsA.GenerateDataKeyAsync(
            "arn:aws:kms:us-east-1:111122223333:key/app-1",
            CancellationToken.None);
        Assert.Equal("arn:aws:kms:us-east-1:111122223333:key/app-1", keyId);
        Assert.Equal(32, plaintextDek.Length);
        var unwrapped = await kmsA.DecryptDataKeyAsync(keyId, encryptedDek, CancellationToken.None);
        Assert.Equal(plaintextDek, unwrapped);

        // Wrong named key rejected.
        await Assert.ThrowsAnyAsync<CryptographicException>(() =>
            kmsA.DecryptDataKeyAsync("arn:aws:kms:us-east-1:111122223333:key/app-2", encryptedDek, CancellationToken.None));

        // Wrong master key provider rejected.
        var (defaultKeyId, defaultDek, defaultEncryptedDek) = await kmsA.GenerateDataKeyAsync(null, CancellationToken.None);
        Assert.Equal(LocalKmsKeyProvider.DefaultMasterKeyId, defaultKeyId);
        Assert.Equal(defaultDek, await kmsA.DecryptDataKeyAsync(null, defaultEncryptedDek, CancellationToken.None));
        await Assert.ThrowsAnyAsync<CryptographicException>(() =>
            kmsB.DecryptDataKeyAsync(null, defaultEncryptedDek, CancellationToken.None));

        // Tampered encrypted DEK rejected.
        var tamperedDek = (byte[])defaultEncryptedDek.Clone();
        tamperedDek[^1] ^= 0x01;
        await Assert.ThrowsAnyAsync<CryptographicException>(() =>
            kmsA.DecryptDataKeyAsync(null, tamperedDek, CancellationToken.None));

        // Fallback key persists across restarts.
        var tempDir = Path.Combine(Path.GetTempPath(), "means-kms-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            var keyFile = Path.Combine(tempDir, "kms-master.key");
            var firstInstance = new LocalKmsKeyProvider(fallbackKeyFilePath: keyFile);
            var (_, dek1, edek1) = await firstInstance.GenerateDataKeyAsync("alias/persist", CancellationToken.None);
            Assert.True(File.Exists(keyFile));

            var secondInstance = new LocalKmsKeyProvider(fallbackKeyFilePath: keyFile);
            var decryptedDek1 = await secondInstance.DecryptDataKeyAsync("alias/persist", edek1, CancellationToken.None);
            Assert.Equal(dek1, decryptedDek1);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task XlFsStoreAppliesBucketDefaultEncryptionAndPersistsCiphertextOnDisk()
    {
        var root = Path.Combine(Path.GetTempPath(), "means-sse-unit-" + Guid.NewGuid().ToString("N"));
        try
        {
            var options = Options.Create(new XlFsOptions
            {
                ObjectsPath = Path.Combine(root, "objects"),
                Disks = [Path.Combine(root, "disk0"), Path.Combine(root, "disk1")],
                DeploymentId = "sse-unit",
                SetId = "set-1"
            });

            await using var store = new XlFsStore(options);
            await store.CreateBucketAsync("secure-bucket", CancellationToken.None);

            // Initially no default encryption.
            Assert.Null(await store.GetBucketEncryptionAsync("secure-bucket", CancellationToken.None));

            // Configure default SSE-S3 encryption.
            await store.PutBucketEncryptionAsync(
                "secure-bucket",
                new BucketEncryptionConfiguration(ServerSideEncryptionAlgorithms.Aes256),
                CancellationToken.None);
            var storedConfig = await store.GetBucketEncryptionAsync("secure-bucket", CancellationToken.None);
            Assert.NotNull(storedConfig);
            Assert.Equal(ServerSideEncryptionAlgorithms.Aes256, storedConfig.SseAlgorithm);

            const string secret = "SUPER-SECRET-CUSTOMER-DATA-DO-NOT-STORE-IN-PLAINTEXT-9876543210";
            var secretBytes = Encoding.UTF8.GetBytes(secret);
            var putInfo = await store.PutObjectAsync(
                new PutObjectRequest(
                    "secure-bucket",
                    "confidential.txt",
                    new MemoryStream(secretBytes),
                    "text/plain",
                    new Dictionary<string, string>(),
                    null,
                    null),
                CancellationToken.None);

            Assert.Equal(ServerSideEncryptionAlgorithms.Aes256, putInfo.ServerSideEncryption);
            Assert.Null(putInfo.KmsKeyId);
            Assert.Equal(secretBytes.Length, putInfo.ContentLength);

            // Verify raw shard files on disk do NOT contain plaintext.
            var shardFiles = Directory.GetFiles(root, "part.*", SearchOption.AllDirectories);
            Assert.NotEmpty(shardFiles);
            foreach (var shardFile in shardFiles)
            {
                var rawText = Encoding.UTF8.GetString(await File.ReadAllBytesAsync(shardFile));
                Assert.DoesNotContain(secret, rawText, StringComparison.Ordinal);
            }

            // Reading back decrypts transparently.
            await using (var data = await store.GetObjectAsync("secure-bucket", "confidential.txt", CancellationToken.None))
            {
                Assert.Null(data.ContentPath);
                Assert.Equal(ServerSideEncryptionAlgorithms.Aes256, data.Info.ServerSideEncryption);
                using var reader = new StreamReader(data.Content, Encoding.UTF8);
                Assert.Equal(secret, await reader.ReadToEndAsync());
            }

            // Deleting bucket encryption does not break reading existing encrypted objects.
            await store.DeleteBucketEncryptionAsync("secure-bucket", CancellationToken.None);
            Assert.Null(await store.GetBucketEncryptionAsync("secure-bucket", CancellationToken.None));

            await using (var data = await store.GetObjectAsync("secure-bucket", "confidential.txt", CancellationToken.None))
            {
                using var reader = new StreamReader(data.Content, Encoding.UTF8);
                Assert.Equal(secret, await reader.ReadToEndAsync());
            }

            // New object uploaded after removing bucket encryption is stored unencrypted.
            var plainInfo = await store.PutObjectAsync(
                new PutObjectRequest(
                    "secure-bucket",
                    "plain.txt",
                    new MemoryStream("hello"u8.ToArray()),
                    "text/plain",
                    new Dictionary<string, string>(),
                    null,
                    null),
                CancellationToken.None);
            Assert.Null(plainInfo.ServerSideEncryption);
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
    public async Task XlFsStoreSupportsErasureCodedEncryptedObjects()
    {
        var root = Path.Combine(Path.GetTempPath(), "means-sse-ec-unit-" + Guid.NewGuid().ToString("N"));
        try
        {
            var options = Options.Create(new XlFsOptions
            {
                ObjectsPath = Path.Combine(root, "objects"),
                Disks =
                [
                    Path.Combine(root, "disk0"),
                    Path.Combine(root, "disk1"),
                    Path.Combine(root, "disk2"),
                    Path.Combine(root, "disk3")
                ],
                DeploymentId = "sse-ec-unit",
                SetId = "set-1",
                ErasureDataShards = 2,
                ErasureParityShards = 2,
                WriteQuorum = 3
            });

            await using var store = new XlFsStore(options);
            await store.CreateBucketAsync("ec-secure", CancellationToken.None);

            var payload = RandomNumberGenerator.GetBytes(150_000);
            var info = await store.PutObjectAsync(
                new PutObjectRequest(
                    "ec-secure",
                    "blob.bin",
                    new MemoryStream(payload),
                    "application/octet-stream",
                    new Dictionary<string, string>(),
                    null,
                    null,
                    ServerSideEncryption: ServerSideEncryptionAlgorithms.AwsKms,
                    KmsKeyId: "alias/ec-key"),
                CancellationToken.None);

            Assert.Equal(ServerSideEncryptionAlgorithms.AwsKms, info.ServerSideEncryption);
            Assert.Equal("alias/ec-key", info.KmsKeyId);
            Assert.Equal(payload.Length, info.ContentLength);

            await using var data = await store.GetObjectAsync("ec-secure", "blob.bin", CancellationToken.None);
            using var ms = new MemoryStream();
            await data.Content.CopyToAsync(ms);
            Assert.Equal(payload, ms.ToArray());

            // Seek & Range read on EC encrypted object.
            data.Content.Seek(70_000, SeekOrigin.Begin);
            var slice = new byte[5_000];
            var read = 0;
            while (read < slice.Length)
            {
                var n = await data.Content.ReadAsync(slice.AsMemory(read, slice.Length - read));
                if (n == 0)
                {
                    break;
                }

                read += n;
            }

            Assert.Equal(payload.AsSpan(70_000, 5_000).ToArray(), slice);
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
    public void S3XmlRoundTripsBucketEncryptionAndValidatesErrors()
    {
        var aesConfig = new BucketEncryptionConfiguration(ServerSideEncryptionAlgorithms.Aes256, null, false);
        var aesXml = S3Xml.BucketEncryption(aesConfig);
        var parsedAes = S3Xml.ParseBucketEncryption(aesXml);
        Assert.Equal(aesConfig, parsedAes);

        var kmsConfig = new BucketEncryptionConfiguration(
            ServerSideEncryptionAlgorithms.AwsKms,
            "arn:aws:kms:us-east-1:123456789012:key/demo-key",
            true);
        var kmsXml = S3Xml.BucketEncryption(kmsConfig);
        var parsedKms = S3Xml.ParseBucketEncryption(kmsXml);
        Assert.Equal(kmsConfig, parsedKms);

        // Invalid algorithm rejected.
        var badAlgorithmXml = """
            <ServerSideEncryptionConfiguration xmlns="http://s3.amazonaws.com/doc/2006-03-01/">
              <Rule>
                <ApplyServerSideEncryptionByDefault>
                  <SSEAlgorithm>AES128</SSEAlgorithm>
                </ApplyServerSideEncryptionByDefault>
              </Rule>
            </ServerSideEncryptionConfiguration>
            """;
        var algEx = Assert.Throws<MeansException>(() => S3Xml.ParseBucketEncryption(badAlgorithmXml));
        Assert.Equal(MeansErrorCodes.InvalidArgument, algEx.Code);

        // AES256 + KMSMasterKeyID rejected.
        var badComboXml = """
            <ServerSideEncryptionConfiguration xmlns="http://s3.amazonaws.com/doc/2006-03-01/">
              <Rule>
                <ApplyServerSideEncryptionByDefault>
                  <SSEAlgorithm>AES256</SSEAlgorithm>
                  <KMSMasterKeyID>key-1</KMSMasterKeyID>
                </ApplyServerSideEncryptionByDefault>
              </Rule>
            </ServerSideEncryptionConfiguration>
            """;
        var comboEx = Assert.Throws<MeansException>(() => S3Xml.ParseBucketEncryption(badComboXml));
        Assert.Equal(MeansErrorCodes.InvalidArgument, comboEx.Code);

        // Malformed XML rejected.
        var malformedEx = Assert.Throws<MeansException>(() => S3Xml.ParseBucketEncryption("<InvalidRoot/>"));
        Assert.Equal(MeansErrorCodes.MalformedXML, malformedEx.Code);
    }

    [Fact]
    public void BucketPolicyEvaluatorSupportsEncryptionActionsAndWildcards()
    {
        var evaluator = new BucketPolicyEvaluator();
        const string wildcardPolicy = """
            {
              "Version": "2012-10-17",
              "Statement": [
                {
                  "Effect": "Allow",
                  "Principal": "*",
                  "Action": ["s3:Get*"],
                  "Resource": ["arn:aws:s3:::enc-bucket"]
                }
              ]
            }
            """;

        Assert.Equal(PolicyDecision.Allow, evaluator.Evaluate(wildcardPolicy, S3Actions.GetBucketEncryption, "enc-bucket", null, "user1"));
        Assert.Equal(PolicyDecision.Neutral, evaluator.Evaluate(wildcardPolicy, S3Actions.PutBucketEncryption, "enc-bucket", null, "user1"));
    }
}
