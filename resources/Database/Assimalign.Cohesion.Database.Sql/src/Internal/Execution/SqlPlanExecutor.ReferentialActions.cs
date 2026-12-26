using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Transactions;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal sealed partial class SqlPlanExecutor
{
    // UPDATE and ON CONFLICT share one final-state view, including incoming references
    // whose old parent key may be provided by a different replacement in a key swap.
    private static SqlConstraintUpdates BuildConstraintUpdates<TReplacement>(SqlCatalogTable table,
        List<TReplacement> replacements,
        Func<TReplacement, (ulong Location, object?[] OldValues, object?[] NewValues)> read,
        IReadOnlyList<(int Ordinal, SqlBoundExpression Value)> assignments)
    {
        var rows = new Dictionary<(ulong ObjectId, ulong Location), SqlConstraintUpdate>(replacements.Count);
        var assigned = AssignedOrdinals(assignments);
        foreach (var replacement in replacements)
        {
            var row = read(replacement);
            rows.Add((table.ObjectId, row.Location), new SqlConstraintUpdate(table,
                SqlRecordLocation.Unpack(row.Location), row.OldValues, row.NewValues, assigned));
        }
        return new SqlConstraintUpdates(rows);
    }

    private static HashSet<int> AssignedOrdinals(IReadOnlyList<(int Ordinal, SqlBoundExpression Value)> assignments)
    {
        var assigned = new HashSet<int>(assignments.Count);
        for (int i = 0; i < assignments.Count; i++) { assigned.Add(assignments[i].Ordinal); }
        return assigned;
    }

    // The replacements of each table in the order of their first row.
    private static List<(SqlCatalogTable Table, List<SqlConstraintUpdate> Rows)> GroupByTable(
        Dictionary<(ulong ObjectId, ulong Location), SqlConstraintUpdate> updates)
    {
        var groups = new List<(SqlCatalogTable Table, List<SqlConstraintUpdate> Rows)>();
        foreach (var update in updates.Values)
        {
            List<SqlConstraintUpdate>? rows = null;
            for (int i = 0; i < groups.Count && rows is null; i++)
            {
                if (ReferenceEquals(groups[i].Table, update.Table)) { rows = groups[i].Rows; }
            }
            if (rows is null) { groups.Add((update.Table, rows = [])); }
            rows.Add(update);
        }
        return groups;
    }

    private static bool HasPendingParent(SqlBoundConstraintKey key, object?[] values, SqlConstraintUpdates updates,
        Dictionary<(ulong ObjectId, ulong Location), SqlConstraintDelete>? deletions, SqlStatementMetrics metrics,
        CancellationToken cancellationToken)
    {
        // A unique old key can only be supplied by another pending replacement/insert.
        // Keep the cached projected lookup; a physical parent probe would add work to
        // every ordinary referenced-key UPDATE (#1198). Deleted proposals cannot substitute.
        var matches = updates.Find(key, values, metrics, cancellationToken);
        if (deletions is null || deletions.Count == 0) { return HasRow(matches); }
        foreach (var row in matches)
        { if (!deletions.ContainsKey((key.Table.ObjectId, SqlRecordLocation.Pack(row.Location.PageId, row.Location.SlotIndex)))) { return true; } }
        return false;
    }

    // Constraint validation sees the statement's final row set. Lookups still use the
    // existing indexes and snapshot; pending replacements contribute their final keys.
    private IEnumerable<((PageId PageId, int SlotIndex) Location, object?[] Values)> FinalConstraintRows(
        SqlBoundConstraintKey projection, object?[] keys, SqlStatementContext statement,
        CancellationToken cancellationToken,
        Dictionary<(ulong ObjectId, ulong Location), SqlConstraintDelete>? deletions,
        SqlConstraintUpdates? updates, TransactionSnapshot? snapshot = null, TransactionSnapshot? held = null)
    {
        var table = projection.Table;
        foreach (var row in FindConstraintRows(projection, keys, statement, cancellationToken, snapshot, held))
        {
            var key = (table.ObjectId, SqlRecordLocation.Pack(row.Location.PageId, row.Location.SlotIndex));
            if (deletions?.ContainsKey(key) != true && updates?.ContainsKey(key) != true) { yield return row; }
        }
        if (updates is null) { yield break; }
        foreach (var row in updates.Find(projection, keys, statement.Metrics, cancellationToken))
        {
            var key = (table.ObjectId, SqlRecordLocation.Pack(row.Location.PageId, row.Location.SlotIndex));
            if (deletions?.ContainsKey(key) != true) { yield return row; }
        }
    }

    // Built after SET assignments are collected. Stable table/key projections are indexed
    // once, using constraint equality; MERGE and DELETE closures maintain mutable projections.
    [global::System.Diagnostics.DebuggerDisplay("SqlConstraintUpdates")]
    [global::System.Diagnostics.DebuggerTypeProxy(typeof(global::Assimalign.Cohesion.Database.Sql.Internal.SqlPlanExecutor.SqlConstraintUpdates.DebugView))]
    private class SqlConstraintUpdates
    {
        private readonly Dictionary<(ulong ObjectId, ulong Location), SqlConstraintUpdate> _rows;
        private readonly Dictionary<ulong, List<SqlConstraintUpdate>>? _tables;
        private readonly Dictionary<SqlBoundConstraintKey, Dictionary<object?[], List<((PageId PageId, int SlotIndex) Location, object?[] Values)>>> _indexes = [];

        internal SqlConstraintUpdates(Dictionary<(ulong ObjectId, ulong Location), SqlConstraintUpdate> rows, bool indexRows = true)
        {
            _rows = rows;
            if (!indexRows) { return; }
            _tables = [];
            foreach (var row in rows.Values)
            {
                if (!_tables.TryGetValue(row.Table.ObjectId, out var table)) { _tables.Add(row.Table.ObjectId, table = []); }
                table.Add(row);
            }
        }

        internal bool TryGet((ulong ObjectId, ulong Location) key, out SqlConstraintUpdate row) => _rows.TryGetValue(key, out row!);
        internal IEnumerable<SqlConstraintUpdate> Values => _rows.Values;
        internal bool ContainsKey((ulong ObjectId, ulong Location) key) => _rows.ContainsKey(key);
        internal bool Holds(SqlCatalogTable table) => this is SqlMergeConstraintUpdates merge ? merge.HoldsMutable(table) : _tables!.ContainsKey(table.ObjectId);

        internal IEnumerable<((PageId PageId, int SlotIndex) Location, object?[] Values)> Find(
            SqlBoundConstraintKey projection, object?[] keys, SqlStatementMetrics metrics, CancellationToken cancellationToken)
        {
            if (this is SqlMergeConstraintUpdates merge) { return merge.FindMutable(projection, keys, metrics, cancellationToken); }
            if (!_tables!.TryGetValue(projection.Table.ObjectId, out var rows)) { return []; }
            if (!_indexes.TryGetValue(projection, out var index))
            {
                index = new(new GroupKeyComparer(projection.Collations, metrics));
                foreach (var row in rows)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    object?[] key = projection.Read(row.NewValues);
                    if (!index.TryGetValue(key, out var matches)) { index.Add(key, matches = []); }
                    matches.Add((row.Location, row.NewValues));
                }
                _indexes.Add(projection, index);
            }
            return index.TryGetValue(keys, out var found) ? found : [];
        }

        private sealed class DebugView
        {
            public DebugView(global::Assimalign.Cohesion.Database.Sql.Internal.SqlPlanExecutor.SqlConstraintUpdates value)
            {
                _ = value;
            }
        }
    }

    // Keep MERGE-only memory state out of ordinary constraint objects and their exact
    // Release allocation budgets. The base constructor retains its original allocation.
    private sealed class SqlMergeConstraintUpdates : SqlConstraintUpdates, IDisposable
    {
        private readonly Dictionary<ulong, List<SqlConstraintUpdate>> _tables;
        private readonly Dictionary<SqlBoundConstraintKey, (Dictionary<object?[], Dictionary<ulong, SqlConstraintUpdate>> Keys,
            Dictionary<ulong, object?[]> Rows)> _indexes = [];
        private long _directoryBytes;

        internal SqlMergeConstraintUpdates(Dictionary<(ulong ObjectId, ulong Location), SqlConstraintUpdate> rows, SqlDmlMemory memory)
            : base(rows, indexRows: false)
        {
            Memory = memory;
            _directoryBytes = 256L + 32L * rows.Count;
            Memory.Reserve(_directoryBytes);
            _tables = [];
            foreach (var row in rows.Values)
            {
                if (!_tables.TryGetValue(row.Table.ObjectId, out var table))
                {
                    Memory.Reserve(128);
                    _directoryBytes += 128;
                    _tables.Add(row.Table.ObjectId, table = []);
                }
                table.Add(row);
            }
        }

        internal SqlDmlMemory Memory { get; }

        internal bool HoldsMutable(SqlCatalogTable table) => _tables.ContainsKey(table.ObjectId);

        internal IEnumerable<((PageId PageId, int SlotIndex) Location, object?[] Values)> FindMutable(
            SqlBoundConstraintKey projection, object?[] keys, SqlStatementMetrics metrics, CancellationToken cancellationToken)
        {
            if (!_tables.TryGetValue(projection.Table.ObjectId, out var rows)) { return []; }
            if (!_indexes.TryGetValue(projection, out var index))
            {
                Memory.Reserve(256); // projection owner and its two growing directories
                index = (new(new GroupKeyComparer(projection.Collations, metrics)), []);
                _indexes.Add(projection, index);
                foreach (var row in rows)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    Add(row, projection.Read(row.NewValues), index);
                }
            }
            return index.Keys.TryGetValue(keys, out var matches) ? ProposedRows(matches) : [];
        }

        private static IEnumerable<((PageId PageId, int SlotIndex) Location, object?[] Values)> ProposedRows(
            Dictionary<ulong, SqlConstraintUpdate> matches)
        {
            foreach (var row in matches.Values) { yield return (row.Location, row.NewValues); }
        }

        internal void Refresh(SqlConstraintUpdate row, bool added)
        {
            ulong location = SqlRecordLocation.Pack(row.Location.PageId, row.Location.SlotIndex);
            if (!_tables.TryGetValue(row.Table.ObjectId, out var rows))
            {
                Memory.Reserve(128);
                _directoryBytes += 128;
                _tables.Add(row.Table.ObjectId, rows = []);
            }
            // Existing rows have already been indexed. An added row enters the table
            // directory exactly once; no full table/index rebuild is needed.
            if (added)
            {
                Memory.Reserve(32);
                _directoryBytes += 32;
                rows.Add(row);
            }
            foreach (var (projection, index) in _indexes)
            {
                if (projection.Table.ObjectId != row.Table.ObjectId) { continue; }
                object?[] key = projection.Read(row.NewValues);
                if (index.Rows.TryGetValue(location, out var previous))
                {
                    if (index.Keys.Comparer.Equals(previous, key)) { continue; }
                    var bucket = index.Keys[previous];
                    bucket.Remove(location);
                    index.Rows.Remove(location);
                    Memory.Release(192);
                    if (bucket.Count == 0)
                    {
                        index.Keys.Remove(previous);
                        Memory.ReleaseProjection(previous);
                        Memory.Release(128);
                    }
                }
                Add(row, key, index);
            }
        }

        private void Add(SqlConstraintUpdate row, object?[] key,
            (Dictionary<object?[], Dictionary<ulong, SqlConstraintUpdate>> Keys, Dictionary<ulong, object?[]> Rows) index)
        {
            ulong location = SqlRecordLocation.Pack(row.Location.PageId, row.Location.SlotIndex);
            if (!index.Keys.TryGetValue(key, out var bucket))
            {
                Memory.Retain(key);
                Memory.Reserve(128); // canonical projected key and bucket directory
                index.Keys.Add(key, bucket = []);
            }
            else { key = index.Rows[FirstLocation(bucket)]; }
            Memory.Reserve(192); // bucket entry, reverse location entry and growth
            bucket.Add(location, row);
            index.Rows.Add(location, key);
        }

        private static ulong FirstLocation(Dictionary<ulong, SqlConstraintUpdate> bucket)
        {
            using var locations = bucket.Keys.GetEnumerator();
            locations.MoveNext();
            return locations.Current;
        }

        public void Dispose()
        {
            foreach (var index in _indexes.Values)
            {
                foreach (var key in index.Keys.Keys) { Memory.ReleaseProjection(key); }
                Memory.Release(256L + 128L * index.Keys.Count + 192L * index.Rows.Count);
            }
            _indexes.Clear();
            _tables.Clear();
            Memory.Release(_directoryBytes);
            _directoryBytes = 0;
        }
    }

    private async Task<SqlConstraintUpdates> CollectReferentialUpdatesAsync(
        Dictionary<(ulong ObjectId, ulong Location), SqlConstraintDelete> deletions,
        HashSet<ulong> scannedTables, SqlStatementContext statement, CancellationToken cancellationToken,
        Dictionary<(ulong ObjectId, ulong Location), SqlConstraintUpdate>? finalRows = null, bool validateUpdates = false,
        IReadOnlyList<SqlConstraintUpdate>? removedUpdates = null)
    {
        var updates = finalRows ?? new Dictionary<(ulong ObjectId, ulong Location), SqlConstraintUpdate>();
        var final = (finalRows is not null && !validateUpdates) || (finalRows is null && statement.Metrics.HasReferentialAttempt)
            ? new SqlMergeConstraintUpdates(updates, statement.Metrics.DmlMemory(_definitions.StatementMemoryBudget)!) : null;
        SqlUpdateActionState? actionState = null;
        try
        {
            // Freeze direct inputs before the first DELETE SET write. Every SET
            // origin participates, including competition with direct MERGE updates.
            // SET-only closures keep their one-pass path and mutable final projection.
            foreach (var deletion in deletions.Values)
            {
                cancellationToken.ThrowIfCancellationRequested();
                foreach (var reference in IncomingReferences(deletion.Table, statement, cancellationToken))
                {
                    if (reference.Constraint.OnDelete is not (SqlCatalogReferentialAction.SetNull or SqlCatalogReferentialAction.SetDefault)) { continue; }
                    actionState = CreateUpdateActionState(updates, statement, cancellationToken);
                    break;
                }
                if (actionState is not null) { break; }
            }
            HashSet<(ulong, ulong, SqlCatalogConstraint, ulong)>? appliedSets = null;
            bool expanded;
            do
            {
                long generationBefore = actionState?.Generation ?? 0;
                foreach (var deletion in deletions.Values)
                {
                    foreach (var reference in IncomingReferences(deletion.Table, statement, cancellationToken))
                    {
                        var (child, constraint) = reference;
                        cancellationToken.ThrowIfCancellationRequested();
                        if (constraint.OnDelete is not (SqlCatalogReferentialAction.SetNull or SqlCatalogReferentialAction.SetDefault)) { continue; }
                        var keys = reference.ParentKey.Read(deletion.EffectiveValues ?? deletion.Values);
                        if (keys.HasNull()) { continue; }
                        var actionView = final;
                        var matches = CollectConstraintMatches(actionView is null
                            ? FindConstraintRows(reference.ChildKey, keys, statement, cancellationToken, IncomingSnapshot(reference, statement), HeldSnapshot(reference, statement))
                            : FinalConstraintRows(reference.ChildKey, keys, statement, cancellationToken, deletions, actionView, IncomingSnapshot(reference, statement), HeldSnapshot(reference, statement)), statement);
                        var bound = _definitions.Get(child, cancellationToken);
                        foreach (var match in matches)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            var key = (child.ObjectId, SqlRecordLocation.Pack(match.Location.PageId, match.Location.SlotIndex));
                            if (deletions.ContainsKey(key)) { continue; }
                            appliedSets ??= [];
                            if (!appliedSets.Add((deletion.Table.ObjectId, SqlRecordLocation.Pack(deletion.Location.PageId, deletion.Location.SlotIndex), constraint, key.Item2))) { continue; }
                            bool added = false;
                            if (!updates.TryGetValue(key, out var update))
                            {
                                added = true;
                                await AcquireRowWriteLocksAsync(statement, child.ObjectId, [match.Location], cancellationToken, cascade: true).ConfigureAwait(false);
                                EnsureSnapshotSeesCascadeRow(child, match.Location, statement,
                                    constraint.OnDelete == SqlCatalogReferentialAction.SetNull ? "SET NULL" : "SET DEFAULT");
                                if (scannedTables.Add(child.ObjectId))
                                {
                                    EnsureCurrentDefinition(child);
                                    await AcquireReferenceIntentLocksAsync(child, statement, cancellationToken, cascade: true).ConfigureAwait(false);
                                }
                                update = new SqlConstraintUpdate(child, match.Location, match.Values, (object?[])match.Values.Clone(), []);
                                if (statement.Metrics.DmlMemory(_definitions.StatementMemoryBudget) is { } memory)
                                {
                                    memory.Retain(match.Values);
                                    memory.Retain(update.NewValues);
                                    memory.Reserve(384L + 32L * child.Columns.Count);
                                }
                                updates.Add(key, update);
                            }
                            using var sequenceRow = SqlSequenceExecution.Current?.BeginRow(update.SequenceValues);
                            bool changed = added;
                            foreach (int ordinal in reference.ChildKey.Ordinals)
                            {
                                string name = child.Columns[ordinal].Name;
                                object? value = constraint.OnDelete == SqlCatalogReferentialAction.SetNull ? null
                                    : ResolveColumnDefault(child, ordinal, bound.DefaultValues[ordinal], statement, cancellationToken);
                                if (value is null && !child.HasGeneratedColumns && !child.Columns[ordinal].IsNullable) { throw Violation(child, constraint, keys); }
                                value = CoerceInput(value, child, ordinal);
                                if (actionState is not null)
                                {
                                    RecordActionProposal(actionState, key, ordinal,
                                        (deletion.Table.ObjectId, SqlRecordLocation.Pack(deletion.Location.PageId, deletion.Location.SlotIndex), constraint),
                                        child, update.NewValues[ordinal], value, statement.Metrics.DmlMemory(_definitions.StatementMemoryBudget));
                                }
                                changed |= !Equals(SqlLargeValue.Read(update.NewValues[ordinal]), value);
                                update.NewValues[ordinal] = value;
                                update.Assigned.Add(ordinal);
                            }
                            if (bound.Generated is not null)
                            {
                                ComputeGenerated(bound, update.NewValues, ExecutionEvaluator(null, cancellationToken, transactionTimestamp: statement.TransactionStart));
                            }
                            update.SequenceValues = SqlSequenceExecution.Current?.CaptureRow();
                            statement.Metrics.DmlMemory(_definitions.StatementMemoryBudget)?.Retain(update.NewValues);
                            if (changed) { final?.Refresh(update, added); }
                        }
                    }
                }
                actionState = await ExpandUpdateActionsAsync(updates, deletions, scannedTables, statement, cancellationToken,
                    final, actionState, removedUpdates).ConfigureAwait(false);
                expanded = actionState is not null && actionState.Generation != generationBefore;
                if (actionState is not null && deletions.Count != 0)
                {
                    // Key actions can move children onto an already deleted proposed key.
                    // Re-open those DELETE edges until the combined closure is complete.
                    var current = final ?? new SqlConstraintUpdates(updates);
                    var releasedDeletes = new List<SqlParentReference>();
                    int before = deletions.Count;
                    foreach (var deletion in new List<SqlConstraintDelete>(deletions.Values))
                    {
                        foreach (var reference in IncomingReferences(deletion.Table, statement, cancellationToken))
                        {
                            if (CascadeKeys(deletion.EffectiveValues ?? deletion.Values, reference) is not { } keys) { continue; }
                            var matches = CollectConstraintMatches(FinalConstraintRows(reference.ChildKey, keys, statement, cancellationToken,
                                deletions, current, IncomingSnapshot(reference, statement)), statement);
                            foreach (var match in matches)
                            { await CollectCascadeDeletesAsync(reference.Child, match.Location, match.Values, deletions, scannedTables,
                                releasedDeletes, statement, cancellationToken, current).ConfigureAwait(false); }
                        }
                    }
                    await AcquireParentRowLocksAsync(releasedDeletes, statement, cancellationToken, validate: false, cascade: true).ConfigureAwait(false);
                    expanded |= deletions.Count != before;
                }
            } while (expanded);
            if (actionState is not null)
            {
                // Composite parent keys can revise an origin over several hops. Only
                // completed proposals decide whether independent origins disagree.
                ValidateActionProposals(actionState, updates, cancellationToken);
                var current = final ?? new SqlConstraintUpdates(updates);
                foreach (var deletion in deletions.Keys)
                {
                    if (updates.TryGetValue(deletion, out var removed))
                    {
                        if (removed.Location.PageId.Value >= 0)
                        { ValidateParentUpdate(removed.Table, removed.OldValues, removed.NewValues, statement, cancellationToken, deletions, current); }
                        updates.Remove(deletion);
                    }
                }
            }
        }
        catch
        {
            // A preparation retry abandons this projected view but retains the outer
            // statement grant. Release its keys before rebuilding on the next attempt.
            final?.Dispose();
            throw;
        }

        finally
        {
            // These immutable input projections are closure-only. Their retained keys
            // release on success, retry, cancellation and every preparation exception.
            (actionState?.Inputs as IDisposable)?.Dispose();
        }

        SqlConstraintUpdates indexed = final ?? new SqlConstraintUpdates(updates);
        // MERGE validates and locks only after direct and referential actions compose.
        if (finalRows is not null && !validateUpdates) { return indexed; }
        var references = new List<SqlParentReference>();
        var released = new List<SqlParentReference>();
        var tables = GroupByTable(updates);
        foreach (var (table, rows) in tables)
        {
            var bound = _definitions.Get(table, cancellationToken);
            var proposals = new List<object?[]>(rows.Count);
            var stored = new List<object?[]>(rows.Count);
            foreach (var update in rows)
            {
                cancellationToken.ThrowIfCancellationRequested();
                CheckDomains(bound, update.NewValues, ExecutionEvaluator(null, cancellationToken, transactionTimestamp: statement.TransactionStart),
                    update.Location.PageId.Value < 0 ? null : [.. update.Assigned]);
                proposals.Add(update.NewValues);
                if (update.Location.PageId.Value >= 0)
                {
                    ValidateParentUpdate(table, update.OldValues, update.NewValues, statement, cancellationToken, deletions, indexed);
                    stored.Add(update.OldValues);
                }
                update.NewVersion = SqlRowCodec.Encode(table, update.NewValues, statement.Transaction.Sequence);
                statement.Metrics.DmlMemory(_definitions.StatementMemoryBudget)?.Retain(update.NewVersion);
            }
            // PostgreSQL ri_triggers.c:2800-2822 uses a fresh regular (committed)
            // snapshot in ReadCommitted, not the all-writers child-discovery image.
            ValidateRows(table, proposals, statement, cancellationToken,
                references: references, deletions: deletions, updates: indexed,
                foreignKeySnapshot: statement.Transaction.IsolationLevel == IsolationLevel.ReadCommitted ? statement.Transaction.Snapshot : null);
            CollectReleasedReferences(table, stored, released, statement, cancellationToken);
        }
        await AcquireParentRowLocksAsync(references, statement, cancellationToken, cascade: true).ConfigureAwait(false);
        await AcquireParentRowLocksAsync(released, statement, cancellationToken, validate: false, cascade: true).ConfigureAwait(false);
        // All row and reference locks precede unique-key locks and the physical bracket.
        tables.Sort(static (left, right) => left.Table.ObjectId.CompareTo(right.Table.ObjectId));
        foreach (var (table, rows) in tables)
        {
            var indexes = GetLiveIndexes(table, statement);
            var hashes = new List<ulong>();
            foreach (var update in rows)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (update.Location.PageId.Value >= 0) { CollectUniqueKeyHashes(indexes, table, update.OldValues, hashes, cancellationToken); }
                ValidateIndexKeysAndCollectUniqueHashes(indexes, table, update.NewValues, hashes, cancellationToken);
            }
            await AcquireUniqueKeyLocksAsync(statement, table.ObjectId, hashes, cancellationToken, cascade: true).ConfigureAwait(false);
        }
        return indexed;
    }
}
