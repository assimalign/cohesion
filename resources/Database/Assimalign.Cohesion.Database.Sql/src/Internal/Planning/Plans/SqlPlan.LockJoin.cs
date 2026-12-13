using System;
using System.Collections.Generic;
using System.Linq;

using Assimalign.Cohesion.Database.Sql.Catalog;

namespace Assimalign.Cohesion.Database.Sql.Internal;

/// <summary>
/// Physical frames carry row marks beyond the bound SQL columns.
/// </summary>
internal sealed record SqlLockJoinPlan : SqlJoinPlan
{
    internal SqlLockJoinPlan(SqlJoinPlan source, IReadOnlyList<(int Binding, SqlCatalogTable Table, string Name)> targets)
        : base(source)
    {
        Slots = new int[Bindings.Count];
        Array.Fill(Slots, -1);
        Width = Columns.Count + targets.Count;
        for (int i = 0; i < targets.Count; i++) { Slots[targets[i].Binding] = Columns.Count + i; }

        // A correlated inner seek bypasses the identity-bearing input reader.
        // Keep the bound join condition and use the regular normalized inputs.
        var steps = new Dictionary<SqlJoinStep, SqlJoinStep>(ReferenceEqualityComparer.Instance);
        foreach (var step in Steps)
        { steps.Add(step, step.Access is null ? step : step with { Access = null }); }
        Steps = Steps.Select(step => steps[step]).ToArray();
        Tree = source.Tree!.ReplaceSteps(steps);
    }

    internal int[] Slots { get; }
    internal int Width { get; }

    internal void CopyInput(object?[] input, int binding, object?[] frame)
    {
        var relation = Bindings[binding];
        Array.Copy(input, 0, frame, relation.Offset, relation.Source.Columns.Count);
        if (Slots[binding] >= 0) { frame[Slots[binding]] = input[^1]; }
    }

    internal void MergeMarks(object?[] left, object?[] right)
    {
        for (int i = Columns.Count; i < Width; i++) { left[i] ??= right[i]; }
    }
}
