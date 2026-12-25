using System;
using System.Globalization;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Types.Internal;

namespace Assimalign.Cohesion.Database.Types.Tests;

public sealed class ApproximateNumberTests
{
    [Theory(DisplayName = "Cohesion Test [Database.Types] - Approximate numbers: a double becomes the digits it prints")]
    [InlineData(0d, "0")]
    [InlineData(1d, "1")]
    [InlineData(0.1, "0.1")]
    [InlineData(-2.675, "-2.675")]
    [InlineData(1d / 3d, "0.3333333333333333")]
    [InlineData(0.1 + 0.2, "0.30000000000000004")]
    [InlineData(1e15 + 0.125, "1000000000000000.1")]
    [InlineData(-9007199254740991d, "-9007199254740991")]
    [InlineData(9007199254740992d, "9007199254740992")]
    [InlineData(1152921504606846976d, "1152921504606847000")]
    [InlineData(1e28, "10000000000000000000000000000")]
    [InlineData(7.922816251426433e28, "79228162514264330000000000000")]
    [InlineData(1e-28, "0.0000000000000000000000000001")]
    public void ToDecimal_Double_ShouldKeepPrintedDigits(double value, string expected)
    {
        // Act
        decimal number = ApproximateNumber.ToDecimal(value);

        // Assert
        ShouldBeExactly(number, expected);
    }

    [Theory(DisplayName = "Cohesion Test [Database.Types] - Approximate numbers: a float becomes the digits it prints")]
    [InlineData(0f, "0")]
    [InlineData(0.1f, "0.1")]
    [InlineData(-2.675f, "-2.675")]
    [InlineData(1f / 3f, "0.33333334")]
    [InlineData(-16777215f, "-16777215")]
    [InlineData(16777216f, "16777216")]
    [InlineData(100000008f, "100000010")]
    [InlineData(1e28f, "10000000000000000000000000000")]
    [InlineData(1e-28f, "0.0000000000000000000000000001")]
    public void ToDecimal_Float_ShouldKeepPrintedDigits(float value, string expected)
    {
        // Act
        decimal number = ApproximateNumber.ToDecimal(value);

        // Assert
        ShouldBeExactly(number, expected);
    }

    [Theory(DisplayName = "Cohesion Test [Database.Types] - Approximate numbers: digits past the 28th decimal place are rounded")]
    [InlineData(1.23456789012345e-20, "0.0000000000000000000123456789")]
    [InlineData(-9.6e-29, "-0.0000000000000000000000000001")]
    [InlineData(4e-29, "0")]
    [InlineData(-4e-29, "0")]
    [InlineData(double.Epsilon, "0")]
    [InlineData(-double.Epsilon, "0")]
    public void ToDecimal_DigitsPastTheLastPlace_ShouldRound(double value, string expected)
    {
        // Act
        decimal number = ApproximateNumber.ToDecimal(value);

        // Assert: a zero carries no sign and no 28 empty decimal places.
        ShouldBeExactly(number, expected);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Types] - Approximate numbers: a negative zero becomes a plain zero")]
    public void ToDecimal_NegativeZero_ShouldBePlainZero()
    {
        // Act
        decimal number = ApproximateNumber.ToDecimal(double.NegativeZero);
        decimal narrow = ApproximateNumber.ToDecimal(float.NegativeZero);

        // Assert
        ShouldBeExactly(number, "0");
        ShouldBeExactly(narrow, "0");
    }

    [Theory(DisplayName = "Cohesion Test [Database.Types] - Approximate numbers: a double that no decimal can hold is refused")]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(double.NegativeInfinity)]
    [InlineData(7.922816251426434e28)]
    [InlineData(-7.922816251426434e28)]
    [InlineData(double.MaxValue)]
    public void ToDecimal_DoubleOutsideRange_ShouldOverflow(double value)
    {
        // Act / Assert
        Should.Throw<OverflowException>(() => ApproximateNumber.ToDecimal(value));
    }

    [Theory(DisplayName = "Cohesion Test [Database.Types] - Approximate numbers: a float that no decimal can hold is refused")]
    [InlineData(float.NaN)]
    [InlineData(float.PositiveInfinity)]
    [InlineData(float.NegativeInfinity)]
    [InlineData(7.9228163e28f)]
    [InlineData(float.MinValue)]
    public void ToDecimal_FloatOutsideRange_ShouldOverflow(float value)
    {
        // Act / Assert
        Should.Throw<OverflowException>(() => ApproximateNumber.ToDecimal(value));
    }

    [Fact(DisplayName = "Cohesion Test [Database.Types] - Approximate numbers: every converted number reads back as the same double or float")]
    public void ToDecimal_RandomNumbers_ShouldReadBackUnchanged()
    {
        // Arrange: numbers of at least 1e-11, whose 17 digits end before the 28th decimal place.
        var random = new Random(20261224);

        for (int round = 0; round < 20_000; round++)
        {
            double sign = random.Next(2) == 0 ? -1d : 1d;
            double value = sign * (0.1 + 0.9 * random.NextDouble()) * Math.Pow(10, random.Next(-10, 28));
            float single = (float)value;

            // Act
            decimal number = ApproximateNumber.ToDecimal(value);
            decimal narrow = ApproximateNumber.ToDecimal(single);

            // Assert
            double.Parse(number.ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture).ShouldBe(value);
            float.Parse(narrow.ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture).ShouldBe(single);
        }
    }

    private static void ShouldBeExactly(decimal actual, string expected)
    {
        // The bits also pin the scale and the sign, which decimal's equality ignores.
        decimal number = decimal.Parse(expected, CultureInfo.InvariantCulture);
        actual.ShouldBe(number);
        decimal.GetBits(actual).ShouldBe(decimal.GetBits(number));
    }
}
