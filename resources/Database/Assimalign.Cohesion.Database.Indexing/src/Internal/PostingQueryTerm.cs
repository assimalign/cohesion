using System.Diagnostics;
using System.Threading;

using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Indexing.Internal;

// All occurrences of a spelling, including overlapping prefixes, share this forward-only stream.
[DebuggerDisplay("Posting query term")]
[DebuggerTypeProxy(typeof(DebugView))]
internal sealed class PostingQueryTerm
{
    private const int batchSize = 32;
    private PostingPosition _next;
    private PostingRecord[] _records = [];
    private byte[] _payloads = [];
    private int _slot, _count;
    private bool _done;

    internal PostingQueryTerm(IndexKey key, long physicalCount)
    {
        Key = key;
        PhysicalCount = physicalCount;
    }

    internal IndexKey Key { get; }
    internal long PhysicalCount { get; }
    internal bool NeedsPositions { get; set; }
    internal string? Text { get; set; }
    internal PostingTree.LeafContinuation? Continuation { get; set; }
    internal PostingRecord Current => _records[_slot];
    internal bool IsAt(ulong reference) => _slot < _count && Current.Reference == reference;

    internal bool Advance(PostingIndex index, TransactionSnapshot snapshot, ulong target, PostingQueryBudget budget,
        CancellationToken token)
    {
        while (_slot < _count)
        {
            if (_records[_slot].Reference >= target) { return true; }
            _slot++;
        }
        if (_done) { return false; }

        // A leap past a buffered run descends directly by (reference, 0). A sequential reader
        // amortizes the dictionary descent and leaf's delta decoding over a bounded batch.
        bool jumped = target > _next.Reference && target - _next.Reference > 1;
        int capacity = _records.Length == 0 || jumped ? 1 : batchSize;
        if (target > _next.Reference) { _next = new PostingPosition(target, 0); }
        if (_records.Length < capacity)
        {
            int bytesPerSlot = 80 + (NeedsPositions ? PostingIndex.MaxPayloadLength : 0);
            if (!budget.Reserve(64L + bytesPerSlot * capacity)) { return false; }
            if (_records.Length != 0) { budget.Release(64L + bytesPerSlot * _records.Length); }
            _records = new PostingRecord[capacity];
            if (NeedsPositions) { _payloads = new byte[capacity * PostingIndex.MaxPayloadLength]; }
        }

        // Direct probes keep their one-result buffer. Start retaining a prefix only when
        // the term has grown a batch for sequential reading.
        if (_records.Length == batchSize && PhysicalCount > batchSize && Continuation is null)
        {
            budget.TryCacheLeaf(this);
        }
        while (!_done)
        {
            token.ThrowIfCancellationRequested();
            if (!budget.Visit()) { return false; }
            _count = index.ReadBatch(Key, snapshot, ref _next, _records, _payloads, out _done, token, budget, Continuation);
            _slot = 0;
            if (_count != 0) { return true; }
        }
        return false;
    }

    private sealed class DebugView
    {
        public DebugView(PostingQueryTerm value) { _ = value; }
    }
}
