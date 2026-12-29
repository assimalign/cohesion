using System;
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
        if (left is DateTimeOffset firstInstant && right is DateTimeOffset secondInstant)
        {
            return firstInstant.UtcTicks.CompareTo(secondInstant.UtcTicks);
        }
        if (left is DateTime wallClock && right is DateTimeOffset instant)
        {
            return wallClock.Ticks.CompareTo(instant.UtcTicks);
        }
        if (left is DateTimeOffset firstOffset && right is DateTime secondClock)
        {
            return firstOffset.UtcTicks.CompareTo(secondClock.Ticks);
        }
        if (IsNumber(left) && IsNumber(right))
        {
            bool leftApproximate = left is float or double;
            bool rightApproximate = right is float or double;
            if (leftApproximate && rightApproximate)
            {
                double first = Convert.ToDouble(left, CultureInfo.InvariantCulture);
                double second = Convert.ToDouble(right, CultureInfo.InvariantCulture);
                // SQL's extension gives all NaNs one equality class below -infinity.
                if (double.IsNaN(first))
                {
                    return double.IsNaN(second) ? 0 : -1;
                }
                if (double.IsNaN(second))
                {
                    return 1;
                }
                // IEEE signed zeros compare equal; infinities retain their order.
                return first.CompareTo(second);
            }
            if (leftApproximate)
            {
                return CompareApproximateToExact(Convert.ToDouble(left, CultureInfo.InvariantCulture),
                    Convert.ToDecimal(right, CultureInfo.InvariantCulture));
            }
            if (rightApproximate)
            {
                return -CompareApproximateToExact(Convert.ToDouble(right, CultureInfo.InvariantCulture),
                    Convert.ToDecimal(left, CultureInfo.InvariantCulture));
            }
            return Convert.ToDecimal(left, CultureInfo.InvariantCulture)
                .CompareTo(Convert.ToDecimal(right, CultureInfo.InvariantCulture));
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
    /// Hashes the same equality classes as <see cref="Compare"/>. Finite numerics
    /// use reduced exact fractions, independent of runtime type and decimal scale.
    /// NaN payloads and signed zeros each share one hash.
    /// </summary>
    internal static int GetHashCode(object? value, Collation collation)
    {
        if (value is null)
        {
            return 0;
        }
        if (value is SqlEnumValue label)
        {
            return HashCode.Combine(StringComparer.OrdinalIgnoreCase.GetHashCode(label.TypeName), label.Label.Id);
        }
        if (value is SqlArray array) { return array.Hash(collation); }
        if (IsNumber(value))
        {
            (BigInteger Numerator, BigInteger Denominator) fraction;
            if (value is float or double)
            {
                double approximate = Convert.ToDouble(value, CultureInfo.InvariantCulture);
                if (!double.IsFinite(approximate))
                {
                    return approximate.GetHashCode();
                }
                fraction = BinaryFraction(approximate);
            }
            else
            {
                fraction = DecimalFraction(Convert.ToDecimal(value, CultureInfo.InvariantCulture));
            }
            BigInteger divisor = BigInteger.GreatestCommonDivisor(BigInteger.Abs(fraction.Numerator), fraction.Denominator);
            return HashCode.Combine(fraction.Numerator / divisor, fraction.Denominator / divisor);
        }
        if (value is SqlJsonbValue jsonb) { value = jsonb.Key; }
        if (value is byte[] bytes)
        {
            var hash = new HashCode();
            foreach (byte item in bytes)
            {
                hash.Add(item);
            }
            return hash.ToHashCode();
        }
        return value switch
        {
            SqlCharacter character => collation.GetHashCode(character.Text),
            string text => collation.GetHashCode(text),
            DateOnly date => date.ToDateTime(TimeOnly.MinValue).Ticks.GetHashCode(),
            DateTime timestamp => timestamp.Ticks.GetHashCode(),
            DateTimeOffset instant => instant.UtcTicks.GetHashCode(),
            SqlLargeValue large => GetHashCode(SqlLargeValue.Read(large), collation),
            _ => value.GetHashCode(),
        };
    }

    /// <summary>Recognizes the signed integer, decimal and IEEE SQL numeric families.</summary>
    private static bool IsNumber(object value) => value is sbyte or short or int or long or float or double or decimal;

    /// <summary>
    /// Compares the exact binary significand/exponent with the decimal coefficient/scale.
    /// Neither operand is rounded to the other's format, preserving transitivity even
    /// between adjacent doubles, tiny subnormals and 96-bit decimal integers.
    /// </summary>
    private static int CompareApproximateToExact(double approximate, decimal exact)
    {
        if (double.IsNaN(approximate) || double.IsNegativeInfinity(approximate))
        {
            return -1;
        }
        if (double.IsPositiveInfinity(approximate))
        {
            return 1;
        }

        var binary = BinaryFraction(approximate);
        var dec = DecimalFraction(exact);
        return (binary.Numerator * dec.Denominator).CompareTo(dec.Numerator * binary.Denominator);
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

    /// <summary>Extracts a decimal's signed 96-bit coefficient and power-of-ten denominator.</summary>
    private static (BigInteger Numerator, BigInteger Denominator) DecimalFraction(decimal value)
    {
        Span<int> parts = stackalloc int[4];
        decimal.GetBits(value, parts);
        BigInteger decimalCoefficient = (BigInteger)(uint)parts[0]
            + ((BigInteger)(uint)parts[1] << 32) + ((BigInteger)(uint)parts[2] << 64);
        if (parts[3] < 0)
        {
            decimalCoefficient = -decimalCoefficient;
        }
        int scale = (parts[3] >> 16) & 0xff;
        return (decimalCoefficient, BigInteger.Pow(10, scale));
    }
}
