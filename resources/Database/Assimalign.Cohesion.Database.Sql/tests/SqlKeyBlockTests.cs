using System;
using System.Collections.Generic;
using System.Linq;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Types;

using static Assimalign.Cohesion.Database.Sql.Tests.TestObjects.SqlByteSortCase;
using static Assimalign.Cohesion.Database.Sql.Tests.TestObjects.SqlSharedKeyCases;

namespace Assimalign.Cohesion.Database.Sql.Tests;

public sealed class SqlKeyBlockTests
{
    private const int blockBytes = 131072;

    [Theory(DisplayName = "Cohesion Test [Sql] - Long keys in several blocks keep their order, bytes and values")]
    [InlineData(false)]
    [InlineData(true)]
    public void Sort_SeveralBlocks_ShouldKeepOrderBytesAndValues(bool descending)
    {
        // Arrange
        var columns = new[]
        {
            Key(DatabaseType.String, descending, collation: Collation.CaseInsensitive),
            Key(DatabaseType.String, !descending),
            Key(DatabaseType.Int32),
        };
        var random = new Random(2464);
        var rows = new object?[400][];
        for (int i = 0; i < rows.Length; i++)
        {
            // One text in eighty is longer than a block. One in nine comes again as another object.
            int length = i % 80 == 41 ? blockBytes + random.Next(3 * blockBytes) : random.Next(3, 2600);
            string text = i % 9 == 8 ? new string((string)rows[i - 5][0]!) : new string("aÉя語"[i % 4], length) + i;
            rows[i] = [text, new string('k', random.Next(2, 220)), i % 7];
        }
        var keys = FileKeys(columns, rows);
        var expected = StableOrder(columns, rows);
        long live = 0;
        var order = new SqlByteOrder(columns, bytes => live += bytes, bytes => live -= bytes, default);

        // Act
        foreach (var row in rows)
        {
            order.Encode(row, budget: 1L << 26).ShouldBeTrue();
            order.Add();
        }
        order.Sort();

        // Assert
        keys.Sum(key => (long)key.Length).ShouldBeGreaterThan(8 * blockBytes);
        for (int i = 0; i < rows.Length; i++)
        {
            order.Row(i).ShouldBe(expected[i]);
            order.KeyLength(i).ShouldBe(keys[expected[i]].Length);
            order.Key(i).Span.SequenceEqual(keys[expected[i]]).ShouldBeTrue($"row {i}");
            Compare(columns, rows[expected[i]], order.Values(i, null), columns.Length).ShouldBe(0, $"row {i}");
        }
        ShouldKeepOnlyKeySlots(order, () => live, columns.Length);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Long keys fill almost the whole memory that they may use")]
    [InlineData(300, 900)]
    [InlineData(3000, 9)]
    [InlineData(70000, 1)]
    public void Add_FullGrant_ShouldRefuseOnlyNearItsEnd(int length, int texts)
    {
        // Arrange
        const long grant = 1_700_000;
        long live = 0;
        bool limited = true;
        var order = new SqlByteOrder([Key(DatabaseType.String), Key(DatabaseType.String)], bytes =>
        {
            if (limited && live + bytes > grant) { throw SqlExecutionException.StatementMemoryBudget(grant); }
            live += bytes;
        }, bytes => live -= bytes, default);
        string start = new('x', length), other = new('y', 100);

        // Act
        long stored = 0;
        int count = 0;
        try
        {
            for (; ; count++)
            {
                order.Encode([start + (99999 - count), other]).ShouldBeTrue();
                order.Add();
                stored += length + 100;
            }
        }
        catch (SqlExecutionException) { }

        // Assert
        count.ShouldBeGreaterThan(texts);
        order.Count.ShouldBe(count);
        // The last key needs its length once more while it is encoded.
        (grant - live).ShouldBeLessThan(grant / 10 + 2 * length);
        stored.ShouldBeGreaterThan(grant * 3 / 4 - 2 * length);
        limited = false;
        order.Sort();
        Enumerable.Range(0, count).Select(order.Row).ShouldBe(Enumerable.Range(0, count).Reverse());
        order.Values(0, null).ShouldBe(new object?[] { start + (100000 - count), other });
        ShouldKeepOnlyKeySlots(order, () => live, 2);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Short keys between very long ones fill the same block")]
    public void Add_ShortKeysBetweenLongOnes_ShouldShareABlock()
    {
        // Arrange. A key that is longer than a block gets an array of its own.
        long live = 0, stored = 0;
        var order = new SqlByteOrder([Key(DatabaseType.String)], bytes => live += bytes, bytes => live -= bytes, default);

        // Act
        for (int i = 0; i < 40; i++)
        {
            string text = new string('k', i % 2 == 0 ? 300 : 140_000) + (10 + i);
            order.Encode([text]).ShouldBeTrue();
            order.Add();
            stored += text.Length;
        }

        // Assert. Beside the keys there are one block and the room to encode the longest of them.
        live.ShouldBeLessThan(stored + 5 * blockBytes);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - A refused long key leaves the earlier keys and can come again")]
    [InlineData(20)]
    [InlineData(200)]
    public void Add_RefusedBlock_ShouldKeepEarlierKeys(int count)
    {
        // Arrange
        var columns = new[] { Key(DatabaseType.String, descending: true), Key(DatabaseType.Int32) };
        var rows = Enumerable.Range(0, count + 1)
            .Select(i => new object?[] { new string((char)('a' + i % 5), i == count ? 3 * blockBytes : 2000) + i, i }).ToArray();
        var keys = FileKeys(columns, rows);
        var expected = StableOrder(columns, rows);
        long live = 0;
        bool refuse = false;
        var order = new SqlByteOrder(columns, bytes =>
        {
            if (refuse && bytes > 3 * blockBytes) { throw SqlExecutionException.StatementMemoryBudget(bytes); }
            live += bytes;
        }, bytes => live -= bytes, default);
        foreach (var row in rows)
        {
            order.Encode(row).ShouldBeTrue();
            if (order.Count == count) { break; }
            order.Add();
        }
        long before = live;

        // Act
        refuse = true;
        Should.Throw<SqlExecutionException>(order.Add);
        refuse = false;

        // Assert
        order.Count.ShouldBe(count);
        // The table that numbers the blocks may stay.
        (live - before).ShouldBeInRange(0, 24 + 16 * 8);
        order.Add();
        order.Sort();
        Enumerable.Range(0, rows.Length).Select(order.Row).ShouldBe(expected);
        for (int i = 0; i < rows.Length; i++) { order.Key(i).Span.SequenceEqual(keys[expected[i]]).ShouldBeTrue($"row {i}"); }
        ShouldKeepOnlyKeySlots(order, () => live, columns.Length);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - A bounded sort gives the blocks of its replaced keys back")]
    [InlineData(9000)]
    [InlineData(200000)]
    public void Replace_SeveralBlocks_ShouldKeepOnlyLiveKeys(int length)
    {
        // Arrange
        const int limit = 40;
        int count = length > blockBytes ? 200 : 1200;
        var columns = new[] { Key(DatabaseType.Int32), Key(DatabaseType.String) };
        long live = 0, most = 0;
        var order = new SqlByteOrder(columns, bytes => most = Math.Max(most, live += bytes), bytes => live -= bytes, default);
        string start = new('w', length);

        // Act
        for (int i = 0; i < count; i++)
        {
            object?[] keys = [count - i, start + i];
            if (i < limit)
            {
                order.Encode(keys).ShouldBeTrue();
                order.Add();
                continue;
            }
            order.EncodeCandidate(keys, out bool winner).ShouldBeTrue();
            winner.ShouldBeTrue();
            order.Replace(i);
        }
        order.Sort();

        // Assert
        // Garbage may take as much as the live keys. A compaction holds the live keys twice.
        most.ShouldBeLessThan(4L * limit * (length + 100) + 2 * blockBytes);
        for (int i = 0; i < limit; i++)
        {
            order.Ordinal(order.Row(i)).ShouldBe(count - i - 1);
            order.Values(i, null).ShouldBe(new object?[] { i + 1, start + (count - i - 1) });
        }
        ShouldKeepOnlyKeySlots(order, () => live, columns.Length);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Window partitions end at the right row when their keys fill several blocks")]
    public void Same_SeveralBlocks_ShouldRespectPartitionBoundaries()
    {
        // Arrange
        var columns = new[]
        {
            Key(DatabaseType.String), Key(DatabaseType.String, descending: true, collation: Collation.CaseAccentInsensitive),
            Key(DatabaseType.Int32),
        };
        string start = new('Ü', 1500);
        // Each row brings its own object, as rows of a table do.
        var rows = Enumerable.Range(0, 2400).Select(i => new object?[]
        {
            start + i * 7 % 300, (i % 2 == 0 ? "É" : "e") + new string('ß', 200) + i % 3, i % 4,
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
        long stored = live;
        order.Sort();

        // Assert
        stored.ShouldBeGreaterThan(6 * blockBytes);
        stored.ShouldBeLessThan(2 * 300 * 3000);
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

    [Theory(DisplayName = "Cohesion Test [Sql] - Equal long texts of different objects are stored once and keep one object")]
    [InlineData(null)]
    [InlineData(7)]
    public void Add_EqualTextsOfOwnObjects_ShouldStoreThemOnce(int? hash)
    {
        // Arrange
        int texts = hash is null ? 300 : 30;
        const int rounds = 5, length = 400;
        long live = 0;
        var order = new SqlByteOrder([Key(DatabaseType.String), Key(DatabaseType.String, descending: true)],
            bytes => live += bytes, bytes => live -= bytes, default);
        if (hash is { } forced) { order.ForceHashForTest(forced); }
        string start = new('t', length);

        // Act
        for (int i = 0; i < texts * rounds; i++)
        {
            order.Encode([start + (1000 + i % texts), start + (1000 + i * 7 % texts)], budget: 1L << 26).ShouldBeTrue();
            order.Add();
        }

        // Assert
        long kept = SqlHashJoinTable.ValueBytes(start + 1000) + SqlSelectMemory.WideValueEntryBytes;
        order.ReusesForTest.ShouldBe(0);
        order.ReferencesForTest.ShouldBe(hash is null ? 2 * texts * kept : 0);
        live.ShouldBeLessThan(2L * texts * (length + 100) + order.ReferencesForTest + 2 * blockBytes);
        for (int i = 0; i < order.Count; i++)
        {
            order.SegmentUsersForTest(i, 0).ShouldBe(rounds);
            order.SegmentUsersForTest(i, 1).ShouldBe(rounds);
            order.Values(i, null).ShouldBe(new object?[] { start + (1000 + i % texts), start + (1000 + i * 7 % texts) });
        }
        ShouldKeepOnlyKeySlots(order, () => live, 2);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - A kept object leaves with the last key that holds its text")]
    public void Replace_KeptObjects_ShouldReleaseThemWithTheirText()
    {
        // Arrange
        const int limit = 50, texts = 1500, times = 4;
        long live = 0;
        var order = new SqlByteOrder([Key(DatabaseType.Int32), Key(DatabaseType.String)],
            bytes => live += bytes, bytes => live -= bytes, default);
        string start = new('o', 300), text = "";
        long kept = SqlHashJoinTable.ValueBytes(start + 1000) + SqlSelectMemory.WideValueEntryBytes;
        int most = 0;

        // Act
        for (int i = 0; i < texts * times; i++)
        {
            if (i % times == 0) { text = start + (1000 + i / times); }
            object?[] keys = [-i, text];
            // The allowance for kept objects holds a hundred of them.
            if (i < limit)
            {
                order.Encode(keys, budget: 16 * 100 * kept).ShouldBeTrue();
                order.Add();
            }
            else
            {
                order.EncodeCandidate(keys, out bool winner, budget: 16 * 100 * kept).ShouldBeTrue();
                winner.ShouldBeTrue();
                order.Replace(i);
            }
            (order.ReferencesForTest % kept).ShouldBe(0);
            most = Math.Max(most, (int)(order.ReferencesForTest / kept));
        }

        // Assert
        // The first row stores a text, the second keeps its object, and the others find it.
        order.ReusesForTest.ShouldBe(texts * (times - 2));
        most.ShouldBeLessThan(80);
        order.Sort();
        for (int i = 0; i < limit; i++)
        {
            int row = texts * times - 1 - i;
            order.Values(i, null).ShouldBe(new object?[] { -row, start + (1000 + row / times) });
        }
        ShouldKeepOnlyKeySlots(order, () => live, 2);
    }

    // Borrowed rows need no key bytes. One reusable slot for each key column remains.
    private static void ShouldKeepOnlyKeySlots(SqlByteOrder order, Func<long> live, int columns)
    {
        order.BorrowOutput([]);
        order.ReleaseRecords();
        live().ShouldBe(24 + 8 * columns);
    }
}
