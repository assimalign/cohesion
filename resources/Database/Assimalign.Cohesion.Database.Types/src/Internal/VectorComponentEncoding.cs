using System;
using System.Buffers.Binary;

namespace Assimalign.Cohesion.Database.Types.Internal;

/// <summary>Encodes canonical finite coordinates and locates the aligned terminator of a vector component.</summary>
internal static class VectorComponentEncoding
{
    internal static void ValidateDimension(int dimension)
    {
        if (dimension is < 1 or > 16_000)
        {
            throw new DatabaseTypeException(ErrorMessages.VectorDimension);
        }
    }

    // Only this interval unfolds to finite floats. The negative-zero fold is excluded
    // so that every valid vector has a unique encoding.
    private static float DecodeCoordinate(uint folded)
    {
        if (folded is < 0x0080_0000u or > 0xff7f_ffffu or 0x7fff_ffffu)
        {
            throw new DatabaseTypeException(ErrorMessages.VectorInvalidCoordinate);
        }

        return KeyComponentEncoding.UnfoldSingle(folded);
    }

    internal static void Write(Span<byte> destination, ReadOnlySpan<float> coordinates)
    {
        foreach (float value in coordinates)
        {
            BinaryPrimitives.WriteUInt32BigEndian(destination, KeyComponentEncoding.FoldSingle(value));
            destination = destination[sizeof(uint)..];
        }

        BinaryPrimitives.WriteUInt32BigEndian(destination, 0);
    }

    internal static ReadOnlySpan<byte> TakeCoordinates(ReadOnlySpan<byte> source, scoped ref int position)
    {
        int start = position;
        int dimension = 0;
        while (source.Length - position >= sizeof(uint))
        {
            uint folded = BinaryPrimitives.ReadUInt32BigEndian(source[position..]);
            position += sizeof(uint);
            if (folded == 0)
            {
                ValidateDimension(dimension);
                return source.Slice(start, sizeof(uint) * dimension);
            }

            ValidateDimension(++dimension);
            DecodeCoordinate(folded);
        }

        throw new DatabaseTypeException(ErrorMessages.DatabaseKeyReaderTakeDatabaseType);
    }

    internal static DatabaseVector Decode(ReadOnlySpan<byte> payload)
    {
        var components = new float[payload.Length / sizeof(uint)];
        for (int i = 0; i < components.Length; i++)
        {
            uint folded = BinaryPrimitives.ReadUInt32BigEndian(payload);
            components[i] = DecodeCoordinate(folded);
            payload = payload[sizeof(uint)..];
        }

        return new DatabaseVector(components);
    }
}
