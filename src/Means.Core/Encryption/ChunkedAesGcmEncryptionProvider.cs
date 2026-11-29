using System.Buffers;
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace Means.Core;

/// <summary>
/// Streaming chunked AES-256-GCM envelope encryption provider.
/// Encrypts payloads in fixed-size chunks (default 64 KiB) with per-chunk derived nonces
/// (<c>baseNonce XOR chunkIndex</c>) and per-chunk authentication tags, allowing bounded-memory streaming
/// writes and O(1) random-access seeking for S3 Range GET requests.
/// </summary>
public sealed class ChunkedAesGcmEncryptionProvider : IServerSideEncryptionProvider
{
    public const int DefaultChunkSizeBytes = 64 * 1024;
    public const int MinimumChunkSizeBytes = 4 * 1024;
    public const int MaximumChunkSizeBytes = 4 * 1024 * 1024;
    internal const int KeySizeBytes = 32;
    internal const int NonceSizeBytes = 12;
    internal const int TagSizeBytes = 16;
    private const byte ChunkAadVersion = 1;
    private const ulong EnvelopeNonceMask = ulong.MaxValue;

    private readonly IKmsKeyProvider _kmsKeyProvider;
    private readonly int _chunkSizeBytes;

    public ChunkedAesGcmEncryptionProvider(
        IKmsKeyProvider kmsKeyProvider,
        int chunkSizeBytes = DefaultChunkSizeBytes)
    {
        _kmsKeyProvider = kmsKeyProvider ?? throw new ArgumentNullException(nameof(kmsKeyProvider));
        _chunkSizeBytes = Math.Clamp(chunkSizeBytes, MinimumChunkSizeBytes, MaximumChunkSizeBytes);
    }

    public async Task<EncryptedStreamResult> EncryptAsync(
        Stream plaintext,
        Stream ciphertextOutput,
        string algorithm,
        string? kmsKeyId,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(plaintext);
        ArgumentNullException.ThrowIfNull(ciphertextOutput);

        var normalizedAlgorithm = ServerSideEncryptionAlgorithms.Normalize(algorithm);
        ServerSideEncryptionAlgorithms.Validate(normalizedAlgorithm, kmsKeyId);

        var requestedKeyId = string.Equals(normalizedAlgorithm, ServerSideEncryptionAlgorithms.AwsKms, StringComparison.Ordinal)
            ? kmsKeyId
            : null;
        var (resolvedKeyId, dek, encryptedDek) = await _kmsKeyProvider.GenerateDataKeyAsync(requestedKeyId, cancellationToken);
        var effectiveKmsKeyId = string.Equals(normalizedAlgorithm, ServerSideEncryptionAlgorithms.AwsKms, StringComparison.Ordinal)
            ? resolvedKeyId
            : null;

        var baseNonce = RandomNumberGenerator.GetBytes(NonceSizeBytes);
        var currentBuffer = ArrayPool<byte>.Shared.Rent(_chunkSizeBytes);
        var nextBuffer = ArrayPool<byte>.Shared.Rent(_chunkSizeBytes);
        var cipherBuffer = ArrayPool<byte>.Shared.Rent(_chunkSizeBytes + TagSizeBytes);
        using var md5 = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
        using var sha256 = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

        try
        {
            using var aes = new AesGcm(dek, TagSizeBytes);
            long plaintextLength = 0;
            long ciphertextLength = 0;
            ulong chunkIndex = 0;

            var currentLen = await ReadFullChunkAsync(plaintext, currentBuffer, _chunkSizeBytes, cancellationToken);
            if (currentLen > 0)
            {
                md5.AppendData(currentBuffer.AsSpan(0, currentLen));
                plaintextLength += currentLen;

                var nextLen = await ReadFullChunkAsync(plaintext, nextBuffer, _chunkSizeBytes, cancellationToken);
                if (nextLen > 0)
                {
                    md5.AppendData(nextBuffer.AsSpan(0, nextLen));
                    plaintextLength += nextLen;
                }

                while (currentLen > 0)
                {
                    var isFinalChunk = nextLen == 0;
                    EncryptChunk(
                        aes,
                        baseNonce,
                        chunkIndex,
                        isFinalChunk,
                        currentBuffer.AsSpan(0, currentLen),
                        cipherBuffer.AsSpan(0, currentLen),
                        cipherBuffer.AsSpan(currentLen, TagSizeBytes));

                    var frameLength = currentLen + TagSizeBytes;
                    await ciphertextOutput.WriteAsync(cipherBuffer.AsMemory(0, frameLength), cancellationToken);
                    sha256.AppendData(cipherBuffer.AsSpan(0, frameLength));
                    ciphertextLength += frameLength;

                    (currentBuffer, nextBuffer) = (nextBuffer, currentBuffer);
                    currentLen = nextLen;
                    chunkIndex++;

                    if (currentLen > 0)
                    {
                        nextLen = await ReadFullChunkAsync(plaintext, nextBuffer, _chunkSizeBytes, cancellationToken);
                        if (nextLen > 0)
                        {
                            md5.AppendData(nextBuffer.AsSpan(0, nextLen));
                            plaintextLength += nextLen;
                        }
                    }
                }
            }

            var envelopeTag = ComputeEnvelopeTag(
                aes,
                baseNonce,
                normalizedAlgorithm,
                effectiveKmsKeyId,
                plaintextLength,
                ciphertextLength,
                _chunkSizeBytes);

            var metadata = new ObjectEncryptionMetadata(
                normalizedAlgorithm,
                effectiveKmsKeyId,
                Convert.ToBase64String(encryptedDek),
                Convert.ToBase64String(baseNonce),
                Convert.ToBase64String(envelopeTag),
                plaintextLength,
                ciphertextLength,
                _chunkSizeBytes);

            return new EncryptedStreamResult(
                metadata,
                Convert.ToHexString(md5.GetHashAndReset()).ToLowerInvariant(),
                Convert.ToHexString(sha256.GetHashAndReset()).ToLowerInvariant());
        }
        finally
        {
            CryptographicOperations.ZeroMemory(dek);
            Array.Clear(currentBuffer, 0, _chunkSizeBytes);
            Array.Clear(nextBuffer, 0, _chunkSizeBytes);
            ArrayPool<byte>.Shared.Return(currentBuffer);
            ArrayPool<byte>.Shared.Return(nextBuffer);
            ArrayPool<byte>.Shared.Return(cipherBuffer);
        }
    }

