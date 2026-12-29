using System;
using System.Collections.Generic;

namespace Assimalign.Cohesion.Database.Sql.Internal;

// What a later batch has to know of the earlier ones: the rows ON CONFLICT DO UPDATE may not
// touch again, and the parents that rows of the table still wait for.
internal sealed partial class SqlInsertBatch
{
    // A sparse bitmap in blocks of 65,536 consecutive row numbers.
    private const int blockSize = 1 << 16;
    private Dictionary<ulong, ulong[]>? _writtenRows;
    private long _writtenBytes;

    private Dictionary<SqlCatalogConstraint, Dictionary<object?[], (long Order, object?[] Key)>>? _missing;
    private Dictionary<SqlCatalogConstraint, (HashSet<object?[]> Present, List<object?[]> Missing)>? _batchKeys;
    private SqlSelectMemory _missingMemory;
    private long _missingOrder;

    // A batch that writes nothing still has to settle what the rows before it refer to.
    internal bool TracksParents => _batchKeys is { Count: > 0 } || _missingMemory.Bytes != 0;

    internal void AddWrittenRow(SqlRowId row)
    {
        ulong block = row.Number / blockSize;
        int bit = (int)(row.Number % blockSize);
        _writtenRows ??= [];
        _writtenRows.TryGetValue(block, out ulong[]? words);
        int word = bit >> 6;
        if (words is null || word >= words.Length)
        {
            // Double the capacity so filling a block takes few copies.
            int length = Math.Max(4, 2 * word);
            long bytes = 8L * (length - (words?.Length ?? 0)) + (words is null ? 64 : 0);
            _metrics.ReservePlainSelectMemory(bytes, _budget);
            _writtenBytes += bytes;
            Array.Resize(ref words, length);
            _writtenRows[block] = words;
        }
        words[word] |= 1UL << bit;
    }

    internal bool HasWrittenRow(SqlRowId row)
    {
        if (_writtenRows is null) { return false; }
        ulong block = row.Number / blockSize;
        int bit = (int)(row.Number % blockSize);
        return _writtenRows.TryGetValue(block, out ulong[]? words) && bit >> 6 < words.Length &&
            (words[bit >> 6] & 1UL << bit) != 0;
    }

    /// <summary>
    /// Records the keys this batch brings. The caller adds the keys it refers to and cannot find.
    /// </summary>
    /// <remarks>
    /// ON CONFLICT validates a batch again after it waited for a row. The last call counts.
    /// </remarks>
    internal List<object?[]> TrackParents(SqlCatalogConstraint constraint, HashSet<object?[]> present)
    {
        var missing = new List<object?[]>();
        (_batchKeys ??= [])[constraint] = (present, missing);
        return missing;
    }

    // The keys that earlier batches referred to and could not find, in row order.
    internal IReadOnlyList<object?[]> MissingParents(SqlCatalogConstraint constraint)
    {
        if (_missing is null || !_missing.TryGetValue(constraint, out var keys)) { return []; }
        // A key that was found leaves its place in the dictionary to a later one.
        var missing = new List<(long Order, object?[] Key)>(keys.Values);
        missing.Sort(static (left, right) => left.Order.CompareTo(right.Order));
        return missing.ConvertAll(static entry => entry.Key);
    }

    private void KeepMissingParents()
    {
        if (_batchKeys is null) { return; }
        foreach (var (constraint, (present, missing)) in _batchKeys)
        {
            _missing ??= [];
            if (!_missing.TryGetValue(constraint, out var keys)) { _missing[constraint] = keys = new(present.Comparer); }
            if (keys.Count != 0)
            {
                foreach (object?[] key in present)
                {
                    if (!keys.Remove(key, out var found)) { continue; }
                    long bytes = _missingMemory.RemoveRow(found.Key, missingOverhead);
                    _metrics.ReleasePlainSelectMemory(bytes);
                    _missingMemory.Bytes -= bytes;
                }
            }
            foreach (object?[] key in missing)
            {
                if (!keys.TryAdd(key, (_missingOrder++, key))) { continue; }
                long bytes = _missingMemory.RowBytes(key, out bool wide, missingOverhead);
                _metrics.ReservePlainSelectMemory(bytes, _budget);
                _missingMemory.Bytes += bytes;
                if (wide) { _missingMemory.AddRow(key); }
            }
        }
        _batchKeys.Clear();
    }
}
