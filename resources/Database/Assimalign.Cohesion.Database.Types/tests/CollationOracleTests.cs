using System;
using System.Text;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Types.Internal;

namespace Assimalign.Cohesion.Database.Types.Tests;

public sealed class CollationOracleTests
{
    [Fact(DisplayName = "Cohesion Test [Database.Types] - ASCII folding agrees with every pinned mapping")]
    public void FoldAscii_AllCharacters_ShouldMatchUnicodeTables()
    {
        for (int i = 0; i < 128; i++)
        {
            CollationUnicodeData.TryDecompose(i, out _, out _).ShouldBeFalse();
            CollationUnicodeData.IsMark(i).ShouldBeFalse();
            int expected = i is >= 'A' and <= 'Z' ? i | 32 : i;
            CollationUnicodeData.FoldCase(i).ShouldBe(expected);
            CollationUnicodeData.FoldAscii(i).ShouldBe(expected);
        }
    }

    [Theory(DisplayName = "Cohesion Test [Database.Types] - Window scalar bytes and whole keys agree across Unicode")]
    [InlineData(0)]
    [InlineData(2)]
    [InlineData(3)]
    public void GetSortKey_AllScalars_ShouldMatchWindowFragments(byte id)
    {
        Collation collation = Collation.FromId(id);
        Span<byte> fragment = stackalloc byte[CollationUnicodeData.MaxSortKeyBytesPerRune];
        var text = new StringBuilder();
        var bytes = new System.Buffers.ArrayBufferWriter<byte>();
        for (int i = 0; i <= 0x10FFFF; i++)
        {
            if (!Rune.TryCreate(i, out var rune)) { continue; }
            text.Append(rune);
            int count = CollationUnicodeData.WriteSortKey(collation, rune, fragment);
            fragment[..count].CopyTo(bytes.GetSpan(count));
            bytes.Advance(count);
            if ((i & 1023) != 1023) { continue; }

            string value = text.ToString();
            byte[] actual = collation.GetSortKey(value);
            bytes.WrittenSpan.SequenceEqual(actual).ShouldBeTrue($"Block ending at U+{i:X}");
            // AppendString can reserve space for escapes by counting NULs in the input.
            actual.AsSpan().Count((byte)0).ShouldBe(value.AsSpan().Count('\0'));
            bytes.ResetWrittenCount();
            text.Clear();
        }
    }

    [Fact(DisplayName = "Cohesion Test [Database.Types] - Large folds keep pairs, expansions and escaped zeros intact")]
    public void AppendString_MegabyteText_ShouldPreserveCanonicalBytes()
    {
        var collation = Collation.CaseAccentInsensitive;
        string input = new string('A', 524_287) + "😀각\0" + new string('\u0301', 524_288) + "É";
        string expected = new string('a', 524_287) + "😀\u1100\u1161\u11A8\0e";
        byte[] bytes = Encoding.UTF8.GetBytes(expected);
        var writer = new DatabaseKeyWriter().AppendString(input, collation);

        writer.Reset();
        long before = GC.GetAllocatedBytesForCurrentThread();
        writer.AppendString(input, collation);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        allocated.ShouldBe(0);
        collation.Compare(input, expected).ShouldBe(0);
        collation.GetHashCode(input).ShouldBe(Collation.Binary.GetHashCode(expected));
        collation.Normalize(input).ShouldBe(expected);
        collation.GetSortKey(input).AsSpan().SequenceEqual(bytes).ShouldBeTrue();
        writer.WrittenSpan.SequenceEqual(CollationOracle.EncodeKey(collation, bytes)).ShouldBeTrue();
        new DatabaseKeyReader(writer.WrittenSpan).ReadString(out _).ShouldBe(expected);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Types] - Trailing marks can exhaust either side of an accent fold")]
    public void Compare_IgnoredSuffix_ShouldFinishBothFolds()
    {
        var collation = Collation.CaseAccentInsensitive;
        collation.Compare("", "\u0301").ShouldBe(0);
        collation.Compare("a", "a\u0301\u0327").ShouldBe(0);
        collation.Compare("a\u0301", "A").ShouldBe(0);
        collation.Compare("a", "a\u0301\0").ShouldBeLessThan(0);
        collation.Compare("\u1100\u1161", "각").ShouldBeLessThan(0);
    }

