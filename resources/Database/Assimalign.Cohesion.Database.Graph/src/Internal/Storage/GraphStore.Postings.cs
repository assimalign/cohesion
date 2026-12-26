using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;

using Assimalign.Cohesion.Database.Indexing;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Graph.Internal;

internal sealed partial class GraphStore
{
    // With every writer visible, including uncommitted ones, only entries without a deleter count.
    private static readonly TransactionSnapshot _livePostings = new(TransactionSequence.None, TransactionSequence.None,
        new TransactionSequence(ulong.MaxValue), []);

    // Two megabytes of leaves. It bounds a count whose pages are nearly empty.
    private const int countPageLimit = 256;

    /// <summary>
    /// Gets or sets the longest posting range that is counted. A longer one is estimated.
    /// </summary>
    internal int PostingCountLimit { get; set; } = 16_384;

    // Test-only seam between the first count of a name and the publication of its number.
    internal Action? AfterFirstPostingCount { get; set; }

    private readonly PostingCounts _labelPostings = new(labelsId);
    private readonly PostingCounts _relationshipTypePostings = new(relationshipTypesId);

    private PostingCounts? GetPostingCounts(ulong indexId)
        => indexId == labelsId ? _labelPostings : indexId == relationshipTypesId ? _relationshipTypePostings : null;

    // Runs in the maintenance apply gate, so no posting changes while a range is counted.
    private int RefreshPostingCounts(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return _labelPostings.Refresh(this, cancellationToken) +
            _relationshipTypePostings.Refresh(this, cancellationToken);
    }

    // An estimate reads at most ten pages of each tree level and includes entries that wait for pruning.
    // It decides whether the range is short enough to count.
    private (long Live, bool IsExact) CountPostings(ulong indexId, Guid token, CancellationToken cancellationToken)
    {
        if (!_indexes.TryGetIndex(indexId, treeName, out var index)) { return (0, true); }
        var range = PostingRange(token);
        long estimate = index.EstimateRange(range);
        if (estimate > PostingCountLimit) { return (estimate, false); }
        var count = index.CountRange(_livePostings, range, int.MaxValue, countPageLimit, cancellationToken);
        return count.IsComplete ? (count.Count, true) : (Math.Max(count.Count, estimate), false);
    }

    // The live postings of a name. Open counts nothing, so the first question about a name does.
    // The number affects plan cost only: snapshot visibility and the full predicate remain authoritative.
    private long EstimatePostings(Dictionary<string, HashSet<Guid>> directory, string name, PostingCounts counts)
    {
        Guid[] tokens;
        lock (_sync)
        {
            if (!directory.TryGetValue(name, out var known)) { return 0; }
            if (counts.TrySum(known, out long total)) { return total; }
            tokens = known.ToArray();
        }
        return counts.Count(this, tokens);
    }

    // Label and relationship-type postings share one key shape: the catalog identity, then the entity's.
    private static IndexKey PostingKey(Guid token, ulong entity)
    {
        var bytes = new byte[24];
        token.TryWriteBytes(bytes.AsSpan(0, 16), bigEndian: true, out _);
        BinaryPrimitives.WriteUInt64BigEndian(bytes.AsSpan(16), entity);
        return new IndexKey(bytes);
    }

    private static IndexKeyRange PostingRange(Guid token)
        => new(PostingKey(token, 0), PostingKey(token, ulong.MaxValue), true, true);

    // Writes and their undo adjust the count for the catalog identity in the key, after they change
    // the tree. An undo can restart partway through and a failed write names no keys, so both mark
    // ranges that the next maintenance pass counts again. A range too long to count is estimated
    // again by every pass. Planning reads the cache.
    [DebuggerDisplay("Posting counts for index {IndexId}")]
    [DebuggerTypeProxy(typeof(PostingCounts.DebugView))]
    private sealed class PostingCounts
    {
        private readonly object _sync = new();
        private readonly Dictionary<Guid, long> _live = new();
        private readonly HashSet<Guid> _stale = new(); // The number may be wrong.
        private readonly HashSet<Guid> _estimated = new(); // The number started from an estimate.
        private long _missed; // Changes to identities that nobody has counted.

