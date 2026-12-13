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

    // One directory grant visits sixteen source elements, with a separate durable
    // boundary for each change of phase. Origins, candidates and visited tables in
    // a repair are bounded by the immutable degree and construction breadth.
    internal (long Removed, bool Completed) Prune(TransactionSequence bound, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        HnswPages.PrunePhase? finished = null;
        int removed = 0;
        bool completed = false;
        Latch.EnterWrite();
        try
        {
            token.ThrowIfCancellationRequested();
            var position = Pages.ReadPrunePosition();
            if (!position.Pending && !position.Started && position.Retired == 0) { return (0, true); }
            // Rollback restores reader-visible page buffers under this same write hold.
            using var bracket = _options.Storage.BeginTransaction("IndexPrune", unchecked((long)Registration.OwnerId));
            try
            {
                Pages.Claim(bracket);
                if (!position.Started)
                {
                    position.Started = true;
                    position.Bound = bound.Value;
                    position.BeginWalk(HnswPages.PrunePhase.Discover, Pages.ReadTail());
                }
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
                    for (int i = 0; i < 16 && position.Next != 0; i++)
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
                        else { VisitForPrune(bracket, ref position, token); }
                        AfterPruneElementForTest?.Invoke();
                    }
                    if (position.Next == 0)
                    {
                        completed = EndWalk(ref position);
                    }
                }
                if (completed || phase != position.Phase) { finished = phase; }
                Pages.WritePrunePosition(bracket, position);
                token.ThrowIfCancellationRequested();
                bracket.Commit();
            }
            finally
            {
                if (BeforePruneRollbackForTest is { } beforeRollback && bracket.IsActive) { beforeRollback(); }
            }
        }
        finally { Latch.ExitWrite(); }
        if (finished.HasValue && AfterPruneCommitForTest is { } observer) { observer(finished.Value.ToString()); }
        return (removed, completed);
    }

    private void VisitForPrune(StorageTransaction bracket, ref HnswPages.PrunePosition position, CancellationToken token)
    {
        long id = position.Next;
        var state = Pages.WalkBack(id, position.Newer);
        bool reclaimable = HnswPages.CanReclaim(state, position.Bound);
        position.Next = state.Older;
        if (position.Phase == HnswPages.PrunePhase.Detach && reclaimable)
        {
            if (Pages.Detach(bracket, id, state, position.Best, position.Retired)) { position.Bridge = id; }
            position.Retired = id;
            // Its older neighbor now points forward to the last surviving successor.
            return;
        }
        position.Newer = id;
        if (position.Phase == HnswPages.PrunePhase.Repair)
        {
            _graph.Repair(bracket, id, state, position.Bound, position.Best, token);
        }
        else if (position.Phase == HnswPages.PrunePhase.Discover)
        {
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