    public async Task<Stream> CreateDecryptStreamAsync(
        Stream ciphertext,
        ObjectEncryptionMetadata metadata,
        bool leaveOpen = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(ciphertext);
        ArgumentNullException.ThrowIfNull(metadata);

        ValidateMetadataShape(metadata);

        var encryptedDek = Convert.FromBase64String(metadata.EncryptedDataKeyBase64);
        var baseNonce = Convert.FromBase64String(metadata.NonceBase64);
        var expectedEnvelopeTag = Convert.FromBase64String(metadata.TagBase64);
        if (baseNonce.Length != NonceSizeBytes || expectedEnvelopeTag.Length != TagSizeBytes)
        {
            throw new CryptographicException("Object encryption metadata contains invalid nonce or tag length.");
        }

        var kmsKeyId = string.Equals(metadata.Algorithm, ServerSideEncryptionAlgorithms.AwsKms, StringComparison.Ordinal)
            ? metadata.KmsKeyId
            : null;
        var dek = await _kmsKeyProvider.DecryptDataKeyAsync(kmsKeyId, encryptedDek, cancellationToken);
        try
        {
            using (var aes = new AesGcm(dek, TagSizeBytes))
            {
                VerifyEnvelopeTag(aes, baseNonce, metadata, expectedEnvelopeTag);
            }

            return new ChunkedAesGcmDecryptStream(ciphertext, dek, baseNonce, metadata, leaveOpen);
        }
        catch
        {
            CryptographicOperations.ZeroMemory(dek);
            throw;
        }
    }

    private static void ValidateMetadataShape(ObjectEncryptionMetadata metadata)
    {
        if (metadata.ChunkSizeBytes <= 0)
        {
            throw new CryptographicException("Invalid encryption chunk size.");
        }

        if (metadata.PlaintextLength < 0 || metadata.CiphertextLength < 0)
        {
            throw new CryptographicException("Invalid encrypted object lengths.");
        }

        var expectedChunks = metadata.PlaintextLength == 0
            ? 0
            : (metadata.PlaintextLength + metadata.ChunkSizeBytes - 1) / metadata.ChunkSizeBytes;
        var expectedCiphertextLength = metadata.PlaintextLength + expectedChunks * TagSizeBytes;
        if (metadata.CiphertextLength != expectedCiphertextLength)
        {
            throw new CryptographicException("Ciphertext length does not match encryption metadata.");
        }
    }

