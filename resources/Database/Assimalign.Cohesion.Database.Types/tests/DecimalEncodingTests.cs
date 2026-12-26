using System;
using System.Globalization;
using System.Linq;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Database.Types.Tests;

/// <summary>
/// Tests for the two forms of a decimal: a value keeps its scale, and a key holds only the number.
/// </summary>
public class DecimalEncodingTests
{
    [Theory(DisplayName = "Cohesion Test [Database.Types] - Decimal value: a scale round-trips in a fixed form")]
    [InlineData("0", "2000")]
    [InlineData("0.00", "2200")]
    [InlineData("7", "200107")]
    [InlineData("7.0", "210146")]
    [InlineData("1.50", "220196")]
    [InlineData("-1.50", "620196")]
    [InlineData("256", "20020001")]
    [InlineData("1234.56", "220340E201")]
    [InlineData("0.0000000000000000000000000001", "3C0101")]
    [InlineData("4294967296", "20050000000001")]
    [InlineData("79228162514264337593543950335", "200CFFFFFFFFFFFFFFFFFFFFFFFF")]
    [InlineData("-7.9228162514264337593543950335", "7C0CFFFFFFFFFFFFFFFFFFFFFFFF")]
    public void EncodeComponent_Decimal_ShouldKeepScale(string text, string payload)
    {
        // Arrange
        decimal value = decimal.Parse(text, CultureInfo.InvariantCulture);

        // Act
        byte[] encoded = DatabaseValueCodec.EncodeComponent(value);
        var decoded = DatabaseValueCodec.DecodeComponent(encoded).ShouldBeOfType<decimal>();

        // Assert
        Convert.ToHexString(encoded).ShouldBe(((byte)DatabaseType.Decimal).ToString("X2", CultureInfo.InvariantCulture) + payload);
        decimal.GetBits(decoded).ShouldBe(decimal.GetBits(value));
    }

    [Fact(DisplayName = "Cohesion Test [Database.Types] - Decimal value: every number and scale round-trips and Skip takes the same bytes")]
    public void Append_RandomDecimals_ShouldRoundTripExactly()
    {
        // Arrange
        var random = new Random(8);
        var values = new decimal[20_000];
        for (int i = 0; i < values.Length; i++)
        {
            int bits = random.Next(97);
            var coefficient = ((UInt128)random.NextInt64() << 64 | (ulong)random.NextInt64()) & ((UInt128.One << bits) - 1);
            values[i] = new decimal((int)(uint)coefficient, (int)(uint)(coefficient >> 32), (int)(uint)(coefficient >> 64),
                coefficient != 0 && random.Next(2) == 0, (byte)random.Next(29));
        }
        var writer = new DatabaseKeyWriter();
        for (int i = 0; i < values.Length; i++)
        {
            DatabaseValueCodec.Append(writer, values[i]);
            writer.AppendInt32(i);
        }

        // Act / Assert
        var reader = new DatabaseKeyReader(writer.WrittenSpan);
        var skipped = new DatabaseKeyReader(writer.WrittenSpan);
        for (int i = 0; i < values.Length; i++)
        {
            decimal.GetBits(reader.ReadDecimal()).ShouldBe(decimal.GetBits(values[i]));
            reader.ReadInt32().ShouldBe(i);
            skipped.Skip();
            skipped.ReadInt32().ShouldBe(i);
        }
        reader.IsAtEnd.ShouldBeTrue();
    }

    [Fact(DisplayName = "Cohesion Test [Database.Types] - Decimal value: negative zero is stored without its sign")]
    public void EncodeComponent_NegativeZero_ShouldLoseSign()
    {
        // Act
        byte[] encoded = DatabaseValueCodec.EncodeComponent(-0.0m);

        // Assert
        encoded.ShouldBe(DatabaseValueCodec.EncodeComponent(0.0m));
    }

    [Fact(DisplayName = "Cohesion Test [Database.Types] - Decimal value: an array keeps the scale of each element")]
    public void EncodeComponent_DecimalArray_ShouldKeepScales()
    {
        // Arrange
        decimal?[] values = [1.50m, 1.5m, null, 0.00m, -7m];

        // Act
        var decoded = DatabaseValueCodec.DecodeComponent(DatabaseValueCodec.EncodeComponent(values)).ShouldBeAssignableTo<Array>()!;

        // Assert
        string.Join('|', decoded.Cast<object?>().Select(value => value is null ? "null" : Convert.ToString(value, CultureInfo.InvariantCulture)))
            .ShouldBe("1.50|1.5|null|0.00|-7");
    }

