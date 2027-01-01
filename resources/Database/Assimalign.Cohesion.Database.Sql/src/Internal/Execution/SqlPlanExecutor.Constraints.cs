using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Types;
using Assimalign.Cohesion.Database.Indexing;
using Assimalign.Cohesion.Database.Sql.Language;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal sealed partial class SqlPlanExecutor
{
    internal static Action<SqlCatalogTable>? CheckingLiveParent { get; set; }

    private static int CompareParentReferences(SqlParentReference left, SqlParentReference right)
    {
        int order = left.Parent.ObjectId.CompareTo(right.Parent.ObjectId);
        if (order != 0) { return order; }
        order = left.Row.CompareTo(right.Row);
        if (order != 0 || left.Parent.ClusteredIndex is null) { return order; }
        var key = left.Key!;
        order = key.Ordinals.AsSpan().SequenceCompareTo(right.Key!.Ordinals);
        if (order != 0) { return order; }
        for (int i = 0; i < key.Ordinals.Length; i++)
        {
            order = SqlExpressionEvaluator.Compare(left.Values![i]!, right.Values![i]!, key.Collations[i]);
            if (order != 0) { return order; }
        }
        return 0;
    }

    internal static Action<SqlCatalogTable>? ReferenceIntentsDiscovered { get; set; }

    private static readonly string _errorEnsureSnapshotSeesCascadeRowFailure3 = ErrorMessages.EnsureSnapshotSeesCascadeRowFailure3;

    private static readonly string _errorEnsureSnapshotSeesCascadeRowFailure = ErrorMessages.EnsureSnapshotSeesCascadeRowFailure;
    private static readonly string _updateActionRowUnavailable = ErrorMessages.UpdateActionRowUnavailable;
    private static readonly string _updateActionSnapshotConflict = ErrorMessages.UpdateActionSnapshotConflict;

    private sealed record SqlConstraintDelete(SqlCatalogTable Table, SqlRowId Row, object?[] Values, object?[]? EffectiveValues = null);
    [global::System.Diagnostics.DebuggerDisplay("SqlConstraintUpdate")]
    [global::System.Diagnostics.DebuggerTypeProxy(typeof(global::Assimalign.Cohesion.Database.Sql.Internal.SqlPlanExecutor.SqlConstraintUpdate.DebugView))]
    private sealed record SqlConstraintUpdate(SqlCatalogTable Table, SqlRowId Row,
        object?[] OldValues, object?[] NewValues, HashSet<int> Assigned)
    {
        // Referential actions fill this only after every assignment to the final row is known.
        internal byte[] NewVersion { get; set; } = [];
        internal IReadOnlyDictionary<ulong, long>? SequenceValues { get; set; }

        private sealed class DebugView
        {
            private readonly global::Assimalign.Cohesion.Database.Sql.Internal.SqlPlanExecutor.SqlConstraintUpdate _target;

            public DebugView(global::Assimalign.Cohesion.Database.Sql.Internal.SqlPlanExecutor.SqlConstraintUpdate value)
            {
                _target = value;
            }

            public global::Assimalign.Cohesion.Database.Sql.Internal.SqlCatalogTable Table => _target.Table;
            public SqlRowId Row => _target.Row;
            public object?[] OldValues => _target.OldValues;
            public object?[] NewValues => _target.NewValues;
            public global::System.Collections.Generic.HashSet<int> Assigned => _target.Assigned;
        }
    }

    /// <summary>
    /// One row on the cascade walk's path (<see cref="CollectCascadeDeletesAsync"/>),
    /// holding what a recursive call held in its frame: the row, the references into
    /// its table, and how far the walk has got through them.
    /// </summary>
    private sealed class SqlCascadeFrame
    {
        public SqlCascadeFrame(SqlCatalogTable table, object?[] values, IReadOnlyList<SqlBoundReference> incoming,
            int lastCascade)
        {
            Table = table;
            Values = values;
            Incoming = incoming;
            LastCascade = lastCascade;
        }

        /// <summary>The table the row belongs to.</summary>
        public SqlCatalogTable Table { get; }

        /// <summary>The row's values, which supply the keys its child rows are found by.</summary>
        public object?[] Values { get; }

        /// <summary>The references into <see cref="Table"/>, read once the row was locked.</summary>
        public IReadOnlyList<SqlBoundReference> Incoming { get; }

        /// <summary>
        /// The index in <see cref="Incoming"/> of the last reference this row's
        /// deletion can cascade through (see <see cref="CascadeKeys"/>), or -1 when
        /// there is none. The references after it are passed over without a lookup.
        /// </summary>
        public int LastCascade { get; }

        /// <summary>The index in <see cref="Incoming"/> of the reference being walked; -1 before the first.</summary>
        public int Reference { get; set; } = -1;

        /// <summary>The current reference's child rows, or null between references.</summary>
        public List<(SqlRowId Row, object?[] Values)>? Matches { get; set; }

        /// <summary>The index in <see cref="Matches"/> of the next child row to consider.</summary>
        public int Match { get; set; }

        /// <summary>
        /// Whether the walk has handed out every row this frame can descend into:
        /// it has reached its last cascading reference and that reference's matches
        /// are exhausted. Any reference after it is a restricting one, or one whose
        /// key is null in this row, which the walk would pass over without a lookup.
        /// </summary>
        public bool IsComplete => Matches is null && Reference >= LastCascade;
    }

    /// <summary>
    /// The matching parent and its row lock. A clustered reference carries the
    /// key to check under that lock. A released reference also carries the key
    /// so the statement can find its next parent if another writer replaced it.
    /// </summary>
    private readonly record struct SqlParentReference(SqlCatalogTable Parent, SqlRowId Row,
        SqlBoundConstraintKey? Key = null, object?[]? Values = null);

    // ── Referential locking: parent-row granularity ────────────────────
    //
    // Referential integrity needs exactly one guarantee from the lock manager:
    // *before a statement reads a table's latest state for some key, every other
    // writer of that key must already be decided* (committed, or rolled back with
    // its undo complete). That is what makes `ConstraintCurrentSnapshot` reads
    // sound. Two conflicting locks on the **parent row** deliver it:
    //
    //   - A child writer takes `Shared` on the parent row version it matched
    //     (`AcquireParentRowLocksAsync`), then re-checks its stamps or unique key
    //     under that lock — the same latest-state discipline the row-write path
    //     applies to its own targets.
    //   - A child writer that *releases* a reference — deleting the row, or
    //     changing its key away — takes the same `Shared` lock on the parent row
    //     it is releasing (`CollectReleasedReferences`). Without it the scheme has
    //     an orphan window: a latest-state read treats an undecided tombstone as
    //     absence, so a parent delete would conclude the row is unreferenced,
    //     commit, and be contradicted when the child's transaction rolls back and
    //     restores the reference. The lock belongs on the committed version: a
    //     transaction that updates the parent holds that one, not its own new
    //     version, and may still roll back to it. When the updater commits, the
    //     release follows the parent to its new version (`IsReplaced`).
    //   - A parent writer takes `Exclusive` on every row it deletes or re-keys
    //     *before* reading child tables for incoming references. Shared and
    //     Exclusive are incompatible, so every child writer that acquired or
    //     released a reference to that row has been decided by the time the read
    //     happens.
    //
    // The guarantee holds while the locked row is the parent's live version. A
    // statement whose snapshot holds a version that a committed transaction has
    // since replaced locks that stale version, while new child writers lock the
    // replacement, so its read can return a child whose writer is still in flight.
    // Such a statement writes nothing below the stale version: a cascade under a
    // fixed snapshot fails on that child (`EnsureSnapshotSeesCascadeRow`), a
    // RESTRICT or key-change check reports it as a violation, and otherwise the
    // stale version fails its phase-two `EnsureLatestVersion`, which comes before
    // every row found below it because the cascade builds its deletion set
    // pre-order.
    //
    // Table-grain locks stay intent-only: `IntentShared` on the adjacent tables a
    // statement reads for constraint purposes, which is compatible with other
    // writers' `IntentExclusive` and blocks only table-grain DDL. Two transactions
    // writing different tables of one reference graph no longer serialize.
    //
    // This replaces the original component-wide scheme, which took `Exclusive` on
    // every table in the transitive closure of the reference graph. In a normalized
    // schema that closure is usually the whole database, so a single foreign key
    // serialized nearly all writers. The cost of narrowing is that referential
    // waits can now form wait-for cycles (the closure's object-id ordering made
    // them impossible); they surface as the lock manager's requester-closes-cycle
    // abort, the same retryable deadlock the row-write path already produces. ON CONFLICT
    // instead tries parent-row grants without waiting: on contention it releases its
    // unwritten arbitration's new grants, waits through the lock manager, then restarts
    // the whole arbitration (#1668). Plain INSERT takes parent rows before unique keys.

    // Prepare adjacent IS before own IX. Non-cascade preparation releases new grants
    // before waiting: FK DDL takes own X then referenced-parent X. Cascades report a
    // refusal to the statement's bounded release/retry policy; from its third refusal
    // it retains closure grants and queues with ordinary deadlock detection.
    private async ValueTask AcquireReferenceIntentLocksAsync(SqlCatalogTable table, SqlStatementContext statement,
        CancellationToken cancellationToken, bool incoming = true, bool outgoing = true, bool cascade = false,
        IReadOnlyList<(int Ordinal, SqlBoundExpression Value)>? assignments = null)
    {
        var references = statement.References;
        incoming &= !references.IncomingLocks.Contains(table.ObjectId);
        outgoing &= !references.OutgoingLocks.Contains(table.ObjectId);
        if (!incoming && !outgoing) { return; }
        var locks = statement.Coordinator.LockManager;
        var owner = statement.Transaction.Sequence;
        var mark = locks.MarkStatement(owner);
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var generation = _catalog.BindingGeneration;
            var adjacent = new SortedSet<ulong>();
            if (outgoing)
            {
                foreach (var constraint in table.Constraints)
                {
                    if (constraint.Kind == SqlCatalogConstraintKind.Reference)
                    {
                        // Refresh after any wait; a parent version can change independently.
                        references.Parents.Remove(constraint);
                        if (ReferenceParent(table, constraint, statement) is { } parent) { adjacent.Add(parent.ObjectId); }
                    }
                }
            }
            if (incoming)
            {
                foreach (var reference in IncomingReferences(table, statement, cancellationToken))
                {
                    // A non-key UPDATE cannot release a parent key. Discover under
                    // the same generation retry and own IX as the full FK path.
                    if (!AssignsReferenceColumn(table, reference.Constraint, assignments)) { continue; }
                    adjacent.Add(reference.Child.ObjectId);
                }
            }
            ReferenceIntentsDiscovered?.Invoke(table);
            adjacent.Remove(table.ObjectId);
            ulong blocked = table.ObjectId;
            LockMode mode = LockMode.IntentExclusive;
            bool acquired = true;
            foreach (ulong objectId in adjacent)
            {
                if (!locks.TryAcquire(owner, LockResource.Object(objectId), LockMode.IntentShared))
                {
                    blocked = objectId;
                    mode = LockMode.IntentShared;
                    acquired = false;
                    break;
                }
            }
            if (acquired) { acquired = locks.TryAcquire(owner, LockResource.Object(table.ObjectId), LockMode.IntentExclusive); }
            if (!acquired)
            {
                if (cascade) { throw new SqlCascadeLockRetry(LockResource.Object(blocked), mode); }
                locks.ReleaseSince(mark);
                // Waiting owns no new table grants; completion is only a rendezvous.
                // Reacquire the entire graph because publication can precede the wakeup.
                await locks.AcquireAsync(owner, LockResource.Object(blocked), mode, cancellationToken).ConfigureAwait(false);
                locks.ReleaseSince(mark);
                if (incoming) { references.Incoming.Remove(table.ObjectId); }
                continue;
            }
            EnsureCurrentDefinition(table);
            if (generation != _catalog.BindingGeneration)
            {
                // Physical publication can replace an outgoing parent between discovery
                // and its IS grant. Refresh parents before probing or locking their rows.
                // Under own IX no new incoming FK can publish (it needs parent X).
                // Rebuild once under that lock and try any newly discovered children.
                if (incoming) { references.Incoming.Remove(table.ObjectId); }
                continue;
            }
            if (incoming)
            {
                foreach (var reference in IncomingReferences(table, statement, cancellationToken))
                {
                    if (!AssignsReferenceColumn(table, reference.Constraint, assignments)) { continue; }
                    EnsureCurrentDefinition(reference.Child);
                }
                // Filtered UPDATE grants do not claim the full coverage a later
                // referential-action retry may need after a generation change.
                if (assignments is null) { references.IncomingLocks.Add(table.ObjectId); }
                statement.Metrics.ReferenceIntentLockBatches++;
            }
            if (outgoing)
            {
                references.OutgoingLocks.Add(table.ObjectId);
                statement.Metrics.ReferenceIntentLockBatches++;
            }
            return;
        }
    }

    private static bool AssignsReferenceColumn(SqlCatalogTable table, SqlCatalogConstraint constraint,
        IReadOnlyList<(int Ordinal, SqlBoundExpression Value)>? assignments)
    {
        if (assignments is null || table.HasGeneratedColumns) { return true; }
        for (int i = 0; i < assignments.Count; i++)
        {
            if (constraint.ReferencedColumns!.ContainsName(table.Columns[assignments[i].Ordinal].Name)) { return true; }
        }
        return false;
    }

    /// <summary>
    /// Takes a transaction-duration <see cref="LockMode.Shared"/> lock on every
    /// parent row version the statement's foreign keys matched — sorted by
    /// (object, entry) and deduplicated — and re-validates each against its
    /// current stamps under that lock. Holding the shared lock is what keeps a
    /// concurrent parent delete from admitting an orphan; the latest-state check
    /// is what rejects a parent the statement's own snapshot still sees but a
    /// committed transaction has already removed.
    /// </summary>
    /// <param name="references">The matched parent versions; sorted in place.</param>
    /// <param name="statement">The executing statement.</param>
    /// <param name="cancellationToken">Cancellation token for the operation.</param>
    /// <param name="validate">
    /// False for references a statement is *releasing* rather than taking on: the
    /// lock is still required, but a parent already tombstoned by a committed
    /// transaction is no reason to fail a statement that is dropping the reference
    /// to it.
    /// </param>
    /// <exception cref="TransactionAbortedException">A matched parent version was removed by a concurrently committed transaction.</exception>
    private async ValueTask AcquireParentRowLocksAsync(List<SqlParentReference> references, SqlStatementContext statement,
        CancellationToken cancellationToken, bool validate = true, bool cascade = false)
    {
        if (references.Count == 0)
        {
            return;
        }

        references.Sort(CompareParentReferences);
        for (int i = 0; i < references.Count; i++)
        {
            var reference = references[i];
            if (i != 0 && CompareParentReferences(references[i - 1], reference) == 0) { continue; }

            await AcquirePreparationLockAsync(statement,
                SqlRowVersions.Lock(reference.Parent, reference.Row), LockMode.Shared, cascade, cancellationToken).ConfigureAwait(false);

            for (var released = reference; !validate && IsReplaced(released, statement);)
            {
                // The next delete of the parent locks the version that replaced this one.
                if (!TryFindReleasedParent(released.Parent, released.Key!, released.Values!, statement,
                    statement.Transaction.CaptureCommittedSnapshot(), cancellationToken, out released)) { break; }
                await AcquirePreparationLockAsync(statement,
                    SqlRowVersions.Lock(released.Parent, released.Row), LockMode.Shared, cascade, cancellationToken).ConfigureAwait(false);
            }

            if (validate)
            {
                // A visible parent deleted after this snapshot cannot authorize a
                // new child; under the shared lock the check is also final, because
                // no concurrent writer can tombstone the version while it is held.
                CheckLockedParent(reference, statement);
            }
        }
    }

    /// <summary>
    /// Resolves the parent rows that the rows of a delete or key change currently
    /// reference, and so release, against the committed state rather than the statement
    /// snapshot, because the version a future parent writer will lock is
    /// the live one, not the one this statement happens to see. The new version of a
    /// transaction that has not ended does not count: nobody holds a lock on it, and a
    /// rollback takes it away. The caller locks the rows through
    /// <see cref="AcquireParentRowLocksAsync"/> with validation off.
    /// </summary>
    /// <param name="table">The table the rows belong to.</param>
    /// <param name="rows">The row values whose references are being released.</param>
    /// <param name="references">The collection to append resolved parent versions to.</param>
    /// <param name="statement">The executing statement.</param>
    /// <param name="cancellationToken">Cancellation token for the operation.</param>
    /// <param name="changed">
    /// When supplied, a constraint is resolved for a row only when this predicate
    /// accepts the (constraint, row index) pair — an UPDATE releases a reference
    /// only on the constraints whose columns it actually changes.
    /// </param>
    /// <param name="skip">
    /// A constraint to leave out: the cascade edge a row was reached by already
    /// points at a parent row this statement holds exclusively, so re-resolving it
    /// would cost a lookup to rediscover a lock already held.
    /// </param>
    private void CollectReleasedReferences(SqlCatalogTable table, IReadOnlyList<object?[]> rows, List<SqlParentReference> references,
        SqlStatementContext statement, CancellationToken cancellationToken,
        Func<SqlBoundReference, int, bool>? changed = null, SqlCatalogConstraint? skip = null)
    {
        TransactionSnapshot? committed = null;
        foreach (var constraint in table.Constraints)
        {
            if (constraint.Kind != SqlCatalogConstraintKind.Reference || ReferenceEquals(constraint, skip))
            {
                continue;
            }

            var parent = ReferenceParent(table, constraint, statement);
            if (parent is null) { continue; }
            var reference = BindReference(table, constraint, parent, statement, cancellationToken);

            for (int index = 0; index < rows.Count; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                object?[] row = rows[index];
                object?[] keys = reference.ChildKey.Read(row);
                if (keys.HasNull() || (changed is not null && !changed(reference, index)))
                {
                    continue; // MATCH SIMPLE, or a key this statement is not changing
                }

                committed ??= statement.Transaction.CaptureCommittedSnapshot();
                if (TryFindReleasedParent(parent, reference.ParentKey, keys, statement, committed, cancellationToken, out var released)) { references.Add(released); }
            }
        }
    }

    // A parent key is unique, so one committed row at most has it.
    private bool TryFindReleasedParent(SqlCatalogTable parent, SqlBoundConstraintKey key, object?[] values, SqlStatementContext statement,
        TransactionSnapshot committed, CancellationToken cancellationToken, out SqlParentReference released)
    {
        if (TryFindKeyRow(key, values, statement, committed, out SqlRowId? entry))
        {
            released = entry is { } row ? new SqlParentReference(parent, row, key, values) : default;
            return entry.HasValue;
        }

        foreach (var match in FindConstraintRows(key, values, statement, cancellationToken, committed))
        {
            released = new SqlParentReference(parent, match.Row, key, values);
            return true;
        }

        released = default;
        return false;
    }

    // Tells under the row lock whether another transaction replaced or deleted the version. It has ended then.
    // The committed state does not show a version that this transaction replaced, so it is never that one.
    private bool IsReplaced(SqlParentReference reference, SqlStatementContext statement)
        => reference.Parent.ClusteredIndex is null
            ? ReadVersionStamps(reference.Parent, reference.Row).Deleter != TransactionSequence.None
            : !TryFindLiveParent(reference, statement, out _);

    // The row lock stabilizes the mapping. A new version may keep this unique key
    // even when the clustering key changes, so check through the same unique tree.
    private bool TryFindLiveParent(SqlParentReference reference, SqlStatementContext statement, out BTreeEntryVersion version)
    {
        var lookup = ConstraintLookup(reference.Key!, statement);
        byte[] key = SqlIndexKeyEncoding.EncodeKey(statement.References.KeyWriter, reference.Parent,
            lookup.Metadata!.KeyOrders, lookup.IndexOrdinals, reference.Values!,
            lookup.PrefixKeyOrdinals, _catalog.DefaultCollation);
        CheckingLiveParent?.Invoke(reference.Parent);
        return lookup.Index!.TryFindLive(key, reference.Row.Number, out version);
    }

    private void CheckLockedParent(SqlParentReference reference, SqlStatementContext statement)
    {
        if (reference.Parent.ClusteredIndex is null)
        { EnsureLatestVersion(reference.Parent, reference.Row, statement.Transaction.Sequence, mode: LockMode.Shared); }
        else if (!TryFindLiveParent(reference, statement, out _))
        {
            throw new SqlWriteConflictException(string.Format(System.Globalization.CultureInfo.CurrentCulture,
                ErrorMessages.ClusteredParentChanged, reference.Parent.Schema, reference.Parent.Name),
                (reference.Parent, reference.Row), LockMode.Shared);
        }
    }

    private void EnsureCurrentDefinition(SqlCatalogTable expected)
    {
        if (!_catalog.TryGetTable(expected.Schema, expected.Name, out var current) || !ReferenceEquals(expected, current))
        {
            throw new SqlDefinitionChangedException(expected);
        }
    }

    // Reads the record space with no visibility filter at all — every stored
    // version, whoever wrote it. Latest-state constraint validation is what
    // prevents snapshot write skew, but it is only sound while the caller holds a
    // lock that every other writer of the keys it reads must conflict with:
    //
    //   - DML incoming-reference reads (parent delete, parent key change) hold the
    //     Exclusive row lock on the parent row before reading child tables; every
    //     child writer that matched that row held a Shared lock on it, so the read
    //     sees only decided writers.
    //   - DDL constraint backfills (ADD CONSTRAINT / ADD COLUMN) hold the
    //     Exclusive table lock on their own table and on every referenced parent
    //     table, which is the same guarantee at table grain.
    //
    // Ordinary parent visibility still uses the original statement snapshot below.
    // A latest-state read can return a version newer than a snapshot fixed at the
    // transaction's begin; a cascade that would delete one fails first-updater-wins
    // instead (EnsureSnapshotSeesCascadeRow, #1370).
    private static TransactionSnapshot ConstraintCurrentSnapshot(SqlStatementContext statement)
        => new(statement.Transaction.Sequence, new TransactionSequence(ulong.MaxValue), new TransactionSequence(ulong.MaxValue), Array.Empty<TransactionSequence>());

    // A deferred child can have an undecided writer without a shared parent-row lock.
    private static TransactionSnapshot IncomingSnapshot(SqlBoundReference reference, SqlStatementContext statement)
        => reference.Constraint.IsDeferrable ? statement.Transaction.CaptureCommittedSnapshot() : ConstraintCurrentSnapshot(statement);

    // The snapshot that the transaction still reads through after the statement. A child that only it shows counts
    // too, or the transaction would read that child without its parent. A deferred key may be broken until COMMIT.
    private static TransactionSnapshot? HeldSnapshot(SqlBoundReference reference, SqlStatementContext statement)
        => statement.IsDeferred(reference.Constraint) ? null : statement.HeldSnapshot;

    private IReadOnlyList<SqlBoundReference> IncomingReferences(
        SqlCatalogTable parent, SqlStatementContext statement, CancellationToken cancellationToken)
    {
        var incoming = statement.References.Incoming;
        if (incoming.TryGetValue(parent.ObjectId, out var cached)) { return cached; }
        var result = new List<SqlBoundReference>();
        foreach (var child in _catalog.Tables)
        {
            cancellationToken.ThrowIfCancellationRequested();
            statement.Metrics.ReferenceCatalogTableVisits++;
            foreach (var constraint in child.Constraints)
            {
                if (References(constraint, parent))
                {
                    result.Add(BindReference(child, constraint, parent, statement, cancellationToken));
                }
            }
        }
        statement.Metrics.IncomingReferenceBuilds++;
        incoming.Add(parent.ObjectId, result);
        return result;
    }

    private SqlBoundReference BindReference(SqlCatalogTable child, SqlCatalogConstraint constraint,
        SqlCatalogTable parent, SqlStatementContext statement, CancellationToken cancellationToken)
    {
        var bindings = statement.References.Bindings;
        if (bindings.TryGetValue(constraint, out var bound) && ReferenceEquals(bound.Child, child) && ReferenceEquals(bound.Parent, parent)) { return bound; }
        // Discovery must not bind an unlocked child that DDL can still drop/replace.
        bound = new SqlBoundReference(child, constraint, parent, _definitions);
        bindings[constraint] = bound;
        return bound;
    }

    private SqlCatalogTable? ReferenceParent(SqlCatalogTable child, SqlCatalogConstraint constraint, SqlStatementContext statement)
    {
        var parents = statement.References.Parents;
        if (parents.TryGetValue(constraint, out var parent)) { return parent; }
        if (!_catalog.TryGetTable(constraint.ReferencedSchema!, constraint.ReferencedTable!, out parent))
        {
            if (string.Equals(constraint.ReferencedSchema, child.Schema, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(constraint.ReferencedTable, child.Name, StringComparison.OrdinalIgnoreCase)) { parent = child; }
            // Preserve the original row-check continue for a missing non-self parent.
            // Before locking, FK removal followed by parent DROP can invalidate the
            // child's plan; preparation checks that target version under IX and codes
            // the retry. A stable SQL FK cannot lose its parent under the adjacent IS.
            else { return null; }
        }
        parents.Add(constraint, parent);
        return parent;
    }

    private IEnumerable<(SqlCatalogTable Child, SqlCatalogConstraint Constraint)> IncomingReferences(SqlCatalogTable parent)
    {
        foreach (var child in _catalog.Tables)
        {
            foreach (var constraint in child.Constraints)
            {
                if (References(constraint, parent)) { yield return (child, constraint); }
            }
        }
    }

    private static bool References(SqlCatalogConstraint constraint, SqlCatalogTable parent)
        => constraint.Kind == SqlCatalogConstraintKind.Reference &&
           string.Equals(constraint.ReferencedSchema, parent.Schema, StringComparison.OrdinalIgnoreCase) &&
           string.Equals(constraint.ReferencedTable, parent.Name, StringComparison.OrdinalIgnoreCase);

    private SqlConstraintLookup ConstraintLookup(SqlBoundConstraintKey key, SqlStatementContext statement,
        IReadOnlyList<SqlCatalogIndex>? replacementIndexes = null)
    {
        var lookups = statement.References.Lookups;
        if (lookups.TryGetValue(key, out var lookup)) { return lookup; }
        SqlCatalogIndex? selected = null;
        int[] prefix = [], indexOrdinals = [];
        bool findsOneRow = false;
        if (key.Table.ClusteredIndex is { } main) { _ = MainTree(key.Table, main); }
        var bound = _definitions.Get(key.Table);
        foreach (var metadata in replacementIndexes ?? _catalog.GetIndexes(key.Table.ObjectId))
        {
            if (metadata.Posting is not null || metadata.IsRowNumber) { continue; }
            if (metadata.Predicate is not null)
            {
                var restrictions = Array.ConvertAll(key.Ordinals, static ordinal => (SqlBoundExpression)new SqlBoundIsNull(new SqlBoundColumn(ordinal), true));
                if (SqlPredicateImplication.Prove(_definitions.GetIndexPredicate(key.Table, metadata), restrictions) is null) { continue; }
            }
            int[] ordinals = bound.GetKey(metadata.ColumnNames).Ordinals;
            var mapping = new List<int>();
            foreach (int ordinal in ordinals)
            {
                int position = Array.IndexOf(key.Ordinals, ordinal);
                if (position < 0) { break; }
                mapping.Add(position);
            }
            bool oneRow = metadata.IsUnique && mapping.Count == ordinals.Length && mapping.Count == key.Ordinals.Length;
            if (mapping.Count > prefix.Length || mapping.Count == prefix.Length && oneRow && !findsOneRow)
            {
                selected = metadata;
                prefix = mapping.ToArray();
                indexOrdinals = ordinals;
                findsOneRow = oneRow;
            }
        }
        BTreeIndex? index = null;
        if (selected is not null &&
            !_indexManager.TryGetIndex(key.Table.ObjectId, selected.Name, out index))
        {
            throw new SqlExecutionException(SqlExecutionException.InternalErrorCode, string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.ConstraintIndexUnavailable, selected.Name));
        }
        lookup = new SqlConstraintLookup(selected, index, prefix, indexOrdinals, findsOneRow);
        lookups.Add(key, lookup);
        statement.Metrics.ConstraintLookupBuilds++;
        return lookup;
    }

    /// <summary>
    /// Looks for the row of a complete key in the unique index of that key: one descent of the tree
    /// and the row's version stamps. The key of the entry is the key of the row, so no column of the
    /// row is read, as the deferred check reads none.
    /// </summary>
    /// <param name="key">The key to look for.</param>
    /// <param name="keys">Its values, none of them NULL.</param>
    /// <param name="statement">The executing statement.</param>
    /// <param name="snapshot">The snapshot the row has to be visible to.</param>
    /// <param name="entry">The row, or null when no row has the key.</param>
    /// <returns>
    /// False when this lookup cannot answer: no unique index holds exactly the columns of the key, the
    /// snapshot sees several rows of the key, or a row does not agree with its entry.
    /// <see cref="FindConstraintRows"/> then does.
    /// </returns>
    private bool TryFindKeyRow(SqlBoundConstraintKey key, object?[] keys, SqlStatementContext statement,
        TransactionSnapshot snapshot, out SqlRowId? entry)
    {
        entry = null;
        var lookup = ConstraintLookup(key, statement);
        if (!lookup.FindsOneRow) { return false; }
        statement.Metrics.AccessPath = lookup.AccessPath;
        byte[] encoded = SqlIndexKeyEncoding.EncodeKey(statement.References.KeyWriter, key.Table, lookup.Metadata!.KeyOrders,
            lookup.IndexOrdinals, keys, lookup.PrefixKeyOrdinals, _catalog.DefaultCollation);
        if (!lookup.Index!.TryFindVisible(snapshot, encoded, out ulong found, out bool hasOthers)) { return true; }
        if (hasOthers) { return false; }

        statement.Metrics.RecordsExamined++;
        statement.Metrics.RecordRowRead();
        var row = new SqlRowId(found);
        if (key.Table.ClusteredIndex is not null) { entry = row; return true; }
        Span<byte> prefix = stackalloc byte[SqlRowCodec.VersionPrefixSize];
        if (!SqlRowVersions.TryReadPrefix(_storage, key.Table, row, prefix, out int length) ||
            !SqlRowCodec.TryReadStamps(prefix[..length], key.Table.ObjectId, out var writer, out var deleter) ||
            !IsVisibleVersion(writer, deleter, snapshot))
        {
            return false;
        }
        entry = row;
        return true;
    }

    /// <summary>
    /// Finds the rows with the key. With a held snapshot it also looks for a row that the held snapshot shows and
    /// another transaction deleted or replaced since. It returns the current rows first. A caller that accepts them
    /// all then gets the retryable write conflict, as for any other row that was overtaken.
    /// </summary>
    /// <exception cref="SqlWriteConflictException">Only the held snapshot shows a row with the key.</exception>
    /// <exception cref="SqlDefinitionChangedException">The table was replaced after the held snapshot.</exception>
    private IEnumerable<(SqlRowId Row, object?[] Values)> FindConstraintRows(
        SqlBoundConstraintKey key, object?[] keys, SqlStatementContext statement,
        CancellationToken cancellationToken, TransactionSnapshot? snapshot = null, TransactionSnapshot? held = null)
    {
        var table = key.Table;
        var lookup = ConstraintLookup(key, statement);
        statement.Metrics.AccessPath = lookup.AccessPath;
        IEnumerable<(SqlRowId Row, object?[] Values)> candidates;
        IEnumerable<(SqlRowId Row, object?[] Values)>? heldCandidates = null;
        if (lookup.Metadata is { } metadata && (metadata.Predicate is null || !keys.HasNull()))
        {
            var equalityValues = new object?[lookup.PrefixKeyOrdinals.Length];
            for (int ordinal = 0; ordinal < equalityValues.Length; ordinal++) { equalityValues[ordinal] = keys[lookup.PrefixKeyOrdinals[ordinal]]; }
            candidates = SeekRows(new(table), new SqlIndexSeekPath(metadata, equalityValues), lookup.Index!, statement,
                cancellationToken, snapshot, lookup.IndexOrdinals);
            if (held is not null)
            {
                heldCandidates = SeekRows(new(table), new SqlIndexSeekPath(metadata, equalityValues), lookup.Index!, statement,
                    cancellationToken, held, lookup.IndexOrdinals);
            }
        }
        // One pass over the table finds both.
        else if (held is not null && table.ClusteredIndex is not null)
        {
            candidates = ScanClusteredEither(key, keys, snapshot!, held, statement, cancellationToken);
            held = null; // The cursor checks each version and the replacement marker itself.
        }
        else { candidates = held is null ? Scan(new(table), statement, cancellationToken, snapshot) : ScanEither(table, snapshot!, held, statement, cancellationToken); }
        var overtakenBy = TransactionSequence.None;
        foreach (var row in candidates)
        {
            if (!MatchesConstraintKey(row.Row, row.Values, key, keys, statement)) { continue; }
            if (held is not null && heldCandidates is null && IsOvertaken(table, row.Row, row.Values, snapshot!, held, out var deleter)) { overtakenBy = deleter; }
            else { yield return row; }
        }
        if (held is null) { yield break; }
        bool overtaken = overtakenBy != TransactionSequence.None;
        if (heldCandidates is not null)
        {
            foreach (var row in heldCandidates)
            {
                if (IsOvertaken(table, row.Row, row.Values, snapshot!, held, out overtakenBy) &&
                    MatchesConstraintKey(row.Row, row.Values, key, keys, statement))
                { overtaken = true; break; }
            }
        }
        if (overtaken)
        {
            throw new SqlWriteConflictException(VersionConflictText(table, overtakenBy));
        }
        // TRUNCATE and a rewrite leave the rows that the snapshot shows in storage that no constraint reads.
        if (_catalog.SnapshotPredatesReplacement(table, held)) { throw new SqlDefinitionChangedException(table); }
    }

    private bool MatchesConstraintKey(SqlRowId rowId, object?[] values, SqlBoundConstraintKey key,
        object?[] keys, SqlStatementContext statement)
    {
        try
        {
            for (int ordinal = 0; ordinal < key.Ordinals.Length; ordinal++)
            {
                if (!ValuesEqual(values[key.Ordinals[ordinal]], keys[ordinal], key.Collations[ordinal], statement.Metrics)) { return false; }
            }
            return true;
        }
        catch (StorageCorruptionException) when (IsUndoneRow(key.Table, rowId, values, statement)) { return false; }
    }

    // A latest-state read returns the rows of undecided writers too. The undo of such a writer can
    // remove a value that is stored outside the row between the row's decoding and the comparison.
    // The row goes with its value, so it is no match. The locks above decide which rows a check may
    // not miss, and none of those can still be undone.
    private bool IsUndoneRow(SqlCatalogTable table, SqlRowId rowId, object?[] values, SqlStatementContext statement)
    {
        // A writer leaves the active set only after its undo, so what was active here is still in the row's stamp.
        var committed = statement.Transaction.CaptureCommittedSnapshot();
        List<SqlLargeValuePointer>? pointers;
        if (table.ClusteredIndex is { } main)
        {
            var key = RowKey(table, values);
            if (!MainTree(table, main).TryReadVisible(committed, key.Encoded.Span, rowId.Number, out var entry)) { return true; }
            pointers = SqlRowCodec.ReadPayloadPointers(entry.Payload.Span);
        }
        else
        {
            if (!SqlRowVersions.TryRead(_storage, table, rowId, out var record)) { return true; }
            if (!committed.IsVisible(SqlRowCodec.ReadStamps(record.Span).Writer)) { return true; }
            pointers = SqlRowCodec.ReadPointers(record.Span);
        }
        foreach (var value in values)
        {
            if (value is not SqlLargeValue large) { continue; }
            int index = pointers?.FindIndex(pointer => pointer.Location == large.Pointer.Location) ?? -1;
            if (index < 0) { return true; }
            var stored = pointers![index];
            if (_storage.ReadLargeValue(table.ObjectId, stored.Location, stored.Length, stored.Checksum) is null) { return false; }
        }
        return true;
    }

    // Tells whether the current state no longer has the version.
    private bool IsOvertaken(SqlCatalogTable table, SqlRowId rowId, object?[] values, TransactionSnapshot current,
        TransactionSnapshot held, out TransactionSequence deleter)
    {
        if (table.ClusteredIndex is { } main)
        {
            if (!MainTree(table, main).TryFindVisible(current, RowKey(table, values).Encoded.Span, rowId.Number, out var version))
            {
                deleter = TransactionSequence.None;
                return true;
            }
            deleter = version.Writer;
            return !held.IsVisible(deleter);
        }
        (var writer, deleter) = ReadVersionStamps(table, rowId);
        return !IsVisibleVersion(writer, deleter, current);
    }

    private static bool HasRow(IEnumerable<(SqlRowId Row, object?[] Values)> rows)
    {
        using var row = rows.GetEnumerator();
        return row.MoveNext();
    }

    private static bool SameConstraintColumns(IReadOnlyList<string> left, IReadOnlyList<string> right)
        => left.Count == right.Count && left.TrueForAll(right.ContainsName);

    private static bool ValuesEqual(object? left, object? right, Collation? collation = null, SqlStatementMetrics? metrics = null)
    {
        if (metrics is not null) { metrics.ConstraintKeyComparisons++; }
        return left is null || right is null ? left is null && right is null : SqlExpressionEvaluator.Compare(left, right, collation) == 0;
    }

    // Action eligibility follows the stored row representation, independently of key
    // matching (PostgreSQL ri_triggers.c:4237-4250, datum_image_eq). Reuse the row
    // codec so CHAR padding, temporal offsets and numeric encodings follow storage too.
    private static bool ReferencedKeyChanged(SqlBoundConstraintKey key, object?[] oldValues, object?[] newValues,
        SqlStatementMetrics metrics)
    {
        foreach (int ordinal in key.Ordinals)
        {
            if (oldValues[ordinal] is null) { return false; } // MATCH SIMPLE: no old referenced key
        }
        var oldImage = new DatabaseKeyWriter();
        var newImage = new DatabaseKeyWriter();
        foreach (int ordinal in key.Ordinals)
        {
            metrics.ConstraintKeyComparisons++;
            var type = key.Table.Columns[ordinal].Type.Type;
            SqlRowCodec.AppendValue(oldImage, type, oldValues[ordinal]);
            SqlRowCodec.AppendValue(newImage, type, newValues[ordinal]);
        }
        return !oldImage.WrittenSpan.SequenceEqual(newImage.WrittenSpan);
    }

    private static object? SafeValue(object?[] values)
        => values.Length == 1 && values[0] is byte or sbyte or short or ushort or int or uint or long or ulong or decimal or float or double or bool
            ? values[0] : null;

    private static SqlConstraintViolationException Violation(SqlCatalogTable table, SqlCatalogConstraint constraint, object?[] values)
        => new(constraint.Name, $"{table.Schema}.{table.Name}", constraint.Kind == SqlCatalogConstraintKind.Check ? "CHECK" : "FOREIGN KEY", SafeValue(values));

    /// <summary>
    /// Checks the values a write assigns to columns of a domain (phase E3): each domain's check is
    /// evaluated on its column's value as a column CHECK is, so only FALSE refuses the row, and a
    /// column whose domain the engine does not register refuses any write that assigns it with
    /// <c>CS02010</c>. PostgreSQL likewise checks a domain where a value is coerced to it, on
    /// INSERT for every column, its default included, and on UPDATE for the columns it sets
    /// (<c>ExecEvalConstraintCheck</c>, <c>src/backend/executor/execExprInterp.c</c>).
    /// </summary>
    /// <param name="bound">The bound table version the row is written under.</param>
    /// <param name="values">The row's values.</param>
    /// <param name="evaluator">The statement's evaluator.</param>
    /// <param name="ordinals">The columns the write assigns; null for every column.</param>
    /// <exception cref="SqlConstraintViolationException">A domain's check returned FALSE.</exception>
    /// <exception cref="SqlEvaluationException">A column's domain does not resolve (<c>CS02010</c>), or a check failed (<c>CS05007</c>).</exception>
    private static void CheckDomains(SqlBoundTable bound, object?[] values, SqlExpressionEvaluator evaluator, int[]? ordinals = null)
    {
        if (bound.Domains.Count == 0)
        {
            return;
        }

        if (ordinals is null || bound.Generated is not null)
        {
            foreach (var domain in bound.Domains)
            {
                if (ordinals is null || bound.Table.Columns[domain.Ordinal].Generation is not null || Array.IndexOf(ordinals, domain.Ordinal) >= 0)
                {
                    CheckDomain(bound.Table, domain, values, evaluator);
                }
            }

            return;
        }

        foreach (int ordinal in ordinals)
        {
            if (bound.DomainAt(ordinal) is { } domain)
            {
                CheckDomain(bound.Table, domain, values, evaluator);
            }
        }
    }

    private static void CheckDomain(SqlCatalogTable table, SqlBoundDomain domain, object?[] values, SqlExpressionEvaluator evaluator)
    {
        if (domain.Unresolved is { } unresolved)
        {
            throw SqlEvaluationException.UnregisteredDomain(unresolved);
        }

        // CoerceForColumn (including bound DEFAULTs) has already applied the base type's
        // assignment bounds. The domain check sees that rounded/truncated value (#1418).
        if (domain.Check is { } check && evaluator.Evaluate(check, values) is false)
        {
            throw new SqlConstraintViolationException(domain.Name, $"{table.Schema}.{table.Name}", "DOMAIN", SafeValue([values[domain.Ordinal]]));
        }
    }

    /// <summary>
    /// Validates checks and outgoing references for a set of candidate rows.
    /// </summary>
    /// <param name="table">The table the rows belong to.</param>
    /// <param name="rows">The candidate row values.</param>
    /// <param name="statement">The executing statement.</param>
    /// <param name="cancellationToken">Cancellation token for the operation.</param>
    /// <param name="current">True to resolve parents against latest state (DDL backfills under the table's exclusive locks) instead of the statement snapshot.</param>
    /// <param name="references">
    /// When supplied, the matched parent versions are collected here instead of being
    /// validated inline; the caller then locks them through
    /// <see cref="AcquireParentRowLocksAsync"/>, which performs the latest-state check
    /// under the shared lock. DDL backfills pass null — they already hold the parent
    /// tables exclusively, so there is no row to lock against.
    /// </param>
    private void ValidateRows(SqlCatalogTable table, IReadOnlyList<object?[]> rows, SqlStatementContext statement,
        CancellationToken cancellationToken, bool current = false, List<SqlParentReference>? references = null,
        Dictionary<(ulong ObjectId, SqlRowId Row), SqlConstraintDelete>? deletions = null,
        SqlConstraintUpdates? updates = null, bool checksOnly = false, bool skipChecks = false,
        TransactionSnapshot? foreignKeySnapshot = null, SqlInsertBatch? batch = null, bool ownRows = false)
    {
        // The table version's CHECK predicates were parsed and bound once, when the catalog
        // loaded or the DDL that produced this version ran; a write only evaluates the bound
        // trees, which carry their column ordinals, functions and collations.
        var bound = _definitions.Get(table, cancellationToken);
        var evaluator = ExecutionEvaluator(null, cancellationToken, containsLike: bound.ChecksContainLike,
            transactionTimestamp: statement.TransactionStart);
        foreach (var constraint in table.Constraints)
        {
            if (constraint.Kind == SqlCatalogConstraintKind.Check)
            {
                if (skipChecks) { continue; }
                var check = bound.GetCheck(constraint);
                foreach (var row in rows)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    // SQL UNKNOWN satisfies CHECK; only FALSE rejects a row.
                    object? result;
                    try { result = evaluator.Evaluate(check.Bound, row); }
                    catch (DatabaseException failure) { throw SqlExecutionException.FromPersisted(failure); }
                    if (result is not null and not bool)
                    {
                        throw SqlEvaluationException.BooleanRequired("CHECK", SqlExpressionEvaluator.OperandTypeName(result));
                    }
                    if (result is false)
                    {
                        throw Violation(table, constraint, check.ColumnOrdinals.MapToArray(ordinal => table.Columns[ordinal].IsVirtual ? null : row[ordinal]));
                    }
                }
                continue;
            }
            if (checksOnly || (!current && constraint.IsDeferrable && statement.IsDeferred(constraint))) { continue; }
            var parent = ReferenceParent(table, constraint, statement);
            if (parent is null) { continue; }
            var reference = BindReference(table, constraint, parent, statement, cancellationToken);

            HashSet<object?[]>? selfKeys = null;
            List<object?[]>? missing = null;
            IReadOnlyList<object?[]> owed = [];
            if (parent.ObjectId == table.ObjectId)
            {
                selfKeys = new(new GroupKeyComparer(reference.ParentKey.Collations, statement.Metrics));
                foreach (var candidate in rows)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    statement.Metrics.SelfReferenceCandidateVisits++;
                    selfKeys.Add(reference.ParentKey.Read(candidate));
                }
                // A row may refer to one of a later batch. The last batch looks up what is still missing.
                if (batch is { HasMore: true }) { missing = batch.TrackParents(constraint, selfKeys); }
                else if (batch is not null) { owed = batch.MissingParents(constraint); }
            }
            bool snapshotChecked = false;
            // Rows this statement replaces in the parent table can take a key away or bring one.
            bool settled = updates?.Holds(parent) != true;
            bool earlierRows = selfKeys is not null && (ownRows || batch?.Savepoint is not null);
            for (int index = 0; index < owed.Count + rows.Count; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                object?[] keys = index < owed.Count ? owed[index] : reference.ChildKey.Read(rows[index - owed.Count]);
                if (keys.HasNull())
                {
                    continue; // MATCH SIMPLE
                }

                if (selfKeys is not null) { statement.Metrics.SelfReferenceProbes++; }
                if (selfKeys?.Contains(keys) == true)
                {
                    continue;
                }

                if (!current && !snapshotChecked)
                {
                    // Only a real parent probe needs historical versions. ON CONFLICT
                    // under RC probes with refreshed visibility after arbitration waits.
                    if (_catalog.SnapshotPredatesReplacement(parent, foreignKeySnapshot ?? statement.Snapshot))
                    {
                        throw new SqlDefinitionChangedException(parent);
                    }
                    snapshotChecked = true;
                }

                var snapshot = current ? ConstraintCurrentSnapshot(statement) : foreignKeySnapshot ?? statement.Snapshot;
                if (settled && TryFindKeyRow(reference.ParentKey, keys, statement, snapshot, out SqlRowId? entry))
                {
                    if (entry is { } parentRow && deletions?.ContainsKey((parent.ObjectId, parentRow)) != true)
                    {
                        UseParent(parent, parentRow, statement, references, earlierRows, reference.ParentKey, keys);
                        continue;
                    }

                    if (missing is null) { throw Violation(table, constraint, keys); }
                    missing.Add(keys);
                    continue;
                }

                var matches = new List<(SqlRowId Row, object?[] Values)>(FinalConstraintRows(reference.ParentKey, keys,
                    statement, cancellationToken, deletions, updates, snapshot));
                if (matches.Count == 0)
                {
                    if (missing is null) { throw Violation(table, constraint, keys); }
                    missing.Add(keys);
                    continue;
                }

                foreach (var match in matches)
                {
                    // Pending parents are already exclusively owned by this statement.
                    // The planned name of a MERGE insert never names a stored row.
                    if (updates?.ContainsKey((parent.ObjectId, match.Row)) == true) { continue; }
                    UseParent(parent, match.Row, statement, references, earlierRows, reference.ParentKey, keys);
                }
            }
        }
    }

    // A parent row the statement keeps: it is locked later when the caller collects references, else checked now.
    private void UseParent(SqlCatalogTable parent, SqlRowId rowId, SqlStatementContext statement,
        List<SqlParentReference>? references, bool ownRows, SqlBoundConstraintKey key, object?[] values)
    {
        if (parent.ClusteredIndex is not null)
        {
            var reference = new SqlParentReference(parent, rowId, key, values);
            // A self reference into an earlier batch already belongs to this
            // transaction. Its insert made the entry in every unique tree.
            if (ownRows && TryFindLiveParent(reference, statement, out var version) &&
                version.Writer == statement.Transaction.Sequence) { return; }
            if (references is null) { CheckLockedParent(reference, statement); }
            else { references.Add(reference); }
            return;
        }
        // No other transaction can delete a row of an earlier batch before we end.
        if (ownRows && ReadVersionStamps(parent, rowId).Writer == statement.Transaction.Sequence) { return; }
        if (references is null)
        {
            // A visible parent deleted after this snapshot cannot authorize a new child.
            EnsureLatestVersion(parent, rowId, statement.Transaction.Sequence, mode: LockMode.Shared);
            return;
        }

        references.Add(new SqlParentReference(parent, rowId));
    }

    // SET DEFAULT rechecks the removed key after applying all substitutions. A default
    // equal to that key can leave the original reference intact (PostgreSQL ri_set).
    // In immediate mode the existing child-side validation already checks the defaults.
    private static bool CheckRemovedKey(SqlCatalogConstraint constraint, SqlCatalogReferentialAction action, SqlStatementContext statement)
        => action switch
        {
            SqlCatalogReferentialAction.NoAction => !statement.IsDeferred(constraint),
            SqlCatalogReferentialAction.SetDefault => statement.IsDeferred(constraint),
            _ => false,
        };

    private void ValidateParentUpdate(SqlCatalogTable table, object?[] oldValues, object?[] newValues,
        SqlStatementContext statement, CancellationToken cancellationToken,
        Dictionary<(ulong ObjectId, SqlRowId Row), SqlConstraintDelete>? deletions = null,
        SqlConstraintUpdates? updates = null, bool restrictOnly = false)
    {
        foreach (var reference in IncomingReferences(table, statement, cancellationToken))
        {
            var (child, constraint) = reference;
            if (restrictOnly && constraint.OnUpdate != SqlCatalogReferentialAction.Restrict) { continue; }
            // Keep ordinary parent validation's matching-key projection and comparison
            // policy. Only the stored-image predicate decides whether an action fires.
            var keys = reference.ParentKey.Read(oldValues);
            if (keys.HasNull()) { continue; }
            bool changed = false;
            for (int i = 0; i < keys.Length && !changed; i++)
            {
                changed = !ValuesEqual(newValues[reference.ParentKey.Ordinals[i]], keys[i], reference.ParentKey.Collations[i], statement.Metrics);
            }
            if (!ReferencedKeyChanged(reference.ParentKey, oldValues, newValues, statement.Metrics)) { continue; }
            if (constraint.OnUpdate == SqlCatalogReferentialAction.Restrict)
            {
                // Immediate RESTRICT observes existing children and never substitutes
                // another final parent (ri_triggers.c:897-904,945-955).
                if (HasRow(FindConstraintRows(reference.ChildKey, keys, statement,
                    cancellationToken, IncomingSnapshot(reference, statement), HeldSnapshot(reference, statement))))
                { throw Violation(child, constraint, keys); }
                continue;
            }
            if (restrictOnly || !CheckRemovedKey(constraint, constraint.OnUpdate, statement)) { continue; }
            // A different replacement may retain the old referenced key (a swap). Only
            // removing that key from the final parent state can orphan an incoming child.
            if (changed && updates is not null && HasPendingParent(reference.ParentKey, keys, updates, deletions, statement.Metrics, cancellationToken)) { continue; }
            if (changed && HasRow(FinalConstraintRows(reference.ChildKey, keys, statement, cancellationToken,
                deletions, updates, IncomingSnapshot(reference, statement), HeldSnapshot(reference, statement))))
            {
                throw Violation(child, constraint, keys);
            }
        }
    }

    /// <summary>
    /// Walks the cascade closure of one deleted row, locking as it descends: a row
    /// is exclusively locked before its child tables are read for incoming
    /// references, so the latest-state read only ever sees decided writers (see the
    /// referential-locking note above). The traversal deduplicates by row
    /// name, so a cyclic cascade graph deletes each row exactly once.
    /// </summary>
    /// <remarks>
    /// The walk is depth-first and pre-order: a row joins the deletion set, is
    /// locked and releases its own references before any row below it is read.
    /// It keeps its path in an explicit stack of <see cref="SqlCascadeFrame"/>s on
    /// the heap rather than recursing once per level, because the depth of a
    /// cascade is the data's, not the schema's: a self-referencing chain is as
    /// deep as it is long, and recursing through it overflowed the stack of the
    /// thread running the statement, which ends the process (#1164). Each frame
    /// holds exactly what a recursive call held, so the order rows are visited,
    /// locked and added to the deletion set is the recursion's.
    /// <para>
    /// A frame leaves the path as soon as it hands out the last matching row of
    /// its last cascading reference, before that row's subtree is walked: the
    /// recursive call had nothing left to do but pass over its restricting
    /// references and return once the subtree did. A self-referencing chain
    /// therefore walks with one frame on the path however long it is, whatever
    /// restricting references into its table follow the self-reference; the path
    /// grows only with the rows that still have matches, or cascading references,
    /// left to visit.
    /// </para>
    /// </remarks>
    private async Task CollectCascadeDeletesAsync(SqlCatalogTable table, SqlRowId rowId, object?[] values,
        Dictionary<(ulong ObjectId, SqlRowId Row), SqlConstraintDelete> deletions, HashSet<ulong> scannedTables,
        List<SqlParentReference> released, SqlStatementContext statement, CancellationToken cancellationToken,
        SqlConstraintUpdates? finalRows = null)
    {
        var root = await EnterCascadeRowAsync(table, rowId, values, arrivedBy: null, deletions, scannedTables, released,
            statement, cancellationToken, finalRows).ConfigureAwait(false);
        if (root is null)
        {
            return; // an earlier target's cascade already reached this row
        }

        var path = new Stack<SqlCascadeFrame>();
        path.Push(root);
        while (path.TryPeek(out var frame))
        {
            // Entering a row takes only its locks, which an uncontended grant does
            // not check for cancellation, and one lookup can hand out any number of
            // rows (a wide fan-out into a table with no cascading references does no
            // further lookup). Checking each step makes every step cancellable.
            cancellationToken.ThrowIfCancellationRequested();
            if (!TryNextCascadeRow(frame, deletions, statement, cancellationToken, out var edge, out var match, finalRows))
            {
                path.Pop(); // every row below this one is collected
                continue;
            }

            if (frame.IsComplete)
            {
                path.Pop(); // that was its last child row
            }

            var next = await EnterCascadeRowAsync(edge.Child, match.Row, match.Values, frame, deletions, scannedTables,
                released, statement, cancellationToken, finalRows).ConfigureAwait(false);
            if (next is not null)
            {
                path.Push(next);
            }
        }
    }

    /// <summary>
    /// Visits one row of a cascade: adds it to the deletion set, takes its
    /// exclusive lock, checks a child row against a snapshot fixed at the
    /// transaction's begin (<see cref="EnsureSnapshotSeesCascadeRow"/>), takes
    /// the intent locks on the tables around it the first time the walk reaches
    /// its table, and collects the references deleting it releases. Returns the
    /// frame that descends from it, or null when the row is already in the
    /// deletion set.
    /// </summary>
    private async ValueTask<SqlCascadeFrame?> EnterCascadeRowAsync(SqlCatalogTable table, SqlRowId rowId,
        object?[] values, SqlCascadeFrame? arrivedBy, Dictionary<(ulong ObjectId, SqlRowId Row), SqlConstraintDelete> deletions,
        HashSet<ulong> scannedTables, List<SqlParentReference> released, SqlStatementContext statement, CancellationToken cancellationToken,
        SqlConstraintUpdates? finalRows = null)
    {
        // Neither a stored row number nor a page location has the high bit
        // reserved for an unmaterialized MERGE proposal.
        var key = (table.ObjectId, rowId);
        object?[] stored = values;
        if (finalRows is not null && finalRows.TryGet(key, out var pending) && pending.OldValues.Length != 0) { stored = pending.OldValues; }
        if (!deletions.TryAdd(key, new(table, rowId, stored, values)))
        {
            return null;
        }

        if (statement.Metrics.DmlMemory(_definitions.StatementMemoryBudget) is { } memory)
        {
            memory.Retain(values);
            memory.Reserve(256); // deletion record, dictionary growth and cascade work
        }

        if (rowId.IsStored)
        { await AcquireRowWriteLocksAsync(statement, table, [rowId], cancellationToken, cascade: true).ConfigureAwait(false); }

        // A child row was found in latest state, which can be newer than a snapshot fixed at the
        // transaction's begin; a target of the statement itself was found through that snapshot.
        // A clustered row that the statement itself is about to change counts as it is.
        if (arrivedBy is not null && rowId.IsStored && (table.ClusteredIndex is null || finalRows?.TryGet(key, out _) != true))
        {
            CheckCascadeRow(arrivedBy.Incoming[arrivedBy.Reference], rowId, values, statement, "CASCADE",
                parent: arrivedBy.Values);
        }

        if (scannedTables.Add(table.ObjectId))
        {
            EnsureCurrentDefinition(table);
            await AcquireReferenceIntentLocksAsync(table, statement, cancellationToken, cascade: true).ConfigureAwait(false);
        }

        // Deleting the row releases every stored reference. Skip the arrival edge
        // only when its values are also the stored values: a pending MERGE update
        // may have moved the child to this parent from a different, unlocked one.
        if (rowId.IsStored)
        { CollectReleasedReferences(table, [stored], released, statement, cancellationToken,
            skip: ReferenceEquals(stored, values) ? arrivedBy?.Incoming[arrivedBy.Reference].Constraint : null); }

        // The incoming references are read after the row and its table are locked,
        // exactly where the recursive walk read them.
        var incoming = IncomingReferences(table, statement, cancellationToken);
        int lastCascade = incoming.Count - 1;
        while (lastCascade >= 0 && CascadeKeys(values, incoming[lastCascade]) is null)
        {
            lastCascade--;
        }

        return new SqlCascadeFrame(table, values, incoming, lastCascade);
    }

    // Checks a child row under its lock. A clustered row is read again, and "found" takes the values it has now.
    private void CheckCascadeRow(SqlBoundReference edge, SqlRowId row, object?[] found, SqlStatementContext statement,
        string action, bool updating = false, object?[]? parent = null, object?[]? keys = null)
    {
        var table = edge.Child;
        if (table.ClusteredIndex is not { } main)
        {
            EnsureSnapshotSeesCascadeRow(table, row, statement, action, updating);
            if (updating) { EnsureLatestVersion(table, row, statement.Transaction.Sequence, codeSerialization: true); }
            return;
        }

        // IncomingSnapshot can show an unfinished writer. If it rolled back,
        // the same key and number can now be an entirely different image.
        var key = RowKey(table, found);
        if (!MainTree(table, main).TryReadLive(key.Encoded.Span, row.Number, out var live))
        { throw VersionConflict(table, row, default, updating); }
        var values = DecodeClustered(table, _definitions.Get(table).GetIndex(main), row, key.Encoded.Span,
            live.Payload.Span, null, default);
        if (!MatchesConstraintKey(row, values, edge.ChildKey, keys ?? edge.ParentKey.Read(parent!), statement))
        { throw VersionConflict(table, row, live.Version.Writer, updating); }
        EnsureSnapshotSeesCascadeRow(table, row, statement, action, updating, live.Version.Writer);
        KeepChecked(statement, table, row, live);
        // One array for both reads: whoever holds the row sees the values it has now, and it counts once.
        var memory = statement.Metrics.DmlMemory(_definitions.StatementMemoryBudget);
        memory?.ReleaseCells(found);
        values.CopyTo(found, 0);
        memory?.Retain(found);
    }

    /// <summary>
    /// The transaction-snapshot crosscheck of a cascade (#1370). Under a snapshot fixed at the
    /// transaction's begin (<see cref="IsolationLevel.Snapshot"/> and
    /// <see cref="IsolationLevel.Serializable"/>), a child row the walk reached in latest state
    /// must be a version that snapshot sees. A version it does not see is a write the
    /// transaction never read. Usually its writer committed after the snapshot: the parent row's
    /// exclusive lock waited for every writer of a row referencing it, and an aborted writer's
    /// versions are undone before its locks release. The exception is a statement whose snapshot
    /// holds a parent version that a committed transaction has since replaced: child writers
    /// lock the replacement, not the version this statement locked, so the walk can reach a
    /// child whose writer is still in flight (the referential-locking note above). Either way
    /// deleting that version would overwrite a write the transaction never saw, so the statement
    /// fails with the retryable write-write conflict, first-updater-wins, before it writes
    /// anything.
    /// </summary>
    /// <remarks>
    /// <para>
    /// PostgreSQL makes the same decision. Its cascade runs with the latest snapshot and, in a
    /// REPEATABLE READ or SERIALIZABLE transaction, the transaction snapshot as a crosscheck
    /// (<c>src/backend/utils/adt/ri_triggers.c:1206-1211</c>, <c>:2810-2815</c>);
    /// <c>heap_delete</c> reports a row the crosscheck does not see as updated
    /// (<c>src/backend/access/heap/heapam.c:2970-2975</c>), and <c>ExecDelete</c> raises that as
    /// a serialization failure, "could not serialize access due to concurrent update"
    /// (<c>src/backend/executor/nodeModifyTable.c:1735-1738</c>). A child inserted after the
    /// snapshot fails the same way. Under <see cref="IsolationLevel.ReadCommitted"/> the
    /// statement reads through a snapshot of its own and the walk deletes the latest version, as
    /// PostgreSQL's read-committed cascade does.
    /// </para>
    /// <para>
    /// Until #1370 the walk deleted the newer version anyway and removed its index entries
    /// through the transaction's snapshot, which does not see it: the index delete matched
    /// nothing, and the deleted child's unique entry stayed live, so its key could never be
    /// inserted again.
    /// </para>
    /// <para>
    /// The walk found the version before it held the row's lock, and a version whose writer was
    /// in flight can be gone by the time the check reads it: the writer rolled back and its undo
    /// deleted the version, or the writer's statement failed and its bracket restored the page
    /// without it. The snapshot never saw such a version either, so the statement fails with the
    /// same conflict. Until the #1390 stress probe found it, the check read the slot with
    /// <c>ReadRow</c>, which throws for a deleted or reverted slot, and the statement failed with
    /// the storage's exception instead: <c>SlottedPageException</c> for a deleted slot,
    /// <c>ArgumentOutOfRangeException</c> for a slot past the restored page's last, or
    /// <c>StorageIOException</c> ("Page N is not allocated") when the undo emptied the page and
    /// freed it. <c>SqlRowVersions.TryRead</c> reports all three as a record that is gone. The race is rare
    /// under the probe's workload (one <c>SlottedPageException</c> in its early runs, none in six
    /// minutes of later ones), so <c>SqlLockWaitTests</c> builds it step by step.
    /// </para>
    /// </remarks>
    /// <param name="table">The child row's table.</param>
    /// <param name="rowId">The child row, exclusively locked by the statement.</param>
    /// <param name="statement">The executing statement.</param>
    /// <param name="action">The referential action named by a snapshot conflict.</param>
    /// <param name="updating">Whether to name ON UPDATE and retain the coded serialization failure.</param>
    /// <param name="current">The locked main entry writer for a clustered row.</param>
    /// <exception cref="TransactionAbortedException">The transaction's snapshot does not see the child version's writer, or the version is gone.</exception>
    /// <exception cref="StorageCorruptionException">The slot holds a record too short for its version stamps (#1362).</exception>
    private void EnsureSnapshotSeesCascadeRow(SqlCatalogTable table, SqlRowId rowId, SqlStatementContext statement,
        string action = "CASCADE", bool updating = false, TransactionSequence? current = null)
    {
        if (statement.Transaction.IsolationLevel == IsolationLevel.ReadCommitted)
        {
            return;
        }

        statement.Metrics.RecordRowRead();
        TransactionSequence writer;
        if (current.HasValue) { writer = current.Value; }
        else if (!SqlRowVersions.TryRead(_storage, table, rowId, out var record))
        {
            var conflict = new SqlWriteConflictException(
                string.Format(System.Globalization.CultureInfo.CurrentCulture, updating ? _updateActionRowUnavailable : _errorEnsureSnapshotSeesCascadeRowFailure, table.Schema, table.Name, action));
            if (updating) { throw SqlExecutionException.SerializationFailure(conflict); }
            throw conflict;
        }
        else { (writer, _) = SqlRowVersions.ReadStamps(table, rowId, record.Span); }
        if (!statement.Snapshot.IsVisible(writer))
        {
            var conflict = new SqlWriteConflictException(
                string.Format(System.Globalization.CultureInfo.CurrentCulture, updating ? _updateActionSnapshotConflict : _errorEnsureSnapshotSeesCascadeRowFailure3, table.Schema, table.Name, action, writer),
                (table, rowId));
            if (updating) { throw SqlExecutionException.SerializationFailure(conflict); }
            throw conflict;
        }
    }

    /// <summary>
    /// Returns the key a row's children are found by through one incoming
    /// reference, or null when deleting the row cascades nothing through it: the
    /// reference is <c>ON DELETE RESTRICT</c> (checked against the whole deletion
    /// set once the walk is done), or the row's key has a null component and so
    /// matches no child (MATCH SIMPLE).
    /// </summary>
    private static object?[]? CascadeKeys(object?[] values, SqlBoundReference reference)
    {
        if (reference.Constraint.OnDelete != SqlCatalogReferentialAction.Cascade)
        {
            return null;
        }

        var keys = reference.ParentKey.Read(values);
        return keys.HasNull() ? null : keys;
    }

    /// <summary>
    /// Advances a frame to the next child row its deletion cascades to: the next
    /// match of the current incoming reference that is not already in the deletion
    /// set, reading the next cascading reference's matches when the current one is
    /// exhausted. Returns false when the frame has no more rows to descend into.
    /// </summary>
    /// <remarks>
    /// A reference's matches are read when the walk reaches that reference, after
    /// every row below the previous reference has been collected, and are
    /// materialized: the walk awaits lock acquisitions between them, and the
    /// storage iterator must not stay open across those awaits. The deletion-set
    /// check is made per match, as late as possible, so a row an earlier sibling's
    /// cascade already reached is skipped rather than visited twice.
    /// </remarks>
    private bool TryNextCascadeRow(SqlCascadeFrame frame, Dictionary<(ulong ObjectId, SqlRowId Row), SqlConstraintDelete> deletions,
        SqlStatementContext statement, CancellationToken cancellationToken,
        out SqlBoundReference edge,
        out (SqlRowId Row, object?[] Values) match, SqlConstraintUpdates? finalRows = null)
    {
        while (true)
        {
            if (frame.Matches is { } matches)
            {
                edge = frame.Incoming[frame.Reference];
                while (frame.Match < matches.Count)
                {
                    match = matches[frame.Match++];
                    if (!deletions.ContainsKey((edge.Child.ObjectId, match.Row)))
                    {
                        if (frame.Match == matches.Count)
                        {
                            frame.Matches = null; // the last match: let the list go before its subtree is walked
                        }

                        return true;
                    }
                }

                frame.Matches = null;
            }

            if (++frame.Reference >= frame.Incoming.Count)
            {
                edge = null!;
                match = default;
                return false;
            }

            var reference = frame.Incoming[frame.Reference];
            if (CascadeKeys(frame.Values, reference) is not { } keys)
            {
                continue;
            }

            frame.Matches = CollectConstraintMatches(finalRows is null
                ? FindConstraintRows(reference.ChildKey, keys, statement, cancellationToken, IncomingSnapshot(reference, statement), HeldSnapshot(reference, statement))
                : FinalConstraintRows(reference.ChildKey, keys, statement, cancellationToken, deletions, finalRows, IncomingSnapshot(reference, statement), HeldSnapshot(reference, statement)), statement);
            frame.Match = 0;
        }
    }

    private void ValidateRestrictedDeletes(Dictionary<(ulong ObjectId, SqlRowId Row), SqlConstraintDelete> deletions,
        SqlConstraintUpdates updates, SqlStatementContext statement, CancellationToken cancellationToken)
    {
        // Validate against the complete deletion set so physical row order and
        // constraint declaration order cannot change the outcome of one statement.
        // Every row in the set is already exclusively locked by the cascade walk,
        // which is what makes the latest-state child reads below sound.
        foreach (var deletion in deletions.Values)
        {
            foreach (var reference in IncomingReferences(deletion.Table, statement, cancellationToken))
            {
                var (child, constraint) = reference;
                if (constraint.OnDelete != SqlCatalogReferentialAction.Restrict && !CheckRemovedKey(constraint, constraint.OnDelete, statement))
                {
                    continue;
                }
                var keys = reference.ParentKey.Read(deletion.EffectiveValues ?? deletion.Values);
                if (keys.HasNull())
                {
                    continue;
                }
                // NO ACTION permits a replacement parent key in this statement. RESTRICT
                // retains its immediate referenced-row refusal (ri_triggers.c:944-959).
                if (constraint.OnDelete != SqlCatalogReferentialAction.Restrict &&
                    HasRow(FinalConstraintRows(reference.ParentKey, keys, statement, cancellationToken,
                        deletions, updates, IncomingSnapshot(reference, statement)))) { continue; }
                if (HasRow(FinalConstraintRows(reference.ChildKey, keys, statement, cancellationToken,
                    deletions, updates, IncomingSnapshot(reference, statement), HeldSnapshot(reference, statement))))
                {
                    // The children of a row that another transaction replaced can belong to its new version,
                    // and on record pages a child can be the new version of a row that this statement deletes.
                    foreach (var row in deletions.Values)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        if (row.Row.IsStored) { EnsureWriteVersion(row.Table, row.Row, row.Values, statement); }
                    }
                    throw Violation(child, constraint, keys);
                }
            }
        }
    }

    /// <summary>
    /// Completes the deletion set's phase-one locks: the row locks are same-owner
    /// re-grants (the cascade walk took them as it descended, so they complete
    /// synchronously) and the unique-index key locks follow them, preserving the
    /// rows-before-keys class ordering of the lock-ordering rule.
    /// </summary>
    private async Task LockConstraintDeletesAsync(IEnumerable<SqlConstraintDelete> deletions, SqlStatementContext statement, CancellationToken cancellationToken)
    {
        var tables = new SortedDictionary<ulong, List<SqlConstraintDelete>>();
        foreach (var deletion in deletions)
        {
            if (!tables.TryGetValue(deletion.Table.ObjectId, out var rows)) { tables.Add(deletion.Table.ObjectId, rows = []); }
            rows.Add(deletion);
        }
        foreach (var (objectId, rows) in tables)
        {
            await AcquireRowWriteLocksAsync(statement, rows[0].Table, rows.ConvertAll(row => row.Row), cancellationToken, cascade: true).ConfigureAwait(false);
            var hashes = new List<ulong>();
            var indexes = GetLiveIndexes(rows[0].Table, statement);
            foreach (var row in rows)
            {
                CollectUniqueKeyHashes(indexes, row.Table, row.Values, hashes, cancellationToken);
            }

            await AcquireUniqueKeyLocksAsync(statement, objectId, hashes, cancellationToken, cascade: true).ConfigureAwait(false);
        }
    }

    private void ValidateReferenceTypes(SqlCatalogColumn source, SqlCatalogColumn target, string name)
    {
        // A key of an ENUM holds the position of a label, so the labels of two types cannot be told apart by it.
        if (source.Type.Type != target.Type.Type || source.Type.ElementType?.Type != target.Type.ElementType?.Type ||
            !string.Equals(source.Enum?.Name, target.Enum?.Name, StringComparison.OrdinalIgnoreCase))
        {
            throw new SqlExecutionException(SqlExecutionException.DatatypeMismatchCode,
                string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.ForeignKeyColumnTypes, name));
        }
        if ((source.Type.ElementType ?? source.Type).Type is DatabaseType.String or DatabaseType.Character &&
            (source.Collation ?? _catalog.DefaultCollation) != (target.Collation ?? _catalog.DefaultCollation))
        {
            throw new SqlExecutionException(SqlExecutionException.CollationMismatchCode,
                string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.ForeignKeyColumnCollations, name));
        }
    }

    /// <summary>
    /// Accepts a CHECK predicate a DDL statement declares: every column and collation must
    /// resolve, the predicate must be a deterministic Boolean row expression the evaluator can
    /// run, and it must pass the declaration rules. Casts are restricted to array expressions,
    /// signs require numeric operands and functions must be <see cref="SqlFunctionVolatility.Immutable"/>.
    /// </summary>
    /// <param name="expression">The declared predicate.</param>
    /// <param name="table">The table version the predicate constrains.</param>
    /// <param name="defaultCollation">The database default collation.</param>
    /// <param name="functions">The engine's function catalog and the database.</param>
    /// <param name="bindingContext">Whether the named slots are table columns or domain VALUE.</param>
    /// <returns>The resolved identities of its function calls, in expression preorder.</returns>
    /// <exception cref="DatabaseException">The predicate does not bind or is not a valid CHECK.</exception>
    internal static IReadOnlyList<string> ValidateCheck(SqlExpression expression, SqlCatalogTable table, Collation defaultCollation,
        SqlFunctionEnvironment functions, SqlBindingContext bindingContext = SqlBindingContext.Table)
    {
        var scope = new SqlExpressionEvaluator(table.Columns, null, defaultCollation: defaultCollation, functions: functions,
            bindingContext: bindingContext, foldConstants: false);
        SqlPlanner.ValidateExpression(expression, scope);
        _ = scope.BindPredicate(expression);
        new SqlCheckSyntax(table, scope, declaring: true).Validate(expression, requireBoolean: true);
        return SqlDefinitionBinder.FunctionCalls(expression, scope);
    }

    /// <summary>
    /// Binds a CHECK predicate the catalog persisted to a table version: every column and
    /// collation must resolve, and the predicate must be a Boolean row expression the evaluator
    /// can run, and every recorded call must still be Immutable. Other declaration rules
    /// <see cref="ValidateCheck"/> adds are not applied again: the
    /// engine that stored the predicate accepted it, and a later engine tightening what DDL
    /// accepts must not make an existing database refuse to open.
    /// </summary>
    /// <param name="expression">The persisted predicate, parsed.</param>
    /// <param name="table">The table version the predicate constrains.</param>
    /// <param name="defaultCollation">The database default collation.</param>
    /// <param name="functions">The engine's function catalog and the database.</param>
    /// <param name="functionCalls">The persisted calls' exact normalized identities in preorder.</param>
    /// <param name="retyping">Whether ALTER TYPE must validate changed operand types.</param>
    /// <param name="previous">The original definition, used to identify changed operand types.</param>
    /// <returns>
    /// The predicate compiled to the bound tree every write to the table version evaluates: its
    /// columns as ordinals of the version's rows, its calls bound to their functions and each
    /// comparison's collation fixed, once per table version.
    /// </returns>
    /// <exception cref="DatabaseException">The predicate cannot be evaluated against the table's rows.</exception>
    internal static SqlBoundExpression BindPersistedCheck(SqlExpression expression, SqlCatalogTable table, Collation defaultCollation,
        SqlFunctionEnvironment functions, IReadOnlyList<string> functionCalls, CancellationToken cancellationToken, bool retyping = false,
        SqlCatalogTable? previous = null)
    {
        var scope = new SqlExpressionEvaluator(table.Columns, null, defaultCollation: defaultCollation, functions: functions, cancellationToken: cancellationToken);
        var previousScope = previous is null ? null : new SqlExpressionEvaluator(previous.Columns, null,
            defaultCollation: defaultCollation, functions: functions, cancellationToken: cancellationToken);
        return BindPersistedCheck(expression, table, scope, functionCalls, retyping, previousScope);
    }

    internal static SqlBoundExpression BindPersistedCheck(SqlExpression expression, SqlCatalogTable table,
        SqlExpressionEvaluator scope, IReadOnlyList<string> functionCalls, bool retyping = false,
        SqlExpressionEvaluator? previousScope = null)
    {
        SqlDefinitionBinder.PinCalls(expression, scope, functionCalls);
        SqlPersistedExpression.Bind(expression, scope);
        if (previousScope is not null) { SqlDefinitionBinder.PinCalls(expression, previousScope, functionCalls); }
        new SqlCheckSyntax(table, scope, declaring: false, retyping: retyping, previousScope: previousScope).Validate(expression, requireBoolean: true);
        return scope.BindPredicate(expression);
    }

    internal static void ValidatePersistedPredicate(SqlExpression expression, SqlCatalogTable table, SqlExpressionEvaluator scope)
        => new SqlCheckSyntax(table, scope, declaring: false).Validate(expression, requireBoolean: true);

    private static string ConstraintName(SqlCatalogTable table, SqlConstraintDefinition definition, int ordinal)
        => SqlConstraintDeclaration.Name(table.Name, definition, ordinal);

    private IReadOnlyList<SqlCatalogConstraint> BindConstraints(SqlCatalogTable table, IReadOnlyList<SqlConstraintDefinition> definitions,
        SortedDictionary<ulong, SqlCatalogTable>? parents = null)
    {
        var result = new List<SqlCatalogConstraint>();
        var names = new HashSet<string>(table.Constraints.Select(c => c.Name), StringComparer.OrdinalIgnoreCase);
        foreach (var index in _catalog.GetIndexes(table.ObjectId))
        {
            names.Add(index.Name);
        }

        bool hasPrimaryKeyDeclaration = false;
        for (int i = 0; i < definitions.Count; i++)
        {
            var definition = definitions[i];
            string name = ConstraintName(table, definition, i);
            if (definition.Kind == SqlConstraintKind.PrimaryKey)
            {
                if (hasPrimaryKeyDeclaration) { throw SqlConstraintDeclaration.MultiplePrimaryKeys(table.Name, name); }
                hasPrimaryKeyDeclaration = true;
            }
            SqlConstraintDeclaration.ValidateColumns(definition, name);
            if (!names.Add(name))
            {
                throw new SqlExecutionException(SqlExecutionException.DuplicateObjectCode, string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.ConstraintNameExists, name, table.Name));
            }

            foreach (string column in definition.Columns)
            {
                int ordinal = FindColumnOrdinal(table, column);
                if (definition.Kind != SqlConstraintKind.Check)
                {
                    SqlPlanner.RequireStoredKey(table.Columns[ordinal]);
                    SqlSpatial.RequireComparable(table.Columns[ordinal].Type.Type);
                }
            }

            if (definition.Kind is SqlConstraintKind.Unique or SqlConstraintKind.PrimaryKey)
            {
                continue;
            }

            if (definition.Kind == SqlConstraintKind.Check)
            {
                var expression = definition.CheckExpression
                    ?? throw new SqlExecutionException(SqlExecutionException.InvalidDefinitionCode, ErrorMessages.CheckPredicateRequired);
                var calls = ValidateCheck(expression, table, _catalog.DefaultCollation, _definitions.Functions);

                // The catalog stores the canonical text of the parsed predicate, not the text as
                // written: no spelling, and no leniency an older parser had for it, reaches
                // storage, and the text is proven to reload to this tree before it is kept.
                string canonical = SqlPersistedExpression.Canonicalize(expression,
                    $"CHECK constraint '{name}' on table '{table.Schema}.{table.Name}'");
                result.Add(new SqlCatalogConstraint(name, SqlCatalogConstraintKind.Check, definition.Columns,
                    checkExpression: canonical, checkFunctionCalls: calls));
                continue;
            }
            var referenced = definition.ReferencedTable!;
            string schema = referenced.SchemaName ?? table.Schema;
            bool self = string.Equals(schema, table.Schema, StringComparison.OrdinalIgnoreCase) && string.Equals(referenced.TableName, table.Name, StringComparison.OrdinalIgnoreCase);
            SqlCatalogTable parent;
            if (self)
            {
                parent = table;
            }
            else if (!_catalog.TryGetTable(schema, referenced.TableName, out parent!))
            {
                throw new SqlExecutionException(SqlExecutionException.UndefinedTableCode, string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.ForeignKeyTableMissing, schema, referenced.TableName));
            }
            // Preserve the first binding's exact identity, even if the name disappears
            // before lock acquisition starts. Self-references already hold the target lock.
            if (!self) { parents?.TryAdd(parent.ObjectId, parent); }

            if (definition.Columns.Count != definition.ReferencedColumns.Count || definition.Columns.Count == 0)
            {
                throw new SqlExecutionException(SqlExecutionException.InvalidForeignKeyCode, string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.ForeignKeyColumnCount, name));
            }

            for (int column = 0; column < definition.Columns.Count; column++)
            {
                int childOrdinal = FindColumnOrdinal(table, definition.Columns[column]);
                if (table.Columns[childOrdinal].Generation is not null &&
                    (definition.OnDelete is SqlReferentialAction.SetNull or SqlReferentialAction.SetDefault ||
                     definition.OnUpdate is SqlReferentialAction.Cascade or SqlReferentialAction.SetNull or SqlReferentialAction.SetDefault))
                {
                    throw new SqlExecutionException(SqlExecutionException.InvalidForeignKeyCode, string.Format(
                        System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.GeneratedReference, name, definition.Columns[column]));
                }
                int parentOrdinal = FindColumnOrdinal(parent, definition.ReferencedColumns[column]);
                SqlPlanner.RequireStoredKey(parent.Columns[parentOrdinal]);
                ValidateReferenceTypes(table.Columns[childOrdinal], parent.Columns[parentOrdinal], name);
            }
            bool unique = (self && SameConstraintColumns(parent.PrimaryKeyColumns, definition.ReferencedColumns)) ||
                _catalog.GetIndexes(parent.ObjectId).Any(index => index.IsUnique && index.Predicate is null && SameConstraintColumns(index.ColumnNames, definition.ReferencedColumns)) ||
                (self && definitions.Any(d => d.Kind is SqlConstraintKind.Unique or SqlConstraintKind.PrimaryKey && SameConstraintColumns(d.Columns, definition.ReferencedColumns)));
            if (!unique)
            {
                throw new SqlExecutionException(SqlExecutionException.InvalidForeignKeyCode, string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.ForeignKeyUniqueRequired, name));
            }

            result.Add(new SqlCatalogConstraint(name, SqlCatalogConstraintKind.Reference, definition.Columns,
                definition.IsDeferrable, definition.InitiallyDeferred, schema, referenced.TableName,
                definition.ReferencedColumns, onDelete: definition.OnDelete switch
                {
                    SqlReferentialAction.Restrict => SqlCatalogReferentialAction.Restrict,
                    SqlReferentialAction.Cascade => SqlCatalogReferentialAction.Cascade,
                    SqlReferentialAction.NoAction => SqlCatalogReferentialAction.NoAction,
                    SqlReferentialAction.SetNull => SqlCatalogReferentialAction.SetNull,
                    SqlReferentialAction.SetDefault => SqlCatalogReferentialAction.SetDefault,
                    _ => throw new SqlExecutionException(SqlExecutionException.InternalErrorCode, ErrorMessages.DeleteActionUnknown),
                }, onUpdate: definition.OnUpdate switch
                {
                    SqlReferentialAction.Restrict => SqlCatalogReferentialAction.Restrict,
                    SqlReferentialAction.Cascade => SqlCatalogReferentialAction.Cascade,
                    SqlReferentialAction.NoAction => SqlCatalogReferentialAction.NoAction,
                    SqlReferentialAction.SetNull => SqlCatalogReferentialAction.SetNull,
                    SqlReferentialAction.SetDefault => SqlCatalogReferentialAction.SetDefault,
                    _ => throw new SqlExecutionException(SqlExecutionException.InternalErrorCode, ErrorMessages.DeleteActionUnknown),
                }));
        }
        return result;
    }

    /// <summary>
    /// Checks the shape of a CHECK predicate in one pass that visits every node exactly once, so
    /// its cost is linear in the size of the predicate however deeply AND, OR, NOT, COALESCE and
    /// CASE nest. (Walking a Boolean operand once as a plain child and again as a Boolean one
    /// doubled the work at every AND/OR level: a 24-term AND took seconds, and binding at open
    /// ran it for every such table.)
    /// </summary>
    /// <remarks>
    /// A call must resolve to a scalar function of the engine's catalog, or be <c>COALESCE</c>; an
    /// aggregate, or a name outside the catalog, cannot be evaluated against one row. When DDL
    /// declares the predicate, the function must also be <see cref="SqlFunctionVolatility.Immutable"/>
    /// (owner decision 64); a stored predicate is not held to it again, so a function whose
    /// registration changed does not stop its database from opening.
    /// </remarks>
    [global::System.Diagnostics.DebuggerDisplay("SqlCheckSyntax")]
    [global::System.Diagnostics.DebuggerTypeProxy(typeof(global::Assimalign.Cohesion.Database.Sql.Internal.SqlPlanExecutor.SqlCheckSyntax.DebugView))]
    private sealed class SqlCheckSyntax
    {
        private readonly SqlCatalogTable _table;
        private readonly SqlExpressionEvaluator _scope;
        private readonly bool _declaring;
        private readonly bool _retyping;
        private readonly SqlExpressionEvaluator? _previousScope;

        /// <summary>Initializes the check of one predicate.</summary>
        /// <param name="table">The table version the predicate constrains.</param>
        /// <param name="scope">The scope its calls resolve in.</param>
        /// <param name="declaring">
        /// <see langword="true"/> when DDL accepts the predicate, which also applies the declaration
        /// rules against casts and functions that are not immutable; <see langword="false"/> when
        /// the catalog's persisted predicate binds.
        /// </param>
        /// <param name="retyping">Whether to revalidate operand types for ALTER COLUMN TYPE.</param>
        /// <param name="previousScope">The original operand types, when retyping an existing definition.</param>
        internal SqlCheckSyntax(SqlCatalogTable table, SqlExpressionEvaluator scope, bool declaring, bool retyping = false,
            SqlExpressionEvaluator? previousScope = null)
        {
            _table = table;
            _scope = scope;
            _declaring = declaring;
            _retyping = retyping;
            _previousScope = previousScope;
        }

        /// <summary>Checks one node.</summary>
        /// <param name="expression">The node to check.</param>
        /// <param name="requireBoolean">Whether the node's position requires a Boolean value.</param>
        /// <param name="element">Whether the expression supplies an array constructor element.</param>
        /// <exception cref="DatabaseException">The node breaks a CHECK rule.</exception>
        internal void Validate(SqlExpression expression, bool requireBoolean, bool element = false)
        {
            RuntimeHelpers.EnsureSufficientExecutionStack();
            if (expression is SqlParameterExpression or SqlSubqueryExpression or SqlExistsExpression or SqlStarExpression
                or SqlInExpression { Subquery: not null } || (_declaring &&
                    expression is SqlCastExpression cast && cast.TargetTypeInfo?.ElementType is null &&
                    !SqlSpatialModifier.IsSpatial(cast.TargetTypeInfo?.Type ?? DatabaseType.Null) &&
                    _scope.StaticTypeOf(cast.Operand) is not (DatabaseType.Array or DatabaseType.Geometry or DatabaseType.Geography) &&
                    cast.Operand is not SqlArraySubscriptExpression &&
                    !(element && cast.TargetTypeInfo is not null)))
            {
                throw new SqlExecutionException(expression is SqlSubqueryExpression or SqlExistsExpression or SqlInExpression { Subquery: not null }
                    ? SqlExecutionException.UnsupportedCode : SqlExecutionException.InvalidDefinitionCode, ErrorMessages.CheckExpressionInvalid);
            }

            if (expression is SqlColumnReferenceExpression { TableAlias: not null } qualifiedColumn &&
                (!string.Equals(qualifiedColumn.TableAlias, _table.Name, StringComparison.OrdinalIgnoreCase) ||
                 qualifiedColumn.SchemaName is not null && !string.Equals(qualifiedColumn.SchemaName, _table.Schema, StringComparison.OrdinalIgnoreCase)))
            {
                string name = string.Join('.', new[] { qualifiedColumn.SchemaName, qualifiedColumn.TableAlias, qualifiedColumn.ColumnName }.Where(part => part is not null));
                throw new SqlPlanningException("CS01015", string.Format(System.Globalization.CultureInfo.CurrentCulture,
                    ErrorMessages.MissingFromClauseEntry, name), qualifiedColumn.Location);
            }

            // A call's arguments were matched against its overloads when the statement was planned
            // (DDL) or the persisted predicate was bound (open); here only its function is checked.
            var called = expression is SqlFunctionCallExpression function ? CheckFunction(_scope, function) : null;

            // Each child is visited once, with the requirement its position puts on it: the operands
            // of AND, OR and NOT are Boolean, and so are COALESCE's arguments and a CASE's results
            // (and a searched CASE's conditions) when the call or CASE itself must be Boolean.
            switch (expression)
            {
                case SqlLogicalExpression logical:
                    // Every term of an AND/OR chain at one level, however long the chain (#1151).
                    foreach (var term in logical.Operands)
                    {
                        Validate(term, requireBoolean: true);
                    }
                    break;
                case SqlUnaryExpression { Operator: SqlUnaryOperator.Not } negation:
                    Validate(negation.Operand, requireBoolean: true);
                    break;
                case SqlFunctionCallExpression call:
                    bool booleanArguments = requireBoolean && called is null;
                    foreach (var argument in call.Arguments)
                    {
                        Validate(argument, booleanArguments);
                    }
                    break;
                case SqlCaseExpression caseExpression:
                    if (caseExpression.Input is not null)
                    {
                        Validate(caseExpression.Input, requireBoolean: false);
                    }
                    foreach (var branch in caseExpression.WhenClauses)
                    {
                        Validate(branch.Condition, requireBoolean && caseExpression.Input is null);
                        Validate(branch.Result, requireBoolean);
                    }
                    if (caseExpression.ElseResult is not null)
                    {
                        Validate(caseExpression.ElseResult, requireBoolean);
                    }
                    break;
                default:
                    foreach (var child in SqlPlanner.Children(expression))
                    {
                        Validate(child, requireBoolean: false, element: expression is SqlArrayExpression);
                    }
                    break;
            }

            CheckApplicationResults(expression);
            if (!requireBoolean)
            {
                return;
            }
            bool boolean = expression switch
            {
                SqlLogicalExpression => true,
                SqlBinaryExpression binary => SqlBoundRegex.IsOperator(binary.Operator) || SqlJsonbOperators.IsContainmentOrExistence(binary.Operator)
                    || binary.Operator == SqlBinaryOperator.DoubleAmpersand && _scope.StaticTypeOf(binary) == DatabaseType.Boolean
                    || binary.Operator is SqlBinaryOperator.TextMatch or SqlBinaryOperator.Equal or SqlBinaryOperator.NotEqual or SqlBinaryOperator.LessThan
                        or SqlBinaryOperator.GreaterThan or SqlBinaryOperator.LessOrEqual or SqlBinaryOperator.GreaterOrEqual,
                SqlUnaryExpression unary => unary.Operator == SqlUnaryOperator.Not,
                SqlDistinctExpression or SqlBooleanTestExpression or SqlIsJsonExpression or SqlIsNullExpression or SqlBetweenExpression or SqlInExpression or SqlLikeExpression
                    or SqlQuantifiedArrayComparisonExpression => true,
                SqlArraySubscriptExpression subscript => _scope.StaticTypeOf(subscript) == DatabaseType.Boolean,
                SqlCastExpression conversion => conversion.TargetTypeInfo?.Type == DatabaseType.Boolean,
                SqlLiteralExpression literal => literal.LiteralType is SqlLiteralType.Boolean or SqlLiteralType.Null
                    || SqlExpressionEvaluator.TryBooleanLiteral(literal, out _),
                SqlColumnReferenceExpression column => _table.Columns[FindColumnOrdinal(_table, column.ColumnName)].Type.Type == DatabaseType.Boolean,
                // COALESCE over Boolean arguments, or a function declared to return BOOLEAN.
                SqlFunctionCallExpression => called is null || called.ReturnType.Storage.Type == DatabaseType.Boolean,
                SqlCaseExpression => true,
                SqlJsonFunctionExpression json => _scope.JsonReturning(json).Storage.Type == DatabaseType.Boolean,
                _ => false,
            };
            if (!boolean)
            {
                if (!_declaring && expression is SqlFunctionCallExpression call && called is not null && !SqlStandardLibrary.Contains(called))
                {
                    throw new SqlFunctionResultMismatchException(call, ResultName(call, called), "BOOLEAN");
                }

                throw SqlEvaluationException.BooleanRequired("CHECK", SqlType.NameOf(_scope.StaticTypeOf(expression))).At(expression.Location);
            }
        }

        /// <summary>
        /// Checks that an application function's result fits where the predicate uses it: an
        /// operand of a comparison, <c>BETWEEN</c> or <c>IN</c> list of a type its other operand
        /// compares with, and arithmetic operands accepted by the numeric/temporal planner rules. The evaluator would refuse
        /// either on every row the call returns a value for. Calls of the standard library, and
        /// operands whose type the plan cannot tell, are not checked, so no predicate DDL accepted
        /// before is refused.
        /// </summary>
        /// <exception cref="SqlFunctionResultMismatchException">An application function's result does not fit.</exception>
        internal void CheckApplicationResults(SqlExpression expression)
        {
            switch (expression)
            {
                case SqlBinaryExpression binary when binary.Operator is SqlBinaryOperator.Equal or SqlBinaryOperator.NotEqual
                    or SqlBinaryOperator.LessThan or SqlBinaryOperator.GreaterThan or SqlBinaryOperator.LessOrEqual or SqlBinaryOperator.GreaterOrEqual:
                    CheckComparable(binary.Left, binary.Right);
                    break;
                case SqlBinaryExpression binary when binary.Operator is SqlBinaryOperator.Add or SqlBinaryOperator.Subtract
                    or SqlBinaryOperator.Multiply or SqlBinaryOperator.Divide or SqlBinaryOperator.Modulo:
                    if (_retyping && !TypeChanged(binary.Left) && !TypeChanged(binary.Right)) { break; }
                    SqlPlanner.ValidateTemporalArithmetic(binary, _scope);
                    var leftType = _scope.StaticTypeOf(binary.Left);
                    var rightType = _scope.StaticTypeOf(binary.Right);
                    if (!SqlTemporalArithmetic.IsTemporal(leftType) && !SqlTemporalArithmetic.IsTemporal(rightType))
                    {
                        CheckNumber(binary.Left);
                        CheckNumber(binary.Right);
                    }
                    break;
                case SqlDistinctExpression distinct:
                    CheckComparable(distinct.Left, distinct.Right);
                    break;
                case SqlBetweenExpression between:
                    CheckComparable(between.Operand, between.Low);
                    CheckComparable(between.Operand, between.High);
                    break;
                case SqlInExpression { Values: { } values } list:
                    foreach (var value in values)
                    {
                        CheckComparable(list.Operand, value);
                    }
                    break;
                case SqlCaseExpression { Input: { } input } conditional when _retyping:
                    foreach (var branch in conditional.WhenClauses) { CheckComparable(input, branch.Condition); }
                    break;
                case SqlUnaryExpression { Operator: SqlUnaryOperator.Negate or SqlUnaryOperator.Plus } unary when _retyping:
                    if (unary.Operator != SqlUnaryOperator.Negate || _scope.StaticTypeOf(unary.Operand) != DatabaseType.TimeSpan)
                    { CheckNumber(unary.Operand); }
                    break;
            }
        }

        // LIKE accepts every SQL storage type through the evaluator's LikeText conversion.
        // Its normal binder already checks constant patterns and escape lengths.
        private bool TypeChanged(SqlExpression expression)
            => _retyping && (_previousScope is null || _scope.StaticTypeOf(expression) != _previousScope.StaticTypeOf(expression));

        private void CheckComparable(SqlExpression left, SqlExpression right)
        {
            if (_retyping && !TypeChanged(left) && !TypeChanged(right)) { return; }
            var (leftCall, leftType) = Operand(left);
            var (rightCall, rightType) = Operand(right);
            if (!_retyping && leftCall is null && rightCall is null || leftType == DatabaseType.Null || rightType == DatabaseType.Null ||
                Comparable(leftType, rightType))
            {
                return;
            }

            if (_retyping)
            {
                throw new SqlExecutionException(SqlExecutionException.DatatypeMismatchCode,
                    string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.ValuesNotComparable, leftType, rightType, ""));
            }

            var (call, type, other) = leftCall is not null ? (leftCall, leftType, rightType) : (rightCall!, rightType, leftType);
            throw new SqlFunctionResultMismatchException(call, SqlType.NameOf(type), $"a value that compares with {SqlType.NameOf(other)}");

            // The value order's own rule (SqlValueComparer): the same type, two numbers or two character
            // types. JSON is read as text and JSONB has its own structural order.
            static bool Comparable(DatabaseType first, DatabaseType second)
            {
                first = first switch { DatabaseType.Character or DatabaseType.Json => DatabaseType.String, _ => first };
                second = second switch { DatabaseType.Character or DatabaseType.Json => DatabaseType.String, _ => second };
                return first == second || IsNumber(first) && IsNumber(second) || SqlTemporalArithmetic.IsCalendar(first) && SqlTemporalArithmetic.IsCalendar(second);
            }
        }

        private void CheckNumber(SqlExpression operand)
        {
            if (_retyping && !TypeChanged(operand)) { return; }
            var (call, type) = Operand(operand);
            if (_retyping && type != DatabaseType.Null && !IsNumber(type))
            {
                throw SqlEvaluationException.InvalidOperandType("CHECK arithmetic", SqlType.NameOf(type));
            }
            if (call is not null && type != DatabaseType.Null && !IsNumber(type))
            {
                throw new SqlFunctionResultMismatchException(call, SqlType.NameOf(type), "a number");
            }
        }

        /// <summary>
        /// An operand's static type, and the call when the operand is a call of an application
        /// function. Only a call, a literal or a column is typed; anything else is not checked.
        /// </summary>
        private (SqlFunctionCallExpression? Call, DatabaseType Type) Operand(SqlExpression expression)
        {
            if (_retyping) { return (null, _scope.StaticTypeOf(expression)); }
            while (expression is SqlCollateExpression collate)
            {
                expression = collate.Operand;
            }

            switch (expression)
            {
                case SqlFunctionCallExpression call when !SqlStandardLibrary.IsEvaluatorForm(call.FunctionName):
                    return _scope.ResolveFunction(call) is SqlScalarFunction function && !SqlStandardLibrary.Contains(function)
                        ? (call, _scope.StaticCallType(call))
                        : (null, DatabaseType.Null);
                case SqlLiteralExpression or SqlColumnReferenceExpression:
                    return (null, _scope.StaticTypeOf(expression));
                default:
                    return (null, DatabaseType.Null);
            }
        }

        private static bool IsNumber(DatabaseType type) => type is DatabaseType.Int8 or DatabaseType.Int16 or DatabaseType.Int32
            or DatabaseType.Int64 or DatabaseType.Float32 or DatabaseType.Float64 or DatabaseType.Decimal;

        /// <summary>A call's result type as a message names it: its static type, else its declared type.</summary>
        private string ResultName(SqlFunctionCallExpression call, SqlScalarFunction function)
            => _scope.StaticCallType(call) is var type && type != DatabaseType.Null ? SqlType.NameOf(type) : function.ReturnType.Name;

        /// <summary>
        /// Checks that a call may appear in a CHECK, and returns the scalar function it resolves to;
        /// null for <c>COALESCE</c>, the special form.
        /// </summary>
        /// <exception cref="DatabaseException">
        /// The call is an aggregate's or names no function of the catalog, or DDL declares a call of a
        /// function that is not immutable.
        /// </exception>
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static SqlScalarFunction? CheckFunction(SqlExpressionEvaluator scope, SqlFunctionCallExpression call, string? generatedColumn = null)
        {
            if (SqlStandardLibrary.IsEvaluatorForm(call.FunctionName))
            {
                return null;
            }

            if (scope.ResolveFunction(call) is not SqlScalarFunction function)
            {
                if (generatedColumn is not null) { throw InvalidGeneration(generatedColumn); }
                throw new SqlExecutionException(SqlExecutionException.UnsupportedCode, string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.CheckFunctionUnsupported, call.FunctionName));
            }
            if (function.Volatility != SqlFunctionVolatility.Immutable)
            {
                if (generatedColumn is not null) { throw InvalidGeneration(generatedColumn); }
                throw new SqlExecutionException(SqlExecutionException.InvalidDefinitionCode,
                    string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.CheckFunctionVolatility, call.FunctionName, (function.Volatility == SqlFunctionVolatility.Stable ? "STABLE" : "VOLATILE")));
            }
            if (function is SqlExpressionFunction { Unresolved: { } reason })
            {
                throw new SqlPlanningException(SqlEvaluationException.UnregisteredFunctionCode, string.Format(System.Globalization.CultureInfo.CurrentCulture,
                    ErrorMessages.SqlFunctionUnresolved, function.Name, reason), call.Location);
            }

            return function;
        }

        private sealed class DebugView
        {
            public DebugView(global::Assimalign.Cohesion.Database.Sql.Internal.SqlPlanExecutor.SqlCheckSyntax value)
            {
                _ = value;
            }
        }
    }
}
