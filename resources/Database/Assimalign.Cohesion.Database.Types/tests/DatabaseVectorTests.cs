using System;
using System.Linq;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Database.Types.Tests;

public sealed class DatabaseVectorTests
{
    [Theory(DisplayName = "Cohesion Test [Database.Types] - Vector component round-trips at supported dimensions")]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(127)]
    [InlineData(128)]
    [InlineData(2000)]
    [InlineData(16000)]
    public void EncodeComponent_ValidDimension_ShouldRoundTripBits(int dimension)
    {
        float[] source = VectorEncodingCases.Coordinates(new Random(dimension), dimension);
        var vector = DatabaseVector.Create(source);

        byte[] payload = DatabaseValueCodec.EncodeComponent(vector);
        var restored = DatabaseValueCodec.DecodeComponent(payload).ShouldBeOfType<DatabaseVector>();

        payload.Length.ShouldBe(4 * dimension + 5);
        restored.Dimension.ShouldBe(dimension);
        for (int i = 0; i < dimension; i++)
        {
            int expected = BitConverter.SingleToInt32Bits(source[i] == 0f ? 0f : source[i]);
            BitConverter.SingleToInt32Bits(restored.Components[i]).ShouldBe(expected);
        }
    }

    [Fact(DisplayName = "Cohesion Test [Database.Types] - Vector component pins the tag, float fold and aligned terminator")]
    public void AppendVector_FiniteBoundaryValues_ShouldHaveCanonicalBytes()
    {
        float[] source = [float.MinValue, -1f, -float.Epsilon, -0f, float.Epsilon, 1f, float.MaxValue];
        var vector = DatabaseVector.Create(source);
        source.AsSpan().Fill(42f);
        byte[] expected = VectorEncodingCases.FromWords(0x00800000, 0x407fffff, 0x7ffffffe, 0x80000000,
            0x80000001, 0xbf800000, 0xff7fffff, 0);

        var writer = new DatabaseKeyWriter().AppendVector(vector);

        writer.ToArray().ShouldBe(expected);
        BitConverter.SingleToInt32Bits(vector.Components[3]).ShouldBe(0);
        var reader = new DatabaseKeyReader(expected);
        reader.PeekType().ShouldBe(DatabaseType.Vector);
        reader.ReadVector().ShouldBe(vector);
        reader.IsAtEnd.ShouldBeTrue();
    }

    [Theory(DisplayName = "Cohesion Test [Database.Types] - Vector creation refuses empty and oversized dimensions")]
    [InlineData(0)]
    [InlineData(16001)]
    public void Create_InvalidDimension_ShouldRefuse(int dimension)
    {
        Should.Throw<DatabaseTypeException>(() => DatabaseVector.Create(new float[dimension])).Message.ShouldStartWith("CK02003");
        Should.Throw<DatabaseTypeException>(() => new DatabaseTypeInfo(DatabaseType.Vector, dimension)).Message.ShouldStartWith("CK02003");
    }

    [Theory(DisplayName = "Cohesion Test [Database.Types] - Vector creation refuses nonfinite coordinates")]
    [InlineData(float.NaN)]
    [InlineData(float.PositiveInfinity)]
    [InlineData(float.NegativeInfinity)]
    public void Create_NonfiniteCoordinate_ShouldRefuse(float invalid)
    {
        Should.Throw<DatabaseTypeException>(() => DatabaseVector.Create([1f, invalid])).Message.ShouldStartWith("CK02004");
    }

    [Fact(DisplayName = "Cohesion Test [Database.Types] - Vector metadata accepts exact or unconstrained dimensions")]
    public void DatabaseTypeInfo_VectorDimension_ShouldSupportExactOrUnconstrained()
    {
        new DatabaseTypeInfo(DatabaseType.Vector).MaxLength.ShouldBeNull();
        new DatabaseTypeInfo(DatabaseType.Vector, 1).MaxLength.ShouldBe(1);
        new DatabaseTypeInfo(DatabaseType.Vector, 16_000).MaxLength.ShouldBe(16_000);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Types] - Vector reads and skips refuse the same malformed words and lengths")]
    public void ReadVector_MalformedCoordinatesOrBoundary_ShouldRefuseReadAndSkip()
    {
        byte[] valid = VectorEncodingCases.FromWords(0x80000000, 0);
        for (int length = 0; length < valid.Length; length++)
        {
            VerifyMalformed(valid[..length]);
        }

        VerifyMalformed(VectorEncodingCases.FromWords(0), "CK02003");
        // Noncanonical negative zero, both infinities and NaNs of either sign.
        foreach (uint invalid in new uint[] { 0x7fffffff, 0xff800000, 0x007fffff, 0xffc00000, 0x003fffff })
        {
            VerifyMalformed(VectorEncodingCases.FromWords(0x80000000, invalid, 0), "CK02004");
        }

        uint[] oversized = new uint[16_002];
        oversized.AsSpan(0, 16_001).Fill(0x80000000);
        VerifyMalformed(VectorEncodingCases.FromWords(oversized), "CK02003");

        byte[] trailing = [.. valid, (byte)DatabaseType.Null];
        Should.Throw<DatabaseTypeException>(() => DatabaseValueCodec.DecodeComponent(trailing));
    }

    private static void VerifyMalformed(byte[] payload, string? code = null)
    {
        string boxed = Should.Throw<DatabaseTypeException>(() => DatabaseValueCodec.DecodeComponent(payload)).Message;
        string typed = Should.Throw<DatabaseTypeException>(() =>
        {
            var reader = new DatabaseKeyReader(payload);
            reader.ReadVector();
        }).Message;
        string skipped = Should.Throw<DatabaseTypeException>(() =>
        {
            var reader = new DatabaseKeyReader(payload);
            reader.Skip();
        }).Message;
        typed.ShouldBe(boxed);
        skipped.ShouldBe(boxed);
        if (code is not null)
        {
            boxed.ShouldStartWith(code, Case.Sensitive);
        }
    }

    [Fact(DisplayName = "Cohesion Test [Database.Types] - Vector byte order matches lexicographic coordinate order and equality")]
    public void CompareTo_GeneratedCoordinatesAndPrefixes_ShouldMatchEncodedOrder()
    {
        var random = new Random(1627);
        for (int i = 0; i < 2000; i++)
        {
            float[] left = VectorEncodingCases.Coordinates(random, random.Next(1, 65));
            float[] right = (i % 4) switch
            {
                0 => left.ToArray(),
                1 => [.. left, -float.Epsilon],
                2 => left[..random.Next(1, left.Length + 1)],
                _ => VectorEncodingCases.Coordinates(random, random.Next(1, 65)),
            };

            int expected = 0;
            for (int j = 0; j < Math.Min(left.Length, right.Length) && expected == 0; j++)
            {
                expected = left[j].CompareTo(right[j]);
            }

            if (expected == 0)
            {
                expected = left.Length.CompareTo(right.Length);
            }

            var a = DatabaseVector.Create(left);
            var b = DatabaseVector.Create(right);
            byte[] aBytes = DatabaseValueCodec.EncodeComponent(a);
            byte[] bBytes = DatabaseValueCodec.EncodeComponent(b);
            Math.Sign(a.CompareTo(b)).ShouldBe(Math.Sign(expected));
            Math.Sign(aBytes.AsSpan().SequenceCompareTo(bBytes)).ShouldBe(Math.Sign(expected));
            a.Equals(b).ShouldBe(expected == 0);
            a.Equals((object)b).ShouldBe(expected == 0);
            if (expected == 0)
            {
                a.GetHashCode().ShouldBe(b.GetHashCode());
            }
        }

        var zero = DatabaseVector.Create([0f]);
        var negativeZero = DatabaseVector.Create([-0f]);
        zero.ShouldBe(negativeZero);
        zero.GetHashCode().ShouldBe(negativeZero.GetHashCode());
        zero.CompareTo(null).ShouldBeGreaterThan(0);
        zero.Equals(null).ShouldBeFalse();
    }

    [Fact(DisplayName = "Cohesion Test [Database.Types] - Numeric vectors sort after all earlier type tags")]
    public void EncodeComponent_VectorTag_ShouldSortAfterEveryEarlierIdentity()
    {
        byte[] vector = DatabaseValueCodec.EncodeComponent(DatabaseVector.Create([float.MinValue]));
        vector[0].ShouldBe((byte)20);
        foreach (DatabaseType type in Enum.GetValues<DatabaseType>())
        {
            if ((byte)type < (byte)DatabaseType.Vector)
            {
                byte[] earlier = [(byte)type];
                earlier.AsSpan().SequenceCompareTo(vector).ShouldBeLessThan(0);
            }
        }
    }

    [Fact(DisplayName = "Cohesion Test [Database.Types] - Unknown higher tags refuse in keys and wire parameters")]
    public void DecodeComponent_UnknownHigherTag_ShouldRefuseReadAndSkip()
    {
        byte[] unknown = [21, 0x80, 0, 0, 0, 0, 0, 0, 0];
        Should.Throw<DatabaseTypeException>(() => DatabaseValueCodec.DecodeComponent(unknown));
        Should.Throw<DatabaseTypeException>(() =>
        {
            var reader = new DatabaseKeyReader(unknown);
            DatabaseValueCodec.Read(ref reader);
        });
        Should.Throw<DatabaseTypeException>(() =>
        {
            var reader = new DatabaseKeyReader(unknown);
            reader.Skip();
        });
    }
}
