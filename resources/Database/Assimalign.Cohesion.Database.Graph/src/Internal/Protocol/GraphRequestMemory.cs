using System;
using System.Buffers.Binary;

using Assimalign.Cohesion.Database.Graph.Protocol.Internal;

namespace Assimalign.Cohesion.Database.Graph.Internal;

/// <summary>
/// Estimates what an encoded parameter needs once it is decoded, with the charges that
/// <see cref="GraphValueMemory"/> makes for a retained value.
/// </summary>
internal static class GraphRequestMemory
{
    /// <summary>
    /// Measures one encoded parameter. A malformed value counts as far as it can be read, because
    /// the decoder reads as far before it reports the fault.
    /// </summary>
    /// <param name="encoded">The complete encoded value.</param>
    /// <returns>The estimated bytes of the decoded value.</returns>
    internal static long Value(ReadOnlySpan<byte> encoded)
    {
        long bytes = 0;
        int count = 1;
        TryMeasure(ref encoded, 0, ref count, ref bytes);
        return bytes;
    }

    private static bool TryMeasure(ref ReadOnlySpan<byte> payload, int depth, ref int count, ref long bytes)
    {
        if (depth > GraphValueEncoding.MaxDepth || payload.IsEmpty) { return false; }
        byte tag = payload[0];
        payload = payload[1..];
        switch (tag)
        {
            case 0: // A scalar, or an array, a text, a shape: one component.
            case 8: // A vector: one component as well.
                if (!TryTake(ref payload, out var component)) { return false; }
                bytes += DatabaseRequestMemory.Component(component);
                return true;
            case 1:
            case 2:
                if (!BinaryPrimitives.TryReadInt32LittleEndian(payload, out int items)) { return false; }
                payload = payload[sizeof(int)..];
                // The decoder makes the container for its announced size after the same checks.
                if (items < 0 || items > GraphValueEncoding.MaxValueCount - count || items > payload.Length / (tag == 2 ? 5 : 1)) { return false; }
                count += items;
                bytes += tag == 2 ? 128 + 80L * items : 32 + 16L * items;
                for (int i = 0; i < items; i++)
                {
                    if (tag == 2)
                    {
                        if (!TryTake(ref payload, out var key)) { return false; }
                        bytes += 2L * key.Length;
                    }
                    if (!TryMeasure(ref payload, depth + 1, ref count, ref bytes)) { return false; }
                }
                return true;
            case 9: // A point: its reference system, then two or three coordinates.
                bytes += 64;
                return payload.Length > 4 && payload[4] is 2 or 3 && TrySkip(ref payload, 5 + 8 * payload[4]);
            default:
                bytes += 32;
                return tag switch
                {
                    >= 3 and <= 6 => TrySkip(ref payload, 1 << (tag - 3)),
                    7 => TrySkip(ref payload, 16),
                    _ => false,
                };
        }
    }

    private static bool TryTake(ref ReadOnlySpan<byte> payload, out ReadOnlySpan<byte> bytes)
    {
        bytes = default;
        if (!BinaryPrimitives.TryReadInt32LittleEndian(payload, out int length) || length < 0 || length > payload.Length - sizeof(int)) { return false; }
        bytes = payload.Slice(sizeof(int), length);
        payload = payload[(sizeof(int) + length)..];
        return true;
    }

    private static bool TrySkip(ref ReadOnlySpan<byte> payload, int length)
    {
        if (length > payload.Length) { return false; }
        payload = payload[length..];
        return true;
    }
}
