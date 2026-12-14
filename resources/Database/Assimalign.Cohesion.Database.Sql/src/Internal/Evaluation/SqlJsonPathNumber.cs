using System;
using System.Globalization;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace Assimalign.Cohesion.Database.Sql.Internal;

/// <summary>Arithmetic over the finite decimal values admitted by the JSONB reader.</summary>
internal static partial class SqlJsonPathNumber
{
    private const int MaxIntegralDigits = 131072;
    private const int MaxScale = 16383;

    internal static int Compare(JsonElement left, JsonElement right, SqlJsonPathExecution work)
    {
        if (left.TryGetInt64(out long a) && right.TryGetInt64(out long b)) { return a.CompareTo(b); }
        var x = Read(left, work);
        var y = Read(right, work);
        int scale = Math.Max(x.Scale, y.Scale);
        return AtScale(x, scale, work).CompareTo(AtScale(y, scale, work));
    }

    internal static JsonElement Negate(JsonElement item, SqlJsonPathExecution work)
    {
        var number = Read(item, work);
        return Render(-number.Coefficient, number.Scale, work);
    }

    internal static int Subscript(JsonElement item, SqlJsonPathExecution work)
    {
        if (item.TryGetInt32(out int small)) { return small; }
        var number = Read(item, work);
        var index = AtScale(number, 0, work);
        if (index < int.MinValue || index > int.MaxValue)
        { throw new SqlExecutionException("CS02082", ErrorMessages.JsonPathSubscriptRange); }
        return (int)index;
    }

    internal static JsonElement Calculate(SqlJsonPath.Op op, JsonElement left, JsonElement right, SqlJsonPathExecution work)
    {
        var x = Read(left, work);
        var y = Read(right, work);
        int scale = Math.Max(x.Scale, y.Scale);
        BigInteger result;
        if (op == SqlJsonPath.Op.Multiply)
        {
            ChargeProduct(x.Digits, y.Digits, work);
            scale = x.Scale + y.Scale;
            result = x.Coefficient * y.Coefficient;
            if (scale > MaxScale)
            {
                result = DivideRounded(result, BigInteger.Pow(10, scale - MaxScale));
                scale = MaxScale;
            }
        }
        else if (op == SqlJsonPath.Op.Divide)
        {
            if (y.Coefficient.IsZero) { throw SqlEvaluationException.DivisionByZero("/"); }
            // PostgreSQL numeric.c:select_div_scale estimates the quotient's
            // weight from its leading base-10000 digits and keeps at least
            // sixteen significant decimal digits, limited to display scale 1000.
            int weight = x.Weight - y.Weight - (x.Head <= y.Head ? 1 : 0);
            scale = Math.Clamp(Math.Max(scale, 16 - weight * 4), 0, 1000);
            int shift = scale + y.Scale - x.Scale;
            ChargeProduct(x.Digits + Math.Max(0, shift), y.Digits + Math.Max(0, -shift), work);
            BigInteger numerator = AtScale(x, x.Scale + Math.Max(0, shift), work);
            BigInteger denominator = AtScale(y, y.Scale + Math.Max(0, -shift), work);
            result = DivideRounded(numerator, denominator);
        }
        else
        {
            if (op == SqlJsonPath.Op.Modulo)
            {
                if (y.Coefficient.IsZero) { throw SqlEvaluationException.DivisionByZero("%"); }
                ChargeProduct(x.Digits + scale - x.Scale, y.Digits + scale - y.Scale, work);
            }
            BigInteger first = AtScale(x, scale, work);
            BigInteger second = AtScale(y, scale, work);
            result = op switch
            {
                SqlJsonPath.Op.Add => first + second,
                SqlJsonPath.Op.Subtract => first - second,
                _ => first % second,
            };
        }
        return Render(result, scale, work);
    }

    internal static string Format(JsonElement element, SqlJsonPathExecution work)
    {
        int rawLength = JsonMarshal.GetRawUtf8Value(element).Length;
        work.Reserve(128L + rawLength * 10L);
        string canonical = SqlJsonSerialization.Number(element.GetRawText(), work);
        work.Visit(1 + (canonical.Length + 63L) / 64);
        return canonical;
    }

    private static Number Read(JsonElement element, SqlJsonPathExecution work) => Read(Format(element, work), work);

    private static Number Read(string canonical, SqlJsonPathExecution work)
    {
        int dot = canonical.IndexOf('.');
        int scale = dot < 0 ? 0 : canonical.Length - dot - 1;
        string digits = dot < 0 ? canonical : canonical.Remove(dot, 1);
        var absolute = digits.AsSpan().TrimStart('-').TrimStart('0');
        int count = absolute.Length;
        work.Reserve(64L + digits.Length * 4L);
        if (count == 0) { return new Number(BigInteger.Zero, scale, 1, 0, 0); }
        int decimalWeight = count - scale - 1;
        int remainder = ((decimalWeight % 4) + 4) % 4;
        int weight = (decimalWeight - remainder) / 4;
        int head = 0;
        for (int index = 0; index <= remainder; index++)
        {
            head = head * 10 + (index < count ? absolute[index] - '0' : 0);
        }
        return new Number(BigInteger.Parse(digits, CultureInfo.InvariantCulture), scale, count, weight, head);
    }

    private static BigInteger AtScale(Number number, int scale, SqlJsonPathExecution work)
    {
        int shift = scale - number.Scale;
        if (shift == 0 || number.Coefficient.IsZero) { return number.Coefficient; }
        int length = number.Digits + Math.Abs(shift);
        work.Visit(1 + (length + 63L) / 64);
        work.Reserve(64L + 4L * length);
        BigInteger factor = BigInteger.Pow(10, Math.Abs(shift));
        return shift > 0 ? number.Coefficient * factor : number.Coefficient / factor;
    }

    private static void ChargeProduct(int leftDigits, int rightDigits, SqlJsonPathExecution work)
    {
        work.Visit(1 + (long)leftDigits * rightDigits / 64);
        work.Reserve(128L + 8L * (leftDigits + rightDigits));
    }

    private static BigInteger DivideRounded(BigInteger numerator, BigInteger denominator)
    {
        BigInteger quotient = BigInteger.DivRem(numerator, denominator, out var remainder);
        if (2 * BigInteger.Abs(remainder) >= BigInteger.Abs(denominator))
        { quotient += numerator.Sign * denominator.Sign; }
        return quotient;
    }

    private static JsonElement Render(BigInteger coefficient, int scale, SqlJsonPathExecution work)
    {
        // One binary bit needs at most one decimal character. Admit scratch
        // before formatting the coefficient and the JSON element retaining it.
        work.Reserve(128 + 8 * (coefficient.GetBitLength() + scale + 2));
        string digits = BigInteger.Abs(coefficient).ToString(CultureInfo.InvariantCulture);
        if (digits.Length - scale > MaxIntegralDigits)
        { throw new SqlExecutionException("CS02084", ErrorMessages.JsonNumberOutOfRange); }
        if (scale != 0)
        {
            digits = scale >= digits.Length ? "0." + new string('0', scale - digits.Length) + digits
                : digits.Insert(digits.Length - scale, ".");
        }
        if (coefficient.Sign < 0) { digits = "-" + digits; }
        return JsonElement.Parse(digits);
    }

    private readonly record struct Number(BigInteger Coefficient, int Scale, int Digits, int Weight, int Head);
}
