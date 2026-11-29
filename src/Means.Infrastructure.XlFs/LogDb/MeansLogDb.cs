using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Means.Core;

namespace Means.Infrastructure.XlFs;

public sealed partial class MeansLogDb : IAsyncDisposable
{
    private const uint Magic = 0x4d4c4442; // MLDB
    private const uint BinaryMagic = 0x4d4c4432; // MLD2
    private readonly string _rootPath;
    private readonly string _walPath;
    private readonly string _syncMode;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly ConcurrentQueue<PendingWrite> _pendingWrites = new();
    private readonly ReaderWriterLockSlim _indexLock = new(LockRecursionPolicy.NoRecursion);
    private readonly Dictionary<string, byte[]> _items = new(StringComparer.Ordinal);
    private readonly SortedSet<string> _orderedKeys = new(StringComparer.Ordinal);
    private FileStream? _wal;

    private MeansLogDb(string rootPath, string syncMode)
    {
        _rootPath = rootPath;
        _walPath = Path.Combine(rootPath, "current.wal");
        _syncMode = syncMode;
    }

    public static async Task<MeansLogDb> OpenAsync(
        string rootPath,
        CancellationToken cancellationToken,
        string syncMode = XlMetaSyncModes.Always)
    {
        Directory.CreateDirectory(rootPath);
        var db = new MeansLogDb(rootPath, syncMode);
        try
        {
            await db.ReplayAsync(cancellationToken);
            // Exclusive share mode is required so a second process fails immediately on Unix and Windows.
            db._wal = new FileStream(db._walPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
            db._wal.Seek(0, SeekOrigin.End);
            return db;
        }
        catch (IOException ex) when (!cancellationToken.IsCancellationRequested)
        {
            await db.DisposeAsync();
            throw new IOException(
                $"Failed to open metadata WAL at '{db._walPath}'. Another Means process may already be using '{rootPath}'. Each node needs its own local storage directory.",
                ex);
        }
        catch
        {
            await db.DisposeAsync();
            throw;
        }
    }

    public ValueTask DisposeAsync()
    {
        _wal?.Dispose();
        _indexLock.Dispose();
        _writeLock.Dispose();
        return ValueTask.CompletedTask;
    }

    public Task<byte[]?> GetAsync(string key, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _indexLock.EnterReadLock();
        try
        {
            return Task.FromResult(_items.TryGetValue(key, out var value) ? value.ToArray() : null);
        }
        finally
        {
            _indexLock.ExitReadLock();
        }
    }

    public Task<T?> GetJsonAsync<T>(string key, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        byte[]? bytes;
        _indexLock.EnterReadLock();
        try
        {
            _items.TryGetValue(key, out bytes);
        }
        finally
        {
            _indexLock.ExitReadLock();
        }

        return Task.FromResult(bytes is null ? default : JsonSerializer.Deserialize(bytes, XlJson.TypeInfo<T>()));
    }

    public async Task PutJsonAsync<T>(string key, T value, CancellationToken cancellationToken)
    {
        await PutBatchAsync([new LogDbMutation(key, JsonSerializer.SerializeToUtf8Bytes(value, XlJson.TypeInfo<T>()), false)], cancellationToken);
    }

    public async Task PutBatchAsync(IReadOnlyList<LogDbMutation> mutations, CancellationToken cancellationToken)
    {
        if (mutations.Count == 0)
        {
            return;
        }

        var pending = new PendingWrite(mutations);
        _pendingWrites.Enqueue(pending);

        await _writeLock.WaitAsync(cancellationToken);
        try
        {
            // Another writer may have already flushed our batch in its group commit.
            if (pending.Completion.Task.IsCompleted)
            {
                await pending.Completion.Task;
                return;
            }

            var batch = new List<PendingWrite>(8);
            var totalMutations = 0;
            while (batch.Count < 256 && _pendingWrites.TryDequeue(out var item))
            {
                batch.Add(item);
                totalMutations += item.Mutations.Count;
            }

            if (batch.Count == 0)
            {
                return;
            }

            try
            {
                var allMutations = batch.Count == 1
                    ? batch[0].Mutations
                    : FlattenMutations(batch, totalMutations);

                var frame = EncodeFrame(allMutations);
                await _wal!.WriteAsync(frame, cancellationToken);
                if (string.Equals(_syncMode, XlMetaSyncModes.Always, StringComparison.OrdinalIgnoreCase))
                {
                    await _wal.FlushAsync(cancellationToken);
                    _wal.Flush(flushToDisk: true);
                }
                else if (string.Equals(_syncMode, XlMetaSyncModes.Batch, StringComparison.OrdinalIgnoreCase))
                {
                    await _wal.FlushAsync(cancellationToken);
                }

                _indexLock.EnterWriteLock();
                try
                {
                    Apply(allMutations);
                }
                finally
                {
                    _indexLock.ExitWriteLock();
                }

                foreach (var item in batch)
                {
                    item.Completion.TrySetResult();
                }
            }
            catch (Exception ex)
            {
                foreach (var item in batch)
                {
                    item.Completion.TrySetException(ex);
                }

                throw;
            }
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task<bool> CompactIfNeededAsync(long minWalBytes, CancellationToken cancellationToken)
    {
        if (GetStats().WalBytes < minWalBytes)
        {
            return false;
        }

        await CompactAsync(cancellationToken);
        return true;
    }

    private static LogDbMutation[] FlattenMutations(List<PendingWrite> batch, int totalMutations)
    {
        var result = new LogDbMutation[totalMutations];
        var index = 0;
        foreach (var item in batch)
        {
            foreach (var mutation in item.Mutations)
            {
                result[index++] = mutation;
            }
        }

        return result;
    }

    private static ReadOnlyMemory<byte> EncodeFrame(IReadOnlyList<LogDbMutation> mutations)
    {
        var writer = new ArrayBufferWriter<byte>(256);
        var headerSpan = writer.GetSpan(12);
        writer.Advance(12);

        WriteInt32(writer, mutations.Count);
        foreach (var mutation in mutations)
        {
            var keyByteCount = Encoding.UTF8.GetByteCount(mutation.Key);
            WriteInt32(writer, keyByteCount);
            var keySpan = writer.GetSpan(keyByteCount);
            Encoding.UTF8.GetBytes(mutation.Key, keySpan);
            writer.Advance(keyByteCount);

            var flagSpan = writer.GetSpan(1);
            flagSpan[0] = mutation.Delete ? (byte)1 : (byte)0;
            writer.Advance(1);

            if (mutation.Value is null)
            {
                WriteInt32(writer, -1);
                continue;
            }

            WriteInt32(writer, mutation.Value.Length);
            writer.Write(mutation.Value);
        }

        var written = writer.WrittenSpan;
        var payloadLength = written.Length - 12;
        var crc = Crc32(written[12..]);
        var fullSpan = System.Runtime.InteropServices.MemoryMarshal.AsMemory(writer.WrittenMemory).Span;
        BinaryPrimitives.WriteUInt32LittleEndian(fullSpan[..4], BinaryMagic);
        BinaryPrimitives.WriteInt32LittleEndian(fullSpan.Slice(4, 4), payloadLength);
        BinaryPrimitives.WriteUInt32LittleEndian(fullSpan.Slice(8, 4), crc);
        return writer.WrittenMemory;
    }

    private static void WriteInt32(ArrayBufferWriter<byte> writer, int value)
    {
        var span = writer.GetSpan(4);
        BinaryPrimitives.WriteInt32LittleEndian(span, value);
        writer.Advance(4);
    }

    private sealed class PendingWrite(IReadOnlyList<LogDbMutation> mutations)
    {
        public IReadOnlyList<LogDbMutation> Mutations { get; } = mutations;
        public TaskCompletionSource Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    public LogDbStats GetStats()
    {
        _indexLock.EnterReadLock();
        try
        {
            return new LogDbStats(
                _syncMode,
                _orderedKeys.Count,
                File.Exists(_walPath) ? new FileInfo(_walPath).Length : 0);
        }
        finally
        {
            _indexLock.ExitReadLock();
        }
    }

    public async Task<IReadOnlyList<KeyValuePair<string, byte[]>>> ScanAllPrefixAsync(string prefix, CancellationToken cancellationToken)
    {
        const int pageSize = 10_000;
        var all = new List<KeyValuePair<string, byte[]>>();
        string? afterKey = null;
        while (true)
        {
            var page = await ScanPrefixAsync(prefix, pageSize, afterKey, cancellationToken);
            if (page.Count == 0)
            {
                break;
            }

            all.AddRange(page);
            if (page.Count < pageSize)
            {
                break;
            }

            afterKey = page[^1].Key;
        }

        return all;
    }

    public Task<IReadOnlyList<KeyValuePair<string, byte[]>>> ScanPrefixAsync(string prefix, int limit, string? afterKey, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var boundedLimit = Math.Clamp(limit, 1, 100_000);
        _indexLock.EnterReadLock();
        try
        {
            var results = new List<KeyValuePair<string, byte[]>>(Math.Min(boundedLimit, 1024));
            var startKey = afterKey is not null && string.CompareOrdinal(afterKey, prefix) > 0 ? afterKey : prefix;
            var endKey = PrefixUpperBound(prefix);
            if (string.CompareOrdinal(startKey, endKey) > 0)
            {
                return Task.FromResult<IReadOnlyList<KeyValuePair<string, byte[]>>>(results);
            }

            foreach (var key in _orderedKeys.GetViewBetween(startKey, endKey))
            {
                if (afterKey is not null && string.CompareOrdinal(key, afterKey) <= 0)
                {
                    continue;
                }

                if (!key.StartsWith(prefix, StringComparison.Ordinal))
                {
                    break;
                }

                if (_items.TryGetValue(key, out var value))
                {
                    results.Add(new KeyValuePair<string, byte[]>(key, value));
                }

                if (results.Count >= boundedLimit)
                {
                    break;
                }
            }

            return Task.FromResult<IReadOnlyList<KeyValuePair<string, byte[]>>>(results);
        }
        finally
        {
            _indexLock.ExitReadLock();
        }
    }

    public async Task<MetadataSnapshotInfo> CreateSnapshotAsync(string snapshotPath, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(snapshotPath)!);
        await _writeLock.WaitAsync(cancellationToken);
        try
        {
            var temp = snapshotPath + ".tmp";
            await using (var output = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None, 128 * 1024, FileOptions.Asynchronous))
            {
                List<LogDbRecord> records;
                _indexLock.EnterReadLock();
                try
                {
                    records = _orderedKeys
                        .Select(key => new LogDbRecord(key, false, Convert.ToBase64String(_items[key])))
                        .ToList();
                }
                finally
                {
                    _indexLock.ExitReadLock();
                }

                await JsonSerializer.SerializeAsync(output, records, LogDbJsonTypeInfo<List<LogDbRecord>>(), cancellationToken);
            }

            File.Move(temp, snapshotPath, overwrite: true);
            var file = new FileInfo(snapshotPath);
            return new MetadataSnapshotInfo(snapshotPath, file.Length, DateTimeOffset.UtcNow);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task RestoreSnapshotAsync(string snapshotPath, CancellationToken cancellationToken)
    {
        await _writeLock.WaitAsync(cancellationToken);
        try
        {
            await using var input = new FileStream(snapshotPath, FileMode.Open, FileAccess.Read, FileShare.Read, 128 * 1024, FileOptions.Asynchronous);
            var records = await JsonSerializer.DeserializeAsync(input, LogDbJsonTypeInfo<List<LogDbRecord>>(), cancellationToken) ?? [];
            _indexLock.EnterWriteLock();
            try
            {
                _items.Clear();
                _orderedKeys.Clear();
                foreach (var record in records.Where(record => !record.Delete && record.Value is not null))
                {
                    _items[record.Key] = Convert.FromBase64String(record.Value!);
                    _orderedKeys.Add(record.Key);
                }

            }
            finally
            {
                _indexLock.ExitWriteLock();
            }

            var mutations = new List<LogDbMutation>(_items.Count);
            _indexLock.EnterReadLock();
            try
            {
                foreach (var key in _orderedKeys)
                {
                    if (_items.TryGetValue(key, out var val))
                    {
                        mutations.Add(new LogDbMutation(key, val, false));
                    }
                }
            }
            finally
            {
                _indexLock.ExitReadLock();
            }

            await RewriteWalLockedAsync(mutations, cancellationToken);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task CompactAsync(CancellationToken cancellationToken)
    {
        await _writeLock.WaitAsync(cancellationToken);
        try
        {
            var mutations = new List<LogDbMutation>();
            _indexLock.EnterReadLock();
            try
            {
                foreach (var key in _orderedKeys)
                {
                    if (_items.TryGetValue(key, out var val))
                    {
                        mutations.Add(new LogDbMutation(key, val, false));
                    }
                }
            }
            finally
            {
                _indexLock.ExitReadLock();
            }

            await RewriteWalLockedAsync(mutations, cancellationToken);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private async Task RewriteWalLockedAsync(IReadOnlyList<LogDbMutation> mutations, CancellationToken cancellationToken)
    {
        var tempWalPath = _walPath + ".tmp";
        await using (var tempWal = new FileStream(tempWalPath, FileMode.Create, FileAccess.Write, FileShare.None, 128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan))
        {
            const int batchSize = 512;
            for (var i = 0; i < mutations.Count; i += batchSize)
            {
                var count = Math.Min(batchSize, mutations.Count - i);
                var slice = new LogDbMutation[count];
                for (var j = 0; j < count; j++)
                {
                    slice[j] = mutations[i + j];
                }

                var payload = EncodeMutations(slice);
                var header = new byte[12];
                BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(0, 4), BinaryMagic);
                BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(4, 4), payload.Length);
                BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(8, 4), Crc32(payload));
                await tempWal.WriteAsync(header, cancellationToken);
                await tempWal.WriteAsync(payload, cancellationToken);
            }

            await tempWal.FlushAsync(cancellationToken);
            tempWal.Flush(flushToDisk: true);
        }

        _wal?.Dispose();
        _wal = null;
        File.Move(tempWalPath, _walPath, overwrite: true);
        _wal = new FileStream(_walPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        _wal.Seek(0, SeekOrigin.End);
    }

    private async Task ReplayAsync(CancellationToken cancellationToken)
    {
        if (!File.Exists(_walPath))
        {
            return;
        }

        var validLength = 0L;
        await using var input = new FileStream(_walPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var header = new byte[12];
            var read = await ReadExactOrPartialAsync(input, header, cancellationToken);
            if (read == 0)
            {
                break;
            }

            if (read != header.Length)
            {
                break;
            }

            var magic = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(0, 4));
            if (magic != Magic && magic != BinaryMagic)
            {
                break;
            }

            var length = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(4, 4));
            var expectedCrc = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(8, 4));
            if (length <= 0 || length > 32 * 1024 * 1024)
            {
                break;
            }

            var payload = new byte[length];
            read = await ReadExactOrPartialAsync(input, payload, cancellationToken);
            if (read != length || Crc32(payload) != expectedCrc)
            {
                break;
            }

            LogDbMutation[] mutations;
            try
            {
                mutations = magic == BinaryMagic
                    ? DecodeMutations(payload)
                    : (JsonSerializer.Deserialize(payload, LogDbJsonTypeInfo<LogDbRecord[]>()) ?? [])
                        .Select(record => new LogDbMutation(
                            record.Key,
                            record.Value is null ? null : Convert.FromBase64String(record.Value),
                            record.Delete))
                        .ToArray();
            }
            catch
            {
                break;
            }

            Apply(mutations);
            validLength = input.Position;
        }

        input.Close();
        using var truncate = new FileStream(_walPath, FileMode.Open, FileAccess.Write, FileShare.None);
        truncate.SetLength(validLength);
    }

    private void Apply(IReadOnlyList<LogDbMutation> mutations)
    {
        foreach (var mutation in mutations)
        {
            if (mutation.Delete)
            {
                if (_items.Remove(mutation.Key))
                {
                    RemoveOrderedKey(mutation.Key);
                }
            }
            else if (mutation.Value is not null)
            {
                if (!_items.ContainsKey(mutation.Key))
                {
                    InsertOrderedKey(mutation.Key);
                }

                _items[mutation.Key] = mutation.Value.ToArray();
            }
        }
    }

    private static async Task<int> ReadExactOrPartialAsync(Stream stream, byte[] buffer, CancellationToken cancellationToken)
    {
        var totalRead = 0;
        while (totalRead < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(totalRead, buffer.Length - totalRead), cancellationToken);
            if (read == 0)
            {
                break;
            }

            totalRead += read;
        }

        return totalRead;
    }

    private static readonly uint[] Crc32Table = BuildCrc32Table();

    private static uint[] BuildCrc32Table()
    {
        var table = new uint[256];
        for (uint i = 0; i < 256; i++)
        {
            var c = i;
            for (var j = 0; j < 8; j++)
            {
                c = (c & 1) == 1 ? (c >> 1) ^ 0xedb88320u : c >> 1;
            }

            table[i] = c;
        }

        return table;
    }

    private static uint Crc32(ReadOnlySpan<byte> bytes)
    {
        var crc = 0xffffffffu;
        foreach (var b in bytes)
        {
            crc = (crc >> 8) ^ Crc32Table[(crc ^ b) & 0xff];
        }

        return ~crc;
    }

    private void InsertOrderedKey(string key)
    {
        _orderedKeys.Add(key);
    }

    private void RemoveOrderedKey(string key)
    {
        _orderedKeys.Remove(key);
    }

    private static string PrefixUpperBound(string prefix)
    {
        return prefix + '\uffff';
    }

    private static byte[] EncodeMutations(IReadOnlyList<LogDbMutation> mutations)
    {
        using var output = new MemoryStream();
        WriteInt32(output, mutations.Count);
        foreach (var mutation in mutations)
        {
            var keyBytes = Encoding.UTF8.GetBytes(mutation.Key);
            WriteInt32(output, keyBytes.Length);
            output.Write(keyBytes);
            output.WriteByte(mutation.Delete ? (byte)1 : (byte)0);
            if (mutation.Value is null)
            {
                WriteInt32(output, -1);
                continue;
            }

            WriteInt32(output, mutation.Value.Length);
            output.Write(mutation.Value);
        }

        return output.ToArray();
    }

    private static LogDbMutation[] DecodeMutations(byte[] payload)
    {
        var offset = 0;
        var count = ReadInt32(payload, ref offset);
        if (count < 0 || count > 1_000_000)
        {
            throw new InvalidDataException("LogDb WAL record count is invalid.");
        }

        var mutations = new LogDbMutation[count];
        for (var i = 0; i < count; i++)
        {
            var keyLength = ReadInt32(payload, ref offset);
            if (keyLength <= 0 || keyLength > payload.Length - offset)
            {
                throw new InvalidDataException("LogDb WAL key length is invalid.");
            }

            var key = Encoding.UTF8.GetString(payload, offset, keyLength);
            offset += keyLength;
            if (offset >= payload.Length)
            {
                throw new InvalidDataException("LogDb WAL delete flag is missing.");
            }

            var delete = payload[offset++] != 0;
            var valueLength = ReadInt32(payload, ref offset);
            byte[]? value = null;
            if (valueLength >= 0)
            {
                if (valueLength > payload.Length - offset)
                {
                    throw new InvalidDataException("LogDb WAL value length is invalid.");
                }

                value = payload.AsSpan(offset, valueLength).ToArray();
                offset += valueLength;
            }

            mutations[i] = new LogDbMutation(key, value, delete);
        }

        if (offset != payload.Length)
        {
            throw new InvalidDataException("LogDb WAL payload has trailing bytes.");
        }

        return mutations;
    }

    private static void WriteInt32(Stream output, int value)
    {
        Span<byte> buffer = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(buffer, value);
        output.Write(buffer);
    }

    private static int ReadInt32(byte[] payload, ref int offset)
    {
        if (payload.Length - offset < 4)
        {
            throw new InvalidDataException("LogDb WAL integer is truncated.");
        }

        var value = BinaryPrimitives.ReadInt32LittleEndian(payload.AsSpan(offset, 4));
        offset += 4;
        return value;
    }

    private static JsonTypeInfo<T> LogDbJsonTypeInfo<T>()
    {
        return LogDbJsonContext.Default.GetTypeInfo(typeof(T)) as JsonTypeInfo<T>
            ?? throw new InvalidOperationException($"JSON metadata for {typeof(T).FullName} is not registered.");
    }

    private sealed record LogDbRecord(string Key, bool Delete, string? Value);

    [JsonSerializable(typeof(List<LogDbRecord>))]
    [JsonSerializable(typeof(LogDbRecord[]))]
    private sealed partial class LogDbJsonContext : JsonSerializerContext;
}

public sealed record LogDbMutation(string Key, byte[]? Value, bool Delete);

public sealed record LogDbStats(string SyncMode, int KeyCount, long WalBytes);
