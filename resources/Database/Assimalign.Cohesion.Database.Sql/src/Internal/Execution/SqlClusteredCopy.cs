using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Indexing;
using Assimalign.Cohesion.Database.Indexing.Internal;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Sql.Internal;

// Input to one unpublished main tree. A sorted prefix needs only bounded lookahead.
// After the first inversion, every collection is sorted independently of earlier ones.
[DebuggerDisplay("Clustered copy, {_count} rows")]
[DebuggerTypeProxy(typeof(DebugView))]
internal sealed class SqlClusteredCopy : IDisposable
{
    private const int chunk = IndexBuildLoop.ChunkSize;
    private const int stampBytes = 2 * sizeof(ulong);
    private const int sortHeader = 16;
    private const int entryBytes = 24;
    private const int arrayHeader = 24;
    private const int firstBatch = 4096;
    private const int pageBytes = StorageTempSpace.PageSize;
    private static readonly int _maxRecord = sortHeader + stampBytes + BTreeIndex.MaxPayloadLength(0);
    private readonly SqlStorage _storage;
    private readonly SqlCatalogTable _table;
    private readonly BTreeIndex _tree;
    private readonly SqlStatementContext _statement;
    private readonly long _budget;
    private readonly long _limit;
    private readonly SqlDatabaseEngine? _engine;
    private readonly CancellationToken _token;
    private Entry[] _entries = [];
    private int _count;
    private bool _ordered = true;
    private int _orderedBatch = firstBatch;
    private long _reserved;
    private StorageTempStatement? _files;
    private StorageTempSorter? _sorter;
    private byte[] _value = [];
    private long _quota;
    private long _runBytes;
    private int _arenaUsed;
    private int _widest;

    internal SqlClusteredCopy(SqlStorage storage, SqlCatalogTable table, BTreeIndex tree,
        SqlStatementContext statement, long budget, SqlDatabaseEngine? engine, CancellationToken token)
    {
        _storage = storage;
        _table = table;
        _tree = tree;
        _statement = statement;
        _budget = budget;
        _limit = Math.Min(budget / 2, 128L << 20);
        _engine = engine;
        _token = token;
    }

    private readonly record struct Entry(byte[] Image, ulong Number, TransactionSequence Writer)
    {
        internal IndexKey Key => SqlRowVersions.ClusteringKey(Image);
        internal ReadOnlyMemory<byte> Payload => Image.AsMemory(SqlRowVersions.HeaderSize + Key.Length);
    }

    private long Free => _statement.Metrics.RemainingHashMemory(_budget, 0);

    private void Reserve(long bytes)
    {
        _statement.Metrics.ReserveHashMemory(bytes, _budget);
        _reserved += bytes;
    }

    private void Release(long bytes)
    {
        _statement.Metrics.ReleaseHashMemory(bytes);
        _reserved -= bytes;
    }

    internal async ValueTask AddAsync(byte[] image, ulong number, TransactionSequence writer, long rowBytes)
    {
        long bytes = ArrayBytes(image.Length);
        var key = SqlRowVersions.ClusteringKey(image);
        if (_ordered && _count != 0 && key.Encoded.Span.SequenceCompareTo(_entries[_count - 1].Key.Encoded.Span) < 0)
        {
            // A short increasing prefix can span the entire key space. Keeping the first
            // bounded piece with the suffix avoids turning every insert into an interior
            // split. Once order is established, keep only the next apply bracket.
            _ordered = false;
        }
        bool staged = SqlRowVersions.IsStaged(image);
        long conversion = rowBytes + bytes;
        if (staged) { conversion += ArrayBytes(new SqlStagedRow(image).Record.Length); }
        if (conversion > Free || _ordered && (_count == _orderedBatch || _count > 0 && !Fits(bytes)))
        {
            await FlushAsync().ConfigureAwait(false);
            _orderedBatch = chunk;
        }

        // The conversion and staged bytes live only until the compact image can take their place.
        Reserve(conversion);
        if (staged) { image = await StoreValuesAsync(image, key, writer).ConfigureAwait(false); }
        Release(conversion);
        bytes = ArrayBytes(image.Length);
        var entry = new Entry(image, number, writer);
        if (!_ordered && _sorter is null && _count > 0 && !Fits(bytes))
        {
            Sort();
            if (!TrySpill()) { await WriteMemoryAsync().ConfigureAwait(false); }
        }
        if (_sorter is not null)
        {
            if (CanAppend(entry))
            {
                _sorter.Append(entry.Key.Encoded.Span, Value(entry).Span, _token);
                return;
            }
            await FlushAsync().ConfigureAwait(false);
        }
        if (_entries.Length == _count)
        {
            int capacity = _count == 0 ? (int)Math.Clamp((Free - bytes - arrayHeader) / entryBytes, 1, chunk) : _count * 2;
            Reserve(arrayHeader + (long)entryBytes * capacity);
            Array.Resize(ref _entries, capacity);
            if (_count > 0) { Release(arrayHeader + (long)entryBytes * _count); }
        }
        Reserve(bytes);
        _entries[_count++] = entry;
        _runBytes += FramedBytes(entry) + sizeof(int);
        _widest = Math.Max(_widest, FramedBytes(entry));
    }

