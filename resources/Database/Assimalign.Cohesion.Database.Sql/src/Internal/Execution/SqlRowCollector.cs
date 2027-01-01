using System;
using System.Collections.Generic;
using System.Runtime.ExceptionServices;
using System.Threading;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Internal;

/// <summary>Retains completed outputs and keys, bounded by OFFSET + LIMIT when ordered.</summary>
[global::System.Diagnostics.DebuggerDisplay("SqlRowCollector")]
[global::System.Diagnostics.DebuggerTypeProxy(typeof(global::Assimalign.Cohesion.Database.Sql.Internal.SqlRowCollector.DebugView))]
internal sealed partial class SqlRowCollector : IDisposable
{
    private readonly IReadOnlyList<SqlBoundOrdering> _orderBy;
    private Collation[] _collations;
    private readonly SqlSubqueryValues? _subqueries;
    private readonly bool _canBound;
    private readonly CancellationToken _cancellationToken;
    // A collector has exactly one owner. Keep a single reference on ordinary SELECTs.
    private readonly object? _owner;
    private readonly long _limit; // -1 means unbounded; SQL row counts are nonnegative.
    private readonly long _offset;
    private object _ordering;
    private List<Entry> Ordered => (List<Entry>)_ordering;
    private SqlByteOrder? ByteOrder => _ordering as SqlByteOrder;
    internal bool ReadsOutput => ByteOrder is { ReadsOutput: true };
    private readonly List<object?[]> _rows = [];
    private readonly long _budget;
    private readonly bool _publishPeak;
    private SqlSelectMemory _memory;
    private long _visited;
    private int _comparisons;
    private bool _collationsInitialized;
    private bool _hasHeap;

    internal SqlRowCollector(IReadOnlyList<SqlBoundOrdering> orderBy, SqlSubqueryValues? subqueries,
        SqlRowCount? limit, SqlRowCount? offset, CancellationToken cancellationToken, SqlStatementMetrics? metrics, long budget, bool publishPeak = true,
        SqlWindowMemory? output = null, SqlCatalog? catalog = null, bool projected = true, bool recursive = false)
    {
        _orderBy = orderBy;
        _subqueries = subqueries;
        _cancellationToken = cancellationToken;
        _owner = output ?? SqlWindowMemory.RecursiveFor(metrics) ?? (object?)metrics;
        _budget = budget;
        _publishPeak = publishPeak;
        _limit = limit?.Count ?? -1;
        _offset = offset?.Count ?? 0;
        // Do not size an allocation or narrow a count from user input. A sum beyond
        // Int64.MaxValue is indistinguishable from an unbounded materialized input.
        bool bytes = catalog is { ForceValueSortForTest: false } && !recursive && WindowMemory is null
            && SqlByteOrder.CanEncode(orderBy) && (_budget == 0 || Metrics is null ||
                _budget - Metrics.HashMemoryBytes >= 512 + 8L * orderBy.Count);
        if (orderBy.Count != 0) { catalog?.ObserveSortForTest?.Invoke(bytes ? "bytes" : "values"); }
        _collations = bytes && orderBy is not SqlDistinctOnOrdering ? [] : new Collation[orderBy.Count];
        if (bytes)
        {
            _ordering = new SqlByteOrder(orderBy, this, cancellationToken)
            {
                HasOutput = projected,
                ReadsOutput = projected && orderBy.TrueForAll(order => order.OutputIndex >= 0),
            };
        }
        else { _ordering = new List<Entry>(); }
        _canBound = _limit >= 0;
        // Deferred collations follow the last qualifying row, so retain full sorting.
        for (int i = 0; i < orderBy.Count; i++) { _canBound &= orderBy[i].Collation.IsFixed; }
        cancellationToken.ThrowIfCancellationRequested();
    }

    internal SqlWindowMemory? WindowMemory => _owner as SqlWindowMemory;
    private SqlStatementMetrics? Metrics => WindowMemory?.Metrics ?? (SqlStatementMetrics?)_owner;
    private long Bound => _limit >= 0 && _limit <= long.MaxValue - _offset ? _limit + _offset : long.MaxValue;

