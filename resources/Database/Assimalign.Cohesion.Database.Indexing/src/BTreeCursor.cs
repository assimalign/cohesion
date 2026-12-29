using System;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Transactions;
using Assimalign.Cohesion.Database.Indexing.Internal;

namespace Assimalign.Cohesion.Database.Indexing;

/// <summary>
/// Scans snapshot-visible entries or every stored version in the selected direction.
/// </summary>
/// <remarks>
/// Reads bounded batches and retains owned keys and payloads, never pages or latches between calls.
/// For a snapshot scan, keep the snapshot pinned and collect mutation targets before writing.
/// For a scan of stored versions, hold the lock that excludes writers throughout enumeration.
/// Instances support one reader at a time. Concurrent moves and disposal are unsupported.
/// </remarks>
[global::System.Diagnostics.DebuggerDisplay("BTreeCursor")]
[global::System.Diagnostics.DebuggerTypeProxy(typeof(global::Assimalign.Cohesion.Database.Indexing.BTreeCursor.DebugView))]
public sealed class BTreeCursor : IAsyncDisposable
{
    internal const int BatchSize = 64;
    internal const int ExaminationLimit = 256;
    internal const int BatchBytes = 32 * 1024;

    // A null index also marks disposal. The cursor needs no separate flag.
    private BTreeIndex? _index;
    private readonly CancellationToken _openingToken;
    private int _position = -1;
    private Entry[] _entries = [];
    private byte _batches;
    private BTreeEntryVersion[]? _versions;
    private TransactionSequence[]? _deleters;
    private Position _continuation;

    internal BTreeCursor(BTreeIndex index, TransactionSnapshot? snapshot, IndexKeyRange range,
        bool reverse, bool versions, CancellationToken cancellationToken)
    {
        _index = index;
        _versions = versions ? [] : null;
        _deleters = snapshot is null ? [] : null;
        Snapshot = snapshot;
        // IndexKey accepts borrowed memory. Bounds must stay fixed for the cursor's lifetime.
        Range = new IndexKeyRange(
            range.Start is { } start ? new IndexKey(start.Encoded.ToArray()) : null,
            range.End is { } end ? new IndexKey(end.Encoded.ToArray()) : null,
            range.IsStartInclusive, range.IsEndInclusive);
        Reverse = reverse;
        _openingToken = cancellationToken;
    }

    internal TransactionSnapshot? Snapshot { get; private set; }
    internal IndexKeyRange Range { get; private set; }
    internal bool Reverse { get; }
    internal Entry[] Entries => _entries;
    internal Position? Continuation
    {
        get => _continuation.Bytes is null ? null : _continuation;
        set => _continuation = value.GetValueOrDefault();
    }
    internal BTreeEntryOrder.Separator? Boundary { get; set; }
    internal int Count { get; set; }
    internal bool Completed { get; set; }
    // Per-cursor work counts, visible only to this assembly's tests; no process-global hot counter.
    internal long PagesVisited { get; set; }
    internal long EntriesExamined { get; set; }
    internal Action? BatchRead { get; set; }
    // The first result is commonly a probe (notably Graph type discovery). Grow only
    // after it is consumed, without exposing a batching policy across assemblies.
    internal int BatchSizeOverride { get; set; }
    internal int ReadLimit => BatchSizeOverride > 0 ? BatchSizeOverride
        : _batches == 0 ? 1 : _batches == 1 ? BatchSize : int.MaxValue;
    internal bool HasPayloadStorage { get; private set; }

    // Only the slice descriptors are reused. A retained slice owns the bytes copied
    // from one leaf, independently of the cursor and all later page mutations.
    // Keep the bounds of the owned slice beside the step. A null array marks
    // no position, leaving room in the cursor for the optional version array.
    internal readonly record struct Position(byte[] Bytes, ushort Offset, ushort Length, uint Step,
        ulong EntryReference, ulong Writer)
    {
        internal ReadOnlyMemory<byte> Key => Bytes.AsMemory(Offset, Length);
    }

    internal readonly record struct Entry(byte[] Bytes, ushort Offset, ushort KeyLength, ushort PayloadLength,
        ulong EntryReference)
    {
        internal ReadOnlyMemory<byte> Key => Bytes.AsMemory(Offset, KeyLength);
        internal ReadOnlyMemory<byte> Payload => PayloadLength == 0 ? default
            : Bytes.AsMemory(Offset + KeyLength, PayloadLength);
    }

    /// <summary>
    /// Gets the key at the current position.
    /// </summary>
    /// <remarks>The returned memory remains valid after advancing or disposing the cursor.</remarks>
    /// <exception cref="InvalidOperationException">The cursor is not positioned on an entry.</exception>
    /// <exception cref="ObjectDisposedException">The cursor is disposed.</exception>
    public IndexKey CurrentKey
    {
        get { EnsurePositioned(); return new IndexKey(Entries[_position].Key); }
    }

    /// <summary>Gets the entry reference at the current position.</summary>
    /// <exception cref="InvalidOperationException">The cursor is not positioned on an entry.</exception>
    /// <exception cref="ObjectDisposedException">The cursor is disposed.</exception>
    public ulong CurrentEntryReference
    {
        get { EnsurePositioned(); return Entries[_position].EntryReference; }
    }

