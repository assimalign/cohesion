using System;
using System.Collections.Generic;
using System.Linq;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Sql.Tests.TestObjects;
using Assimalign.Cohesion.Database.Types;

using static Assimalign.Cohesion.Database.Sql.Tests.TestObjects.SqlByteSortCase;
using static Assimalign.Cohesion.Database.Sql.Tests.TestObjects.SqlSharedKeyCases;

namespace Assimalign.Cohesion.Database.Sql.Tests;

public sealed class SqlSharedKeyTests
{
    [Theory(DisplayName = "Cohesion Test [Sql] - Shared key storage starts at 112 bytes of one encoded column")]
    [InlineData(111)]
    [InlineData(112)]
    [InlineData(113)]
    public void Add_ColumnAtThreshold_ShouldUseItsEncodedSize(int length)
    {
        // Arrange
        var columns = new[] { Key(DatabaseType.String), Key(DatabaseType.String, descending: true), Key(DatabaseType.Int32) };
        string text = new('x', length - 2);
        object?[][] rows = [[null, text, 3], ["short", text, 2], [new string('z', 45), text, 1]];
        var keys = FileKeys(columns, rows);
        var order = new SqlByteOrder(columns, _ => { }, _ => { }, default);

        // Act
        foreach (var row in rows)
        {
            order.Encode(row).ShouldBeTrue();
            order.Add();
        }

        // Assert
        keys[0].Length.ShouldBe(1 + length + 5);
        for (int i = 0; i < rows.Length; i++)
        {
            order.SegmentUsersForTest(i, 1).ShouldBe(length >= 112 ? rows.Length : 0);
            int columnStart = keys[i].Length - length - 5;
            order.FirstLinkForTest(i).ShouldBe(length >= 112 ? columnStart + 16 : -1);
            order.KeyLength(i).ShouldBe(keys[i].Length);
            order.Key(i).ToArray().ShouldBe(keys[i]);
        }
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Shared columns keep their own direction, collation and complete file bytes")]
    [InlineData(false)]
    [InlineData(true)]
    public void Sort_TwoSharedColumns_ShouldKeepComparisonAndFileOrder(bool descending)
    {
        // Arrange
        foreach (var (type, left, right) in LongValues())
        {
            var columns = new[]
            {
                Key(type, descending, collation: Collation.CaseAccentInsensitive),
                Key(DatabaseType.Int32),
                Key(type, !descending, first: false, collation: Collation.CaseInsensitive),
            };
            object?[][] rows =
            [
                [right, 2, left], [left, 1, right], [left, 1, left], [right, 1, right],
                [left, 2, left], [right, 1, left], [null, 2, left], [left, 1, null], [left, 1, right],
            ];
            var keys = FileKeys(columns, rows);
            var expected = StableOrder(columns, rows);
            var order = new SqlByteOrder(columns, _ => { }, _ => { }, default);

            // Act
            foreach (var row in rows)
            {
                order.Encode(row).ShouldBeTrue();
                order.Add();
            }
            order.Sort();

            // Assert
            Enumerable.Range(0, rows.Length).Select(order.Row).ShouldBe(expected, type.ToString());
            for (int i = 0; i < rows.Length; i++)
            {
                int index = order.Row(i);
                order.KeyLength(i).ShouldBe(keys[index].Length, type.ToString());
                order.Key(i).ToArray().ShouldBe(keys[index], type.ToString());
                Compare(columns, rows[index], order.Values(i, null), columns.Length).ShouldBe(0, type.ToString());
                foreach (int column in new[] { 0, 2 })
                {
                    var value = rows[index][column];
                    int users = value is null ? 0 : rows.Count(row => ReferenceEquals(row[column], value));
                    order.SegmentUsersForTest(i, column).ShouldBe(users, type.ToString());
                }
            }
        }
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Prefixes either side of a link compare as bytes, independently of segment order")]
    public void SortAndPermute_OverlappingTextPrefixes_ShouldKeepStableTies()
    {
        // Arrange
        string common = new('p', 109);
        var texts = new[] { common + "bc", common + "ab", common, common + "b", common + "a", common + "\0" };
        var rows = Enumerable.Range(0, 240).Select(i => new object?[] { texts[i % texts.Length], i }).ToList();
        var expected = rows.OrderBy(row => (string)row[0]!, StringComparer.Ordinal).Select(row => row[1]).ToArray();
        var order = new SqlByteOrder([Key(DatabaseType.String)], _ => { }, _ => { }, default);
        foreach (var row in rows)
        {
            order.Encode(row).ShouldBeTrue();
            order.Add();
        }

        // Act
        order.SortAndPermute(rows);

        // Assert
        rows.Select(row => row[1]).ShouldBe(expected);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Equal identity hashes still require equal bytes before linking and decoding")]
    public void Values_CollidingSegments_ShouldRecoverOneObjectForEachText()
    {
        // Arrange
        string common = new('a', 250);
        var values = new[] { common + "p", common + "b", common + "px", "Z" + common };
        var order = new SqlByteOrder([Key(DatabaseType.Int32), Key(DatabaseType.String), Key(DatabaseType.Int32)],
            _ => { }, _ => { }, default);
        order.ForceHashForTest(7);
        for (int i = 0; i < 24; i++)
        {
            order.Encode([i % 3, values[i % values.Length], i + 1]).ShouldBeTrue();
            order.Add();
        }

        // Act
        var decoded = Enumerable.Range(0, order.Count).Select(i => order.Values(i, null)).ToArray();

        // Assert
        for (int i = 0; i < decoded.Length; i++)
        {
            int group = i % values.Length;
            decoded[i][1].ShouldBe(values[group]);
            decoded[i][1].ShouldBeSameAs(decoded[group][1]);
            decoded[i][2].ShouldBe(i + 1);
            order.SegmentUsersForTest(i, 1).ShouldBe(6);
        }
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - A recovered key that the row returns is the object of the row")]
    [InlineData(20, false)]
    [InlineData(20, true)]
    [InlineData(250, false)]
    [InlineData(250, true)]
    public void Values_ReturnedColumn_ShouldTakeItsObjectFromTheRow(int length, bool hiddenFirst)
    {
        // Arrange
        // Output column 1 returns one text. The other text and the number behind both are not returned.
        var returned = Key(DatabaseType.String, slot: 1);
        var hidden = Key(DatabaseType.String, descending: true, collation: Collation.CaseInsensitive, slot: -1);
        var order = new SqlByteOrder([hiddenFirst ? hidden : returned, hiddenFirst ? returned : hidden,
            Key(DatabaseType.Int32, slot: -1)], _ => { }, _ => { }, default);
        var rows = Enumerable.Range(0, 6).Select(i => new object?[] { i, new string((char)('a' + (i % 3)), length) }).ToArray();
        foreach (var row in rows)
        {
            string other = new((char)('p' + ((int)row[0]! % 2)), length);
            order.Encode([hiddenFirst ? other : row[1], hiddenFirst ? row[1] : other, row[0]]).ShouldBeTrue();
            order.Add();
        }

        // Act
        var values = rows.Select((row, i) => order.Values(i, row)).ToArray();

        // Assert
        for (int i = 0; i < rows.Length; i++)
        {
            values[i][hiddenFirst ? 1 : 0].ShouldBeSameAs(rows[i][1]);
            values[i][hiddenFirst ? 0 : 1].ShouldBe(new string((char)('p' + (i % 2)), length));
            values[i][2].ShouldBe(i);
        }
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - A long key that the row returns is not decoded")]
    public void Values_ReturnedLongKey_ShouldDecodeNothing()
    {
        // Arrange
        var order = new SqlByteOrder([Key(DatabaseType.String, slot: 0), Key(DatabaseType.Int32, slot: -1)], _ => { }, _ => { }, default);
        object?[] row = [new string('a', 20_000)];
        for (int i = 0; i < 2; i++)
        {
            order.Encode([row[0], i]).ShouldBeTrue();
            order.Add();
        }

        // Act
        long start = GC.GetAllocatedBytesForCurrentThread();
        var values = order.Values(0, row);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - start;

        // Assert
        values[0].ShouldBeSameAs(row[0]);
        values[1].ShouldBe(0);
        allocated.ShouldBeLessThan(1_000);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Window partitions and peers can end at or beyond a link")]
    [InlineData(false)]
    [InlineData(true)]
    public void Same_SharedWindowColumns_ShouldRespectEveryPartitionBoundary(bool descending)
    {
        // Arrange
        var columns = new[]
        {
            Key(DatabaseType.String, descending),
            Key(DatabaseType.String, !descending, collation: Collation.CaseAccentInsensitive),
            Key(DatabaseType.String, descending),
            Key(DatabaseType.Int32),
        };
        string common = new string('z', 160) + "\0";
        string?[] first = [null, "a\0", "a\0b", new string('X', 90)];
        string[] second = [common, common + "É", common + "e", common + "e\0", common + "éé"];
        string[] third = ["\0x", "\0x\0", common, common + "y"];
        var rows = Enumerable.Range(0, 480).Select(i => new object?[]
        {
            first[i % 4], second[(i / 4) % 5], third[(i / 20) % 4], i / 80 % 3,
        }).ToArray();
        var expected = StableOrder(columns, rows);
        long live = 0;
        var order = new SqlByteOrder(columns.Select(c => c.Type).ToArray(), rows.Length,
            bytes => live += bytes, bytes => live -= bytes, default);
        for (int i = 0; i < rows.Length; i++)
        {
            for (int c = 0; c < columns.Length; c++) { order.Append(c, rows[i][c], columns[c]).ShouldBeTrue(); }
            order.Finish(i);
        }

        // Act
        order.Sort();

        // Assert
        Enumerable.Range(0, rows.Length).Select(order.Row).ShouldBe(expected);
        for (int count = 1; count <= columns.Length; count++)
        {
            int prefix = order.Prefix(count);
            for (int i = 1; i < rows.Length; i++)
            {
                bool same = Compare(columns, rows[expected[i - 1]], rows[expected[i]], count) == 0;
                order.Same(i, prefix).ShouldBe(same, $"row {i}, prefix of {count} columns");
            }
        }
        order.Release();
        live.ShouldBe(0);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Replaced segments lose their users and can return across compactions")]
    public void Replace_ReturningText_ShouldKeepOnlyLiveSegmentUsers()
    {
        // Arrange
        const int limit = 5, count = 2400;
        string common = new('q', 310);
        var texts = Enumerable.Range(0, limit + 1).Select(i => common + i).ToArray();
        var columns = new[] { Key(DatabaseType.Int32), Key(DatabaseType.String), Key(DatabaseType.String) };
        var order = new SqlByteOrder(columns, _ => { }, _ => { }, default);
        int compactions = 0;

        // Act
        for (int i = 0; i < count; i++)
        {
            // Each text has no users for one row before it wins again. The last column stays live.
            object?[] keys = [count - i, texts[i % texts.Length], common];
            if (i < limit)
            {
                order.Encode(keys).ShouldBeTrue();
                order.Add();
                continue;
            }
            int previous = order.GarbageForTest;
            order.EncodeCandidate(keys, out bool winner).ShouldBeTrue();
            winner.ShouldBeTrue();
            order.Replace(i);
            if (order.GarbageForTest < previous) { compactions++; }
            order.SegmentUsersForTest(0, 1).ShouldBe(1);
            order.SegmentUsersForTest(0, 2).ShouldBe(limit);
        }
        order.Sort();

        // Assert
        compactions.ShouldBeGreaterThan(2);
        for (int i = 0; i < limit; i++)
        {
            int ordinal = count - i - 1;
            order.Ordinal(order.Row(i)).ShouldBe(ordinal);
            order.Values(i, null).ShouldBe(new object?[] { i + 1, texts[ordinal % texts.Length], common });
        }
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Bounded candidates compare the right piece of text before the following key")]
    [InlineData(false, 21)]
    [InlineData(true, 21)]
    [InlineData(false, 257)]
    [InlineData(true, 257)]
    [InlineData(false, 258)]
    [InlineData(true, 258)]
    public void EncodeCandidate_FirstDifference_ShouldAgreeWithFullSort(bool descending, int length)
    {
        // Arrange
        string text = new(Enumerable.Range(0, length).Select(i => (char)('c' + i % 19)).ToArray());
        // One supplementary letter straddles the 64th character. Another straddles the
        // first 64-character piece after the prefix. Escapes and foldings change byte offsets.
        if (length == 258) { text = text[..63] + "𐐀\0ßÉ" + text[68..79] + "𐐨" + text[81..]; }
        foreach (var collation in new[] { Collation.Binary, Collation.CaseInsensitive, Collation.CaseAccentInsensitive })
        {
            var columns = new[] { Key(DatabaseType.String, descending, collation: collation), Key(DatabaseType.Int32) };
            foreach (int index in new[] { 0, 15, 16, 82, text.Length - 1, text.Length })
            {
                if (index > text.Length) { continue; }
                string left = index == text.Length ? text : text.Remove(index, 1).Insert(index, "a");
                string right = index == text.Length ? text : text.Remove(index, 1).Insert(index, "z");
                object?[][] rows =
                [
                    [text, 5], [text, 5], [text, 5], [text, 5],
                    [text, 5], [left, 2], [right, 8], [left, 3], [right, 9], [text, 1],
                ];
                var expected = StableOrder(columns, rows);
                const int limit = 4;
                var order = new SqlByteOrder(columns, _ => { }, _ => { }, default);

                // Act
                for (int i = 0; i < rows.Length; i++)
                {
                    if (i < limit)
                    {
                        order.Encode(rows[i]).ShouldBeTrue();
                        order.Add();
                    }
                    else
                    {
                        order.EncodeCandidate(rows[i], out bool winner).ShouldBeTrue();
                        if (winner) { order.Replace(i); }
                    }
                }
                order.Sort();

                // Assert
                Enumerable.Range(0, limit).Select(i => order.Ordinal(order.Row(i)))
                    .ShouldBe(expected.Take(limit).Select(i => (long)i), $"first difference at {index}");
            }
        }
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - A refused lookup table expansion preserves earlier links and accepts ordinary tails")]
    public void Add_RefusedTableGrowth_ShouldKeepTheExistingSegments()
    {
        // Arrange
        var columns = new[] { Key(DatabaseType.String) };
        string start = new('v', 150);
        var rows = Enumerable.Range(100, 100).Reverse().Select(i => new object?[] { start + i }).ToArray();
        var keys = FileKeys(columns, rows);
        bool constrained = false;
        int refusals = 0;
        var order = new SqlByteOrder(columns, bytes =>
        {
            if (constrained)
            {
                refusals++;
                throw SqlExecutionException.StatementMemoryBudget(bytes);
            }
        }, _ => { }, default);

        // Act
        for (int i = 0; i < rows.Length; i++)
        {
            // All words have the same width, so scratch fits after the first word.
            constrained = i > 0;
            order.Encode(rows[i]).ShouldBeTrue();
            constrained = false;
            order.Add();
        }
        order.Encode(rows[0]).ShouldBeTrue();
        order.Add();

        // Assert. The growth asks once more after it gave up the kept objects. A table that
        // could not grow does not ask again for each new text.
        refusals.ShouldBe(2);
        order.SegmentUsersForTest(0, 0).ShouldBe(2);
        order.SegmentUsersForTest(rows.Length - 1, 0).ShouldBe(0);
        order.Sort();
        for (int i = 0; i < rows.Length; i++)
        {
            order.Row(i).ShouldBe(rows.Length - i - 1);
            order.Key(i).ToArray().ShouldBe(keys[order.Row(i)]);
        }
        order.Row(rows.Length).ShouldBe(rows.Length);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - A refused doubled buffer can grow by the required size plus one eighth")]
    public void Add_RefusedDoubling_ShouldKeepBothRows()
    {
        // Arrange
        bool constrained = false;
        int refusals = 0;
        var order = new SqlByteOrder([Key(DatabaseType.String)], bytes =>
        {
            if (constrained && bytes > 224)
            {
                refusals++;
                throw SqlExecutionException.StatementMemoryBudget(224);
            }
        }, _ => { }, default);
        order.Encode([new string('y', 90)]).ShouldBeTrue();
        order.Add();
        order.Encode([new string('x', 90)]).ShouldBeTrue();

        // Act
        constrained = true;
        order.Add();
        order.Sort();

        // Assert
        refusals.ShouldBeGreaterThan(0);
        order.Row(0).ShouldBe(1);
        order.Row(1).ShouldBe(0);
        order.KeyLength(0).ShouldBe(92);
        order.KeyLength(1).ShouldBe(92);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Borrowing projected values returns both shared bytes and their lookup table")]
    public void BorrowOutput_SharedColumns_ShouldReleaseTableStorage()
    {
        // Arrange
        var rows = new List<object?[]>();
        string shared = new('w', 1000);
        long live = 0;
        var order = new SqlByteOrder([Key(DatabaseType.String)], bytes => live += bytes, bytes => live -= bytes, default);
        for (int i = 0; i < 140; i++)
        {
            object?[] row = [i % 2 == 0 ? shared : shared + i];
            order.Encode(row).ShouldBeTrue();
            order.Add();
            rows.Add(row);
        }
        order.SegmentUsersForTest(0, 0).ShouldBe(70);

        // Act
        order.BorrowOutput(rows);
        order.ReleaseRecords();

        // Assert
        live.ShouldBe(24 + 8); // One reusable key slot remains.
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - A lone surrogate after a long shared prefix still rejects the key")]
    [InlineData(false)]
    [InlineData(true)]
    public void Encode_InvalidLongText_ShouldDeclineWithoutDamagingTheEarlierSegment(bool descending)
    {
        // Arrange
        string shared = new('x', 255);
        foreach (var collation in new[] { Collation.Binary, Collation.CaseInsensitive, Collation.CaseAccentInsensitive })
        {
            var order = new SqlByteOrder([Key(DatabaseType.String, descending, collation: collation)],
                _ => { }, _ => { }, default);
            order.Encode([shared]).ShouldBeTrue();
            order.Add();
            order.Encode([shared]).ShouldBeTrue();
            order.Add();

            // Act
            bool accepted = order.Encode([shared + "\ud800"]);

            // Assert
            accepted.ShouldBeFalse();
            order.Values(0, null)[0].ShouldBe(shared);
            order.SegmentUsersForTest(0, 0).ShouldBe(2);
        }
    }
}
