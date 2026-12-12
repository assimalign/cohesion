using System;
using System.Diagnostics;

namespace Assimalign.Cohesion.Database.Indexing.Internal;

internal sealed partial class PostingTree
{
    // A query still seeks by logical position under the latch on every refill. Uncommitted
    // edits and physical rollback can change delta records without changing the leaf id or
    // its header. The saved decoder state is valid exactly while its input prefix matches.
    [DebuggerDisplay("Posting leaf continuation")]
    [DebuggerTypeProxy(typeof(DebugView))]
    internal sealed class LeafContinuation
    {
        // Includes the encoded prefix, object/array overhead and its slot in the budget's list.
        internal const int WorkspaceBytes = PageBytes - PageHeader + 192;
        private readonly byte[] _prefix = new byte[PageBytes - PageHeader];
        private long _page;
        internal PostingPosition Previous { get; private set; }
        internal int Offset { get; private set; }
        internal int Records { get; private set; }

        internal bool Matches(long page, ReadOnlySpan<byte> bytes, int count, PostingPosition target)
            => _page == page && Records > 0 && Records < count && Offset <= bytes.Length &&
                Previous.CompareTo(target) < 0 && bytes[..Offset].SequenceEqual(_prefix.AsSpan(0, Offset));

        internal void Remember(long page, ReadOnlySpan<byte> bytes, int records, int offset, PostingPosition previous, bool resumed)
        {
            int from = resumed ? Offset : 0;
            bytes[from..offset].CopyTo(_prefix.AsSpan(from));
            _page = page;
            Offset = offset;
            Records = records;
            Previous = previous;
        }

        private sealed class DebugView
        {
            public DebugView(LeafContinuation value) { _ = value; }
        }
    }
}