    /// <summary>Gets the owned payload at the current position, or empty memory.</summary>
    /// <remarks>The returned memory remains valid after advancing or disposing the cursor.</remarks>
    /// <exception cref="InvalidOperationException">The cursor is not positioned on an entry.</exception>
    /// <exception cref="ObjectDisposedException">The cursor is disposed.</exception>
    public ReadOnlyMemory<byte> CurrentPayload
    {
        get { EnsurePositioned(); return Entries[_position].Payload; }
    }

    /// <summary>
    /// Gets the writer and step on a stored version cursor or a snapshot cursor with versions.
    /// </summary>
    /// <exception cref="InvalidOperationException">No entry is current or versions were omitted.</exception>
    /// <exception cref="ObjectDisposedException">The cursor is disposed.</exception>
    public BTreeEntryVersion CurrentVersion
    {
        get
        {
            EnsurePositioned();
            if (_versions is null) { throw new InvalidOperationException(ErrorMessages.CursorVersionsRequired); }
            return _versions[_position];
        }
    }

    /// <summary>
    /// Gets the transaction that ended this version, or <see cref="TransactionSequence.None"/>
    /// if the version is live.
    /// </summary>
    /// <exception cref="InvalidOperationException">
    /// No entry is current or this is a snapshot cursor.
    /// </exception>
    /// <exception cref="ObjectDisposedException">The cursor is disposed.</exception>
    public TransactionSequence CurrentDeleter
    {
        get
        {
            EnsurePositioned();
            if (_deleters is null)
            {
                throw new InvalidOperationException(ErrorMessages.CursorDeletersRequired);
            }
            return _deleters[_position];
        }
    }

    internal Span<Entry> Reserve(int count, bool hasPayload, out Span<BTreeEntryVersion> versions,
        out Span<TransactionSequence> deleters)
    {
        HasPayloadStorage |= hasPayload;
        int start = Count;
        Count += count;
        if (Count > _entries.Length)
        {
            // No entries survive a batch. Only copy descriptors for earlier leaves
            // of this batch when another leaf takes it beyond the current capacity.
            if (start == 0) { _entries = new Entry[Count]; }
            else { Array.Resize(ref _entries, Math.Max(Count, Math.Min(start * 2, ReadLimit))); }
            if (_versions is not null) { Array.Resize(ref _versions, _entries.Length); }
            if (_deleters is not null) { Array.Resize(ref _deleters, _entries.Length); }
        }
        versions = _versions is null ? default : _versions.AsSpan(start, count);
        deleters = _deleters is null ? default : _deleters.AsSpan(start, count);
        return _entries.AsSpan(start, count);
    }

    /// <summary>
    /// Advances to the next matching entry, reading another batch when needed.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token for this move, in addition to the opening token.</param>
    /// <returns>True when positioned on an entry; false after exhaustion.</returns>
    /// <exception cref="ObjectDisposedException">The cursor is disposed.</exception>
    /// <exception cref="OperationCanceledException">Either token is canceled. The cursor is disposed.</exception>
    /// <exception cref="IndexCorruptionException">An index page is damaged. The cursor is disposed.</exception>
    /// <remarks>A failed move releases its batch and disposes the cursor. Storage errors propagate.</remarks>
    public ValueTask<bool> MoveNextAsync(CancellationToken cancellationToken = default)
    {
        if (_position + 1 < Count && !_openingToken.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            _position++;
            return new ValueTask<bool>(true);
        }
        return ReadNext(cancellationToken);
    }

    private ValueTask<bool> ReadNext(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_index is null, this);
        try
        {
            _openingToken.ThrowIfCancellationRequested();
            cancellationToken.ThrowIfCancellationRequested();
            Array.Clear(_entries, 0, Count);
            Count = 0;
            _position = -1;
            using var linked = _openingToken.CanBeCanceled && cancellationToken.CanBeCanceled && _openingToken != cancellationToken
                ? CancellationTokenSource.CreateLinkedTokenSource(_openingToken, cancellationToken) : null;
            var token = linked?.Token ?? (_openingToken.CanBeCanceled ? _openingToken : cancellationToken);
            while (!Completed && Count == 0)
            {
                _index.ReadCursorBatch(this, token);
                if (Count > 0 && _batches < 2) { _batches++; }
                BatchRead?.Invoke(); // Test seam, after every page pin and the tree latch have left.
            }
            if (Count == 0) { Continuation = null; return new ValueTask<bool>(false); }
            _position = 0;
            return new ValueTask<bool>(true);
        }
        catch
        {
            // Cleanup for every failure, including cancellation and storage exceptions.
            Release();
            throw;
        }
    }

    /// <summary>Releases the owned batch and snapshot reference. Repeated disposal is harmless.</summary>
    /// <returns>A completed task.</returns>
    public ValueTask DisposeAsync()
    {
        Release();
        return default;
    }

    private void Release()
    {
        _entries = [];
        _versions = null;
        _deleters = null;
        HasPayloadStorage = false;
        Continuation = null;
        Boundary = null;
        Snapshot = null;
        Range = default;
        _index = null;
        BatchRead = null;
        _position = -1;
        Count = 0;
    }

    private void EnsurePositioned()
    {
        if ((uint)_position < (uint)Count) { return; }
        ObjectDisposedException.ThrowIf(_index is null, this);
        throw new InvalidOperationException(ErrorMessages.CursorNotPositioned);
    }

    private sealed class DebugView
    {
        public DebugView(global::Assimalign.Cohesion.Database.Indexing.BTreeCursor value)
        {
            _ = value;
        }
    }
}
