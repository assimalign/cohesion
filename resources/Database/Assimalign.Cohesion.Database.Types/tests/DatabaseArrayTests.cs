using System;
using System.Buffers.Binary;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Database.Types.Tests;

public sealed class DatabaseArrayTests
{
    [Fact(DisplayName = "Cohesion Test [Types] - Array descriptors require exactly one scalar type")]
    public void Create_ArrayDescriptor_ShouldValidateShape()
    {
        var element = new DatabaseTypeInfo(DatabaseType.Decimal, precision: 6, scale: 2);
        var array = new DatabaseTypeInfo(DatabaseType.Array, elementType: element);
        array.ElementType.ShouldBeSameAs(element);
        array.Scale.ShouldBe(2);
        element.ElementType.ShouldBeNull();
        var text = new DatabaseTypeInfo(DatabaseType.Array, maxLength: 7, elementType: new(DatabaseType.String));
        text.ElementType!.MaxLength.ShouldBe(7);
        Should.Throw<DatabaseTypeException>(() => new DatabaseTypeInfo(DatabaseType.Array));
        Should.Throw<DatabaseTypeException>(() => new DatabaseTypeInfo(DatabaseType.String, elementType: element));
        foreach (var invalid in new[] { array, new(DatabaseType.Null), new(DatabaseType.Vector), new((DatabaseType)255) })
        {
            Should.Throw<DatabaseTypeException>(() => new DatabaseTypeInfo(DatabaseType.Array, elementType: invalid));
        }
    }

    [Fact(DisplayName = "Cohesion Test [Types] - Array payload pins bitmap order, count and tagless scalar sequence")]
    public void EncodeComponent_Array_ShouldMatchPinnedBytes()
    {
        short?[] values = [1, null, -1, 2, null, null, 3, 4, null];
        byte[] encoded = [21, 3, 0, 0, 0, 9, 0x32, 1, 128, 1, 127, 255, 128, 2, 128, 3, 128, 4];
        DatabaseValueCodec.EncodeComponent(values).ShouldBe(encoded);
        DatabaseValueCodec.DecodeComponent(encoded).ShouldBeOfType<short?[]>().ShouldBe(values);
        var writer = new DatabaseKeyWriter();
        DatabaseValueCodec.Append(writer, values);
        writer.AppendInt32(42);
        var reader = new DatabaseKeyReader(writer.WrittenSpan);
        reader.Skip();
        reader.ReadInt32().ShouldBe(42);
        reader.IsAtEnd.ShouldBeTrue();
        DatabaseValueCodec.EncodeComponent(new byte[] { 42 })[0].ShouldBe((byte)DatabaseType.Binary);
        DatabaseValueCodec.EncodeComponent(new sbyte[] { 42 })[0].ShouldBe((byte)DatabaseType.Array);
    }

    [Fact(DisplayName = "Cohesion Test [Types] - The array count limit is inclusive and enforced on both paths")]
    public void EncodeComponent_ArrayCount_ShouldEnforceLimit()
    {
        var full = new int?[65535];
        var bytes = DatabaseValueCodec.EncodeComponent(full);
        DatabaseValueCodec.DecodeComponent(bytes).ShouldBeOfType<int?[]>().Length.ShouldBe(full.Length);
        Should.Throw<DatabaseTypeException>(() => DatabaseValueCodec.EncodeComponent(new int?[65536])).Message.ShouldStartWith("CK02007");
        BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(2), 65536);
        Should.Throw<DatabaseTypeException>(() => DatabaseValueCodec.DecodeComponent(bytes)).Message.ShouldStartWith("CK02007");
    }

    [Fact(DisplayName = "Cohesion Test [Types] - Damaged array payloads can only decode or fail with the codec exception")]
    public void DecodeComponent_MutatedArrays_ShouldFailSafely()
    {
        // A zero separates two UTF-8 runs. The escape must not hide a truncated scalar.
        byte[] text = [(byte)DatabaseType.String, 0, 0xC2, 0, 255, 0x80, 0, 0];
        byte[] array = [(byte)DatabaseType.Array, (byte)DatabaseType.String, 0, 0, 0, 1, 0, .. text[1..]];
        foreach (byte[] payload in new[] { text, array })
        {
            Should.Throw<DatabaseTypeException>(() => new DatabaseKeyReader(payload).Skip())
                .Message.ShouldStartWith("CK02016:", Case.Sensitive);
            Should.Throw<DatabaseTypeException>(() => DatabaseValueCodec.DecodeComponent(payload))
                .Message.ShouldStartWith("CK02016:", Case.Sensitive);
        }

        foreach (var value in new Array[] { new string?[] { "abc", null, "\0" }, new decimal?[] { -333.1m, 1, null },
            new DateTimeOffset?[] { DateTimeOffset.MinValue, null }, new DateOnly[] { DateOnly.MaxValue },
            new TimeOnly[] { TimeOnly.MinValue }, new DateTime[] { DateTime.MaxValue }, new int?[] { 1, null, 3 } })
        {
            byte[] bytes = DatabaseValueCodec.EncodeComponent(value);
            for (int i = 0; i < bytes.Length; i++)
            {
                Should.Throw<DatabaseTypeException>(() => DatabaseValueCodec.DecodeComponent(bytes.AsSpan(0, i)));
                for (int bit = 1; bit < 256; bit <<= 1)
                {
                    bytes[i] ^= (byte)bit;
                    try { DatabaseValueCodec.DecodeComponent(bytes); }
                    catch (DatabaseTypeException) { }
                    bytes[i] ^= (byte)bit;
                }
            }
        }
    }
}
