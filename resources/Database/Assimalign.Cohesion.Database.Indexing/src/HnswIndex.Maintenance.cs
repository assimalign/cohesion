using System;
using System.Collections.Generic;
using System.Threading;

using Assimalign.Cohesion.Database.Indexing.Internal;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Indexing;

public sealed partial class HnswIndex
{
    internal Action? AfterPruneElementForTest { get; set; }
    internal Action? BeforePruneRollbackForTest { get; set; }
    internal Action<string>? AfterPruneCommitForTest { get; set; }

    // The elements of the graph, once a walk has counted them all, and the count of the present
    // walk. An insert that is rolled back counts until the next walk. The latch guards both.
    private long? _elementCount;
    private long? _walkedElements;

    // The model holds its apply gate during recovery. Walk newest first so successive
    // aborted versions of one reference unwind the latest-version dictionary in order.
    internal long Purge(StorageTransaction bracket, IReadOnlySet<TransactionSequence> writers)
    {
        long changed = 0;
        Latch.EnterWrite();
        try
        {
            long newer = 0;
            for (long id = Pages.ReadTail(); id != 0;)
            {
                var state = Pages.WalkBack(id, newer);
                if (!state.Tombstone && state.Writer != 0 && writers.Contains(new(state.Writer)))
                {
                    Pages.ClaimMutation(bracket);
                    Discard(bracket, id, state.Reference, state.PreviousVersion);
                    changed++;
                }
                else if (state.Tombstone && state.Writer != 0 && writers.Contains(new(state.Writer)))
                {
                    Pages.ClaimMutation(bracket);
                    Pages.SetStamps(bracket, id, 0, 0, true, 0);
                    Pages.MarkPrunePending(bracket);
                    changed++;
                }
                else if (!state.Tombstone && state.Deleter != 0 && writers.Contains(new(state.Deleter)))
                {
                    Pages.ClaimMutation(bracket);
                    Pages.SetStamps(bracket, id, state.Writer, 0, false, state.DeleteOrdinal);
                    changed++;
                }
                newer = id;
                id = state.Older;
            }
        }
        finally { Latch.ExitWrite(); }
        return changed;
    }

    private const int elementsPerGrant = 16;
    // Each repair is a search, and writers wait for the whole grant.
    private const int repairsPerGrant = 4;

