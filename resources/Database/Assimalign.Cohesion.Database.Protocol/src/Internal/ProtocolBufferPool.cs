using System;
using System.Buffers;

namespace Assimalign.Cohesion.Database.Protocol.Internal;

internal static class ProtocolBufferPool
{
    internal static byte[] Rent(int length)
    {
        byte[] buffer = ArrayPool<byte>.Shared.Rent(length);
        ProtocolEventSource.Log.BufferRented();
        return buffer;
    }

    internal static void Return(byte[] buffer) => Return(buffer, buffer.Length);

    internal static void Return(byte[] buffer, int used)
    {
        buffer.AsSpan(0, used).Clear();
        ArrayPool<byte>.Shared.Return(buffer);
        ProtocolEventSource.Log.BufferReturned();
    }
}
