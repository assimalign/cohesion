using System;
using System.Collections.Generic;

using Assimalign.Cohesion.Database.Protocol;

namespace Assimalign.Cohesion.Database.KeyValuePair.Protocol;

/// <summary>
/// Opens a streamed result: the column names and type identifiers of the rows that
/// follow. Row frames (<see cref="KeyValueProtocolMessageType.ResultRow"/>) carry each row
/// as shared tuple-codec bytes, one typed component per column.
/// </summary>
/// <param name="Columns">The columns: name plus the shared type identity byte.</param>
public sealed record ProtocolResultHeaderMessage(IReadOnlyList<(string Name, byte Type)> Columns)
{
    /// <summary>
    /// Encodes the message payload.
    /// </summary>
    /// <returns>The payload bytes for a <see cref="KeyValueProtocolMessageType.ResultHeader"/> frame.</returns>
    public byte[] Encode()
    {
        var buffer = new List<byte>(64);
        ProtocolPayload.WriteInt32(buffer, Columns.Count);

        foreach (var (name, type) in Columns)
        {
            ValidateType(type);
            ProtocolPayload.WriteString(buffer, name);
            buffer.Add(type);
        }

        return buffer.ToArray();
    }

    /// <summary>
    /// Decodes a result-header payload.
    /// </summary>
    /// <param name="payload">The frame payload.</param>
    /// <returns>The decoded message.</returns>
    /// <exception cref="ProtocolException">The payload is malformed.</exception>
    public static ProtocolResultHeaderMessage Decode(ReadOnlySpan<byte> payload)
    {
        int position = 0;
        int count = ProtocolPayload.ReadInt32(payload, ref position);

        if (count < 0 || count > (payload.Length - position) / 5)
        {
            throw new ProtocolException(ErrorMessages.ResultHeaderMessageDecodeProtocol);
        }

        var columns = new List<(string, byte)>(count);

        for (int i = 0; i < count; i++)
        {
            string name = ProtocolPayload.ReadString(payload, ref position);

            if (position >= payload.Length)
            {
                throw new ProtocolException(ErrorMessages.ResultHeaderMessageDecodeProtocol2);
            }

            ValidateType(payload[position]);
            columns.Add((name, payload[position++]));
        }

        return new ProtocolResultHeaderMessage(columns);
    }

    // The framing assembly has no Types dependency. Tags 21 through 23 are arrays and spatial values.
    private static void ValidateType(byte type)
    {
        if (type is 21 or 22 or 23) { throw new ProtocolException(ErrorMessages.ArrayUnsupported); }
    }
}