    private async ValueTask<byte[]> StoreValuesAsync(byte[] image, IndexKey key, TransactionSequence writer)
    {
        int length = await _statement.Coordinator.ApplyStatementAsync(_statement.Transaction,
            bracket => new ValueTask<int>(_storage.StoreLargeValues(bracket, _table.ObjectId, image, writer, null)),
            durable: false, _token).ConfigureAwait(false);
        _storage.ConfirmPendingCommits();
        byte[] compact = image.AsSpan(0, length).ToArray();
        SqlRowVersions.WriteKey(compact, key, staged: false);
        return compact;
    }

    private bool Fits(long bytes)
    {
        if (_count < _entries.Length) { return _reserved + bytes <= _limit && bytes <= Free; }
        long added = (long)entryBytes * _count;
        return _reserved + bytes + added <= _limit && arrayHeader + 2 * added + bytes <= Free;
    }

    private static long ArrayBytes(int length) => ((long)arrayHeader + length + 7) & ~7L;

    private static int FramedBytes(Entry entry)
        => sortHeader + stampBytes + entry.Image.Length - SqlRowVersions.HeaderSize;

    // Storage frames a record with a four-byte length and reserves whole pages, including
    // each run's tail. Up to the final fan-in, reading the sorted rows needs no output run.
    private static long Pages(long bytes)
    {
        const int payload = pageBytes - 32;
        return (bytes + payload - 1) / payload * pageBytes;
    }

    private bool CanAppend(Entry entry)
    {
        var sorter = _sorter!;
        int size = FramedBytes(entry);
        _widest = Math.Max(_widest, size);
        // StorageTempSorter uses four fifths of its workspace for records. Even the
        // shortest row consumes more than four times its four-byte offset.
        long arena = (sorter.MemoryGrant - 32768) * 4 / 5 & ~3L;
        bool flush = _arenaUsed + size > arena;
        long runs = sorter.RunsCreated + (flush ? 2 : 1);
        long required = _files!.PhysicalBytes;
        if (flush)
        {
            required += Pages(_runBytes);
            _arenaUsed = 0;
            _runBytes = 0;
        }
        _arenaUsed += size;
        _runBytes += size + sizeof(int);
        required += Pages(_runBytes);
        int final = _widest > sorter.MemoryGrant / 64 ? Math.Min(8, sorter.FanIn) : sorter.FanIn;
        return required <= (runs > final ? _quota / 2 : _quota);
    }

    internal static bool SpaceUnavailable(StorageTempException failure) => failure.Code is
        StorageTempException.EngineQuotaCode or StorageTempException.StatementQuotaCode or
        StorageTempException.FreeSpaceCode or StorageTempException.UnavailableCode;

    private bool TrySpill()
    {
        if (_engine?.TempSpace is not { } space) { return false; }
        _quota = Math.Min(space.EngineQuota, _engine.StatementTempSpaceQuota);
        long grant = _limit - ArrayBytes(_maxRecord);
        if (grant < 65536 || Pages(_runBytes) > _quota || Free < pageBytes + ArrayBytes(_maxRecord)) { return false; }
        _files ??= space.CreateStatement(_quota);
        Reserve(pageBytes + ArrayBytes(_maxRecord));
        _value = new byte[_maxRecord];
        try
        {
            _sorter = StorageTempSorter.CreateWithSortedPrefix(_files, grant, _maxRecord, Drain(), 64, _token);
        }
        catch (StorageTempException failure) when (_count != 0 && SpaceUnavailable(failure))
        {
            // A failed prefix write still has every row in memory.
            _value = [];
            Release(pageBytes + ArrayBytes(_maxRecord));
            return false;
        }
        Reserve(grant);
        _runBytes = 0;
        _arenaUsed = 0;
        return true;
    }

    private IEnumerable<(ReadOnlyMemory<byte>, ReadOnlyMemory<byte>)> Drain()
    {
        for (int i = 0; i < _count; i++)
        {
            var entry = _entries[i];
            yield return (entry.Key.Encoded, Value(entry));
        }
        _entries = [];
        _count = 0;
        Release(_reserved - ArrayBytes(_maxRecord));
    }

