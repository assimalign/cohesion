using System.Collections.Generic;
using System.Diagnostics;

namespace Assimalign.Cohesion.Database.Sql.Internal;

/// <summary>
/// The values of a statement's independent subqueries, by slot. Every frame of the statement
/// shares them. A long list of a membership test also has a lookup.
/// </summary>
/// <remarks>
/// The lookups live on the statement's metrics, which count their memory. A lookup that the
/// statement's budget carries is optional: another operator that needs the memory takes it
/// back, and the list is then compared value by value.
/// </remarks>
[DebuggerDisplay("SQL statement values")]
[DebuggerTypeProxy(typeof(DebugView))]
internal sealed class SqlStatementValues : Dictionary<int, object?[]>
{
    // The statement that counts the lookups. Null until the first one exists.
    private SqlStatementMetrics? _metrics;

    internal void RegisterMembership(object?[] values, SqlMembershipSet set, SqlStatementMetrics metrics)
    {
        _metrics = metrics;
        (metrics.BeginSpill().MembershipSets ??= []).Add(values, set);
    }

    internal SqlMembershipSet? Membership(object?[] values)
        => values.Length > SqlMembershipSet.LinearLimit ? _metrics?.Spill?.MembershipSets?.GetValueOrDefault(values) : null;

    internal void ReleaseMembership(object?[] values)
    {
        if (_metrics?.Spill?.MembershipSets?.Remove(values, out var set) == true && set.IsOptional)
        { _metrics.ReleasePlainSelectMemory(set.ReservedBytes); }
    }

    private sealed class DebugView
    {
        public DebugView(SqlStatementValues value) { }
    }
}
