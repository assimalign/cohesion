using System;

using Assimalign.Cohesion.Database.Storage;

namespace Assimalign.Cohesion.Database.Indexing.Internal;

internal sealed partial class HnswPages
{
    // The cut, walk position and retired stack commit in the same bracket as the
    // links they describe. Every attached handle therefore resumes the same walk.
    private const int pruneOffset = 512;
    private const int pruneFlagsOffset = 32;
    private const byte prunePending = 1;
    private const byte pruneDeferred = 2;

    internal enum PrunePhase : byte { Discover, Repair, Detach, Entry, Reclaim }

    internal struct PrunePosition
    {
        internal PrunePhase Phase;
        internal bool Started;
        internal bool FoundDead;
        internal bool Pending;
        internal bool Deferred;
        internal int BestLevel;
        internal long Next;
        internal long Newer;
        internal long Best;
        internal long Retired;
        internal long Bridge;
        internal ulong Bound;

        internal void BeginWalk(PrunePhase phase, long tail)
        {
            Phase = phase;
            Next = tail;
            Newer = 0;
        }
    }

    internal PrunePosition ReadPrunePosition()
    {
        using var pin = Read(Registration.RootPageId);
        var body = GetMetadataBody(pin)[pruneOffset..];
        byte flags = body[pruneFlagsOffset];
        if (body[0] > (byte)PrunePhase.Reclaim || body[1] > 1 || body[2] > 1 || body[3] > MaximumLevel ||
            (flags & ~(prunePending | pruneDeferred)) != 0)
        { throw ReportCorruption((long)pin.Id); }
        return new PrunePosition
        {
            Pending = (flags & prunePending) != 0, Deferred = (flags & pruneDeferred) != 0,
            Phase = (PrunePhase)body[0], Started = body[1] != 0, FoundDead = body[2] != 0, BestLevel = body[3],
            Next = ReadUInt32(body, 4), Newer = ReadUInt32(body, 8), Best = ReadUInt32(body, 12),
            Retired = ReadUInt32(body, 16), Bridge = ReadUInt32(body, 20), Bound = ReadUInt64(body, 24),
        };
    }

    internal void WritePrunePosition(StorageTransaction bracket, PrunePosition progress)
    {
        using var pin = Write(bracket, Registration.RootPageId);
        var body = GetMetadataBody(pin)[pruneOffset..];
        body[0] = (byte)progress.Phase;
        body[1] = (byte)(progress.Started ? 1 : 0);
        body[2] = (byte)(progress.FoundDead ? 1 : 0);
        body[3] = (byte)progress.BestLevel;
        WriteAddress(body, 4, progress.Next);
        WriteAddress(body, 8, progress.Newer);
        WriteAddress(body, 12, progress.Best);
        WriteAddress(body, 16, progress.Retired);
        WriteAddress(body, 20, progress.Bridge);
        WriteUInt64(body, 24, progress.Bound);
        body[pruneFlagsOffset] = (byte)((progress.Pending ? prunePending : 0) | (progress.Deferred ? pruneDeferred : 0));
        pin.MarkDirty();
    }

    // A walk removes the elements that were dead below its bound when it began. A writer that runs
    // now adds none to them: its stamps are at or above that bound. The walk can go on when the
    // writer links no element to a dead one. See Follow.
    internal PrunePosition ClaimWrite(StorageTransaction bracket)
    {
        using var pin = Write(bracket, Registration.RootPageId);
        var body = GetMetadataBody(pin);
        if (body[pruneOffset + 1] == 0) { return default; }
        var progress = ReadPrunePosition();
        if (progress.Bridge == 0) { return progress; }
        ClearBridge(bracket, pin, body, progress);
        progress.Bridge = 0;
        WritePrunePosition(bracket, progress);
        return progress;
    }

    // Tells a running walk about a new element, which it need not visit.
    internal void Follow(StorageTransaction bracket, PrunePosition walk, long element, int level)
    {
        // The walk has not visited the tail yet, and the new element stands behind it.
        if (walk.Newer == 0 && walk.Next != 0 && walk.Phase < PrunePhase.Entry) { walk.Newer = element; }
        if (walk.Best == 0 || level > walk.BestLevel)
        {
            walk.Best = element;
            walk.BestLevel = level;
        }
        WritePrunePosition(bracket, walk);
    }

