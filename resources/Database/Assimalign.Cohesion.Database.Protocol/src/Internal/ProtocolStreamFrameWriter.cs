using System;
using System.Buffers;
using System.Diagnostics.Tracing;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Assimalign.Cohesion.Database.Protocol.Internal;

/// <summary>
/// Writes frames individually or in bounded batches. The underlying stream can flush
/// on write; callers can also explicitly flush through this writer.
/// </summary>
/// <remarks>
/// This is the writer that touches the transport, so it is the one that writes each frame it wrote
/// to the <c>Assimalign.Cohesion.Database.Protocol</c> event source (<c>FrameWritten</c>, under the
/// <c>Frames</c> keyword): every other writer decorates one of these through its public member, so
/// each wire frame is reported once. The core is already asynchronous, so the trace adds one
/// enabled check per frame and nothing else while no listener takes it.
/// </remarks>
[global::System.Diagnostics.DebuggerDisplay("ProtocolStreamFrameWriter")]
[global::System.Diagnostics.DebuggerTypeProxy(typeof(global::Assimalign.Cohesion.Database.Protocol.Internal.ProtocolStreamFrameWriter.DebugView))]
internal sealed class ProtocolStreamFrameWriter : ProtocolFrameWriter
{
    private readonly Stream _stream;
    private readonly bool _leaveOpen;
    private readonly byte[] _header = new byte[ProtocolFrameHeader.Size];
    private readonly int _maxBatchBytes;
    private readonly int _maxBatchFrames;
    private readonly bool _splitLargeFrames;
    private byte[]? _batch;
    private int _batchLength;
    private int _batchFrames;
    private bool _disposed;
    private bool _faulted;

    internal ProtocolStreamFrameWriter(Stream stream, bool leaveOpen, int maxBatchBytes = 0,
        int maxBatchFrames = 1, bool splitLargeFrames = false)
    {
        _stream = stream;
        _leaveOpen = leaveOpen;
        _maxBatchBytes = maxBatchBytes;
        _maxBatchFrames = maxBatchFrames;
        _splitLargeFrames = splitLargeFrames;
    }

    /// <inheritdoc />
    protected override async ValueTask WriteFrameCoreAsync(ProtocolFrame frame, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        cancellationToken.ThrowIfCancellationRequested();
        int length = ProtocolFrameHeader.Size + frame.Payload.Length;
        if (_maxBatchBytes != 0)
        {
            ThrowIfFaulted();
            if (_batchLength > _maxBatchBytes - length)
            {
                await SendBatchAsync(cancellationToken).ConfigureAwait(false);
            }
            if (length <= _maxBatchBytes)
            {
                EnsureCapacity(_batchLength + length);
                frame.Header.WriteTo(_batch.AsSpan(_batchLength));
                frame.Payload.CopyTo(_batch.AsMemory(_batchLength + ProtocolFrameHeader.Size));
                _batchLength += length;
                if (++_batchFrames == _maxBatchFrames || _batchLength == _maxBatchBytes)
                {
                    await SendBatchAsync(cancellationToken).ConfigureAwait(false);
                }
                return;
            }
            if (_splitLargeFrames)
            {
                await SendLargeFrameAsync(frame, cancellationToken).ConfigureAwait(false);
                return;
            }
        }
        // The payload bound is checked by the base's public WriteFrameAsync before this core runs
        // (owner decision 29 of 2026-10-06), so every frame that reaches here is within it.
        if (frame.Payload.IsEmpty)
        {
            frame.Header.WriteTo(_header);
            if (_maxBatchBytes != 0) { ProtocolEventSource.Log.TransportWrite(); }
            try { await _stream.WriteAsync(_header, cancellationToken).ConfigureAwait(false); }
            catch when (_maxBatchBytes != 0) { _faulted = true; throw; }
        }
        else
        {
            byte[] buffer = _maxBatchBytes != 0
                ? ProtocolBufferPool.Rent(length) : ArrayPool<byte>.Shared.Rent(length);
            try
            {
                frame.Header.WriteTo(buffer);
                frame.Payload.CopyTo(buffer.AsMemory(ProtocolFrameHeader.Size));
                if (_maxBatchBytes != 0) { ProtocolEventSource.Log.TransportWrite(); }
                await _stream.WriteAsync(buffer.AsMemory(0, length), cancellationToken).ConfigureAwait(false);
            }
            catch when (_maxBatchBytes != 0) { _faulted = true; throw; }
            finally
            {
                if (_maxBatchBytes != 0) { ProtocolBufferPool.Return(buffer, length); }
                else { ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }
            }
        }

        ProtocolEventSource.Log.FrameWritten(frame.Type, frame.Payload.Length);
    }

