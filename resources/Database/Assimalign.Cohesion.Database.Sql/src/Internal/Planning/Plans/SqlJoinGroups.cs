using System.Collections.Generic;

namespace Assimalign.Cohesion.Database.Sql.Internal;

/// <summary>
/// The second form of a flat join. Each of its groups in parentheses is one input, which is computed once.
/// </summary>
internal sealed class SqlJoinGroups
{
    private readonly IReadOnlyList<ulong> _inputs;

    /// <summary>
    /// Initializes the second form of a join.
    /// </summary>
    /// <param name="plan">The join with its groups as inputs.</param>
    /// <param name="inputs">The inputs that each group has in the flat join, one bit for each input.</param>
    internal SqlJoinGroups(SqlJoinPlan plan, IReadOnlyList<ulong> inputs)
    {
        Plan = plan;
        _inputs = inputs;
    }

    /// <summary>
    /// Gets the join with its groups as inputs.
    /// </summary>
    internal SqlJoinPlan Plan { get; }

    /// <summary>
    /// Gets these groups with other access paths.
    /// </summary>
    internal SqlJoinGroups With(SqlJoinPlan plan) => new(plan, _inputs);

    /// <summary>
    /// Gets a join in this form. Only its inputs and its steps are different.
    /// </summary>
    internal SqlJoinPlan Apply(SqlJoinPlan join) => join with
    {
        Groups = null, Bindings = Plan.Bindings, Steps = Plan.Steps, Inputs = Plan.Inputs, FirstBinding = Plan.FirstBinding,
    };

    /// <summary>
    /// Tells whether a flat join compares the rows of a table in a group with each row from outside of that group.
    /// </summary>
    /// <param name="flat">The flat join with the methods of its steps.</param>
    /// <returns><see langword="true"/> when no key finds the rows of such a table.</returns>
    internal bool AreReadAgain(SqlJoinPlan flat)
    {
        ulong before = 1ul << flat.FirstBinding;
        for (int i = 0; i < flat.Steps.Count; i++)
        {
            ulong after = before | 1ul << flat.InnerBinding(i);
            if (flat.Steps[i] is { Access: null, Hash: null })
            {
                foreach (ulong group in _inputs)
                { if ((group & after) != 0 && (group & ~before) != 0 && (after & ~group) != 0) { return true; } }
            }
            before = after;
        }
        return false;
    }
}
