using System;
using System.Buffers;
using System.Buffers.Binary;
using System.IO;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

namespace Assimalign.Cohesion.Database.Protocol.Internal;

/// <summary>
/// Reads frames from a stream: 5-byte header first, then exactly the declared
/// payload. The payload bound is enforced from the header before any payload
/// allocation, and a payload longer than <see cref="firstPayloadPart"/> gets its memory as its
/// bytes arrive, so an untrusted length prefix can never drive memory use.
/// </summary>
/// <remarks>
/// <para>
/// This is the reader that touches the transport, so it is the one that writes each frame it read
/// to the <c>Assimalign.Cohesion.Database.Protocol</c> event source (<c>FrameRead</c>, under the
/// <c>Frames</c> keyword): every other reader decorates one of these through its public member, so
/// each wire frame is reported once. The core is already asynchronous, so the trace adds one
/// enabled check per frame and nothing else while no listener takes it.
/// </para>
/// <para>
/// A peer may announce 16 MiB in five bytes and then send nothing, also before it has logged in.
/// The buffer therefore starts at 64 KiB and grows to sixteen times the bytes that arrived. Most
/// frames fit the first part and are read into one buffer of their own length. A frame of 16 MiB
/// costs two copies, 1.1 MiB together.
/// </para>
/// <para>
/// Only a borrowed payload uses the pool. A frame that the caller keeps grows through arrays of
/// its own, which are garbage once it is read. The pool would hold them while the caller works on
/// the frame.
/// </para>
/// </remarks>
[global::System.Diagnostics.DebuggerDisplay("ProtocolStreamFrameReader")]
[global::System.Diagnostics.DebuggerTypeProxy(typeof(global::Assimalign.Cohesion.Database.Protocol.Internal.ProtocolStreamFrameReader.DebugView))]
internal sealed class ProtocolStreamFrameReader : ProtocolFrameReader
{
    private const int firstPayloadPart = 64 * 1024;
    private const int payloadGrowth = 16;

    private readonly Stream _stream;
    private readonly bool _leaveOpen;
    private readonly byte[] _header = new byte[ProtocolFrameHeader.Size];
    private byte[]? _borrowedPayload;
    private bool _disposed;

    internal ProtocolStreamFrameReader(Stream stream, bool leaveOpen)
        : base(supportsBorrowedPayloads: true)
    {
        _stream = stream;
        _leaveOpen = leaveOpen;
    }

    /// <inheritdoc />
    protected override ValueTask<ProtocolFrame?> ReadFrameCoreAsync(CancellationToken cancellationToken)
        => ReadAsync(borrow: false, cancellationToken);

    protected override async ValueTask<bool> ReadBorrowedFrameCoreAsync(Action<ProtocolFrame> consume, CancellationToken cancellationToken)
    {
        try
        {
            ProtocolFrame? frame = await ReadAsync(borrow: true, cancellationToken).ConfigureAwait(false);
            if (frame is not { } value) { return false; }
            consume(value);
            return true;
        }
        finally
        {
            ReturnPayload();
        }
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private async ValueTask<ProtocolFrame?> ReadAsync(bool borrow, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ReturnPayload();
        int headerRead = await ReadUpToAsync(_header, cancellationToken).ConfigureAwait(false);

        if (headerRead == 0)
        {
            return null; // clean end of stream between frames
        }

        if (headerRead < ProtocolFrameHeader.Size)
        {
            throw new ProtocolException(ErrorMessages.StreamFrameReaderReadAsyncProtocol);
        }

        if (!ProtocolFrameHeader.TryParse(_header, out var header))
        {
            uint declared = BinaryPrimitives.ReadUInt32BigEndian(_header);
            throw new ProtocolException(
                string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.StreamFrameReaderReadAsyncProtocol2, declared, ProtocolFrameHeader.MaxPayloadLength));
        }

        if (header.PayloadLength == 0)
        {
            ProtocolEventSource.Log.FrameRead(header.Type, 0);
            return new ProtocolFrame(header.Type, ReadOnlyMemory<byte>.Empty);
        }

        int length = (int)header.PayloadLength;
        int capacity = Math.Min(length, firstPayloadPart);
        int received = 0;
        try
        {
            byte[] payload = CreatePayload(capacity, isPooled: borrow);
            while (true)
            {
                received += await ReadUpToAsync(payload.AsMemory(received, capacity - received), cancellationToken).ConfigureAwait(false);

                if (received < capacity)
                {
                    throw new ProtocolException(ErrorMessages.StreamFrameReaderReadAsyncProtocol3);
                }

                if (received == length)
                {
                    break;
                }

                capacity = Math.Min(length, capacity * payloadGrowth);
                payload = GrowPayload(payload, received, capacity, isPooled: borrow);
            }

            ProtocolEventSource.Log.FrameRead(header.Type, length);
            return new ProtocolFrame(header.Type, payload.AsMemory(0, length));
        }
        catch
        {
            ReturnPayload();
            throw;
        }
    }

    // A pooled buffer is recorded in the field, so it goes back once whatever ends the read.
    private byte[] CreatePayload(int capacity, bool isPooled)
    {
        return isPooled ? _borrowedPayload = ProtocolBufferPool.Rent(capacity) : new byte[capacity];
    }

    private byte[] GrowPayload(byte[] payload, int received, int capacity, bool isPooled)
    {
        byte[] larger = isPooled ? ProtocolBufferPool.Rent(capacity) : new byte[capacity];
        payload.AsSpan(0, received).CopyTo(larger);
        ReturnPayload();
        _borrowedPayload = isPooled ? larger : null;
        return larger;
    }

    /// <inheritdoc />
    protected override ValueTask DisposeAsyncCore()
    {
        if (_disposed) { return default; }
        _disposed = true;
        ReturnPayload();
        if (!_leaveOpen)
        {
            _stream.Dispose();
        }

        return default;
    }

    private void ReturnPayload()
    {
        if (_borrowedPayload is { } payload)
        {
            _borrowedPayload = null;
            ProtocolBufferPool.Return(payload);
        }
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private async ValueTask<int> ReadUpToAsync(Memory<byte> buffer, CancellationToken cancellationToken)
    {
        int total = 0;

        while (total < buffer.Length)
        {
            int read = await _stream.ReadAsync(buffer[total..], cancellationToken).ConfigureAwait(false);

            if (read == 0)
            {
                break;
            }

            total += read;
        }

        return total;
    }

    private sealed class DebugView
    {
        private readonly global::Assimalign.Cohesion.Database.Protocol.Internal.ProtocolStreamFrameReader _target;

        public DebugView(global::Assimalign.Cohesion.Database.Protocol.Internal.ProtocolStreamFrameReader value)
        {
            _target = value;
        }

        public bool SupportsBorrowedPayloads => _target.SupportsBorrowedPayloads;
    }
}
