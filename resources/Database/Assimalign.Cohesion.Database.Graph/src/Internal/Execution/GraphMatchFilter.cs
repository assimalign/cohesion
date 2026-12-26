using System.Collections.Generic;
using System.Diagnostics;

namespace Assimalign.Cohesion.Database.Graph.Internal;

/// <summary>
/// Tests the WHERE of one MATCH clause while its pattern is searched, for one execution.
/// </summary>
/// <remarks>
/// A test in the middle of the search never fails a statement: an operand that raises an error is tested at the end of
/// the match from then on, where the operands before it can still exclude the row.
/// </remarks>
[DebuggerDisplay("GraphMatchFilter")]
[DebuggerTypeProxy(typeof(DebugView))]
internal sealed class GraphMatchFilter
{
    private readonly GraphMatchConditions _conditions;
    private readonly GraphOperation _operation;
    private readonly IReadOnlyDictionary<string, object?>? _parameters;
    private bool[]? _postponed;

    internal GraphMatchFilter(GraphMatchConditions conditions, GraphOperation operation, IReadOnlyDictionary<string, object?>? parameters)
    {
        _conditions = conditions;
        _operation = operation;
        _parameters = parameters;
    }

    /// <summary>
    /// Tests the operands that name no variable of the clause, before the first path.
    /// </summary>
    internal bool AcceptsRow(IReadOnlyDictionary<string, object?> bindings) => AcceptsAll(_conditions.ByPath[0], bindings);

    /// <summary>
    /// Tests the operands that need the whole path. Those of the last path are left to <see cref="AcceptsMatch"/>.
    /// </summary>
    internal bool AcceptsPath(int path, IReadOnlyDictionary<string, object?> bindings) => AcceptsAll(_conditions.ByPath[path + 1], bindings);

    /// <summary>
    /// Tests the operands whose last variable an element has just bound.
    /// </summary>
    internal bool AcceptsElement(string variable, IReadOnlyDictionary<string, object?> bindings)
    {
        if (!_conditions.ByVariable.TryGetValue(variable, out var positions)) { return true; }
        foreach (int position in positions)
        {
            if (HasAll(_conditions.Items[position].Variables, bindings) && !Accepts(position, bindings)) { return false; }
        }
        return true;
    }

    /// <summary>
    /// Tests what the search has not tested: the operands of the last path and the postponed ones.
    /// </summary>
    internal bool AcceptsMatch(IReadOnlyDictionary<string, object?> bindings)
    {
        bool unknown = false;
        if (_postponed is null)
        {
            foreach (int position in _conditions.ByPath[^1])
            {
                if (Evaluate(position, bindings) is not { } value) { unknown = true; }
                else if (!value) { return false; }
            }
            return !unknown;
        }
        var last = _conditions.ByPath[^1];
        int next = 0;
        for (int position = 0; position < _postponed.Length; position++)
        {
            bool ofLast = next < last.Count && last[next] == position;
            if (ofLast) { next++; }
            if (!ofLast && !_postponed[position]) { continue; }
            if (Evaluate(position, bindings) is not { } value) { unknown = true; }
            else if (!value) { return false; }
        }
        return !unknown;
    }

    private static bool HasAll(string[] variables, IReadOnlyDictionary<string, object?> bindings)
    {
        // The element that asks has bound one of them.
        if (variables.Length == 1) { return true; }
        foreach (string variable in variables) { if (!bindings.ContainsKey(variable)) { return false; } }
        return true;
    }

    private bool AcceptsAll(List<int> positions, IReadOnlyDictionary<string, object?> bindings)
    {
        foreach (int position in positions) { if (!Accepts(position, bindings)) { return false; } }
        return true;
    }

    private bool Accepts(int position, IReadOnlyDictionary<string, object?> bindings)
    {
        if (_postponed is not null && _postponed[position]) { return true; }
        try { return Evaluate(position, bindings) is true; }
        catch (GraphPlanningException)
        {
            (_postponed ??= new bool[_conditions.Items.Count])[position] = true;
            return true;
        }
    }

    private bool? Evaluate(int position, IReadOnlyDictionary<string, object?> bindings)
    {
        var expression = _conditions.Items[position].Expression;
        return GraphExpressionEvaluator.Boolean(GraphExpressionEvaluator.Evaluate(expression, bindings, _operation.EvaluationContext, _parameters), expression);
    }

    private sealed class DebugView
    {
        public DebugView(GraphMatchFilter value)
        {
            _ = value;
        }
    }
}
