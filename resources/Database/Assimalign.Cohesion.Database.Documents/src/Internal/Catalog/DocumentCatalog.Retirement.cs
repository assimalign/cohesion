using System;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;

using Assimalign.Cohesion.Database.Indexing.Internal;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Documents.Internal;

internal sealed partial class DocumentCatalog
{
    // Apply gate -> registry. A rebuild after a failure takes the registry alone and never waits
    // for the apply gate under it.
    private readonly object _indexRegistrySync = new();

    // The index definition that each owner of index pages belongs to, until its pages are returned.
    private readonly ConcurrentDictionary<ulong, (Guid CollectionId, string Name)> _indexOwners = new();
    internal IndexRetirement Retirement { get; } = new();
    internal Func<bool>? ReclamationCheckpointDue { get; set; }
    internal Action<string>? AfterIndexRetirementMutation { get; set; }
    internal long IndexOwnerPagesReclaimed { get; private set; }

    private void CollectAbandonedIndexOwners()
    {
        bool detached = false;
        foreach (var pair in _registrations.ToArray())
        {
            if (pair.Value.Root < 0 || Generation(pair.Key) >= _coordinator.PruneBound.Value || _indexOwners.ContainsKey(pair.Key)) { continue; }
            var bytes = _storage.ReadEntry(pair.Value.Page, pair.Value.Slot).ToArray();
            BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(26), -pair.Value.Root);
            using var bracket = _storage.BeginTransaction();
            _storage.UpdateEntry(bracket, pair.Value.Page, pair.Value.Slot, bytes);
            bracket.Commit();
            detached = true;
        }
        if (detached) { OpenIndexes(); }
        // Open only, after recovered liveness has passed and before admitting operations.
        ulong afterOwner = 0;
        while (true)
        {
            var owners = _storage.GetIndexOwners(afterOwner);
            if (owners.Count == 0) { break; }
            foreach (var (owner, page) in owners)
            {
                afterOwner = owner;
                if (owner <= 1 || _registrations.ContainsKey(owner) || _indexOwners.ContainsKey(owner)) { continue; }
                // Directory owner tags come from headers. Verify every unknown
                // owner's page before trusting that tag in a durable receipt.
                foreach (var unknown in _storage.GetOwnerIndexPages(owner))
                { using var verified = _storage.PageManager.GetPage(unknown); }
                RecordIndexRetirementReceipt(owner, page);
                ScheduleIndexRetirement(owner);
            }
        }
        foreach (ulong owner in _indexOwners.Keys) { if (!_registrations.ContainsKey(owner)) { ScheduleIndexRetirement(owner); } }
    }

    private (PageId Page, int Slot, long Root) RecordIndexRetirementReceipt(ulong owner, PageId page)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream, Encoding.UTF8, true);
        writer.Write(0UL); writer.Write(0UL); writer.Write((byte)5); writer.Write(DocumentCatalogCodec.IndexRecordVersion);
        writer.Write(owner); writer.Write(-(long)page);
        DocumentCatalogCodec.WriteString(writer, "retired"); writer.Write(false);
        using var bracket = _storage.BeginTransaction();
        var location = _storage.InsertIndexRegistration(bracket, stream.ToArray());
        bracket.Commit();
        var registration = (location.PageId, location.SlotIndex, -(long)page);
        _registrations.Add(owner, registration);
        return registration;
    }

    private void ScheduleIndexRetirement(ulong owner)
        => Retirement.Schedule(owner);

    private void NoteOwners(DocumentIndexMetadata index)
    {
        _indexOwners[index.ObjectId] = (index.CollectionId, index.Name);
        if (index.Dimension != 0) { _indexOwners[index.NullOwner] = (index.CollectionId, index.Name); }
    }

    // The companion's upper bit identifies a page owner. It does not
    // participate in sequence comparisons against a reader horizon.
    private static ulong Generation(ulong owner) => owner & long.MaxValue;

    // 0 live, 1 pinned, 2 unreachable. A receipt cannot override recovered liveness.
    private int IndexRetirementStatus(ulong owner, TransactionSequence bound, bool receipt)
    {
        if (Generation(owner) >= bound.Value) { return 1; }
        if (!_indexOwners.TryGetValue(owner, out var index) || _indexDefinitions.FindHistory(index.CollectionId, index.Name) is not { } history) { return 2; }
        int status = 2;
        for (var version = history.Newest; version is not null; version = version.Previous)
        {
            if (version.Record.ObjectId != Generation(owner)) { continue; }
            var deleter = version.Deleter;
            if (receipt && deleter == TransactionSequence.None) { return 0; }
            if (version.Writer >= bound || deleter >= bound) { status = 1; }
            else if (deleter == TransactionSequence.None) { return 0; }
        }
        return status;
    }

    internal void Reclaim(CancellationToken token)
        => IndexRetirement.Continue(_storage, token, cancellation => ReclaimIndexes(_coordinator.PruneBound, cancellation));

    private void ReclaimIndexes(TransactionSequence bound, CancellationToken token)
    {
        lock (_indexRegistrySync)
        {
            RefreshIndexes();
            int checks = Retirement.Checks;
            int remaining = IndexRetirement.PageBudget;
            bool rebuild = false;
            try
            {
                for (int check = 0; check < checks && remaining > 0; check++)
                {
                    token.ThrowIfCancellationRequested();
                    if (IndexRetirement.MustYield(_storage) || ReclamationCheckpointDue?.Invoke() == true) { return; }
                    var (owner, total) = Retirement.Take();
                    bool pinned = false;
                    bool finished = false;
                    try
                    {
                        if (!_registrations.TryGetValue(owner, out var registration))
                        {
                            int unregistered = IndexRetirementStatus(owner, bound, false);
                            if (unregistered == 0) { finished = true; continue; }
                            if (unregistered == 1) { pinned = true; continue; }
                            var pages = _storage.GetOwnerIndexPages(owner);
                            if (pages.Count == 0)
                            { _indexOwners.TryRemove(owner, out _); finished = true; continue; }
                            registration = RecordIndexRetirementReceipt(owner, pages[0]);
                        }
                        int status = IndexRetirementStatus(owner, bound, registration.Root < 0);
                        if (status == 0)
                        {
                            if (registration.Root < 0) { throw new DocumentCatalogException("CD06105", ErrorMessages.PhysicalRegistrationInvalid); }
                            finished = true; // DROP schedules the owner again.
                            continue;
                        }
                        if (status == 1) { pinned = true; continue; }
                        if (registration.Root > 0)
                        {
                            var bytes = _storage.ReadEntry(registration.Page, registration.Slot).ToArray();
                            BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(26), -registration.Root);
                            using (var bracket = _storage.BeginTransaction())
                            {
                                _storage.UpdateEntry(bracket, registration.Page, registration.Slot, bytes);
                                bracket.Commit(awaitDurability: false);
                            }
                            _registrations[owner] = (registration.Page, registration.Slot, -registration.Root);
                            rebuild = true;
                            AfterIndexRetirementMutation?.Invoke("retire-registration");
                        }
                        if (!Retirement.TryRelease(_storage, owner, remaining, token, ref total,
                            out int freed, AfterIndexRetirementMutation)) { return; }
                        remaining -= freed;
                        IndexOwnerPagesReclaimed += freed;
                        IndexPagesReclaimed?.Invoke(owner, freed);
                        AfterIndexRetirementMutation?.Invoke("reclaim-batch");
                        if (_storage.GetOwnerIndexPageCount(owner) == 0)
                        {
                            using (var bracket = _storage.BeginTransaction())
                            {
                                _storage.DeleteEntry(bracket, registration.Page, registration.Slot);
                                AfterIndexRetirementMutation?.Invoke("reclaim-registration");
                                bracket.Commit(awaitDurability: false);
                            }
                            _registrations.Remove(owner);
                            _indexOwners.TryRemove(owner, out _);
                            finished = true;
                            AfterIndexRetirementMutation?.Invoke("reclaimed");
                        }
                    }
                    catch (Exception error) when (error is not OutOfMemoryException)
                    {
                        Retirement.ReportFailure(owner, error, token);
                        throw;
                    }
                    finally
                    {
                        Retirement.Return(owner, total, finished, pinned);
                    }
                }
            }
            finally { if (rebuild) { OpenIndexes(scheduleReclamation: false); } }
        }
    }
}
