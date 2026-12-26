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

    private void ChangeDeferredChildWitnesses(SqlStatementContext statement, SqlCatalogTable child,
        object?[] values, ulong location, bool add, CancellationToken cancellationToken)
    {
        foreach (var constraint in child.Constraints)
        {
            if (!statement.IsDeferred(constraint)) { continue; }
            var parent = ReferenceParent(child, constraint, statement);
            if (parent is null) { continue; }
            var reference = BindReference(child, constraint, parent, statement, cancellationToken);
            var keys = reference.ChildKey.Read(values);
            if (keys.HasNull()) { continue; }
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
            var key = BuildIndexKeyUnchecked(child, childOrdinals, values, index.Metadata.KeyOrders);
            statement.GetOrCreateDeferredForeignKeys(this).ChangeWitness(statement, reference, index, key,
                SafeValue(keys), location, add, cancellationToken);
        }
    }

    // All parent row and unique-key locks have been granted. Capture the committed children
    // here, including our writes. An undecided insert in another transaction has its own check.
    // Subsequent local tombstones remove exactly the version enrolled by this scan.
    private void RecordDeferredParentRemoval(SqlStatementContext statement, SqlCatalogTable parent,
        object?[] values, object?[]? replacement, CancellationToken cancellationToken)
    {
        foreach (var reference in IncomingReferences(parent, statement, cancellationToken))
        {
            var constraint = reference.Constraint;
            var action = replacement is null ? constraint.OnDelete : constraint.OnUpdate;
            if (action != SqlCatalogReferentialAction.NoAction || !statement.IsDeferred(constraint)) { continue; }
            if (replacement is not null && !ReferencedKeyChanged(reference.ParentKey, values, replacement, statement.Metrics)) { continue; }
            var keys = reference.ParentKey.Read(values);
            if (keys.HasNull()) { continue; }

            var index = DeferredParentIndex(reference, statement);
            var key = BuildIndexKeyUnchecked(parent, index.KeyOrdinals, values, index.Metadata.KeyOrders);
            foreach (var match in FindConstraintRows(reference.ChildKey, keys, statement, cancellationToken,
                statement.Transaction.CaptureCommittedSnapshot()))
            {
                var location = SqlRecordLocation.Pack(match.Location.PageId, match.Location.SlotIndex);
                statement.GetOrCreateDeferredForeignKeys(this).ChangeWitness(statement, reference, index, key,
                    SafeValue(keys), location, add: true, cancellationToken);
            }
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

    internal async ValueTask ValidateDeferredKeyAsync(SqlBoundReference reference, SqlLiveIndex index, IndexKey key,
        object? offendingValue, SqlStatementContext statement, CancellationToken cancellationToken)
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
                if (!await cursor.MoveNextAsync(cancellationToken).ConfigureAwait(false)) { break; }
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
                    await SnapshotSawKeyAsync(index, range, statement, cancellationToken).ConfigureAwait(false)) { return; }
                locks.ReleaseSince(mark);
                break;
            }
            locks.ReleaseSince(mark);
        }
        throw new SqlConstraintViolationException(reference.Constraint.Name, $"{reference.Child.Schema}.{reference.Child.Name}",
            "FOREIGN KEY", offendingValue);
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