    /// <inheritdoc />
    protected override async ValueTask FlushCoreAsync(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_maxBatchBytes != 0) { ThrowIfFaulted(); }
        await SendBatchAsync(cancellationToken).ConfigureAwait(false);
        ReleaseBatch();
        if (_maxBatchBytes != 0) { ProtocolEventSource.Log.TransportFlush(); }
        // A completed batch write established complete frame boundaries. Cancellation of
        // this separate flush still permits the session's best-effort terminal notice.
        await _stream.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    private void EnsureCapacity(int length)
    {
        if (_batch is { } current && current.Length >= length) { return; }

        // Grow with the answer. ArrayPool rounds up to its next size class.
        byte[] larger = ProtocolBufferPool.Rent(Math.Min(_maxBatchBytes, Math.Max(256, length)));
        if (_batch is { } previous)
        {
            previous.AsSpan(0, _batchLength).CopyTo(larger);
            ProtocolBufferPool.Return(previous, _batchLength);
        }
        _batch = larger;
    }

    private void ReleaseBatch()
    {
        if (_batch is not { } batch) { return; }
        _batch = null;
        ProtocolBufferPool.Return(batch, _batchLength);
        _batchLength = 0;
        _batchFrames = 0;
    }

    // A channel limits every transport write, including a single large frame.
    // Copy its header and the first part together, then write from the caller's
    // memory while it still owns the frame. Trace only the completed frame.
    private async ValueTask SendLargeFrameAsync(ProtocolFrame frame, CancellationToken cancellationToken)
    {
        EnsureCapacity(_maxBatchBytes);
        _batchLength = _maxBatchBytes;
        try
        {
            frame.Header.WriteTo(_batch);
            int first = _maxBatchBytes - ProtocolFrameHeader.Size;
            frame.Payload[..first].CopyTo(_batch.AsMemory(ProtocolFrameHeader.Size));
            ProtocolEventSource.Log.TransportWrite();
            await _stream.WriteAsync(_batch.AsMemory(0, _maxBatchBytes), cancellationToken).ConfigureAwait(false);
            ReadOnlyMemory<byte> remaining = frame.Payload[first..];
            while (!remaining.IsEmpty)
            {
                int take = Math.Min(remaining.Length, _maxBatchBytes);
                ProtocolEventSource.Log.TransportWrite();
                await _stream.WriteAsync(remaining[..take], cancellationToken).ConfigureAwait(false);
                remaining = remaining[take..];
            }
            ProtocolEventSource.Log.FrameWritten(frame.Type, frame.Payload.Length);
        }
        catch
        {
            _faulted = true;
            throw;
        }
        finally
        {
            ReleaseBatch();
        }
    }

    private async ValueTask SendBatchAsync(CancellationToken cancellationToken)
    {
        if (_batchLength == 0) { return; }
        int length = _batchLength;
        // One session flow owns the writer; no latch is held during transport backpressure.
        // The server joins its pump before disposal returns this buffer to the pool.
        _batchLength = 0;
        _batchFrames = 0;
        try
        {
            ProtocolEventSource.Log.TransportWrite();
            await _stream.WriteAsync(_batch!.AsMemory(0, length), cancellationToken).ConfigureAwait(false);
            if (!ProtocolEventSource.Log.IsEnabled(EventLevel.Verbose, ProtocolEventSource.Keywords.Frames)) { return; }
            int position = 0;
            while (position < length)
            {
                ProtocolFrameHeader.TryParse(_batch.AsSpan(position), out var header);
                ProtocolEventSource.Log.FrameWritten(header.Type, (int)header.PayloadLength);
                position += ProtocolFrameHeader.Size + (int)header.PayloadLength;
            }
        }
        catch
        {
            // A stream failure can follow a partial write, or cancellation before any bytes.
            // Accepted frames cannot safely be retried or followed by another result.
            _faulted = true;
            throw;
        }
        finally
        {
            _batch!.AsSpan(0, length).Clear();
            if (_faulted) { ReleaseBatch(); }
        }
    }

    private void ThrowIfFaulted()
    {
        if (_faulted) { throw new IOException(ErrorMessages.FrameWriterFaulted); }
    }

    /// <inheritdoc />
    protected override ValueTask DisposeAsyncCore()
    {
        if (_disposed) { return default; }
        _disposed = true;
        ReleaseBatch();
        if (!_leaveOpen)
        {
            _stream.Dispose();
        }

        return default;
    }

    private sealed class DebugView
    {
        public DebugView(global::Assimalign.Cohesion.Database.Protocol.Internal.ProtocolStreamFrameWriter value)
        {
            _ = value;
        }
    }
}
