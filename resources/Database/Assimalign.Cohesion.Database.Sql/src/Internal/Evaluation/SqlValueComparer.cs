using System;
using System.Buffers.Binary;
using System.Globalization;
using System.Numerics;

using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Internal;

/// <summary>
/// Defines the non-null SQL value order shared by predicates, sorting, grouping
/// and extrema. Numeric equality compares represented values without rounding.
/// </summary>
/// <remarks>
/// Temporal identity (#1099): <c>TIMESTAMP</c> values compare by their
/// wall-clock ticks alone — <see cref="DateTimeKind"/> is not part of the value —
/// and <c>TIMESTAMPTZ</c> values compare by instant alone — the offset is not part
/// of the value. Index keys encode exactly these identities
/// (<see cref="SqlRowCodec.ToKeyIdentity"/>), so key byte equality, seek bounds
/// and unique enforcement agree with this comparer.
/// </remarks>
internal static class SqlValueComparer
{
    // Exactly the cross-type families accepted by SqlValueComparer.Compare. Raw parameter
    // primitives are separate: its numeric path recognizes only signed SQL numerics.
    internal static byte ComparisonFamily(object value) => value switch
    {
        sbyte or short or int or long or float or double or decimal => 1,
        string or SqlCharacter => 2,
        DateOnly or DateTime or DateTimeOffset => 3,
        byte[] => 4,
        SqlJsonbValue => 14,
        SqlArray => 15,
        SqlEnumValue => 16,
        bool => 5,
        TimeOnly => 6,
        TimeSpan => 7,
        Guid => 8,
        byte => 9,
        ushort => 10,
        uint => 11,
        ulong => 12,
        char => 13,
        SqlLargeValue large => ComparisonFamily(SqlLargeValue.Read(large)!),
        _ => 0,
    };


    /// <summary>Compares two non-null values using the resolved string collation.</summary>
    internal static int Compare(object left, object right, Collation? collation = null)
    {
        if (left is int i)
        {
            if (right is int j) { return i.CompareTo(j); }
            if (right is long wide) { return ((long)i).CompareTo(wide); }
            if (right is double real) { return ((double)i).CompareTo(real); }
        }
        if (left is long l)
        {
            if (right is long m) { return l.CompareTo(m); }
            if (right is int narrow) { return l.CompareTo(narrow); }
        }
        // CompareTo already groups the two zeros and places all NaNs below -infinity.
        if (left is double d)
        {
            if (right is double f) { return d.CompareTo(f); }
            if (right is int n) { return d.CompareTo(n); }
        }
        if (left is decimal x && right is decimal y) { return decimal.Compare(x, y); }
        if (left is float a && right is float b) { return a.CompareTo(b); }
        if (left is short s && right is short t) { return ((int)s).CompareTo(t); }
        if (left is sbyte u && right is sbyte v) { return ((int)u).CompareTo(v); }
        if (left is string text && right is string other)
        { return (collation ?? Collation.Binary).Compare(text, other); }
        if (left is DateTime time && right is DateTime clock) { return time.Ticks.CompareTo(clock.Ticks); }
        if (left is DateOnly date && right is DateOnly day) { return date.CompareTo(day); }
        if (left is TimeOnly start && right is TimeOnly end) { return start.CompareTo(end); }
        if (left is DateTimeOffset first && right is DateTimeOffset second)
        { return first.UtcTicks.CompareTo(second.UtcTicks); }
        if (left is TimeSpan span && right is TimeSpan duration) { return span.CompareTo(duration); }
        if (left is Guid id && right is Guid key) { return id.CompareTo(key); }
        if (left is bool flag && right is bool bit) { return flag.CompareTo(bit); }
        return CompareDifferent(left, right, collation);
    }

