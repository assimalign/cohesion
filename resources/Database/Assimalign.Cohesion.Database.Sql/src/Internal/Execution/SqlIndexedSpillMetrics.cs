using System;
using System.Collections.Generic;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal static class SqlIndexedSpillMetrics
{
    internal static void Record(SqlStatementMetrics metrics, object node, long bytes, int partitions, int passes)
    {
        if (!metrics.IsAnalyzing || bytes == 0) { return; }
        var nodes = metrics.BeginSpill().Indexed ??= new(ReferenceEqualityComparer.Instance);
        nodes.TryGetValue(node, out var prior);
        nodes[node] = (prior.Bytes + bytes, prior.Partitions + partitions, Math.Max(passes, prior.Passes));
    }

    internal static string Detail(SqlStatementMetrics? metrics, object node)
        => metrics?.Spill?.Indexed is { } nodes && nodes.TryGetValue(node, out var spill)
            ? $"spilled_bytes={spill.Bytes}; spill_partitions={spill.Partitions}; spill_passes={spill.Passes}"
            : string.Empty;
}
