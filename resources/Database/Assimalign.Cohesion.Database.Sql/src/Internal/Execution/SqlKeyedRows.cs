using System;
using System.Diagnostics;

namespace Assimalign.Cohesion.Database.Sql.Internal;

/// <summary>
/// Rows an executor keeps in memory by the hash of their key, up to a byte limit.
/// </summary>
/// <remarks>
/// <para>
/// A row's entry number is the number of rows added before it. The entries of one hash come in the
/// order they were added, so a lookup returns the rows of a key in the order of the scan that read
/// them. Two keys may share a hash: the caller compares the keys, or checks its whole condition,
/// for each entry.
/// </para>
/// <para>
/// A lookup is an entry number, not an enumerator. It allocates nothing, any number of them may be
/// open, and one that reached the last entry goes on when a row of its hash is added.
/// </para>
/// <para>
/// The store never fails a statement. <see cref="TryAdd"/> refuses a row that does not fit, and the
/// caller then reads its rows as it would without the store.
/// </para>
/// </remarks>
[DebuggerDisplay("SqlKeyedRows")]
[DebuggerTypeProxy(typeof(DebugView))]
internal sealed class SqlKeyedRows : IDisposable
{
    private const long objectBytes = 96;
    private const int unkeyed = -1;

    private readonly SqlStatementMetrics _metrics;
    private readonly long _budget;
    private readonly long _limit;
    private readonly SqlWindowMemory? _owner;
    private readonly SqlKeptRows? _kept;
    // One bucket for each entry slot. Both hold an entry number plus one, so zero is an empty bucket.
    private int[] _first = [];
    private int[] _last = [];
    private Entry[] _entries = [];
    private int _count;
    private long _bytes;

    /// <summary>
    /// Initializes an empty store.
    /// </summary>
    /// <param name="metrics">The statement the rows are charged to.</param>
    /// <param name="budget">The statement's memory budget in bytes.</param>
    /// <param name="limit">The most bytes this store may take of the budget.</param>
    /// <param name="owner">The ledger of the stage that owns the store, or null when the statement owns it.</param>
    /// <param name="kept">The ledger of rows the statement can drop, when the store holds such rows.</param>
    internal SqlKeyedRows(SqlStatementMetrics metrics, long budget, long limit, SqlWindowMemory? owner = null, SqlKeptRows? kept = null)
    {
        _metrics = metrics;
        _budget = budget;
        _limit = limit;
        _owner = owner;
        _kept = kept;
    }

    /// <summary>
    /// Gets the number of rows the store holds.
    /// </summary>
    internal int Count => _count;

    /// <summary>
    /// Gets the bytes the store has charged.
    /// </summary>
    internal long Bytes => _bytes;

    /// <summary>
    /// Adds a row under the hash of its key.
    /// </summary>
    /// <param name="row">The row. The store keeps the array itself.</param>
    /// <param name="hash">The hash of the row's key.</param>
    /// <returns><see langword="false"/> when the row does not fit. The store then holds what it held before.</returns>
    internal bool TryAdd(object?[] row, int hash)
    {
        if (!TryAppend(row, hash, 0)) { return false; }
        Link(_count++);
        return true;
    }

    /// <summary>
    /// Adds a row that no lookup finds, such as a row whose key has a NULL. It has an entry number.
    /// </summary>
    /// <param name="row">The row. The store keeps the array itself.</param>
    /// <returns><see langword="false"/> when the row does not fit. The store then holds what it held before.</returns>
    internal bool TryAddUnkeyed(object?[] row)
    {
        if (!TryAppend(row, 0, unkeyed)) { return false; }
        _count++;
        return true;
    }

    /// <summary>
    /// Gets the row of an entry.
    /// </summary>
    /// <param name="entry">The entry number, from zero up to <see cref="Count"/>.</param>
    /// <returns>The row that was added.</returns>
    internal object?[] RowAt(int entry) => _entries[entry].Row;

