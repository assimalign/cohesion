using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Indexing;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal sealed partial class SqlPlanExecutor
{
    private static readonly string _upsertSnapshotConflict = ErrorMessages.UpsertSnapshotConflict;
    private sealed record SqlUpsertWrite(SqlRowId? OldRow, object?[]? OldValues, object?[] Values, byte[] Record);
    private sealed record SqlPartialUpsertPreparation(IEnumerable<(object?[] Values, IndexKey[] Keys)> Rows,
        HashSet<(object?[] Values, SqlCatalogIndex Index)> Failures);

    private static void EnsureUpsertIndexes(SqlCatalogTable table, List<SqlLiveIndex> indexes, SqlOnConflictPlan? plan)
    {
        if (plan is null) { return; }
        // Index-only DDL keeps the table definition object. Check the bound unique directory
        // after acquiring IX so dropped/replaced arbiters cannot become a plain insert.
        int unique = 0;
        foreach (var index in indexes)
        {
            if (index.Metadata.IsUnique) { unique++; }
        }
        if (unique != plan.UniqueIndexes.Count ||
            plan.UniqueIndexes.Exists(expected => !indexes.Exists(current => ReferenceEquals(current.Metadata, expected))))
        {
            throw new SqlDefinitionChangedException(table);
        }
    }

    private async Task<DatabaseResult> ExecuteUpsertRowsAsync(SqlCatalogTable table, List<SqlLiveIndex> indexes,
        IEnumerable<object?[]> proposals, SqlOnConflictPlan plan, IReadOnlyList<SqlProjection>? returning,
        SqlStatementContext statement, bool orderedDefaults, SqlInsertBatch? batch, CancellationToken cancellationToken)
    {
        var locks = statement.Coordinator.LockManager;
        var owner = statement.Transaction.Sequence;
        var statementMark = locks.MarkStatement(owner);
        var mark = statementMark;
        bool applyStarted = false;
        int cascadeRefusals = 0;
        try
        {
            // PostgreSQL RelationGetIndexList (relcache.c:4934) walks creation/OID order.
            // GetLiveIndexes retains the catalog's persisted registration order, including
            // a table-declared PK before subsequently created partial arbiters.
            var arbiters = indexes.FindAll(index => plan.Arbiters.Exists(arbiter => arbiter.Name == index.Metadata.Name));
            var unique = indexes.FindAll(index => index.Metadata.IsUnique && index.Metadata.Predicate is null);
            bool partialArbiters = false;
            for (int index = 0; index < arbiters.Count; index++)
            {
                if (arbiters[index].Metadata.Predicate is not null) { unique.Add(arbiters[index]); partialArbiters = true; }
            }
            List<SqlUpsertWrite>? writes = null;
        RetryArbitration:
            cancellationToken.ThrowIfCancellationRequested();
            if (batch is not null) { batch.ReleaseStaged(); }
            else if (writes is not null)
            {
                foreach (var abandoned in writes) { ReleaseStagedRow(statement, table, abandoned.Record); }
            }
            var hashes = new List<ulong>();
            // Build each proposal's keys once, sharing them between locking, arbitration and
            // pending inserts. Without side-effecting defaults the full batch precedes lookup.
            // Prelocking must not change error order: mark predicate failures beside their
            // row/index, with no key to lock. Raise only when arbitration reaches that index,
            // after this row's CHECKs and any earlier conflicting arbiter (execIndexing.c:615-653).
            SqlPartialUpsertPreparation? partialPreparation = null;
            IEnumerable<(object?[] Values, IndexKey[] Keys)> prepared;
            if (partialArbiters)
            {
                partialPreparation = PreparePartialUpsert(table, unique, proposals, cancellationToken);
                prepared = partialPreparation.Rows;
            }
            else { prepared = PrepareUpsert(table, unique, proposals); }
            if (!orderedDefaults)
            {
                var all = new List<(object?[] Values, IndexKey[] Keys)>(prepared);
                prepared = all;
                foreach (var proposal in all) { AddUpsertKeyHashes(proposal.Keys, hashes); }
                await AcquireUniqueKeyLocksAsync(statement, table.ObjectId, hashes, cancellationToken).ConfigureAwait(false);
            }
            // Ordered defaults stay lazy: acquire each proposal's sorted unique keys after
            // evaluating its defaults and before latest-state arbitration or any row lock.
            // Reversed proposal orders can deadlock; the lock manager reports a retryable victim.
            var arbiterOrdinals = arbiters.MapToArray(arbiter => unique.IndexOf(arbiter));
            var pending = new Dictionary<(string Index, IndexKey Key), SqlUpsertWrite?>();
            var affected = new HashSet<SqlRowId>();
            writes = [];
            var evaluator = ExecutionEvaluator(_subqueryValues, cancellationToken);
            var bound = _definitions.Get(table, cancellationToken);
            int[]? assigned = bound.Domains.Count == 0 ? null : plan.Assignments.MapToArray(static assignment => assignment.Ordinal);
            foreach (var proposal in prepared)
            {
                using var rowScope = SqlSequenceExecution.Current?.BeginRow();
                cancellationToken.ThrowIfCancellationRequested();
                // PostgreSQL nodeModifyTable.c:1108: proposed constraints precede arbitration.
                ValidateRows(table, [proposal.Values], statement, cancellationToken, checksOnly: true);
                if (orderedDefaults)
                {
                    hashes.Clear();
                    AddUpsertKeyHashes(proposal.Keys, hashes);
                    await AcquireUniqueKeyLocksAsync(statement, table.ObjectId, hashes, cancellationToken).ConfigureAwait(false);
                }
                ReadOnlyMemory<byte> clusteringKey = default;
                SqlRowId? conflict = null;
                bool pendingConflict = false;
                for (int arbiterIndex = 0; arbiterIndex < arbiters.Count; arbiterIndex++)
                {
                    var arbiter = arbiters[arbiterIndex];
                    int ordinal = arbiterOrdinals[arbiterIndex];
                    if (partialPreparation is not null && partialPreparation.Failures.Contains((proposal.Values, arbiter.Metadata)))
                    {
                        // Immutable predicates reproduce their error at the ordered boundary.
                        // Retain only a marker during preparation, never an exception per row.
                        _ = MatchesIndex(table, arbiter.Metadata, proposal.Values, cancellationToken: cancellationToken, record: false);
                    }
                    var key = proposal.Keys[ordinal];
                    if (key.Length == 0) { continue; } // This partial arbiter does not cover this proposed key.
                    if (pending.TryGetValue((arbiter.Metadata.Name, key), out var prior))
                    {
                        if (prior is null) { continue; } // An earlier update released this key.
                        pendingConflict = true;
                        break;
                    }
                    if (table.ClusteredIndex is not null && !arbiter.Metadata.IsClustered)
                    {
                        // Only a secondary arbiter carries the clustering key in its payload.
                        var live = await arbiter.Index.FindLiveEntryAsync(statement.Transaction, key, cancellationToken).ConfigureAwait(false);
                        if (live is not { } entry) { continue; }
                        conflict = new SqlRowId(entry.EntryReference);
                        clusteringKey = entry.Payload.Slice(sizeof(ushort), SqlRowVersions.ReadClusteringKey(entry.Payload.Span).Length);
                    }
                    else
                    {
                        var live = await arbiter.Index.FindLiveReferenceAsync(statement.Transaction, key, cancellationToken).ConfigureAwait(false);
                        if (live is not { } number) { continue; }
                        conflict = new SqlRowId(number);
                        if (arbiter.Metadata.IsClustered) { clusteringKey = key.Encoded; }
                    }
                    break;
                }

                SqlUpsertWrite write;
                if (pendingConflict)
                {
                    if (!plan.DoUpdate) { continue; }
                    throw new SqlPlanningException("CS05036", ErrorMessages.UpsertRepeatedRow);
                }
                if (conflict is { } reference)
                {
                    // Without batches the pending keys above find such a row.
                    if (plan.DoUpdate && batch?.HasWrittenRow(reference) == true)
                    { throw new SqlPlanningException("CS05036", ErrorMessages.UpsertRepeatedRow); }
                    var row = SqlRowVersions.Lock(table, reference);
                    // DO NOTHING needs only the arbiter key and the visibility check below
                    // (PostgreSQL nodeModifyTable.c:1207-1211). DO UPDATE locks before WHERE.
                    if (plan.DoUpdate && !locks.TryAcquire(owner, row, LockMode.Exclusive))
                    {
                        mark = await WaitForUpsertRowAsync(row, LockMode.Exclusive, mark, statement, (table, reference), cancellationToken, clusteringKey).ConfigureAwait(false);
                        goto RetryArbitration;
                    }
                    var oldValues = ReadArbiterRow(table, reference, clusteringKey.Span, plan.DoUpdate, bound,
                        statement, cancellationToken, out var writer);
                    if (statement.Transaction.IsolationLevel != IsolationLevel.ReadCommitted && !statement.Snapshot.IsVisible(writer))
                    { throw SnapshotConflict(reference); }
                    if (!plan.DoUpdate) { continue; }
                    if (affected.Contains(reference)) { throw new SqlPlanningException("CS05036", ErrorMessages.UpsertRepeatedRow); }
                    var scope = new object?[oldValues.Length * 2];
                    oldValues.CopyTo(scope, 0);
                    proposal.Values.CopyTo(scope, oldValues.Length);
                    if (!evaluator.Matches(plan.Where, scope)) { continue; }
                    var updated = (object?[])oldValues.Clone();
                    foreach (var (ordinal, expression) in plan.Assignments)
                    {
                        updated[ordinal] = expression.Kind == SqlBoundExpressionKind.DefaultItem
                            ? ResolveColumnDefault(table, ordinal, bound.DefaultValues[ordinal], statement, cancellationToken, upsert: true)
                            : CoerceUpsertColumn(table, ordinal, evaluator.Evaluate(expression, scope, copySharedBinary: true));
                    }
                    if (bound.Generated is not null) { ComputeGenerated(bound, updated, evaluator); }
                    if (assigned is not null) { CheckDomains(bound, updated, evaluator, assigned); }
                    ValidateRows(table, [updated], statement, cancellationToken, checksOnly: true);
                    affected.Add(reference);
                    write = new(reference, oldValues, updated, ReserveVersion(table, updated, statement, batch, isUpdate: true));
                    for (int arbiterIndex = 0; arbiterIndex < arbiters.Count; arbiterIndex++)
                    {
                        var arbiter = arbiters[arbiterIndex];
                        if (arbiter.Metadata.Predicate is null ||
                            MatchesIndex(table, arbiter.Metadata, oldValues, cancellationToken: cancellationToken) && !PartialNullKey(arbiter.Metadata, arbiter.KeyOrdinals, oldValues))
                        { pending[(arbiter.Metadata.Name, BuildIndexKeyUnchecked(table, arbiter.KeyOrdinals, oldValues, arbiter.Metadata.KeyOrders))] = null; }
                    }
                }
                // PostgreSQL nodeModifyTable.c:1121-1232 arbitrates before heap/index insertion.
                // Only proposals that survive arbitration need a physical record and write keys.
                else { write = new(null, null, proposal.Values, ReserveVersion(table, proposal.Values, statement, batch)); }
                writes.Add(write);
                for (int arbiterIndex = 0; arbiterIndex < arbiters.Count; arbiterIndex++)
                {
                    var arbiter = arbiters[arbiterIndex];
                    if (write.OldRow.HasValue && arbiter.Metadata.Predicate is not null &&
                        (!MatchesIndex(table, arbiter.Metadata, write.Values, cancellationToken: cancellationToken) || PartialNullKey(arbiter.Metadata, arbiter.KeyOrdinals, write.Values))) { continue; }
                    var key = write.OldRow.HasValue ? BuildIndexKey(table, arbiter.KeyOrdinals, write.Values, arbiter.Metadata.KeyOrders)
                        : proposal.Keys[arbiterOrdinals[arbiterIndex]];
                    if (key.Length == 0) { continue; }
                    pending[(arbiter.Metadata.Name, key)] = write;
                }
            }

            if (!plan.DoUpdate && writes.Count == 0 && batch?.TracksParents != true)
            {
                // Visibility has been checked under the arbiter keys. With no writes to
                // protect, new arbitration grants need not block UPDATE until transaction end.
                // Each release visits every lock of the transaction, so a statement of several
                // batches does it once, at its end (ExecuteInsertSelectAsync).
                if (batch?.Savepoint is null) { locks.ReleaseSince(mark); }
                return await InsertResultAsync(batch, 0, ReturnedRows(batch, returning, 0), returning, statement,
                    cancellationToken).ConfigureAwait(false);
            }

            foreach (var write in writes)
            {
                if (write.OldValues is not null)
                {
                    CollectUniqueKeyHashes(indexes, table, write.OldValues, hashes, cancellationToken);
                }
                ValidateIndexKeysAndCollectUniqueHashes(indexes, table, write.Values, hashes, cancellationToken);
            }
            // Arbitration takes sorted key locks, then try-acquires rows. A refused row
            // releases new keys before waiting (WaitForUpsertRowAsync). Size checks stay
            // inside this release scope and precede the coordinator gate and page latches.
            await AcquireUniqueKeyLocksAsync(statement, table.ObjectId, hashes, cancellationToken).ConfigureAwait(false);
            var replacements = writes.FindAll(static write => write.OldRow.HasValue);
            if (replacements.Count != 0 && HasUpdateActions(table, plan.Assignments))
            {
                try
                {
                    applyStarted = true;
                    return await ExecuteReferentialUpsertAsync(table, writes, plan, returning, statement, batch,
                        cancellationToken, statementMark).ConfigureAwait(false);
                }
                catch (SqlCascadeLockRetry refused)
                {
                    applyStarted = false;
                    if (++cascadeRefusals < 3)
                    { mark = await WaitForUpsertRowAsync(refused.Resource, refused.Mode, mark, statement, null, cancellationToken).ConfigureAwait(false); }
                    else
                    {
                        // Match #1420's retained phase: closure grants stop backing off,
                        // while real cycles still go through the lock manager's detector.
                        await locks.AcquireAsync(owner, refused.Resource, refused.Mode, cancellationToken).ConfigureAwait(false);
                        mark = locks.MarkStatement(owner);
                    }
                    statement.References.ClearAfterCascadeRetry();
                    goto RetryArbitration;
                }
            }
            // Pending inserts can supply an old NO ACTION key, even when no changing
            // action exists. Ordinary upserts retain their original replacement-only map.
            bool includeInserts = replacements.Count != 0 && writes.Count != replacements.Count && HasUpdateActions(table, plan.Assignments, changingOnly: false);
            int insertion = 0;
            var pendingUpdates = BuildConstraintUpdates(table, includeInserts ? writes : replacements,
                write => (write.OldRow ?? SqlRowId.Planned(insertion++), write.OldValues ?? [], write.Values), plan.Assignments);
            foreach (var write in writes)
            {
                if (write.OldValues is not null)
                {
                    ValidateParentUpdate(table, write.OldValues, write.Values, statement, cancellationToken, updates: pendingUpdates);
                }
            }
            var references = new List<SqlParentReference>();
            // An RC arbiter wait can reach a new row and its parent committed together after the
            // original statement snapshot. Refresh committed visibility, never the all-writers
            // ConstraintCurrentSnapshot used by lock-protected referential walks and DDL.
            ValidateRows(table, writes.ConvertAll(static write => write.Values), statement, cancellationToken, references: references,
                updates: pendingUpdates, skipChecks: true, batch: batch,
                foreignKeySnapshot: statement.Transaction.IsolationLevel == IsolationLevel.ReadCommitted ? statement.Transaction.Snapshot : null);
            if (ContendedUpsertParent(references, statement) is { } parent)
            {
                mark = await WaitForUpsertRowAsync(parent, LockMode.Shared, mark, statement, null, cancellationToken).ConfigureAwait(false);
                goto RetryArbitration;
            }
            await AcquireParentRowLocksAsync(references, statement, cancellationToken).ConfigureAwait(false);
            var released = new List<SqlParentReference>();
            CollectReleasedReferences(table, replacements.ConvertAll(static write => write.OldValues!), released, statement, cancellationToken,
                changed: (reference, index) => reference.ChildKey.Ordinals.Exists(ordinal =>
                {
                    return !ValuesEqual(replacements[index].Values[ordinal], replacements[index].OldValues![ordinal]);
                }));
            if (ContendedUpsertParent(released, statement) is { } releasedParent)
            {
                mark = await WaitForUpsertRowAsync(releasedParent, LockMode.Shared, mark, statement, null, cancellationToken).ConfigureAwait(false);
                goto RetryArbitration;
            }
            await AcquireParentRowLocksAsync(released, statement, cancellationToken, validate: false).ConfigureAwait(false);

            var returned = ReturnedRows(batch, returning, writes.Count);
            if (HasSequenceProjection(returning))
            {
                foreach (var write in writes)
                {
                    AddReturned(batch, returned!, batch is null ? ProjectReturning(write.Values, returning!, evaluator, cancellationToken)
                            : ProjectRow(write.Values, returning!, evaluator, cancellationToken));
                }
            }
            ReservePlanned(table, writes.Count - replacements.Count, cancellationToken, writes);
            applyStarted = true;
            return await statement.Coordinator.ApplyStatementAsync(statement.Transaction, async bracket =>
            {
                foreach (var write in writes)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (write.OldRow is { } oldReference)
                    {
                        EnsureWriteVersion(table, oldReference, write.OldValues!, statement);
                        await RemoveVersionAsync(statement, bracket, table, oldReference, write.OldValues!, cancellationToken,
                            (write.Record, write.Values), indexes).ConfigureAwait(false);
                    }
                }
                // Release all replaced unique mappings before publishing any replacement.
                // NO ACTION can therefore accept a different final parent in an upsert swap.
                foreach (var write in writes)
                {
                    await AddVersionAsync(statement, bracket, table, write.Record, write.Values, cancellationToken,
                        write.OldRow is { } old ? (old, write.OldValues!) : null, indexes,
                        writtenRows: plan.DoUpdate && batch is { HasMore: true } ? batch : null).ConfigureAwait(false);
                    if (returned is not null && !HasSequenceProjection(returning))
                    {
                        AddReturned(batch, returned, batch is null ? ProjectReturning(write.Values, returning!, evaluator, cancellationToken)
                            : ProjectRow(write.Values, returning!, evaluator, cancellationToken));
                    }
                }
                AfterInsertApplied?.Invoke();
                return await InsertResultAsync(batch, writes.Count, returned, returning, statement, cancellationToken).ConfigureAwait(false);
            }, durable: false, cancellationToken).ConfigureAwait(false);

        }
        catch (SqlDefinitionChangedException) { throw; }
        catch when (!applyStarted)
        {
            // A final preparation failure releases its new grants, including rows kept
            // by completed waits. Earlier transaction work and any started apply stay locked.
            locks.ReleaseSince(statementMark);
            throw;
        }

        SqlWriteConflictException SnapshotConflict(SqlRowId row) => new(string.Format(CultureInfo.CurrentCulture,
            _upsertSnapshotConflict, table.Schema, table.Name), plan.DoUpdate ? (table, row) : null);
    }

    private IEnumerable<(object?[] Values, IndexKey[] Keys)> PrepareUpsert(SqlCatalogTable table, List<SqlLiveIndex> indexes,
        IEnumerable<object?[]> proposals)
    {
        foreach (var values in proposals)
        {
            var keys = new IndexKey[indexes.Count];
            for (int i = 0; i < keys.Length; i++)
            {
                keys[i] = BuildIndexKeyUnchecked(table, indexes[i].KeyOrdinals, values, indexes[i].Metadata.KeyOrders);
            }
            yield return (values, keys);
        }
    }

    private SqlPartialUpsertPreparation PreparePartialUpsert(SqlCatalogTable table, List<SqlLiveIndex> indexes,
        IEnumerable<object?[]> proposals, CancellationToken cancellationToken)
    {
        var failures = new HashSet<(object?[], SqlCatalogIndex)>();
        return new(Rows(), failures);

        IEnumerable<(object?[] Values, IndexKey[] Keys)> Rows()
        {
            foreach (var values in proposals) { yield return Prepare(values); }
        }

        (object?[] Values, IndexKey[] Keys) Prepare(object?[] values)
        {
            var keys = new IndexKey[indexes.Count];
            for (int ordinal = 0; ordinal < indexes.Count; ordinal++)
            {
                var index = indexes[ordinal];
                if (index.Metadata.Predicate is not null)
                {
                    bool matches;
                    try { matches = MatchesIndex(table, index.Metadata, values, cancellationToken: cancellationToken, record: false); }
                    catch (DatabaseException failure) when (failure is not SqlDefinitionChangedException)
                    {
                        failures.Add((values, index.Metadata));
                        continue;
                    }
                    if (!matches || PartialNullKey(index.Metadata, index.KeyOrdinals, values)) { continue; }
                }
                keys[ordinal] = BuildIndexKeyUnchecked(table, index.KeyOrdinals, values, index.Metadata.KeyOrders);
            }
            return (values, keys);
        }
    }

    // DO NOTHING asks no more of the row than its writer. Bytes that do not name a version
    // of the table reach the decoder, which reports the damage.
    private object?[] ReadArbiterRow(SqlCatalogTable table, SqlRowId row, ReadOnlySpan<byte> key, bool update,
        SqlBoundTable bound, SqlStatementContext statement, CancellationToken token, out TransactionSequence writer)
    {
        if (table.ClusteredIndex is { } main)
        {
            var tree = MainTree(table, main);
            if (!update)
            {
                if (!tree.TryFindLive(key, row.Number, out var version))
                { throw SqlRowVersions.MissingLiveRow(table, row); }
                writer = version.Writer;
                return [];
            }
            if (!tree.TryReadLive(key, row.Number, out var entry))
            { throw SqlRowVersions.MissingLiveRow(table, row); }
            writer = entry.Version.Writer;
            KeepChecked(statement, table, row, entry);
            return DecodeClustered(table, bound.GetIndex(main), row, key, entry.Payload.Span, null, token);
        }
        if (!SqlRowVersions.TryRead(_storage, table, row, out var record)) { throw SqlRowVersions.MissingLiveRow(table, row); }
        if (!update && SqlRowCodec.TryReadStamps(record.Span, table.ObjectId, out writer, out _)) { return []; }
        return DecodeRow(record, row, table, bound.MissingValues, out writer, out _);
    }

    // No heap/index mutation or RETURNING projection precedes the apply below arbitration.
    // Release new proposal locks, wait through the detector, then discard all pending state.
    // Keep the waited row across every restart: releasing it would let two waiters hand it
    // back and forth forever. A fresh mark also preserves rows kept by earlier waits.
    private async ValueTask<LockStatementMark> WaitForUpsertRowAsync(LockResource row, LockMode mode, LockStatementMark mark,
        SqlStatementContext statement, (SqlCatalogTable Table, SqlRowId Row)? conflict, CancellationToken cancellationToken,
        ReadOnlyMemory<byte> clusteringKey = default)
    {
        var locks = statement.Coordinator.LockManager;
        statement.References.ForgetCheckedRows();
        locks.ReleaseSince(mark);
        await locks.AcquireAsync(statement.Transaction.Sequence, row, mode, cancellationToken).ConfigureAwait(false);
        var retained = locks.MarkStatement(statement.Transaction.Sequence);
        cancellationToken.ThrowIfCancellationRequested();
        if (conflict is { } target && statement.Transaction.IsolationLevel != IsolationLevel.ReadCommitted)
        {
            // A committed rekey/delete must still abort Snapshot even if re-arbitration would
            // find no live index entry. Rollback has undone the deleter before releasing the row.
            if (target.Table.ClusteredIndex is null) { EnsureLatestVersion(target.Table, target.Row, statement.Transaction.Sequence); }
            else { CheckSnapshotVersion(target.Table, target.Row, clusteringKey.Span, statement); }
        }
        return retained;
    }

    private static LockResource? ContendedUpsertParent(List<SqlParentReference> references, SqlStatementContext statement)
    {
        foreach (var reference in references)
        {
            var row = SqlRowVersions.Lock(reference.Parent, reference.Row);
            if (!statement.Coordinator.LockManager.TryAcquire(statement.Transaction.Sequence, row, LockMode.Shared))
            {
                return row;
            }
        }
        return null;
    }

    private static void AddUpsertKeyHashes(IndexKey[] keys, List<ulong> hashes)
    {
        foreach (var key in keys)
        {
            // A partial arbiter that the row does not enter has an empty key and no lock.
            if (key.Length != 0) { hashes.Add(key.Hash()); }
        }
    }

    private static object? CoerceUpsertColumn(SqlCatalogTable table, int ordinal, object? value)
    {
        var column = table.Columns[ordinal];
        if (value is null && table.HasGeneratedColumns) { return null; }
        if (value is null && !column.IsNullable)
        { throw new SqlConstraintViolationException(column.Name, $"{table.Schema}.{table.Name}", "NOT NULL"); }
        return CoerceForColumn(value, column);
    }
}
