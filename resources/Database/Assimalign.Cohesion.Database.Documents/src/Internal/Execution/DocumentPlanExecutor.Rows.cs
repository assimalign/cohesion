using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Documents.Language;
using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Documents.Internal;

internal static partial class DocumentPlanExecutor
{
    // Projects a row and charges its values. The values can still borrow from the row's documents.
    private static async ValueTask<object?[]> ProjectAsync(DocumentLogicalPlan logical, DocumentEvaluationContext row,
        DocumentGroup? group, DocumentExpressionEvaluator evaluator, DocumentNestedExecutionContext? nested,
        DocumentAggregateMemory.Reservation retained)
    {
        var memory = evaluator.Memory;
        bool bareValue = DocumentRowWriter.WritesBareValue(logical.Query);
        retained.Charge(192L + logical.Projections.Count * 32L);
        var values = new object?[logical.Projections.Count];
        for (int index = 0; index < values.Length; index++)
        {
            var expression = logical.Projections[index].Expression;
            long before = memory.Bytes - (nested?.RetainedBytes ?? 0);
            object? value;
            try
            {
                value = nested is null ? evaluator.EvaluateProjection(expression, row, group, bareValue)
                    : await evaluator.EvaluateProjectionAsync(expression, row, group, bareValue, nested).ConfigureAwait(false);
            }
            finally { memory.Release(memory.Bytes - (nested?.RetainedBytes ?? 0) - before); }
            if (logical.Query.IsValue && value is DocumentMissing) { value = null; }
            retained.Retain(value);
            values[index] = value;
        }
        return values;
    }

    private static void OwnValues(DocumentLogicalPlan logical, object?[] values, DocumentEvaluationContext row,
        DocumentGroup? group = null)
    {
        for (int i = 0; i < values.Length; i++)
        {
            if (values[i] is not JsonElement json) { continue; }
            values[i] = group?.OwnsKey(json) == true || FillsItsBuffer(logical.Query, logical.Projections[i].Expression, json, row)
                ? json.Clone() : DocumentJsonValue.Own(json);
        }
    }

    // The row pays for the entire buffer of these values, so it can share it: the row's own
    // document, a joined document, and an array or object that the statement built.
    private static bool FillsItsBuffer(OqlSelectExpression query, OqlExpression expression, JsonElement json,
        DocumentEvaluationContext row)
        => expression switch
        {
            OqlArrayExpression or OqlObjectExpression or OqlSubqueryExpression => true,
            OqlComprehensionExpression { IsFirst: false } or OqlCallExpression { Name: "ARRAY_AGG" } => true,
            OqlNavigationExpression { IsSlice: true } => true,
            OqlStarExpression when row.Bindings is not null => true,
            OqlPathExpression { Segments: [{ Name: string name }] } when name == query.GroupAs || IsJoined(query, name) => true,
            _ => row.Content.ValueKind != JsonValueKind.Undefined &&
                JsonMarshal.GetRawUtf8Value(json) == JsonMarshal.GetRawUtf8Value(row.Content),
        };

    private static bool IsJoined(OqlSelectExpression query, string name)
    {
        for (int i = 0; i < query.Bindings.Count; i++)
        {
            if (query.Bindings[i] is OqlJoinExpression && query.Bindings[i].Variable == name) { return true; }
        }
        return false;
    }

    private static bool ReturnsWholeDocument(OqlSelectExpression query)
        => query.Projections.Count == 1 && query.Projections[0].Expression is OqlStarExpression;

    // How many rows a page needs, together with the rows before it. Null when it needs all of them.
    private static int? RowsNeeded(long offset, long? limit)
        => limit is long count && offset <= int.MaxValue && count <= int.MaxValue - offset ? (int)(offset + count) : null;

