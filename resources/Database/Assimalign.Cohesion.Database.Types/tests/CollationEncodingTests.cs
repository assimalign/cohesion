using System;
using System.Text;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Database.Types.Tests;

/// <summary>Tests persisted comparison values.</summary>
public class CollationEncodingTests
{
    [Theory(DisplayName = "Cohesion Test [Database.Types] - Encoding: folding collation keys retain canonical values and component boundaries")]
    [InlineData(0, "", "")]
    [InlineData(2, "", "")]
    [InlineData(3, "", "")]
    [InlineData(0, "É\0A\u0301東京😀\uFFFD", "É\0A\u0301東京😀\uFFFD")]
    [InlineData(2, "É\0A\u0301東京😀\uFFFD", "é\0a\u0301東京😀\uFFFD")]
    [InlineData(3, "É\0A\u0301東京😀\uFFFD", "e\0a東京😀\uFFFD")]
    [InlineData(2, "ÉCOLE\0ABC", "école\0abc")]
    [InlineData(3, "ÉCOLE\0ABC", "ecole\0abc")]
    public void ReadString_FoldedCompositeKey_ShouldDecodeCanonicalValue(byte id, string input, string expected)
    {
        // Arrange
        var writer = new DatabaseKeyWriter().AppendString(input, Collation.FromId(id)).AppendInt32(42);

        // Act / Assert
        var reader = new DatabaseKeyReader(writer.WrittenSpan);
        reader.ReadString(out Collation collation).ShouldBe(expected);
        collation.Id.ShouldBe(id);
        reader.ReadInt32().ShouldBe(42);
        reader.IsAtEnd.ShouldBeTrue();

        var skipped = new DatabaseKeyReader(writer.WrittenSpan);
        skipped.Skip();
        skipped.ReadInt32().ShouldBe(42);
        DatabaseValueCodec.DecodeComponent(DatabaseValueCodec.EncodeComponent(input)).ShouldBe(input);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Types] - Encoding: existing binary key bytes remain unchanged")]
    public void AppendString_Binary_ShouldPreserveExistingFormat()
    {
        byte[] actual = new DatabaseKeyWriter().AppendString("A\0é", Collation.Binary).ToArray();
        actual.ShouldBe(new byte[] { (byte)DatabaseType.String, 0, 0x41, 0, 0xFF, 0xC3, 0xA9, 0, 0 });

        // Compare to the previous read cost on identical valid escaped bytes.
        // ReadBinary uses the same unescaper as ReadString.
        byte[] binary = new DatabaseKeyWriter().AppendBinary("A\0é"u8).ToArray();
        _ = Measure();
        var (read, reference, skip) = Measure();
        read.ShouldBeLessThanOrEqualTo(reference);
        skip.ShouldBe(0L);

        (long Read, long Reference, long Skip) Measure()
        {
            long start = GC.GetAllocatedBytesForCurrentThread();
            GC.KeepAlive(new DatabaseKeyReader(actual).ReadString(out _));
            long afterRead = GC.GetAllocatedBytesForCurrentThread();
            GC.KeepAlive(Encoding.UTF8.GetString(new DatabaseKeyReader(binary).ReadBinary()));
            long afterReference = GC.GetAllocatedBytesForCurrentThread();
            new DatabaseKeyReader(actual).Skip();
            return (afterRead - start, afterReference - afterRead, GC.GetAllocatedBytesForCurrentThread() - afterReference);
        }
    }

    [Fact(DisplayName = "Cohesion Test [Database.Types] - Unknown collation identifiers fail both string reads and skips")]
    public void ReadString_UnknownCollation_ShouldRefuseReadAndSkip()
    {
        byte[] key = [(byte)DatabaseType.String, 1, 0, 0];

        Should.Throw<DatabaseTypeException>(() => new DatabaseKeyReader(key).ReadString(out _))
            .Message.ShouldContain("Unknown collation identifier 1");
        Should.Throw<DatabaseTypeException>(() => new DatabaseKeyReader(key).Skip())
            .Message.ShouldContain("Unknown collation identifier 1");
    }
}
