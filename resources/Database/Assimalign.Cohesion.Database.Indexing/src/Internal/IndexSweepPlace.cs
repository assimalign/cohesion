using System.Diagnostics;

namespace Assimalign.Cohesion.Database.Indexing.Internal;

// Where one walk through a posting index is. The purge pass and the prune queue have one each, so
// neither moves the other, and the queue keeps its own when the model attaches the index again.
[DebuggerDisplay("{Position}")]
internal sealed class IndexSweepPlace
{
    internal IndexKey Term;
    internal PostingPosition Position;
    internal ulong Bound;

    internal bool IsStart => Term.Length == 0 && Position == default;
}
