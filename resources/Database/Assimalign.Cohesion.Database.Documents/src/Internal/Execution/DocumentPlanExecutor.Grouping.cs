using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Documents.Language;

namespace Assimalign.Cohesion.Database.Documents.Internal;

internal static partial class DocumentPlanExecutor
{
    // The groups that HAVING accepts, in the order of their keys. Without GROUP BY all rows are one group.
    // The array of GROUP AS lives until the next group, or as long as the groups when the caller keeps them.
    private static async IAsyncEnumerable<StagedRow> GroupsAsync(DocumentLogicalPlan logical, List<DocumentEvaluationContext> matches,
        DocumentExpressionEvaluator evaluator, DocumentNestedExecutionContext? nested, DocumentAggregateMemory.Reservation retained,
        bool keepsWrappers, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var query = logical.Query;
        var memory = evaluator.Memory;
        var groups = new SortedDictionary<object?[], List<DocumentEvaluationContext>>(TupleComparer.Instance);
        // Alias frames share key representations, including repeated JSON views.
        // Track ownership only on this path so ordinary grouping keeps its allocation shape.
        var retainedValues = query.GroupAliases.Any(name => name is not null) ? new HashSet<object>(GroupValueComparer.Instance) : null;
        retained.Charge(256);
        if (retainedValues is not null) { retained.Charge(128); }
        if (query.GroupBy.Count == 0)
        {
            retained.Charge(128);
            groups.Add([], matches);
        }
        else
        {
            foreach (var document in matches)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var key = await GroupKeyAsync(query, document, evaluator, nested).ConfigureAwait(false);
                if (!groups.TryGetValue(key, out var group))
                {
                    retained.Charge(192L + key.Length * 16L);
                    foreach (var value in key) { retained.Charge(GroupValueBytes(value, retainedValues, memory)); }
                    groups.Add(key, group = []);
                }
                retained.Charge(128);
                var member = document;
                for (int index = 0; index < query.GroupAliases.Count; index++)
                {
                    if (query.GroupAliases[index] is not string name) { continue; }
                    retained.Charge(64);
                    retained.Charge(GroupValueBytes(key[index], retainedValues, memory));
                    member = member.Bind(name, key[index]);
                }
                group.Add(member);
            }
        }
        foreach (var group in groups.Values)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var document = group.Count > 0 ? group[0] : default;
            long before = retained.Bytes;
            if (query.GroupAs is string name) { document = document.Bind(name, GroupWrapper(query, group, retained, memory, cancellationToken)); }
            if (await MatchesAsync(query.Having, document, group, evaluator, nested).ConfigureAwait(false))
            {
                yield return new StagedRow(document, group);
                if (keepsWrappers) { continue; }
            }
            retained.Rewind(before);
        }
    }

    // A key is a part of a row that is kept, of a parameter, or a value of its own, so it needs no copy.
    private static async ValueTask<object?[]> GroupKeyAsync(OqlSelectExpression query, DocumentEvaluationContext document,
        DocumentExpressionEvaluator evaluator, DocumentNestedExecutionContext? nested)
    {
        var memory = evaluator.Memory;
        var key = new object?[query.GroupBy.Count];
        long before = memory.Bytes - (nested?.RetainedBytes ?? 0);
        try
        {
            for (int index = 0; index < key.Length; index++)
            {
                key[index] = nested is null ? evaluator.Evaluate(query.GroupBy[index], document)
                    : await evaluator.EvaluateAsync(query.GroupBy[index], document, null, nested).ConfigureAwait(false);
            }
        }
        finally { memory.Release(memory.Bytes - (nested?.RetainedBytes ?? 0) - before); }
        return key;
    }

    private static JsonElement GroupWrapper(OqlSelectExpression query, IReadOnlyList<DocumentEvaluationContext> group,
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

    private static (JsonElement Value, long RetainedBytes) GroupArray(OqlSelectExpression query, IReadOnlyList<DocumentEvaluationContext> group,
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
