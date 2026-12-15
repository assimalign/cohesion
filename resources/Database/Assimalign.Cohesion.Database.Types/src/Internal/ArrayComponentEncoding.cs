using System;
using System.Buffers.Binary;
using System.Collections;

namespace Assimalign.Cohesion.Database.Types.Internal;

internal static class ArrayComponentEncoding
{
    internal static bool IsNull(ReadOnlySpan<byte> map, int i) => (map[i >> 3] & (1 << (i & 7))) != 0;

    internal static void Append(DatabaseKeyWriter writer, Array array)
    {
        DatabaseType element = ArrayElements.Identify(array);
        if (element == DatabaseType.Null) { throw new DatabaseTypeException(ErrorMessages.ArrayElementInvalid); }
        if (array.Length > ArrayElements.MaximumCount) { throw new DatabaseTypeException(ErrorMessages.ArrayCount); }

        IList values = array;
        Span<byte> count = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(count, values.Count);
        writer.WriteByte((byte)DatabaseType.Array);
        writer.WriteByte((byte)element);
        writer.WriteBytes(count);
        for (int start = 0; start < values.Count; start += 8)
        {
            byte bits = 0;
            for (int bit = 0; bit < 8 && start + bit < values.Count; bit++)
            {
                if (values[start + bit] is null) { bits |= (byte)(1 << bit); }
            }
            writer.WriteByte(bits);
        }

        var scalar = new DatabaseKeyWriter();
        for (int i = 0; i < values.Count; i++)
        {
            if (values[i] is not { } value) { continue; }
            scalar.Reset();
            // The declared byte[][] shape supplies binary element semantics for every byte[] alias.
            if (element == DatabaseType.Binary) { scalar.AppendBinary((byte[])value); }
            else { DatabaseValueCodec.Append(scalar, value); }
            writer.WriteBytes(scalar.WrittenSpan[1..]);
        }
    }
}
