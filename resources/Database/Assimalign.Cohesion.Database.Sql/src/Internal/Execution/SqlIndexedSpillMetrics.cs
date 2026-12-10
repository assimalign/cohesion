using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal static class SqlIndexedSpillMetrics
{
    // Only analyzed statements that write to temp need this state. A field on every
    // SqlStatementMetrics would increase allocations even for fitting prepared statements.
    private static readonly ConditionalWeakTable<SqlStatementMetrics, Dictionary<object, (long Bytes, long Partitions, int Passes)>> _statements = new();

    internal static void Record(SqlStatementMetrics metrics, object node, long bytes, int partitions, int passes)
    {
        if (!metrics.IsAnalyzing || bytes == 0) { return; }
        var nodes = _statements.GetValue(metrics, static _ => new(ReferenceEqualityComparer.Instance));
        nodes.TryGetValue(node, out var prior);
        nodes[node] = (prior.Bytes + bytes, prior.Partitions + partitions, Math.Max(passes, prior.Passes));
    }

    internal static string Detail(SqlStatementMetrics? metrics, object node)
        => metrics is not null && _statements.TryGetValue(metrics, out var nodes) && nodes.TryGetValue(node, out var spill)
            ? $"spilled_bytes={spill.Bytes}; spill_partitions={spill.Partitions}; spill_passes={spill.Passes}"
            : string.Empty;
}
