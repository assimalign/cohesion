using System;
using System.Buffers.Binary;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Assimalign.Cohesion.Database.Protocol.Tests;

/// <summary>
/// One frame whose payload arrives in parts. It keeps the size of the largest payload buffer the
/// reader offered: the bytes already read plus the room it still had.
/// </summary>
internal sealed class ArrivingPayloadStream : MemoryStream
{
    private readonly int _partLength;

    internal ArrivingPayloadStream(int announcedLength, byte[] payload, int partLength)
    {
        Span<byte> header = stackalloc byte[ProtocolFrameHeader.Size];
        BinaryPrimitives.WriteUInt32BigEndian(header, (uint)announcedLength);
        header[4] = (byte)ProtocolMessageType.Error;
        Write(header);
        Write(payload);
        Position = 0;
        _partLength = partLength;
    }

    internal long LargestBuffer { get; private set; }

    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (Position >= ProtocolFrameHeader.Size)
        {
            LargestBuffer = Math.Max(LargestBuffer, Position - ProtocolFrameHeader.Size + buffer.Length);
        }

        return base.ReadAsync(buffer[..Math.Min(buffer.Length, _partLength)], cancellationToken);
    }
}
