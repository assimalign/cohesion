using System.IO;

using Assimalign.Cohesion.Database.Graph.Protocol.Internal;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Graph.Internal;

// Resource lookup stays in the engine and runs only on the linked algorithm's throw paths.
internal static class GraphCompositeEncoding
{
    internal static object? DecodeParameter(System.ReadOnlySpan<byte> payload, ref bool invalidScalar)
    {
        var decoded = GraphValueEncoding.Decode<GraphEncodingMessages>(payload);
        invalidScalar |= decoded.ContainsArray || decoded.ContainsVector || decoded.ContainsSpatial;
        return decoded.Value;
    }

    internal static void AppendScalar(DatabaseKeyWriter writer, object? value)
        => GraphValueEncoding.AppendScalar<GraphEncodingMessages>(writer, value);

    internal static int Measure(object? value, bool entities = false, GraphQueryMemory? memory = null)
    {
        int bytes = GraphValueEncoding.Measure<GraphEncodingMessages>(value, entities, memory);
        // A successful measurement visits every descendant of this root that the statement does not know.
        if (value is not null) { GraphQueryMemory.CallContainerTestHook?.Invoke(value, "measure"); }
        return bytes;
    }
    internal static int ScalarLength(object? value) => GraphValueEncoding.ScalarLength<GraphEncodingMessages>(value);
    internal static void Write(BinaryWriter writer, object? value, int depth, ref int count, DatabaseKeyWriter scalarWriter)
        => GraphValueEncoding.Write<GraphEncodingMessages>(writer, value, depth, ref count, scalarWriter, entities: true);

}
