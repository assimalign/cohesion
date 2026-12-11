using System;
using System.Buffers.Binary;

namespace Assimalign.Cohesion.Database.Types.Tests;

internal static class VectorEncodingCases
{
    internal static byte[] FromWords(params uint[] words)
    {
        var payload = new byte[1 + words.Length * sizeof(uint)];
        payload[0] = 20;
        for (int i = 0; i < words.Length; i++)
        {
            BinaryPrimitives.WriteUInt32BigEndian(payload.AsSpan(1 + i * sizeof(uint)), words[i]);
        }

        return payload;
    }

    internal static float[] Coordinates(Random random, int dimension)
    {
        var values = new float[dimension];
        for (int i = 0; i < values.Length; i++)
        {
            int bits = (int)random.NextInt64(int.MinValue, (long)int.MaxValue + 1);
            float value = BitConverter.Int32BitsToSingle(bits);
            values[i] = float.IsFinite(value) ? value : 0f;
        }

        return values;
    }
}
