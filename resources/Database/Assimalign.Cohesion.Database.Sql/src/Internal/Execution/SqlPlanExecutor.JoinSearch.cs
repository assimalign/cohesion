using System;
using System.Collections.Generic;

using Assimalign.Cohesion.Database.Sql.Language;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal sealed partial class SqlPlanExecutor
{
    // As many terms are told apart without a set.
    private const int comparedTerms = 8;

    internal static Func<bool>? PreferGreedyJoinSearchForTest { get; set; }

    internal static bool RequiresWrittenJoin(SqlBoundExpression? condition)
        => ContainsVolatileCall(condition) || HasRetentionSubquery(condition);

    // Do this before making the search delegates or probing any index.
    private static bool ShortJoin(SqlJoinPlan plan)
    {
        var first = plan.Inputs[plan.FirstBinding].Access;
        if (plan.Bindings[plan.FirstBinding].Source.Derived?.Query is not SqlConstantPlan &&
            first is not SqlOuterSeekPath { IsUniqueKey: true } &&
            (first is not SqlIndexSeekPath { Keys.Count: <= SqlOuterSeekPath.AssumedRows } points ||
            !points.Keys.AllUnique(points.Index))) { return false; }
        for (int i = 0; i < plan.Steps.Count; i++)
        {
            if (!UniqueProbe(plan.Steps[i].Access))
            {
                return i == plan.Steps.Count - 1 && (i == 0 || Unique(first)) &&
                    UnrestrictedProbe(plan, plan.Steps[i]);
            }
        }
        return true;
    }

    private static bool ShortPair(SqlJoinPlan plan)
        => plan.Steps.Count == 1 && UnrestrictedProbe(plan, plan.Steps[0]);

    // Each row of the step before finds at most one row.
    private static bool UniqueProbe(SqlJoinIndexPath? path) => path is { Index.IsUnique: true } access &&
        access.OuterOrdinals.Count == access.Index.ColumnNames.Count;

    private static bool UnrestrictedProbe(SqlJoinPlan plan, SqlJoinStep step)
    {
        if (step.Access is not { } access || IsOuterKey(plan.Inputs[access.InnerBinding].Access)) { return false; }
        var input = plan.Inputs[access.InnerBinding];
        if (IsWholeScan(input.Access) && input.Filter is null) { return true; }
        // A point passed across the join is already the first column of the probe.
        return input.Access is SqlIndexSeekPath { Keys.Count: 1, Keys.EqualityCount: 1, Keys.HasRange: false } seek &&
            input.Filter is SqlBoundBinary { Operator: SqlBinaryOperator.Equal, Left: SqlBoundColumn key } &&
            plan.Columns[key.Ordinal].Name == access.InnerColumns[0].Name && seek.Index.ColumnNames[0] == access.InnerColumns[0].Name;
    }

    // A restart needs a different driver, order or set of buffers. A loop
    // in place of a hash is also a smaller plan.
    private static bool SameBuffers(SqlJoinPlan written, SqlJoinPlan selected)
    {
        if (written.FirstBinding != selected.FirstBinding) { return false; }
        for (int i = 0; i < selected.Steps.Count; i++)
        {
            if (written.InnerBinding(i) != selected.InnerBinding(i) ||
                (written.Steps[i].Hash is null) != (selected.Steps[i].Hash is null) ||
                (written.Steps[i].Access is null) != (selected.Steps[i].Access is null)) { return false; }
        }
        return true;
    }

    private static bool Unique(SqlAccessPath access) => access is SqlIndexSeekPath seek &&
        seek.IsUniqueEquality;

    private static double JoinBuildBytes(double rows, double width)
    {
        double capacity = rows <= 0 ? 0 : Math.Max(16, Math.Pow(2, Math.Ceiling(Math.Log2(rows))));
        // Include old and new bucket/entry arrays at the largest growth.
        return 104 + rows * width + (capacity == 0 ? 0 : 96 + 30 * capacity);
    }

    private SqlCatalogIndex[] IndexesByName(SqlRelationBinding binding)
    {
        var indexes = _catalog.GetPlanningIndexes(binding.Source.Table!.ObjectId).CopyToArray();
        Array.Sort(indexes, static (left, right) =>
        {
            int order = string.Compare(left.Name, right.Name, StringComparison.OrdinalIgnoreCase);
            return order != 0 ? order : string.CompareOrdinal(left.Name, right.Name);
        });
        return indexes;
    }

    // The probes of partial indexes that the planner proved, or null when it proved none.
    private static List<SqlPartialJoinIndexPath>? PartialPaths(IReadOnlyList<SqlJoinStep> steps)
    {
        List<SqlPartialJoinIndexPath>? paths = null;
        for (int i = 0; i < steps.Count; i++)
        {
            if (steps[i].Access is not { } access) { continue; }
            if (access.Alternatives is not { } alternatives)
            {
                if (access is SqlPartialJoinIndexPath only) { (paths ??= []).Add(only); }
                continue;
            }
            for (int j = 0; j < alternatives.Count; j++)
            {
                if (alternatives[j] is SqlPartialJoinIndexPath partial) { (paths ??= []).Add(partial); }
            }
        }
        return paths;
    }

    private static List<SqlBoundExpression> DistinctConjuncts(SqlBoundExpression? expression, ref HashSet<SqlBoundExpression>? known)
    {
        var distinct = new List<SqlBoundExpression>();
        foreach (var term in SqlPredicateImplication.Conjuncts(expression)) { AddDistinct(distinct, ref known, term); }
        return distinct;
    }

    // A short list is compared term by term. A WHERE clause may hold thousands, which need the set.
    private static void AddDistinct(List<SqlBoundExpression> terms, ref HashSet<SqlBoundExpression>? known, SqlBoundExpression candidate)
    {
        if (known is null && terms.Count == comparedTerms) { known = new(terms, ReferenceEqualityComparer.Instance); }
        if (known is not null)
        {
            if (known.Add(candidate)) { terms.Add(candidate); }
            return;
        }
        foreach (var term in terms)
        {
            if (ReferenceEquals(term, candidate)) { return; }
        }
        terms.Add(candidate);
    }

    private static SqlBoundExpression? Combine(IReadOnlyList<SqlBoundExpression> expressions)
        => expressions.Count == 0 ? null : expressions.Count == 1 ? expressions[0] : new SqlBoundLogical(false, expressions.CopyToArray());
}
