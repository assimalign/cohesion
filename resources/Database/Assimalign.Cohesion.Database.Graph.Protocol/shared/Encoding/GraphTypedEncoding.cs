using System;
using System.Buffers.Binary;

using Assimalign.Cohesion.Database.Protocol;
using Assimalign.Cohesion.Database.Types;

// Deviates from the repo RootNamespace rule per design decision: linked encoding logic keeps its owning namespace in both assemblies.
namespace Assimalign.Cohesion.Database.Graph.Protocol.Internal;

// Shared by parameter, row and path framing. A vector carries exactly one shared
// component, including its type byte and aligned terminator.
internal static class GraphTypedEncoding
{
    internal static int Size(DatabaseVector vector) => 9 + 4 * vector.Dimension;
    internal static int Size(GraphPoint point) => point.Z.HasValue ? 29 : 21;

    internal static void Write(Span<byte> bytes, GraphPoint point)
    {
        BinaryPrimitives.WriteInt32LittleEndian(bytes, point.Srid);
        bytes[4] = point.Z.HasValue ? (byte)3 : (byte)2;
        BinaryPrimitives.WriteDoubleLittleEndian(bytes[5..], point.X);
        BinaryPrimitives.WriteDoubleLittleEndian(bytes[13..], point.Y);
        if (point.Z is { } z) { BinaryPrimitives.WriteDoubleLittleEndian(bytes[21..], z); }
    }

    internal static object Read<TMessages>(ref ReadOnlySpan<byte> bytes, bool vector)
        where TMessages : struct, IGraphEncodingMessages
    {
        try
        {
            if (bytes.Length < 5) { throw new ProtocolException(TMessages.CompositeMalformed); }
            int prefix = BinaryPrimitives.ReadInt32LittleEndian(bytes);
            if (vector)
            {
                if (prefix is < 9 or > 64_005 || prefix > bytes.Length - 4 || bytes[4] != (byte)DatabaseType.Vector)
                { throw new ProtocolException(TMessages.CompositeMalformed); }
                object value = DatabaseValueCodec.DecodeComponent(bytes.Slice(4, prefix))!;
                bytes = bytes[(4 + prefix)..];
                return value;
            }
            if (bytes[4] is not (2 or 3) || bytes.Length < 5 + 8 * bytes[4])
            { throw new ProtocolException(TMessages.CompositeMalformed); }
            double x = BinaryPrimitives.ReadDoubleLittleEndian(bytes[5..]);
            var point = GraphPoint.Create(prefix, x, BinaryPrimitives.ReadDoubleLittleEndian(bytes[13..]),
                bytes[4] == 3 ? BinaryPrimitives.ReadDoubleLittleEndian(bytes[21..]) : null);
            if (point.X != x) { throw new ProtocolException(TMessages.CompositeMalformed); }
            bytes = bytes[Size(point)..];
            return point;
        }
        catch (Exception error) when (error is DatabaseTypeException or ArgumentException)
        { throw new ProtocolException(TMessages.CompositeMalformed, error); }
    }
}
