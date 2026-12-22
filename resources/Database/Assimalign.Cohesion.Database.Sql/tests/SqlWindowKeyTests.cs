using System;
using System.Text;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Sql.Tests.TestObjects;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Tests;

public sealed class SqlWindowKeyTests
{
    [Fact(DisplayName = "Cohesion Test [Sql] - Window text keys match the original bounded writer for every collation (#1874)")]
    public void TryWriteSortKey_GeneratedText_ShouldMatchOriginalBytesAndRefusals()
    {
        // Arrange. Change collation on the same text and scratch before changing input.
        const int seed = 1874;
        var random = new Random(seed);
        Collation[] collations = [Collation.Binary, Collation.CaseInsensitive, Collation.CaseAccentInsensitive];
        string[] alphabet = ["a", "Z", " ", "0", "\0", "É", "Ǻ", "ß", "İ", "Σ", "ς", "E\u0301", "\u0327",
            "\u0903", "\u20DD", "각", "\U00010400", "\U0001E900", "\U00016D6A", "\U0001D15E", "\U0010FFFF"];
        var text = new StringBuilder();
        object?[] values = [null];
        var columns = new SqlTempSortKeyCodec.Column[1];
        var left = new byte[1];
        var right = new byte[1];
        var expected = new byte[400_000];
        var actual = new byte[expected.Length];

        // Act / Assert
        for (int i = 0; i < 100_000; i++)
        {
            text.Clear();
            text.Append(i).Append(' ');
            int count = random.Next(1, 25);
            for (int j = 0; j < count; j++)
            {
                text.Append(alphabet[random.Next(alphabet.Length)]);
            }
            Check(text.ToString(), i, 512);
            if (i % 37 == 0)
            {
                text.Append(i % 2 == 0 ? '\ud800' : '\udfff');
                Check(text.ToString(), i, 512);
            }
        }
        foreach (string edge in new[] { "", "\0", "A\0B", "É", "\ud800", "\udc00", "abc\ud800x", "\U00016D6A", "\u0301" })
        {
            for (int bound = 0; bound <= 16; bound++)
            {
                Check(edge, bound, bound);
                Check(new SqlCharacter(edge + "   "), bound + 1, bound);
            }
        }
        Check(new string('각', 40_000), 100_000, actual.Length);

        void Check(object input, int index, int bound)
        {
            values[0] = input;
            foreach (var collation in collations)
            {
                columns[0] = new((index & 1) != 0, (index & 2) != 0, collation);
                left[0] = right[0] = 0;
                bool original = SqlWindowKeyReference.TryWriteSortKey(values, columns, left, expected.AsSpan(0, bound),
                    out int before, out bool wasCompatible);
                bool current = SqlPlanExecutor.TryWriteSortKey(values, columns, right, actual.AsSpan(0, bound),
                    out int after, out bool compatible);
                // Include the partially written prefix on refusal. The two buffers start
                // equal and every preceding comparison checked all writable bytes.
                if (original != current || before != after || wasCompatible != compatible || left[0] != right[0]
                    || !expected.AsSpan(0, bound).SequenceEqual(actual.AsSpan(0, bound)))
                {
                    throw new ShouldAssertException($"Seed {seed}, case {index}, bound {bound}, {collation.Name}, UTF-16 length {input.ToString()!.Length}");
                }
            }
        }
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Identical runes in adjacent columns use each column's collation and framing (#1874)")]
    public void TryWriteSortKey_SameRuneDifferentCollations_ShouldKeepSeparateComponents()
    {
        // Arrange
        object?[] values = ["É", "É", new SqlCharacter("É   "), "", "\0"];
        SqlTempSortKeyCodec.Column[] columns = [
            new(false, true, Collation.Binary), new(false, true, Collation.CaseInsensitive),
            new(false, true, Collation.CaseAccentInsensitive), new(true, true, Collation.Binary),
            new(false, true, Collation.CaseInsensitive)];
        byte[] expected = [128, 0xC3, 0x89, 0, 0, 128, 0xC3, 0xA9, 0, 0, 128, 0x65, 0, 0, 127, 255, 255, 128, 0, 255, 0, 0];
        var actual = new byte[expected.Length];

        // Act
        bool success = SqlPlanExecutor.TryWriteSortKey(values, columns, new byte[columns.Length], actual,
            out int length, out bool compatible);

        // Assert
        success.ShouldBeTrue();
        compatible.ShouldBeTrue();
        length.ShouldBe(expected.Length);
        actual.ShouldBe(expected);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Cold and repeated window and DISTINCT text keys allocate zero objects (#1874)")]
    [InlineData("binary")]
    [InlineData("case_insensitive")]
    [InlineData("case_accent_insensitive")]
    public void TryWriteSortKey_ColdAndWarmText_ShouldAllocateNothing(string name)
    {
        // Arrange. The caller supplies all workspace, including the initially unset family.
        SqlTempSortKeyCodec.Column[] columns = [new(false, true, Collation.FromName(name))];
        foreach (int size in new[] { 8, 64, 1024 })
        {
            foreach (string sample in new[] { "AA", "ÉÉ", "\U00010400\U00010400", "E\u0301", "\U00016D6A\0" })
            {
                var text = new StringBuilder();
                for (int i = 0; i < size / 2; i++) { text.Append(sample); }
                object?[] values = [text.ToString()];
                var families = new byte[1];
                var distinctFamilies = new byte[1];
                var destination = new byte[12 * size + 3];
                for (int pass = 0; pass < 2; pass++)
                {
                    // Act
                    long start = GC.GetAllocatedBytesForCurrentThread();
                    bool success = SqlPlanExecutor.TryWriteSortKey(values, columns, families, destination,
                        out int length, out bool compatible);
                    long written = GC.GetAllocatedBytesForCurrentThread();
                    bool distinct = SqlSpilledResultSet.TryWriteDistinctKey(values, columns, distinctFamilies, destination, out int other);
                    long end = GC.GetAllocatedBytesForCurrentThread();

                    // Assert. Zero managed bytes rules out even one managed allocation.
                    success.ShouldBeTrue();
                    compatible.ShouldBeTrue();
                    distinct.ShouldBeTrue();
                    other.ShouldBe(length);
                    (written - start).ShouldBe(0);
                    (end - written).ShouldBe(0);
                }
            }
        }
    }
}
