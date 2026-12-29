using System;
using System.IO;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Storage.Internal;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Blob.Internal;

[global::System.Diagnostics.DebuggerDisplay("BlobWriteStream")]
[global::System.Diagnostics.DebuggerTypeProxy(typeof(global::Assimalign.Cohesion.Database.Blob.Internal.BlobWriteStream.DebugView))]
internal sealed class BlobWriteStream : Stream
{
    private readonly BlobStorage _storage;
    private readonly TransactionCoordinator _coordinator;
    private readonly TransactionContext _context;
    private readonly Func<BlobContentReference, Func<StorageTransaction, ulong>?, ValueTask> _complete;
    private readonly Func<Exception, ValueTask> _abort;
    private readonly CancellationToken _lifetimeCancellation;
    private readonly byte[] _buffer = new byte[BlobChunkCodec.PayloadSize];
    // Complete chunks that no bracket has stored yet.
    private byte[][] _waiting = [];
    private int _waitingCount;
    private int _buffered;
    private long _length;
    private ulong _head;
    private ulong _tail;
    private uint _checksum = Crc32C.Begin();
    private bool _disposed;
    private bool _failed;

    /// <summary>Initializes a new instance of the <see cref="BlobWriteStream"/> class.</summary>
    /// <param name="storage">The blob storage that receives the persisted content chunks.</param>
    /// <param name="coordinator">The transaction coordinator that applies each bracket of chunks as a statement.</param>
    /// <param name="context">The transaction the upload writes under.</param>
    /// <param name="complete">
    /// The callback that publishes the upload. It gets the content reference and, unless every byte is
    /// stored already, the write of the last chunk, which returns the head of the content. The callback
    /// runs that write in the bracket of its own change, so a small upload is one change of the storage.
    /// </param>
    /// <param name="abort">The callback invoked with the failure when the upload fails.</param>
    /// <param name="lifetimeCancellation">The token that cancels the upload for the lifetime of its owner.</param>
    public BlobWriteStream(
        BlobStorage storage,
        TransactionCoordinator coordinator,
        TransactionContext context,
        Func<BlobContentReference, Func<StorageTransaction, ulong>?, ValueTask> complete,
        Func<Exception, ValueTask> abort,
        CancellationToken lifetimeCancellation)
    {
        _storage = storage;
        _coordinator = coordinator;
        _context = context;
        _complete = complete;
        _abort = abort;
        _lifetimeCancellation = lifetimeCancellation;
        _storage.RegisterWriteStream(context);
    }

    public override bool CanRead => false;
    public override bool CanSeek => false;
    public override bool CanWrite => !_disposed && !_failed;
    public override long Length => _length;
    public override long Position { get => _length; set => throw new NotSupportedException(); }

    public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

    public override void Write(ReadOnlySpan<byte> buffer)
    {
        EnsureWritable();
        bool previous = _context.BlockingCaller;
        _context.BlockingCaller = true;
        try
        {
            while (!buffer.IsEmpty)
            {
                _lifetimeCancellation.ThrowIfCancellationRequested();
                EnsureTransaction();
                int count = Math.Min(_buffer.Length - _buffered, buffer.Length);
                var content = buffer[..count];
                content.CopyTo(_buffer.AsSpan(_buffered));
                _checksum = Crc32C.Append(_checksum, content);
                _buffered += count;
                _length = checked(_length + count);
                buffer = buffer[count..];
                if (_buffered == _buffer.Length && EndChunk())
                {
                    PersistAsync(default).AsTask().GetAwaiter().GetResult();
                }
            }

            PersistAsync(default).AsTask().GetAwaiter().GetResult();
        }
        catch (Exception error)
        {
            FailAsync(error).AsTask().GetAwaiter().GetResult();
            throw;
        }
        finally { _context.BlockingCaller = previous; }
    }

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        EnsureWritable();
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            _lifetimeCancellation.ThrowIfCancellationRequested();
            while (!buffer.IsEmpty)
            {
                cancellationToken.ThrowIfCancellationRequested();
                _lifetimeCancellation.ThrowIfCancellationRequested();
                EnsureTransaction();
                int count = Math.Min(_buffer.Length - _buffered, buffer.Length);
                var content = buffer[..count];
                content.CopyTo(_buffer.AsMemory(_buffered));
                _checksum = Crc32C.Append(_checksum, content.Span);
                _buffered += count;
                _length = checked(_length + count);
                buffer = buffer[count..];
                if (_buffered == _buffer.Length && EndChunk())
                {
                    await PersistAsync(cancellationToken).ConfigureAwait(false);
                }
            }

