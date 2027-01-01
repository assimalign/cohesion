using System;
using System.Linq;
using System.Threading;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Sql.Tests.TestObjects;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Tests;

public sealed class SqlByteSortKeyTests
{
    [Fact(DisplayName = "Cohesion Test [Sql] - Numeric width changes cannot round a key or merge adjacent integers")]
    public void Encode_DifferentWidth_ShouldAcceptOnlyExactConversions()
    {
        // Arrange
        var floating = new SqlByteOrder([SqlByteSortCase.Key(DatabaseType.Float64)], _ => { }, _ => { }, default);
        var integer = new SqlByteOrder([SqlByteSortCase.Key(DatabaseType.Int32)], _ => { }, _ => { }, default);

        // Act
        bool rounded = floating.Encode([9007199254740993L]);
        bool fractional = integer.Encode([1.5m]);
        bool overflow = integer.Encode([long.MinValue]);
        bool exact = integer.Encode([-101m]);
        var bytes = integer.Pending.ToArray();

        // Assert
        rounded.ShouldBeFalse();
        fractional.ShouldBeFalse();
        overflow.ShouldBeFalse();
        exact.ShouldBeTrue();
        integer.Encode([-101]).ShouldBeTrue();
        integer.Pending.ToArray().ShouldBe(bytes);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Mixed text and enum keys return to value comparison in either order")]
    [InlineData(false)]
    [InlineData(true)]
    public void Encode_MixedLabels_ShouldDeclineTheSecondFamily(bool labelFirst)
    {
        // Arrange
        var key = SqlByteSortCase.Key(DatabaseType.String);
        var label = SqlEnumDefinition.Create("colour", ["red", "green"]).Find("green");
        var order = new SqlByteOrder([key], _ => { }, _ => { }, CancellationToken.None);

        // Act
        bool first = order.Encode([labelFirst ? label : "green"]);
        bool second = order.Encode([labelFirst ? "green" : label]);

        // Assert
        first.ShouldBeTrue();
        second.ShouldBeFalse();
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - File and resident components have SQL order in both directions")]
    public void Encode_AllTypes_ShouldPreservePairwiseOrder()
    {
        // Arrange
        foreach (var (type, values) in SqlByteSortCase.Values())
        {
            foreach (var collation in new[] { Collation.Binary, Collation.CaseInsensitive, Collation.CaseAccentInsensitive })
            {
                foreach (bool descending in new[] { false, true })
                {
                    foreach (bool first in new[] { false, true })
                    {
                        var key = SqlByteSortCase.Key(type, descending, first, collation);
                        var order = new SqlByteOrder([key], _ => { }, _ => { }, CancellationToken.None);
                        var column = new SqlTempSortKeyCodec.Column(descending, first, collation);

                        // Act
                        foreach (var value in values)
                        {
                            order.Encode([value]).ShouldBeTrue();
                            SqlTempSortKeyCodec.TryEncode([value], [column], [0], out var prior).ShouldBeTrue();
                            order.Pending.Length.ShouldBeLessThanOrEqualTo(prior.Length, type.ToString());
                            order.Add();
                        }
                        var bytes = Enumerable.Range(0, values.Length).Select(i => order.Key(i).ToArray()).ToArray();

                        // Assert
                        for (int i = 0; i < values.Length; i++)
                        {
                            object? recovered = order.Values(i, null)[0];
                            SqlPlanExecutor.CompareWindowKey(values[i], recovered, key, collation).ShouldBe(0, type.ToString());
                        }
                        for (int i = 0; i < values.Length; i++)
                        {
                            for (int j = 0; j < values.Length; j++)
                            {
                                int expected = SqlPlanExecutor.CompareWindowKey(values[i], values[j], key, collation);
                                Math.Sign(bytes[i].AsSpan().SequenceCompareTo(bytes[j])).ShouldBe(Math.Sign(expected), type.ToString());
                            }
                        }
                    }
                }
            }
        }
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - All decimal scales preserve last digits, sign and canonical equality")]
    public void Encode_Decimals_ShouldKeepEveryDigit()
    {
        // Arrange
        var random = new Random(74499);
        var key = SqlByteSortCase.Key(DatabaseType.Decimal);
        var order = new SqlByteOrder([key], _ => { }, _ => { }, CancellationToken.None);
        for (byte scale = 0; scale <= 28; scale++)
        {
            for (int sample = 0; sample < 80; sample++)
            {
                int low = random.Next(), middle = random.Next(), high = random.Next();
                bool negative = sample % 2 == 0;
                var a = new decimal(low, middle, high, negative, scale);
                var b = new decimal(low + 1, middle, high, negative, scale);

                // Act
                order.Encode([a]).ShouldBeTrue();
                byte[] left = order.Pending.ToArray();
                order.Encode([b]).ShouldBeTrue();

                // Assert
                Math.Sign(left.AsSpan().SequenceCompareTo(order.Pending.Span)).ShouldBe(decimal.Compare(a, b));
                if (scale == 28) { continue; }
                order.Encode([new decimal(low, 0, 0, negative, scale)]).ShouldBeTrue();
                var unscaled = order.Pending.ToArray();
                order.Encode([new decimal((int)(10L * low), (int)(10L * low >> 32), 0, negative, (byte)(scale + 1))]).ShouldBeTrue();
                order.Pending.ToArray().ShouldBe(unscaled);
            }
        }
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - A negative decimal ends before the next window partition component")]
    public void Same_DecimalPartition_ShouldIgnoreFollowingKeys()
    {
        // Arrange
        var key = SqlByteSortCase.Key(DatabaseType.Decimal, true);
        var order = new SqlByteOrder([DatabaseType.Decimal, DatabaseType.Int32], 4, _ => { }, _ => { }, default);
        decimal[] numbers = [-1.01m, -1.00m, -1m, -1.010m];

        // Act
        for (int i = 0; i < numbers.Length; i++)
        {
            order.Append(0, numbers[i], key).ShouldBeTrue();
            order.Append(1, i, SqlByteSortCase.Key(DatabaseType.Int32)).ShouldBeTrue();
            order.Finish(i);
        }
        order.Sort();

        // Assert
        Enumerable.Range(0, 4).Select(order.Row).ShouldBe([1, 2, 0, 3]);
        Enumerable.Range(1, 3).Select(i => order.Same(i, order.Prefix(1))).ShouldBe([true, false, true]);
    }
}