    // Mixed, comparable scalar types without asking a stored value for a box.
    // The integer-to-decimal and REAL-to-DOUBLE promotions are both lossless.
    internal static int CompareStored(in SqlValue left, in SqlValue right, Collation collation)
    {
        if (left.Type == right.Type) { return SqlValue.Compare(left, right, collation); }
        if (SqlFunctionResolver.IsNumeric(left.Type) && SqlFunctionResolver.IsNumeric(right.Type))
        {
            if (left.Type is DatabaseType.Float32 or DatabaseType.Float64)
            {
                double number = ApproximateValue(left);
                return right.Type is DatabaseType.Float32 or DatabaseType.Float64
                    ? number.CompareTo(ApproximateValue(right))
                    : CompareApproximateToExact(number, ExactValue(right));
            }
            if (right.Type is DatabaseType.Float32 or DatabaseType.Float64)
            { return -CompareApproximateToExact(ApproximateValue(right), ExactValue(left)); }
            return decimal.Compare(ExactValue(left), ExactValue(right));
        }
        if (IsTimestamp(left.Type) && IsTimestamp(right.Type))
        { return Ticks(left).CompareTo(Ticks(right)); }
        return SqlValue.Compare(left, right, collation);

        static double ApproximateValue(in SqlValue value) =>
            value.Type == DatabaseType.Float64 ? value.AsDouble() : value.AsSingle();

        static decimal ExactValue(in SqlValue value) => value.Type switch
        {
            DatabaseType.Int8 => value.AsSByte(),
            DatabaseType.Int16 => value.AsInt16(),
            DatabaseType.Int32 => value.AsInt32(),
            DatabaseType.Int64 => value.AsInt64(),
            _ => value.AsDecimal(),
        };

        static bool IsTimestamp(DatabaseType type) =>
            type is DatabaseType.Date or DatabaseType.DateTime or DatabaseType.DateTimeOffset;

        static long Ticks(in SqlValue value) => value.Type switch
        {
            DatabaseType.Date => value.AsDate().ToDateTime(TimeOnly.MinValue).Ticks,
            DatabaseType.DateTime => value.AsDateTime().Ticks,
            _ => value.AsDateTimeOffset().UtcTicks,
        };
    }

    private static int CompareDifferent(object left, object right, Collation? collation)
    {
        if (left is double or float && IsNumber(right)) { return CompareNumber(Approximate(left), right); }
        if (right is double or float && IsNumber(left)) { return -CompareNumber(Approximate(right), left); }
        if (Integer(left, out long integer))
        {
            if (Integer(right, out long other)) { return integer.CompareTo(other); }
            if (right is decimal number) { return decimal.Compare(integer, number); }
        }
        if (left is decimal exact && Integer(right, out long value)) { return decimal.Compare(exact, value); }
        if (left is SqlEnumValue || right is SqlEnumValue)
        {
            return left is SqlEnumValue firstLabel && right is SqlEnumValue secondLabel
                ? SqlEnumOperations.Compare(firstLabel, secondLabel) : throw SqlEnumOperations.Mismatch();
        }
        if (left is DatabaseGeometry or DatabaseGeography || right is DatabaseGeometry or DatabaseGeography)
        {
            throw new SqlExecutionException(SqlExecutionException.UnsupportedCode, ErrorMessages.SpatialComparison);
        }
        if (left is SqlArray firstArray && right is SqlArray secondArray) { return firstArray.Compare(secondArray, collation); }
        if (left is SqlCharacter firstCharacter) { left = firstCharacter.Text; }
        if (right is SqlCharacter secondCharacter) { right = secondCharacter.Text; }
        if (left is DateOnly firstDate && right is DateTime or DateTimeOffset) { left = firstDate.ToDateTime(TimeOnly.MinValue); }
        if (right is DateOnly secondDate && left is DateTime or DateTimeOffset) { right = secondDate.ToDateTime(TimeOnly.MinValue); }
        if (left is DateTime firstTimestamp && right is DateTime secondTimestamp)
        {
            return firstTimestamp.Ticks.CompareTo(secondTimestamp.Ticks);
        }
        if (left is DateTime wallClock && right is DateTimeOffset instant)
        {
            return wallClock.Ticks.CompareTo(instant.UtcTicks);
        }
        if (left is DateTimeOffset firstOffset && right is DateTime secondClock)
        {
            return firstOffset.UtcTicks.CompareTo(secondClock.Ticks);
        }
        if (left is SqlJsonbValue firstJson && right is SqlJsonbValue secondJson)
        {
            return firstJson.Key.AsSpan().SequenceCompareTo(secondJson.Key);
        }
        if (left is byte[] firstBytes && right is byte[] secondBytes)
        {
            return firstBytes.AsSpan().SequenceCompareTo(secondBytes);
        }
        if (left is string firstText && right is string secondText)
        {
            return (collation ?? Collation.Binary).Compare(firstText, secondText);
        }
        if (left.GetType() == right.GetType() && left is IComparable comparable)
        {
            return comparable.CompareTo(right);
        }
        if (left is SqlLargeValue || right is SqlLargeValue)
        {
            return Compare(SqlLargeValue.Read(left)!, SqlLargeValue.Read(right)!, collation);
        }
        string hint = left is DateOnly && right is string || left is string && right is DateOnly ? ErrorMessages.SqlValueComparerCompareSqlExecution : string.Empty;
        throw new SqlExecutionException(SqlExecutionException.DatatypeMismatchCode,
            string.Format(CultureInfo.CurrentCulture, ErrorMessages.ValuesNotComparable, left.GetType().Name, right.GetType().Name, hint));
    }

