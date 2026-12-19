using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;

using Assimalign.Cohesion.Database.Storage;

namespace Assimalign.Cohesion.Database.Indexing.Internal;

internal sealed partial class HnswPages
{
    // A scan may outlive the handle that opened it. All handles for a physical
    // root share its latch, including a newly attached handle used for a retry.
    private static readonly ConditionalWeakTable<StoragePageLatch, List<WeakReference<HnswScan>>> scansByLatch = new();

    internal void RegisterScan(HnswScan scan)
    {
        var scans = scansByLatch.GetValue(Latch, static _ => []);
        lock (scans)
        {
            scans.RemoveAll(static weak => !weak.TryGetTarget(out _));
            scans.Add(new(scan));
        }
    }

    internal void UnregisterScan(HnswScan scan)
    {
        if (!scansByLatch.TryGetValue(Latch, out var scans)) { return; }
        lock (scans)
        {
            scans.RemoveAll(weak => !weak.TryGetTarget(out var other) || ReferenceEquals(other, scan));
            if (scans.Count == 0) { scans.TrimExcess(); }
        }
    }

    // Reassigning an address invalidates the earlier incarnation even if the new
    // insert uses the same reference, logical writer, vector and physical slot.
    // This notification survives a physical rollback. The former occupant was
    // already vacant before this allocation could claim its slot.
    private void InvalidateScanSlot(long id)
        => NotifyScans(id, 0, 0, detached: false);

    // A pending route through the removed slot may have been the only way to
    // reach the live chain. Tell scans which endpoints acquire a new edge.
    private void NotifyScanDetach(long id, long older, long newer)
        => NotifyScans(id, older, newer, detached: true);

    private void NotifyScans(long id, long older, long newer, bool detached)
    {
        if (!scansByLatch.TryGetValue(Latch, out var scans)) { return; }
        lock (scans)
        {
            for (int i = scans.Count - 1; i >= 0; i--)
            {
                if (scans[i].TryGetTarget(out var scan))
                {
                    if (detached) { scan.OnDetach((uint)id, (uint)older, (uint)newer); }
                    else { scan.InvalidateSlot((uint)id); }
                }
                else
                {
                    scans[i] = scans[^1];
                    scans.RemoveAt(scans.Count - 1);
                }
            }
        }
    }

    // Rollback returns a newly allocated page to Storage. Another owner can
    // release it again between the map check and the pin. Our graph's latch
    // keeps its own membership stable throughout this check.
    private StoragePageHandle? PinScanPage(long page)
    {
        if (!IsAllocated(_storage, page)) { return null; }
        try { return _storage.PageManager.GetPage((PageId)page); }
        catch (StorageIOException) when (!OwnsScanPage(page)) { return null; }
    }

    // Consult the directory only on the exceptional path. A bad owner tag on
    // a page still registered to this graph must surface as corruption.
    private bool OwnsScanPage(long page)
        => _storage.GetOwnerIndexPages(Registration.OwnerId).Contains((PageId)page);

    // Only a previously observed physical position may become a vacancy. Fresh
    // graph edges still go through GetRecord, which requires an initialized HE slot.
    internal bool MatchesScanSlot(long id, ulong reference, ulong writer)
    {
        long page = GetPageId(id);
        using var pin = PinScanPage(page);
        if (pin is null) { return false; }
        if (!IsOwnedBy(pin, Registration.OwnerId))
        {
            if (pin.Page.OwnerId != Registration.OwnerId && !OwnsScanPage(page)) { return false; }
            throw ReportCorruption(page);
        }
        var body = pin.Page.AsBodySpan();
        if (body.Length != bodyBytes) { throw ReportCorruption(page); }
        if (body[..2].SequenceEqual("HF"u8))
        {
            if (body[2] != Version) { throw ReportCorruption((long)pin.Id, body[2]); }
            return false;
        }
        if (body[..2].SequenceEqual("HA"u8))
        {
            ReadSideHeader(pin);
            return false;
        }
        // This index can reuse a returned page for its reference dictionary.
        // Reissuing an element slot invalidates the queued candidate before
        // the new record is written, even when both stamps match.
        if (BTreeNode.IsCurrentFormat(body)) { return false; }
        int slot = GetSlot(id);
        if (slot >= GetElementBody(pin)[3]) { return false; }
        var record = body.Slice(elementHeaderSize + slot * _recordBytes, _recordBytes);
        if (ReadUInt64(record, 24) == freeElementMarker) { return false; }
        return ReadUInt64(GetRecord(pin, id), 0) == reference && ReadUInt64(record, 8) == writer;
    }
}
