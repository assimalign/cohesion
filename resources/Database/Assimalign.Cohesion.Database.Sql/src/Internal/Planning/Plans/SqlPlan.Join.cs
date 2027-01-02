using System.Collections.Generic;

using Assimalign.Cohesion.Database.Sql.Language;

namespace Assimalign.Cohesion.Database.Sql.Internal;

/// <summary>
/// A left-deep N-relation join. Physical slots retain FROM-then-JOIN order even
/// when the selected index reverses which relation drives the nested loop.
/// </summary>
[global::System.Diagnostics.DebuggerDisplay("SqlJoinPlan")]
[global::System.Diagnostics.DebuggerTypeProxy(typeof(global::Assimalign.Cohesion.Database.Sql.Internal.SqlJoinPlan.DebugView))]
internal record SqlJoinPlan(
    IReadOnlyList<SqlRelationBinding> Bindings,
    IReadOnlyList<SqlCatalogColumn> Columns,
    IReadOnlyList<SqlJoinStep> Steps,
    IReadOnlyList<SqlProjection> Projections,
    SqlBoundExpression? Where,
    IReadOnlyList<SqlBoundOrdering> OrderBy,
    SqlRowCount? Limit,
    SqlRowCount? Offset,
    bool IsDistinct,
    IReadOnlyDictionary<SqlExpression, int>? OrderByProjections = null) : SqlRelationPlan
{
    /// <summary>Normalized physical tree; null retains the ordinary flat execution path.</summary>
    internal SqlJoinTree? Tree { get; init; }

    /// <summary>Restrictions evaluated before this binding contributes a candidate pair.</summary>
    internal IReadOnlyList<SqlJoinInput> Inputs { get; init; } = [];

    /// <summary>The driving input of the first pair, independent of runtime index attachment.</summary>
    internal int FirstBinding { get; init; }

    // In a flat join the first written input is always required. A proof of no result
    // marks all inputs, regardless of which one would have driven the first step.
    internal bool IsEmpty => Tree is null && Inputs.Count != 0 && Inputs[0].Access is SqlEmptyPath;

    internal Assimalign.Cohesion.Database.Indexing.BTreeRangeCount?[]? InputEstimates { get; init; }

    /// <summary>
    /// Gets the groups in parentheses of a flat join that could also be computed once each. The executor knows
    /// the sizes of the tables and chooses between the two forms. Null when the join has no such group.
    /// </summary>
    internal SqlJoinGroups? Groups { get; init; }

    // Bound plans can reverse their first pair without renumbering the written step.
    // A searched plan records the actual binding at every position.
    internal int InnerBinding(int level)
        => level == 0 && this is not SqlSearchedJoinPlan && FirstBinding == 1 ? 0 : Steps[level].Binding;

    internal SqlJoinStep? AddingStep(int binding)
    {
        if (binding == FirstBinding) { return null; }
        if (this is not SqlSearchedJoinPlan) { return Steps[binding == 0 ? 0 : binding - 1]; }
        for (int i = 0; i < Steps.Count; i++) { if (Steps[i].Binding == binding) { return Steps[i]; } }
        throw new System.Diagnostics.UnreachableException();
    }

    internal override IReadOnlyList<SqlProjection> OutputProjections => Projections;
    internal override IReadOnlyList<SqlCatalogColumn> OutputColumns => Columns;
    internal override IReadOnlyList<SqlRelationBinding>? OutputBindings => Bindings;

    private sealed class DebugView
    {
        private readonly global::Assimalign.Cohesion.Database.Sql.Internal.SqlJoinPlan _target;

        public DebugView(global::Assimalign.Cohesion.Database.Sql.Internal.SqlJoinPlan value)
        {
            _target = value;
        }

        public global::System.Collections.Generic.IReadOnlyList<global::Assimalign.Cohesion.Database.Sql.Internal.SqlRelationBinding> Bindings => _target.Bindings;
        public global::System.Collections.Generic.IReadOnlyList<global::Assimalign.Cohesion.Database.Sql.Internal.SqlCatalogColumn> Columns => _target.Columns;
        public global::System.Collections.Generic.IReadOnlyList<global::Assimalign.Cohesion.Database.Sql.Internal.SqlJoinStep> Steps => _target.Steps;
        public global::System.Collections.Generic.IReadOnlyList<global::Assimalign.Cohesion.Database.Sql.Internal.SqlProjection> Projections => _target.Projections;
        public global::Assimalign.Cohesion.Database.Sql.Internal.SqlBoundExpression? Where => _target.Where;
        public global::System.Collections.Generic.IReadOnlyList<global::Assimalign.Cohesion.Database.Sql.Internal.SqlBoundOrdering> OrderBy => _target.OrderBy;
        public global::Assimalign.Cohesion.Database.Sql.Internal.SqlRowCount? Limit => _target.Limit;
        public global::Assimalign.Cohesion.Database.Sql.Internal.SqlRowCount? Offset => _target.Offset;
        public bool IsDistinct => _target.IsDistinct;
        public global::System.Collections.Generic.IReadOnlyDictionary<global::Assimalign.Cohesion.Database.Sql.Language.SqlExpression, int>? OrderByProjections => _target.OrderByProjections;
    }
}