    /// <summary>
    /// Hashes the same equality classes as Compare, independent of number type and scale.
    /// </summary>
    internal static int GetHashCode(object? value, Collation collation)
    {
        if (value is int i) { return Whole(i); }
        if (value is long l) { return Whole(l); }
        if (value is double d) { return HashDouble(d); }
        if (value is decimal number) { return HashDecimal(number); }
        if (value is string text) { return collation.GetHashCode(text); }
        return HashOther(value, collation);
    }

    private static int HashOther(object? value, Collation collation)
    {
        if (value is null) { return 0; }
        if (value is SqlEnumValue label)
        {
            return HashCode.Combine(StringComparer.OrdinalIgnoreCase.GetHashCode(label.TypeName), label.Label.Id);
        }
        if (value is SqlArray array) { return array.Hash(collation); }
        return value switch
        {
            SqlCharacter character => collation.GetHashCode(character.Text),
            short i => Whole(i),
            sbyte i => Whole(i),
            float f => HashDouble(f),
            byte[] bytes => HashBytes(bytes),
            SqlJsonbValue jsonb => HashBytes(jsonb.Key),
            DateOnly date => Whole(date.ToDateTime(TimeOnly.MinValue).Ticks),
            DateTime timestamp => Whole(timestamp.Ticks),
            DateTimeOffset instant => Whole(instant.UtcTicks),
            TimeOnly time => Whole(time.Ticks),
            TimeSpan interval => Whole(interval.Ticks),
            Guid identifier => HashGuid(identifier),
            SqlLargeValue large => GetHashCode(SqlLargeValue.Read(large), collation),
            _ => value.GetHashCode(),
        };
    }

    // SplitMix64's finalizer avalanches the high limbs and sign into the low bits
    // used both for table addressing and for successive three-bit spill partitions.
    private static ulong Mix(ulong bits)
    {
        bits = unchecked((bits ^ (bits >> 30)) * 0xbf58476d1ce4e5b9UL);
        bits = unchecked((bits ^ (bits >> 27)) * 0x94d049bb133111ebUL);
        return bits ^ (bits >> 31);
    }

    private static int Whole(long value) => unchecked((int)Mix((ulong)value));

    // The signed odd numerator and positive denominator exponent identify a
    // reduced binary fraction. A decimal scale occupies a separate tag range.
    private static int Fraction(long numerator, int exponent)
        => unchecked((int)Mix((ulong)numerator ^ (ulong)exponent * 0x9e3779b97f4a7c15UL));

    private static int Wide(Int128 coefficient, int tag)
    {
        if (coefficient >= long.MinValue && coefficient <= long.MaxValue)
        { return Fraction((long)coefficient, tag); }
        ulong high = unchecked((ulong)(coefficient >> 64));
        return unchecked((int)Mix((ulong)coefficient ^ Mix(high + 0x9e3779b97f4a7c15UL + ((ulong)tag << 32))));
    }

    internal static int HashDouble(double value)
    {
        ulong bits = BitConverter.DoubleToUInt64Bits(value);
        int exponent = (int)(bits >> 52) & 2047;
        // No decimal reaches 2^96. Canonicalize NaN payloads including their sign.
        if (exponent >= 1023 + 96)
        { return unchecked((int)Mix(double.IsNaN(value) ? 0x7ff8000000000000UL : bits)); }
        if (exponent >= 1023 + 63) { return Wide((Int128)value, 0); }
        if (value == Math.Truncate(value)) { return Whole((long)value); }

        ulong significand = bits & 0xfffffffffffffUL;
        if (exponent != 0) { significand |= 1UL << 52; }
        int zeros = BitOperations.TrailingZeroCount(significand);
        long numerator = (long)(significand >> zeros);
        return Fraction(value < 0 ? -numerator : numerator, 1075 - Math.Max(1, exponent) - zeros);
    }