    private static async Task<int> ReadFullChunkAsync(
        Stream stream,
        byte[] buffer,
        int chunkSize,
        CancellationToken cancellationToken)
    {
        var total = 0;
        while (total < chunkSize)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(total, chunkSize - total), cancellationToken);
            if (read == 0)
            {
                break;
            }

            total += read;
        }

        return total;
    }

    private static void EncryptChunk(
        AesGcm aes,
        ReadOnlySpan<byte> baseNonce,
        ulong chunkIndex,
        bool isFinalChunk,
        ReadOnlySpan<byte> plaintext,
        Span<byte> ciphertext,
        Span<byte> tag)
    {
        Span<byte> nonce = stackalloc byte[NonceSizeBytes];
        DeriveChunkNonce(baseNonce, chunkIndex, nonce);

        Span<byte> aad = stackalloc byte[10];
        BuildChunkAad(chunkIndex, isFinalChunk, aad);

        aes.Encrypt(nonce, plaintext, ciphertext, tag, aad);
    }

    internal static void DecryptChunk(
        AesGcm aes,
        ReadOnlySpan<byte> baseNonce,
        ulong chunkIndex,
        bool isFinalChunk,
        ReadOnlySpan<byte> ciphertext,
        ReadOnlySpan<byte> tag,
        Span<byte> plaintext)
    {
        Span<byte> nonce = stackalloc byte[NonceSizeBytes];
        DeriveChunkNonce(baseNonce, chunkIndex, nonce);

        Span<byte> aad = stackalloc byte[10];
        BuildChunkAad(chunkIndex, isFinalChunk, aad);

        aes.Decrypt(nonce, ciphertext, tag, plaintext, aad);
    }

    private static void DeriveChunkNonce(ReadOnlySpan<byte> baseNonce, ulong chunkIndex, Span<byte> destination)
    {
        baseNonce.CopyTo(destination);
        Span<byte> counter = stackalloc byte[8];
        BinaryPrimitives.WriteUInt64BigEndian(counter, chunkIndex);
        for (var i = 0; i < 8; i++)
        {
            destination[4 + i] ^= counter[i];
        }
    }

    private static void BuildChunkAad(ulong chunkIndex, bool isFinalChunk, Span<byte> destination)
    {
        destination[0] = ChunkAadVersion;
        BinaryPrimitives.WriteUInt64BigEndian(destination.Slice(1, 8), chunkIndex);
        destination[9] = isFinalChunk ? (byte)1 : (byte)0;
    }

    private static byte[] ComputeEnvelopeTag(
        AesGcm aes,
        ReadOnlySpan<byte> baseNonce,
        string algorithm,
        string? kmsKeyId,
        long plaintextLength,
        long ciphertextLength,
        int chunkSizeBytes)
    {
        Span<byte> nonce = stackalloc byte[NonceSizeBytes];
        DeriveChunkNonce(baseNonce, EnvelopeNonceMask, nonce);

        var aad = BuildEnvelopeAad(algorithm, kmsKeyId, plaintextLength, ciphertextLength, chunkSizeBytes);
        var tag = new byte[TagSizeBytes];
        aes.Encrypt(nonce, ReadOnlySpan<byte>.Empty, Span<byte>.Empty, tag, aad);
        return tag;
    }

    private static void VerifyEnvelopeTag(
        AesGcm aes,
        ReadOnlySpan<byte> baseNonce,
        ObjectEncryptionMetadata metadata,
        ReadOnlySpan<byte> expectedTag)
    {
        Span<byte> nonce = stackalloc byte[NonceSizeBytes];
        DeriveChunkNonce(baseNonce, EnvelopeNonceMask, nonce);

        var aad = BuildEnvelopeAad(
            metadata.Algorithm,
            metadata.KmsKeyId,
            metadata.PlaintextLength,
            metadata.CiphertextLength,
            metadata.ChunkSizeBytes);
        aes.Decrypt(nonce, ReadOnlySpan<byte>.Empty, expectedTag, Span<byte>.Empty, aad);
    }

    private static byte[] BuildEnvelopeAad(
        string algorithm,
        string? kmsKeyId,
        long plaintextLength,
        long ciphertextLength,
        int chunkSizeBytes)
    {
        return Encoding.UTF8.GetBytes(
            $"means-sse-v1|{algorithm}|{kmsKeyId ?? string.Empty}|{plaintextLength}|{ciphertextLength}|{chunkSizeBytes}");
    }

    private sealed class ChunkedAesGcmDecryptStream : Stream
    {
        private readonly Stream _ciphertext;
        private readonly byte[] _dek;
        private readonly byte[] _baseNonce;
        private readonly AesGcm _aes;
        private readonly long _plaintextLength;
        private readonly int _chunkSize;
        private readonly long _totalChunks;
        private readonly bool _leaveOpen;

        private byte[] _decryptedChunkBuffer;
        private byte[] _cipherFrameBuffer;
        private long _loadedChunkIndex = -1;
        private int _loadedChunkLength;
        private long _position;
        private bool _disposed;

        public ChunkedAesGcmDecryptStream(
            Stream ciphertext,
            byte[] dek,
            byte[] baseNonce,
            ObjectEncryptionMetadata metadata,
            bool leaveOpen)
        {
            _ciphertext = ciphertext;
            _dek = dek;
            _baseNonce = baseNonce;
            _aes = new AesGcm(_dek, TagSizeBytes);
            _plaintextLength = metadata.PlaintextLength;
            _chunkSize = metadata.ChunkSizeBytes;
            _totalChunks = _plaintextLength == 0 ? 0 : (_plaintextLength + _chunkSize - 1) / _chunkSize;
            _leaveOpen = leaveOpen;
            _decryptedChunkBuffer = ArrayPool<byte>.Shared.Rent(_chunkSize);
            _cipherFrameBuffer = ArrayPool<byte>.Shared.Rent(_chunkSize + TagSizeBytes);
        }

        public override bool CanRead => !_disposed;

        public override bool CanSeek => !_disposed && _ciphertext.CanSeek;

        public override bool CanWrite => false;

        public override long Length => _plaintextLength;

        public override long Position
        {
            get => _position;
            set => Seek(value, SeekOrigin.Begin);
        }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            ValidateBufferArguments(buffer, offset, count);
            ObjectDisposedException.ThrowIf(_disposed, this);

            if (count == 0 || _position >= _plaintextLength)
            {
                return 0;
            }

            var chunkIndex = _position / _chunkSize;
            EnsureChunkLoadedSync(chunkIndex);

            var offsetInChunk = (int)(_position - chunkIndex * _chunkSize);
            var available = _loadedChunkLength - offsetInChunk;
            var toCopy = Math.Min(count, available);
            Buffer.BlockCopy(_decryptedChunkBuffer, offsetInChunk, buffer, offset, toCopy);
            _position += toCopy;
            return toCopy;
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            if (buffer.Length == 0 || _position >= _plaintextLength)
            {
                return 0;
            }

            var chunkIndex = _position / _chunkSize;
            await EnsureChunkLoadedAsync(chunkIndex, cancellationToken);

            var offsetInChunk = (int)(_position - chunkIndex * _chunkSize);
            var available = _loadedChunkLength - offsetInChunk;
            var toCopy = Math.Min(buffer.Length, available);
            _decryptedChunkBuffer.AsSpan(offsetInChunk, toCopy).CopyTo(buffer.Span);
            _position += toCopy;
            return toCopy;
        }

        public override long Seek(long offset, SeekOrigin origin)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!_ciphertext.CanSeek)
            {
                throw new NotSupportedException("Underlying ciphertext stream does not support seeking.");
            }

            var target = origin switch
            {
                SeekOrigin.Begin => offset,
                SeekOrigin.Current => _position + offset,
                SeekOrigin.End => _plaintextLength + offset,
                _ => throw new ArgumentOutOfRangeException(nameof(origin))
            };

            if (target < 0)
            {
                throw new IOException("Cannot seek before the beginning of the stream.");
            }

            _position = Math.Min(target, _plaintextLength);
            return _position;
        }

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (!_disposed && disposing)
            {
                _disposed = true;
                _aes.Dispose();
                CryptographicOperations.ZeroMemory(_dek);
                CryptographicOperations.ZeroMemory(_baseNonce);
                Array.Clear(_decryptedChunkBuffer, 0, _chunkSize);
                ArrayPool<byte>.Shared.Return(_decryptedChunkBuffer);
                ArrayPool<byte>.Shared.Return(_cipherFrameBuffer);
                _decryptedChunkBuffer = [];
                _cipherFrameBuffer = [];
                if (!_leaveOpen)
                {
                    _ciphertext.Dispose();
                }
            }

            base.Dispose(disposing);
        }

        public override async ValueTask DisposeAsync()
        {
            if (!_disposed)
            {
                _disposed = true;
                _aes.Dispose();
                CryptographicOperations.ZeroMemory(_dek);
                CryptographicOperations.ZeroMemory(_baseNonce);
                Array.Clear(_decryptedChunkBuffer, 0, _chunkSize);
                ArrayPool<byte>.Shared.Return(_decryptedChunkBuffer);
                ArrayPool<byte>.Shared.Return(_cipherFrameBuffer);
                _decryptedChunkBuffer = [];
                _cipherFrameBuffer = [];
                if (!_leaveOpen)
                {
                    await _ciphertext.DisposeAsync();
                }
            }

            GC.SuppressFinalize(this);
        }

        private void EnsureChunkLoadedSync(long chunkIndex)
        {
            if (_loadedChunkIndex == chunkIndex)
            {
                return;
            }

            var (plaintextChunkLen, frameLen, cipherOffset, isFinal) = DescribeChunk(chunkIndex);
            if (_ciphertext.CanSeek && _ciphertext.Position != cipherOffset)
            {
                _ciphertext.Seek(cipherOffset, SeekOrigin.Begin);
            }

            var totalRead = 0;
            while (totalRead < frameLen)
            {
                var read = _ciphertext.Read(_cipherFrameBuffer, totalRead, frameLen - totalRead);
                if (read == 0)
                {
                    throw new CryptographicException("Encrypted object data is truncated or corrupted.");
                }

                totalRead += read;
            }

            DecryptChunk(
                _aes,
                _baseNonce,
                (ulong)chunkIndex,
                isFinal,
                _cipherFrameBuffer.AsSpan(0, plaintextChunkLen),
                _cipherFrameBuffer.AsSpan(plaintextChunkLen, TagSizeBytes),
                _decryptedChunkBuffer.AsSpan(0, plaintextChunkLen));

            _loadedChunkIndex = chunkIndex;
            _loadedChunkLength = plaintextChunkLen;
        }

        private async ValueTask EnsureChunkLoadedAsync(long chunkIndex, CancellationToken cancellationToken)
        {
            if (_loadedChunkIndex == chunkIndex)
            {
                return;
            }

            var (plaintextChunkLen, frameLen, cipherOffset, isFinal) = DescribeChunk(chunkIndex);
            if (_ciphertext.CanSeek && _ciphertext.Position != cipherOffset)
            {
                _ciphertext.Seek(cipherOffset, SeekOrigin.Begin);
            }

            var totalRead = 0;
            while (totalRead < frameLen)
            {
                var read = await _ciphertext.ReadAsync(
                    _cipherFrameBuffer.AsMemory(totalRead, frameLen - totalRead),
                    cancellationToken);
                if (read == 0)
                {
                    throw new CryptographicException("Encrypted object data is truncated or corrupted.");
                }

                totalRead += read;
            }

            DecryptChunk(
                _aes,
                _baseNonce,
                (ulong)chunkIndex,
                isFinal,
                _cipherFrameBuffer.AsSpan(0, plaintextChunkLen),
                _cipherFrameBuffer.AsSpan(plaintextChunkLen, TagSizeBytes),
                _decryptedChunkBuffer.AsSpan(0, plaintextChunkLen));

            _loadedChunkIndex = chunkIndex;
            _loadedChunkLength = plaintextChunkLen;
        }

        private (int PlaintextChunkLen, int FrameLen, long CipherOffset, bool IsFinal) DescribeChunk(long chunkIndex)
        {
            var isFinal = chunkIndex == _totalChunks - 1;
            var plaintextChunkLen = isFinal
                ? (int)(_plaintextLength - chunkIndex * _chunkSize)
                : _chunkSize;
            var frameLen = plaintextChunkLen + TagSizeBytes;
            var cipherOffset = chunkIndex * (_chunkSize + (long)TagSizeBytes);
            return (plaintextChunkLen, frameLen, cipherOffset, isFinal);
        }
    }
}