    [Theory(DisplayName = "Cohesion Test [Database.Types] - An early difference never masks invalid UTF-16")]
    [InlineData(0)]
    [InlineData(2)]
    [InlineData(3)]
    public void Compare_MalformedSuffix_ShouldValidateBothOperands(byte id)
    {
        Collation collation = Collation.FromId(id);
        string invalid = "b😀" + new string('x', 10_000) + "\uDC00";
        Should.Throw<DatabaseTypeException>(() => collation.Compare("a", invalid));
        Should.Throw<DatabaseTypeException>(() => collation.Compare(invalid, "a"));
        Should.Throw<DatabaseTypeException>(() => collation.Compare(invalid, invalid));
    }

    [Fact(DisplayName = "Cohesion Test [Database.Types] - Typed reads diagnose framing before UTF-8 and skip checks each run")]
    public void ReadString_MultipleFaults_ShouldPreserveDiagnosticOrder()
    {
        byte tag = (byte)DatabaseType.String;
        Check([tag, 1, 0xC2, 0, 7], "Unknown collation identifier 1", "Unknown collation identifier 1");
        Check([tag, 0, 0xC2], "unterminated", "unterminated");
        Check([tag, 0, 0xC2, 0], "truncated escape", "CK02016");
        Check([tag, 0, 0xC2, 0, 7], "invalid escape marker 0x07", "CK02016");
        Check([tag, 2, 0xC2, 0, 255, 0x80, 0, 7], "invalid escape marker 0x07", "CK02016");
        Check([tag, 3, 0xC2, 0, 255, 0x80, 0, 0], "CK02016", "CK02016");

        static void Check(byte[] key, string read, string skip)
        {
            var error = Should.Throw<DatabaseTypeException>(() => new DatabaseKeyReader(key).ReadString(out _));
            error.Message.ShouldContain(read, Case.Sensitive);
            if (read == "CK02016") { error.InnerException.ShouldBeOfType<DecoderFallbackException>(); }
            Should.Throw<DatabaseTypeException>(() => new DatabaseKeyReader(key).Skip())
                .Message.ShouldContain(skip, Case.Sensitive);
        }
    }

    [Fact(DisplayName = "Cohesion Test [Database.Types] - Runs and trailing zeroes preserve composite key boundaries")]
    public void AppendString_TrailingAndAdjacentZeros_ShouldEscapeEveryZero()
    {
        var writer = new DatabaseKeyWriter(16).AppendNull()
            .AppendString("A\0b\0\0", Collation.CaseInsensitive).AppendBinary("a\0b\0\0"u8).AppendNull();
        byte[] payload = [(byte)'a', 0, 255, (byte)'b', 0, 255, 0, 255, 0, 0];
        byte[] expected = [0, (byte)DatabaseType.String, 2, .. payload, (byte)DatabaseType.Binary, .. payload, 0];
        writer.ToArray().ShouldBe(expected);
    }

    [Theory(DisplayName = "Cohesion Test [Database.Types] - Edge pairs match the scalar and key oracle")]
    [InlineData(0)]
    [InlineData(2)]
    [InlineData(3)]
    public void Compare_EdgePairs_ShouldMatchOracle(byte id)
    {
        string[] corpus =
        [
            "", "a", "A", "A\0", "\0", "\0\0", "a\0b\0", "ab", "ab\u0301", "\u0301", "a\u0301",
            "e\u0301\u0327", "e\u0327\u0301", "É", "é", "e", "E", "İ", "ı", "I", "ſ", "s", "K",
            "k", "ß", "ẞ", "ss", "Σ", "ς", "σ", "각", "\u1100\u1161\u11A8", "\U00016D6A",
            "\U0001D15E", "\uD7FF", "\uE000", "\uFFFF", "\U00010000", "\U0010FFFF", "\U00010400",
            "\U00010428", "😀", "😁", "\uD800", "\uDC00", "b\uD800", "ab\uDC00c", "😀\uD801",
            new string('x', 127) + "각\0", new string('x', 128) + "😀", new string('X', 256) + "\u0301",
        ];
        var writer = new DatabaseKeyWriter(16);
        Collation collation = Collation.FromId(id);
        foreach (string left in corpus)
        {
            foreach (string right in corpus) { CheckPair(collation, writer, left, right); }
        }
    }

