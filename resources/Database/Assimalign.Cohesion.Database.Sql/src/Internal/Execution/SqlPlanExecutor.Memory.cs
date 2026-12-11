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

    // Plain buffers own their bytes and wide-cell identities. Existing ledgers remain exclusive.
    private bool ChargesSelectBuffers => ChargesAdditionalSelectBuffers && SqlWindowMemory.For(_metrics) is null;

    // These buffers are absent from the window ledger.
    private bool ChargesAdditionalSelectBuffers => RecursiveState is null;

    private void ReserveSelectMemory(ref long reserved, long bytes, bool includeWindow = false,
        [CallerMemberName] string owner = "", [CallerArgumentExpression(nameof(reserved))] string buffer = "")
    {
        if (!(includeWindow ? ChargesAdditionalSelectBuffers : ChargesSelectBuffers) || _metrics is null || SkipsDmlReservation(owner, buffer)) { return; }
        _metrics.ReservePlainSelectMemory(bytes, _definitions.StatementMemoryBudget);
        reserved += bytes;
    }

    private void RetainSelectRow(ref SqlSelectMemory reserved, object?[] row, bool includeWindow = false, long overhead = 32,
        [CallerMemberName] string owner = "", [CallerArgumentExpression(nameof(reserved))] string buffer = "")
    {
        if (!(includeWindow ? ChargesAdditionalSelectBuffers : ChargesSelectBuffers) || _metrics is null || SkipsDmlReservation(owner, buffer)) { return; }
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

    private void ReserveSelectMemory(ref SqlSelectMemory reserved, long bytes, bool includeWindow = false,
        [CallerMemberName] string owner = "", [CallerArgumentExpression(nameof(reserved))] string buffer = "")
        => ReserveSelectMemory(ref reserved.Bytes, bytes, includeWindow, owner, buffer);

    private void ReleaseSelectMemory(ref SqlSelectMemory reserved)
    {
        _metrics?.ReleasePlainSelectMemory(reserved.Bytes);
        reserved.Clear();
    }

    private long AdmitSelectRows(IReadOnlyList<object?[]> rows, CancellationToken cancellationToken, bool includeWindow = false,
        [CallerMemberName] string owner = "", [CallerArgumentExpression(nameof(rows))] string buffer = "")
    {
        if (!(includeWindow ? ChargesAdditionalSelectBuffers : ChargesSelectBuffers) || _metrics is null) { return 0; }
        SqlSelectMemory reserved = default;
        try
        {
            for (int i = 0; i < rows.Count; i++)
            { cancellationToken.ThrowIfCancellationRequested(); RetainSelectRow(ref reserved, rows[i], includeWindow, owner: owner, buffer: buffer); }
            return reserved.Bytes;
        }
        catch { ReleaseSelectMemory(ref reserved); throw; }
    }

    private long AdmitSelectResult(object result, CancellationToken cancellationToken,
        [CallerMemberName] string owner = "", [CallerArgumentExpression(nameof(result))] string buffer = "")
        => ChargesSelectBuffers && result is SqlMaterializedResultSet rows && _metrics is not null && !SkipsDmlReservation(owner, buffer)
            ? rows.ReserveMemory(_metrics, _definitions.StatementMemoryBudget, cancellationToken, plainSelect: true) : 0;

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