            await PersistAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            await FailAsync(error).ConfigureAwait(false);
            throw;
        }
    }

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        => WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override void Flush()
    {
        bool previous = _context.BlockingCaller;
        _context.BlockingCaller = true;
        try { FlushAsync(default).GetAwaiter().GetResult(); }
        finally { _context.BlockingCaller = previous; }
    }

    public override async Task FlushAsync(CancellationToken cancellationToken)
    {
        EnsureWritable();
        try
        {
            if (_buffered != 0) { EndChunk(); }
            await PersistAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            await FailAsync(error).ConfigureAwait(false);
            throw;
        }
    }

    // Moves the buffered bytes into a chunk of their own. True when enough chunks wait for one bracket.
    private bool EndChunk()
    {
        if (_waitingCount == _waiting.Length)
        {
            Array.Resize(ref _waiting, _waitingCount == 0 ? 1 : BlobStorage.ChunksPerBracket);
        }
        _waiting[_waitingCount++] = BlobChunkCodec.Encode(_buffer.AsSpan(0, _buffered), _context.Sequence);
        _buffered = 0;
        return _waitingCount == BlobStorage.ChunksPerBracket;
    }

    private async ValueTask PersistAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _lifetimeCancellation.ThrowIfCancellationRequested();
        EnsureTransaction();
        if (_waitingCount == 0)
        {
            return;
        }

        // Admission can now wait for checkpoint recovery. Retain upload lifetime
        // cancellation during Flush/Dispose too, including a distinct per-call token.
        using var linked = _lifetimeCancellation.CanBeCanceled && cancellationToken.CanBeCanceled
            && cancellationToken != _lifetimeCancellation
            ? CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCancellation, cancellationToken) : null;
        cancellationToken = linked?.Token ?? (cancellationToken.CanBeCanceled ? cancellationToken : _lifetimeCancellation);

        await _coordinator.ApplyStatementAsync(_context, WriteChunks, cancellationToken).ConfigureAwait(false);
        Array.Clear(_waiting, 0, _waitingCount);
        _waitingCount = 0;
    }

    // Stores the waiting chunks behind the ones before them and returns the place of the first chunk of the content.
    private ulong WriteChunks(StorageTransaction bracket)
    {
        for (int index = 0; index < _waitingCount; index++)
        {
            var (page, slot) = _storage.InsertChunk(bracket, _waiting[index]);
            ulong location = BlobStorage.PackLocation(page, slot);
            if (_tail == 0)
            {
                _head = location;
            }
            else
            {
                var (tailPage, tailSlot) = BlobStorage.UnpackLocation(_tail);
                byte[] tail = index == 0 ? _storage.ReadEntry(tailPage, tailSlot).ToArray() : _waiting[index - 1];
                BlobChunkCodec.WriteNext(tail, location);
                _storage.UpdateEntry(bracket, tailPage, tailSlot, tail);
            }
            _coordinator.VersionStore.RecordCreated(_context.Sequence, page, slot);
            _tail = location;
        }
        return _head;
    }

    private void EnsureWritable()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_failed)
        {
            throw new BlobUploadException(ErrorMessages.UploadFailed);
        }
    }

    private void EnsureTransaction()
    {
        if (_context.State != TransactionState.Active)
        {
            throw new BlobUploadException(ErrorMessages.UploadTransactionInactive);
        }
    }

    private async ValueTask FailAsync(Exception error)
    {
        if (_failed)
        {
            return;
        }

        _failed = true;
        _storage.UnregisterWriteStream(_context);
        await _abort(error).ConfigureAwait(false);
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    private async ValueTask CompleteAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (_failed)
        {
            return;
        }

        try
        {
            _lifetimeCancellation.ThrowIfCancellationRequested();
            EnsureTransaction();
            if (_buffered != 0) { EndChunk(); }
            await _complete(new BlobContentReference(_head, _length, Crc32C.Finalize(_checksum)), _waitingCount == 0 ? null : WriteChunks)
                .ConfigureAwait(false);
        }
        catch (Exception error)
        {
            await FailAsync(error).ConfigureAwait(false);
            throw;
        }
        finally
        {
            if (!_failed) { _storage.UnregisterWriteStream(_context); }
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            // Completion can publish and commit through a pinned statement view.
            // Restore the setting for an explicit transaction that outlives us.
            bool previous = _context.BlockingCaller;
            _context.BlockingCaller = true;
            try { CompleteAsync().AsTask().GetAwaiter().GetResult(); }
            finally { _context.BlockingCaller = previous; }
        }

        base.Dispose(disposing);
    }

    public override async ValueTask DisposeAsync()
    {
        await CompleteAsync().ConfigureAwait(false);
        GC.SuppressFinalize(this);
    }

    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();

    private sealed class DebugView
    {
        private readonly global::Assimalign.Cohesion.Database.Blob.Internal.BlobWriteStream _target;

        public DebugView(global::Assimalign.Cohesion.Database.Blob.Internal.BlobWriteStream value)
        {
            _target = value;
        }

        public bool CanRead => _target.CanRead;
        public bool CanSeek => _target.CanSeek;
        public bool CanWrite => _target.CanWrite;
        public long Length => _target.Length;
        public long Position => _target.Position;
    }
}
