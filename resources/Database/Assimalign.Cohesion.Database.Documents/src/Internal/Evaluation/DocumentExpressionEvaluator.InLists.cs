using System.Collections.Generic;
using System.Text.Json;

using Assimalign.Cohesion.Database.Documents.Language;

namespace Assimalign.Cohesion.Database.Documents.Internal;

internal sealed partial class DocumentExpressionEvaluator
{
    // One entry of the hash table and of the sorted array, without the value itself.
    internal const long InListEntryBytes = 96;

    // A list that no document changes is read once, before the first document. It belongs to the
    // statement, never to the reusable syntax tree.
    private void PrepareList(OqlInExpression expression)
    {
        if (!IsFixedList(expression)) { return; }
        var memory = Memory;
        memory.InLists ??= new(ReferenceEqualityComparer.Instance);
        if (memory.InLists.ContainsKey(expression)) { return; }
        using var retained = memory.Reserve();
        var list = ReadList(expression, retained);
        if (list is not null) { retained.Detach(); }
        memory.InLists.Add(expression, list);
    }

    // Null when the value is no array, cannot be read or does not fit the statement's memory. The
    // predicate then walks the list, and reports its error only where a document reaches it.
    internal DocumentInList? ReadList(OqlInExpression expression, DocumentAggregateMemory.Reservation? retained)
    {
        try
        {
            if (expression.Array is not { } array) { return CreateList(EvaluateItems(expression.Values), retained); }
            return Evaluate(array, default) is JsonElement { ValueKind: JsonValueKind.Array } items ? CreateList(items, retained) : null;
        }
        catch (DocumentPlanningException)
        {
            return null;
        }
    }

    internal DocumentInList CreateList(JsonElement items, DocumentAggregateMemory.Reservation? retained)
        => CreateList(ReadItems(items), retained);

    private DocumentInList CreateList(IEnumerable<object?> items, DocumentAggregateMemory.Reservation? retained)
    {
        var scalars = new HashSet<object>();
        var composites = new List<JsonElement>();
        bool hasNull = false;
        bool hasMissing = false;
        foreach (var item in items)
        {
            _cancellationToken.ThrowIfCancellationRequested();
            // An array or object keeps the buffer it was read from, which its owner has counted.
            retained?.Charge(InListEntryBytes + Memory.ValueBytes(item is JsonElement ? null : item));
            switch (item)
            {
                case null: hasNull = true; break;
                case DocumentMissing: hasMissing = true; break;
                case JsonElement composite: composites.Add(composite); break;
                default: scalars.Add(Scalar(item)); break;
            }
        }
        return new DocumentInList(scalars, composites, hasNull, hasMissing);
    }

    private IEnumerable<object?> EvaluateItems(IReadOnlyList<OqlExpression> items)
    {
        for (int index = 0; index < items.Count; index++) { yield return Evaluate(items[index], default); }
    }

    private static IEnumerable<object?> ReadItems(JsonElement items)
    {
        foreach (var item in items.EnumerateArray()) { yield return ReadJson(item); }
    }

    internal static bool IsFixedList(OqlInExpression expression)
    {
        if (expression.Array is { } array) { return DocumentPlanner.IsConstant(array); }
        for (int index = 0; index < expression.Values.Count; index++)
        {
            if (!DocumentPlanner.IsConstant(expression.Values[index])) { return false; }
        }
        return true;
    }

    private object? AnswerIn(OqlInExpression expression, object? operand, DocumentInList list)
        => FinishIn(expression.Negated, operand, list.HasMissing, list.HasNull, IsMember(operand, list));

    private bool IsMember(object? operand, DocumentInList list)
    {
        if (operand is null or DocumentMissing) { return false; }
        if (operand is not JsonElement { ValueKind: JsonValueKind.Array or JsonValueKind.Object }) { return list.Contains(Scalar(operand)); }
        foreach (var item in list.Composites)
        {
            if (Equal(operand, item) is true) { return true; }
        }
        return false;
    }

    // Numbers compare by value whatever type and scale they have.
    private static object Scalar(object value) => value is string or decimal or bool ? value : Normalize(value)!;
}
