using System;
using System.Globalization;
using System.Numerics;
using System.Text.Json;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal static partial class SqlJsonPathNumber
{
    private const string sqlWhiteSpace = " \t\r\n\v\f";

    internal static JsonElement Apply(SqlJsonPath.Method method, JsonElement item, JsonValueKind kind, string? text,
        long? precision, long scale, SqlJsonPathExecution work)
    {
        if (kind == JsonValueKind.Number)
        {
            return method switch
            {
                SqlJsonPath.Method.Number => item,
                SqlJsonPath.Method.Decimal => precision is null ? item : Constrain(Read(item, work), precision.Value, scale, work),
                SqlJsonPath.Method.Double => CheckDouble(item, work),
                SqlJsonPath.Method.Bigint or SqlJsonPath.Method.Integer => Integer(Round(Read(item, work), 0, work), method, work),
                SqlJsonPath.Method.Abs => Absolute(Read(item, work), work),
                SqlJsonPath.Method.Ceiling or SqlJsonPath.Method.Floor => Integral(Read(item, work), method == SqlJsonPath.Method.Ceiling, work),
                _ => throw SqlJsonPath.MethodOperand(),
            };
        }

        if (text is null) { throw SqlJsonPath.MethodOperand(); }
        var input = text.AsSpan().Trim(sqlWhiteSpace);
        return method switch
        {
            SqlJsonPath.Method.Double => DoubleString(input, work),
            SqlJsonPath.Method.Bigint or SqlJsonPath.Method.Integer => Integer(ParseInteger(input, work), method, work),
            SqlJsonPath.Method.Number or SqlJsonPath.Method.Decimal => DecimalString(input, precision, scale, work),
            _ => throw SqlJsonPath.MethodOperand(),
        };
    }

    internal static bool TryParseBoolean(ReadOnlySpan<char> text, out bool value)
    {
        value = !text.IsEmpty && (text.SequenceEqual("1") || "true".AsSpan().StartsWith(text, StringComparison.OrdinalIgnoreCase)
            || "yes".AsSpan().StartsWith(text, StringComparison.OrdinalIgnoreCase) || text.Equals("on", StringComparison.OrdinalIgnoreCase));
        return value || !text.IsEmpty && (text.SequenceEqual("0") || "false".AsSpan().StartsWith(text, StringComparison.OrdinalIgnoreCase)
            || "no".AsSpan().StartsWith(text, StringComparison.OrdinalIgnoreCase)
            || text.Length >= 2 && "off".AsSpan().StartsWith(text, StringComparison.OrdinalIgnoreCase));
    }

    private static JsonElement Absolute(Number number, SqlJsonPathExecution work)
        => Render(BigInteger.Abs(number.Coefficient), number.Scale, work);

    private static JsonElement Integral(Number number, bool ceiling, SqlJsonPathExecution work)
    {
        if (number.Scale == 0 || number.Coefficient.IsZero) { return Render(number.Coefficient, 0, work); }
        BigInteger whole = BigInteger.DivRem(number.Coefficient, Divisor(number, number.Scale, work), out var remainder);
        if (remainder.Sign == (ceiling ? 1 : -1)) { whole += remainder.Sign; }
        return Render(whole, 0, work);
    }

    internal static bool ToBoolean(JsonElement item, SqlJsonPathExecution work)
    {
        // PostgreSQL passes numeric_out to int4in. Display scale is significant
        // here, including the trailing zero in a value such as 1.0.
        var number = Read(item, work);
        if (number.Scale != 0) { throw SqlJsonPath.MethodOperand(); }
        if (number.Coefficient < int.MinValue || number.Coefficient > int.MaxValue) { throw Range(); }
        return !number.Coefficient.IsZero;
    }

    private static JsonElement Integer(BigInteger value, SqlJsonPath.Method method, SqlJsonPathExecution work)
    {
        if (value < long.MinValue || value > long.MaxValue ||
            method == SqlJsonPath.Method.Integer && (value < int.MinValue || value > int.MaxValue)) { throw Range(); }
        return Render(value, 0, work);
    }

    private static JsonElement DecimalString(ReadOnlySpan<char> input, long? precision, long scale, SqlJsonPathExecution work)
    {
        int at = SkipSign(input);
        int width = RadixWidth(input[at..]);
        if (width != 0)
        {
            var value = ParseRadixInteger(input, at, width, work);
            return precision is null ? Render(value, 0, work)
                : Constrain(new Number(value, 0, 1 + (int)value.GetBitLength(), 0, 0), precision.Value, scale, work);
        }

        int whole = TakeDigits(input, ref at, 10, separators: true);
        int fraction = Take(input, ref at, '.') ? TakeDigits(input, ref at, 10, separators: true) : 0;
        if (whole + fraction == 0) { throw SqlJsonPath.MethodOperand(); }
        if (at < input.Length && input[at] is 'e' or 'E')
        {
            at++;
            at += SkipSign(input[at..]);
            if (TakeDigits(input, ref at, 10, separators: true) == 0) { throw SqlJsonPath.MethodOperand(); }
        }
        if (at != input.Length) { throw SqlJsonPath.MethodOperand(); }

        work.Reserve(256L + 12L * input.Length);
        string spelling = input[0] == '+' ? input[1..].ToString() : input.ToString();
        string canonical = SqlJsonSerialization.Number(spelling.Replace("_", "", StringComparison.Ordinal), work);
        work.Visit(1 + (canonical.Length + 63L) / 64);
        return precision is null ? JsonElement.Parse(canonical) : Constrain(Read(canonical, work), precision.Value, scale, work);
    }

    private static BigInteger Round(Number number, int scale, SqlJsonPathExecution work)
    {
        if (scale >= number.Scale || number.Coefficient.IsZero) { return AtScale(number, scale, work); }
        return DivideRounded(number.Coefficient, Divisor(number, number.Scale - scale, work));
    }

    private static BigInteger Divisor(Number number, int shift, SqlJsonPathExecution work)
    {
        work.Visit(1 + (number.Digits + shift) / 64);
        work.Reserve(128L + 8L * (number.Digits + shift));
        return BigInteger.Pow(10, shift);
    }

    private static JsonElement Constrain(Number number, long precision, long scale, SqlJsonPathExecution work)
    {
        if (precision is < 1 or > 1000 || scale is < -1000 or > 1000) { throw Range(); }
        BigInteger rounded = Round(number, (int)scale, work);
        work.Reserve(128 + 8 * (precision + Math.Abs(scale)));
        if (BigInteger.Abs(rounded) >= BigInteger.Pow(10, (int)precision)) { throw Range(); }
        if (scale < 0) { rounded *= BigInteger.Pow(10, (int)-scale); }
        return Render(rounded, (int)Math.Max(0, scale), work);
    }

    private static BigInteger ParseInteger(ReadOnlySpan<char> input, SqlJsonPathExecution work)
    {
        int at = SkipSign(input);
        int width = RadixWidth(input[at..]);
        if (width != 0) { return ParseRadixInteger(input, at, width, work); }
        if (TakeDigits(input, ref at, 10, separators: true) == 0 || at != input.Length) { throw SqlJsonPath.MethodOperand(); }
        work.Reserve(64L + 4L * input.Length);
        return long.TryParse(input.ToString().Replace("_", "", StringComparison.Ordinal), NumberStyles.AllowLeadingSign,
            CultureInfo.InvariantCulture, out long value) ? value : throw Range();
    }

    private static BigInteger ParseRadixInteger(ReadOnlySpan<char> input, int sign, int width, SqlJsonPathExecution work)
    {
        int at = sign + 2;
        if (at < input.Length && input[at] == '_') { at++; }
        int start = at;
        if (TakeDigits(input, ref at, 1 << width, separators: true) == 0 || at != input.Length)
        { throw SqlJsonPath.MethodOperand(); }
        var value = BinaryMagnitude(input[start..], width, work);
        if (value.GetBitLength() > 4L * MaxIntegralDigits) { throw Range(); }
        return input[0] == '-' ? -value : value;
    }

    private static JsonElement CheckDouble(JsonElement item, SqlJsonPathExecution work)
    {
        _ = ParseDouble(Format(item, work).AsSpan());
        return item;
    }

    private static JsonElement DoubleString(ReadOnlySpan<char> input, SqlJsonPathExecution work)
    {
        int sign = SkipSign(input);
        double value = RadixWidth(input[sign..]) == 4 ? ParseHexDouble(input, sign, work) : ParseDouble(input);
        work.Reserve(128);
        return JsonElement.Parse(value == 0 ? "0" : value.ToString("G15", CultureInfo.InvariantCulture));
    }

    private static double ParseDouble(ReadOnlySpan<char> input)
    {
        var unsigned = input[SkipSign(input)..];
        if (unsigned.IsEmpty || unsigned[0] != '.' && !char.IsAsciiDigit(unsigned[0]) ||
            !double.TryParse(input, NumberStyles.AllowDecimalPoint | NumberStyles.AllowExponent | NumberStyles.AllowLeadingSign,
                CultureInfo.InvariantCulture, out double value)) { throw SqlJsonPath.MethodOperand(); }
        int exponent = input.IndexOfAny('e', 'E');
        var mantissa = exponent < 0 ? input : input[..exponent];
        if (!double.IsFinite(value) || value == 0 && mantissa.ContainsAnyInRange('1', '9')) { throw Range(); }
        return value;
    }

    private static double ParseHexDouble(ReadOnlySpan<char> input, int sign, SqlJsonPathExecution work)
    {
        int start = sign + 2, at = start;
        int whole = TakeDigits(input, ref at, 16, separators: false);
        int fraction = Take(input, ref at, '.') ? TakeDigits(input, ref at, 16, separators: false) : 0;
        if (whole + fraction == 0) { throw SqlJsonPath.MethodOperand(); }
        int end = at;
        long exponent = -4L * fraction;
        if (at < input.Length && input[at] is 'p' or 'P')
        {
            int exponentStart = ++at;
            at += SkipSign(input[at..]);
            if (TakeDigits(input, ref at, 10, separators: false) == 0) { throw SqlJsonPath.MethodOperand(); }
            exponent += int.TryParse(input[exponentStart..at], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int shift)
                ? shift : input[exponentStart] == '-' ? int.MinValue : int.MaxValue;
        }
        if (at != input.Length) { throw SqlJsonPath.MethodOperand(); }
        var magnitude = BinaryMagnitude(input[start..end], 4, work);
        if (magnitude.IsZero) { return 0; }

        long bits = magnitude.GetBitLength();
        if (bits - 1 + exponent is < -1075 or > 1023) { throw Range(); }
        // Round once to the closest binary64, including the subnormal range.
        int discard = (int)Math.Max(0, Math.Max(bits - 53, -1074 - exponent));
        if (discard != 0)
        {
            var high = magnitude >> discard;
            var tail = magnitude - (high << discard);
            var half = BigInteger.One << (discard - 1);
            magnitude = tail > half || tail == half && !high.IsEven ? high + 1 : high;
        }
        double value = Math.ScaleB((double)magnitude, (int)(exponent + discard));
        if (value == 0 || !double.IsFinite(value)) { throw Range(); }
        return input[0] == '-' ? -value : value;
    }

    private static BigInteger BinaryMagnitude(ReadOnlySpan<char> digits, int width, SqlJsonPathExecution work)
    {
        work.Visit(1 + (digits.Length + 63L) / 64);
        work.Reserve(128L + 4L * ByteCount(digits.Length, width));
        return BinaryMagnitude(digits, width);
    }

    internal static BigInteger BinaryMagnitude(ReadOnlySpan<char> digits, int width)
    {
        var magnitude = new byte[ByteCount(digits.Length, width)];
        int bit = 0;
        for (int index = digits.Length - 1; index >= 0; index--)
        {
            if (digits[index] is '.' or '_') { continue; }
            int shift = bit % 8, offset = bit / 8, digit = Digit(digits[index]);
            magnitude[offset] |= (byte)(digit << shift);
            if (shift + width > 8) { magnitude[offset + 1] |= (byte)(digit >> (8 - shift)); }
            bit += width;
        }
        return new BigInteger(magnitude, isUnsigned: true);
    }

    private static int ByteCount(int digits, int width) => (digits * width + 7) / 8;

    private static int RadixWidth(ReadOnlySpan<char> input) => input.Length >= 2 && input[0] == '0' ? input[1] switch
    {
        'x' or 'X' => 4, 'o' or 'O' => 3, 'b' or 'B' => 1, _ => 0,
    } : 0;

    private static int SkipSign(ReadOnlySpan<char> text) => !text.IsEmpty && text[0] is '+' or '-' ? 1 : 0;

    private static bool Take(ReadOnlySpan<char> text, ref int at, char expected)
    {
        if (at >= text.Length || text[at] != expected) { return false; }
        at++;
        return true;
    }

    private static int TakeDigits(ReadOnlySpan<char> text, ref int at, int radix, bool separators)
    {
        int count = 0;
        while (at < text.Length && Digit(text[at]) < radix)
        {
            count++;
            at++;
            if (separators && at + 1 < text.Length && text[at] == '_' && Digit(text[at + 1]) < radix) { at++; }
        }
        return count;
    }

    private static int Digit(char value) => value switch
    {
        >= '0' and <= '9' => value - '0', >= 'a' and <= 'f' => value - 'a' + 10,
        >= 'A' and <= 'F' => value - 'A' + 10, _ => 16,
    };

    private static SqlExecutionException Range() => new("CS02084", ErrorMessages.JsonPathMethodRange);
}
