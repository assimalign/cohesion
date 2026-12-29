using System.Collections.Generic;
using System.Diagnostics;

namespace Assimalign.Cohesion.Database.Sql.Internal;

/// <summary>
/// The access paths of a query level that are chosen when the values of its subqueries are known.
/// </summary>
/// <remarks>
/// Costing makes one for each execution of the statement. The choice stays for every run of the level
/// that shares the values of the independent subqueries. A retry has other values and chooses again.
/// </remarks>
[DebuggerDisplay("SqlDeferredAccess")]
[DebuggerTypeProxy(typeof(DebugView))]
internal sealed class SqlDeferredAccess
{
    private Dictionary<int, object?[]>? _values;
    private long _bytes;

    internal SqlDeferredAccess(string term, bool isRepeated, bool canSpill)
    {
        Term = term;
        IsRepeated = isRepeated;
        CanSpill = canSpill;
    }

    /// <summary>
    /// Gets the condition that waits for its values, as EXPLAIN prints it.
    /// </summary>
    internal string Term { get; }

    /// <summary>
    /// Gets whether the level runs for each row of an enclosing query. Then its join keeps its order.
    /// </summary>
    internal bool IsRepeated { get; }

    /// <summary>
    /// Gets whether the level can move rows to temporary files.
    /// </summary>
    internal bool CanSpill { get; }

    /// <summary>
    /// Gets the level with the access paths of the last choice.
    /// </summary>
    internal SqlPlan? Chosen { get; private set; }

    /// <summary>
    /// Gets whether the last choice was made for these values.
    /// </summary>
    internal bool HoldsFor(Dictionary<int, object?[]> values) => Chosen is not null && ReferenceEquals(_values, values);

    /// <summary>
    /// Keeps the choice for these values.
    /// </summary>
    internal SqlPlan Keep(SqlPlan chosen, Dictionary<int, object?[]> values)
    {
        _values = values;
        return Chosen = chosen;
    }

    /// <summary>
    /// Reserves the keys of a choice whose frame has no memory of its own.
    /// </summary>
    internal void Reserve(SqlStatementMetrics metrics, long bytes, long budget)
    {
        metrics.ReserveHashMemory(bytes, budget);
        _bytes += bytes;
    }

    /// <summary>
    /// Gives the reserved keys back. The next run of the level chooses again.
    /// </summary>
    internal void Release(SqlStatementMetrics metrics)
    {
        if (_bytes == 0) { return; }
        metrics.ReleaseHashMemory(_bytes);
        _bytes = 0;
        _values = null;
    }

    private sealed class DebugView
    {
        public DebugView(SqlDeferredAccess value)
        {
            _ = value;
        }
    }
}