    internal bool HasOrderBy => _orderBy.Count != 0;
    internal bool IsComplete => _limit == 0 || _orderBy.Count == 0 && (_limit >= 0) && _visited >= Bound;

    internal int RetainedCount => _orderBy.Count == 0 || ByteOrder is not null ? _rows.Count : Ordered.Count;

    internal object?[] Keys() => ByteOrder?.Keys ?? (_orderBy.Count == 0 ? [] : new object?[_orderBy.Count]);

    /// <summary>Discards an already projected unordered sequence row within OFFSET without retaining it.</summary>
    internal bool SkipSequenceOffset()
    {
        if (_orderBy.Count != 0 || _visited >= _offset) { return false; }
        _visited++;
        return true;
    }

    internal object?[]? Add(object?[] output, object?[] keys, SqlDatabaseSession? spillOwner = null,
        StorageTempStatement? sharedStatement = null)
    {
        _cancellationToken.ThrowIfCancellationRequested();
        if (_orderBy is SqlDistinctOnOrdering distinct)
        { distinct.CaptureKeys(output, keys); }
        var windowMemory = WindowMemory;
        if (_memory.Spool is Spill spill)
        {
            AppendSpilled(spill, output, keys);
            if (ByteOrder is not null) { Array.Clear(keys); }
            _visited++;
            return output;
        }
        bool chargesPlainMemory = _budget != 0 && Metrics is not null && windowMemory is null;
        if (_orderBy.Count == 0 && windowMemory is not null)
        {
            var input = _memory.Spool as SqlWindowInputSpool;
            if (SqlWindowInputSpool.Retain(_rows, output, windowMemory, Metrics, _budget, spillOwner, _cancellationToken, ref input))
            { _memory.Spool = input; _visited++; return output; }
        }
        if (_orderBy.Count > 0) { windowMemory?.Retain(output); }
        if (keys.Length > 0) { windowMemory?.Retain(keys); }
        long ordinal = _visited++;
        if (_orderBy.Count == 0)
        {
            if (ordinal >= _offset)
            {
                if (_memory.Spool is SqlOutputSpool spooled)
                { spooled.Append(output, _cancellationToken); return output; }
                try { if (chargesPlainMemory) { ReserveRow(output); } }
                catch (SqlExecutionException failure) when (failure.Diagnostics[0].Code == SqlExecutionException.StatementMemoryBudgetCode
                    && spillOwner?.Database.Engine.TempSpace is not null)
                {
                    SqlOperatorSpillRefusal.RecordOutputHandoff(Metrics!, failure);
                    SqlOutputSpool.Add(_rows, output, ref _memory, Metrics!, _budget, spillOwner, _cancellationToken); return output;
                }
                _rows.Add(output); return null;
            }
            windowMemory?.ReleaseRow(output);
            return output;
        }
        if (ByteOrder is { } order)
        {
            var returned = AddEncoded(order, output, keys, ordinal, spillOwner, sharedStatement);
            // A rejected candidate must not keep a large value reachable. A
            // fallback to value comparisons takes ownership of the key array.
            if (ByteOrder is not null) { Array.Clear(keys); }
            return returned;
        }
        var entry = new Entry(output, keys, ordinal);
        // Capture while this qualifying row's subqueries are still available. A later
        // rejected row can advance/clear the frame before Finish runs.
        ResolveCollations(refresh: !_canBound);
        if (!_canBound)
        {
            windowMemory?.Reserve(24); // stable-sort entry capacity and growth
            if (chargesPlainMemory && !AdmitEntry(entry, spillOwner, sharedStatement)) { return output; }
            Ordered.Add(entry);
            RecordRetainedCount();
            return null;
        }
        // Max-heap: the worst retained key (latest input on ties) is at the root.
        // PostgreSQL src/backend/utils/sort/tuplesort.c:2482-2523 uses the same reversed-order bound;
        // this implementation keeps the stable input ordinal explicitly.
        if (Ordered.Count < Bound)
        {
            windowMemory?.Reserve(24); // stable-sort entry capacity and growth
            if (chargesPlainMemory && !AdmitEntry(entry, spillOwner, sharedStatement)) { return output; }
            Ordered.Add(entry);
            RecordRetainedCount();
            return null;
        }
        if (!_hasHeap)
        {
            // Build only when the bound is exceeded: LIMIT >= input pays for one sort,
            // without per-row sifting. Unlike tuplesort.c:1126-1144's 2x staging,
            // overflow-triggered heapification preserves an exact OFFSET + LIMIT bound.
            for (int parent = Ordered.Count / 2 - 1; parent >= 0; parent--)
            {
                SiftDown(parent, Ordered[parent]);
            }
            _hasHeap = true;
        }
        if (Ordered.Count > 0 && Compare(entry, Ordered[0]) < 0)
        {
            var replaced = Ordered[0];
            // Credit the replaced entry before admitting its replacement.
            bool wide = false;
            long difference = chargesPlainMemory
                ? _memory.ReplacementBytes(entry.Output, entry.Keys, replaced.Output, replaced.Keys, out wide) : 0;
            if (difference > 0)
            {
                try { Reserve(difference); }
                catch (SqlExecutionException exception) when (exception.Diagnostics[0].Code == SqlExecutionException.StatementMemoryBudgetCode)
                { if (TrySpill(entry, spillOwner, sharedStatement, exception)) { return output; } throw; }
            }
            SiftDown(0, entry);
            if (chargesPlainMemory && (_memory.HasWideCells || wide))
            { _memory.Replace(entry.Output, entry.Keys, replaced.Output, replaced.Keys); }
            if (difference < 0) { Release(-difference); }
            windowMemory?.ReleaseRow(replaced.Output);
            windowMemory?.ReleaseRow(replaced.Keys);
            return replaced.Output;
        }
        windowMemory?.ReleaseRow(output);
        windowMemory?.ReleaseRow(keys);
        return output;
    }

