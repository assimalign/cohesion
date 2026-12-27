using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

// Shared source uses the Database namespace so each model can run its own test assembly.
namespace Assimalign.Cohesion.Database;

/// <summary>
/// Counts, per pool and length, the arrays a pool trimmed and has not yet replaced, and keeps the
/// largest amount any heap reading of a window could miss (#2273).
/// </summary>
/// <remarks>
/// Without a trim the next rent of a length reuses the pool's array; after one the pool allocates
/// a replacement, which takes the trimmed array's place in every later reading. So only a trimmed
/// array without a replacement yet is missing from a reading, and a slot the pool empties at every
/// collection and refills at the next rent counts once, not once per collection. An allocation
/// with nothing trimmed replaces nothing. Not thread-safe: the pool listener of a heap gate calls
/// it under its own lock.
/// </remarks>
internal sealed class PoolTrimLedger
{
    // Allocated with room for every pool and length before the window's baseline reading, so a
    // trim inside the window does not grow the ledger into a reading.
    private readonly Dictionary<(int Pool, int Length), long> _missing = new(256);
    private long _bytes;
    private long _term;

    internal void Trim(int pool, int length, long size)
    {
        ref long count = ref CollectionsMarshal.GetValueRefOrAddDefault(_missing, (pool, length), out _);
        count++;
        _bytes += size;
    }

    internal void Allocate(int pool, int length, long size)
    {
        ref long count = ref CollectionsMarshal.GetValueRefOrNullRef(_missing, (pool, length));
        if (Unsafe.IsNullRef(ref count) || count == 0) { return; }
        count--;
        _bytes -= size;
    }

    /// <summary>
    /// Records a heap reading.
    /// </summary>
    /// <returns>The largest number of bytes missing at this or any earlier reading of the window.</returns>
    internal long Read()
    {
        if (_bytes > _term) { _term = _bytes; }
        return _term;
    }
}
