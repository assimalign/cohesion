using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Indexing;
using Assimalign.Cohesion.Database.Sql.Language;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal sealed partial class SqlPlanExecutor
{
    // Test seam outside the apply bracket, with the source still open.
    internal static Func<Task>? BetweenInsertBatches { get; set; }

    // The source of an INSERT and a relation that a joined write reads may use every SELECT operator.
    // The other writes keep their own.
    private const byte writeSource = 64;
    private bool CanPipelineSource => !_isDml || (_expressionFlags & writeSource) != 0;

    private async Task<DatabaseResult> ExecuteInsertSelectAsync(SqlInsertSelectPlan plan, SqlStatementContext statement,
        CancellationToken cancellationToken)
    {
        using var batch = new SqlInsertBatch(plan, KeepsEveryRow(plan), statement.Metrics,
            _definitions.StatementMemoryBudget);
        try
        {
            await WriteFullBatchesAsync(plan, batch, statement, cancellationToken).ConfigureAwait(false);
            var result = await WriteInsertBatchAsync(plan, batch, statement, cancellationToken).ConfigureAwait(false);
            if (batch.Savepoint is { } savepoint)
            {
                await statement.Coordinator.ReleaseSavepointAsync(statement.Transaction, savepoint,
                    CancellationToken.None).ConfigureAwait(false);
                // DO NOTHING that wrote no row has nothing to protect (ExecuteUpsertRowsAsync).
                if (plan.OnConflict is { DoUpdate: false } && result.AffectedCount == 0)
                {
                    statement.Coordinator.LockManager.ReleaseSince(batch.Mark!.Value);
                }
            }
            return result;
        }
        catch when (batch.Savepoint is not null && !_storage.IsOffline)
        {
            await UndoBatchesAsync(statement, batch.Savepoint).ConfigureAwait(false);
            throw;
        }
    }

    // Reads the source to its end and writes every batch but the last one.
    private async Task WriteFullBatchesAsync(SqlInsertSelectPlan plan, SqlInsertBatch batch, SqlStatementContext statement,
        CancellationToken cancellationToken)
    {
        var metrics = statement.Metrics;
        var statementValues = _subqueryValues;
        metrics.BeginInternalResult();
        _expressionFlags |= writeSource;
        var source = ReadInsertSourceAsync(plan, batch, statement, cancellationToken).GetAsyncEnumerator(cancellationToken);
        try
        {
            while (await source.MoveNextAsync().ConfigureAwait(false))
            {
                if (batch.TryAdd(source.Current)) { continue; }

                // The first row that does not fit proves we need more than one bracket.
                batch.Savepoint ??= await statement.Coordinator.CreateSavepointAsync(statement.Transaction,
                    cancellationToken).ConfigureAwait(false);
                batch.HasMore = true;
                // RETURNING binds to the statement frame even while the source has child frames.
                var sourceValues = _subqueryValues;
                _subqueryValues = statementValues;
                long written;
                try { written = (await WriteInsertBatchAsync(plan, batch, statement, cancellationToken).ConfigureAwait(false)).AffectedCount; }
                finally { _subqueryValues = sourceValues; }

                batch.HasMore = false;
                batch.Complete(written);
                ClearPreparedIndexRows();
                _storage.ConfirmPendingCommits();
                if (BetweenInsertBatches is { } between) { await between().ConfigureAwait(false); }
                batch.TryAdd(source.Current);
            }
            await source.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception failure)
        {
            try { await source.DisposeAsync().ConfigureAwait(false); }
            catch (Exception cleanup) { failure.Data[nameof(SqlInsertBatch)] = cleanup; }
            var translated = TranslateSpillFailure(metrics, failure, null);
            CloseJoinTemp(metrics, translated, null);
            if (!ReferenceEquals(translated, failure)) { throw translated; }
            throw;
        }
        finally
        {
            _expressionFlags = (byte)(_expressionFlags & ~writeSource);
            metrics.EndInternalResult();
        }
        CloseJoinTemp(metrics, null, null);
    }

    private Task<DatabaseResult> WriteInsertBatchAsync(SqlInsertSelectPlan plan, SqlInsertBatch batch,
        SqlStatementContext statement, CancellationToken cancellationToken)
    {
        batch.Mark ??= statement.Coordinator.LockManager.MarkStatement(statement.Transaction.Sequence);
        var projections = ((SqlRelationPlan)StatementInput(plan.Source)).OutputProjections;
        foreach (var row in batch)
        {
            cancellationToken.ThrowIfCancellationRequested();
            for (int i = 0; i < row.Length; i++) { row[i] = SqlMaterializedRow.ReadValue(row[i], projections[i].Type); }
        }
        return ExecuteInsertRowsAsync(plan.Table, plan.TargetOrdinals, batch, statement, cancellationToken, plan.Returning,
            onConflict: plan.OnConflict);
    }

    // A host can end the transaction from another thread at any time. Its rollback then takes the batches
    // back, and the session reports that end.
    private static async Task UndoBatchesAsync(SqlStatementContext statement, TransactionSavepoint? savepoint)
    {
        var transaction = statement.Transaction;
        try
        {
            if (savepoint is not null && transaction.State == TransactionState.Active)
            {
                await statement.Coordinator.RollbackToSavepointAsync(transaction, savepoint, CancellationToken.None)
                    .ConfigureAwait(false);
                await statement.Coordinator.ReleaseSavepointAsync(transaction, savepoint, CancellationToken.None).ConfigureAwait(false);
            }
        }
        catch (Exception exception) when (TransactionCoordinator.GetUndoFailureCode(exception) is not null)
        {
            if (!ReleaseEnded(statement)) { throw; }
        }
        ReleaseEnded(statement);
    }

    // Locks granted after the end of a transaction have no other owner.
    private static bool ReleaseEnded(SqlStatementContext statement)
    {
        try { statement.Coordinator.ReadOwnWrites(statement.Transaction, static () => true); }
        catch (TransactionAbortedException)
        {
            statement.Coordinator.LockManager.ReleaseAll(statement.Transaction.Sequence);
            return true;
        }
        catch (Exception exception) when (TransactionCoordinator.GetUndoFailureCode(exception) is not null) { }
        return false;
    }

    // An update that moves a unique key decides over all proposals. A RETURNING list with a sequence
    // call is evaluated before the rows are written: its calls come after every call the write makes,
    // and it reads the target as it was before the statement. Each needs all rows in one bracket.
    private static bool KeepsEveryRow(SqlInsertSelectPlan plan)
        => plan.HoldsConflicts || HasSequenceProjection(plan.Returning) &&
            (plan.WriteReadsTarget || plan.OnConflict is { DoUpdate: true } || DrawsFromSequence(plan.Table));

    // An assignment of ON CONFLICT, or RETURNING, may call a sequence between two batches of the source.
    private static bool WriteCallsSequences(SqlInsertSelectPlan plan)
        => plan.OnConflict is { DoUpdate: true } || HasSequenceProjection(plan.Returning) || DrawsFromSequence(plan.Table);

    // Sequence calls of the source come before those of the target's defaults.
    private static bool DrawsFromSequence(SqlCatalogTable table)
        => table.Columns.Exists(column => column.Identity is not null ||
            column.DefaultFunctionCalls.Exists(call => call.StartsWith("S:", StringComparison.Ordinal)));

    // Literal rows may also carry sequence captures. A SELECT batch needs only the override.
    private static SqlIdentityOverride IdentityOverride(IReadOnlyList<object?[]> rows)
        => rows switch
        {
            SqlSequenceInsertValues values => values.Overriding,
            SqlInsertBatch batch => batch.Overriding,
            _ => SqlIdentityOverride.None,
        };

    private static List<object?[]>? ReturnedRows(SqlInsertBatch? batch, IReadOnlyList<SqlProjection>? returning, int count)
        => returning is null ? null : batch is not null ? batch.Returned ??= [] : new List<object?[]>(count);

    private static void AddReturned(SqlInsertBatch? batch, List<object?[]> returned, object?[] row)
    {
        batch?.ReserveReturned(row);
        returned.Add(row);
    }

    // Only the last batch hands over the RETURNING rows.
    private static ValueTask<DatabaseResult> InsertResultAsync(SqlInsertBatch? batch, int count, List<object?[]>? returned,
        IReadOnlyList<SqlProjection>? returning, SqlStatementContext statement, CancellationToken cancellationToken)
    {
        if (batch is { HasMore: true }) { return new(new SqlQueryResult(DatabaseResultStatus.Success, count)); }
        long affected = count + (batch?.Written ?? 0);
        return statement.PrepareResultAsync(returned is null ? new SqlQueryResult(DatabaseResultStatus.Success, affected)
            : MaterializeProjected(returning!, returned, affected), cancellationToken);
    }

    /// <summary>
    /// The shared literal/query insertion path: coerce values, apply omitted
    /// defaults, validate all row constraints, acquire reference and unique locks,
    /// then apply the batch in one physical bracket.
    /// </summary>
    private async Task<DatabaseResult> ExecuteInsertRowsAsync(SqlCatalogTable table, IReadOnlyList<int> targetOrdinals,
        IReadOnlyList<object?[]> sourceRows, SqlStatementContext statement, CancellationToken cancellationToken,
        IReadOnlyList<SqlProjection>? returning = null, IReadOnlyList<SqlBoundExpression[]>? valueRows = null,
        SqlOnConflictPlan? onConflict = null)
    {
        await AcquireReferenceIntentLocksAsync(table, statement, cancellationToken, incoming: onConflict?.DoUpdate == true).ConfigureAwait(false);
        var indexes = GetLiveIndexes(table, statement);
        EnsureUpsertIndexes(table, indexes, onConflict);
        var bound = _definitions.Get(table, cancellationToken);
        var defaults = bound.DefaultValues;
        // Identity and non-immutable calls (including sequence functions) must interleave
        // with conflict projection. Constants and immutable expressions keep batch locking.
        bool orderedDefaults = false;
        if (onConflict is not null)
        {
            for (int ordinal = 0; ordinal < table.Columns.Count && !orderedDefaults; ordinal++)
            {
                if (table.Columns[ordinal].Identity is null && defaults[ordinal] is not SqlBoundDefault { RequiresSourceOrder: true }) { continue; }
                int target = -1;
                for (int i = 0; i < targetOrdinals.Count; i++) { if (targetOrdinals[i] == ordinal) { target = i; break; } }
                orderedDefaults = target < 0 || table.Columns[ordinal].Identity is not null &&
                    IdentityOverride(sourceRows) == SqlIdentityOverride.User;
                if (!orderedDefaults && valueRows is not null)
                {
                    for (int i = 0; i < valueRows.Count; i++)
                    { if (valueRows[i][target].Kind == SqlBoundExpressionKind.DefaultItem) { orderedDefaults = true; break; } }
                }
                for (int i = 0; i < onConflict.Assignments.Count && !orderedDefaults; i++)
                { var assignment = onConflict.Assignments[i]; orderedDefaults = assignment.Ordinal == ordinal && assignment.Value.Kind == SqlBoundExpressionKind.DefaultItem; }
            }
        }
        var domainEvaluator = bound.Domains.Count == 0 && bound.Generated is null ? null : ExecutionEvaluator(null, cancellationToken, transactionTimestamp: statement.TransactionStart);
        var rows = new List<(byte[] Record, object?[] Values)>(sourceRows.Count);
        int identityOrdinal = -1;
        int identityTargetIndex = -1;
        for (int ordinal = 0; ordinal < table.Columns.Count; ordinal++)
        {
            if (table.Columns[ordinal].Identity is not null) { identityOrdinal = ordinal; break; }
        }
        if (identityOrdinal >= 0)
        {
            for (int index = 0; index < targetOrdinals.Count; index++)
            {
                if (targetOrdinals[index] == identityOrdinal) { identityTargetIndex = index; break; }
            }
        }
        var generated = SqlSequenceInsertValues.ScopeRows(sourceRows, BuildRows(), table);
        if (onConflict is not null)
        {
            return await ExecuteUpsertRowsAsync(table, indexes, generated, onConflict, returning, statement,
                orderedDefaults, sourceRows as SqlInsertBatch, cancellationToken).ConfigureAwait(false);
        }
        foreach (var values in generated)
        {
            rows.Add((ReserveStagedRow(statement, SqlRowCodec.Encode(table, values, statement.Transaction.Sequence), sourceRows as SqlInsertBatch), values));
        }

        IEnumerable<object?[]> BuildRows()
        {
            for (int rowIndex = 0; rowIndex < sourceRows.Count; rowIndex++)
            {
                var sourceRow = sourceRows[rowIndex];
                cancellationToken.ThrowIfCancellationRequested();
                if (sourceRow.Length != targetOrdinals.Count)
                {
                    throw new SqlExecutionException(SqlExecutionException.InternalErrorCode,
                        string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.InsertRowWidth, sourceRow.Length, targetOrdinals.Count));
                }
                var values = new object?[table.Columns.Count];
                var assigned = new bool[table.Columns.Count];
                // Reserve a requested identity before any column's NOT NULL/default validation,
                // including when ALTER appended it after another required column. A failed row
                // consumes its generated value; explicit BY DEFAULT assignments never allocate.
                if (identityOrdinal >= 0 && (identityTargetIndex < 0 ||
                    IdentityOverride(sourceRows) == SqlIdentityOverride.User ||
                    valueRows is not null && valueRows[rowIndex][identityTargetIndex].Kind == SqlBoundExpressionKind.DefaultItem))
                {
                    values[identityOrdinal] = ResolveColumnDefault(table, identityOrdinal, defaults[identityOrdinal], statement, cancellationToken);
                    assigned[identityOrdinal] = true;
                }
                for (int i = 0; i < targetOrdinals.Count; i++)
                {
                    if (valueRows is not null && valueRows[rowIndex][i].Kind == SqlBoundExpressionKind.DefaultItem)
                    {
                        continue;
                    }
                    int ordinal = targetOrdinals[i];
                    if (table.Columns[ordinal].Identity is not null && IdentityOverride(sourceRows) == SqlIdentityOverride.User) { continue; }
                    if (table.Columns[ordinal].Identity is { IsAlways: true } && IdentityOverride(sourceRows) != SqlIdentityOverride.System)
                    {
                        throw SqlPlanningException.IdentityViolation(table.Columns[ordinal].Name, ErrorMessages.IdentityInsertForbidden);
                    }
                    values[ordinal] = onConflict is null ? CoerceInput(sourceRow[i], table, ordinal)
                        : CoerceUpsertColumn(table, ordinal, sourceRow[i]);
                    assigned[ordinal] = true;
                }
                for (int ordinal = 0; ordinal < values.Length; ordinal++)
                {
                    if (!assigned[ordinal])
                    {
                        // The bound DEFAULT's value, or NULL, or the NOT NULL failure, for a column without one.
                        values[ordinal] = ResolveColumnDefault(table, ordinal, defaults[ordinal], statement, cancellationToken, onConflict is not null);
                    }
                }

                if (bound.Generated is not null) { ComputeGenerated(bound, values, domainEvaluator!); }

                // Every column of a domain is assigned by an INSERT, its default included (phase E3).
                if (domainEvaluator is not null)
                {
                    CheckDomains(bound, values, domainEvaluator);
                }

                // A conflict proposal may be discarded without ever becoming a stored row.
                yield return values;
            }

        }

        // As with literal INSERT, acquire reference locks and unique-key locks
        // before the apply gate. Validate the whole batch before its first write.
        var references = new List<SqlParentReference>();
        var batch = sourceRows as SqlInsertBatch;
        ValidateRows(table, rows.ConvertAll(static row => row.Values), statement, cancellationToken, references: references, batch: batch);
        await AcquireParentRowLocksAsync(references, statement, cancellationToken).ConfigureAwait(false);
        var uniqueKeyHashes = new List<ulong>();
        foreach (var (_, values) in rows)
        {
            ValidateIndexKeysAndCollectUniqueHashes(indexes, table, values, uniqueKeyHashes, cancellationToken);
        }
        await AcquireUniqueKeyLocksAsync(statement, table.ObjectId, uniqueKeyHashes, cancellationToken).ConfigureAwait(false);
        var returned = ReturnedRows(batch, returning, rows.Count);
        var returningEvaluator = returning is null ? null : ExecutionEvaluator(_subqueryValues, cancellationToken);
        if (HasSequenceProjection(returning))
        {
            foreach (var row in rows)
            {
                AddReturned(batch, returned!,
                    ProjectRow(row.Values, returning!, returningEvaluator!, cancellationToken));
            }
        }
        try
        {
            return await statement.Coordinator.ApplyStatementAsync(statement.Transaction, async bracket =>
            {
                foreach (var (record, values) in rows)
                {
                    statement.Metrics.Spill?.Kept?.Forget();
                    cancellationToken.ThrowIfCancellationRequested();
                    var (pageId, slotIndex) = _storage.InsertVersion(bracket, table.ObjectId, record, statement.Coordinator.VersionStore);
                    await InsertIndexEntriesAsync(statement, bracket, indexes, table, values,
                        SqlRecordLocation.Pack(pageId, slotIndex), cancellationToken).ConfigureAwait(false);
                    if (returned is not null && !HasSequenceProjection(returning))
                    {
                        AddReturned(batch, returned,
                            ProjectRow(values, returning!, returningEvaluator!, cancellationToken));
                    }
                }
                AfterInsertApplied?.Invoke();
                return await InsertResultAsync(batch, rows.Count, returned, returning, statement, cancellationToken).ConfigureAwait(false);
            }, durable: false, cancellationToken).ConfigureAwait(false);
        }
        catch (IndexUniqueViolationException exception)
        {
            throw TranslateUniqueViolation(table, exception);
        }
    }

    /// <summary>
    /// One default-resolution path for omitted INSERT columns and explicit DEFAULT assignments.
    /// </summary>
    private object? ResolveColumnDefault(SqlCatalogTable table, int ordinal, SqlBoundExpression? boundDefault, SqlStatementContext statement,
        CancellationToken cancellationToken, bool upsert = false)
    {
        var column = table.Columns[ordinal];
        // Incoming FK actions are discovered from the live graph after planning. A new
        // sequence dependency must replan: acquiring its grant here would invert lock order.
        SqlSequenceExecution.RequireDefaultGrants(column);
        if (column.Identity is not null)
        {
            try
            {
                return CoerceForColumn(SqlSequenceExecution.Current!.AllocateIdentity(table.ObjectId, column.Name), column);
            }
            catch (SqlCatalogException failure)
            {
                throw new SqlPlanningException(failure.Diagnostics[0].Code!, failure.Message, innerException: failure);
            }
        }
        if (boundDefault is null)
        {
            if (table.HasGeneratedColumns) { return null; }
            if (upsert) { return CoerceUpsertColumn(table, ordinal, null); }
            return ResolveDefault(column, null);
        }
        object? value = DefaultValue((upsert || table.HasGeneratedColumns) && boundDefault is SqlBoundDefault expression ? expression.Value : boundDefault,
            cancellationToken, statement.TransactionStart);
        if (table.HasGeneratedColumns) { return CoerceInput(value, table, ordinal); }
        if (upsert) { return CoerceUpsertColumn(table, ordinal, value); }
        return value is null ? CoerceForColumn(null, column) : value;
    }
}
