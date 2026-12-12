using System.Collections.Generic;
using System.Threading;

using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Indexing;

public sealed partial class HnswIndex
{
    private long _pruneNext;
    private long _pruneNewer;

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
                    Pages.Claim(bracket);
                    Discard(bracket, id, state.Reference, state.PreviousVersion);
                    changed++;
                }
                else if (!state.Tombstone && state.Deleter != 0 && writers.Contains(new(state.Deleter)))
                {
                    Pages.Claim(bracket);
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

    // One directory grant examines one element. Only publish a continuation after
    // a changed element's bracket commits. A permanent tombstone still routes searches.
    internal (long Removed, bool Completed) Prune(TransactionSequence bound, CancellationToken token)
    {
        long next, current;
        long removed = 0;
        StorageTransaction? bracket = null;
        try
        {
            Latch.EnterWrite();
            try
            {
                token.ThrowIfCancellationRequested();
                current = _pruneNext == 0 ? Pages.ReadTail() : _pruneNext;
                if (current == 0) { return (0, true); }
                var state = Pages.WalkBack(current, _pruneNext == 0 ? 0 : _pruneNewer);
                next = state.Older;
                if (!state.Tombstone && state.Deleter != 0 && state.Deleter < bound.Value)
                {
                    bracket = _options.Storage.BeginTransaction("IndexPrune", unchecked((long)Registration.OwnerId));
                    Pages.Claim(bracket);
                    Pages.SetStamps(bracket, current, 0, 0, true, 0);
                    removed = 1;
                }
            }
            finally { Latch.ExitWrite(); }
            token.ThrowIfCancellationRequested();
            bracket?.Commit();
            _pruneNext = next;
            _pruneNewer = current;
            return (removed, next == 0);
        }
        finally { bracket?.Dispose(); }
    }
}
