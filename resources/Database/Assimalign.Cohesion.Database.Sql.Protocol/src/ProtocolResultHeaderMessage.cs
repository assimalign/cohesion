using System;
using System.Collections.Generic;

using Assimalign.Cohesion.Database.Protocol;

namespace Assimalign.Cohesion.Database.Sql.Protocol;

/// <summary>
/// Opens a streamed result: the column names and type identifiers of the rows that
/// follow. Row frames (<see cref="SqlProtocolMessageType.ResultRow"/>) carry each row
/// as shared tuple-codec bytes, one typed component per column.
/// </summary>
/// <param name="Columns">Column names, type bytes, optional lengths and array element types.</param>
public sealed record ProtocolResultHeaderMessage(IReadOnlyList<(string Name, byte Type, int? MaxLength, byte? ElementType)> Columns)
{
    // This framing assembly has no dependency on the type system. These are
    // the wire identifiers for Array and its closed set of scalar types.
    private const byte arrayTag = 21;

    private static bool IsElement(byte? type) => type is >= 1 and <= 19;

    // Spatial values have shared tuple tags but cannot be SQL result columns.
    private static void ValidateType(byte type)
    {
        if (type is 22 or 23) { throw new ProtocolException(ErrorMessages.SpatialColumnUnsupported); }
    }

    private const int formatMarker = -2;

    /// <summary>
    /// Encodes the message payload.
    /// </summary>
    /// <returns>The payload bytes for a <see cref="SqlProtocolMessageType.ResultHeader"/> frame.</returns>
    public byte[] Encode()
    {
        var buffer = new List<byte>(64);
        ProtocolPayload.WriteInt32(buffer, formatMarker); // SQL result-header format 2; no legacy reader.
        ProtocolPayload.WriteInt32(buffer, Columns.Count);

        foreach (var (name, type, maxLength, elementType) in Columns)
        {
            ValidateType(type);
            ProtocolPayload.WriteString(buffer, name);
            buffer.Add(type);
            ProtocolPayload.WriteInt32(buffer, maxLength ?? -1);
            if (type == arrayTag)
            {
                if (!IsElement(elementType)) { throw new ProtocolException(ErrorMessages.ArrayHeaderInvalid); }
                buffer.Add(elementType!.Value);
            }
            else if (elementType.HasValue) { throw new ProtocolException(ErrorMessages.ArrayHeaderInvalid); }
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
        if (ProtocolPayload.ReadInt32(payload, ref position) != formatMarker)
        {
            throw new ProtocolException(ErrorMessages.ResultHeaderMessageDecodeProtocol);
        }
        int count = ProtocolPayload.ReadInt32(payload, ref position);

        if (count < 0 || count > (payload.Length - position) / 9)
        {
            throw new ProtocolException(ErrorMessages.ResultHeaderMessageDecodeProtocol2);
        }

        var columns = new List<(string, byte, int?, byte?)>(count);

        for (int i = 0; i < count; i++)
        {
            string name = ProtocolPayload.ReadString(payload, ref position);

            if (position >= payload.Length)
            {
                throw new ProtocolException(ErrorMessages.ResultHeaderMessageDecodeProtocol3);
            }

            byte type = payload[position++];
            ValidateType(type);
            int length = ProtocolPayload.ReadInt32(payload, ref position);
            if (length < -1 || length == 0)
            {
                throw new ProtocolException(ErrorMessages.ResultHeaderMessageDecodeProtocol4);
            }
            byte? element = null;
            if (type == arrayTag)
            {
                if (position == payload.Length || !IsElement(payload[position]))
                {
                    throw new ProtocolException(ErrorMessages.ArrayHeaderInvalid);
                }
                element = payload[position++];
            }
            columns.Add((name, type, length == -1 ? null : length, element));
        }

        if (position != payload.Length)
        {
            throw new ProtocolException(ErrorMessages.ResultHeaderMessageDecodeProtocol5);
        }
        return new ProtocolResultHeaderMessage(columns);
    }
}
