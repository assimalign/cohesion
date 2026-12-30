using System.Collections.Generic;

namespace Assimalign.Cohesion.Database.Sql.Internal;

/// <summary>A child query's output schema and plan, without a storage identity.</summary>
[global::System.Diagnostics.DebuggerDisplay("SqlDerivedRelation {Name,nq}")]
[global::System.Diagnostics.DebuggerTypeProxy(typeof(global::Assimalign.Cohesion.Database.Sql.Internal.SqlDerivedRelation.DebugView))]
internal record SqlDerivedRelation(string Name, SqlPlan Query, IReadOnlyList<SqlCatalogColumn> Columns, bool IsCorrelated = false)
{
    internal bool IsCommonTable { get; init; }
    internal bool IsRecursiveReference { get; init; }
    // The rows come from a recursive query: the relation is one, or its body reads one at some depth.
    internal bool ReadsRecursiveQuery { get; init; }
    internal SqlCatalogView? CatalogView { get; init; }

    // View bodies can be shared by concurrent readers. Each fact only changes from false to
    // true, and neither depends on a statement's rows, memory grant or execution stack.
    internal bool NeedsNoExpressionScope { get; set; }
    internal bool HasNoSpillCorrelation { get; set; }

    private sealed class DebugView
    {
        private readonly global::Assimalign.Cohesion.Database.Sql.Internal.SqlDerivedRelation _target;

        public DebugView(global::Assimalign.Cohesion.Database.Sql.Internal.SqlDerivedRelation value)
        {
            _target = value;
        }

        public string Name => _target.Name;
        public global::Assimalign.Cohesion.Database.Sql.Internal.SqlPlan Query => _target.Query;
        public global::System.Collections.Generic.IReadOnlyList<global::Assimalign.Cohesion.Database.Sql.Internal.SqlCatalogColumn> Columns => _target.Columns;
        public bool IsCorrelated => _target.IsCorrelated;
    }
}