    // The rows are those of the page, and they own their values.
    private static DocumentQueryResult CreateResult(DocumentLogicalPlan logical, List<EvaluatedRow> rows,
        CancellationToken cancellationToken, long affectedCount = -1, DocumentAggregateMemory? memory = null, long retainedBytes = 0)
    {
        var values = rows.ConvertAll(row => row.Values);
        var columns = new DatabaseColumn[logical.Projections.Count];
        for (int i = 0; i < columns.Length; i++)
        {
            columns[i] = new DatabaseColumn
            {
                Name = logical.Projections[i].Name,
                Ordinal = i,
                Type = SettleColumn(values, i, logical.Projections[i].Type, cancellationToken),
            };
        }
        return new DocumentQueryResult(columns, values, DocumentRowWriter.WritesBareValue(logical.Query),
            ReturnsWholeDocument(logical.Query) ? rows.ConvertAll(row => row.RawContent) : null, affectedCount, memory, retainedBytes);
    }

    // A column has the type of the values in the rows that are returned, or its planned type when no
    // row has a value. Int64 and Decimal together are Decimal. Any other mix has no type.
    private static DatabaseType SettleColumn(List<object?[]> rows, int ordinal, DatabaseType planned, CancellationToken cancellationToken)
    {
        var type = DatabaseType.Null;
        bool hasInteger = false;
        bool isMixed = false;
        foreach (var row in rows)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var next = GetType(row[ordinal]);
            if (next == DatabaseType.Null) { continue; }
            hasInteger |= next == DatabaseType.Int64;
            if (isMixed || next == type) { continue; }
            if (type == DatabaseType.Null) { type = next; }
            else if (type is DatabaseType.Int64 or DatabaseType.Decimal && next is DatabaseType.Int64 or DatabaseType.Decimal) { type = DatabaseType.Decimal; }
            else { (type, isMixed) = (DatabaseType.Null, true); }
        }
        if (type == DatabaseType.Null && !isMixed) { return planned; }

