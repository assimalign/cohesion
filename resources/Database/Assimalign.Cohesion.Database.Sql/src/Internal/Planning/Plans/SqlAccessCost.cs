using System.Collections.Generic;
using Assimalign.Cohesion.Database.Indexing;

namespace Assimalign.Cohesion.Database.Sql.Internal;

/// <summary>Transient alternatives and bounded probe evidence; never persisted.</summary>
[global::System.Diagnostics.DebuggerDisplay("SqlAccessCost")]
[global::System.Diagnostics.DebuggerTypeProxy(typeof(global::Assimalign.Cohesion.Database.Sql.Internal.SqlAccessCost.DebugView))]
internal class SqlAccessCost
{
    internal SqlAccessCost(IReadOnlyList<SqlIndexSeekPath> alternatives)
    {
        Alternatives = alternatives;
    }

    internal IReadOnlyList<SqlIndexSeekPath> Alternatives { get; }
    internal BTreeRangeCount? Estimate { get; set; }

    private sealed class DebugView
    {
        public DebugView(global::Assimalign.Cohesion.Database.Sql.Internal.SqlAccessCost value)
        {
            _ = value;
        }
    }
}

// Costing a competing range or short list can make a longer written list unnecessary.
// Keep only the bound terms and the eligible indexes, never an execution frame.
internal sealed class SqlListAccessCost : SqlAccessCost
{
    internal SqlListAccessCost(IReadOnlyList<SqlIndexSeekPath> alternatives, List<SqlCatalogIndex> pending,
        SqlBoundExpression where, int offset) : base(alternatives)
    {
        Pending = pending;
        Where = where;
        Offset = offset;
    }

    internal List<SqlCatalogIndex> Pending { get; }
    internal SqlBoundExpression Where { get; }
    internal int Offset { get; }
}

// Keep the evidence for either winner on the statement's access path.
// Ordinary seeks keep the same cost object size, and unique lookups need no object.
internal sealed class SqlSpatialComparisonCost : SqlAccessCost
{
    internal SqlSpatialComparisonCost(BTreeRangeCount estimate, long spatialCount, bool stoppedEarly, double? fallback) : base([])
    {
        Estimate = estimate;
        SpatialCount = spatialCount;
        StoppedEarly = stoppedEarly;
        FallbackEstimate = fallback;
    }

    internal long SpatialCount { get; }
    internal bool StoppedEarly { get; }
    internal double? FallbackEstimate { get; }
}
