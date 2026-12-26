using System.Collections.Generic;
using System.Diagnostics;

namespace Assimalign.Cohesion.Database.Sql.Internal;

// Lazily shared by spill operators. Keep files
// on their individual buffer owners, independent of last-statement telemetry.
[DebuggerDisplay("SQL statement spill")]
[DebuggerTypeProxy(typeof(DebugView))]
internal sealed class SqlStatementSpill
{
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
    internal SqlLargeValueSources? LargeValues;

    private sealed class DebugView { public DebugView(SqlStatementSpill value) { } }
}
