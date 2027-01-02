using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;

using Assimalign.Cohesion.Database.Indexing;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal sealed partial class SqlPlanExecutor
{
    private const int replayLimit = 64;
    private const int walkLimit = 64;
    private const int distantLimit = 8;

    private bool CanContinue(SqlJoinPlan plan, SqlJoinIndexPath access)
    {
        for (var frame = _subqueryValues; frame is not null; frame = frame.Parent)
        { if (frame.HasCorrelatedQueries) { return false; } }
        if (_catalog.DisableReadOrder || RecursiveState is not null ||
            plan.Bindings[access.InnerBinding].IsTarget || ForceHeapForCoveredReads || plan.ContainsRecursion)
        { return false; }
        int first = plan.FirstBinding;
        return !Unique(plan.Inputs[first].Access) &&
            plan.InputEstimates?[first] is not { IsComplete: true, Count: <= 16 } &&
            plan.Inputs[first].Access is not SqlOuterSeekPath and not SqlKeyedRowsPath;
    }

    // A unique driver never asks for the same non-NULL key twice. Avoid charging
    // and releasing replay rows on this common primary-to-foreign-key walk.
    private bool UniqueDriverKey(SqlJoinPlan plan, SqlJoinIndexPath path, int level)
    {
        if (level != 0 || path.OuterOrdinals.Count != 1) { return false; }
        var first = plan.Bindings[plan.FirstBinding];
        if (first.Source.Table is not { } table) { return false; }
        int column = path.OuterOrdinals[0] - first.Offset;
        if ((uint)column >= (uint)table.Columns.Count) { return false; }
        var indexes = _catalog.GetPlanningIndexes(table.ObjectId);
        for (int i = 0; i < indexes.Count; i++)
        {
            if (indexes[i] is { IsUnique: true, Predicate: null, Posting: null, ColumnNames.Count: 1 } index &&
                string.Equals(index.ColumnNames[0], table.Columns[column].Name, StringComparison.OrdinalIgnoreCase))
            { return true; }
        }
        return false;
    }

    // The join owns this object. The stack closes a logical probe with Dispose
    // and releases the physical cursor in Close, including on early exit.
    [DebuggerDisplay("Index loop, retained bytes = {OptionalBytes}")]
    [DebuggerTypeProxy(typeof(IndexLoop.DebugView))]
    internal sealed class IndexLoop : IEnumerator<object?[]>
    {
        private readonly SqlPlanExecutor _executor;
        private readonly SqlRelationSource _source;
        private readonly SqlJoinIndexPath _path;
        private readonly SqlStatementContext _statement;
        private readonly CancellationToken _token;
        private readonly SqlIndexColumns? _covered;
        private readonly IReadOnlyList<SqlBoundExpression?> _defaults;
        private readonly BTreeIndex _tree;
        private readonly DatabaseKeyWriter _writer = new();
        private readonly object?[] _values;
        private readonly List<object?[]>? _matches;
        private SqlSelectMemory _memory;
        private byte[] _last = new byte[32], _next = new byte[32];
        private int _length, _distant, _position;
        private bool _ready, _completed, _replay, _keep;
        private BTreeCursor? _cursor;
        private IEnumerator<(SqlRowId Row, object?[] Values)>? _bounded;
        internal IndexLoop? Previous;
        internal long OptionalBytes => _memory.Bytes;
        public object?[] Current { get; private set; } = null!;
        object IEnumerator.Current => Current;

        internal IndexLoop(SqlPlanExecutor executor, SqlRelationSource source, SqlJoinIndexPath path,
            BTreeIndex tree, SqlStatementContext statement, CancellationToken token, bool unique)
        {
            _executor = executor;
            _source = source;
            _path = path;
            _tree = tree;
            _statement = statement;
            _token = token;
            _values = new object?[path.OuterOrdinals.Count];
            _defaults = executor._definitions.Get(source.Table!, token).MissingValues;
            _covered = executor.Cover(source, path.Index, token, out var resolved);
            if (!ReferenceEquals(tree, resolved)) { _covered = null; }
            source.Reads?.Close();
            if (!unique) { _matches = []; }
            statement.Metrics.StartLoop(this);
        }

        internal IEnumerator<object?[]> Probe(object?[] outer)
        {
            _position = 0;
            _replay = false;
            _writer.Reset();
            for (int i = 0; i < _values.Length; i++)
            {
                var column = _path.InnerColumns[i];
                if (SqlLargeValue.Read(outer[_path.OuterOrdinals[i]]) is not { } original ||
                    ProbeValue(original, column) is not { } value) { return Empty(); }
                _values[i] = value;
                if (_distant >= distantLimit) { continue; }
                int offset = _writer.Length;
                SqlRowCodec.AppendKeyValue(_writer, column.Type.Type, value, column.Collation ?? _executor._catalog.DefaultCollation);
                if (_next.Length < _writer.Length) { Array.Resize(ref _next, Math.Max(2 * _next.Length, _writer.Length)); }
                var bytes = _next.AsSpan(offset, _writer.Length - offset);
                _writer.WrittenSpan[offset..].CopyTo(bytes);
                SqlIndexKeyEncoding.Transform(bytes, _path.Index.KeyOrders[i]);
            }
            if (_distant >= distantLimit) { Bound(); return this; }
            int order = _next.AsSpan(0, _writer.Length).SequenceCompareTo(_last.AsSpan(0, _length));
            if (order == 0 && _completed && _keep) { _replay = true; _distant = 0; return this; }
            Evict();
            _keep = _matches is not null;
            _completed = false;
            (_last, _next) = (_next, _last);
            _length = _writer.Length;
            if (_cursor is not null && order > 0)
            {
                int skipped = 0;
                while (_ready && Compare() < 0 && skipped++ < walkLimit) { Advance(); }
                if (!_ready || Compare() >= 0) { _distant = 0; return this; }
            }
            if (_cursor is not null)
            {
                CloseCursor();
                if (order == 0) { _distant = 0; }
                else if (++_distant >= distantLimit) { Bound(); return this; }
            }
            _statement.Metrics.DescendLoop();
            _cursor = _tree.OpenCursor(_statement.Snapshot, new IndexKeyRange(new IndexKey(_last.AsMemory(0, _length)), null),
                cancellationToken: _token);
            Advance();
            return this;
        }

        private static IEnumerator<object?[]> Empty() => ((IEnumerable<object?[]>)Array.Empty<object?[]>()).GetEnumerator();

        private void Bound()
        {
            _statement.Metrics.DescendLoop();
            _bounded = _executor.SeekRows(_source, new SqlIndexSeekPath(_path.Index, _values), _tree, _statement, _token)
                .GetEnumerator();
        }

        // Encoded components are self-delimiting. A key that begins with all
        // supplied components matches regardless of its remaining columns.
        private int Compare()
        {
            var key = _cursor!.CurrentKey.Encoded.Span;
            return key[..Math.Min(key.Length, _length)].SequenceCompareTo(_last.AsSpan(0, _length));
        }

        private void Advance() => _ready = _cursor!.MoveNextAsync(_token).GetAwaiter().GetResult();

        public bool MoveNext()
        {
            if (_replay)
            {
                if (_keep)
                {
                    if (_position >= _matches!.Count) { return false; }
                    Current = _matches[_position++];
                    return true;
                }
                // Another owner needed the grant during replay. Reopen the same
                // snapshot and skip the already delivered physical matches.
                _replay = false;
                Bound();
                for (int i = 0; i < _position; i++) { if (!_bounded!.MoveNext()) { return false; } }
            }
            if (_bounded is not null)
            {
                if (!_bounded.MoveNext()) { return false; }
                Current = _bounded.Current.Values;
                return true;
            }
            if (_position > 0) { Advance(); }
            while (_ready && Compare() == 0)
            {
                var item = Read();
                if (item is null) { Advance(); continue; }
                if (_keep)
                {
                    if (_matches!.Count == replayLimit) { Evict(); }
                    else
                    {
                        try
                        {
                            _executor.RetainSelectRow(ref _memory, item);
                            if (_keep) { _matches.Add(item); }
                            else { _executor.ReleaseSelectMemory(ref _memory); }
                        }
                        catch (SqlExecutionException e) when (e.Diagnostics[0].Code == SqlExecutionException.StatementMemoryBudgetCode)
                        { Evict(); }
                    }
                }
                Current = item;
                _position++;
                return true;
            }
            _completed = true;
            return false;
        }

        private object?[]? Read()
        {
            var cursor = _cursor!;
            var id = new SqlRowId(cursor.CurrentEntryReference);
            if (_covered is not null)
            { return _executor.ReadLeaf(_source.Reads!, _covered, _statement, id, cursor.CurrentKey.Encoded.Span, cursor.CurrentPayload.Span, _token).Values; }
            var table = _source.Table!;
            if (table.ClusteredIndex is { } main)
            {
                if (_path.Index.IsClustered)
                {
                    _statement.Metrics.RecordsExamined++;
                    return _executor.DecodeClustered(table, _executor._definitions.Get(table, _token).GetIndex(main),
                        id, cursor.CurrentKey.Encoded.Span, cursor.CurrentPayload.Span, _source.Reads, _token);
                }
                return _executor.FetchClustered(table, _source.Reads, id, SqlRowVersions.ReadClusteringKey(cursor.CurrentPayload.Span),
                    _statement.Snapshot, _statement, true, _token)?.Values;
            }
            return _executor.TryReadSeekRow(table, _source.Reads, id, _statement.Snapshot, _statement, _defaults, false,
                out var row) ? row.Values : null;
        }

        internal void Evict()
        {
            _matches?.Clear();
            _keep = false;
            _executor.ReleaseSelectMemory(ref _memory);
        }

        public void Reset() => throw new NotSupportedException();
        public void Dispose()
        {
            Current = null!;
            _bounded?.Dispose();
            _bounded = null;
        }

        private void CloseCursor()
        {
            if (_cursor is null) { return; }
            _cursor.DisposeAsync().GetAwaiter().GetResult();
            _cursor = null;
        }

        private sealed class DebugView
        {
            public DebugView(IndexLoop loop) { _ = loop; }
        }

        internal void Close()
        {
            try { Dispose(); CloseCursor(); }
            finally { Evict(); _statement.Metrics.EndLoop(this); }
        }
    }
}