    // 5^27 fits in 64 bits. 5^28 needs the wide path.
    private static ReadOnlySpan<ulong> PowersOfFive =>
    [
        1UL, 5UL, 25UL, 125UL,
        625UL, 3125UL, 15625UL, 78125UL,
        390625UL, 1953125UL, 9765625UL, 48828125UL,
        244140625UL, 1220703125UL, 6103515625UL, 30517578125UL,
        152587890625UL, 762939453125UL, 3814697265625UL, 19073486328125UL,
        95367431640625UL, 476837158203125UL, 2384185791015625UL, 11920928955078125UL,
        59604644775390625UL, 298023223876953125UL, 1490116119384765625UL, 7450580596923828125UL,
    ];

    private static int HashDecimal(decimal value)
    {
        Span<int> parts = stackalloc int[4];
        decimal.GetBits(value, parts);
        ulong low = (uint)parts[0] | ((ulong)(uint)parts[1] << 32);
        int scale = value.Scale;
        if (parts[2] != 0 || low > long.MaxValue)
        { return HashWideDecimal(((UInt128)(uint)parts[2] << 64) | low, scale, parts[3] < 0); }
        if (low == 0) { return Whole(0); }
        while (scale != 0 && low % 10 == 0) { low /= 10; scale--; }
        long coefficient = parts[3] < 0 ? -(long)low : (long)low;
        if (scale == 0) { return Whole(coefficient); }
        // After removing factors of ten, divisibility by 5^scale leaves an odd
        // numerator over 2^scale. Otherwise the decimal has no binary equivalent.
        if (scale < 28 && low % PowersOfFive[scale] == 0)
        { return Fraction(coefficient / (long)PowersOfFive[scale], scale); }
        return Fraction(coefficient, 2048 + scale);
    }

    private static UInt128 PowerOfFive(int scale) => scale == 28 ? (UInt128)PowersOfFive[27] * 5 : PowersOfFive[scale];

    private static int HashWideDecimal(UInt128 magnitude, int scale, bool negative)
    {
        while (scale != 0 && magnitude % 10 == 0) { magnitude /= 10; scale--; }
        Int128 coefficient = negative ? -(Int128)magnitude : (Int128)magnitude;
        if (scale == 0) { return Wide(coefficient, 0); }
        UInt128 fives = PowerOfFive(scale);
        return magnitude % fives == 0 ? Wide(coefficient / (Int128)fives, scale)
            : Wide(coefficient, 2048 + scale);
    }

    private static int HashGuid(Guid value)
    {
        Span<byte> bytes = stackalloc byte[16];
        value.TryWriteBytes(bytes);
        return HashBytes(bytes);
    }

    private static int HashBytes(ReadOnlySpan<byte> bytes)
    {
        ulong hash = (ulong)bytes.Length;
        while (bytes.Length >= 8)
        {
            hash = Mix(hash ^ BinaryPrimitives.ReadUInt64LittleEndian(bytes));
            bytes = bytes[8..];
        }
        if (!bytes.IsEmpty)
        {
            Span<byte> tail = stackalloc byte[8];
            tail.Clear();
            bytes.CopyTo(tail);
            hash = Mix(hash ^ BinaryPrimitives.ReadUInt64LittleEndian(tail));
        }
        return unchecked((int)hash);
    }

    private static bool IsNumber(object value) => value is sbyte or short or int or long or float or double or decimal;

    private static bool Integer(object value, out long integer)
    {
        switch (value)
        {
            case int i: integer = i; return true;
            case long l: integer = l; return true;
            case short s: integer = s; return true;
            case sbyte b: integer = b; return true;
            default: integer = 0; return false;
        }
    }

    private static double Approximate(object value) => value is double d ? d : (float)value;

