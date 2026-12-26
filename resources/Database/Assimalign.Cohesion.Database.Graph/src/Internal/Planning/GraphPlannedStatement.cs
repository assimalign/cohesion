using System;

namespace Assimalign.Cohesion.Database.Graph.Internal;

/// <summary>
/// A plan as it serves every execution that shares its key. It holds no parameter value, no page and no choice
/// of an anchor: an execution supplies these itself (<see cref="GraphPlanner"/>).
/// </summary>
/// <param name="Plan">The plan, or null for a composite query.</param>
/// <param name="Composite">The plan of a composite query, or null.</param>
/// <param name="Paths">Whether the request returns paths. The planner checks its result shape.</param>
/// <param name="Version">The state of the catalog that the planner read.</param>
/// <param name="Parameters">Every supplied parameter with all that the planner asked about it.</param>
internal sealed record GraphPlannedStatement(GraphPlan? Plan, GraphCompositePlan? Composite, bool Paths, long Version,
    (string Name, bool Captured, GraphParameterKind Kind)[] Parameters)
{
    /// <summary>
    /// Describes the parameters of a planning that ended.
    /// </summary>
    internal static (string Name, bool Captured, GraphParameterKind Kind)[] Describe(GraphParameters? parameters)
    {
        if (parameters is null || parameters.Count == 0) { return []; }
        var result = new (string Name, bool Captured, GraphParameterKind Kind)[parameters.Count];
        int next = 0;
        foreach (var pair in parameters)
        {
            bool captured = parameters.IsCaptured(pair.Key);
            result[next++] = (pair.Key, captured, GraphParameterKind.Of(pair.Value, captured));
        }
        return result;
    }

    /// <summary>
    /// Whether both plans serve the same requests. The version is no part of the key: the newer plan stays.
    /// </summary>
    internal bool HasKeyOf(GraphPlannedStatement other)
        => Paths == other.Paths && Parameters.AsSpan().SequenceEqual(other.Parameters);

    /// <summary>
    /// Whether the planner gets the same answers about other parameters. It captures what the planner captures.
    /// </summary>
    internal bool Accepts(GraphParameters? parameters)
    {
        if (Parameters.Length != (parameters?.Count ?? 0)) { return false; }
        foreach (var item in Parameters)
        {
            if (!parameters!.TryGetValue(item.Name, out var value) || !item.Kind.HasType(value)) { return false; }
        }
        foreach (var item in Parameters)
        {
            if (!item.Captured) { continue; }
            // The planner reports a value that it cannot capture where the statement uses it.
            try { parameters!.Capture(item.Name, parameters[item.Name], null); }
            catch (GraphPlanningException) { return false; }
            if (GraphParameterKind.Of(parameters[item.Name], captured: true) != item.Kind) { return false; }
        }
        return true;
    }
}
