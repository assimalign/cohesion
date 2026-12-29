using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Tests;

public sealed class SqlNumericIdentityTests
{
    [Fact(DisplayName = "Cohesion Test [Sql] - Exact fractions determine mixed order and equal hashes")]
    public void Compare_AllPairs_ShouldMatchIndependentFractions()
    {
        var values = new List<object>
        {
            sbyte.MinValue, sbyte.MaxValue, short.MinValue, short.MaxValue, int.MinValue, int.MaxValue,
            long.MinValue, long.MaxValue, (sbyte)0, (short)0, 0, 0L, 0m, -0.00m, -0d, 0d, -0f, 0f,
            decimal.MinValue, decimal.MaxValue, 1e-28m, -1e-28m, 0.1m, 0.1d, 0.1f, 1m, 1.00m,
            0.5m, 0.50m, 0.5d, 0.5f, -0.25m, -0.2500m, -0.25d, -0.25f, 3.75m, 3.75d,
            0.0000000037252902984619140625m, Math.ScaleB(1d, -28),
            double.Epsilon, -double.Epsilon, double.MaxValue, double.MinValue,
            float.Epsilon, -float.Epsilon, float.MaxValue, float.MinValue,
            double.NaN, BitConverter.UInt64BitsToDouble(0x7ff8000000000123UL), float.NaN,
            double.PositiveInfinity, double.NegativeInfinity, float.PositiveInfinity, float.NegativeInfinity,
            // The nearest double is slightly smaller than this decimal.
            766.12860960989008831733834749m, 766.1286096098901d,
        };
        foreach (int power in new[] { 53, 63, 64, 96 })
        {
            double d = Math.ScaleB(1d, power);
            values.AddRange([d, -d, Math.BitIncrement(d), Math.BitDecrement(d),
                -Math.BitIncrement(d), -Math.BitDecrement(d), (float)d,
                MathF.BitDecrement((float)d), MathF.BitIncrement((float)d)]);
            if (power == 96) { continue; }
            decimal exact = (decimal)(BigInteger.One << power);
            values.AddRange([exact, -exact, exact - 1, exact + 1, 1 - exact, -exact - 1]);
            if (power == 53) { values.AddRange([(long)exact - 1, (long)exact, (long)exact + 1]); }
        }

        var random = new Random(72019);
        for (int i = 0; i < 48; i++)
        {
            long n = random.NextInt64(long.MinValue, long.MaxValue);
            var number = new decimal((int)n, (int)(n >> 32), random.Next(), n < 0, (byte)random.Next(29));
            double nearest = (double)number;
            values.AddRange([(sbyte)n, (short)n, (int)n, n, number,
                BitConverter.Int32BitsToSingle((int)n), BitConverter.Int64BitsToDouble(n),
                nearest, Math.BitIncrement(nearest), Math.BitDecrement(nearest),
                (decimal)n, n / 4m, (int)n / 4d, (int)n / 4m]);
        }
        var fractions = values.Select(Fraction).ToArray();
        var hashes = values.Select(v => SqlValueComparer.GetHashCode(v, Collation.Binary)).ToArray();
        for (int i = 0; i < values.Count; i++)
        {
            var a = fractions[i];
            for (int j = 0; j < values.Count; j++)
            {
                var b = fractions[j];
                int expected = a.Class != b.Class ? a.Class.CompareTo(b.Class) :
                    (a.Numerator * b.Denominator).CompareTo(b.Numerator * a.Denominator);
                int actual = Math.Sign(SqlValueComparer.Compare(values[i], values[j]));
                if (actual != expected || expected == 0 && hashes[i] != hashes[j])
                {
                    string pair = $"{values[i]} ({values[i].GetType().Name}), {values[j]} ({values[j].GetType().Name})";
                    actual.ShouldBe(expected, pair);
                    hashes[i].ShouldBe(hashes[j], pair);
                }
            }
        }
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - An adjacent rounded decimal cannot reverse the exact order")]
    public void CompareRoundedDecimal_ConversionError_ShouldUseExactOrder()
    {
        const decimal exact = 766.12860960989008831733834749m;
        const double probe = 766.1286096098901d;
        // Exercise the error interval independently of the runtime's conversion.
        // Converting in limbs and dividing by the rounded 10^26 puts the result
        // one double below the probe, while the exact number lies just above it.
        int[] parts = decimal.GetBits(exact);
        ulong low = ((ulong)(uint)parts[1] << 32) | (uint)parts[0];
        double rounded = (low + Math.ScaleB((uint)parts[2], 64)) / 1e26;
        rounded.ShouldBe(Math.BitDecrement(probe));
        SqlValueComparer.CompareRoundedDecimal(probe, exact, rounded).ShouldBe(-1);
        SqlValueComparer.CompareRoundedDecimal(-probe, -exact, -rounded).ShouldBe(1);
    }

    private static (int Class, BigInteger Numerator, BigInteger Denominator) Fraction(object value)
    {
        if (value is float or double)
        {
            double number = value is double d ? d : (float)value;
            if (double.IsNaN(number)) { return (-2, 0, 1); }
            if (double.IsInfinity(number)) { return (Math.Sign(number), 0, 1); }
            if (number == 0) { return (0, 0, 1); }
            // Normalize even subnormal inputs to a 53-bit integer significand.
            int shift = Math.ILogB(number) - 52;
            BigInteger significand = (long)Math.ScaleB(number, -shift);
            return (0, significand << Math.Max(0, shift), BigInteger.One << Math.Max(0, -shift));
        }
        if (value is decimal exact)
        {
            int[] parts = decimal.GetBits(exact);
            BigInteger coefficient = (uint)parts[2];
            coefficient = (coefficient << 32) + (uint)parts[1];
            coefficient = (coefficient << 32) + (uint)parts[0];
            return (0, exact < 0 ? -coefficient : coefficient, BigInteger.Pow(10, exact.Scale));
        }
        return (0, Convert.ToInt64(value, System.Globalization.CultureInfo.InvariantCulture), 1);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Adding decimal zeroes preserves narrow and wide hashes")]
    public void GetHashCode_ExtraScale_ShouldPreserveValue()
    {
        for (int i = -1000; i <= 1000; i++)
        {
            decimal value = i * 0.01m;
            var padded = i == 0 ? new decimal(0, 0, 0, true, 28) : value * 1.0000000000000000000000000m;
            padded.Scale.ShouldBeGreaterThan(value.Scale);
            SqlValueComparer.GetHashCode(padded, Collation.Binary)
                .ShouldBe(SqlValueComparer.GetHashCode(value, Collation.Binary));
        }
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Low hash bits distribute regular sequences at each spill depth")]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    [InlineData(7)]
    [InlineData(8)]
    [InlineData(9)]
    [InlineData(10)]
    [InlineData(11)]
    public void GetHashCode_RegularInputs_ShouldSpreadLowBits(int family)
    {
        var partitions = new int[SqlHashSpillPartitioning.MaximumDepth, 8];
        var buckets = new int[256];
        for (int i = 0; i < 100000; i++)
        {
            object value = family switch
            {
                0 => i,
                1 => i * 1024,
                2 => i * 0.01m,
                3 => i * 1e-28m,
                4 => i / 7d,
                5 => new Guid(i, 0, 0, new byte[8]),
                6 => Guid.Parse($"00000000-0000-0000-0000-{i:x12}"),
                7 => DateOnly.FromDayNumber(i),
                8 => DateTime.UnixEpoch.AddSeconds(i),
                9 => DateTimeOffset.UnixEpoch.AddMinutes(i),
                10 => new TimeOnly(i * TimeSpan.TicksPerMillisecond),
                _ => TimeSpan.FromHours(i),
            };
            int hash = SqlValueComparer.GetHashCode(value, Collation.Binary);
            buckets[hash & 255]++;
            for (int level = 0; level < partitions.GetLength(0); level++)
            { partitions[level, SqlHashSpillPartitioning.HashAt(hash, level) & 7]++; }
        }

        // About six standard deviations for a uniform multinomial draw.
        foreach (int count in partitions) { count.ShouldBeInRange(11875, 13125); }
        foreach (int count in buckets) { count.ShouldBeInRange(270, 511); }
    }
}
