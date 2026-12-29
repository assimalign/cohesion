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
    internal SqlWindowMemory.Stage? PendingWindowOutput;
    internal SqlWindowMemory? ReusableLedger;
    internal Dictionary<object, (long Bytes, long Partitions, int Passes)>? Indexed;
    internal HashSet<SqlMembershipVector>? Membership;
    internal Dictionary<object?[], SqlMembershipSet>? MembershipSets;
    internal Dictionary<SqlSetOperationPlan, SqlPlanExecutor.SetStages>? Sets;
    internal SqlKeptRows? Kept;
    internal SqlCollectedInput? CollectedInput;
    internal SqlExecutionException? FirstRefusal;
    internal SqlExecutionException? LastRefusal;
    internal bool Chained;
    internal SqlLargeValueSources? LargeValues;
    // What the statement keeps free of sort and hash workspace for its expressions,
    // and the part of it that no expression uses now.
    internal long ExpressionReserve;
    internal long ExpressionRoom;

    private sealed class DebugView { public DebugView(SqlStatementSpill value) { } }
}
