using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Indexing;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal sealed partial class SqlPlanExecutor
{
    // Row locks are taken in the order of the places, this many at a time.
    private const int maximumSortedPlaces = 64 * 1024;

    // Test seam outside the apply bracket.
    internal static Func<Task>? BetweenDmlBatches { get; set; }

    // A write of many rows keeps their places in the temporary files of the statement.
    private static bool SpillsPlaces(SqlPlan plan)
        => StatementInput(plan is SqlSequenceScopePlan scope ? scope.Input : plan) is SqlUpdatePlan or SqlDeletePlan;

    // The search ends before the first write, so the statement never meets a row it wrote. Rows that do
    // not fit one bracket are dropped again: only their places stay, and each batch reads its own rows.
    private void AddTarget(SqlDmlTargets targets, (SqlRowId Row, object?[] Values) row, SqlPlan plan,
        SqlStatementContext statement, CancellationToken cancellationToken)
    {
        long budget = _definitions.StatementMemoryBudget;
        if (targets.Batches is null)
        {
            if (targets.TryAdd(row, budget)) { return; }
            if (KeepsEveryRow(plan, statement, cancellationToken))
            {
                targets.AddWhole(row);
                return;
            }
            StartBatches(targets, plan, statement, cancellationToken);
            targets.Clear();
            targets.Capacity = 0;
        }
        AddPlace(targets.Batches!.Places, plan, row.Row, row.Values, cancellationToken);
    }

    private static SqlCatalogTable TargetTable(SqlPlan plan)
        => plan is SqlUpdatePlan update ? update.Table : ((SqlDeletePlan)plan).Table;

    private void AddPlace(SqlRowPlaces places, SqlPlan plan, SqlRowId row, object?[] values, CancellationToken token)
    {
        var table = TargetTable(plan);
        places.Add(row, token, table.ClusteredIndex is null ? default : RowKey(table, values).Encoded.Span);
    }

    private void StartBatches(SqlDmlTargets targets, SqlPlan plan, SqlStatementContext statement, CancellationToken cancellationToken)
    {
        var owner = statement.ExecutionSession;
        targets.Batches = new SqlDmlBatches(statement.Metrics, _definitions.StatementMemoryBudget, owner?.Database.Engine.TempSpace is null ? null : owner,
            TargetTable(plan).ClusteredIndex is not null);
        foreach (var (rowId, values) in targets)
        {
            AddPlace(targets.Batches.Places, plan, rowId, values, cancellationToken);
        }
    }

    // Batches write rows before the later ones are computed. That shows when SET or RETURNING reads the
    // table, when RETURNING draws from a sequence after every SET did, and when a foreign key can only be
    // judged on all new rows together.
    private bool KeepsEveryRow(SqlPlan plan, SqlStatementContext statement, CancellationToken cancellationToken)
    {
        if (plan.WriteReadsTarget) { return true; }
        if (plan is not SqlUpdatePlan update) { return false; }
        return HasSequenceProjection(update.Returning) || NeedsEveryNewRow(update, statement, cancellationToken)
            || _definitions.Functions.RunsApplicationCode && AssignsDefaultCall(update);
    }

    // A default may call a function that reads the table.
    private static bool AssignsDefaultCall(SqlUpdatePlan plan)
    {
        for (int i = 0; i < plan.Assignments.Count; i++)
        {
            var (ordinal, value) = plan.Assignments[i];
            if (value.Kind == SqlBoundExpressionKind.DefaultItem && plan.Table.Columns[ordinal].DefaultFunctionCalls.Count != 0) { return true; }
        }
        return false;
    }

    // One row of the statement can bring the key that another row refers to: in a table that refers to
    // itself, and with NO ACTION, which only looks at the keys that are left at the end. RESTRICT is
    // never deferred: it looks at the children that are there before the statement.
    private bool NeedsEveryNewRow(SqlUpdatePlan plan, SqlStatementContext statement, CancellationToken cancellationToken)
    {
        var table = plan.Table;
        for (int i = 0; i < table.Constraints.Count; i++)
        {
            var constraint = table.Constraints[i];
            if (References(constraint, table) && AssignsReferenceColumn(table, constraint, plan.Assignments)
                && (constraint.OnUpdate == SqlCatalogReferentialAction.Restrict || !statement.IsDeferred(constraint)))
            {
                return true;
            }
        }
        var incoming = IncomingReferences(table, statement, cancellationToken);
        for (int i = 0; i < incoming.Count; i++)
        {
            var constraint = incoming[i].Constraint;
            if (CheckRemovedKey(constraint, constraint.OnUpdate, statement) && AssignsReferenceColumn(table, constraint, plan.Assignments)) { return true; }
        }
        return false;
    }

    // Whether a row of the table can refer to another row of it.
    private static bool RefersToItself(SqlCatalogTable table)
    {
        for (int i = 0; i < table.Constraints.Count; i++)
        {
            if (References(table.Constraints[i], table)) { return true; }
        }
        return false;
    }

    // All rows are locked and checked before the first one is written. The savepoint then covers every
    // batch, so a failure in one of them takes back the ones before it and nothing else.
    private async Task<DatabaseResult> WriteBatchesAsync(SqlPlan plan, SqlCatalogTable table, SqlDmlTargets targets,
        SqlExpressionEvaluator evaluator, SqlStatementContext statement, CancellationToken cancellationToken)
    {
        var batches = targets.Batches!;
        TransactionSavepoint? savepoint = null;
        try
        {
            batches.Places.Complete(cancellationToken);
            await AcquirePlaceLocksAsync(table, batches.Places, statement, cancellationToken, cascade: plan is SqlDeletePlan).ConfigureAwait(false);

            savepoint = await statement.Coordinator.CreateSavepointAsync(statement.Transaction, cancellationToken).ConfigureAwait(false);
            if (plan is SqlUpdatePlan update) { SelectLateIndexes(update, batches, statement); }
            while (ReadBatch(table, targets, statement, cancellationToken))
            {
                if (plan is SqlUpdatePlan setting) { await UpdateRowsAsync(setting, targets, evaluator, statement, cancellationToken).ConfigureAwait(false); }
                else { await DeleteRowsAsync((SqlDeletePlan)plan, targets, evaluator, statement, cancellationToken).ConfigureAwait(false); }
                await CompleteBatchAsync().ConfigureAwait(false);
            }
            if (batches.NewPlaces is { } added)
            {
                added.Complete(cancellationToken);
                batches.ReadNewPlaces();
                while (ReadBatch(table, targets, statement, cancellationToken))
                {
                    await InsertLateEntriesAsync(table, targets, statement, cancellationToken).ConfigureAwait(false);
                    await CompleteBatchAsync().ConfigureAwait(false);
                }
            }
            var returning = plan is SqlUpdatePlan updated ? updated.Returning : ((SqlDeletePlan)plan).Returning;
            var result = await statement.PrepareResultAsync(returning is null
                ? new SqlQueryResult(DatabaseResultStatus.Success, batches.Written)
                : MaterializeProjected(returning, batches.Returned ?? [], batches.Written), cancellationToken).ConfigureAwait(false);
            // A temporary file that cannot be closed still takes the batches back.
            batches.Dispose();
            await statement.Coordinator.ReleaseSavepointAsync(statement.Transaction, savepoint, CancellationToken.None).ConfigureAwait(false);
            return result;
        }
        catch (Exception exception) when (exception is not SqlCascadeLockRetry && !_storage.IsOffline)
        {
            await UndoBatchesAsync(statement, savepoint).ConfigureAwait(false);
            targets.HasWritten = false;
            throw;
        }

        async ValueTask CompleteBatchAsync()
        {
            ClearPreparedIndexRows();
            _storage.ConfirmPendingCommits();
            if (BetweenDmlBatches is { } between) { await between().ConfigureAwait(false); }
        }
    }

    // A place on the heap says nothing about the order of an index search, so each part is sorted. Two
    // statements that lock more than one part can still wait for each other; the lock manager then fails one.
    private async ValueTask AcquirePlaceLocksAsync(SqlCatalogTable table, SqlRowPlaces places, SqlStatementContext statement,
        CancellationToken cancellationToken, bool cascade)
    {
        await AcquirePreparationLockAsync(statement, LockResource.Object(table.ObjectId), LockMode.IntentExclusive, cascade, cancellationToken).ConfigureAwait(false);

        int size = (int)Math.Clamp(_definitions.StatementMemoryBudget / 512, 1, maximumSortedPlaces);
        if (table.ClusteredIndex is not null)
        {
            await AcquireClusteredPlacesAsync(table, places, statement, size, cascade, cancellationToken).ConfigureAwait(false);
            return;
        }
        var part = new List<SqlRowId>((int)Math.Min(places.Count, size));
        using var reader = places.Read();
        bool more = true;
        while (more)
        {
            more = reader.TryRead(out SqlRowId place, cancellationToken);
            if (more) { part.Add(place); }
            if (more && part.Count < size) { continue; }

            cancellationToken.ThrowIfCancellationRequested();
            part.Sort();
            foreach (var key in part)
            {
                await AcquirePreparationLockAsync(statement, SqlRowVersions.Lock(table, key), LockMode.Exclusive, cascade, cancellationToken).ConfigureAwait(false);
                EnsureLatestVersion(table, key, statement.Transaction.Sequence);
            }
            part.Clear();
        }
    }

    // Keep each part within the limit even if the next key is the maximum length.
    private async ValueTask AcquireClusteredPlacesAsync(SqlCatalogTable table, SqlRowPlaces places, SqlStatementContext statement,
        int size, bool cascade, CancellationToken token)
    {
        long limit = _definitions.StatementMemoryBudget / 8;
        long bytes = 0;
        var part = new List<(SqlRowId Row, byte[] Key)>();
        using var reader = places.Read();
        bool more;
        do
        {
            more = reader.TryReadClustered(out var row, out var key, token);
            if (more)
            {
                bytes += 64 + key.Length;
                part.Add((row, key));
                if (bytes + 64 + BTreeIndex.MaxKeyLength <= limit && part.Count < size) { continue; }
            }
            part.Sort(static (x, y) => x.Row.CompareTo(y.Row));
            foreach (var place in part)
            {
                await AcquirePreparationLockAsync(statement, SqlRowVersions.Lock(table, place.Row),
                    LockMode.Exclusive, cascade, token).ConfigureAwait(false);
                CheckSnapshotVersion(table, place.Row, place.Key, statement);
            }
            part.Clear();
            bytes = 0;
        } while (more);
    }

    // Reads the rows of the next batch by their places. A locked row stays as the search met it.
    private bool ReadBatch(SqlCatalogTable table, SqlDmlTargets targets, SqlStatementContext statement, CancellationToken cancellationToken)
    {
        // Large new values can end a batch before its last row.
        if (targets.Count != 0) { return true; }

        var batches = targets.Batches!;
        batches.Release();
        if (batches.HasReadRows) { return false; }
        long budget = _definitions.StatementMemoryBudget;
        var defaults = _definitions.Get(table, cancellationToken).MissingValues;
        if (batches.Pending is { } pending)
        {
            targets.TryAdd(pending, budget);
            batches.Pending = null;
        }
        byte[] key = [];
        var main = table.ClusteredIndex;
        while (main is null
            ? batches.Reader.TryRead(out var place, cancellationToken)
            : batches.Reader.TryReadClustered(out place, out key, cancellationToken))
        {
            object?[] values;
            if (main is not null)
            {
                if (!MainTree(table, main).TryReadLive(key, place.Number, out var live))
                { throw SqlRowVersions.MissingLiveRow(table, place); }
                KeepChecked(statement, table, place, live);
                values = DecodeClustered(table, _definitions.Get(table).GetIndex(main), place, key, live.Payload.Span,
                    null, cancellationToken);
            }
            else
            {
                var record = SqlRowVersions.Read(_storage, table, place);
                values = DecodeRow(record, place, table, defaults, out _, out _);
            }
            var row = (place, values);
            if (!targets.TryAdd(row, budget))
            {
                batches.Pending = row;
                break;
            }
        }
        batches.Reserve(targets.Bytes);
        return targets.Count != 0;
    }

    // A unique key that the statement moves can be free only after a later batch gave it up. Its new
    // entries wait until the old ones of every row are gone. A predicate may depend on any column.
    private void SelectLateIndexes(SqlUpdatePlan plan, SqlDmlBatches batches, SqlStatementContext statement)
    {
        foreach (var index in GetLiveIndexes(plan.Table, statement))
        {
            if (index.Metadata.IsUnique && (index.Metadata.Predicate is not null || MovesKey(plan, index.KeyOrdinals)))
            {
                (batches.LateIndexes ??= []).Add(index);
                if (!index.Metadata.IsClustered) { continue; }
            }
            (batches.Indexes ??= []).Add(index);
        }
        if (batches.LateIndexes is not null)
        {
            batches.Indexes ??= [];
            bool clustered = plan.Table.ClusteredIndex is not null;
            batches.NewPlaces = new SqlRowPlaces(statement.Metrics, _definitions.StatementMemoryBudget, batches.Owner, clustered);
            if (clustered) { statement.References.CheckedRows.Late = batches.LateIndexes; }
        }
    }

    private static bool MovesKey(SqlUpdatePlan plan, int[] ordinals)
    {
        foreach (int ordinal in ordinals)
        {
            if (plan.Table.Columns[ordinal].Generation is not null) { return true; }
            for (int i = 0; i < plan.Assignments.Count; i++) { if (plan.Assignments[i].Ordinal == ordinal) { return true; } }
        }
        return false;
    }

    private async ValueTask InsertLateEntriesAsync(SqlCatalogTable table, SqlDmlTargets targets, SqlStatementContext statement,
        CancellationToken cancellationToken)
    {
        var indexes = targets.Batches!.LateIndexes!;
        foreach (var (_, values) in targets)
        {
            cancellationToken.ThrowIfCancellationRequested();
            foreach (var index in indexes) { MatchesIndex(table, index.Metadata, values, cancellationToken: cancellationToken); }
        }
        try
        {
            await statement.Coordinator.ApplyStatementAsync(statement.Transaction, async bracket =>
            {
                foreach (var (rowId, values) in targets)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (table.ClusteredIndex is null)
                    { await InsertEntriesAsync(statement, bracket, indexes, table, values, rowId, cancellationToken).ConfigureAwait(false); }
                    else
                    {
                        await AddClusteredAsync(statement, bracket, indexes, table, values, rowId, cancellationToken,
                            null, default, null).ConfigureAwait(false);
                    }
                }
                return true;
            }, durable: false, cancellationToken).ConfigureAwait(false);
        }
        catch (IndexUniqueViolationException exception)
        {
            throw TranslateUniqueViolation(table, exception);
        }
        targets.Clear();
    }

    // What a batch noted about its rows for the partial indexes.
    private void ClearPreparedIndexRows()
    {
        if (!_preparedIndexRows.TryGetValue(this, out var partial)) { return; }
        foreach (var membership in partial.Values) { membership.Rows.Clear(); }
    }
}