    [Theory(DisplayName = "Cohesion Test [Database.Types] - Decimal key: equal numbers are equal keys and read back with the smallest scale")]
    [InlineData("7", "7.0", "7")]
    [InlineData("1.50", "1.5000", "1.5")]
    [InlineData("0", "0.00", "0")]
    [InlineData("700", "700.00", "700")]
    [InlineData("-0.0100", "-0.01", "-0.01")]
    [InlineData("1000000000000000000000000000", "1000000000000000000000000000.0", "1000000000000000000000000000")]
    [InlineData("79228162514264337593543950335", "79228162514264337593543950335", "79228162514264337593543950335")]
    [InlineData("0.0000000000000000000000000001", "0.0000000000000000000000000001", "0.0000000000000000000000000001")]
    public void AppendDecimal_EqualNumbers_ShouldGiveOneKey(string first, string second, string read)
    {
        // Act
        byte[] key = new DatabaseKeyWriter().AppendDecimal(decimal.Parse(first, CultureInfo.InvariantCulture)).ToArray();
        byte[] other = new DatabaseKeyWriter().AppendDecimal(decimal.Parse(second, CultureInfo.InvariantCulture)).ToArray();
        decimal decoded = new DatabaseKeyReader(key).ReadDecimal();

        // Assert
        key.ShouldBe(other);
        decoded.ToString(CultureInfo.InvariantCulture).ShouldBe(read);
    }

    [Theory(DisplayName = "Cohesion Test [Database.Types] - Decimal: a malformed component is refused")]
    [InlineData("20", true)] // No length.
    [InlineData("3D0101", true)] // Scale 29.
    [InlineData("A00101", true)] // An unknown bit.
    [InlineData("200D01010101010101010101010101", true)] // More than 96 bits.
    [InlineData("200201", true)] // Truncated.
    [InlineData("20020100", true)] // A high zero byte.
    [InlineData("6000", true)] // A negative zero.
    [InlineData("0241020202020202020202020202020202020202020202020202020202020202020200", false)] // Too many digits.
    [InlineData("02660405010309030407070A03010A040905070405070404080507010805040208070903020205060700", false)] // More than 128 bits.
    [InlineData("025C0A0A0A0A0A0A0A0A0A0A0A0A0A0A0A0A0A0A0A0A0A0A0A0A0A0A0A0A0A00", false)] // More than 96 bits.
    [InlineData("02FF0200", false)] // Too large.
    [InlineData("02000200", false)] // Too small.
    public void ReadDecimal_MalformedComponent_ShouldThrow(string payload, bool skipRefuses)
    {
        // Arrange
        byte[] component = [(byte)DatabaseType.Decimal, .. Convert.FromHexString(payload)];

        // Act / Assert
        Should.Throw<DatabaseTypeException>(() => new DatabaseKeyReader(component).ReadDecimal()).Message
            .ShouldContain(skipRefuses ? "invalid decimal component" : "the Decimal component is outside the range of its type");
        if (skipRefuses)
        {
            Should.Throw<DatabaseTypeException>(() => new DatabaseKeyReader(component).Skip()).Message.ShouldContain("invalid decimal component");
        }
    }

    [Fact(DisplayName = "Cohesion Test [Database.Types] - Decimal value: writing and reading allocates nothing")]
    public void AppendAndRead_WarmWriter_ShouldNotAllocate()
    {
        // Arrange
        object value = 1234.56m;
        var writer = new DatabaseKeyWriter();
        decimal sum = 0;
        Run(100);
        writer.Reset();

        // Act
        long before = GC.GetAllocatedBytesForCurrentThread();
        Run(100);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        // Assert
        allocated.ShouldBe(0);
        sum.ShouldBe(200 * 1234.56m);

        void Run(int count)
        {
            for (int i = 0; i < count; i++) { DatabaseValueCodec.Append(writer, value); }
            var reader = new DatabaseKeyReader(writer.WrittenSpan);
            while (!reader.IsAtEnd) { sum += reader.ReadDecimal(); }
        }
    }
}