    internal List<object?[]> Finish(bool resolveEmptyCollations = true, bool includeOffset = false)
    {
        _cancellationToken.ThrowIfCancellationRequested();
        if (_orderBy.Count == 0) { Dispose(); return _rows; }
        if (ByteOrder is { } order)
        {
            order.SortAndPermute(_rows);
            int skip = includeOffset ? 0 : (int)Math.Min(_offset, _rows.Count);
            if (skip > 0) { _rows.RemoveRange(0, skip); }
            if (_orderBy is SqlDistinctOnOrdering distinct && _rows.Count > 0)
            {
                ResolveCollations();
                SqlPlanExecutor.CaptureDistinctOnCollations(Metrics, distinct, _collations);
            }
            Dispose();
            return _rows;
        }
        if (Ordered.Count > 0 || resolveEmptyCollations) { ResolveCollations(); }
        try { Ordered.Sort(Compare); }
        catch (InvalidOperationException exception) when (exception.InnerException is DatabaseException or OperationCanceledException)
        {
            ExceptionDispatchInfo.Throw(exception.InnerException);
            throw;
        }
        _cancellationToken.ThrowIfCancellationRequested();
        int start = includeOffset ? 0 : (int)Math.Min(_offset, Ordered.Count);
        int count = includeOffset ? (int)Math.Min(Bound, Ordered.Count)
            : (int)Math.Min((_limit >= 0 ? _limit : Ordered.Count), Ordered.Count - start);
        for (int i = start; i < start + count; i++)
        {
            _cancellationToken.ThrowIfCancellationRequested();
            _rows.Add(Ordered[i].Output);
        }
        if (WindowMemory is { } windowMemory)
        {
            for (int i = 0; i < Ordered.Count; i++)
            {
                windowMemory.ReleaseRow(Ordered[i].Keys);
                if (i < start || i >= start + count) { windowMemory.ReleaseRow(Ordered[i].Output); }
            }
        }
        if (_orderBy is SqlDistinctOnOrdering distinctOn && _rows.Count > 0)
        { SqlPlanExecutor.CaptureDistinctOnCollations(Metrics, distinctOn, _collations); }
        Ordered.Clear();
        Dispose();
        return _rows;
    }

