using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal sealed partial class SqlPlanExecutor
{
    // Negative controls for DML admissions. This seam adds no state to an executor.
    internal static Func<string, SqlStatementMetrics, bool>? SkipDmlSourceReservation { get; set; }

    private long SelectBufferBudget => RecursiveState is null && !SkipsDmlReservation("collector")
        ? _definitions.StatementMemoryBudget : 0;

    private bool SkipsDmlReservation(string owner, string? buffer = null)
        => _isDml && SkipDmlSourceReservation is { } skip && _metrics is not null
            && skip(buffer is null ? owner : owner + "." + buffer, _metrics);

    // Recursive readers own their scratch. Each plain buffer pays for its own lifetime.
    private bool ChargesSelectBuffers => RecursiveState is null;

    private void ReserveSelectMemory(ref long reserved, long bytes,
        [CallerMemberName] string owner = "", [CallerArgumentExpression(nameof(reserved))] string buffer = "")
    {
        if (!ChargesSelectBuffers || _metrics is null || SkipsDmlReservation(owner, buffer)) { return; }
        _metrics.ReservePlainSelectMemory(bytes, _definitions.StatementMemoryBudget);
        reserved += bytes;
    }

    private void RetainSelectRow(ref SqlSelectMemory reserved, object?[] row, long overhead = 32,
        [CallerMemberName] string owner = "", [CallerArgumentExpression(nameof(reserved))] string buffer = "")
    {
        if (!ChargesSelectBuffers || _metrics is null || SkipsDmlReservation(owner, buffer)) { return; }
        ReserveSelectRow(ref reserved, row, overhead);
    }

    private void ReserveSelectRow(ref SqlSelectMemory reserved, object?[] row, long overhead = 32)
    {
        long bytes = reserved.RowBytes(row, out bool wide, overhead);
        _metrics!.ReservePlainSelectMemory(bytes, _definitions.StatementMemoryBudget);
        reserved.Bytes += bytes;
        if (wide) { reserved.AddRow(row); }
    }

    private void RetainSelectValue(ref SqlSelectMemory reserved, object? value, long overhead = 0,
        [CallerMemberName] string owner = "", [CallerArgumentExpression(nameof(reserved))] string buffer = "")
    {
        if (!ChargesSelectBuffers || _metrics is null || SkipsDmlReservation(owner, buffer)) { return; }
        long bytes = overhead + reserved.ValueBytes(value, out bool wide);
        _metrics.ReservePlainSelectMemory(bytes, _definitions.StatementMemoryBudget);
        reserved.Bytes += bytes;
        if (wide) { reserved.AddValue(value!); }
    }

    private void ReleaseSelectMemory(ref long reserved)
    {
        _metrics?.ReleasePlainSelectMemory(reserved);
        reserved = 0;
    }

    private void ReserveSelectMemory(ref SqlSelectMemory reserved, long bytes,
        [CallerMemberName] string owner = "", [CallerArgumentExpression(nameof(reserved))] string buffer = "")
        => ReserveSelectMemory(ref reserved.Bytes, bytes, owner, buffer);

    private void ReleaseSelectMemory(ref SqlSelectMemory reserved)
    {
        _metrics?.ReleasePlainSelectMemory(reserved.Bytes);
        reserved.Clear();
    }

    private long AdmitSelectRows(IReadOnlyList<object?[]> rows, CancellationToken cancellationToken,
        [CallerMemberName] string owner = "", [CallerArgumentExpression(nameof(rows))] string buffer = "")
    {
        if (!ChargesSelectBuffers || _metrics is null) { return 0; }
        SqlSelectMemory reserved = default;
        try
        {
            for (int i = 0; i < rows.Count; i++)
            { cancellationToken.ThrowIfCancellationRequested(); RetainSelectRow(ref reserved, rows[i], owner: owner, buffer: buffer); }
            return reserved.Bytes;
        }
        catch { ReleaseSelectMemory(ref reserved); throw; }
    }

    private long AdmitSelectResult(object result, CancellationToken cancellationToken,
        [CallerMemberName] string owner = "", [CallerArgumentExpression(nameof(result))] string buffer = "")
        => ChargesSelectBuffers && result is SqlMaterializedResultSet rows && _metrics is not null && !SkipsDmlReservation(owner, buffer)
            ? rows.ReserveMemory(_metrics, _definitions.StatementMemoryBudget, cancellationToken, plainSelect: true) : 0;

    // The hash tables of a join are gone when its rows change to the window that reads them.
    // Each row leaves its first owner before the next one charges it.
    private void MoveSelectRows(ref SqlSelectMemory reserved, List<object?[]> rows, SqlWindowMemory window,
        CancellationToken cancellationToken)
    {
        for (int i = 0; i < rows.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var row = rows[i];
            if (reserved.Bytes != 0)
            {
                long bytes = reserved.RemoveRow(row);
                _metrics!.ReleasePlainSelectMemory(bytes);
                reserved.Bytes -= bytes;
            }
            try { window.Retain(row); }
            catch (SqlExecutionException failure) when (window is SqlWindowMemory.Positional { Active: true } positions &&
                SqlWindowInputSpool.IsMemoryRefusal(failure))
            {
                // The remainder is still charged to the join.
                positions.Recount(rows, cancellationToken, i + 1);
            }
        }
    }

    private void ReleaseSelectRows(ref SqlSelectMemory reserved, IReadOnlyList<object?[]> rows)
    {
        if (reserved.Bytes == 0) { return; }
        for (int i = 0; i < rows.Count; i++)
        {
            long bytes = reserved.RemoveRow(rows[i]);
            _metrics!.ReleasePlainSelectMemory(bytes);
            reserved.Bytes -= bytes;
        }
    }
}
