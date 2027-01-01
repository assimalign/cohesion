using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Sql.Language;
using Assimalign.Cohesion.Database.Storage;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal sealed partial class SqlPlanExecutor
{
    // COPY-only observations for deterministic scan-cost and reclamation regressions.
    internal static Action<StorageUnitIterator>? CopyIteratorOpened { get; set; }
    internal static Action<SqlRowId>? CopyUnitRead { get; set; }

    internal Task<DatabaseResult> CopyToAsync(SqlSelectPlan plan, SqlCopyOptions options, Stream destination,
        SqlStatementContext statement, SqlDatabaseSession owner, CancellationToken cancellationToken)
        => CopyRowsAsync(plan.Projections, options, destination, ReadCopyTable(plan, statement, cancellationToken),
            admitReader: false, owner.Database, cancellationToken);

    internal async Task<DatabaseResult> CopyQueryResultAsync(DatabaseResultSet result, SqlProjection[] casts,
        SqlCopyOptions options, Stream destination, SqlStatementContext statement, SqlDatabaseSession owner,
        CancellationToken cancellationToken)
    {
        long reservation = 0;
        long budget = _definitions.StatementMemoryBudget;
        SqlSpilledResultSet? transferred = null;
        try
        {
            if (result is SqlMaterializedResultSet materialized)
            {
                try { reservation = materialized.ReserveMemory(statement.Metrics, budget, cancellationToken, plainSelect: true); }
                catch (SqlExecutionException failure) when (failure.Diagnostics[0].Code == SqlExecutionException.StatementMemoryBudgetCode
                    && owner.Database.Engine.TempSpace is not null)
                {
                    // Transfer the evaluated rows in order. A volatile projection cannot
                    // be executed again just because the consumer's reservation failed.
                    transferred = SqlOutputSpool.SpillMaterialized(materialized, statement.Metrics, budget, owner,
                        ref reservation, cancellationToken);
                    result = transferred;
                }
            }
            var rows = result is SqlSpilledResultSet spilled
                ? spilled.ReadValues(statement.Metrics, budget, cancellationToken, rawValues: true)
                : ((SqlMaterializedResultSet)result).Rows;
            return await CopyRowsAsync(casts, options, destination, rows, admitReader: true, owner.Database, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception failure) { transferred?.DisposeAfterFailure(failure); throw; }
        finally
        {
            try { transferred?.Dispose(); }
            finally { statement.Metrics.ReleasePlainSelectMemory(reservation); }
        }
    }

    private async Task<DatabaseResult> CopyRowsAsync(IReadOnlyList<SqlProjection> projections, SqlCopyOptions options,
        Stream destination, IEnumerable<object?[]> rows, bool admitReader, SqlDatabase database, CancellationToken cancellationToken)
    {
        var evaluator = ExecutionEvaluator(null, cancellationToken);
        // The name list binds to the first matching ordinal (PostgreSQL CopyGetAttnums).
        var names = new HashSet<string>(options.ForceQuote, StringComparer.OrdinalIgnoreCase);
        var forced = projections.MapToArray(projection => options.ForceQuoteAll || names.Remove(projection.Name));
        const int largeText = 16 * 1024;
        var row = new StringBuilder();
        // Do not dispose a StreamWriter with pending data after cancellation or failure: its
        // Dispose would write again without the operation token. The encoder owns no resource.
        var utf8 = new UTF8Encoding(false, true);
        var encoder = utf8.GetEncoder();
        byte[] bytes = new byte[16 * 1024];
        int buffered = 0;
        async ValueTask WriteAsync()
        {
            try
            {
                // A row can be longer than the buffer, so encode it into fixed chunks,
                // including split surrogate pairs.
                foreach (var chunk in row.GetChunks())
                {
                    int offset = 0;
                    while (offset < chunk.Length)
                    {
                        // Leave room for the next complete UTF-8 scalar, including a low
                        // surrogate whose high surrogate the encoder retained from a chunk.
                        int scalarBytes = chunk.Span[offset] switch
                        {
                            <= '\u007f' => 1,
                            <= '\u07ff' => 2,
                            >= '\ud800' and <= '\udfff' => 4,
                            _ => 3,
                        };
                        if (bytes.Length - buffered < scalarBytes)
                        { await DeliverAsync(buffered).ConfigureAwait(false); buffered = 0; }
                        encoder.Convert(chunk.Span[offset..], bytes.AsSpan(buffered), false, out int used, out int written, out _);
                        offset += used;
                        buffered += written;
                    }
                }
                encoder.Convert(ReadOnlySpan<char>.Empty, bytes.AsSpan(buffered), true, out _, out int tail, out _);
                buffered += tail;
                if (buffered == bytes.Length) { await DeliverAsync(buffered).ConfigureAwait(false); buffered = 0; }
                // A cleared builder would keep the room of a large value.
                if (row.Length > largeText) { row = new StringBuilder(); }
                else { row.Clear(); }
            }
            catch (EncoderFallbackException exception) { throw SqlResultPreparation.TranslateFailure(exception); }
        }
        async ValueTask DeliverAsync(int length)
        {
            // An export runs in its own transaction, which only the close of the database ends before it completes.
            ObjectDisposedException.ThrowIf(database.IsClosed, database);
            try { await destination.WriteAsync(bytes.AsMemory(0, length), cancellationToken).ConfigureAwait(false); }
            catch (Exception exception) when (exception is not (OperationCanceledException or OutOfMemoryException))
            { throw new SqlCopyDeliveryException(exception); }
        }
        // A spill reader reserves its workspace on the first MoveNext. This must even
        // precede a wide HEADER, whose first chunk can open the outbound exchange.
        using var values = rows.GetEnumerator();
        bool current = admitReader && values.MoveNext();
        if (options.Header)
        {
            for (int i = 0; i < projections.Count; i++)
            {
                if (i > 0) { row.Append(options.Delimiter); }
                SqlCopyEncoder.Append(row, projections[i].Name, options, false, projections.Count == 1);
            }
            row.Append('\n');
            await WriteAsync().ConfigureAwait(false);
        }
        long count = 0;
        if (!admitReader) { current = values.MoveNext(); }
        while (current)
        {
            cancellationToken.ThrowIfCancellationRequested();
            for (int i = 0; i < projections.Count; i++)
            {
                if (i > 0) { row.Append(options.Delimiter); }
                var text = (string?)evaluator.Evaluate(projections[i].Value!, values.Current);
                SqlCopyEncoder.Append(row, text, options, forced[i], projections.Count == 1);
                // The large values of one row never wait for each other.
                if (row.Length > largeText) { await WriteAsync().ConfigureAwait(false); }
            }
            row.Append('\n');
            await WriteAsync().ConfigureAwait(false);
            count++;
            current = values.MoveNext();
        }
        cancellationToken.ThrowIfCancellationRequested();
        if (buffered > 0) { await DeliverAsync(buffered).ConfigureAwait(false); }
        return new SqlQueryResult(DatabaseResultStatus.Success, count);
    }

    private IEnumerable<object?[]> ReadCopyTable(SqlSelectPlan plan, SqlStatementContext statement, CancellationToken cancellationToken)
    {
        if (plan.Table.ClusteredIndex is not null)
        {
            foreach (var row in Scan(new(plan.Table), statement, cancellationToken))
            {
                CopyUnitRead?.Invoke(row.Row);
                yield return row.Values;
            }
            yield break;
        }
        var defaults = _definitions.Get(plan.Table, cancellationToken).MissingValues;
        // Lock/latch order: root session admission -> snapshot -> catalog image monitor
        // (binding only) -> page pin / optimistic page read. No row/object/writer lock or page
        // latch spans a destination await. The iterator retains at most one nonlocking pin.
        // Share SELECT's owner-scoped access path. Membership is checked while the iterator
        // copies the row, so neither unrelated rows/indexes nor a later page-header lookup
        // can race an already retired owner's reclamation.
        using var iterator = OpenVisibleVersions(plan.Table, statement.Snapshot, metrics: null, cancellationToken);
        iterator.Observe(CopyIteratorOpened);
        while (iterator.MoveNext())
        {
            cancellationToken.ThrowIfCancellationRequested();
            var unit = iterator.Current;
            CopyUnitRead?.Invoke(unit.Row);
            statement.Metrics.RecordsExamined++;
            yield return DecodeRow(unit.Data, unit.Row, plan.Table, defaults, out _, out _);
        }
    }
}
