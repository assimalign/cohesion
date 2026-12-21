using System.Collections.Generic;
using System.Diagnostics;

namespace Assimalign.Cohesion.Database.Sql.Internal;

// Lazily shared by spill operators and direct INSERT consumers. Keep files
// on their individual buffer owners, independent of last-statement telemetry.
[DebuggerDisplay("SQL statement spill")]
[DebuggerTypeProxy(typeof(DebugView))]
internal sealed class SqlStatementSpill
{
    // Only the outer projection can deliver directly into INSERT. Intermediate
    // results continue to own their SELECT reservations and spool permissions.
    internal sealed class InsertTarget(SqlInsertSelectPlan plan, IReadOnlyList<SqlProjection> output)
    {
        internal SqlInsertSelectPlan Plan => plan;
        internal IReadOnlyList<SqlProjection> Output { get; set; } = output;
    }

    internal InsertTarget? Insert;
    internal SqlStatementReferences? References;
    internal SqlHashSpillMetrics? Hash;
    internal SqlSortSpillMetrics? Sort;
    internal Dictionary<SqlWindowGroup, SqlWindowSpillMetrics>? Windows;
    internal Dictionary<SqlWindowMemory, SqlExecutionException>? WindowRefusals;
    internal Dictionary<object, (long Bytes, long Partitions, int Passes)>? Indexed;
    internal HashSet<SqlMembershipVector>? Membership;
    internal Dictionary<SqlSetOperationPlan, SqlPlanExecutor.SetStages>? Sets;
    internal SqlExecutionException? FirstRefusal;
    internal SqlExecutionException? LastRefusal;
    internal bool Chained;

    private sealed class DebugView { public DebugView(SqlStatementSpill value) { } }
}
