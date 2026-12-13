using System;
using System.Collections.Generic;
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

    // Only a previously observed physical position may become a vacancy. Fresh
    // graph edges still go through GetRecord, which requires an initialized HE slot.
    internal bool MatchesScanSlot(long id, ulong reference, ulong writer)
    {
        using var pin = Read(GetPageId(id));
        var body = pin.Page.AsBodySpan();
        if (!IsOwnedBy(pin, Registration.OwnerId) || body.Length != bodyBytes) { throw ReportCorruption((long)pin.Id); }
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
        // Rollback of an HE allocated by an uncommitted physical statement
        // restores the owned, empty Index-page pre-image.
        if (body[0] == 0 && body.IndexOfAnyExcept((byte)0) < 0) { return false; }
        int slot = GetSlot(id);
        if (slot >= GetElementBody(pin)[3]) { return false; }
        var record = body.Slice(elementHeaderSize + slot * _recordBytes, _recordBytes);
        if (ReadUInt64(record, 24) == freeElementMarker) { return false; }
        return ReadUInt64(GetRecord(pin, id), 0) == reference && ReadUInt64(record, 8) == writer;
    }
}
