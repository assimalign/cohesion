using System;
using System.Buffers.Binary;

namespace Assimalign.Cohesion.Database.Types.Internal;

/// <summary>
/// The form of a decimal in a row, an array and a message. It keeps the scale, so <c>1.50</c> stays <c>1.50</c>.
/// </summary>
/// <remarks>
/// One byte holds the sign and the scale and one the length of the coefficient, which follows with its lowest
/// byte first and without high zero bytes. A key has another form (<see cref="KeyComponentEncoding.WriteDecimal"/>),
/// because equal numbers must be equal keys. The first byte tells the two apart: a key starts with 0, 1 or 2.
/// </remarks>
internal static class DecimalValueEncoding
{
    internal const int MaximumScale = 28;
    private const byte marker = 0x20;
    private const byte negative = 0x40;
    private const int maximumLength = 12;

    /// <summary>
    /// Tells whether the component at the position has this form and not that of a key.
    /// </summary>
    internal static bool IsNext(ReadOnlySpan<byte> source, int position) => position < source.Length && (source[position] & marker) != 0;

    /// <summary>
    /// Appends a decimal without its tag. A negative zero loses its sign.
    /// </summary>
    internal static void Write(DatabaseKeyWriter writer, decimal value)
    {
        Span<int> bits = stackalloc int[4];
        decimal.GetBits(value, bits);
        Span<byte> bytes = stackalloc byte[2 + maximumLength];
        for (int i = 0; i < 3; i++) { BinaryPrimitives.WriteInt32LittleEndian(bytes[(2 + 4 * i)..], bits[i]); }
        int length = bytes[2..].LastIndexOfAnyExcept((byte)0) + 1;
        bytes[0] = (byte)(marker | (value < 0 ? negative : 0) | value.Scale);
        bytes[1] = (byte)length;
        writer.WriteBytes(bytes[..(2 + length)]);
    }

    /// <summary>
    /// Reads a decimal that <see cref="Write"/> wrote.
    /// </summary>
    internal static decimal Read(ReadOnlySpan<byte> source, ref int position)
    {
        byte first = source[position];
        var coefficient = Take(source, ref position);
        Span<byte> bytes = stackalloc byte[maximumLength];
        bytes.Clear();
        coefficient.CopyTo(bytes);
        return new decimal(BinaryPrimitives.ReadInt32LittleEndian(bytes), BinaryPrimitives.ReadInt32LittleEndian(bytes[4..]),
            BinaryPrimitives.ReadInt32LittleEndian(bytes[8..]), (first & negative) != 0, (byte)(first & (marker - 1)));
    }

    /// <summary>
    /// Advances past a decimal and returns its coefficient. Checks what <see cref="Read"/> checks.
    /// </summary>
    internal static ReadOnlySpan<byte> Take(ReadOnlySpan<byte> source, ref int position)
    {
        byte first = source[position];
        int length = source.Length - position < 2 ? -1 : source[position + 1];
        if ((first & ~(marker | negative | (marker - 1))) != 0 || (first & (marker - 1)) > MaximumScale ||
            (uint)length > maximumLength || source.Length - position - 2 < length ||
            // One decimal has one form.
            (length == 0 ? (first & negative) != 0 : source[position + 1 + length] == 0))
        {
            throw new DatabaseTypeException(ErrorMessages.DecimalMalformed);
        }
        var coefficient = source.Slice(position + 2, length);
        position += 2 + length;
        return coefficient;
    }
}
