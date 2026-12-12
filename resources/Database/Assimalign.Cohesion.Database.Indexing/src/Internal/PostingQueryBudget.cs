using System.Collections.Generic;
using System.Diagnostics;

namespace Assimalign.Cohesion.Database.Indexing.Internal;

// One scan owns the budget. A refusal is sticky so a partial prefix or candidate
// cannot escape when the next allocation or physical read would exceed a limit.
[DebuggerDisplay("Posting query budget")]
[DebuggerTypeProxy(typeof(DebugView))]
internal sealed class PostingQueryBudget
{
    private int _remainingVisits;
    private long _availableBytes;
    private List<PostingQueryTerm>? _cachedTerms;
    private bool _cacheDisabled;

    internal PostingQueryBudget(int visits, long bytes)
    {
        _remainingVisits = visits;
        _availableBytes = bytes;
    }

    internal bool StoppedAtBound { get; private set; }

    internal bool Visit()
    {
        if (StoppedAtBound || _remainingVisits == 0)
        {
            StoppedAtBound = true;
            return false;
        }
        _remainingVisits--;
        return true;
    }

    internal bool Reserve(long bytes)
    {
        // Plan nodes, result batches and ranking workspace take priority over decoder hints.
        if (bytes > _availableBytes && _cachedTerms is not null)
        {
            ReleaseLeafContinuations();
        }
        if (StoppedAtBound || bytes > _availableBytes)
        {
            StoppedAtBound = true;
            return false;
        }
        _availableBytes -= bytes;
        return true;
    }

    internal void TryCacheLeaf(PostingQueryTerm term)
    {
        if (StoppedAtBound || _cacheDisabled || _availableBytes < PostingTree.LeafContinuation.WorkspaceBytes) { return; }
        _availableBytes -= PostingTree.LeafContinuation.WorkspaceBytes;
        term.Continuation = new PostingTree.LeafContinuation();
        (_cachedTerms ??= []).Add(term);
    }

    internal void ReleaseLeafContinuations()
    {
        if (_cachedTerms is null) { return; }
        foreach (var term in _cachedTerms) { term.Continuation = null; }
        _availableBytes += (long)_cachedTerms.Count * PostingTree.LeafContinuation.WorkspaceBytes;
        _cachedTerms = null;
        _cacheDisabled = true;
    }

    internal void Release(long bytes) => _availableBytes += bytes;

    private sealed class DebugView
    {
        public DebugView(PostingQueryBudget value) { _ = value; }
    }
}

