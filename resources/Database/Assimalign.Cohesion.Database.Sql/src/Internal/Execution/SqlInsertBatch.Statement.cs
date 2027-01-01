using System;
using System.Collections.Generic;

namespace Assimalign.Cohesion.Database.Sql.Internal;

// What a later batch has to know of the earlier ones: the rows ON CONFLICT DO UPDATE may not
// touch again, and the parents that rows of the table still wait for.
internal sealed partial class SqlInsertBatch
{
    // A sparse bitmap in blocks of 65,536 consecutive row numbers.
    private const int blockSize = 1 << 16;
    private Dictionary<ulong, Array>? _writtenRows;
    private long _writtenBytes;

    private Dictionary<SqlCatalogConstraint, Dictionary<object?[], (long Order, object?[] Key)>>? _missing;
    private Dictionary<SqlCatalogConstraint, (HashSet<object?[]> Present, List<object?[]> Missing)>? _batchKeys;
    private SqlSelectMemory _missingMemory;
    private long _missingOrder;

    // A batch that writes nothing still has to settle what the rows before it refer to.
    internal bool TracksParents => _batchKeys is { Count: > 0 } || _missingMemory.Bytes != 0;

    internal void AddWrittenRow(SqlRowId row, bool sparse = false)
    {
        ulong block = row.Number / blockSize;
        int bit = (int)(row.Number % blockSize);
        _writtenRows ??= [];
        _writtenRows.TryGetValue(block, out var data);
        if (sparse && data is not ulong[])
        {
            AddSparse(block, (ushort)bit, (ushort[]?)data);
            return;
        }
        var words = (ulong[]?)data;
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

    // A clustered update can touch one number per block. The first ushort
    // counts the sorted suffix until a full bitmap costs less than growing it.
    private void AddSparse(ulong block, ushort bit, ushort[]? offsets)
    {
        int count = offsets?[0] ?? 0;
        int position = offsets is null ? ~1 : Array.BinarySearch(offsets, 1, count, bit);
        if (position >= 0) { return; }
        if (offsets is null || count + 1 == offsets.Length)
        {
            int size = offsets is null ? 8 : 2 * offsets.Length;
            long bytes = Math.Min(size * 2, blockSize / 8) - (offsets?.Length ?? 0) * 2 + (offsets is null ? 64 : 0);
            _metrics.ReservePlainSelectMemory(bytes, _budget);
            _writtenBytes += bytes;
            if (size * 2 >= blockSize / 8)
            {
                var words = new ulong[blockSize / 64];
                for (int i = 1; i <= count; i++) { words[offsets![i] >> 6] |= 1UL << offsets[i]; }
                words[bit >> 6] |= 1UL << bit;
                _writtenRows![block] = words;
                return;
            }
            Array.Resize(ref offsets, size);
            _writtenRows![block] = offsets;
        }
        position = ~position;
        Array.Copy(offsets, position, offsets, position + 1, count + 1 - position);
        offsets[position] = bit;
        offsets[0]++;
    }

    internal bool HasWrittenRow(SqlRowId row)
    {
        if (_writtenRows is null) { return false; }
        ulong block = row.Number / blockSize;
        int bit = (int)(row.Number % blockSize);
        if (!_writtenRows.TryGetValue(block, out var data)) { return false; }
        if (data is ushort[] offsets) { return Array.BinarySearch(offsets, 1, offsets[0], (ushort)bit) >= 0; }
        var words = (ulong[])data;
        return bit >> 6 < words.Length &&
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