        internal PostingCounts(ulong indexId)
        {
            IndexId = indexId;
        }

        public ulong IndexId { get; }

        internal bool TrySum(IReadOnlyCollection<Guid> tokens, out long total)
        {
            total = 0;
            lock (_sync)
            {
                foreach (Guid token in tokens)
                {
                    if (!_live.TryGetValue(token, out long live)) { return false; }
                    // A failed deletion keeps its decrement until the recount, so the next deletion can
                    // take the count below zero. That must not offset another identity's cost.
                    total += Math.Max(0, live);
                }
            }
            return true;
        }

        internal long Count(GraphStore store, Guid[] tokens)
        {
            foreach (Guid token in tokens)
            {
                long missed;
                lock (_sync)
                {
                    if (_live.ContainsKey(token)) { continue; }
                    missed = _missed;
                }
                // Release _sync before taking a tree latch.
                var (live, exact) = store.CountPostings(IndexId, token, CancellationToken.None);
                store.AfterFirstPostingCount?.Invoke();
                lock (_sync)
                {
                    if (!_live.TryAdd(token, live)) { continue; }
                    if (missed != _missed) { _stale.Add(token); }
                    if (!exact) { _estimated.Add(token); }
                }
            }
            _ = TrySum(tokens, out long total);
            return total;
        }

        internal bool IsCounted(Guid token)
        {
            lock (_sync) { return _live.ContainsKey(token); }
        }

        // The writer asks IsCounted before it changes the tree. A first count that started later may
        // already include the change, so the range is counted again.
        internal void Add(Guid token, int change, bool wasCounted)
        {
            lock (_sync)
            {
                if (Change(token, change) && !wasCounted) { _stale.Add(token); }
            }
        }

        // A restarted undo can take the same change back twice, so the range is counted again.
        internal void Undo(ReadOnlySpan<byte> key, int change)
        {
            Guid token = new(key[..16], bigEndian: true);
            lock (_sync)
            {
                if (Change(token, change)) { _stale.Add(token); }
            }
        }

        // The first count of an identity reads its postings, so nothing is kept before it.
        private bool Change(Guid token, int change)
        {
            ref long live = ref CollectionsMarshal.GetValueRefOrNullRef(_live, token);
            if (Unsafe.IsNullRef(ref live)) { _missed++; return false; }
            live += change;
            return true;
        }

        // A failed write restores its pages without naming the postings. The ledger calls
        // once per entry. Every marked token is in _live, so only the first call walks the keys.
        internal void MarkAll()
        {
            lock (_sync)
            {
                _missed++;
                if (_stale.Count != _live.Count) { _stale.UnionWith(_live.Keys); }
            }
        }

        // Returns the marked ranges. A canceled or failed refresh leaves the remaining marks for the
        // next one. Estimates come again until a range is short enough to count.
        internal int Refresh(GraphStore store, CancellationToken cancellationToken)
        {
            Guid[] tokens;
            int marked;
            lock (_sync)
            {
                marked = _stale.Count;
                if (marked == 0 && _estimated.Count == 0) { return 0; }
                tokens = _stale.Union(_estimated).ToArray();
            }
            // Release _sync before taking a tree latch. The apply gate excludes writers and undo.
            foreach (Guid token in tokens)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var (live, exact) = store.CountPostings(IndexId, token, cancellationToken);
                lock (_sync)
                {
                    // An estimate includes entries that wait for pruning, so a lower running number is
                    // closer unless it may be wrong.
                    if (_stale.Remove(token) || exact || live < _live[token]) { _live[token] = live; }
                    if (exact) { _estimated.Remove(token); }
                    else { _estimated.Add(token); }
                }
            }
            return marked;
        }

        private sealed class DebugView
        {
            private readonly PostingCounts _target;

            public DebugView(PostingCounts value)
            {
                _target = value;
            }