    private ReadOnlyMemory<byte> Value(Entry entry)
    {
        BinaryPrimitives.WriteUInt64LittleEndian(_value, entry.Number);
        BinaryPrimitives.WriteUInt64LittleEndian(_value.AsSpan(sizeof(ulong)), entry.Writer.Value);
        var payload = entry.Payload;
        payload.CopyTo(_value.AsMemory(stampBytes));
        return _value.AsMemory(0, stampBytes + payload.Length);
    }

    private void Sort()
    {
        _token.ThrowIfCancellationRequested();
        try
        {
            _entries.AsSpan(0, _count).Sort((left, right) =>
            {
                _token.ThrowIfCancellationRequested();
                int order = left.Key.Encoded.Span.SequenceCompareTo(right.Key.Encoded.Span);
                return order != 0 ? order : left.Number.CompareTo(right.Number);
            });
        }
        catch (InvalidOperationException) when (_token.IsCancellationRequested)
        { throw new OperationCanceledException(_token); }
    }

    internal ValueTask FinishAsync() => FlushAsync();

    private async ValueTask FlushAsync()
    {
        if (_sorter is not null)
        {
            await WriteSortedAsync().ConfigureAwait(false);
        }
        else if (_count != 0)
        {
            if (!_ordered) { Sort(); }
            await WriteMemoryAsync().ConfigureAwait(false);
        }
    }

    private async ValueTask WriteMemoryAsync()
    {
        for (int start = 0; start < _count; start += chunk)
        {
            await InsertAsync(_entries, start, Math.Min(chunk, _count - start)).ConfigureAwait(false);
        }
        _entries = [];
        _count = 0;
        _runBytes = 0;
        _widest = 0;
        Release(_reserved);
    }

    private async ValueTask WriteSortedAsync()
    {
        using var sorter = _sorter!;
        using var reader = sorter.Complete(_token);
        SqlSortSpillMetrics.AddSort(_statement.Metrics, sorter);
        SqlSortSpillMetrics.Refresh(_statement.Metrics, _files!);
        _sorter = null;
        _value = [];
        Release(_reserved);
        Reserve(reader.BufferBytes);
        // A reader reuses the current run head. Copy a bracket outside apply so merge
        // comparisons and page reads do not hold up writers to unrelated tables.
        int capacity = (int)Math.Min(chunk, (Free - arrayHeader) / (entryBytes + ArrayBytes(_widest)));
        Reserve(arrayHeader + capacity * (entryBytes + ArrayBytes(_widest)));
        var entries = new Entry[capacity];
        int count = 0;
        while (reader.MoveNext(_token))
        {
            var key = new IndexKey(reader.Key);
            var value = reader.Value;
            var image = new byte[SqlRowVersions.HeaderSize + key.Length + value.Length - stampBytes];
            SqlRowVersions.WriteKey(image, key, staged: false);
            value[stampBytes..].CopyTo(image.AsMemory(SqlRowVersions.HeaderSize + key.Length));
            entries[count++] = new Entry(image, BinaryPrimitives.ReadUInt64LittleEndian(value.Span),
                new TransactionSequence(BinaryPrimitives.ReadUInt64LittleEndian(value.Span[sizeof(ulong)..])));
            if (count != capacity) { continue; }
            await InsertAsync(entries, 0, count).ConfigureAwait(false);
            count = 0;
        }
        if (count > 0) { await InsertAsync(entries, 0, count).ConfigureAwait(false); }
        _runBytes = 0;
        _widest = 0;
        Release(_reserved);
    }

    private async ValueTask InsertAsync(Entry[] entries, int start, int count)
    {
        await _statement.Coordinator.ApplyStatementAsync(_statement.Transaction, async bracket =>
        {
            for (int i = start; i < start + count; i++)
            {
                _token.ThrowIfCancellationRequested();
                var entry = entries[i];
                await _tree.InsertVersionAsync(bracket, entry.Key, entry.Number, entry.Writer,
                    TransactionSequence.None, entry.Payload, _token).ConfigureAwait(false);
            }
            return true;
        }, durable: false, _token).ConfigureAwait(false);
        _storage.ConfirmPendingCommits();
    }

    public void Dispose()
    {
        Release(_reserved);
        if (_files is null) { return; }
        if (_sorter is not null) { SqlSortSpillMetrics.Record(_statement.Metrics, _files, _sorter); }
        try { _files.Dispose(); }
        catch (AggregateException) { } // Storage counts failed closes independently.
    }

    private sealed class DebugView
    {
        public DebugView(SqlClusteredCopy copy) { _ = copy; }
    }
}