    // One directory grant visits sixteen source elements, with a separate committed
    // boundary for each change of phase. The journal keeps their order. Origins, candidates and
    // visited tables in a repair are bounded by the immutable degree and construction breadth.
    internal IndexSweepStep Prune(TransactionSequence bound, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        HnswPages.PrunePhase? finished = null;
        int removed = 0;
        bool completed = false;
        ulong walkBound;
        Latch.EnterWrite();
        try
        {
            token.ThrowIfCancellationRequested();
            var position = Pages.ReadPrunePosition();
            if (!position.Pending && !position.Started && position.Retired == 0) { return new(0, true, bound.Value); }
            // Rollback restores reader-visible page buffers under this same write hold.
            using var bracket = _options.Storage.BeginTransaction("IndexPrune", unchecked((long)Registration.OwnerId));
            try
            {
                Pages.Claim(bracket);
                if (!position.Started)
                {
                    position.Started = true;
                    position.Bound = bound.Value;
                    _walkedElements = 0;
                    position.BeginWalk(HnswPages.PrunePhase.Discover, Pages.ReadTail());
                }
                walkBound = position.Bound;
                var phase = position.Phase;
                if (phase == HnswPages.PrunePhase.Entry)
                {
                    var head = Pages.ReadHead();
                    if (position.Bridge != 0)
                    {
                        Pages.ClearHeadBridge(bracket, position.Bridge);
                        position.Bridge = 0;
                        // With only protected undo tombstones left, keep a valid
                        // physical entry until the last writer crosses the horizon.
                        long seed = position.Best != 0 ? position.Best : Pages.ReadTail();
                        Pages.SetEntry(bracket, seed, seed == 0 ? 0 : Pages.ReadLevel(seed));
                    }
                    else if (position.Best != 0 && head.Entry != position.Best && Pages.ReadState(head.Entry).Tombstone)
                    {
                        Pages.SetEntry(bracket, position.Best, position.BestLevel);
                    }
                    position.BeginWalk(HnswPages.PrunePhase.Reclaim, position.Retired);
                }
                else
                {
                    int repairs = 0;
                    for (int i = 0; i < elementsPerGrant && repairs < repairsPerGrant && position.Next != 0; i++)
                    {
                        token.ThrowIfCancellationRequested();
                        if (phase == HnswPages.PrunePhase.Reclaim)
                        {
                            long id = position.Retired;
                            var state = Pages.ReadState(id);
                            if (id != position.Next || !state.Tombstone) { throw Pages.InvalidRetiredSlot(id); }
                            position.Next = position.Retired = state.Newer;
                            Pages.Reclaim(bracket, id);
                            removed++;
                        }
                        else if (VisitForPrune(bracket, ref position, token)) { repairs++; }
                        AfterPruneElementForTest?.Invoke();
                    }
                    if (position.Next == 0)
                    {
                        if (phase == HnswPages.PrunePhase.Discover) { _elementCount = _walkedElements; }
                        completed = EndWalk(ref position);
                    }
                }
                if (completed || phase != position.Phase) { finished = phase; }
                Pages.WritePrunePosition(bracket, position);
                token.ThrowIfCancellationRequested();
                bracket.Commit(awaitDurability: false);
            }
            finally
            {
                if (BeforePruneRollbackForTest is { } beforeRollback && bracket.IsActive) { beforeRollback(); }
            }
        }
        finally { Latch.ExitWrite(); }
        if (finished.HasValue && AfterPruneCommitForTest is { } observer) { observer(finished.Value.ToString()); }
        return new(removed, completed, walkBound);
    }

    // True when the visit searched for new links.
    private bool VisitForPrune(StorageTransaction bracket, ref HnswPages.PrunePosition position, CancellationToken token)
    {
        long id = position.Next;
        var state = Pages.WalkBack(id, position.Newer);
        bool reclaimable = HnswPages.CanReclaim(state, position.Bound);
        position.Next = state.Older;
        if (position.Phase == HnswPages.PrunePhase.Detach && reclaimable)
        {
            if (Pages.Detach(bracket, id, state, position.Best, position.Retired)) { position.Bridge = id; }
            position.Retired = id;
            _elementCount--;
            // Its older neighbor now points forward to the last surviving successor.
            return false;
        }
        position.Newer = id;
        if (position.Phase == HnswPages.PrunePhase.Repair)
        {
            return _graph.Repair(bracket, id, state, position.Bound, position.Best, token);
        }
        if (position.Phase == HnswPages.PrunePhase.Discover)
        {
            _walkedElements++;
            if (reclaimable || state.Tombstone) { position.FoundDead = true; }
            if (!reclaimable && (state.Tombstone || state.Deleter != 0)) { position.Deferred = true; }
            if (!reclaimable && !state.Tombstone)
            {
                int level = Pages.ReadLevel(id);
                if (position.Best == 0 || level > position.BestLevel)
                {
                    position.Best = id;
                    position.BestLevel = level;
                }
            }
        }
        return false;
    }

    private bool EndWalk(ref HnswPages.PrunePosition position)
    {
        switch (position.Phase)
        {
            case HnswPages.PrunePhase.Discover when position.FoundDead || position.Retired != 0:
                position.BeginWalk(HnswPages.PrunePhase.Repair, Pages.ReadTail());
                return false;
            case HnswPages.PrunePhase.Repair:
                position.BeginWalk(HnswPages.PrunePhase.Detach, Pages.ReadTail());
                return false;
            case HnswPages.PrunePhase.Detach:
                position.BeginWalk(HnswPages.PrunePhase.Entry, 0);
                return false;
            default:
                position = new HnswPages.PrunePosition { Pending = position.Deferred };
                return true;
        }
    }
}
