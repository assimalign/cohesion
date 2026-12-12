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
        if (StoppedAtBound || bytes > _availableBytes)
        {
            StoppedAtBound = true;
            return false;
        }
        _availableBytes -= bytes;
        return true;
    }

    internal void Release(long bytes) => _availableBytes += bytes;

    private sealed class DebugView
    {
        public DebugView(PostingQueryBudget value) { _ = value; }
    }
}