    private static int CompareNumber(double value, object other)
    {
        if (other is int i) { return value.CompareTo(i); }
        if (other is decimal exact) { return CompareApproximateToExact(value, exact); }
        if (other is double or float) { return value.CompareTo(Approximate(other)); }
        Integer(other, out long integer);
        int order = value.CompareTo(integer);
        // A rounded integer can tie its nearest double but cannot cross another
        // double. An integral tie outside the exact range fits in Int128, even 2^63.
        return order != 0 || Math.Abs(value) <= 9007199254740991d
            ? order : ((Int128)value).CompareTo(integer);
    }

    private static int CompareApproximateToExact(double approximate, decimal exact)
    {
        if (Math.Abs(approximate) < 9007199254740992d && approximate == Math.Truncate(approximate))
        { return decimal.Compare((long)approximate, exact); }
        return CompareRoundedDecimal(approximate, exact, (double)exact);
    }

    internal static int CompareRoundedDecimal(double approximate, decimal exact, double rounded)
    {
        // Allow even a conversion that rounds the low 64 bits, adds the
        // exactly scaled high 32 bits, then divides by a rounded power of ten.
        // For u = 2^-53 the same-sign addition cannot cancel. The low part,
        // sum and division each contribute at most one u, and the divisor
        // contributes one in the denominator, so the relative factor lies in
        // [(1-u)^3/(1+u), (1+u)^3/(1-u)]. No intermediate underflows. 8u
        // relative to the rounded result covers both bounds and subtraction.
        // This also covers a single correctly rounded conversion.
        if (Math.Abs(approximate - rounded) > Math.Abs(rounded) * (8d / 9007199254740992d))
        { return approximate.CompareTo(rounded); }
        if (double.IsNaN(approximate)) { return -1; }

        // The remaining finite, nonzero inputs have the same sign. Cross
        // multiply exactly, cancelling 2^scale from the decimal denominator.
        // The binary side needs at most 53 + ceil(log2(5^28)) = 119 bits
        // before the shift. A shift past bit 127 decides the order by itself.
        Span<int> parts = stackalloc int[4];
        decimal.GetBits(exact, parts);
        UInt128 coefficient = ((UInt128)(uint)parts[2] << 64) | ((ulong)(uint)parts[1] << 32) | (uint)parts[0];
        ulong bits = BitConverter.DoubleToUInt64Bits(approximate);
        int exponent = (int)(bits >> 52) & 2047;
        int scale = exact.Scale;
        int shift = exponent - 1075 + scale;
        UInt128 binary = ((bits & 0xfffffffffffffUL) | (1UL << 52)) * PowerOfFive(scale);
        int order = shift >= 0
            ? shift > (int)UInt128.LeadingZeroCount(binary) ? 1 : (binary << shift).CompareTo(coefficient)
            : -shift > (int)UInt128.LeadingZeroCount(coefficient) ? -1 : binary.CompareTo(coefficient << -shift);
        return approximate < 0 ? -order : order;
    }

    /// <summary>Extracts the exact rational value of a finite IEEE binary64 number.</summary>
    internal static (BigInteger Numerator, BigInteger Denominator) BinaryFraction(double value)
    {
        ulong bits = BitConverter.DoubleToUInt64Bits(value);
        int exponent = (int)((bits >> 52) & 0x7ff);
        ulong significand = bits & 0x000fffffffffffffUL;
        if (exponent != 0)
        {
            significand |= 1UL << 52;
        }
        int power = exponent == 0 ? -1074 : exponent - 1075;
        BigInteger binaryCoefficient = significand;
        if ((bits >> 63) != 0)
        {
            binaryCoefficient = -binaryCoefficient;
        }

        return power >= 0 ? (binaryCoefficient << power, BigInteger.One)
            : (binaryCoefficient, BigInteger.One << -power);
    }

    // A common scale for exact decimal keys, frame bounds and moving accumulators.
    internal static BigInteger Scaled(decimal value)
    {
        Span<int> bits = stackalloc int[4];
        decimal.GetBits(value, bits);
        var result = ((BigInteger)(uint)bits[2] << 64) | ((BigInteger)(uint)bits[1] << 32) | (uint)bits[0];
        result *= BigInteger.Pow(10, 28 - ((bits[3] >> 16) & 0xff));
        return bits[3] < 0 ? -result : result;
    }
}