        // JSON has one number kind. An Int64 header is the evidence the client uses
        // to recover long values; other numeric cells use the decimal scalar domain.
        if (hasInteger && type != DatabaseType.Int64)
        {
            foreach (var row in rows)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (row[ordinal] is long integer) { row[ordinal] = (decimal)integer; }
            }
        }
        return type;
    }

    private static DatabaseType GetType(object? value) => value switch
    {
        bool => DatabaseType.Boolean,
        long => DatabaseType.Int64,
        decimal => DatabaseType.Decimal,
        string => DatabaseType.String,
        JsonElement => DatabaseType.Json,
        _ => DatabaseType.Null,
    };

    // A projection that names a value cannot fail and runs no query and no function.
    private static bool NamesValue(DocumentProjection projection)
        => projection.Expression is OqlPathExpression or OqlMetaExpression or OqlStarExpression or
            OqlParameterExpression or OqlLiteralExpression or OqlMissingExpression;

    // A row of the result, and what the result pays for it.
    private readonly record struct EvaluatedRow(object?[] Values, ReadOnlyMemory<byte> RawContent, long RetainedBytes = 0);

    // A row or a group before its projection.
    private readonly record struct StagedRow(DocumentEvaluationContext Document, DocumentGroup? Group);

    // A row of an ORDER BY, and what it holds together with its keys. Without its projection it waits
    // for the end and keeps its source.
    private readonly record struct OrderedRow(EvaluatedRow? Projected, StagedRow Source, SharedSource? Shared, long RetainedBytes);

    // The rows of one source document share it and the items of its outer bindings, so they pay for
    // these together. The last of them to leave a page gives the memory back.
    private sealed class SharedSource
    {
        public int Rows { get; set; }
        public long Bytes { get; set; }
    }

    // The rows a select returns. A row is kept only when the result can still contain it. It then owns
    // its values, because the documents they came from are lent until the next row.
    [DebuggerDisplay("Count = {Count}")]
    [DebuggerTypeProxy(typeof(SelectedRows.DebugView))]
    private sealed class SelectedRows : IDisposable
    {
        private readonly DocumentLogicalPlan _logical;
        private readonly DocumentExpressionEvaluator _evaluator;
        private readonly DocumentNestedExecutionContext? _nested;
        private readonly CancellationToken _cancellationToken;
        private readonly DocumentAggregateMemory.Reservation _retained;
        private readonly DocumentOrderedRows<OrderedRow>? _ordered;
        private readonly List<EvaluatedRow> _rows = [];
        private readonly HashSet<object?[]>? _seen;
        private readonly bool _keepsRows;
        private readonly bool _sharesDocument;
        private readonly bool _bindsAliases;
        private readonly bool _projectsFirst;
        private readonly bool _projectsLast;
        private readonly bool _ordersById;
        private readonly long _needed;
        private long _skipped;

        // The last row that a page has kept for its projection, and the lent row it was made from.
        private SharedSource? _shared;
        private DocumentEvaluationContext _kept;
        private DocumentEvaluationContext _borrowed;

        /// <summary>
        /// Initializes a new instance of the <see cref="SelectedRows"/> class.
        /// </summary>
        /// <param name="logical">The select.</param>
        /// <param name="evaluator">The evaluator of the select.</param>
        /// <param name="nested">The nested statement context, or null for a plain select.</param>
        /// <param name="isOrdered">Whether the rows arrive in the order of the select.</param>
        /// <param name="keepsRows">Whether the caller keeps its rows. Otherwise each is lent until the next one.</param>
        /// <param name="ordersById">Whether rows with equal keys can arrive in another order than that of their ids.</param>
        /// <param name="cancellationToken">The statement cancellation token.</param>
        public SelectedRows(DocumentLogicalPlan logical, DocumentExpressionEvaluator evaluator, DocumentNestedExecutionContext? nested,
            bool isOrdered, bool keepsRows, bool ordersById, CancellationToken cancellationToken)
        {
            var query = logical.Query;
            _logical = logical;
            _evaluator = evaluator;
            _nested = nested;
            _cancellationToken = cancellationToken;
            _keepsRows = keepsRows;
            _ordersById = ordersById;
            _retained = evaluator.Memory.Reserve();
            if (query.IsDistinct) { _seen = new HashSet<object?[]>(new DocumentValueEquality(cancellationToken)); }
            if (!isOrdered)
            {
                _ordered = new DocumentOrderedRows<OrderedRow>(query.OrderBy, RowsNeeded(logical.Offset, logical.Limit));

                // A subquery of the ORDER BY sees the projections by their names, and VALUE sorts its
                // projected value, in which MISSING has become NULL. DISTINCT compares the projections of
                // all rows, so whether one of them fails does not depend on the order of the rows.
                bool computes = !logical.Projections.All(NamesValue);
                _bindsAliases = nested is not null && query.OrderBy.Any(order => DocumentPlanner.ContainsSubquery(order.Expression));
                _projectsFirst = _bindsAliases || query.IsValue && logical.ProjectedOrdering.Contains(true) || _seen is not null && computes;

                // A projection that can fail or that costs something runs only for the rows that are
                // returned, so a row that can still leave the page keeps its document instead.
                _projectsLast = computes && !_projectsFirst && (logical.Limit is not null || logical.Offset > 0);
            }

            // The row then pays for its whole document, and a value can share it.
            _sharesDocument = keepsRows || _projectsLast ? !ScansParameter(query) : ReadsDocuments(query);

            // DISTINCT has to know the rows before the page as well.
            _needed = logical.Limit is not long limit ? long.MaxValue
                : _seen is null ? limit : limit > long.MaxValue - logical.Offset ? long.MaxValue : logical.Offset + limit;
        }

        public int Count => _ordered?.Count ?? _rows.Count;

        /// <summary>
        /// Gets whether no later row can change the result.
        /// </summary>
        public bool IsComplete => _ordered is null && _rows.Count >= _needed;

        /// <summary>
        /// Gets whether a row is read again after it was added.
        /// </summary>
        public bool KeepsSources => _projectsLast;

        public ValueTask AddAsync(DocumentEvaluationContext row, DocumentGroup? group = null)
        {
            _cancellationToken.ThrowIfCancellationRequested();
            if (_ordered is not null) { return AddOrderedAsync(row, group); }
            if (_seen is not null || _skipped >= _logical.Offset) { return AddProjectedAsync(row, group); }

            // Nothing has to see the rows before the page.
            _skipped++;
            return ValueTask.CompletedTask;
        }

        /// <summary>
        /// Makes the result of the rows, which takes over their memory.
        /// </summary>
        public async ValueTask<DocumentQueryResult> CompleteAsync()
        {
            if (_ordered is not null)
            {
                var page = _ordered.ToOrderedList();
                for (int index = (int)Math.Min(_logical.Offset, page.Count); index < page.Count; index++)
                {
                    _cancellationToken.ThrowIfCancellationRequested();
                    if (page[index].Projected is { } projected) { _rows.Add(projected); continue; }
                    var (document, group) = page[index].Source;
                    await AddProjectedAsync(document, group).ConfigureAwait(false);
                }
            }
            else if (_seen is not null) { _rows.RemoveRange(0, (int)Math.Min(_logical.Offset, _rows.Count)); }
            long bytes = 0;
            foreach (var row in _rows) { bytes += row.RetainedBytes; }

            // The keys, the documents and the rows before the page are not part of the result.
            _retained.Rewind(bytes);
            var result = CreateResult(_logical, _rows, _cancellationToken, memory: _evaluator.Memory, retainedBytes: bytes);
            _retained.Detach();
            return result;
        }

        /// <summary>
        /// Forgets the rows of an access path that cannot deliver the page.
        /// </summary>
        public void Clear()
        {
            _ordered?.Clear();
            _rows.Clear();
            _seen?.Clear();
            (_shared, _kept, _borrowed, _skipped) = (null, default, default, 0);
            _retained.Rewind(0);
        }

        public void Dispose() => _retained.Dispose();

        private async ValueTask AddProjectedAsync(DocumentEvaluationContext row, DocumentGroup? group)
        {
            long before = _retained.Bytes;
            var values = await ProjectAsync(_logical, row, group, _evaluator, _nested, _retained).ConfigureAwait(false);
            if (Own(values, row, group, before) is { } projected) { _rows.Add(projected); }
        }

        private async ValueTask AddOrderedAsync(DocumentEvaluationContext row, DocumentGroup? group)
        {
            long before = _retained.Bytes;
            var values = _projectsFirst ? await ProjectAsync(_logical, row, group, _evaluator, _nested, _retained).ConfigureAwait(false) : null;
            var keys = await GetKeysAsync(row, group, values).ConfigureAwait(false);
            string? id = _ordersById ? row.Id : null;
            if (!_ordered!.Admits(keys, id)) { _retained.Rewind(before); return; }
            EvaluatedRow? projected = null;
            if (!_projectsLast)
            {
                values ??= await ProjectAsync(_logical, row, group, _evaluator, _nested, _retained).ConfigureAwait(false);
                projected = Own(values, row, group, before);
                if (projected is null) { return; }
            }
            var shared = _projectsLast && !_keepsRows ? KeepSource(row) : null;
            long bytes = shared is null ? _retained.Bytes - before : 0;
            if (_ordered.TryRemoveLast(out var last))
            {
                if (last.Projected is { } removed) { _seen?.Remove(removed.Values); }
                long freed = last.RetainedBytes;
                if (last.Shared is { } left && --left.Rows == 0) { freed += left.Bytes; }
                _retained.Rewind(_retained.Bytes - freed);
            }
            before = _retained.Bytes;
            _retained.Charge(32L + keys.Length * 16L);
            for (int index = 0; index < keys.Length; index++)
            {
                _retained.Retain(keys[index]);

                // A part of a key would hold the whole key after the group has given its memory back.
                if (keys[index] is JsonElement json) { keys[index] = group?.OwnsKey(json) == false ? DocumentJsonValue.Own(json) : json.Clone(); }
            }
            var source = _projectsLast ? new StagedRow(shared is null ? row : _kept, group) : default;
            _ordered.Add(new OrderedRow(projected, source, shared, bytes + _retained.Bytes - before), keys, id);
        }

        // Copies a row that waits for its projection. It adds its share to the rows of the same source.
        private SharedSource KeepSource(DocumentEvaluationContext row)
        {
            long before = _retained.Bytes;
            if (_shared is not null && !HaveOneSource(row, _borrowed)) { _shared = null; }
            _kept = KeepRow(_logical.Query, row, _evaluator, _nested, _retained, _shared is null ? null : _kept, _shared is null ? default : _borrowed);
            _borrowed = row;
            _shared ??= new SharedSource();
            _shared.Rows++;
            _shared.Bytes += _retained.Bytes - before;
            return _shared;
        }

        // Null when DISTINCT has the same values already.
        private EvaluatedRow? Own(object?[] values, DocumentEvaluationContext row, DocumentGroup? group, long before)
        {
            // The set holds the array, so it has the copies as well once the values are owned.
            if (_seen is not null && !_seen.Add(values)) { _retained.Rewind(before); return null; }

            // A star keeps the original bytes as well as its JSON cell.
            var rawContent = ReturnsWholeDocument(_logical.Query) ? row.RawContent : default;
            _retained.Charge(rawContent.Length);
            OwnValues(_logical, values, _sharesDocument ? row : row with { Content = default }, group);
            return new EvaluatedRow(values, rawContent, _retained.Bytes - before);
        }

        // The keys can still borrow from the row, and their memory is given back until the row is kept.
        private async ValueTask<object?[]> GetKeysAsync(DocumentEvaluationContext row, DocumentGroup? group, object?[]? values)
        {
            var query = _logical.Query;
            var memory = _evaluator.Memory;
            var keys = new object?[query.OrderBy.Count];
            using var aliases = _bindsAliases ? memory.Reserve() : null;
            var previousBindings = _nested?.ProjectionBindings;
            var previousBase = _nested?.ProjectionBase;
            if (aliases is not null)
            {
                DocumentVariableBinding? bindings = null;
                for (int index = 0; index < query.Projections.Count; index++)
                {
                    if (query.Projections[index].Alias is not string name) { continue; }
                    aliases.Charge(64);
                    bindings = new DocumentVariableBinding(name, values![index], bindings);
                }
                _nested!.ProjectionBindings = bindings;
                _nested.ProjectionBase = row.Bindings;
            }
            long before = memory.Bytes - (_nested?.RetainedBytes ?? 0);
            try
            {
                for (int index = 0; index < keys.Length; index++)
                {
                    keys[index] = query.IsValue && _logical.ProjectedOrdering[index] ? values![0]
                        : _nested is null ? _evaluator.Evaluate(query.OrderBy[index].Expression, row, group)
                        : await _evaluator.EvaluateAsync(query.OrderBy[index].Expression, row, group, _nested).ConfigureAwait(false);
                }
            }
            finally
            {
                if (aliases is not null)
                {
                    _nested!.ProjectionBindings = previousBindings;
                    _nested.ProjectionBase = previousBase;
                }
                memory.Release(memory.Bytes - (_nested?.RetainedBytes ?? 0) - before);
            }
            return keys;
        }

        private sealed class DebugView
        {
            private readonly SelectedRows _target;

            public DebugView(SelectedRows value)
            {
                _target = value;
            }

            public int Count => _target.Count;
            public bool IsComplete => _target.IsComplete;
            public bool KeepsSources => _target.KeepsSources;
        }
    }

    // The order of the groups and of the partitions of a window. The keys have as many values on both sides.
    private static int CompareKeys(object?[] left, object?[] right, CancellationToken cancellationToken)
    {
        for (int index = 0; index < left.Length; index++)
        {
            int comparison = DocumentExpressionEvaluator.Compare(left[index], right[index], cancellationToken);
            if (comparison != 0) { return comparison; }
        }
        return 0;
    }
}
