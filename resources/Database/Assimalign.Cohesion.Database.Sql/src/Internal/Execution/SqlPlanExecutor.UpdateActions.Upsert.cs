using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal sealed partial class SqlPlanExecutor
{
    private async Task<DatabaseResult> ExecuteReferentialUpsertAsync(SqlCatalogTable table, List<SqlUpsertWrite> writes,
        SqlOnConflictPlan plan, IReadOnlyList<SqlProjection>? returning, SqlStatementContext statement,
        SqlInsertBatch? batch, CancellationToken cancellationToken, LockStatementMark initialMark)
    {
        bool applying = false;
        try
        {
            using var attempt = statement.Metrics.BeginReferentialAttempt(_definitions.StatementMemoryBudget);
            await AcquireReferenceIntentLocksAsync(table, statement, cancellationToken, cascade: true).ConfigureAwait(false);
            var rows = new Dictionary<(ulong ObjectId, SqlRowId Row), SqlConstraintUpdate>();
            var direct = new List<SqlConstraintUpdate>(writes.Count);
            int insertion = 0;
            foreach (var write in writes)
            {
                var rowId = write.OldRow ?? SqlRowId.Planned(insertion++);
                var row = new SqlConstraintUpdate(table, rowId, write.OldValues ?? [], (object?[])write.Values.Clone(),
                    write.OldRow.HasValue ? AssignedOrdinals(plan.Assignments) : []);
                rows.Add((table.ObjectId, rowId), row);
                var memory = statement.Metrics.DmlMemory(_definitions.StatementMemoryBudget)!;
                if (write.OldValues is not null) { memory.Retain(write.OldValues); }
                memory.Retain(write.Values);
                memory.Retain(write.Record);
                memory.Retain(row.NewValues);
                memory.Reserve(384L + 32L * row.Assigned.Count);
                direct.Add(row);
            }
            var pending = await CollectReferentialUpdatesAsync([], [], statement, cancellationToken, rows, validateUpdates: true).ConfigureAwait(false);
            ReservePlanned(table, insertion, cancellationToken, rows);
            var evaluator = ExecutionEvaluator(_subqueryValues, cancellationToken);
            var returned = returning is null ? null : new List<object?[]>(direct.Count);
            if (returned is not null)
            {
                foreach (var write in writes)
                {
                    AddReturned(batch, returned, batch is null ? ProjectReturning(write.Values, returning!, evaluator, cancellationToken)
                        : ProjectRow(write.Values, returning!, evaluator, cancellationToken));
                }
            }
            return await statement.Coordinator.ApplyStatementAsync(statement.Transaction, async bracket =>
            {
                applying = true;
                await ApplyConstraintUpdatesAsync(pending, statement, bracket, cancellationToken).ConfigureAwait(false);
                AfterInsertApplied?.Invoke();
                return await statement.PrepareResultAsync(returned is null ? new SqlQueryResult(DatabaseResultStatus.Success, direct.Count)
                    : MaterializeProjected(returning!, returned, direct.Count), cancellationToken).ConfigureAwait(false);
            }, durable: false, cancellationToken).ConfigureAwait(false);
        }
        catch (SqlCascadeLockRetry) { throw; } // arbitration owns release/restart
        catch (SqlDefinitionChangedException) { throw; }
        catch when (!applying && !_storage.IsOffline)
        {
            statement.Coordinator.LockManager.ReleaseSince(initialMark);
            throw;
        }
    }
}