    [Theory(DisplayName = "Cohesion Test [Database.Types] - 100,000 random pairs match the scalar and key oracle")]
    [InlineData(0)]
    [InlineData(2)]
    [InlineData(3)]
    public void Compare_RandomPairs_ShouldMatchOracle(byte id)
    {
        Collation collation = Collation.FromId(id);
        var random = new Random(734891);
        var writer = new DatabaseKeyWriter(16);
        for (int i = 0; i < 100_000; i++)
        {
            string left = RandomText(random);
            string right = (i % 8) switch
            {
                0 => left + "\u0301",
                1 => left + RandomText(random),
                2 => left + "\0",
                3 => new string(left.AsSpan()),
                _ => RandomText(random),
            };
            if (i % 31 == 0) { (left, right) = (right, left); }
            CheckPair(collation, writer, left, right);
        }
    }

    private static string RandomText(Random random)
    {
        var text = new StringBuilder();
        int count = random.Next(100) == 0 ? random.Next(100, 300) : random.Next(18);
        bool ascii = random.Next(4) == 0;
        for (int i = 0; i < count; i++)
        {
            if (ascii) { text.Append((char)random.Next(128)); continue; }
            switch (random.Next(14))
            {
                case 0: text.Append((char)random.Next(0xC0, 0x250)); break;
                case 1: text.Append((char)random.Next(0x370, 0x400)); break;
                case 2: text.Append((char)random.Next(0x400, 0x500)); break;
                case 3: text.Append((char)random.Next(0xAC00, 0xD7A4)); break;
                case 4: text.Append(random.Next(2) == 0 ? "\u0301\u0327" : "\u0327\u0301"); break;
                case 5: text.Append(new Rune(random.Next(0x1F600, 0x1F650))); break;
                case 6: text.Append((char)random.Next(0xE000, 0xF900)); break;
                case 7: text.Append('\uFFFF'); break;
                case 8: text.Append('\0'); break;
                case 9: text.Append(new Rune(random.Next(0x10000, 0x110000))); break;
                case 10: text.Append(random.Next(2) == 0 ? "\U00016D6A" : "\u1F82"); break;
                default: text.Append((char)random.Next(128)); break;
            }
        }
        if (random.Next(128) == 0) { text.Insert(random.Next(text.Length + 1), (char)random.Next(0xD800, 0xE000)); }
        return text.ToString();
    }

    private static void CheckPair(Collation collation, DatabaseKeyWriter writer, string left, string right)
    {
        string? a = CheckValue(collation, writer, left);
        string? b = CheckValue(collation, writer, right);
        if (a is null || b is null)
        {
            Should.Throw<DatabaseTypeException>(() => collation.Compare(left, right))
                .Message.ShouldBe(ErrorMessages.CollationNormalizeDatabaseType2);
            return;
        }

        int order = CollationOracle.CompareCodePoints(a, b);
        Math.Sign(collation.Compare(left, right)).ShouldBe(Math.Sign(order));
        if (order == 0) { collation.GetHashCode(left).ShouldBe(collation.GetHashCode(right)); }
    }

    private static string? CheckValue(Collation collation, DatabaseKeyWriter writer, string input)
    {
        writer.Reset();
        string expected;
        try { expected = CollationOracle.Normalize(collation, input); }
        catch (DatabaseTypeException error)
        {
            writer.AppendInt32(17);
            byte[] prefix = writer.ToArray();
            Should.Throw<DatabaseTypeException>(() => collation.Normalize(input)).Message.ShouldBe(error.Message);
            Should.Throw<DatabaseTypeException>(() => collation.GetSortKey(input)).Message.ShouldBe(error.Message);
            Should.Throw<DatabaseTypeException>(() => collation.GetHashCode(input)).Message.ShouldBe(error.Message);
            Should.Throw<DatabaseTypeException>(() => writer.AppendString(input, collation)).Message.ShouldBe(error.Message);
            writer.WrittenSpan.SequenceEqual(prefix).ShouldBeTrue();
            return null;
        }

        string actual = collation.Normalize(input);
        actual.ShouldBe(expected);
        if (input == expected) { actual.ShouldBeSameAs(input); }
        byte[] bytes = CollationOracle.GetSortKey(collation, input);
        collation.GetSortKey(input).AsSpan().SequenceEqual(bytes).ShouldBeTrue();
        writer.AppendString(input, collation);
        writer.WrittenSpan.SequenceEqual(CollationOracle.EncodeKey(collation, bytes)).ShouldBeTrue();
        var reader = new DatabaseKeyReader(writer.WrittenSpan);
        reader.ReadString(out Collation read).ShouldBe(expected);
        read.ShouldBeSameAs(collation);
        reader.IsAtEnd.ShouldBeTrue();
        collation.GetHashCode(input).ShouldBe(Collation.Binary.GetHashCode(expected));
        return expected;
    }
}
