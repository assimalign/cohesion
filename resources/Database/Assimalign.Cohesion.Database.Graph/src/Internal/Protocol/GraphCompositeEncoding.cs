using System.IO;

using Assimalign.Cohesion.Database.Graph.Protocol.Internal;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Graph.Internal;

// Resource lookup stays in the engine and runs only on the linked algorithm's throw paths.
internal static class GraphCompositeEncoding
{
    internal static object? DecodeParameter(System.ReadOnlySpan<byte> payload, bool composite, ref bool containsArray)
    {
        if (!composite)
        {
            object? value = DatabaseValueCodec.DecodeComponent(payload);
            containsArray |= payload[0] == (byte)DatabaseType.Array;
            return value;
        }
        var decoded = GraphValueEncoding.Decode<GraphEncodingMessages>(payload);
        containsArray |= decoded.ContainsArray;
        return decoded.Value;
    }

    internal static void AppendScalar(DatabaseKeyWriter writer, object? value)
        => GraphValueEncoding.AppendScalar<GraphEncodingMessages>(writer, value);

    internal static int Measure(object? value) => GraphValueEncoding.Measure<GraphEncodingMessages>(value);
    internal static int ScalarLength(object? value) => GraphValueEncoding.ScalarLength<GraphEncodingMessages>(value);
    internal static void Write(BinaryWriter writer, object? value, int depth, ref int count, DatabaseKeyWriter scalarWriter)
        => GraphValueEncoding.Write<GraphEncodingMessages>(writer, value, depth, ref count, scalarWriter);

}
