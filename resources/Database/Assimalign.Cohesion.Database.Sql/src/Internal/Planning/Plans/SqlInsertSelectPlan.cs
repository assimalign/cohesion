using System.Collections.Generic;

namespace Assimalign.Cohesion.Database.Sql.Internal;

/// <summary>
/// StreamSource means the source cannot read the target. Such a source can
/// stay open across writes when sequence calls permit interleaving.
/// HoldsConflicts means ON CONFLICT DO UPDATE must see every proposal before the first write.
/// WriteReadsTarget means ON CONFLICT or RETURNING calls a function that may read the target.
/// </summary>
[global::System.Diagnostics.DebuggerDisplay("SqlInsertSelectPlan")]
[global::System.Diagnostics.DebuggerTypeProxy(typeof(global::Assimalign.Cohesion.Database.Sql.Internal.SqlInsertSelectPlan.DebugView))]
internal record SqlInsertSelectPlan(
    SqlCatalogTable Table,
    IReadOnlyList<int> TargetOrdinals,
    SqlPlan Source) : SqlPlan
{
    internal bool StreamSource { get; set; }
    internal bool CallsSequences { get; set; }
    internal bool HoldsConflicts { get; init; }
    internal bool WriteReadsTarget { get; init; }
    internal Assimalign.Cohesion.Database.Sql.Language.SqlIdentityOverride Overriding
        => this is SqlIdentityInsertSelectPlan identity ? identity.IdentityOverride : default;
    public IReadOnlyList<SqlProjection>? Returning { get; init; }
    public SqlOnConflictPlan? OnConflict { get; init; }

    private sealed class DebugView
    {
        private readonly global::Assimalign.Cohesion.Database.Sql.Internal.SqlInsertSelectPlan _target;

        public DebugView(global::Assimalign.Cohesion.Database.Sql.Internal.SqlInsertSelectPlan value)
        {
            _target = value;
        }

        public global::Assimalign.Cohesion.Database.Sql.Internal.SqlCatalogTable Table => _target.Table;
        public global::System.Collections.Generic.IReadOnlyList<int> TargetOrdinals => _target.TargetOrdinals;
        public global::Assimalign.Cohesion.Database.Sql.Internal.SqlPlan Source => _target.Source;
        public global::System.Collections.Generic.IReadOnlyList<global::Assimalign.Cohesion.Database.Sql.Internal.SqlProjection>? Returning => _target.Returning;
        public global::Assimalign.Cohesion.Database.Sql.Internal.SqlOnConflictPlan? OnConflict => _target.OnConflict;
    }
}