    /// <summary>
    /// Finds the first entry of a hash.
    /// </summary>
    /// <param name="hash">The hash of the key to look up.</param>
    /// <returns>The entry number, or -1 when no row has the hash.</returns>
    internal int First(int hash)
        => _count == 0 ? -1 : SameHash(_first[Bucket(hash)] - 1, hash);

    /// <summary>
    /// Finds the entry of the same hash that was added after an entry a lookup returned.
    /// </summary>
    /// <param name="entry">The entry number.</param>
    /// <returns>The entry number, or -1 when no later row has the hash.</returns>
    internal int Next(int entry) => SameHash(_entries[entry].Next - 1, _entries[entry].Hash);

    /// <summary>
    /// Drops the rows and gives back every byte the store charged.
    /// </summary>
    public void Dispose()
    {
        _entries = [];
        _first = [];
        _last = [];
        _count = 0;
        Release(_bytes);
    }

    // A bucket holds every hash with its remainder, so a chain can hold other hashes too.
    private int SameHash(int entry, int hash)
    {
        while (entry >= 0 && _entries[entry].Hash != hash) { entry = _entries[entry].Next - 1; }
        return entry;
    }

    private int Bucket(int hash) => (int)((uint)hash % (uint)_first.Length);

    private bool TryAppend(object?[] row, int hash, int next)
    {
        long bytes = SqlHashJoinTable.RowBytes(row) + (_bytes == 0 ? objectBytes : 0);
        if (_count == _entries.Length)
        {
            int capacity = _count == 0 ? 16 : checked(_count * 2);
            // The old and the new arrays are both alive while the entries move.
            if (!TryReserve(bytes + ArrayBytes(capacity))) { return false; }
            Grow(capacity);
        }
        else if (!TryReserve(bytes)) { return false; }
        _entries[_count] = new(hash, next, row);
        return true;
    }

    private void Grow(int capacity)
    {
        long old = _entries.Length == 0 ? 0 : ArrayBytes(_entries.Length);
        Array.Resize(ref _entries, capacity);
        _first = new int[capacity];
        _last = new int[capacity];
        for (int entry = 0; entry < _count; entry++)
        {
            if (_entries[entry].Next == unkeyed) { continue; }
            _entries[entry] = _entries[entry] with { Next = 0 };
            Link(entry);
        }
        Release(old);
    }

    // Appending at the end of the bucket's chain keeps the order in which the rows came.
    private void Link(int entry)
    {
        int bucket = Bucket(_entries[entry].Hash);
        int last = _last[bucket] - 1;
        if (last < 0) { _first[bucket] = entry + 1; }
        else { _entries[last] = _entries[last] with { Next = entry + 1 }; }
        _last[bucket] = entry + 1;
    }

    // An entry takes 16 bytes and its two bucket slots take 8.
    private static long ArrayBytes(int capacity) => 72L + 24L * capacity;

    private bool TryReserve(long bytes)
    {
        if (bytes > _limit - _bytes || bytes > _budget - _metrics.HashMemoryBytes) { return false; }
        if (_kept is not null)
        {
            if (!_kept.TryReserve(bytes)) { return false; }
        }
        else if (_owner is null) { _metrics.ReservePlainSelectMemory(bytes, _budget); }
        else { _owner.Reserve(bytes); }
        _bytes += bytes;
        return true;
    }

    private void Release(long bytes)
    {
        if (_kept is not null) { _kept.Release(bytes); }
        else if (_owner is null) { _metrics.ReleasePlainSelectMemory(bytes); }
        else { _owner.Release(bytes); }
        _bytes -= bytes;
    }

    // Next is an entry number plus one, zero at the end of a chain, or the mark of a row in no chain.
    private readonly record struct Entry(int Hash, int Next, object?[] Row);

    private sealed class DebugView
    {
        public DebugView(SqlKeyedRows value)
        {
            _ = value;
        }
    }
}
