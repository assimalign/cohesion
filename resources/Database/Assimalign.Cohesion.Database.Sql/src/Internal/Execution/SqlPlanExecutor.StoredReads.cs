using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Threading;

using Assimalign.Cohesion.Database.Indexing;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Transactions;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal sealed partial class SqlPlanExecutor
{
    internal static readonly AsyncLocal<bool> DisableStoredReads = new();
    internal static readonly AsyncLocal<Action<string>?> StoredReadObserver = new();

    private IEnumerator<object?[]> OpenGroupInput(SqlSelectPlan scan, SqlGroupPlan group,
        SqlStatementContext statement, CancellationToken token)
        => (IEnumerator<object?[]>?)OpenStoredScan(scan, group, statement, token) ??
            StoredGroupRows(scan, statement, token).GetEnumerator();

    private IEnumerable<object?[]> FilteredRows(SqlSelectPlan scan, SqlStoredPredicate predicate,
        SqlExpressionEvaluator evaluator, SqlStatementContext statement, CancellationToken token)
    {
        using var stored = OpenStoredScan(scan, null, statement, token, evaluator, predicate);
        if (stored is not null)
        {
            while (stored.MoveNext()) { yield return stored.Current; }
            yield break;
        }
        foreach (var (_, row) in EnumerateRows(scan.Source, scan.Access, evaluator.SubqueryValues,
            statement, token))
        {
            if (evaluator.Matches(scan.Where, row)) { yield return row; }
        }
    }

    private static bool IsFullRead(SqlSelectPlan scan)
        => scan.Access.GetType() == typeof(SqlScanPath) ||
            scan.Access is SqlCoveredIndexPath { Seek.Keys.IsAll: true, Seek.Index.IsClustered: true,
                Seek: not SqlOrderedIndexPath };

    // Check before allocating an iterator. In particular a correlated WHERE
    // may mention only the enclosing row, once per execution of the subquery.
    private SqlStoredPredicate? StoredFilter(SqlSelectPlan scan)
    {
        if (scan.Where is null || _isDml || !IsFullRead(scan) || scan.Source.Reads is not { } reads)
        { return null; }
        var predicate = reads.Predicate(scan.Where);
        if (predicate is null) { StoredReadObserver.Value?.Invoke("predicate"); }
        return predicate;
    }

    // A recursive or correlated reader prepares subqueries in its own frame.
    // Only an entire, independent WHERE may move below that preparation. Leave
    // its candidate count at the original boundary during EXPLAIN ANALYZE.
    private SqlStoredPredicate? FrameFilter(SqlSelectPlan scan, SqlStatementContext statement)
        => statement.Metrics.IsAnalyzing ? null : StoredFilter(scan);

    private StoredScan? OpenStoredScan(SqlSelectPlan scan, SqlGroupPlan? group,
        SqlStatementContext statement, CancellationToken token, SqlExpressionEvaluator? evaluator = null,
        SqlStoredPredicate? predicate = null)
    {
        if (!IsFullRead(scan)) { return Skip("access path"); }
        if (scan.Source.Reads is not { } reads || _isDml || ForceHeapForCoveredReads ||
            RowDecoded is not null || _definitions.ForceSelectRetentionBasePath)
        { return Skip("full row required"); }
        if (DisableStoredReads.Value) { return Skip("disabled"); }
        if (reads.Count == 0) { return Skip("version prefix"); }

        predicate ??= reads.Predicate(scan.Where);
        SqlStoredPredicate?[]? filters = null;
        bool aggregate = group is not null && CanReadAggregates(group, reads, out filters);
        if (!aggregate && predicate is null)
        {
            if (group is null) { return Skip("predicate"); }
            // Even a consumer that needs the object row can borrow the record
            // during decoding. Amortize the page scan setup across several pages.
            if (scan.Table.ClusteredIndex is not null || _storage.GetOwnerPageCount(scan.Table.ObjectId) <= 1)
            { return Skip("aggregate input"); }
        }

        var leaf = scan.Access as SqlCoveredIndexPath ?? FindCoveredAccess(scan.Source, null, token);
        if (leaf is { Seek.Index.IsClustered: false }) { return Skip("secondary index"); }
        reads.Close();
        StoredReadObserver.Value?.Invoke(aggregate ? "aggregate" : predicate is null ? "decode" : "filter");
        return new StoredScan(this, scan, group is not null, predicate, aggregate ? group : null,
            filters, leaf, statement, token, evaluator);

        static StoredScan? Skip(string reason)
        {
            StoredReadObserver.Value?.Invoke(reason);
            return null;
        }
    }

    private static bool CanReadAggregates(SqlGroupPlan group, SqlReadColumns reads,
        out SqlStoredPredicate?[]? filters)
    {
        filters = null;
        for (int i = 0; i < group.Keys.Count; i++)
        {
            if (group.Keys[i].Value is not SqlBoundColumn key || !Stored(key)) { return false; }
        }
        for (int i = 0; i < group.Aggregates.Count; i++)
        {
            var call = group.Aggregates[i];
            if (call.IsBuffered || call.Function is not (SqlCountFunction or SqlSumFunction or SqlExtremumFunction) ||
                call.Arguments is not ([] or [SqlBoundColumn]) ||
                call.Arguments is [SqlBoundColumn argument] && !Stored(argument)) { return false; }
            if (call.Filter is not null)
            {
                if (reads.Predicate(call.Filter) is not { Complete: true } filter) { return false; }
                (filters ??= new SqlStoredPredicate?[group.Aggregates.Count])[i] = filter;
            }
        }
        return true;

        bool Stored(SqlBoundColumn column)
            => (uint)column.Ordinal < (uint)reads.End && reads.Contains(column.Ordinal) &&
                !reads.Table.Columns[column.Ordinal].IsVirtual;
    }

    // A consumer either asks for the current object row or consumes the components
    // synchronously. Nothing borrowed from this scan enters a group or a spool.
    [DebuggerDisplay("Stored scan of {_scan.Table.Name,nq}")]
    [DebuggerTypeProxy(typeof(DebugView))]
    private sealed partial class StoredScan : IEnumerator<object?[]>
    {
        private readonly SqlPlanExecutor _owner;
        private readonly SqlSelectPlan _scan;
        private readonly SqlReadColumns _reads;
        private readonly SqlStatementMetrics _metrics;
        private readonly TransactionSnapshot _snapshot;
        private readonly SqlAnalysisFrame? _frame;
        private readonly bool _groupInput;
        private readonly SqlExpressionEvaluator _evaluator;
        private readonly SqlStoredPredicate? _predicate;
        private readonly SqlGroupPlan? _group;
        private readonly SqlStoredPredicate?[]? _filters;
        private readonly SqlBoundTable _definition;
        private readonly SqlIndexColumns? _layout;
        private readonly StorageUnitScan? _units;
        private readonly BTreeCursor? _tree;
        private readonly CancellationToken _token;
        private SqlRowCodec.StoredRow _row;
        private object?[]? _values;
        private bool _done;
        private bool _counted;
        private bool _closed;

        internal StoredScan(SqlPlanExecutor owner, SqlSelectPlan scan, bool groupInput,
            SqlStoredPredicate? predicate, SqlGroupPlan? group, SqlStoredPredicate?[]? filters,
            SqlCoveredIndexPath? leaf, SqlStatementContext statement, CancellationToken token,
            SqlExpressionEvaluator? evaluator)
        {
            RuntimeHelpers.EnsureSufficientExecutionStack();
            _owner = owner;
            _scan = scan;
            _reads = scan.Source.Reads!;
            _metrics = statement.Metrics;
            _snapshot = statement.Snapshot;
            _groupInput = groupInput;
            _predicate = predicate;
            _group = group;
            _filters = filters;
            _token = token;
            owner.ContainsLike |= scan.ContainsLike;
            owner._metrics = _metrics;
            _evaluator = evaluator ?? owner.ExecutionEvaluator(owner._subqueryValues, token);
            _definition = owner._definitions.Get(scan.Table, token);
            _layout = leaf?.Columns;
            _metrics.AccessPath = scan.Access is SqlCoveredIndexPath covered ? $"seek:{covered.Seek.Index.Name}" : "scan";
            if (leaf is null) { _units = owner._storage.GetUnitScan(scan.Table.ObjectId, token); }
            else { _tree = leaf.Tree.OpenCursor(_snapshot, IndexKeyRange.All, false, cancellationToken: token); }
            _row = new(owner, _definition, _reads, _layout, owner._catalog.DefaultCollation);
            if (groupInput && _metrics.IsAnalyzing) { _frame = _metrics.BeginAnalysisFrame(); }
        }

        internal bool Aggregating => _group is not null;

        public object?[] Current => _values ??= Materialize();
        object IEnumerator.Current => Current;
        public void Reset() => throw new NotSupportedException();

        public bool MoveNext()
        {
            if (_done) { return false; }
            // A failing predicate ends this producer. A consumer failure instead
            // drains the remaining predicates through the ordinary group finally.
            _done = true;
            try
            {
                while (NextVersion())
                {
                    _values = null;
                    if (_predicate is not null && !_predicate.Matches(ref _row, _evaluator)) { continue; }
                    if (_scan.Where is not null && _predicate is not { Complete: true } &&
                        !_evaluator.Matches(_scan.Where, Current)) { continue; }
                    _done = false;
                    return true;
                }
            }
            catch (Exception defect) when (defect is DatabaseTypeException or ArgumentException or OverflowException)
            { _ = Materialize(); throw; }
            if (_frame is not null)
            { _metrics.Analysis(_scan)!.Candidates += _metrics.RecordsExamined - _frame.StartRecords - _frame.ChildRecords; }
            Close();
            return false;
        }

        private bool NextVersion()
        {
            if (_units is null)
            {
                if (!_tree!.MoveNextAsync().GetAwaiter().GetResult()) { return false; }
                _metrics.RecordsExamined++;
                _metrics.RecordRowRead();
                _row.BeginClustered(_tree.CurrentKey.Encoded, _tree.CurrentPayload);
                return true;
            }

            _counted = false;
            ulong owner = _reads.Table.ObjectId;
            while (_units.MoveNext())
            {
                var record = _units.Current;
                if (!SqlRowCodec.TryReadStamps(record.Span, owner, out var writer, out var deleter))
                {
                    _metrics.RecordBaseFetch(_reads);
                    _metrics.RecordRowRead();
                    _ = Materialize(); // The ordinary header decoder reports the exact defect.
                }
                if (!IsVisibleVersion(writer, deleter, _snapshot))
                {
                    _metrics.RecordBaseFetch();
                    _metrics.RecordsExamined++;
                    continue;
                }
                _metrics.RecordBaseFetch(_reads);
                _metrics.RecordsExamined++;
                _metrics.RecordRowRead();
                _counted = true;
                _row.Begin(record, SqlRowCodec.VersionPrefixSize);
                return true;
            }
            return false;
        }

        // A failed component walk is diagnosed by the ordinary decoder against
        // the same confirmed bytes. A producer failure must not drain more rows.
        private object?[] Materialize()
        {
            try { return DecodeCurrent(); }
            catch (StorageCorruptionException)
            {
                _done = true;
                if (_counted) { _metrics.RecordsExamined--; }
                throw;
            }
        }

        private object?[] DecodeCurrent()
        {
            if (_units is null)
            {
                return _owner.DecodeClustered(_scan.Table, _layout!, new SqlRowId(_tree!.CurrentEntryReference),
                    _tree.CurrentKey.Encoded.Span, _tree.CurrentPayload.Span, _reads, _token, counted: true);
            }
            var id = SqlRowId.Stored(_units.PageId, _units.SlotIndex);
            var values = SqlRowCodec.DecodeStored(_units.Current.Span, id, _scan.Table, out _, out _,
                out int stored, _owner, reads: _reads);
            if (stored < _reads.End || _scan.Table.HasVirtualColumns)
            { _owner.CompleteRow(_scan.Table, values, _definition.MissingValues, stored, _reads); }
            return values;
        }

        public void Dispose() => Close();

        private void Close()
        {
            if (_closed) { return; }
            _closed = true;
            _units?.Dispose();
            _tree?.DisposeAsync().GetAwaiter().GetResult();
            _row.Dispose();
            _cache.Dispose();
            _values = null;
            if (_groupInput) { _owner._definitions.ObserveSelectRetention?.Invoke("group-input", true, 0); }
            if (_frame is not null) { _metrics.EndAnalysisFrame(_frame); }
        }

        private sealed class DebugView
        {
            public DebugView(StoredScan scan) { _ = scan; }
        }
    }
}
