using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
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
    private readonly Dictionary<string, byte[]> _items = [with(comparer: StringComparer.Ordinal)];
    private readonly SortedSet<string> _orderedKeys = [with(comparer: StringComparer.Ordinal)];
    private readonly ConcurrentDictionary<string, CachedJsonEntry> _parsedCache = new(StringComparer.Ordinal);
    private FileStream? _wal;

    internal Func<IReadOnlyList<LogDbMutation>, CancellationToken, Task<bool>>? MutationInterceptor { get; set; }

    private readonly record struct CachedJsonEntry(byte[] Source, object? Value);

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

    public bool ContainsKey(string key)
    {
        _indexLock.EnterReadLock();
        try
        {
            return _items.ContainsKey(key);
        }
        finally
        {
            _indexLock.ExitReadLock();
        }
    }

    public bool HasPrefix(string prefix)
    {
        _indexLock.EnterReadLock();
        try
        {
            foreach (var key in _orderedKeys.GetViewBetween(prefix, PrefixUpperBound(prefix)))
            {
                if (key.StartsWith(prefix, StringComparison.Ordinal))
                {
                    return true;
                }

                break;
            }

            return false;
        }
        finally
        {
            _indexLock.ExitReadLock();
        }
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

        if (bytes is null)
        {
            return Task.FromResult<T?>(default);
        }

        if (_parsedCache.TryGetValue(key, out var cached)
            && ReferenceEquals(cached.Source, bytes)
            && (cached.Value is T typed || cached.Value is null))
        {
            return Task.FromResult(cached.Value is T hit ? hit : default);
        }

        var deserialized = JsonSerializer.Deserialize(bytes, XlJson.TypeInfo<T>());
        _parsedCache[key] = new CachedJsonEntry(bytes, deserialized);
        return Task.FromResult(deserialized);
    }

    public async Task PutJsonAsync<T>(string key, T value, CancellationToken cancellationToken)
    {
        await PutBatchAsync([new LogDbPut(key, JsonSerializer.SerializeToUtf8Bytes(value, XlJson.TypeInfo<T>()))], cancellationToken);
    }

    public async Task PutBatchAsync(IReadOnlyList<LogDbMutation> mutations, CancellationToken cancellationToken)
    {
        if (mutations.Count == 0)
        {
            return;
        }

        var interceptor = MutationInterceptor;
        if (interceptor is not null && await interceptor(mutations, cancellationToken))
        {
            return;
        }

        await PutBatchRawAsync(mutations, cancellationToken);
    }

    public async Task PutBatchRawAsync(IReadOnlyList<LogDbMutation> mutations, CancellationToken cancellationToken)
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

            List<PendingWrite> batch = [with(capacity: 8)];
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
        _ = writer.GetSpan(12);
        writer.Advance(12);

        WriteInt32(writer, mutations.Count);
        foreach (var mutation in mutations)
        {
            switch (mutation)
            {
                case LogDbPut put:
                    WriteMutationHeader(writer, put.Key, isDelete: false);
                    WriteInt32(writer, put.Value.Length);
                    writer.Write(put.Value);
                    break;
                case LogDbDelete delete:
                    WriteMutationHeader(writer, delete.Key, isDelete: true);
                    WriteInt32(writer, -1);
                    break;
                case null:
                    throw new InvalidOperationException("LogDbMutation has no value.");
            }
        }

        var written = writer.WrittenSpan;
        var payloadLength = written.Length - 12;
        var crc = Crc32(written[12..]);
        var fullSpan = MemoryMarshal.AsMemory(writer.WrittenMemory).Span;
        BinaryPrimitives.WriteUInt32LittleEndian(fullSpan[..4], BinaryMagic);
        BinaryPrimitives.WriteInt32LittleEndian(fullSpan.Slice(4, 4), payloadLength);
        BinaryPrimitives.WriteUInt32LittleEndian(fullSpan.Slice(8, 4), crc);
        return writer.WrittenMemory;
    }

    private static void WriteMutationHeader(ArrayBufferWriter<byte> writer, string key, bool isDelete)
    {
        var keyByteCount = Encoding.UTF8.GetByteCount(key);
        WriteInt32(writer, keyByteCount);
        var keySpan = writer.GetSpan(keyByteCount);
        Encoding.UTF8.GetBytes(key, keySpan);
        writer.Advance(keyByteCount);

        var flagSpan = writer.GetSpan(1);
        flagSpan[0] = isDelete ? (byte)1 : (byte)0;
        writer.Advance(1);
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
        List<KeyValuePair<string, byte[]>> all = [];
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
            List<KeyValuePair<string, byte[]>> results = [with(capacity: Math.Min(boundedLimit, 1024))];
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

    public Task<IReadOnlyList<KeyValuePair<string, T>>> ScanPrefixJsonAsync<T>(string prefix, int limit, string? afterKey, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var boundedLimit = Math.Clamp(limit, 1, 100_000);
        List<KeyValuePair<string, byte[]>> raw;
        _indexLock.EnterReadLock();
        try
        {
            raw = [with(capacity: Math.Min(boundedLimit, 1024))];
            var startKey = afterKey is not null && string.CompareOrdinal(afterKey, prefix) > 0 ? afterKey : prefix;
            var endKey = PrefixUpperBound(prefix);
            if (string.CompareOrdinal(startKey, endKey) > 0)
            {
                return Task.FromResult<IReadOnlyList<KeyValuePair<string, T>>>([]);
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
                    raw.Add(new KeyValuePair<string, byte[]>(key, value));
                }

                if (raw.Count >= boundedLimit)
                {
                    break;
                }
            }
        }
        finally
        {
            _indexLock.ExitReadLock();
        }

        if (raw.Count == 0)
        {
            return Task.FromResult<IReadOnlyList<KeyValuePair<string, T>>>([]);
        }

        var typeInfo = XlJson.TypeInfo<T>();
        List<KeyValuePair<string, T>> decoded = [with(capacity: raw.Count)];
        foreach (var entry in raw)
        {
            T? item;
            if (_parsedCache.TryGetValue(entry.Key, out var cached)
                && ReferenceEquals(cached.Source, entry.Value)
                && cached.Value is T typed)
            {
                item = typed;
            }
            else
            {
                item = JsonSerializer.Deserialize(entry.Value, typeInfo);
                if (item is not null)
                {
                    _parsedCache[entry.Key] = new CachedJsonEntry(entry.Value, item);
                }
            }

            if (item is null)
            {
                throw new InvalidOperationException("Stored XlFs metadata is invalid.");
            }

            decoded.Add(new KeyValuePair<string, T>(entry.Key, item));
        }

        return Task.FromResult<IReadOnlyList<KeyValuePair<string, T>>>(decoded);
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
                _parsedCache.Clear();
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

            List<LogDbMutation> mutations;
            _indexLock.EnterReadLock();
            try
            {
                mutations = [with(capacity: _orderedKeys.Count)];
                foreach (var key in _orderedKeys)
                {
                    if (_items.TryGetValue(key, out var val))
                    {
                        mutations.Add(new LogDbPut(key, val));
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
            List<LogDbMutation> mutations;
            _indexLock.EnterReadLock();
            try
            {
                mutations = [with(capacity: _orderedKeys.Count)];
                foreach (var key in _orderedKeys)
                {
                    if (_items.TryGetValue(key, out var val))
                    {
                        mutations.Add(new LogDbPut(key, val));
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

                var frame = EncodeFrame(slice);
                await tempWal.WriteAsync(frame, cancellationToken);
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
        var hasCorruptTail = false;
        await using var input = new FileStream(_walPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        replayLoop:
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            switch (await ReadWalFrameAsync(input, cancellationToken))
            {
                case WalFrameData data:
                    Apply(data.Mutations);
                    validLength = input.Position;
                    break;
                case WalEndOfFile:
                    break replayLoop;
                case WalCorruptTail:
                case null:
                    hasCorruptTail = true;
                    break replayLoop;
            }
        }

        input.Close();
        if (hasCorruptTail)
        {
            using var truncate = new FileStream(_walPath, FileMode.Open, FileAccess.Write, FileShare.None);
            truncate.SetLength(validLength);
        }
    }

    private static async Task<WalFrameReadResult> ReadWalFrameAsync(Stream input, CancellationToken cancellationToken)
    {
        var header = new byte[12];
        var read = await ReadExactOrPartialAsync(input, header, cancellationToken);
        if (read == 0)
        {
            return new WalEndOfFile();
        }

        if (read != header.Length)
        {
            return new WalCorruptTail();
        }

        var magic = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(0, 4));
        if (magic != Magic && magic != BinaryMagic)
        {
            return new WalCorruptTail();
        }

        var length = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(4, 4));
        var expectedCrc = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(8, 4));
        if (length <= 0 || length > 32 * 1024 * 1024)
        {
            return new WalCorruptTail();
        }

        var payload = new byte[length];
        read = await ReadExactOrPartialAsync(input, payload, cancellationToken);
        if (read != length || Crc32(payload) != expectedCrc)
        {
            return new WalCorruptTail();
        }

        try
        {
            var mutations = magic == BinaryMagic
                ? DecodeMutations(payload)
                : DecodeLegacyJsonMutations(payload);
            return new WalFrameData(mutations);
        }
        catch
        {
            return new WalCorruptTail();
        }
    }

    private static LogDbMutation[] DecodeLegacyJsonMutations(byte[] payload)
    {
        var records = JsonSerializer.Deserialize(payload, LogDbJsonTypeInfo<LogDbRecord[]>()) ?? [];
        List<LogDbMutation> mutations = [with(capacity: records.Length)];
        foreach (var record in records)
        {
            if (record.Delete)
            {
                mutations.Add(new LogDbDelete(record.Key));
            }
            else if (record.Value is not null)
            {
                mutations.Add(new LogDbPut(record.Key, Convert.FromBase64String(record.Value)));
            }
        }

        return [.. mutations];
    }

    private void Apply(IReadOnlyList<LogDbMutation> mutations)
    {
        foreach (var mutation in mutations)
        {
            switch (mutation)
            {
                case LogDbDelete delete:
                    if (_items.Remove(delete.Key))
                    {
                        RemoveOrderedKey(delete.Key);
                    }

                    _parsedCache.TryRemove(delete.Key, out _);
                    break;
                case LogDbPut put:
                    if (!_items.ContainsKey(put.Key))
                    {
                        InsertOrderedKey(put.Key);
                    }

                    _items[put.Key] = put.Value.ToArray();
                    _parsedCache.TryRemove(put.Key, out _);
                    break;
                case null:
                    break;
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

            if (delete)
            {
                mutations[i] = new LogDbDelete(key);
            }
            else if (value is not null)
            {
                mutations[i] = new LogDbPut(key, value);
            }
            else
            {
                throw new InvalidDataException("LogDb WAL put record is missing a value.");
            }
        }

        if (offset != payload.Length)
        {
            throw new InvalidDataException("LogDb WAL payload has trailing bytes.");
        }

        return mutations;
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

    private readonly record struct WalFrameData(LogDbMutation[] Mutations);

    private readonly record struct WalEndOfFile;

    private readonly record struct WalCorruptTail;

    [Union]
    private readonly struct WalFrameReadResult : IUnion
    {
        private readonly byte _tag;
        private readonly LogDbMutation[]? _mutations;

        public WalFrameReadResult(WalFrameData data)
        {
            _tag = 1;
            _mutations = data.Mutations;
        }

        public WalFrameReadResult(WalEndOfFile eof)
        {
            _ = eof;
            _tag = 2;
            _mutations = null;
        }

        public WalFrameReadResult(WalCorruptTail corrupt)
        {
            _ = corrupt;
            _tag = 3;
            _mutations = null;
        }

        public object? Value => _tag switch
        {
            1 => new WalFrameData(_mutations!),
            2 => new WalEndOfFile(),
            3 => new WalCorruptTail(),
            _ => null
        };

        public bool HasValue => _tag != 0;

        public bool TryGetValue(out WalFrameData value)
        {
            value = _tag == 1 ? new WalFrameData(_mutations!) : default;
            return _tag == 1;
        }

        public bool TryGetValue(out WalEndOfFile value)
        {
            value = default;
            return _tag == 2;
        }

        public bool TryGetValue(out WalCorruptTail value)
        {
            value = default;
            return _tag == 3;
        }
    }
}

public readonly record struct LogDbPut(string Key, byte[] Value);

public readonly record struct LogDbDelete(string Key);

[Union]
public readonly struct LogDbMutation : IUnion
{
    private readonly byte _tag;
    private readonly string? _key;
    private readonly byte[]? _value;

    public LogDbMutation(LogDbPut put)
    {
        _tag = 1;
        _key = put.Key;
        _value = put.Value;
    }

    public LogDbMutation(LogDbDelete delete)
    {
        _tag = 2;
        _key = delete.Key;
        _value = null;
    }

    public string Key => _key ?? string.Empty;

    public object? Value => _tag switch
    {
        1 => new LogDbPut(_key!, _value!),
        2 => new LogDbDelete(_key!),
        _ => null
    };

    public bool HasValue => _tag != 0;

    public bool TryGetValue(out LogDbPut value)
    {
        value = _tag == 1 ? new LogDbPut(_key!, _value!) : default;
        return _tag == 1;
    }

    public bool TryGetValue(out LogDbDelete value)
    {
        value = _tag == 2 ? new LogDbDelete(_key!) : default;
        return _tag == 2;
    }
}

public sealed record LogDbStats(string SyncMode, int KeyCount, long WalBytes);
