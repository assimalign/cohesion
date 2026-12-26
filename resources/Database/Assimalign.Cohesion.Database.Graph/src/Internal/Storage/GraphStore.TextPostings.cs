using System;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Indexing;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Graph.Internal;

internal sealed partial class GraphStore
{
    // Reads the postings of one trigram of a pattern by node identity. Each trigram of the pattern
    // leads to every match, so any of them can continue after the last identity read. The first
    // trigram starts. What the seek has read pays for counting what the others have left, so a seek
    // that ends early never counts. It never reads more postings than the first trigram has.
    [DebuggerDisplay("Text postings of node {Node}")]
    [DebuggerTypeProxy(typeof(TextPostings.DebugView))]
    private sealed class TextPostings : IAsyncDisposable
    {
        private const int firstCount = 16;
        private const int countGrowth = 4;
        private const int maxCountedPostings = 65_536;
        private const int postingsPerPage = 8;

        private readonly BTreeIndex _index;
        private readonly TransactionSnapshot _snapshot;
        private readonly string _pattern;
        private readonly Action _visit;
        private ulong[]? _trigrams;
        private ulong _trigram;
        private BTreeCursor _cursor;
        private long _read;
        private long _nextCount = firstCount;

        internal TextPostings(BTreeIndex index, string pattern, TransactionSnapshot snapshot, Action visit)
        {
            _index = index;
            _pattern = pattern;
            _snapshot = snapshot;
            _visit = visit;
            _trigram = GraphTextTrigrams.First(pattern);
            _cursor = index.OpenCursor(snapshot, Remaining(_trigram));
        }

        public ulong Node { get; private set; }

        internal ulong Location => _cursor.CurrentEntryReference;

        internal async ValueTask<bool> MoveNextAsync(CancellationToken cancellationToken)
        {
            if (_read == _nextCount) { await SelectTrigramAsync(cancellationToken).ConfigureAwait(false); }
            if (!await _cursor.MoveNextAsync(cancellationToken).ConfigureAwait(false)) { return false; }
            _visit();
            _read++;
            Node = BinaryPrimitives.ReadUInt64BigEndian(_cursor.CurrentKey.Encoded.Span[^8..]);
            return true;
        }

        public ValueTask DisposeAsync() => _cursor.DisposeAsync();

        // A count stops at the fewest postings found so far. The seek goes on with the same trigram
        // when no other has fewer left, and counts again after more reads.
        private async ValueTask SelectTrigramAsync(CancellationToken cancellationToken)
        {
            int limit = (int)Math.Min(_read * countGrowth, maxCountedPostings);
            _nextCount = _read * countGrowth;
            _trigrams ??= GraphTextTrigrams.Sample(_pattern);
            ulong selected = _trigram;
            var current = Count(_trigram, limit, cancellationToken);
            if (current.IsComplete) { limit = (int)current.Count; }
            foreach (ulong trigram in _trigrams)
            {
                if (limit == 0) { break; }
                if (trigram == _trigram || Count(trigram, limit, cancellationToken) is not { IsComplete: true } count || count.Count >= limit) { continue; }
                selected = trigram;
                limit = (int)count.Count;
            }
            if (selected == _trigram) { return; }
            await _cursor.DisposeAsync().ConfigureAwait(false);
            _trigram = selected;
            _cursor = _index.OpenCursor(_snapshot, Remaining(selected));
        }

        private BTreeRangeCount Count(ulong trigram, int limit, CancellationToken cancellationToken)
            => _index.CountRange(_snapshot, Remaining(trigram), limit, 16 + limit / postingsPerPage, cancellationToken);

        private IndexKeyRange Remaining(ulong trigram)
        {
            // Identities start at one, so the first range has every node behind identity zero.
            var key = GraphTextTrigrams.Key(trigram);
            return new IndexKeyRange(Composite(key, Node), Composite(key, ulong.MaxValue), false, true);
        }

        private sealed class DebugView
        {
            private readonly TextPostings _postings;

            public DebugView(TextPostings postings)
            {
                _postings = postings;
            }

            public ulong Node => _postings.Node;
        }
    }
}
