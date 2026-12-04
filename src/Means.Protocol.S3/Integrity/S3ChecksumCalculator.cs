using System.Buffers.Binary;
using System.Security.Cryptography;

namespace Means.Protocol.S3;

/// <summary>
/// C# 15 closed hierarchy for computing a single S3 payload checksum incrementally while uploads
/// stream to storage. Splitting CRC and cryptographic-hash state into sealed subtypes removes
/// mutually exclusive nullable fields and hot-loop branching.
/// </summary>
public closed class S3ChecksumCalculator : IDisposable
{
    protected S3ChecksumCalculator(S3ChecksumAlgorithm algorithm)
    {
        Algorithm = algorithm;
    }

    public S3ChecksumAlgorithm Algorithm { get; }

    /// <summary>Response header name for this checksum, for example <c>x-amz-checksum-crc32</c>.</summary>
    public string HeaderName => S3Checksums.HeaderName(Algorithm);

    public abstract void Append(ReadOnlySpan<byte> data);

    /// <summary>Returns the base64 checksum S3 clients compare against.</summary>
    public abstract string ToBase64();

    public virtual void Dispose()
    {
    }

    internal static S3ChecksumCalculator Create(S3ChecksumAlgorithm algorithm) => algorithm switch
    {
        S3ChecksumAlgorithm.Crc32 => new CrcChecksumCalculator(algorithm),
        S3ChecksumAlgorithm.Crc32C => new CrcChecksumCalculator(algorithm),
        S3ChecksumAlgorithm.Crc64Nvme => new CrcChecksumCalculator(algorithm),
        S3ChecksumAlgorithm.Sha1 => new HashChecksumCalculator(algorithm, HashAlgorithmName.SHA1),
        S3ChecksumAlgorithm.Sha256 => new HashChecksumCalculator(algorithm, HashAlgorithmName.SHA256),
        _ => throw new ArgumentOutOfRangeException(nameof(algorithm))
    };
}

/// <summary>
/// Table-driven reflected CRC calculator supporting CRC-32/ISO-HDLC, CRC-32C (Castagnoli), and CRC-64/NVME.
/// </summary>
public sealed class CrcChecksumCalculator : S3ChecksumCalculator
{
    // Reflected polynomials: CRC-32/ISO-HDLC, CRC-32/ISCSI (Castagnoli), and CRC-64/NVME.
    private const ulong Crc32Polynomial = 0xEDB88320UL;
    private const ulong Crc32CPolynomial = 0x82F63B78UL;
    private const ulong Crc64NvmePolynomial = 0x9A6C9329AC4BC9B5UL;

    private static readonly Lazy<ulong[]> Crc32Table = new(() => BuildTable(Crc32Polynomial, uint.MaxValue));
    private static readonly Lazy<ulong[]> Crc32CTable = new(() => BuildTable(Crc32CPolynomial, uint.MaxValue));
    private static readonly Lazy<ulong[]> Crc64NvmeTable = new(() => BuildTable(Crc64NvmePolynomial, ulong.MaxValue));

    private readonly ulong[] _table;
    private readonly ulong _mask;
    private readonly int _width;
    private ulong _crc;

    internal CrcChecksumCalculator(S3ChecksumAlgorithm algorithm)
        : base(algorithm)
    {
        (_table, _mask, _width) = algorithm switch
        {
            S3ChecksumAlgorithm.Crc32 => (Crc32Table.Value, (ulong)uint.MaxValue, 4),
            S3ChecksumAlgorithm.Crc32C => (Crc32CTable.Value, (ulong)uint.MaxValue, 4),
            S3ChecksumAlgorithm.Crc64Nvme => (Crc64NvmeTable.Value, ulong.MaxValue, 8),
            _ => throw new ArgumentOutOfRangeException(nameof(algorithm))
        };

        _crc = _mask;
    }

    public override void Append(ReadOnlySpan<byte> data)
    {
        var table = _table;
        var crc = _crc;
        foreach (var value in data)
        {
            crc = table[(crc ^ value) & 0xFF] ^ (crc >> 8);
        }

        _crc = crc;
    }

    public override string ToBase64()
    {
        Span<byte> buffer = stackalloc byte[8];
        BinaryPrimitives.WriteUInt64BigEndian(buffer, (_crc ^ _mask) & _mask);
        return Convert.ToBase64String(buffer[(8 - _width)..]);
    }

    private static ulong[] BuildTable(ulong polynomial, ulong mask)
    {
        var table = new ulong[256];
        for (var index = 0; index < table.Length; index++)
        {
            var value = (ulong)index;
            for (var bit = 0; bit < 8; bit++)
            {
                value = (value & 1) != 0 ? (value >> 1) ^ polynomial : value >> 1;
            }

            table[index] = value & mask;
        }

        return table;
    }
}

/// <summary>
/// Incremental cryptographic hash calculator supporting SHA-1 and SHA-256.
/// </summary>
public sealed class HashChecksumCalculator : S3ChecksumCalculator
{
    private readonly IncrementalHash _hash;

    internal HashChecksumCalculator(S3ChecksumAlgorithm algorithm, HashAlgorithmName hashAlgorithmName)
        : base(algorithm)
    {
        _hash = IncrementalHash.CreateHash(hashAlgorithmName);
    }

    public override void Append(ReadOnlySpan<byte> data) => _hash.AppendData(data);

    public override string ToBase64() => Convert.ToBase64String(_hash.GetCurrentHash());

    public override void Dispose() => _hash.Dispose();
}
