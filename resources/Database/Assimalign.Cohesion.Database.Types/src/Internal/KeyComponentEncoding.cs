using System;
using System.Buffers.Binary;
using System.Globalization;
using System.Text.Unicode;

namespace Assimalign.Cohesion.Database.Types.Internal;

/// <summary>
/// Shared low-level helpers for the order-preserving key component encodings used by
/// <see cref="DatabaseKeyWriter"/> and <see cref="DatabaseKeyReader"/>.
/// </summary>
/// <remarks>
/// Variable-length byte payloads use zero-escaping: <c>0x00</c> becomes
/// <c>0x00 0xFF</c> and the component terminator is <c>0x00 0x00</c>, which keeps
/// byte-wise comparison of encoded components identical to comparison of the raw
/// payloads while making component boundaries unambiguous.
/// </remarks>
internal static class KeyComponentEncoding
{
    internal const byte Escape = 0x00;
    internal const byte EscapedZero = 0xFF;
    internal const byte Terminator = 0x00;

    /// <summary>
    /// Appends an escaped, terminated byte payload.
    /// </summary>
    internal static void WriteEscaped(DatabaseKeyWriter writer, ReadOnlySpan<byte> payload)
    {
        int zero;
        while ((zero = payload.IndexOf(Escape)) >= 0)
        {
            writer.WriteBytes(payload[..(zero + 1)]);
            writer.WriteByte(EscapedZero);
            payload = payload[(zero + 1)..];
        }

        writer.WriteBytes(payload);
        writer.WriteByte(Escape);
        writer.WriteByte(Terminator);
    }

