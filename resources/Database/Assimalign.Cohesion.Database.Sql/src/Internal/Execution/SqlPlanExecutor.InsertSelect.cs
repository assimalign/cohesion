using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Indexing;
using Assimalign.Cohesion.Database.Sql.Catalog;
using Assimalign.Cohesion.Database.Sql.Storage;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal sealed partial class SqlPlanExecutor
{
    private Task<DatabaseResult> ExecuteInsertSelectAsync(SqlInsertSelectPlan plan, SqlStatementContext statement,
        CancellationToken cancellationToken)
        => plan.StreamSource ? ExecuteStreamingInsertAsync(plan, statement, cancellationToken)
            : ExecuteMaterializedInsertAsync(plan, statement, cancellationToken);

    // Keep DML definition checks and locks even when the source can use SELECT
    // operators. Projection identity survives costing and LIMIT initialization.
    private bool CanPipelineSource => !_isDml || _metrics?.Spill?.Insert is not null;

    private bool IsInsertOutput(IReadOnlyList<SqlProjection> projections)
        => _metrics?.Spill?.Insert is { } insert && RecursiveState is null &&
            ReferenceEquals(insert.Output, projections);

    private long OutputBudget(IReadOnlyList<SqlProjection> projections, IReadOnlyList<SqlBoundOrdering> ordering, bool distinct)
        => !distinct && ordering.Count == 0 && IsInsertOutput(projections) ? 0 : SelectBufferBudget;

    // A fitting operator transfers its list to the writer. No client result set,
    // column descriptors or second set of row arrays crosses this boundary.
    private sealed class InsertRows(List<object?[]> rows) : SqlQueryResult(DatabaseResultStatus.Success, rows.Count)
    {
        internal List<object?[]> Rows => rows;
    }

    private DatabaseResult FinishOutput(IReadOnlyList<SqlProjection> projections, List<object?[]> rows)
        => IsInsertOutput(projections) ? new InsertRows(rows) : MaterializeProjected(projections, rows);

    private InsertRows ReadInsertInput(IEnumerable<object?[]> matches, IReadOnlyList<SqlProjection> projections,
        SqlExpressionEvaluator evaluator, SqlRowCount? limit, SqlRowCount? offset, CancellationToken token)
    {
        var rows = InsertInput(_metrics!.Spill!.Insert!.Plan);
        long skip = offset?.Count ?? 0;
        long remaining = limit?.Count ?? long.MaxValue;
        token.ThrowIfCancellationRequested();
        if (remaining == 0) { return new InsertRows(rows); }
        foreach (var source in matches)
        {
            // Evaluate skipped rows too, including their sequence calls.
            var row = ProjectRow(source, projections, evaluator, token);
            if (skip > 0) { skip--; continue; }
            rows.Add(row);
            if (--remaining == 0) { break; }
        }
        return new InsertRows(rows);
    }

    private async Task<DatabaseResult> ExecuteStreamingInsertAsync(SqlInsertSelectPlan plan, SqlStatementContext statement,
        CancellationToken cancellationToken)
    {
        var metrics = statement.Metrics;
        var output = (SqlRelationPlan)StatementInput(plan.Source);
        var scope = metrics.BeginSpill();
        scope.Insert = new(plan, output.OutputProjections);
        metrics.BeginInternalResult();
        IReadOnlyList<object?[]> rows;
        try
        {
            if (RecursiveState is not null)
            {
                var input = InsertInput(plan);
                await foreach (var row in ReadRecursiveQueryAsync(plan.Source, _subqueryValues, statement, cancellationToken).ConfigureAwait(false))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    input.Add(row);
                }
                rows = input;
            }
            else
            {
                var result = await ExecuteRootAsync(plan.Source, statement, cancellationToken, statement.ExecutionSession).ConfigureAwait(false);
                if (result is SqlSpilledResultSet spilled)
                {
                    await using var reader = spilled;
                    // The reader belongs to a blocking operator (for example an
                    // external sort). Drain and close it before taking write locks.
                    var input = InsertInput(plan);
                    foreach (var row in spilled.ReadValues(metrics, _definitions.StatementMemoryBudget, cancellationToken, rawValues: true))
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        input.Add(row);
                    }
                    rows = input;
                }
                else
                {
                    rows = ((InsertRows)result).Rows;
                    if (plan.Overriding != Language.SqlIdentityOverride.None && rows is not SqlSequenceInsertValues)
                    {
                        var identity = new SqlSequenceInsertValues(rows.Count, plan.Overriding);
                        identity.AddRange(rows);
                        rows = identity;
                    }
                }
            }
            // Preserve the old typed handoff after all source expressions have
            // run, before any coercion, identity reservation or target default.
            for (int index = 0; index < rows.Count; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var row = rows[index];
                for (int i = 0; i < row.Length; i++)
                { row[i] = SqlMaterializedRow.ReadValue(row[i], output.OutputProjections[i].Type); }
            }
        }
        catch (System.Exception failure)
        {
            CloseJoinTemp(metrics, failure, null);
            throw;
        }
        finally
        {
            metrics.EndInternalResult();
            scope.Insert = null;
        }
        CloseJoinTemp(metrics, null, null);
        return await ExecuteInsertRowsAsync(plan.Table, plan.TargetOrdinals, rows, statement, cancellationToken, plan.Returning,
            onConflict: plan.OnConflict).ConfigureAwait(false);
    }

    private static List<object?[]> InsertInput(SqlInsertSelectPlan plan)
        => SqlSequenceExecution.Current is not null || plan.Overriding != Language.SqlIdentityOverride.None
            ? new SqlSequenceInsertValues(0, plan.Overriding) : [];

    // Preserve both admissions and their order for sources that may read the destination.
    private async Task<DatabaseResult> ExecuteMaterializedInsertAsync(SqlInsertSelectPlan plan, SqlStatementContext statement,
        CancellationToken cancellationToken)
    {
        await using var source = (DatabaseResultSet)await ExecuteAsync(plan.Source, statement, cancellationToken).ConfigureAwait(false);
        if (source.Columns.Count != plan.TargetOrdinals.Count)
        {
            throw new SqlExecutionException(SqlExecutionException.InternalErrorCode,
                string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.InsertSelectWidth, source.Columns.Count, plan.TargetOrdinals.Count));
        }
        List<object?[]> rows = SqlSequenceExecution.Current is not null || plan.Overriding != Language.SqlIdentityOverride.None
            ? new SqlSequenceInsertValues(0, plan.Overriding) : new List<object?[]>();
        SqlSelectMemory retained = default;
        try
        {
            // The child (including a recursive or window child) released its output at
            // handoff. Both live lists now belong to INSERT, sharing wide cells by identity.
            var materialized = source as SqlMaterializedResultSet;
            bool admitResult = materialized is not null && !SkipsDmlReservation("result");
            if (admitResult)
            {
                for (int i = 0; i < materialized!.Rows.Count; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    ReserveSelectRow(ref retained, materialized.Rows[i]);
                }
            }
            await foreach (var sourceRow in source.GetRowsAsync(cancellationToken).ConfigureAwait(false))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var row = new object?[sourceRow.FieldCount];
                for (int i = 0; i < row.Length; i++)
                {
                    row[i] = SqlMaterializedRow.ReadValue(sourceRow, i, source.Columns[i].Type);
                }
                if (!SkipsDmlReservation("copy")) { ReserveSelectRow(ref retained, row); }
                rows.Add(row);
            }
            if (admitResult) { ReleaseSelectRows(ref retained, materialized!.Rows); }
            materialized?.ClearRows();
            return await ExecuteInsertRowsAsync(plan.Table, plan.TargetOrdinals, rows, statement, cancellationToken, plan.Returning,
                onConflict: plan.OnConflict).ConfigureAwait(false);
        }
        finally { ReleaseSelectMemory(ref retained); }
    }

    /// <summary>
    /// The shared literal/query insertion path: coerce values, apply omitted
    /// defaults, validate all row constraints, acquire reference and unique locks,
    /// then publish the complete write set within one transactional statement.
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
                orderedDefaults = target < 0 || table.Columns[ordinal].Identity is not null && sourceRows is SqlSequenceInsertValues { Overriding: Language.SqlIdentityOverride.User };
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
                orderedDefaults, cancellationToken).ConfigureAwait(false);
        }
        rows.AddRange(generated.Select(values => (SqlRowCodec.Encode(table, values, statement.Transaction.Sequence), values)));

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
                if (identityOrdinal >= 0 && (identityTargetIndex < 0 || sourceRows is SqlSequenceInsertValues { Overriding: Language.SqlIdentityOverride.User } || valueRows is not null &&
                    valueRows[rowIndex][identityTargetIndex].Kind == SqlBoundExpressionKind.DefaultItem))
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
                    if (table.Columns[ordinal].Identity is not null && sourceRows is SqlSequenceInsertValues { Overriding: Language.SqlIdentityOverride.User }) { continue; }
                    if (table.Columns[ordinal].Identity is { IsAlways: true } && sourceRows is not SqlSequenceInsertValues { Overriding: Language.SqlIdentityOverride.System })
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
        // before the apply gate. Every row is validated before the first write.
        var references = new List<SqlParentReference>();
        ValidateRows(table, rows.Select(row => row.Values).ToList(), statement, cancellationToken, references: references);
        await AcquireParentRowLocksAsync(references, statement, cancellationToken).ConfigureAwait(false);
        var uniqueKeyHashes = new List<ulong>();
        foreach (var (_, values) in rows)
        {
            ValidateIndexKeysAndCollectUniqueHashes(indexes, table, values, uniqueKeyHashes, cancellationToken);
        }
        await AcquireUniqueKeyLocksAsync(statement, table.ObjectId, uniqueKeyHashes, cancellationToken).ConfigureAwait(false);
        var returned = returning is null ? null : new List<object?[]>(rows.Count);
        var returningEvaluator = returning is null ? null : ExecutionEvaluator(_subqueryValues, cancellationToken);
        if (HasSequenceProjection(returning))
        {
            foreach (var row in rows) { returned!.Add(ProjectRow(row.Values, returning!, returningEvaluator!, cancellationToken)); }
        }
        try
        {
            return await statement.Coordinator.ApplyStatementAsync(statement.Transaction, async bracket =>
            {
                foreach (var (record, values) in rows)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var (pageId, slotIndex) = _storage.InsertRow(bracket, table.ObjectId, record);
                    statement.Coordinator.VersionStore.RecordCreated(statement.Transaction.Sequence, pageId, slotIndex);
                    await InsertIndexEntriesAsync(statement, bracket, indexes, table, values,
                        SqlRecordLocation.Pack(pageId, slotIndex), cancellationToken).ConfigureAwait(false);
                    if (returned is not null && !HasSequenceProjection(returning)) { returned.Add(ProjectRow(values, returning!, returningEvaluator!, cancellationToken)); }
                }
                AfterInsertApplied?.Invoke();
                return await statement.PrepareResultAsync(returned is null ? new SqlQueryResult(DatabaseResultStatus.Success, rows.Count)
                    : MaterializeProjected(returning!, returned, rows.Count), cancellationToken).ConfigureAwait(false);
            }, durable: false, cancellationToken, waitForAdmission: statement.ProvisioningSchema is null).ConfigureAwait(false);
        }
        catch (IndexUniqueViolationException exception)
        {
            throw TranslateUniqueViolation(table, exception);
        }
    }

    /// <summary>One default-resolution path for omitted INSERT columns and explicit DEFAULT assignments.</summary>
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
