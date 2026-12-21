using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Sql.Catalog;

public sealed partial class SqlCatalog
{
    internal Action? BeforeJointDiscard { get; set; }

    internal ulong ReserveJointTreeOwner(SqlCatalogTable table, CancellationToken token)
        => ReserveTreeOwner(table.Schema, table.Name, token);

    // Called under the catalog monitor, including by implicit identity naming.
    // Compiled tables live in dbo. Kind 9 carries new-table names for the whole job.
    private bool JointNameReserved(string schema, string name)
    {
        if (_pendingMigration is null || !schema.Equals("dbo", StringComparison.OrdinalIgnoreCase)) { return false; }
        foreach (var step in _pendingMigration.Steps)
        {
            if (step.Kind == "Joint/AddTable" && step.Table.Equals(name, StringComparison.OrdinalIgnoreCase)) { return true; }
        }
        return false;
    }

    // Reuse kind 6 and kind 9 in the same storage transaction as SQ-T1's owner swap.
    // No durable envelope or record kind is added by joint migrations.
    private List<(PageId PageId, int SlotIndex)> StageJointSchemaState(StorageTransaction transaction, SqlCatalogSchemaState state)
    {
        foreach (var location in _schemaStateLocations)
        { _storage.DeleteRow(transaction, location.PageId, location.SlotIndex); }
        foreach (var location in _pendingMigrationLocations)
        { _storage.DeleteRow(transaction, location.PageId, location.SlotIndex); }
        byte[] document = _strictUtf8.GetBytes(state.CanonicalDocument);
        int count = Math.Max(1, (document.Length + schemaStateChunkSize - 1) / schemaStateChunkSize);
        var locations = new List<(PageId PageId, int SlotIndex)>(count);
        for (int index = 0; index < count; index++)
        {
            int offset = index * schemaStateChunkSize;
            locations.Add(_storage.InsertRow(transaction, EncodeSchemaStateChunk(state.ContentHash,
                checked(_ddlGeneration + 1), index, count,
                document.AsSpan(offset, Math.Min(schemaStateChunkSize, document.Length - offset)), schemaStateRecordKind)));
        }
        return locations;
    }

    internal ValueTask DiscardJointIntentAsync(CancellationToken cancellationToken,
        IReadOnlyList<SqlCatalogTable>? prepared = null, IReadOnlyList<ulong>? preparedTrees = null, bool drain = false)
    {
        BeforeJointDiscard?.Invoke();
        lock (_sync)
        {
            ThrowIfOffline();
            cancellationToken.ThrowIfCancellationRequested();
            if (_pendingMigration is null && prepared is not { Count: > 0 }) { return default; }
            using var checkpointAdmission1 = TransactionCheckpointInterlock.ForStorage(_storage).Enter("SqlCatalog", cancellationToken: cancellationToken, waitForAdmission: false, drain: drain);
            using var transaction = _storage.BeginTransaction("SqlCatalog");
            foreach (var location in _pendingMigrationLocations)
            { _storage.DeleteRow(transaction, location.PageId, location.SlotIndex); }
            transaction.Commit();
            // Each owner already has its durable kind-14 reclamation record. Commit
            // removal of kind 9 before making those owners eligible for reclamation,
            // under the same monitor: no observer can retain a resumable partial job.
            if (prepared is not null)
            {
                for (int index = 0; index < prepared.Count; index++)
                { _preparedTruncateOwners.Remove(prepared[index].ObjectId); }
            }
            if (preparedTrees is not null)
            {
                var retiring = _retiringIndexOwners.Union(preparedTrees);
                foreach (ulong owner in preparedTrees) { _preparedTruncateOwners.Remove(owner); }
                Volatile.Write(ref _retiringIndexOwners, retiring);
            }
            _pendingMigrationLocations = [];
            _pendingMigration = null;
        }
        if (preparedTrees is not null) { foreach (ulong owner in preparedTrees) { EndIndexBuild(owner, false); } }
        IndexReclamationRequested?.Invoke();
        return default;
    }

    internal void AbandonJointTreeOwners(IReadOnlyList<ulong> owners)
    {
        lock (_sync)
        {
            var retiring = _retiringIndexOwners.Union(owners);
            foreach (ulong owner in owners) { _preparedTruncateOwners.Remove(owner); }
            Volatile.Write(ref _retiringIndexOwners, retiring);
        }
        foreach (ulong owner in owners) { EndIndexBuild(owner, false); }
        IndexReclamationRequested?.Invoke();
    }
}
