using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;

using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Internal;

[DebuggerDisplay("SQL membership hash index")]
[DebuggerTypeProxy(typeof(DebugView))]
internal sealed class SqlMembershipHashIndex : IEqualityComparer<object?[]>, IComparer<object?[]>, IDisposable
{
    private readonly SqlSpillHashSet _index;
    private readonly Collation _collation;
    private readonly SqlStatementMetrics _metrics;
    private readonly object?[] _cell = new object?[1];
    private readonly object?[] _recent = new object?[SqlHashSpillPartitioning.Count];
    private readonly int[] _recentHashes = new int[SqlHashSpillPartitioning.Count];
    private (int Hash, object? Value)[] _keys = [];
    private long _reserved;
    private long _valueLimit;
    private long _valueBytes;
    private int _keyCount;

    internal SqlMembershipHashIndex(StorageTempStatement statement, SqlStatementMetrics metrics, long budget,
        Collation collation, CancellationToken token)
    {
        _collation = collation;
        _metrics = metrics;
        _index = new(statement, metrics, this, token, budget, this);
        try
        {
            // Reserve the table and its retained SQL values together. Half occupancy
            // leaves an empty slot in every probe chain, even for colliding hashes.
            long allowance = Math.Min(131072, (budget - metrics.HashMemoryBytes) / 4);
            if (allowance < 2048) { return; }
            int slots = 64;
            while (64L * slots <= allowance) { slots *= 2; }
            metrics.ReservePlainSelectMemory(allowance, budget);
            _reserved = allowance;
            _keys = new (int, object?)[slots];
            _valueLimit = allowance - (32 + 16L * slots);
        }
        catch { Dispose(); throw; }
    }

    internal int Partitions => _index.Partitions;
    internal int Passes => _index.Passes;

    internal void Add(object value)
    {
        // Keep the one-key partition cache even at grants too small for a table.
        int hash = SqlValueComparer.GetHashCode(value, _collation);
        long size = SqlHashJoinTable.ValueBytes(value);
        if (size <= 256)
        {
            int partition = (int)SqlHashSpillPartitioning.Prefix(unchecked((uint)hash), 1);
            if (_recentHashes[partition] == hash && _recent[partition] is { } prior &&
                SqlValueComparer.Compare(prior, value, _collation) == 0) { return; }
            _recentHashes[partition] = hash;
            _recent[partition] = value;
        }
        if (_keys.Length != 0 && size <= _valueLimit && Seen(value, hash, size)) { return; }
        _cell[0] = value;
        try { _index.Append(_cell, hash); }
        finally { _cell[0] = null; }
    }

    private bool Seen(object value, int hash, long size)
    {
        int mask = _keys.Length - 1;
        int slot = hash & mask;
        while (_keys[slot].Value is { } prior)
        {
            if (_keys[slot].Hash == hash && SqlValueComparer.Compare(prior, value, _collation) == 0) { return true; }
            slot = (slot + 1) & mask;
        }
        if (_keyCount == _keys.Length / 2 || size > _valueLimit - _valueBytes)
        {
            // The index owns every retained key. Clearing this optional table can
            // only cause a future duplicate to be written to the sorted index.
            Array.Clear(_keys);
            _keyCount = 0;
            _valueBytes = 0;
            slot = hash & mask;
        }
        _keys[slot] = (hash, value);
        _keyCount++;
        _valueBytes += size;
        return false;
    }

    internal void ReleaseCache()
    {
        if (_reserved == 0) { return; }
        _keys = [];
        _metrics.ReleasePlainSelectMemory(_reserved);
        _reserved = 0;
    }

    internal void Seal()
    {
        ReleaseCache();
        Array.Clear(_recent);
        _index.Seal();
    }

    internal bool Contains(object value)
    {
        _cell[0] = value;
        try { return _index.Contains(_cell); }
        finally { _cell[0] = null; }
    }

    bool IEqualityComparer<object?[]>.Equals(object?[]? left, object?[]? right)
        => SqlValueComparer.Compare(left![0]!, right![0]!, _collation) == 0;

    int IEqualityComparer<object?[]>.GetHashCode(object?[] row) => SqlValueComparer.GetHashCode(row[0], _collation);

    int IComparer<object?[]>.Compare(object?[]? left, object?[]? right)
        => SqlValueComparer.Compare(left![0]!, right![0]!, _collation);

    public void Dispose()
    {
        ReleaseCache();
        _index.Dispose();
    }

    private sealed class DebugView
    {
        public DebugView(SqlMembershipHashIndex target) { }
    }
}
