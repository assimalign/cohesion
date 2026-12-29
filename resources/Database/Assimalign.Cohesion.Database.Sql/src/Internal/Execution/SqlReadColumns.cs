using System;
using System.Diagnostics;

using Assimalign.Cohesion.Database.Sql.Language;

namespace Assimalign.Cohesion.Database.Sql.Internal;

/// <summary>
/// One bit per cell, with a second bit for cells that require the stored representation.
/// </summary>
[DebuggerDisplay("{_any} ({_values} exact)")]
internal struct SqlColumnMask
{
    private ulong _any;
    private ulong _values;
    private ulong[]? _more;

    internal readonly bool Contains(int ordinal, bool exact = false)
    {
        ulong word = ordinal < 64 ? exact ? _values : _any :
            _more is null ? 0 : _more[2 * ((ordinal >> 6) - 1) + (exact ? 1 : 0)];
        return (word & (1UL << ordinal)) != 0;
    }

    internal void Set(int ordinal, bool exact, int width)
    {
        ulong bit = 1UL << ordinal;
        if (ordinal < 64)
        {
            _any |= bit;
            if (exact) { _values |= bit; }
            return;
        }
        int offset = 2 * ((ordinal >> 6) - 1);
        _more ??= new ulong[2 * ((width - 1) / 64)];
        _more[offset] |= bit;
        if (exact) { _more[offset + 1] |= bit; }
    }

    internal readonly bool Supplies(in SqlColumnMask required)
    {
        if (((required._any & ~_any) | (required._values & ~_values)) != 0) { return false; }
        if (required._more is null) { return true; }
        if (_more is null) { return false; }
        for (int i = 0; i < _more.Length; i++)
        { if ((required._more[i] & ~_more[i]) != 0) { return false; } }
        return true;
    }
}

/// <summary>
/// The cells read from one occurrence of a stored table. Copies of the source, including
/// the namespaces built before binding correlated queries, share this set.
/// </summary>
[DebuggerDisplay("{Table.Name,nq} ({Count} columns)")]
[DebuggerTypeProxy(typeof(DebugView))]
internal sealed class SqlReadColumns
{
    private SqlColumnMask _columns;
    // Complementing the count closes the binding without enlarging a single-table lookup.
    private int _count;

    internal SqlReadColumns(SqlCatalogTable table, SqlRelationReference reference)
    {
        Table = table;
        Reference = reference;
    }

    internal SqlCatalogTable Table { get; }
    internal SqlRelationReference Reference { get; }
    internal int Count => _count >= 0 ? _count : ~_count;
    internal int End { get; private set; }

    internal bool Contains(int ordinal) => _columns.Contains(ordinal);
    internal bool NeedsValue(int ordinal) => _columns.Contains(ordinal, exact: true);
    internal bool SuppliedBy(in SqlColumnMask available) => available.Supplies(_columns);

    internal void Mark(int ordinal, bool comparison = false)
    {
        if (_columns.Contains(ordinal, exact: !comparison)) { return; }
        if (_count < 0) { throw new InvalidOperationException(ErrorMessages.ReadColumnsClosed); }
        if (!Contains(ordinal)) { _count++; }
        _columns.Set(ordinal, !comparison, Table.Columns.Count);
        End = Math.Max(End, ordinal + 1);
    }

    internal void Close()
    {
        if (_count >= 0) { _count = ~_count; }
    }

    private sealed class DebugView
    {
        public DebugView(SqlReadColumns columns) { _ = columns; }
    }
}