    // Typed reads must diagnose malformed framing before attempting UTF-8 decoding.
    // Count the escapes first so a binary result needs exactly one allocation.
    internal static ReadOnlySpan<byte> ReadEscaped(ReadOnlySpan<byte> source, ref int position, out int zeros)
    {
        int start = position;
        zeros = 0;
        while (true)
        {
            int run = source[position..].IndexOf(Escape);
            if (run < 0)
            {
                position = source.Length;
                throw new DatabaseTypeException(ErrorMessages.EncodingReadEscapedDatabaseType);
            }
            position += run + 1;
            if (position == source.Length)
            {
                throw new DatabaseTypeException(ErrorMessages.EncodingReadEscapedDatabaseType2);
            }
            byte marker = source[position++];
            if (marker == Terminator) { return source[start..(position - 2)]; }
            if (marker != EscapedZero)
            {
                throw new DatabaseTypeException(string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.EncodingReadEscapedDatabaseType3, marker));
            }
            zeros++;
        }
    }

    // Every call returns an array of its own, also an empty one: a caller may account for a value by its reference.
    internal static byte[] Unescape(ReadOnlySpan<byte> payload, int zeros)
    {
        var result = new byte[payload.Length - zeros];
        int written = 0;
        while (zeros-- > 0)
        {
            int length = payload.IndexOf(Escape) + 1;
            payload[..length].CopyTo(result.AsSpan(written));
            written += length;
            payload = payload[(length + 1)..];
        }
        payload.CopyTo(result.AsSpan(written));
        return result;
    }

    /// <summary>
    /// Advances <paramref name="position"/> past an escaped, terminated byte payload
    /// without copying it, validating the escape sequences exactly as
    /// <see cref="ReadEscaped"/> does.
    /// </summary>
    internal static void SkipEscaped(ReadOnlySpan<byte> source, ref int position, bool validateUtf8 = false)
    {
        while (true)
        {
            int escape = source[position..].IndexOf(Escape);
            if (escape < 0)
            {
                throw new DatabaseTypeException(ErrorMessages.EncodingReadEscapedDatabaseType);
            }

            // An escaped U+0000 always falls between scalars. Validate each run
            // in place, excluding the escape and terminator bytes.
            if (validateUtf8 && !Utf8.IsValid(source.Slice(position, escape)))
            {
                throw new DatabaseTypeException(ErrorMessages.StringUtf8Invalid);
            }

            position += escape + 1;
            if (position >= source.Length)
            {
                throw new DatabaseTypeException(ErrorMessages.EncodingReadEscapedDatabaseType2);
            }

            byte marker = source[position++];
            if (marker == Terminator)
            {
                return;
            }

            if (marker != EscapedZero)
            {
                throw new DatabaseTypeException(string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.EncodingReadEscapedDatabaseType3, marker));
            }
        }
    }

    /// <summary>
    /// Advances <paramref name="position"/> past a decimal written by
    /// <see cref="WriteDecimal"/> without parsing it, validating its sign byte, its
    /// digit bytes and its terminator exactly as <see cref="ReadDecimal"/> does.
    /// </summary>
    internal static void SkipDecimal(ReadOnlySpan<byte> source, ref int position)
    {
        if (position >= source.Length)
        {
            throw new DatabaseTypeException(ErrorMessages.EncodingSkipDecimalDatabaseType);
        }

        byte sign = source[position++];

        if (sign == decimalZero)
        {
            return;
        }

        if (sign is not (decimalNegative or decimalPositive))
        {
            throw new DatabaseTypeException(string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.EncodingSkipDecimalDatabaseType2, sign));
        }

        bool negative = sign == decimalNegative;

        if (position >= source.Length)
        {
            throw new DatabaseTypeException(ErrorMessages.EncodingSkipDecimalDatabaseType3);
        }

        position++;
        int digits = 0;

        while (true)
        {
            if (position >= source.Length)
            {
                throw new DatabaseTypeException(ErrorMessages.EncodingSkipDecimalDatabaseType4);
            }

            byte raw = source[position++];
            byte encoded = negative ? (byte)~raw : raw;

            if (encoded == 0x00)
            {
                break;
            }

            if (encoded is < 1 or > 10)
            {
                throw new DatabaseTypeException(string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.EncodingSkipDecimalDatabaseType5, raw));
            }

            digits++;
        }

        if (digits == 0)
        {
            throw new DatabaseTypeException(ErrorMessages.EncodingSkipDecimalDatabaseType6);
        }
    }

    /// <summary>
    /// Folds IEEE-754 double bits into an unsigned value whose ascending order matches
    /// the numeric total order (negatives reversed, sign bit flipped for positives).
    /// NaN canonicalizes above positive infinity; negative zero orders below zero.
    /// </summary>
    internal static ulong FoldDouble(double value)
    {
        // Canonical POSITIVE quiet NaN — .NET's double.NaN carries the sign bit,
        // which would fold below negative infinity instead of above positive.
        long bits = double.IsNaN(value)
            ? 0x7FF8_0000_0000_0000L
            : BitConverter.DoubleToInt64Bits(value);

        return bits < 0 ? (ulong)~bits : (ulong)bits | 0x8000_0000_0000_0000UL;
    }

    /// <summary>
    /// Reverses <see cref="FoldDouble"/>.
    /// </summary>
    internal static double UnfoldDouble(ulong folded)
    {
        long bits = (folded & 0x8000_0000_0000_0000UL) != 0
            ? (long)(folded & 0x7FFF_FFFF_FFFF_FFFFUL)
            : ~(long)folded;
        return BitConverter.Int64BitsToDouble(bits);
    }

    /// <summary>
    /// Folds IEEE-754 single bits (see <see cref="FoldDouble"/>).
    /// </summary>
    internal static uint FoldSingle(float value)
    {
        // Canonical positive quiet NaN (see FoldDouble).
        int bits = float.IsNaN(value)
            ? 0x7FC0_0000
            : BitConverter.SingleToInt32Bits(value);

        return bits < 0 ? (uint)~bits : (uint)bits | 0x8000_0000u;
    }

    /// <summary>
    /// Reverses <see cref="FoldSingle"/>.
    /// </summary>
    internal static float UnfoldSingle(uint folded)
    {
        int bits = (folded & 0x8000_0000u) != 0
            ? (int)(folded & 0x7FFF_FFFFu)
            : ~(int)folded;
        return BitConverter.Int32BitsToSingle(bits);
    }

    private const byte decimalNegative = 0;
    private const byte decimalZero = 1;
    private const byte decimalPositive = 2;
    private const int decimalExponentBias = 64;
    private const int maximumDecimalDigits = 29;

    /// <summary>
    /// Writes an order-preserving decimal encoding: a sign byte, then for non-zero
    /// values a biased base-10 exponent followed by the normalized significant digits
    /// (each digit stored as <c>digit + 1</c>) and a zero terminator; negative values
    /// store the ones' complement of the exponent/digit section so larger magnitudes
    /// order first.
    /// </summary>
    internal static void WriteDecimal(DatabaseKeyWriter writer, decimal value)
    {
        if (value == 0m)
        {
            writer.WriteByte(decimalZero);
            return;
        }

        bool negative = value < 0m;
        writer.WriteByte(negative ? decimalNegative : decimalPositive);

        var (digits, exponent) = Normalize(Math.Abs(value));

        byte exponentByte = checked((byte)(exponent + decimalExponentBias));
        writer.WriteByte(negative ? (byte)~exponentByte : exponentByte);

        foreach (char digit in digits)
        {
            byte encoded = (byte)(digit - '0' + 1);
            writer.WriteByte(negative ? (byte)~encoded : encoded);
        }

        writer.WriteByte(negative ? (byte)0xFF : (byte)0x00);
    }

    /// <summary>
    /// Reads a decimal written by <see cref="WriteDecimal"/>. The result has the smallest scale for the number.
    /// </summary>
    internal static decimal ReadDecimal(ReadOnlySpan<byte> source, ref int position)
    {
        if (position >= source.Length)
        {
            throw new DatabaseTypeException(ErrorMessages.EncodingSkipDecimalDatabaseType);
        }

        byte sign = source[position++];

        if (sign == decimalZero)
        {
            return 0m;
        }

        if (sign is not (decimalNegative or decimalPositive))
        {
            throw new DatabaseTypeException(string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.EncodingSkipDecimalDatabaseType2, sign));
        }

        bool negative = sign == decimalNegative;

        if (position >= source.Length)
        {
            throw new DatabaseTypeException(ErrorMessages.EncodingSkipDecimalDatabaseType3);
        }

        byte exponentByte = source[position++];
        int exponent = (negative ? (byte)~exponentByte : exponentByte) - decimalExponentBias;

        UInt128 coefficient = 0;
        int digits = 0;

        while (true)
        {
            if (position >= source.Length)
            {
                throw new DatabaseTypeException(ErrorMessages.EncodingSkipDecimalDatabaseType4);
            }

            byte raw = source[position++];
            byte encoded = negative ? (byte)~raw : raw;

            if (encoded == 0x00)
            {
                break;
            }

            if (encoded is < 1 or > 10)
            {
                throw new DatabaseTypeException(string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.EncodingSkipDecimalDatabaseType5, raw));
            }

            coefficient = coefficient * 10 + (uint)(encoded - 1);
            digits++;
        }

        if (digits == 0)
        {
            throw new DatabaseTypeException(ErrorMessages.EncodingSkipDecimalDatabaseType6);
        }

        int scale = digits - 1 - exponent;
        for (int i = scale; i < 0; i++, digits++) { coefficient *= 10; }
        if (digits > maximumDecimalDigits || scale > DecimalValueEncoding.MaximumScale || coefficient > (UInt128)decimal.MaxValue)
        {
            throw new DatabaseTypeException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.KeyComponentOutOfRange, DatabaseType.Decimal));
        }
        Span<int> bits = stackalloc int[4];
        decimal.GetBits((decimal)coefficient, bits);
        return new decimal(bits[0], bits[1], bits[2], negative, (byte)Math.Max(scale, 0));
    }

    /// <summary>
    /// Normalizes a positive decimal into significant digits (no leading or trailing
    /// zeros) and a base-10 exponent such that the value equals
    /// <c>0.d1d2... × 10^(exponent + 1)</c> with <c>d1 ≠ 0</c>.
    /// </summary>
    private static (string Digits, int Exponent) Normalize(decimal magnitude)
    {
        string text = magnitude.ToString(CultureInfo.InvariantCulture);

        int dot = text.IndexOf('.');
        string integer = dot < 0 ? text : text[..dot];
        string fraction = dot < 0 ? string.Empty : text[(dot + 1)..];

        string all = integer.TrimStart('0');
        int exponent;

        if (all.Length > 0)
        {
            exponent = all.Length - 1;
            all += fraction;
        }
        else
        {
            int leadingZeros = 0;
            while (leadingZeros < fraction.Length && fraction[leadingZeros] == '0')
            {
                leadingZeros++;
            }

            exponent = -leadingZeros - 1;
            all = fraction[leadingZeros..];
        }

        all = all.TrimEnd('0');
        return (all, exponent);
    }
}
