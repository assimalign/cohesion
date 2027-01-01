using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Indexing;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal sealed partial class SqlPlanExecutor
{
    // Keep association state out of the ordinary DML async state machines and apply closures.
    private async Task<DatabaseResult> ExecuteJoinedUpdateAsync(SqlUpdatePlan plan, SqlStatementContext statement, CancellationToken cancellationToken)
    {
        await PrepareJoinedUpdateIntentsAsync(plan, statement, cancellationToken).ConfigureAwait(false);
        if (HasUpdateActions(plan.Table, plan.Assignments))
        { return await ExecuteReferentialUpdateAsync(plan, statement, cancellationToken).ConfigureAwait(false); }
        var associations = await CollectDmlAssociationsAsync(
            plan.Source!, statement, cancellationToken, rejectMultiple: true).ConfigureAwait(false);
        if (associations.Count == 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return await statement.PrepareResultAsync(plan.Returning is null ? new SqlQueryResult(DatabaseResultStatus.Success, 0)
                : MaterializeProjected(plan.Returning, [], 0), cancellationToken).ConfigureAwait(false);
        }
        var evaluator = ExecutionEvaluator(_subqueryValues, cancellationToken,
            AllShared(plan.Source!.Associations.Columns.Count));
        var indexes = GetLiveIndexes(plan.Table, statement);
        var targets = new List<(SqlRowId Row, object?[] Values)>(associations.Count);
        // Fully drain and dispose the candidate cursor before row-lock waits or writes.
        // This materialization also prevents Halloween revisits when SET moves an index key.
        foreach (var row in associations.Values) { targets.Add((row.Row, row.TargetValues)); }

        var returned = plan.Returning is null ? null : new List<object?[]>(targets.Count);
        var replacements = new List<(SqlRowId Row, object?[] OldValues, object?[] NewValues, byte[] NewVersion)>(targets.Count);
        var bound = _definitions.Get(plan.Table, cancellationToken);

        // Only the columns the statement sets are assigned their domain (phase E3): listed once, not per row.
        int[]? assigned = bound.Domains.Count > 0 ? plan.Assignments.MapToArray(static assignment => assignment.Ordinal) : null;
        foreach (var (rowId, values) in targets)
        {
            using var rowScope = SqlSequenceExecution.Current?.BeginRow();
            cancellationToken.ThrowIfCancellationRequested();
            var updated = (object?[])values.Clone();
            var input = associations[rowId].Values;

            foreach (var (ordinal, expression) in plan.Assignments)
            {
                if (_subqueryValues?.PrepareDmlValues == true)
                {
                    await PrepareDmlValueAsync(expression, input, statement, cancellationToken).ConfigureAwait(false);
                }
                // Assignments evaluate against the ORIGINAL row (SQL semantics).
                updated[ordinal] = expression.Kind == SqlBoundExpressionKind.DefaultItem
                    ? ResolveColumnDefault(plan.Table, ordinal, bound.DefaultValues[ordinal], statement, cancellationToken)
                    : CoerceInput(evaluator.Evaluate(expression, input, copySharedBinary: true), plan.Table, ordinal);
            }

            if (bound.Generated is not null) { ComputeGenerated(bound, updated, evaluator); }
            if (assigned is not null)
            {
                CheckDomains(bound, updated, evaluator, assigned);
            }

            var memory = statement.Metrics.DmlMemory(_definitions.StatementMemoryBudget)!;
            memory.Retain(updated);
            memory.Reserve(384L + 32L * plan.Assignments.Count); // replacements and final-state constraint maps
            var version = EncodeVersion(plan.Table, updated, statement);
            memory.Retain(version);
            replacements.Add((rowId, values, updated, version));
        }

        // Row locks come before the constraint reads, not after them: the
        // incoming-reference check below reads child tables in latest state, and
        // that is only sound while this statement holds the exclusive lock on
        // every row whose key it might be changing (the referential-locking note
        // in SqlPlanExecutor.Constraints.cs).
        await AcquireRowWriteLocksAsync(statement, plan.Table, targets.ConvertAll(t => t.Row), cancellationToken).ConfigureAwait(false);

        var references = new List<SqlParentReference>();
        var pendingUpdates = BuildConstraintUpdates(plan.Table, replacements,
            static row => (row.Row, row.OldValues, row.NewValues), plan.Assignments);
        try
        {
            foreach (var replacement in replacements)
            {
                ValidateParentUpdate(plan.Table, replacement.OldValues, replacement.NewValues, statement, cancellationToken, updates: pendingUpdates);
            }

            ValidateRows(plan.Table, replacements.ConvertAll(static row => row.NewValues), statement, cancellationToken,
                references: references, updates: pendingUpdates);
        }
        catch (SqlConstraintViolationException violation) when (violation.ConstraintKind == "FOREIGN KEY")
        {
            // A target that another transaction replaced is a write conflict, as in a plain UPDATE.
            RecheckDmlTargets(plan.Table, associations, statement, cancellationToken);
            throw;
        }
        await AcquireParentRowLocksAsync(references, statement, cancellationToken).ConfigureAwait(false);

        // A reassigned foreign key releases the row's old parent as well as taking
        // on the new one, so the old parent row needs the same shared lock. Keys
        // the statement leaves alone are already covered by the locks above.
        var released = new List<SqlParentReference>();
        CollectReleasedReferences(plan.Table, replacements.ConvertAll(row => row.OldValues), released, statement, cancellationToken,
            changed: (reference, index) => reference.ChildKey.Ordinals.Exists(ordinal =>
            {
                return !ValuesEqual(replacements[index].NewValues[ordinal], replacements[index].OldValues[ordinal]);
            }));
        await AcquireParentRowLocksAsync(released, statement, cancellationToken, validate: false).ConfigureAwait(false);

        // Unique key locks after the row locks (the lock-ordering rule): both the
        // old key (its entry is tombstoned) and the new key (its entry is
        // inserted) of every unique index.
        var uniqueKeyHashes = new List<ulong>();
        foreach (var (_, oldValues, newValues, _) in replacements)
        {
            CollectUniqueKeyHashes(indexes, plan.Table, oldValues, uniqueKeyHashes, cancellationToken);
            ValidateIndexKeysAndCollectUniqueHashes(indexes, plan.Table, newValues, uniqueKeyHashes, cancellationToken);
        }

        await AcquireUniqueKeyLocksAsync(statement, plan.Table.ObjectId, uniqueKeyHashes, cancellationToken).ConfigureAwait(false);
        if (HasSequenceProjection(plan.Returning))
        {
            foreach (var replacement in replacements)
            {
                var output = DmlReturningRow(associations[replacement.Row].Values, replacement.NewValues);
                returned!.Add(ProjectReturning(output, plan.Returning!, evaluator, cancellationToken));
            }
        }

        try
        {
            return await statement.Coordinator.ApplyStatementAsync(statement.Transaction, async bracket =>
            {
                RecheckDmlTargets(plan.Table, associations, statement, cancellationToken);
                await RemoveUpdatesAsync(statement, bracket, plan.Table, indexes, replacements, cancellationToken).ConfigureAwait(false);
                int applied = 0;
                foreach (var (rowId, oldValues, newValues, newVersion) in replacements)
                {
                    await AddVersionAsync(statement, bracket, plan.Table, newVersion, newValues, cancellationToken,
                        (rowId, oldValues), indexes, checkCancellation: (applied++ & 63) == 0).ConfigureAwait(false);
                    if (returned is not null && !HasSequenceProjection(plan.Returning))
                    {
                        var output = DmlReturningRow(
                            associations[rowId].Values, newValues);
                        returned.Add(ProjectReturning(output, plan.Returning!, evaluator, cancellationToken));
                    }
                }

                return await statement.PrepareResultAsync(returned is null ? new SqlQueryResult(DatabaseResultStatus.Success, replacements.Count)
                    : MaterializeProjected(plan.Returning!, returned, replacements.Count), cancellationToken).ConfigureAwait(false);
            }, durable: false, cancellationToken).ConfigureAwait(false);
        }
        catch (IndexUniqueViolationException exception)
        {
            throw TranslateUniqueViolation(plan.Table, exception);
        }
    }
}