    internal bool HasWindowInput => _memory.Spool is SqlWindowInputSpool;
    internal SqlWindowInputSpool? TakeWindowInput(IReadOnlyList<DatabaseColumn> columns)
    {
        if (_memory.Spool is not SqlWindowInputSpool input) { return null; }
        _memory.Spool = null;
        return input.Take(columns);
    }

    private void ReserveRow(object?[] output)
    {
        long bytes = _memory.RowBytes(output, out bool wide);
        Reserve(bytes);
        if (wide) { _memory.AddRow(output); }
    }

    private void ReserveEntry(Entry entry)
    {
        long bytes = _memory.EntryBytes(entry.Output, entry.Keys, out bool wide);
        Reserve(bytes);
        if (wide) { _memory.AddRow(entry.Output); _memory.AddRow(entry.Keys); }
    }

    private void Reserve(long bytes)
    {
        if (_budget == 0 || Metrics is null || WindowMemory is not null) { return; }
        Metrics.ReservePlainSelectMemory(bytes, _budget);
        _memory.Bytes += bytes;
    }

    private void Release(long bytes)
    {
        if (_memory.Bytes == 0) { return; }
        Metrics!.ReleasePlainSelectMemory(bytes);
        _memory.Bytes -= bytes;
    }

    public void Dispose()
    {
        try
        {
            ByteOrder?.Clear();
            var spool = _memory.Spool;
            if (spool is null) { return; }
            _memory.Spool = null;
            if (spool is SqlWindowInputSpool) { spool.Dispose(); return; }
            try { spool.Dispose(); }
            catch (SqlExecutionException) { /* Storage counted cleanup. Preserve the initiating failure. */ }
        }
        finally { Metrics?.ReleasePlainSelectMemory(_memory.Bytes); _memory.Clear(); }
    }

    private void RecordRetainedCount()
    {
        if (_publishPeak && Metrics is not null) { Metrics.PeakOrderedRows = Math.Max(Metrics.PeakOrderedRows, RetainedCount); }
    }

    private void SiftDown(int parent, Entry entry)
    {
        while (parent < Ordered.Count / 2)
        {
            int child = parent * 2 + 1;
            if (child + 1 < Ordered.Count && Compare(Ordered[child], Ordered[child + 1]) < 0) { child++; }
            if (Compare(entry, Ordered[child]) >= 0) { break; }
            Ordered[parent] = Ordered[child];
            parent = child;
        }
        Ordered[parent] = entry;
    }

    private void ResolveCollations(bool refresh = false)
    {
        if (_collationsInitialized && !refresh) { return; }
        for (int i = 0; i < _orderBy.Count; i++)
        {
            _cancellationToken.ThrowIfCancellationRequested();
            if (!_collationsInitialized || !_orderBy[i].Collation.IsFixed)
            {
                _collations[i] = _orderBy[i].Collation.Resolve(_subqueries);
            }
        }
        _collationsInitialized = true;
    }

    /// <summary>Test seam over the production comparison, excluding only the stable input ordinal.</summary>
    internal int CompareKeys(object?[] left, object?[] right)
    {
        ResolveCollations();
        return Compare(new Entry([], left, 0), new Entry([], right, 0));
    }

    private int Compare(Entry left, Entry right)
    {
        for (int i = 0; i < _orderBy.Count; i++)
        {
            if ((_comparisons++ & 63) == 0) { _cancellationToken.ThrowIfCancellationRequested(); }
            var ordering = _orderBy[i];
            var a = left.Keys[i];
            var b = right.Keys[i];
            int comparison = a is null ? b is null ? 0 : ordering.NullsFirst ? -1 : 1
                : b is null ? ordering.NullsFirst ? 1 : -1
                : (ordering.IsDescending ? -1 : 1) * Math.Sign(SqlValueComparer.Compare(a, b, _collations[i]));
            if (comparison != 0) { return comparison; }
        }
        return left.Ordinal.CompareTo(right.Ordinal);
    }

    private readonly record struct Entry(object?[] Output, object?[] Keys, long Ordinal);

    private sealed class DebugView
    {
        public DebugView(global::Assimalign.Cohesion.Database.Sql.Internal.SqlRowCollector value)
        {
            _ = value;
        }
    }
}
