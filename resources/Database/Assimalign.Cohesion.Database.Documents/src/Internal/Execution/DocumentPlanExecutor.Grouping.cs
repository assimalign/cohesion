using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Documents.Language;

namespace Assimalign.Cohesion.Database.Documents.Internal;

internal static partial class DocumentPlanExecutor
{
    // Puts the rows into their groups while they arrive. A method of its own, and not inlined: the frame of its
    // caller would hold the reader until the statement ends, and with it the whole array of a source expression.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async ValueTask<DocumentGroup[]> ReadGroupsAsync(DocumentDatabase database, DocumentOperation operation,
        DocumentStatementPlan plan, DocumentExpressionEvaluator evaluator, IReadOnlyDictionary<string, object?>? parameters,
        DocumentNestedExecutionContext? nested, DocumentAggregateMemory.Reservation retained, CancellationToken cancellationToken)
    {
        var table = new GroupTable(SourceLogical(plan), evaluator, nested, retained, cancellationToken);
        if (SourceLogical(plan).Query.GroupAs is not null)
        {
            // GROUP AS shows every row. All of them are there before the first one gets its group, so that the
            // groups do not count beside what the reader holds.
            foreach (var row in await KeepRowsAsync(database, operation, plan, evaluator, parameters, nested, retained, cancellationToken).ConfigureAwait(false))
            {
                await table.AddAsync(row).ConfigureAwait(false);
            }
            return table.ToArray();
        }
        await foreach (var row in SourceMatchesAsync(database, operation, plan, evaluator, parameters, nested, table.KeepsRows, cancellationToken).ConfigureAwait(false))
        {
            await table.AddAsync(row).ConfigureAwait(false);
        }
        return table.ToArray();
    }

    // The groups that HAVING accepts, in the order of their keys. A group gives its memory back after its
    // turn, unless the caller reads it again. The array of GROUP AS lives as long as its group.
    private static async IAsyncEnumerable<StagedRow> GroupsAsync(DocumentLogicalPlan logical, DocumentGroup[] groups,
        DocumentExpressionEvaluator evaluator, DocumentNestedExecutionContext? nested, DocumentAggregateMemory.Reservation retained,
        bool keepsGroups, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var query = logical.Query;
        for (int index = 0; index < groups.Length; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var group = groups[index];
            var row = group.Row;
            long others = retained.Bytes - group.Bytes;
            if (query.GroupAs is string name)
            {
                row = row.Bind(name, GroupWrapper(query, group.Rows!, retained, evaluator.Memory, cancellationToken));
                await group.AddRowsAsync().ConfigureAwait(false);
            }
            if (await MatchesAsync(query.Having, row, group, evaluator, nested).ConfigureAwait(false))
            {
                yield return new StagedRow(row, group);
                if (keepsGroups) { continue; }
            }
            retained.Rewind(others);
            groups[index] = null!;
        }
    }

    private static JsonElement GroupWrapper(OqlSelectExpression query, List<DocumentEvaluationContext> group,
        DocumentAggregateMemory.Reservation retained, DocumentAggregateMemory memory, CancellationToken cancellationToken)
    {
        try
        {
            var array = GroupArray(query, group, memory, cancellationToken);
            retained.Adopt(array.RetainedBytes);
            return array.Value;
        }
        catch (DocumentPlanningException error) when (error.Diagnostics[0].Start is null && query.Location is not null)
        { throw error.At(query.Location); }
    }

    private static long GroupValueBytes(object? value, HashSet<object>? retainedValues, DocumentAggregateMemory memory)
    {
        // Every key/alias slot retains its overhead. A new representation also owns
        // its payload and a tracking entry; sharing never follows structural equality.
        if (retainedValues is null) { return 64L + memory.ValueBytes(value); }
        if (value is null || !retainedValues.Add(value)) { return 64L; }
        return 128L + memory.ValueBytes(value);
    }

    private static (JsonElement Value, long RetainedBytes) GroupArray(OqlSelectExpression query, List<DocumentEvaluationContext> group,
        DocumentAggregateMemory memory, CancellationToken cancellationToken)
    {
        using var scratch = memory.Reserve();
        using var retained = memory.Reserve();
        scratch.Charge(128);
        var wrappers = new List<object?>();
        // Final JSON clone: ownership, array delimiters/tokens and commas. Wrapper
        // payloads/tokens are measured once, independently of their temporary owners.
        long arrayBytes = 128L + 2L + 24L + Math.Max(0, group.Count - 1);
        foreach (var member in group)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var wrapper = DocumentJsonValue.Object(Members(member));
            scratch.Retain(wrapper);
            arrayBytes += memory.ValueBytes(wrapper) - 128L;
            wrappers.Add(wrapper);
        }
        // The array coexists with scratch until serialization completes, then remains
        // live through HAVING, projection and ORDER BY. Reserve before materializing it.
        retained.Charge(64L + arrayBytes + 64L);
        var array = DocumentJsonValue.Array(wrappers);
        return (array, retained.Detach());

        IEnumerable<KeyValuePair<string, object?>> Members(DocumentEvaluationContext member)
        {
            yield return new(DocumentSourceName.Of(query), member.Content);
            // Bindings are distinct by planning, so their reverse linked-list order
            // affects only JSON member order, which is not part of object equality.
            for (var binding = member.Bindings; binding is not null; binding = binding.Parent)
            {
                cancellationToken.ThrowIfCancellationRequested();
                yield return new(binding.Name, binding.Value is DocumentEvaluationContext source ? source.Content : binding.Value);
            }
        }
    }

    // The groups of a select. A row is lent until the next one, so a group keeps the values of its keys and
    // the states of its aggregates, and a row only where the select reads it again.
    [DebuggerDisplay("Count = {Count}")]
    [DebuggerTypeProxy(typeof(GroupTable.DebugView))]
    private sealed class GroupTable
    {
        private readonly OqlSelectExpression _query;
        private readonly bool _readsRow;
        private readonly DocumentExpressionEvaluator _evaluator;
        private readonly DocumentNestedExecutionContext? _nested;
        private readonly DocumentAggregateMemory.Reservation _retained;
        private readonly CancellationToken _cancellationToken;
        private readonly DocumentExpressionEvaluator.GroupFold _fold;
        private readonly Dictionary<object?[], DocumentGroup> _groups;

        // Without GROUP BY all rows are one group, which is there without a row as well.
        private readonly DocumentGroup? _single;

        // The values of the keys of the last row.
        private readonly object?[] _keys;

        // The parts of lent documents that the last new group took as keys, and the copies made of them.
        private (JsonElement Lent, JsonElement Kept)[]? _copies;

        // Keys that have a name can share their values, repeated JSON views included. Null without names, so
        // that ordinary grouping has no such set.
        private readonly HashSet<object>? _named;
        private readonly int _names;

        // The last row that was kept, and the lent row it was made from.
        private DocumentEvaluationContext? _kept;
        private DocumentEvaluationContext _borrowed;

        /// <summary>
        /// Initializes a new instance of the <see cref="GroupTable"/> class.
        /// </summary>
        /// <param name="logical">The grouped select.</param>
        /// <param name="evaluator">The evaluator of the select.</param>
        /// <param name="nested">The nested statement context, or null for a plain select.</param>
        /// <param name="retained">Pays for the groups.</param>
        /// <param name="cancellationToken">The statement cancellation token.</param>
        public GroupTable(DocumentLogicalPlan logical, DocumentExpressionEvaluator evaluator, DocumentNestedExecutionContext? nested,
            DocumentAggregateMemory.Reservation retained, CancellationToken cancellationToken)
        {
            _query = logical.Query;
            _readsRow = logical.Grouping!.ReadsRow;
            _evaluator = evaluator;
            _nested = nested;
            _retained = retained;
            _cancellationToken = cancellationToken;
            _fold = new DocumentExpressionEvaluator.GroupFold(evaluator, logical.Grouping, nested, retained);
            _groups = new Dictionary<object?[], DocumentGroup>(new DocumentValueEquality(cancellationToken));
            _keys = new object?[_query.GroupBy.Count];
            _names = _query.GroupAliases.Count(name => name is not null);
            retained.Charge(256);
            if (_names > 0)
            {
                retained.Charge(128);
                _named = new HashSet<object>(GroupValueComparer.Instance);
            }
            if (_keys.Length == 0) { _single = AddGroup(default); }
        }

        public int Count => _groups.Count;

        /// <summary>
        /// Gets whether a row can be read again after the next one has arrived.
        /// </summary>
        public bool KeepsRows => _readsRow;

        public async ValueTask AddAsync(DocumentEvaluationContext row)
        {
            _cancellationToken.ThrowIfCancellationRequested();
            var group = _single ?? await FindGroupAsync(row).ConfigureAwait(false);
            row = BindKeys(row, _keys);
            if (group.Rows is not { } rows)
            {
                await _fold.AddAsync(group, row).ConfigureAwait(false);
                return;
            }
            ChargeMember();
            if (rows.Count == 0) { group.Row = row; }
            rows.Add(row);
        }

        /// <summary>
        /// Gets the groups in the order of their keys.
        /// </summary>
        public DocumentGroup[] ToArray()
        {
            DocumentGroup[] groups = [.. _groups.Values];

            // Rows arrive in the order of their ids, so keys that grow with the ids have their order already.
            int sorted = 1;
            while (sorted < groups.Length && CompareKeys(groups[sorted - 1].Keys, groups[sorted].Keys, CancellationToken.None) < 0) { sorted++; }
            if (sorted >= groups.Length) { return groups; }
            try
            {
                Array.Sort(groups, (left, right) => CompareKeys(left.Keys, right.Keys, _cancellationToken));
            }
            catch (InvalidOperationException error) when (error.InnerException is { } failure)
            {
                // Sort wraps what a comparison throws. The statement reports its own failure.
                ExceptionDispatchInfo.Throw(failure);
            }
            return groups;
        }

        private async ValueTask<DocumentGroup> FindGroupAsync(DocumentEvaluationContext row)
        {
            var memory = _evaluator.Memory;
            long before = memory.Bytes - (_nested?.RetainedBytes ?? 0);
            try
            {
                for (int index = 0; index < _keys.Length; index++)
                {
                    _keys[index] = _nested is null ? _evaluator.Evaluate(_query.GroupBy[index], row)
                        : await _evaluator.EvaluateAsync(_query.GroupBy[index], row, null, _nested).ConfigureAwait(false);
                }
            }
            finally { memory.Release(memory.Bytes - (_nested?.RetainedBytes ?? 0) - before); }
            return _groups.TryGetValue(_keys, out var group) ? group : AddGroup(row);
        }

        // A named value can belong to several groups, so it is paid for until the statement ends. Everything
        // else of a group leaves with it.
        private DocumentGroup AddGroup(DocumentEvaluationContext row)
        {
            bool keepsRows = _query.GroupAs is not null;
            long bytes = 192L + _keys.Length * 16L + (keepsRows ? 0 : _names * 64L);
            _retained.Charge(bytes);
            var keys = new object?[_keys.Length];
            for (int index = 0; index < keys.Length; index++)
            {
                keys[index] = KeepKey(index, row);
                long valueBytes = GroupValueBytes(keys[index], _named, _evaluator.Memory);
                _retained.Charge(valueBytes);
                bytes += _named is null ? valueBytes : 64L;
            }
            var group = _fold.CreateGroup(keys, keepsRows);
            group.Bytes += bytes;
            if (!keepsRows) { group.Row = BindKeys(_readsRow ? Keep(row) : default, keys); }
            _groups.Add(keys, group);
            return group;
        }

        // A key outlives its row, so a part of a lent document is copied. Groups that follow each other often
        // take the same part of one document, and then they share the copy.
        private object? KeepKey(int index, DocumentEvaluationContext row)
        {
            if (_keys[index] is not JsonElement json || _query.GroupAs is not null) { return _keys[index]; }
            ref var copy = ref (_copies ??= new (JsonElement, JsonElement)[_keys.Length])[index];
            if (!json.Equals(copy.Lent))
            {
                // An item of a source array is only a part of a buffer, although it is the whole row.
                var source = ReadsDocuments(_query) || ScansParameter(_query) ? row : row with { Content = default };
                copy = (json, FillsItsBuffer(_query, _query.GroupBy[index], json, source) ? json.Clone() : DocumentJsonValue.Own(json));
            }
            return copy.Kept;
        }

        private DocumentEvaluationContext Keep(DocumentEvaluationContext row)
        {
            var kept = KeepRow(_query, row, _evaluator, _nested, _retained, _kept, _borrowed);
            (_kept, _borrowed) = (kept, row);
            return kept;
        }

        // The names of the keys. The input of an aggregate can use them, so every row carries its own values.
        private DocumentEvaluationContext BindKeys(DocumentEvaluationContext row, object?[] keys)
        {
            if (_named is null) { return row; }
            for (int index = 0; index < keys.Length; index++)
            {
                if (_query.GroupAliases[index] is string name) { row = row.Bind(name, keys[index]); }
            }
            return row;
        }

        // A row of a GROUP AS in the list of its group, with the frames of its names.
        private void ChargeMember()
        {
            _retained.Charge(128);
            for (int index = 0; index < _query.GroupAliases.Count; index++)
            {
                if (_query.GroupAliases[index] is null) { continue; }
                _retained.Charge(64);
                _retained.Charge(GroupValueBytes(_keys[index], _named, _evaluator.Memory));
            }
        }

        private sealed class DebugView
        {
            private readonly GroupTable _target;

            public DebugView(GroupTable value)
            {
                _target = value;
            }

            public int Count => _target.Count;
            public bool KeepsRows => _target.KeepsRows;
        }
    }

    private sealed class GroupValueComparer : IEqualityComparer<object>
    {
        internal static GroupValueComparer Instance { get; } = new();

        public new bool Equals(object? left, object? right)
            => ReferenceEquals(left, right) || left is JsonElement leftJson && right is JsonElement rightJson && leftJson.Equals(rightJson);

        // JsonElement equality identifies the same owner/element, not equal JSON
        // content. Independently serialized wrappers and arrays remain fully charged.
        public int GetHashCode(object value)
            => value is JsonElement json ? json.GetHashCode() : RuntimeHelpers.GetHashCode(value);
    }
}
