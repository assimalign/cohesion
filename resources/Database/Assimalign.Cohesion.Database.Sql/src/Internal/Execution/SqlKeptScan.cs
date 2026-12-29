using System;
using System.Collections.Generic;
using System.Diagnostics;

using Assimalign.Cohesion.Database.Indexing;
using Assimalign.Cohesion.Database.Storage;

namespace Assimalign.Cohesion.Database.Sql.Internal;

/// <summary>
/// The rows one <see cref="SqlKeyedRowsPath"/> keeps, and the scan that fills them.
/// </summary>
/// <remarks>
/// All runs share one scan. It stands where the last lookup that missed a row stopped reading, so a
/// statement whose runs end at an early row never reads the rest of the table.
/// </remarks>
[DebuggerDisplay("SqlKeptScan")]
[DebuggerTypeProxy(typeof(DebugView))]
internal sealed class SqlKeptScan : IDisposable
{
    private readonly SqlKeptRows _owner;
    private readonly object?[]? _joined;
    private IEnumerator<((PageId PageId, int SlotIndex) Location, object?[] Values)>? _source;
    private bool _hasRun;
    private bool _isRefused;

    internal SqlKeptScan(SqlKeptRows owner, SqlKeyedRowsPath path, SqlRelationSource source, bool target = false)
    {
        _owner = owner;
        Path = path;
        Source = source;
        IsTarget = target;
        _joined = path.Offset == 0 ? null : new object?[path.Offset + source.Columns.Count + (target ? SqlRecordLocation.FrameCells : 0)];
    }

    internal SqlKeyedRowsPath Path { get; }

    internal bool IsTarget { get; }

    internal SqlRelationSource Source { get; }
    internal SqlCatalogTable Table => Source.Table!;

    /// <summary>
    /// Gets or sets the tree that the scan reads for the ranges of an index. A run that lost its kept rows
    /// skips the returned ones by their number, so it reads the same tree again.
    /// </summary>
    internal BTreeIndex? Tree { get; set; }

    /// <summary>
    /// Gets the kept rows, or null when the path has none. A lookup that finds other rows here than it
    /// began with reads the rest of its rows from the table.
    /// </summary>
    internal SqlKeyedRows? Rows { get; private set; }

    /// <summary>
    /// Gets the most rows that were kept at one time.
    /// </summary>
    internal int PeakRows { get; private set; }

    /// <summary>
    /// Gets whether the rows were dropped because they found no room.
    /// </summary>
    internal bool IsRefused => _isRefused;

    /// <summary>
    /// Puts a row where the keys and filters of the path expect its columns.
    /// </summary>
    /// <param name="row">The row.</param>
    /// <returns>The row itself, or an array that the next call fills again.</returns>
    internal object?[] JoinedRow(object?[] row)
    {
        if (_joined is null) { return row; }
        row.CopyTo(_joined, Path.Offset);
        return _joined;
    }

    /// <summary>
    /// Begins a run. The first one reads the table: most subqueries that run once end before its end.
    /// </summary>
    /// <returns>Whether the run looks its rows up.</returns>
    internal bool Begin()
    {
        if (_hasRun) { return !_isRefused; }
        _hasRun = true;
        return false;
    }

    /// <summary>
    /// Opens the rows for a lookup.
    /// </summary>
    /// <param name="table">A scan of the table, which is read only when none was opened before.</param>
    /// <returns>The rows.</returns>
    internal SqlKeyedRows Open(IEnumerable<((PageId PageId, int SlotIndex) Location, object?[] Values)> table)
    {
        if (Rows is null)
        {
            Rows = _owner.NewRows();
            _source = table.GetEnumerator();
        }
        return Rows;
    }

    /// <summary>
    /// Reads the next row of the shared scan.
    /// </summary>
    /// <param name="row">The row.</param>
    /// <returns><see langword="false"/> at the end of the table.</returns>
    internal bool TryRead(out object?[] row)
    {
        if (_source?.MoveNext() == true)
        {
            row = _source.Current.Values;
            return true;
        }
        row = [];
        CloseSource();
        return false;
    }

    /// <summary>
    /// Keeps a row that the scan read.
    /// </summary>
    /// <param name="row">The row.</param>
    /// <param name="hash">The hash of its key.</param>
    /// <returns><see langword="false"/> when it does not fit. The path then keeps no rows for the rest of the statement.</returns>
    internal bool TryKeep(object?[] row, int hash)
    {
        if (!Rows!.TryAdd(row, hash))
        {
            Refuse();
            return false;
        }
        PeakRows = Math.Max(PeakRows, Rows.Count);
        return true;
    }

    /// <summary>
    /// Drops the rows for the rest of the statement.
    /// </summary>
    internal void Refuse()
    {
        _isRefused = true;
        Dispose();
    }

    /// <summary>
    /// Drops the rows. The next run is a first one again.
    /// </summary>
    internal void Restart()
    {
        _hasRun = false;
        Tree = null;
        Dispose();
    }

    public void Dispose()
    {
        CloseSource();
        Rows?.Dispose();
        Rows = null;
    }

    private void CloseSource()
    {
        _source?.Dispose();
        _source = null;
    }

    private sealed class DebugView
    {
        public DebugView(SqlKeptScan value)
        {
            _ = value;
        }
    }
}
