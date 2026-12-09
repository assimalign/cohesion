using System;
using System.Collections.Generic;
using System.Diagnostics;

using Assimalign.Cohesion.Database.Storage;

namespace Assimalign.Cohesion.Database.Sql.Internal;

// Stable aggregate arguments are evaluated on their first visit. Exclusions can
// visit a later row before an earlier one. Fixed-size batches sorted by row slot
// support those sparse writes and retain the distinction between NULL and absent.
[DebuggerDisplay("SQL window partition map")]
[DebuggerTypeProxy(typeof(DebugView))]
internal sealed class SqlWindowPartitionMap : IDisposable
{
    private const int batchBytes = 4096;
    private const int directoryBytes = 4096;
    private readonly SqlWindowPartitionSpool _partition;
    private readonly SortedDictionary<long, (object?[] Record, long Bytes)> _batch;
    private readonly List<(SqlWindowPartitionSpool Run, long First, long Last)?> _levels;
    private long _bytes;
    private bool _disposed;

    internal SqlWindowPartitionMap(SqlWindowPartitionSpool partition)
    {
        _partition = partition;
        // A level represents twice as many flushed batches as the previous level.
        // Even Int64.MaxValue writes need fewer than 64 entries.
        partition.ReserveMapMemory(directoryBytes);
        _batch = [];
        _levels = new(64);
    }

    internal void Set(long position, object? value)
    {
        object?[] record = [position, value];
        long bytes = 64L + SqlTempRowCodec.DecodedBytes(record);
        if (_bytes > 0 && _bytes + bytes > batchBytes) { Flush(); }
        _partition.ReserveMapMemory(bytes);
        _bytes += bytes;
        if (_batch.TryGetValue(position, out var old))
        {
            _partition.ReleaseMapMemory(old.Bytes);
            _bytes -= old.Bytes;
        }
        _batch[position] = (record, bytes);
    }

    internal bool TryGet(long position, out object? value)
    {
        if (_batch.TryGetValue(position, out var entry))
        {
            value = entry.Record[1];
            return true;
        }
        // The lowest occupied level is the most recent. A later overwrite wins.
        foreach (var level in _levels)
        {
            if (level is not { } range || position < range.First || position > range.Last) { continue; }
            _partition.SelectMapReader(range.Run);
            int low = 0, high = range.Run.Count;
            while (low < high)
            {
                int middle = low + (high - low) / 2;
                var record = range.Run.Read(middle);
                long key = Key(record);
                if (key == position) { value = record[1]; return true; }
                if (key < position) { low = middle + 1; }
                else { high = middle; }
            }
        }
        value = null;
        return false;
    }

    private void Flush()
    {
        _partition.SelectMapReader(null);
        SqlWindowPartitionSpool? carry = _partition.CreateMapRun();
        try
        {
            long first = long.MaxValue, last = long.MinValue;
            foreach (var pair in _batch)
            {
                carry.Append(pair.Value.Record);
                first = Math.Min(first, pair.Key);
                last = pair.Key;
            }
            carry.Seal();
            _batch.Clear();
            _partition.ReleaseMapMemory(_bytes);
            _bytes = 0;
            int level = 0;
            while (level < _levels.Count && _levels[level] is { } prior)
            {
                var merged = Merge(prior.Run, carry);
                first = Math.Min(first, prior.First);
                last = Math.Max(last, prior.Last);
                prior.Run.Dispose();
                _levels[level++] = null;
                carry.Dispose();
                carry = merged;
            }
            if (level == _levels.Count) { _levels.Add(null); }
            _levels[level] = (carry, first, last);
            carry = null;
        }
        finally { carry?.Dispose(); }
    }

    private SqlWindowPartitionSpool Merge(SqlWindowPartitionSpool older, SqlWindowPartitionSpool newer)
    {
        var merged = _partition.CreateMapRun();
        bool complete = false;
        try
        {
            int oldAt = 0, newAt = 0;
            object?[]? oldRow = older.Read(oldAt++), newRow = newer.Read(newAt++);
            while (oldRow is not null || newRow is not null)
            {
                int order = oldRow is null ? 1 : newRow is null ? -1 : Key(oldRow).CompareTo(Key(newRow));
                merged.Append(order < 0 ? oldRow! : newRow!);
                if (merged.Count == 1) { SqlRowCollector.ObserveBuffer?.Invoke("window-partition-merge", merged); }
                if (order <= 0) { oldRow = oldAt < older.Count ? older.Read(oldAt++) : null; }
                if (order >= 0) { newRow = newAt < newer.Count ? newer.Read(newAt++) : null; }
            }
            merged.Seal();
            _partition.RecordMapMerge();
            complete = true;
            return merged;
        }
        finally { if (!complete) { merged.Dispose(); } }
    }

    private static long Key(object?[] record)
        => record.Length == 2 && record[0] is long key ? key
            : throw new SqlExecutionException(StorageTempException.DamageCode, ErrorMessages.SpillRowDamaged);

    public void Dispose()
    {
        if (_disposed) { return; }
        _disposed = true;
        _partition.SelectMapReader(null);
        _batch.Clear();
        foreach (var level in _levels) { level?.Run.Dispose(); }
        _levels.Clear();
        _partition.ReleaseMapMemory(directoryBytes + _bytes);
    }

    private sealed class DebugView
    {
        public DebugView(SqlWindowPartitionMap target) { }
    }
}
