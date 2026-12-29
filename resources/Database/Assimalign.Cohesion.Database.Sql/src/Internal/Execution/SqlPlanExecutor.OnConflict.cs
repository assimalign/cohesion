using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Indexing;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal sealed partial class SqlPlanExecutor
{
    private static readonly string _upsertSnapshotConflict = ErrorMessages.UpsertSnapshotConflict;
    private sealed record SqlUpsertWrite(ulong? OldLocation, object?[]? OldValues, object?[] Values, byte[] Record);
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
                foreach (var abandoned in writes) { ReleaseStagedRow(statement, abandoned.Record); }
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
            var affected = new HashSet<ulong>();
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
                ulong? conflict = null;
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
                    ulong? live = (await arbiter.Index.FindLiveEntryAsync(statement.Transaction, key, cancellationToken).ConfigureAwait(false))?.EntryReference;
                    if (live is { } location) { conflict = location; break; }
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
                    var row = LockResource.Entry(table.ObjectId, reference);
                    // DO NOTHING needs only the arbiter key and the visibility check below
                    // (PostgreSQL nodeModifyTable.c:1207-1211). DO UPDATE locks before WHERE.
                    if (plan.DoUpdate && !locks.TryAcquire(owner, row, LockMode.Exclusive))
                    {
                        mark = await WaitForUpsertRowAsync(row, LockMode.Exclusive, mark, statement, table, cancellationToken).ConfigureAwait(false);
                        goto RetryArbitration;
                    }
                    var (pageId, slotIndex) = SqlRecordLocation.Unpack(reference);
                    if (!_storage.TryReadRecord(pageId, slotIndex, table.ObjectId, out var record)) { throw DamagedRow(); }
                    // DO NOTHING asks no more of the row than its stamps. Bytes that do not name a version
                    // of the table reach the decoder, which reports the damage.
                    object?[] oldValues = [];
                    if (plan.DoUpdate || !SqlRowCodec.TryReadStamps(record.Span, table.ObjectId, out var writer, out _))
                    { oldValues = DecodeRow(record, pageId, slotIndex, table, bound.MissingValues, out writer, out _); }
                    if (statement.Transaction.IsolationLevel != IsolationLevel.ReadCommitted && !statement.Snapshot.IsVisible(writer))
                    { throw SnapshotConflict(row); }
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
                    write = new(reference, oldValues, updated, ReserveStagedRow(statement, SqlRowCodec.Encode(table, updated, statement.Transaction.Sequence), batch, isUpdate: true));
                    StorageCorruptionException DamagedRow() => new(pageId, string.Format(CultureInfo.CurrentCulture,
                        ErrorMessages.UpsertLiveRowDamaged, table.Schema, table.Name, slotIndex, (long)pageId));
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
                else { write = new(null, null, proposal.Values, ReserveStagedRow(statement, SqlRowCodec.Encode(table, proposal.Values, statement.Transaction.Sequence), batch)); }
                writes.Add(write);
                for (int arbiterIndex = 0; arbiterIndex < arbiters.Count; arbiterIndex++)
                {
                    var arbiter = arbiters[arbiterIndex];
                    if (write.OldLocation.HasValue && arbiter.Metadata.Predicate is not null &&
                        (!MatchesIndex(table, arbiter.Metadata, write.Values, cancellationToken: cancellationToken) || PartialNullKey(arbiter.Metadata, arbiter.KeyOrdinals, write.Values))) { continue; }
                    var key = write.OldLocation.HasValue ? BuildIndexKey(table, arbiter.KeyOrdinals, write.Values, arbiter.Metadata.KeyOrders)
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
            var replacements = writes.FindAll(static write => write.OldLocation.HasValue);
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
            long insertion = 0;
            var pendingUpdates = BuildConstraintUpdates(table, includeInserts ? writes : replacements,
                write => (write.OldLocation ?? SqlRecordLocation.Pack(new PageId(-1L - insertion++), 0), write.OldValues ?? [], write.Values), plan.Assignments);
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
            applyStarted = true;
            return await statement.Coordinator.ApplyStatementAsync(statement.Transaction, async bracket =>
            {
                foreach (var write in writes)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (write.OldLocation is { } oldReference)
                    {
                        var (pageId, slotIndex) = SqlRecordLocation.Unpack(oldReference);
                        EnsureLatestVersion(table, pageId, slotIndex, statement.Transaction.Sequence);
                        TombstoneVersion(statement, bracket, table, pageId, slotIndex, write.Record);
                        await TombstoneIndexEntriesAsync(statement, indexes, table, write.OldValues!, oldReference, cancellationToken, write.Values).ConfigureAwait(false);
                    }
                }
                // Release all replaced unique mappings before publishing any replacement.
                // NO ACTION can therefore accept a different final parent in an upsert swap.
                foreach (var write in writes)
                {
                    statement.Metrics.Spill?.Kept?.Forget();
                    cancellationToken.ThrowIfCancellationRequested();
                    var location = _storage.InsertVersion(bracket, table.ObjectId, write.Record, statement.Coordinator.VersionStore);
                    if (write.OldLocation is { } predecessor)
                    { _storage.RowVersionLinks.Add(predecessor, SqlRecordLocation.Pack(location.PageId, location.SlotIndex), statement.Transaction.Sequence); }
                    if (plan.DoUpdate && batch is { HasMore: true }) { batch.AddWrittenRow(location.PageId, location.SlotIndex); }
                    await InsertIndexEntriesAsync(statement, bracket, indexes, table, write.Values,
                        SqlRecordLocation.Pack(location.PageId, location.SlotIndex), cancellationToken).ConfigureAwait(false);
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

        SqlWriteConflictException SnapshotConflict(LockResource row) => new(string.Format(CultureInfo.CurrentCulture,
            _upsertSnapshotConflict, table.Schema, table.Name), plan.DoUpdate ? row : null);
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

    // No heap/index mutation or RETURNING projection precedes the apply below arbitration.
    // Release new proposal locks, wait through the detector, then discard all pending state.
    // Keep the waited row across every restart: releasing it would let two waiters hand it
    // back and forth forever. A fresh mark also preserves rows kept by earlier waits.
    private async ValueTask<LockStatementMark> WaitForUpsertRowAsync(LockResource row, LockMode mode, LockStatementMark mark,
        SqlStatementContext statement, SqlCatalogTable? conflictTable, CancellationToken cancellationToken)
    {
        var locks = statement.Coordinator.LockManager;
        locks.ReleaseSince(mark);
        await locks.AcquireAsync(statement.Transaction.Sequence, row, mode, cancellationToken).ConfigureAwait(false);
        var retained = locks.MarkStatement(statement.Transaction.Sequence);
        cancellationToken.ThrowIfCancellationRequested();
        if (conflictTable is not null && statement.Transaction.IsolationLevel != IsolationLevel.ReadCommitted)
        {
            // A committed rekey/delete must still abort Snapshot even if re-arbitration would
            // find no live index entry. Rollback has undone the deleter before releasing the row.
            var (pageId, slotIndex) = SqlRecordLocation.Unpack(row.EntryId);
            EnsureLatestVersion(conflictTable, pageId, slotIndex, statement.Transaction.Sequence);
        }
        return retained;
    }

    private static LockResource? ContendedUpsertParent(List<SqlParentReference> references, SqlStatementContext statement)
    {
        foreach (var reference in references)
        {
            var row = LockResource.Entry(reference.Parent.ObjectId, reference.EntryId);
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
