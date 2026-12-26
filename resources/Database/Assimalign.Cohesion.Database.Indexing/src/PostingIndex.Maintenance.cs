using System;
using System.Collections.Generic;
using System.Threading;

using Assimalign.Cohesion.Database.Indexing.Internal;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Indexing;

public sealed partial class PostingIndex
{
    private readonly IndexSweepPlace _prunePlace = new();
    internal long CompletedPrunePasses { get; private set; }

    internal (long Removed, bool Completed) PruneLeaf(TransactionSequence bound, CancellationToken token)
        => PruneLeaf(_prunePlace, bound, token);

    // Runs under the apply gate, so one walk moves at a time.
    internal (long Removed, bool Completed) PruneLeaf(IndexSweepPlace place, TransactionSequence bound, CancellationToken token)
    {
        var term = place.Term;
        var position = place.Position;
        StorageTransaction? bracket = null;
        try
        {
            long removed = Maintain(() => bracket ??= Storage.BeginTransaction("IndexPrune", unchecked((long)Registration.OwnerId)),
                ref term, ref position, bound.Value, null, token, out bool completed);
            token.ThrowIfCancellationRequested();
            bracket?.Commit(awaitDurability: false);
            place.Term = term;
            place.Position = position;
            if (completed) { CompletedPrunePasses++; }
            return (removed, completed);
        }
        finally { bracket?.Dispose(); }
    }

    internal long Purge(StorageTransaction bracket, IReadOnlySet<TransactionSequence> aborted)
    {
        IndexKey term = default;
        PostingPosition position = default;
        long changed = 0;
        bool completed;
        do
        {
            changed += Maintain(() => bracket, ref term, ref position, 0, aborted, default, out completed);
        } while (!completed);
        return changed;
    }

    private long Maintain(Func<StorageTransaction> getBracket, ref IndexKey term, ref PostingPosition position,
        ulong bound, IReadOnlySet<TransactionSequence>? aborted, CancellationToken token, out bool completed)
    {
        StorageTransaction? bracket = null;
        Latch.EnterWrite();
        try
        {
            token.ThrowIfCancellationRequested();
            var sought = term;
            if (!_dictionary.TryGetDictionaryKey(sought, true, out term))
            {
                completed = true;
                term = default;
                position = default;
                return 0;
            }
            // Another handle of this structure can have removed the term between two visits.
            // The position belongs to that term and says nothing about the next one.
            if (term.CompareTo(sought) != 0) { position = default; }
            var key = term;
            var state = _dictionary.ReadDictionaryValue(key);
            StorageTransaction ClaimWrite()
            {
                if (bracket is not null) { return bracket; }
                var owner = getBracket();
                ClaimMetadata(owner);
                _dictionary.ClaimDictionaryLeaf(owner, key);
                return bracket = owner;
            }
            byte[]? value = _tree.MaintainPage(ClaimWrite, state, ref position, bound, aborted, term.Length == 0,
                out long removed, out long restored, out long removedLength, out bool endOfTerm, token);
            if (endOfTerm)
            {
                position = default;
                // A purge knows no safe bound. It leaves an emptied term to the next prune.
                if (aborted is null) { value = _tree.Settle(ClaimWrite, new(state.PageId, value), bound, out endOfTerm); }
            }
            if (bracket is not null)
            {
                if (value is null) { _dictionary.RemoveDictionaryValue(bracket, key); }
                else { _dictionary.WriteDictionaryValue(bracket, key, state, value); }
                if (key.Length == 0 && removed != 0) { AdjustCounters(bracket, -removed, -removedLength); }
            }
            completed = endOfTerm && !_dictionary.TryGetDictionaryKey(key, false, out term);
            return removed + restored;
        }
        catch
        {
            if (bracket is not null) { _queryGuard.MarkFailed(bracket); }
            throw;
        }
        finally { Latch.ExitWrite(); }
    }
}
