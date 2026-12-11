using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Indexing.Internal;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Indexing;

/// <summary>
/// Reads one term's snapshot-visible postings in ascending reference order.
/// The caller keeps the snapshot pinned while the cursor is open.
/// </summary>
[DebuggerDisplay("PostingCursor")]
[DebuggerTypeProxy(typeof(DebugView))]
public sealed class PostingCursor : IAsyncDisposable
{
    private PostingIndex? _index;
    private IndexKey _term;
    private TransactionSnapshot? _snapshot;
    private PostingPosition _next;
    private PostingRecord[] _batch = new PostingRecord[1];
    private byte[] _payloads = new byte[PostingIndex.MaxPayloadLength];
    private int _slot = -1;
    private int _count;
    private bool _done;

    internal PostingCursor(PostingIndex index, TransactionSnapshot snapshot, IndexKey term, ulong startReference)
    {
        _index = index;
        _snapshot = snapshot;
        _term = new IndexKey(term.Encoded.ToArray());
        _next = new PostingPosition(startReference, 0);
    }

    /// <summary>
    /// Gets the reference at the current cursor position.
    /// </summary>
    public ulong CurrentEntryReference => Current.Reference;

    /// <summary>
    /// Gets a view into this cursor's owned batch, valid through the next move or disposal.
    /// </summary>
    public ReadOnlyMemory<byte> CurrentPayload => Current.Payload;

    private PostingRecord Current
    {
        get
        {
            ObjectDisposedException.ThrowIf(_index is null, this);
            if (_slot < 0 || _slot >= _count) { throw new InvalidOperationException(ErrorMessages.CursorNotPositioned); }
            return _batch[_slot];
        }
    }

    /// <summary>
    /// Advances to the next visible posting.
    /// </summary>
    /// <param name="cancellationToken">Cancels the move, including the wait for a read latch.</param>
    /// <returns>True when positioned on a posting.</returns>
    /// <exception cref="ObjectDisposedException">The cursor has been disposed.</exception>
    /// <exception cref="OperationCanceledException">The move was canceled.</exception>
    public ValueTask<bool> MoveNextAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_index is null, this);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (++_slot < _count) { return new(true); }
            if (!_done && _count != 0 && _batch.Length == 1)
            {
                _batch = new PostingRecord[BTreeCursor.BatchSize];
                _payloads = new byte[BTreeCursor.BatchSize * PostingIndex.MaxPayloadLength];
            }
            // A failed split can leave the last child short and end the scan early (#1835).
            // With a right neighbor, a stale bound can instead send us back to the same leaf.
            // Each ReadBatch checks cancellation on entering the latch and releases it before
            // retrying. A queued rollback takes precedence over new readers and restores the
            // bound. GetDocumentLength relies on that rollback for its uncancelable retry.
            // The snapshot still filters every posting returned in this window.
            while (!_done)
            {
                _count = _index.ReadBatch(_term, _snapshot!, ref _next, _batch, _payloads, out _done, cancellationToken);
                if (_count > 0)
                {
                    _slot = 0;
                    return new(true);
                }
            }
            _slot = -1;
            _count = 0;
            return new(false);
        }
        catch
        {
            // Release the owned batch and snapshot on every failure, including cancellation.
            Release();
            throw;
        }
    }

    /// <summary>
    /// Releases the batch and snapshot.
    /// </summary>
    /// <returns>A completed task.</returns>
    public ValueTask DisposeAsync()
    {
        Release();
        return default;
    }

    private void Release()
    {
        _index = null;
        _snapshot = null;
        _term = default;
        _batch = [];
        _payloads = [];
    }

    private sealed class DebugView
    {
        public DebugView(PostingCursor value) { _ = value; }
    }
}
