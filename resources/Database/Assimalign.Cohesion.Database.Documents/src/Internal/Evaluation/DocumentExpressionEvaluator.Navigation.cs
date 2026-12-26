using System;
using System.Text.Json;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Documents.Language;

namespace Assimalign.Cohesion.Database.Documents.Internal;

internal sealed partial class DocumentExpressionEvaluator
{
    private object? Navigate(OqlNavigationExpression step, DocumentEvaluationContext document, DocumentGroup? group)
        => Detach(step, Follow(step, document, group), null);

    // Reads a chain of steps. Only the value of the last one can outlive the operand, so only that one is copied.
    private object? Follow(OqlNavigationExpression step, DocumentEvaluationContext document, DocumentGroup? group)
    {
        System.Runtime.CompilerServices.RuntimeHelpers.EnsureSufficientExecutionStack();
        object? value;
        if (step.Operand is not OqlNavigationExpression inner) { value = Evaluate(step.Operand, document, group); }
        else if (group is null || !group.TryRead(inner, out value)) { value = Follow(inner, document, group); }
        if (step.Member is string member) { return Member(value, member); }
        if (!step.IsSlice) { return Element(value, Evaluate(step.Index!, document, group)); }
        return Slice(value, step.Start is null ? 0m : Evaluate(step.Start, document, group),
            step.End is null ? Tail.Instance : Evaluate(step.End, document, group));
    }

    private async ValueTask<object?> NavigateAsync(OqlNavigationExpression step, DocumentEvaluationContext document,
        DocumentGroup? group, DocumentNestedExecutionContext nested)
    {
        long before = Memory.Bytes - nested.RetainedBytes;
        long kept = 0;
        try
        {
            var value = Detach(step, await FollowAsync(step, document, group, nested).ConfigureAwait(false), nested);
            // The consumer owes the part. What the operand and the positions took ends here.
            kept = Memory.Retain(value);
            return value;
        }
        finally { Memory.Release(Memory.Bytes - nested.RetainedBytes - before - kept); }
    }

    // The work of the step itself is counted before the call.
    private async ValueTask<object?> FollowAsync(OqlNavigationExpression step, DocumentEvaluationContext document,
        DocumentGroup? group, DocumentNestedExecutionContext nested)
    {
        System.Runtime.CompilerServices.RuntimeHelpers.EnsureSufficientExecutionStack();
        object? value;
        if (step.Operand is not OqlNavigationExpression inner)
        { value = await EvaluateAsync(step.Operand, document, group, nested).ConfigureAwait(false); }
        else
        {
            nested.ConsumeWork(_cancellationToken);
            if (group is null || !group.TryRead(inner, out value))
            { value = await FollowAsync(inner, document, group, nested).ConfigureAwait(false); }
        }
        if (step.Member is string member) { return Member(value, member); }
        if (!step.IsSlice)
        { return Element(value, await EvaluateAsync(step.Index!, document, group, nested).ConfigureAwait(false)); }
        var slice = Slice(value,
            step.Start is null ? 0m : await EvaluateAsync(step.Start, document, group, nested).ConfigureAwait(false),
            step.End is null ? Tail.Instance : await EvaluateAsync(step.End, document, group, nested).ConfigureAwait(false));
        Memory.Retain(slice);
        return slice;
    }

    // The fixed steps of a path behind a group key.
    private static object? ReadSteps(object? value, OqlPathExpression path, int start)
    {
        for (int index = start; index < path.Segments.Count; index++)
        {
            var step = path.Segments[index];
            value = step.Name is string name ? Member(value, name) : Element(value, (decimal)step.Index!.Value);
        }
        return value;
    }

    private static object? Member(object? value, string name)
        => value is JsonElement { ValueKind: JsonValueKind.Object } json && json.TryGetProperty(name, out var member)
            ? ReadJson(member) : DocumentMissing.Instance;

    // Couchbase expression/nav_element.go: a negative position counts from the end, and a position that is no
    // whole number yields NULL. What is no array has no elements, as in a path.
    private static object? Element(object? value, object? position)
    {
        if (!TryCollection(value, out var array, out _) || position is DocumentMissing) { return DocumentMissing.Instance; }
        if (!TryPosition(position, out decimal index)) { return null; }
        int length = array.GetArrayLength();
        if (index < 0) { index += length; }
        return index >= 0 && index < length ? ReadJson(array[(int)index]) : DocumentMissing.Instance;
    }

    // Couchbase expression/nav_slice.go and value/array.go: the end is exclusive, a slice without an end needs an
    // element at its start, and bounds outside the array yield MISSING instead of a shorter slice. Here what is no
    // array yields MISSING too, as for an element.
    private static object? Slice(object? value, object? from, object? to)
    {
        if (!TryCollection(value, out var array, out _) || from is DocumentMissing || to is DocumentMissing)
        { return DocumentMissing.Instance; }
        int length = array.GetArrayLength();
        bool tail = ReferenceEquals(to, Tail.Instance);
        if (tail) { to = (decimal)length; }
        if (!TryPosition(from, out decimal start) || !TryPosition(to, out decimal end)) { return null; }
        if (start < 0) { start += length; }
        if (end < 0) { end += length; }
        if (start < 0 || start > end || end > length || tail && start == length) { return DocumentMissing.Instance; }
        return DocumentJsonValue.Slice(array, (int)start, (int)(end - start));
    }

    private static bool TryPosition(object? value, out decimal position)
    {
        position = value is decimal or long ? Number(value) : 0;
        return value is decimal or long && decimal.IsInteger(position);
    }

    // A row keeps what a path reads, and the statement keeps its parameters, constants and cached subqueries. A part
    // of any other value would hold all of it for as long as a group key or a sort key holds the part.
    private object? Detach(OqlNavigationExpression step, object? value, DocumentNestedExecutionContext? nested)
    {
        if (step.IsSlice || value is not JsonElement json) { return value; }
        bool built = false;
        OqlExpression root = step.Operand;
        while (root is OqlNavigationExpression inner)
        {
            built |= inner.IsSlice;
            root = inner.Operand;
        }
        return built || root is not OqlPathExpression && !KeepsArray(root, nested) ? DocumentJsonValue.Own(json) : value;
    }

    // Stands for the end that a slice does not write, which NULL and MISSING do not.
    private sealed class Tail
    {
        internal static readonly Tail Instance = new();
    }
}