    // Recovery and the undo of the walk's best element take away what the walk relies on, so it
    // begins again. Detached slots stay on their durable stack until a new walk completes.
    internal void ClaimMutation(StorageTransaction bracket)
    {
        using var pin = Write(bracket, Registration.RootPageId);
        var body = GetMetadataBody(pin);
        if (body[pruneOffset + 1] == 0) { return; }
        var progress = ReadPrunePosition();
        if (progress.Bridge != 0) { ClearBridge(bracket, pin, body, progress); }
        WritePrunePosition(bracket, new PrunePosition { Pending = true, Retired = progress.Retired });
    }

    // A detached old head is still a one-way bridge for readers. Seed a new insertion from the
    // active chain so it cannot link to the stack.
    private void ClearBridge(StorageTransaction bracket, StoragePageHandle pin, Span<byte> body, PrunePosition progress)
    {
        long seed = progress.Best != 0 ? progress.Best : ReadUInt32(body, 28);
        ClearHeadBridge(bracket, progress.Bridge);
        WriteAddress(body, 24, seed);
        body[7] = checked((byte)(seed == 0 ? 0 : ReadLevel(seed)));
        pin.MarkDirty();
    }

    // An element that dies during a walk is work for the next one.
    internal void MarkPrunePending(StorageTransaction bracket)
    {
        using var pin = Write(bracket, Registration.RootPageId);
        var body = GetMetadataBody(pin);
        ref byte flags = ref body[pruneOffset + pruneFlagsOffset];
        byte wanted = body[pruneOffset + 1] == 0 ? prunePending : (byte)(prunePending | pruneDeferred);
        if ((flags & wanted) != wanted)
        {
            flags |= wanted;
            pin.MarkDirty();
        }
    }

    internal void ClearHeadBridge(StorageTransaction bracket, long bridge)
    {
        if (bridge != 0) { SetChainLink(bracket, bridge, olderOffset, 0); }
    }

    internal IndexCorruptionException InvalidRetiredSlot(long id) => ReportCorruption(GetPageId(id));

    internal int ReadLevel(long id)
    {
        using var pin = Read(GetPageId(id));
        long address = GetSideAddress(GetRecord(pin, id));
        if (address == 0) { return 0; }
        using var side = Read(GetSidePageId(address));
        return GetSideRecord(side, address, id)[4];
    }

    internal static bool CanReclaim(ElementState state, ulong bound)
        => state.Tombstone ? state.Writer == 0 || state.Writer < bound : state.Deleter != 0 && state.Deleter < bound;

    // A savepoint tombstone never becomes visible again, even while its writer's
    // receipts keep its slot on the backbone. Exclude it from navigation repair.
    internal static bool ExcludeFromRepair(bool tombstone, ulong deleter, ulong bound)
        => tombstone || (deleter != 0 && deleter < bound);

    internal bool ExcludeFromRepair(long id, ulong bound)
    {
        using var pin = Read(GetPageId(id));
        var row = GetRecord(pin, id);
        return ExcludeFromRepair((ReadUInt64(row, 24) & tombstoneMask) != 0, ReadUInt64(row, 16), bound);
    }

    internal void ClearPrevious(StorageTransaction bracket, long id)
    {
        using var pin = Read(GetPageId(id));
        long address = GetSideAddress(GetRecord(pin, id));
        using var side = Write(bracket, GetSidePageId(address));
        WriteAddress(GetSideRecord(side, address, id), 8, 0);
        side.MarkDirty();
    }

    internal bool Detach(StorageTransaction bracket, long id, ElementState state, long best, long retired)
    {
        using var root = Write(bracket, Registration.RootPageId);
        var body = GetMetadataBody(root);
        long head = ReadUInt32(body, 24);
        if (state.Older != 0) { SetChainLink(bracket, state.Older, olderOffset + 4, state.Newer); }
        if (state.Newer != 0) { SetChainLink(bracket, state.Newer, olderOffset, state.Older); }
        else
        {
            WriteAddress(body, 28, state.Older);
            if (state.Older == 0)
            {
                WriteAddress(body, 24, 0);
                body[7] = 0;
            }
            root.MarkDirty();
        }
        // An old head can still start a search until the entry step. Its one-way
        // base edge reaches the live backbone even when nearer dead bridges vanish.
        SetChainLink(bracket, id, olderOffset, id == head ? best : 0);
        SetChainLink(bracket, id, olderOffset + 4, retired);
        SetStamps(bracket, id, 0, 0, true, 0);
        if (ReadLatest(state.Reference) == id) { SetLatest(bracket, state.Reference, 0); }
        NotifyScanDetach(id, state.Older, state.Newer);
        return id == head;
    }

    private void SetChainLink(StorageTransaction bracket, long id, int offset, long target)
    {
        using var pin = Write(bracket, GetPageId(id));
        WriteAddress(GetRecord(pin, id), offset, target);
        pin.MarkDirty();
    }
}
