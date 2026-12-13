using System;
using System.Buffers.Binary;

using Assimalign.Cohesion.Database.Protocol;

namespace Assimalign.Cohesion.Database.Sql.Protocol;

/// <summary>
/// Acknowledges delivery of CopyData frames since the start of this export.
/// </summary>
/// <param name="FrameCount">The cumulative number of frames fully written to the destination.</param>
public sealed record ProtocolCopyAcknowledgedMessage(long FrameCount)
{
    /// <summary>
    /// Encodes the cumulative count as a big-endian Int64.
    /// </summary>
    /// <returns>The eight-byte CopyAcknowledged payload.</returns>
    /// <exception cref="ProtocolException">The count is negative.</exception>
    public byte[] Encode()
    {
        if (FrameCount < 0) { throw new ProtocolException(ErrorMessages.CopyStreamInvalid); }
        var payload = new byte[sizeof(long)];
        BinaryPrimitives.WriteInt64BigEndian(payload, FrameCount);
        return payload;
    }

    /// <summary>
    /// Decodes the cumulative delivery count.
    /// </summary>
    /// <param name="payload">The exact CopyAcknowledged payload.</param>
    /// <returns>The decoded count.</returns>
    /// <exception cref="ProtocolException">The length is invalid or the count is negative.</exception>
    public static ProtocolCopyAcknowledgedMessage Decode(ReadOnlySpan<byte> payload)
    {
        if (payload.Length != sizeof(long)) { throw new ProtocolException(ErrorMessages.CopyStreamInvalid); }
        long frameCount = BinaryPrimitives.ReadInt64BigEndian(payload);
        if (frameCount < 0) { throw new ProtocolException(ErrorMessages.CopyStreamInvalid); }
        return new(frameCount);
    }
}
