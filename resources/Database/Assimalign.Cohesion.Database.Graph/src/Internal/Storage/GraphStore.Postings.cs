using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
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

    // The first posting creates the tree, so a rolled-back one can leave none.
    private long CountPostings(ulong indexId, Guid token, CancellationToken cancellationToken)
        => _indexes.TryGetIndex(indexId, treeName, out var index)
            ? index.CountRange(_livePostings, PostingRange(token), int.MaxValue, int.MaxValue, cancellationToken).Count : 0;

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

    // Writes and their undo adjust the count for the catalog identity in the key. An undo can
    // restart partway through and a failed write names no keys, so both mark ranges that the next
    // maintenance pass counts again. Planning reads the cache.
    [DebuggerDisplay("Posting counts for index {IndexId}")]
    [DebuggerTypeProxy(typeof(PostingCounts.DebugView))]
    private sealed class PostingCounts
    {
        private readonly object _sync = new();
        private readonly Dictionary<Guid, long> _live = new();
        private readonly HashSet<Guid> _stale = new();

        internal PostingCounts(ulong indexId)
        {
            IndexId = indexId;
        }

        public ulong IndexId { get; }

        internal long Sum(HashSet<Guid> tokens)
        {
            long total = 0;
            lock (_sync)
            {
                // A failed deletion keeps its decrement until the recount, so the next deletion can
                // take the count below zero. That must not offset another identity's cost.
                foreach (Guid token in tokens) { total += Math.Max(0, _live.GetValueOrDefault(token)); }
            }
            return total;
        }

        internal void Add(Guid token, int change)
        {
            lock (_sync) { CollectionsMarshal.GetValueRefOrAddDefault(_live, token, out _) += change; }
        }

        // A restarted undo can take the same change back twice, so the range is counted again.
        internal void Undo(ReadOnlySpan<byte> key, int change)
        {
            Guid token = new(key[..16], bigEndian: true);
            lock (_sync)
            {
                CollectionsMarshal.GetValueRefOrAddDefault(_live, token, out _) += change;
                _stale.Add(token);
            }
        }

        // A failed write restores its pages without naming the postings. The ledger calls
        // once per entry. Every marked token is in _live, so only the first call walks the keys.
        internal void MarkAll()
        {
            lock (_sync)
            {
                if (_stale.Count != _live.Count) { _stale.UnionWith(_live.Keys); }
            }
        }

        // A canceled or failed refresh leaves the remaining marks for the next one.
        internal int Refresh(GraphStore store, CancellationToken cancellationToken)
        {
            Guid[] tokens;
            lock (_sync)
            {
                if (_stale.Count == 0) { return 0; }
                tokens = _stale.ToArray();
            }
            // Release _sync before taking a tree latch. The apply gate excludes writers and undo.
            foreach (Guid token in tokens)
            {
                cancellationToken.ThrowIfCancellationRequested();
                long live = store.CountPostings(IndexId, token, cancellationToken);
                lock (_sync)
                {
                    _live[token] = live;
                    _stale.Remove(token);
                }
            }
            return tokens.Length;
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