            public ulong IndexId => _target.IndexId;
        }
    }

    // Merge selected label or type ranges by entity identity. Charge the first head of every
    // range and each replacement before reading the key. Advance the winning cursor only on
    // the next request so LIMIT can stop without paying for a posting it will never use.
    [DebuggerDisplay("Posting for {Token}")]
    [DebuggerTypeProxy(typeof(PostingUnion.DebugView))]
    private sealed class PostingUnion : IDisposable
    {
        private readonly GraphStore _store;
        private readonly ulong _indexId;
        private readonly Guid[] _tokens;
        private readonly TransactionSnapshot _snapshot;
        private readonly Action? _visit;
        private readonly Action<long>? _reserve;
        private readonly CancellationToken _cancellationToken;
        private readonly List<BTreeCursor> _cursors;
        private readonly PriorityQueue<(BTreeCursor Cursor, Guid Token), ulong> _heads;
        private (BTreeCursor Cursor, Guid Token) _current;

        internal PostingUnion(GraphStore store, ulong indexId, Guid[] tokens, TransactionSnapshot snapshot,
            Action? visit, Action<long>? reserve, CancellationToken cancellationToken)
        {
            _store = store;
            _indexId = indexId;
            _tokens = tokens;
            _snapshot = snapshot;
            _visit = visit;
            _reserve = reserve;
            _cancellationToken = cancellationToken;
            // Each range contributes at most one head, often the only one in the merge.
            _cursors = new(tokens.Length);
            _heads = new(tokens.Length);
        }

        public Guid Token => _current.Token;
        internal ulong Location => _current.Cursor.CurrentEntryReference;

        internal bool MoveNext(out ulong id)
        {
            if (_current.Cursor is not null) { Advance(_current); }
            else if (_cursors.Count == 0) { Open(); }
            if (!_heads.TryDequeue(out _current, out id)) { return false; }
            _cancellationToken.ThrowIfCancellationRequested();
            return true;
        }

        public void Dispose()
        {
            foreach (var cursor in _cursors) { cursor.DisposeAsync().GetAwaiter().GetResult(); }
        }

        private void Open()
        {
            var index = _store.ResolveIndex(_indexId);
            foreach (Guid token in _tokens)
            {
                _cancellationToken.ThrowIfCancellationRequested();
                // 64 owned 24-byte keys plus cursor, heap heads and entry-array overhead.
                _reserve?.Invoke(8192);
                var cursor = index.OpenCursor(_snapshot, PostingRange(token), cancellationToken: _cancellationToken);
                _cursors.Add(cursor);
                Advance((cursor, token));
            }
        }

        private void Advance((BTreeCursor Cursor, Guid Token) head)
        {
            // BTreeCursor moves complete synchronously and copy bounded batches. No page or latch
            // survives a move. Disposal releases the owned keys on every exit.
            if (!head.Cursor.MoveNextAsync(_cancellationToken).GetAwaiter().GetResult()) { return; }
            // The cursor stages the posting, possibly from its owned batch. Admit it before reading it.
            _visit?.Invoke();
            var key = head.Cursor.CurrentKey.Encoded.Span;
            if (key.Length != 24 || new Guid(key[..16], bigEndian: true) != head.Token)
            {
                throw new StorageCorruptionException(_indexId == labelsId
                    ? ErrorMessages.LabelPostingInvalid : ErrorMessages.RelationshipTypePostingInvalid);
            }
            _store.CountPostingRead(_indexId);
            _cancellationToken.ThrowIfCancellationRequested();
            _heads.Enqueue(head, BinaryPrimitives.ReadUInt64BigEndian(key[16..]));
        }

        private sealed class DebugView
        {
            private readonly PostingUnion _target;

            public DebugView(PostingUnion value)
            {
                _target = value;
            }

            public Guid Token => _target.Token;
        }
    }

    private void CountPostingRead(ulong indexId)
    {
        if (indexId == labelsId)
        {
            Interlocked.Increment(ref _labelEntriesVisited);
            OnLabelEntryRead?.Invoke();
        }
        else
        {
            Interlocked.Increment(ref _relationshipTypeEntriesVisited);
            OnRelationshipTypeEntryRead?.Invoke();
        }
    }
}
