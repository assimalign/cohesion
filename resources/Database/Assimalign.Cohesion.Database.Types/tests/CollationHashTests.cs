using System;
using System.Globalization;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Database.Types.Tests;

public sealed class CollationHashTests
{
    [Fact(DisplayName = "Cohesion Test [Database.Types] - Text hashes are stable across processes and architectures")]
    public void GetHashCode_FixedTexts_ShouldMatchPinnedValues()
    {
        (string Text, int Binary, int Case, int Accent)[] cases =
        [
            ("", 1812186614, 1812186614, 1812186614),
            ("\0", -1302973397, -1302973397, -1302973397),
            ("A", 1675210201, 416248944, 416248944),
            ("\u0301", -1725863470, -1725863470, 1812186614),
            ("Café\0Σ😀", 28980691, 1969360070, 1297531885),
            ("A\u0301각", 789128428, -2066076757, -393235263),
            ("1234567890123456", 90854305, 90854305, 90854305),
            (new string('x', 127) + "É각😀", 1814806925, 1636016455, -659074242),
        ];
        foreach (var item in cases)
        {
            Collation.Binary.GetHashCode(item.Text).ShouldBe(item.Binary);
            Collation.CaseInsensitive.GetHashCode(item.Text).ShouldBe(item.Case);
            Collation.CaseAccentInsensitive.GetHashCode(item.Text).ShouldBe(item.Accent);
        }
    }

    [Fact(DisplayName = "Cohesion Test [Database.Types] - Folding across a buffer boundary hashes the entire canonical stream")]
    public void GetHashCode_ExpansionsAndMarksAtChunkBoundaries_ShouldIgnoreChunking()
    {
        foreach (Collation collation in new[] { Collation.CaseInsensitive, Collation.CaseAccentInsensitive })
        {
            for (int i = 0; i < 256; i++)
            {
                string input = new string('A', i) + "😀각\U00016D6AÉ" + new string('\u0301', 300) + new string('B', 513);
                string canonical = CollationOracle.Normalize(collation, input);
                int expected = Collation.Binary.GetHashCode(canonical);
                collation.GetHashCode(input).ShouldBe(expected);
                collation.GetHashCode(canonical).ShouldBe(expected);
            }
        }
    }

    [Theory(DisplayName = "Cohesion Test [Database.Types] - Low hash bits spread text across every spill level and table slot")]
    [InlineData(0)]
    [InlineData(2)]
    [InlineData(3)]
    public void GetHashCode_NumberedAndSingleChangeTexts_ShouldSpreadLowBits(byte id)
    {
        Collation collation = Collation.FromId(id);
        Check(i => "name" + i.ToString("D5", CultureInfo.InvariantCulture));
        Check(i => i.ToString(CultureInfo.InvariantCulture));
        // 500 distinct private-use scalars at each of 200 positions survive every fold.
        Check(i => string.Create(200, i, static (text, index) =>
        {
            text.Fill('a');
            text[index % 200] = (char)(0xE000 + index / 200);
        }));

        void Check(Func<int, string> create)
        {
            const int count = 100_000;
            int[,] partitions = new int[8, 8];
            int[] table = new int[256];
            for (int i = 0; i < count; i++)
            {
                uint hash = unchecked((uint)collation.GetHashCode(create(i)));
                table[hash & 255]++;
                for (int depth = 0; depth < 8; depth++)
                {
                    partitions[depth, hash & 7]++;
                    hash >>= 3;
                }
            }

            // Roughly six standard deviations at 1/8 and five at 1/256.
            foreach (int hits in partitions) { hits.ShouldBeInRange(11875, 13125); }
            foreach (int hits in table) { hits.ShouldBeInRange(293, 488); }
        }
    }
}
