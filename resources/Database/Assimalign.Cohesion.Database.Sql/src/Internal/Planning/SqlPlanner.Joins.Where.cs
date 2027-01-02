using System;
using System.Collections.Generic;

using Assimalign.Cohesion.Database.Sql.Language;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal sealed partial class SqlPlanner
{
    // A comma, a CROSS JOIN and ON TRUE leave the condition that relates their inputs to the WHERE. The step that
    // brings the inputs of such a condition together gets it, so that it can use an index or a hash and hands fewer
    // rows to the next step. Only a condition that cannot fail goes there. The WHERE keeps all of its terms: it is
    // checked for each row that the join returns, also when the executor runs a step as it was written.
    private SqlJoinPlan AddWhereConditions(SqlJoinPlan plan)
    {
        if (plan.Where is null || !plan.Steps.Exists(static step => step.Kind is SqlJoinType.Inner or SqlJoinType.Cross)) { return plan; }
        Dictionary<SqlJoinTree, (int Lowest, int Highest)>? ranges = null;
        Dictionary<SqlJoinStep, (bool Seeks, List<SqlBoundExpression> Terms, List<int> Text)>? added = null;
        var read = new HashSet<int>();
        foreach (var term in SqlPredicateImplication.Conjuncts(plan.Where))
        {
            read.Clear();
            if (!JoinRestrictionColumns(term, read, plan.Columns) || JoiningStep(plan, ref ranges, term, read) is not { } joining) { continue; }
            // A step following a block can already carry this dependency.
            if (ReferenceEquals(joining.Step.Condition, term)) { continue; }
            List<int>? text = null;
            foreach (int ordinal in read)
            {
                if (IsText(plan.Columns[ordinal].Type) && plan.Bindings[InputOf(plan.Bindings, ordinal)].Source.Derived is not null)
                { (text ??= []).Add(ordinal); }
            }
            // The executor runs a lateral step only as it is planned, so text that may be invalid is left to the WHERE.
            if (text is not null && joining.Step is SqlLateralLoopStep) { continue; }
            added ??= new(ReferenceEqualityComparer.Instance);
            if (!added.TryGetValue(joining.Step, out var conditions)) { added.Add(joining.Step, conditions = (joining.Seeks, [], [])); }
            conditions.Terms.Add(term);
            if (text is not null) { conditions.Text.AddRange(text); }
        }
        if (added is null) { return plan; }
        var steps = new Dictionary<SqlJoinStep, SqlJoinStep>(ReferenceEqualityComparer.Instance);
        foreach (var step in plan.Steps)
        {
            if (!added.TryGetValue(step, out var conditions)) { steps.Add(step, step); continue; }
            var terms = new List<SqlBoundExpression>();
            foreach (var term in SqlPredicateImplication.Conjuncts(step.Condition)) { if (term is not SqlBoundConstant { Value: true }) { terms.Add(term); } }
            terms.AddRange(conditions.Terms);
            var condition = Conjunction(terms);
            if (step is SqlLateralLoopStep) { steps.Add(step, step with { Kind = SqlJoinType.Inner, Condition = condition }); continue; }
            var access = !conditions.Seeks ? step.Access : SelectJoinAccessPath(plan.Bindings, plan.Columns, ColumnEqualities(condition), step.Binding,
                maySwap: plan.Tree is null && ReferenceEquals(step, plan.Steps[0]));
            steps.Add(step, new SqlWhereJoinStep(step, condition, access, conditions.Text));
        }
        // A lambda here would capture the steps, and its closure costs every join an allocation.
        var joined = new SqlJoinStep[plan.Steps.Count];
        for (int i = 0; i < joined.Length; i++) { joined[i] = steps[plan.Steps[i]]; }
        return plan with { Steps = joined, Tree = plan.Tree?.ReplaceSteps(steps) };
    }

    // The step that first has every input of a condition of the WHERE, and whether it can seek into its added input.
    // Null when the WHERE alone has to decide.
    private static (SqlJoinStep Step, bool Seeks)? JoiningStep(SqlJoinPlan plan, ref Dictionary<SqlJoinTree, (int Lowest, int Highest)>? ranges,
        SqlBoundExpression term, HashSet<int> read)
    {
        // Two arrays with different types of elements do not compare, and only the comparison of two values says so.
        bool isEquality = term is SqlBoundBinary { Operator: SqlBinaryOperator.Equal, Left: SqlBoundColumn left, Right: SqlBoundColumn right } &&
            plan.Columns[left.Ordinal].Type.ElementType?.Type == plan.Columns[right.Ordinal].Type.ElementType?.Type;
        int lowest = int.MaxValue, highest = -1;
        foreach (int ordinal in read)
        {
            int input = InputOf(plan.Bindings, ordinal);
            var type = plan.Columns[ordinal].Type;
            if (type.Type == DatabaseType.Array && !isEquality) { return null; }
            // Nothing can check the text of these inputs before the join reads it, and a comparison of invalid text fails.
            if (IsText(type) && plan.Bindings[input].Source.Derived is { } derived &&
                (derived is SqlLateralRelation || !IsTextCheckable(derived))) { return null; }
            lowest = Math.Min(lowest, input);
            highest = Math.Max(highest, input);
        }
        if (lowest >= highest) { return null; }
        bool isLast, seeks = true;
        SqlJoinStep? joining = null;
        var added = (Lowest: highest, Highest: highest);
        if (plan.Tree is not { } root)
        {
            for (int i = 0; i < plan.Steps.Count; i++) { if (plan.Steps[i].Binding == highest) { joining = plan.Steps[i]; } }
            isLast = highest == plan.Bindings.Count - 1;
        }
        else
        {
            var known = ranges ??= InputRanges(root);
            var node = root;
            while (true)
            {
                if (node.Step is not { } step) { return null; }
                // The side that an outer join fills with NULL keeps its rows: without its match a row comes back with NULL.
                if (Holds(known, node.Left!, lowest, highest) && step.Kind != SqlJoinType.FullOuter) { node = node.Left!; }
                else if (Holds(known, node.Right!, lowest, highest) && step.Kind is SqlJoinType.Inner or SqlJoinType.Cross) { node = node.Right!; }
                else { break; }
            }
            joining = node.Step;
            added = known[node.Right!];
            isLast = ReferenceEquals(node, root);
            seeks = node.Right!.Step is null && !plan.Bindings.Exists(binding => binding.Source.Derived is SqlLateralRelation);
        }
        // The WHERE follows the last step at once, so only a condition that gives a key helps there. A condition of the ON that
        // can fail still sees every pair.
        return joining is not { Kind: SqlJoinType.Inner or SqlJoinType.Cross } || isLast && !isEquality && !IsKey() ||
            joining.Condition is not null && !JoinRestrictionColumns(joining.Condition, new HashSet<int>(), plan.Columns) ? null : (joining, seeks);

        // An equality of computed values, of which one side reads the added input alone.
        bool IsKey() => term is SqlBoundBinary { Operator: SqlBinaryOperator.Equal } &&
            HashKeys(term, plan.Bindings, plan.Columns, added.Lowest, added.Highest, fullFrame: true) is not null;

        static bool Holds(Dictionary<SqlJoinTree, (int Lowest, int Highest)> ranges, SqlJoinTree node, int lowest, int highest)
            => ranges[node] is var range && lowest >= range.Lowest && highest <= range.Highest;
    }

    // The inputs below each node of a join tree. They are neighbors in the FROM list.
    private static Dictionary<SqlJoinTree, (int Lowest, int Highest)> InputRanges(SqlJoinTree root)
    {
        var ranges = new Dictionary<SqlJoinTree, (int Lowest, int Highest)>(ReferenceEqualityComparer.Instance);
        var pending = new Stack<SqlJoinTree>();
        pending.Push(root);
        while (pending.TryPeek(out var node))
        {
            if (node.Step is null) { ranges[node] = (node.Binding, node.Binding); }
            else if (ranges.TryGetValue(node.Left!, out var left) && ranges.TryGetValue(node.Right!, out var right))
            { ranges[node] = (Math.Min(left.Lowest, right.Lowest), Math.Max(left.Highest, right.Highest)); }
            else { pending.Push(node.Right!); pending.Push(node.Left!); continue; }
            pending.Pop();
        }
        return ranges;
    }

    internal static int InputOf(IReadOnlyList<SqlRelationBinding> bindings, int ordinal)
    {
        int input = bindings.Count - 1;
        // RIGHT can place an input with higher column ordinals first.
        while (bindings[input].Offset > ordinal || ordinal >= bindings[input].Offset + bindings[input].FrameWidth)
        { input--; }
        return input;
    }
}
