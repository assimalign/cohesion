using System;
using System.Text;
using System.Threading;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Sql.Tests.TestObjects;
using Assimalign.Cohesion.Database.Types;
using Assimalign.Cohesion.Database.Types.Internal;

namespace Assimalign.Cohesion.Database.Sql.Tests;

/// <summary>
/// Checks complete text components against the pinned Unicode mappings, one scalar at a time.
/// </summary>
public sealed class SqlSortTextEncodingTests
{
    [Theory(DisplayName = "Cohesion Test [Sql] - Text keys match the scalar writer for every BMP scalar and mixed runs")]
    [InlineData("binary")]
    [InlineData("case_insensitive")]
    [InlineData("case_accent_insensitive")]
    public void Encode_TextRuns_ShouldMatchScalarSortKeys(string name)
    {
        // Arrange
        var collation = Collation.FromName(name);
        var ascending = new SqlByteOrder([SqlByteSortCase.Key(DatabaseType.String, collation: collation)],
            static _ => { }, static _ => { }, CancellationToken.None);
        var descending = new SqlByteOrder([SqlByteSortCase.Key(DatabaseType.String, true, collation: collation)],
            static _ => { }, static _ => { }, CancellationToken.None);
        const string ascii = "ABCDEFGHIJKLMNOPQRSTUVWXYZ[\\]^_`abcdefghijklmnopqrstuvwxyz";
        string run = new('Z', 127);
        string[] mixed =
        [
            "", ascii, run + ascii + run, "\0", "\0\0A\0Z\0", run + "\0" + ascii + "\0" + run,
            "E\u0301é\u0308", "\u0301\u0308", "각한글", "𐐀𐐨", "\U00016D6A", "\U0010FFFF",
            new string('Ж', 300), new string('각', 300), new string('\u0301', 300),
            run + "Ж𐐀\u0301" + run + "Ü\0각" + run + "\U00016D6A" + run,
        ];
        var expected = new byte[2 + 2 * CollationUnicodeData.MaxSortKeyBytesPerRune * 1024];

        for (int scalar = 0; scalar <= char.MaxValue; scalar++)
        {
            if (char.IsSurrogate((char)scalar)) { continue; }
            string letter = ((char)scalar).ToString();
            Verify(letter, scalar);
            Verify(ascii + letter + ascii, scalar);
        }
        foreach (string text in mixed) { Verify(text, -1); }

        void Verify(string text, int scalar)
        {
            Span<byte> bytes = stackalloc byte[CollationUnicodeData.MaxSortKeyBytesPerRune];
            int length = 0;
            foreach (var rune in text.EnumerateRunes())
            {
                int count = CollationUnicodeData.WriteSortKey(collation, rune, bytes);
                foreach (byte value in bytes[..count])
                {
                    expected[length++] = value;
                    if (value == 0) { expected[length++] = 255; }
                }
            }
            // An empty folded key has its own marker. Otherwise the first byte
            // skips both reserved markers and two zeros terminate the column.
            if (length == 0) { expected[length++] = 1; }
            else
            {
                expected[0] += 2;
                expected[length++] = 0;
                expected[length++] = 0;
            }

            // Act
            ascending.Keys[0] = descending.Keys[0] = text;
            bool up = ascending.Encode(ascending.Keys);
            bool down = descending.Encode(descending.Keys);

            // Assert
            up.ShouldBeTrue();
            down.ShouldBeTrue();
            var key = expected.AsSpan(0, length);
            if (!ascending.Pending.Span.SequenceEqual(key))
            { ascending.Pending.ToArray().ShouldBe(key.ToArray(), $"Ascending U+{scalar:X4} in {text}"); }
            for (int i = 0; i < length; i++) { key[i] ^= 255; }
            if (!descending.Pending.Span.SequenceEqual(key))
            { descending.Pending.ToArray().ShouldBe(key.ToArray(), $"Descending U+{scalar:X4} in {text}"); }
        }
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Malformed UTF-16 never acquires a replacement character in a text key")]
    [InlineData("binary")]
    [InlineData("case_insensitive")]
    [InlineData("case_accent_insensitive")]
    public void Encode_UnpairedSurrogate_ShouldDeclineTheComponent(string name)
    {
        // Arrange
        var key = SqlByteSortCase.Key(DatabaseType.String, collation: Collation.FromName(name));
        var order = new SqlByteOrder([key], static _ => { }, static _ => { }, CancellationToken.None);
        string run = new('A', 63);
        foreach (string text in new[] { "\ud800", "\udfff", run + "\ud800" + run, run + "\udc00", "Ж\0\ud800", "\udc00𐐀" })
        {
            // Act
            bool accepted = order.Encode([text]);

            // Assert
            accepted.ShouldBeFalse();
            order.PendingComplete.ShouldBeFalse();
            order.Encode([run + "𐐀" + run]).ShouldBeTrue();
        }
    }
}
