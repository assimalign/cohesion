using System;
using System.Runtime.CompilerServices;
using System.Threading;

using Assimalign.Cohesion.Database.Storage;

namespace Assimalign.Cohesion.Database.Sql.Internal;

// Only a newly admitted operator records here. Existing output/sort refusals keep
// their diagnostics when they precede that operator's original memory boundary.
internal static class SqlOperatorSpillRefusal
{
    [System.Diagnostics.DebuggerDisplay("SQL operator spill refusals")]
    [System.Diagnostics.DebuggerTypeProxy(typeof(DebugView))]
    private sealed class Refusals
    {
        internal Refusals(SqlExecutionException first)
        {
            First = first;
            Last = first;
        }

        internal SqlExecutionException First { get; }
        internal SqlExecutionException Last { get; set; }

        private sealed class DebugView { public DebugView(Refusals value) { } }
    }

    private static ConditionalWeakTable<SqlStatementMetrics, Refusals>? _refusals;
    private static ConditionalWeakTable<SqlStatementMetrics, object>? _chained;

    // Several legacy handoffs preserve the initial in-memory refusal on a temp
    // failure. Once a chain is admitted, more statement quota can finish it.
    internal static void RecordChain(SqlStatementMetrics metrics)
        => LazyInitializer.EnsureInitialized(ref _chained).GetValue(metrics, static _ => new object());

    internal static SqlExecutionException? RowFailure(SqlStatementMetrics metrics, Exception cause)
    {
        if (cause is SqlExecutionException sql)
        {
            // Location wrapping keeps the original exception as its inner cause.
            for (Exception? current = sql; current is not null; current = current.InnerException)
            {
                // An ordered DISTINCT handoff can outgrow the enclosing operator's
                // quota. Keep that specific CK05002 across set and window wrappers.
                if (current.Data.Contains(nameof(SqlExecutionException.SpillRowBudget))
                    || current.Data.Contains(nameof(SqlSpilledResultSet.Deduplicate))) { return sql; }
            }
        }
        if (_chained?.TryGetValue(metrics, out _) != true) { return null; }
        return cause switch
        {
            StorageTempException { Code: StorageTempException.StatementQuotaCode } temp => SqlSpilledResultSet.Translate(temp),
            SqlExecutionException failure when failure.Diagnostics[0].Code == StorageTempException.StatementQuotaCode => failure,
            _ => null,
        };
    }

    internal static void Record(SqlStatementMetrics metrics, SqlExecutionException refusal)
        => LazyInitializer.EnsureInitialized(ref _refusals).GetValue(metrics, _ => new(refusal)).Last = refusal;

    internal static SqlExecutionException? Latest(SqlStatementMetrics metrics)
        => _refusals?.TryGetValue(metrics, out var refusals) == true ? refusals.Last : null;
    internal static void RecordOutputHandoff(SqlStatementMetrics metrics, SqlExecutionException refusal)
    {
        if (metrics.IsStageResult || metrics.IsSetOutput) { Record(metrics, refusal); }
    }
    internal static bool IsTemporary(SqlStatementMetrics metrics, Exception failure)
        => (For(metrics) is not null || !IsExistingRelationFailure(failure)) && (failure is StorageTempException || failure is SqlExecutionException sql
            && sql.Diagnostics[0].Code is { } code && code.StartsWith("CK05", StringComparison.Ordinal));
    internal static bool IsExistingRelationFailure(Exception failure)
    {
        for (Exception? cause = failure; cause is not null; cause = cause.InnerException)
        { if (cause.Data.Contains("SqlExistingRelationTemp")) { return true; } }
        return false;
    }
    internal static SqlExecutionException? For(SqlStatementMetrics metrics)
        => _refusals?.TryGetValue(metrics, out var refusals) == true ? refusals.First : null;
    internal static SqlExecutionException Preserve(SqlStatementMetrics metrics, Exception cause, long budget)
    {
        if (RowFailure(metrics, cause) is { } rowFailure) { return rowFailure; }
        var refusal = For(metrics) ?? SqlExecutionException.StatementMemoryBudget(budget);
        refusal.Data[nameof(SqlOperatorSpillRefusal)] = cause; Record(metrics, refusal); return refusal;
    }
    internal static void AttachCleanup(SqlStatementMetrics metrics, Exception failure)
    {
        if (For(metrics) is not { } refusal || ReferenceEquals(refusal, failure)) { return; }
        foreach (string key in new[] { "InnerCleanup", "SetStageCleanup", "SetOperandCleanup" })
        { if (refusal.Data.Contains(key)) { failure.Data[key] = refusal.Data[key]; } }
    }
}
