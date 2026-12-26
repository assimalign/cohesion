using System;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Indexing;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal sealed partial class SqlPlanExecutor
{
    internal SqlDeferredForeignKeys CreateDeferredForeignKeys(TransactionContext transaction, TransactionCoordinator coordinator)
        => new(_definitions.StatementMemoryBudget, new SqlPlanExecutor(_storage, _catalog, _indexManager, _definitions),
            transaction, coordinator);

    private void RecordDeferredReferences(SqlStatementContext statement, SqlCatalogTable child,
        object?[] values, ulong location, CancellationToken cancellationToken)
    {
        foreach (var constraint in child.Constraints)
        {
            if (!statement.IsDeferred(constraint)) { continue; }
            var parent = ReferenceParent(child, constraint, statement);
            if (parent is null) { continue; }
            var reference = BindReference(child, constraint, parent, statement, cancellationToken);
            if (reference.ChildKey.HasNull(values)) { continue; }
            statement.GetOrCreateDeferredForeignKeys(this).Record(statement, reference, isParentRemoval: false, location);
        }
    }

    // The check passes when no child has the key, or when a parent has it again. A child that another
    // transaction adds in between has a check of its own, which waits for the row lock of this parent.
    private void RecordDeferredParentRemoval(SqlStatementContext statement, SqlCatalogTable parent,
        object?[] values, object?[]? replacement, ulong location, CancellationToken cancellationToken)
    {
        foreach (var reference in IncomingReferences(parent, statement, cancellationToken))
        {
            var constraint = reference.Constraint;
            var action = replacement is null ? constraint.OnDelete : constraint.OnUpdate;
            if (action != SqlCatalogReferentialAction.NoAction || !statement.IsDeferred(constraint)) { continue; }
            if (replacement is not null && !ReferencedKeyChanged(reference.ParentKey, values, replacement, statement.Metrics)) { continue; }
            if (reference.ParentKey.HasNull(values)) { continue; }
            statement.GetOrCreateDeferredForeignKeys(this).Record(statement, reference, isParentRemoval: true, location);
        }
    }

    private SqlLiveIndex DeferredParentIndex(SqlBoundReference reference, SqlStatementContext statement)
    {
        foreach (var index in GetLiveIndexes(reference.Parent, statement))
        {
            if (index.Metadata.IsUnique && index.Metadata.Predicate is null &&
                SameConstraintColumns(index.Metadata.ColumnNames, reference.Constraint.ReferencedColumns)) { return index; }
        }
        // The parent's unique index stays as long as the constraint names it.
        throw new System.Diagnostics.UnreachableException();
    }

    internal SqlDeferredParentKeys BindDeferredParent(SqlBoundReference reference, SqlStatementContext statement)
    {
        var index = DeferredParentIndex(reference, statement);
        var childOrdinals = reference.ChildKey.Ordinals;
        if (!index.KeyOrdinals.AsSpan().SequenceEqual(reference.ParentKey.Ordinals))
        {
            // REFERENCES may list a unique index's columns in a different order.
            childOrdinals = new int[index.KeyOrdinals.Length];
            for (int i = 0; i < childOrdinals.Length; i++)
            {
                childOrdinals[i] = reference.ChildKey.Ordinals[Array.IndexOf(reference.ParentKey.Ordinals, index.KeyOrdinals[i])];
            }
        }
        return new SqlDeferredParentKeys(reference, index, childOrdinals);
    }

    // The transaction wrote or removed the row itself, so the version is there until a rollback, which waits
    // for the caller. Null when the row needs no check or its parent is known.
    internal SqlDeferredForeignKeyRow? ReadDeferredRow(SqlDeferredParentKeys parents, bool isParentRemoval, ulong location,
        CancellationToken cancellationToken)
    {
        var reference = parents.Reference;
        var table = isParentRemoval ? reference.Parent : reference.Child;
        var (page, slot) = SqlRecordLocation.Unpack(location);
        var record = _storage.ReadRow(page, slot);
        // A later statement replaced or removed the child. The replacement has its own check.
        if (!isParentRemoval && SqlRowCodec.ReadStamps(record.Span).Deleter != TransactionSequence.None) { return null; }
        var values = DecodeRow(record, page, slot, table, _definitions.Get(table, cancellationToken).MissingValues, out _, out _);
        var key = BuildIndexKeyUnchecked(table, isParentRemoval ? parents.Index.KeyOrdinals : parents.ChildOrdinals, values,
            parents.Index.Metadata.KeyOrders);
        if (parents.Contains(key)) { return null; }
        return new SqlDeferredForeignKeyRow(parents, isParentRemoval, key, (isParentRemoval ? reference.ParentKey : reference.ChildKey).Read(values));
    }

    internal async ValueTask ValidateDeferredAsync(SqlDeferredForeignKeyRow row, SqlStatementContext statement, CancellationToken cancellationToken)
    {
        // An earlier row of the batch can have found the parent.
        if (row.Parents.Contains(row.Key)) { return; }
        var reference = row.Parents.Reference;
        if (row.IsParentRemoval && !HasRow(FindConstraintRows(reference.ChildKey, row.KeyValues, statement, cancellationToken,
            statement.Transaction.CaptureCommittedSnapshot()))) { return; }
        if (!await LockDeferredParentAsync(reference, row.Parents.Index, row.Key, statement, cancellationToken).ConfigureAwait(false))
        {
            throw new SqlConstraintViolationException(reference.Constraint.Name, $"{reference.Child.Schema}.{reference.Child.Name}",
                "FOREIGN KEY", SafeValue(row.KeyValues));
        }
        row.Parents.Add(row.Key);
    }

    // Finds the parent with the key and keeps it to the end of the transaction. False when there is none.
    private async ValueTask<bool> LockDeferredParentAsync(SqlBoundReference reference, SqlLiveIndex index, IndexKey key,
        SqlStatementContext statement, CancellationToken cancellationToken)
    {
        var range = new IndexKeyRange(key, key, IsEndInclusive: true);
        var locks = statement.Coordinator.LockManager;
        var owner = statement.Transaction.Sequence;
        while (true)
        {
            // The committed view includes our own parent and excludes another writer's undecided insert.
            ulong entry;
            await using (var cursor = index.Index.OpenCursor(statement.Transaction.CaptureCommittedSnapshot(),
                range, cancellationToken: cancellationToken))
            {
                if (!await cursor.MoveNextAsync(cancellationToken).ConfigureAwait(false)) { return false; }
                entry = cursor.CurrentEntryReference;
            }

            // A parent remover takes X on this row before checking children. If it won,
            // re-seek the key: a committed update may have installed a replacement row.
            var mark = locks.MarkStatement(owner);
            await locks.AcquireAsync(owner,
                LockResource.Entry(reference.Parent.ObjectId, entry), LockMode.Shared, cancellationToken).ConfigureAwait(false);
            var (page, slot) = SqlRecordLocation.Unpack(entry);
            var (writer, deleter) = ReadVersionStamps(reference.Parent, page, slot);
            if (deleter == TransactionSequence.None)
            {
                // A fixed snapshot needs the live parent and a parent with this key that it saw:
                // a newer committed version of the row, or one inserted again under the same key
                // after a delete, keeps the reference. A parent new to the snapshot does not.
                if (statement.Transaction.IsolationLevel == IsolationLevel.ReadCommitted || statement.Snapshot.IsVisible(writer) ||
                    await SnapshotSawKeyAsync(index, range, statement, cancellationToken).ConfigureAwait(false)) { return true; }
                locks.ReleaseSince(mark);
                return false;
            }
            locks.ReleaseSince(mark);
        }
    }

    // Read only when the live parent's writer is newer than the snapshot. The snapshot holds the
    // purge horizon, so the version it saw is still in the index.
    private static async ValueTask<bool> SnapshotSawKeyAsync(SqlLiveIndex index, IndexKeyRange range,
        SqlStatementContext statement, CancellationToken cancellationToken)
    {
        await using var cursor = index.Index.OpenCursor(statement.Snapshot, range, cancellationToken: cancellationToken);
        return await cursor.MoveNextAsync(cancellationToken).ConfigureAwait(false);
    }
}
