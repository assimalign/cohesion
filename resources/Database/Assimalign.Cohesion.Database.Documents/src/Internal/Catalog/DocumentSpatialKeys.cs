using System;
using System.Buffers.Binary;
using System.Text.Json;

using Assimalign.Cohesion.Database.Indexing;

namespace Assimalign.Cohesion.Database.Documents.Internal;

internal static class DocumentSpatialKeys
{
    // The high three bits of a cell name face 0..5. Both prefixes use
    // face 6, beyond even the last leaf of a whole-sphere covering.
    private const byte missing = 0xC0;
    private const byte otherNull = 0xC1;

    internal static IndexKeyRange MissingRange { get; } = Range(missing);
    internal static IndexKeyRange NullRange { get; } = Range(otherNull);

    private static IndexKeyRange Range(byte prefix) =>
        new(new IndexKey(new byte[] { prefix }), new IndexKey(new byte[] { (byte)(prefix + 1) }), true, false);

    // Ordinal comparison is over UTF-16 code units. The ID is the last
    // component, so a shorter ID already sorts before its extensions.
    internal static IndexKey WithoutCell(JsonElement value, string id, Action<long> reserve)
    {
        int length = Math.Min(1 + 2 * id.Length, BTreeIndex.MaxKeyLength);
        reserve(32L + length);
        var key = new byte[length];
        key[0] = value.ValueKind == JsonValueKind.Undefined ? missing : otherNull;
        int units = (length - 1) / 2;
        for (int i = 0; i < units; i++)
        {
            BinaryPrimitives.WriteUInt16BigEndian(key.AsSpan(1 + 2 * i), id[i]);
        }
        // A full key ends halfway through the next unit. Keep its high
        // byte and let nearest break any remaining tie by the full ID.
        if (units < id.Length) { key[^1] = (byte)(id[units] >> 8); }
        return new IndexKey(key);
    }
}
