using System;
using System.Buffers.Binary;

using Assimalign.Cohesion.Database.Protocol;

namespace Assimalign.Cohesion.Database.Sql.Protocol;

/// <summary>
/// Opens a SQL export and advertises the server's delivery window.
/// </summary>
/// <param name="WindowSize">The maximum number of outstanding CopyData frames.</param>
public sealed record ProtocolCopyStartMessage(int WindowSize)
{
    /// <summary>
    /// Encodes the window as a big-endian Int32.
    /// </summary>
    /// <returns>The four-byte CopyStart payload.</returns>
    /// <exception cref="ProtocolException">The window is zero or negative.</exception>
    public byte[] Encode()
    {
        if (WindowSize <= 0) { throw new ProtocolException(ErrorMessages.CopyStreamInvalid); }
        var payload = new byte[sizeof(int)];
        BinaryPrimitives.WriteInt32BigEndian(payload, WindowSize);
        return payload;
    }

    /// <summary>
    /// Decodes the delivery window.
    /// </summary>
    /// <param name="payload">The exact CopyStart payload.</param>
    /// <returns>The decoded window.</returns>
    /// <exception cref="ProtocolException">The length is invalid or the window is zero or negative.</exception>
    public static ProtocolCopyStartMessage Decode(ReadOnlySpan<byte> payload)
    {
        if (payload.Length != sizeof(int)) { throw new ProtocolException(ErrorMessages.CopyStreamInvalid); }
        int windowSize = BinaryPrimitives.ReadInt32BigEndian(payload);
        if (windowSize <= 0) { throw new ProtocolException(ErrorMessages.CopyStreamInvalid); }
        return new(windowSize);
    }
}
