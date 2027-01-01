using System;
using System.Collections.Generic;
using System.Linq;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Sql.Tests.TestObjects;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Tests;

public sealed class SqlByteSortBlockTests
{
    [Theory(DisplayName = "Cohesion Test [Sql] - Stable permutation spans every record boundary and a refused contiguous copy")]
    [InlineData(false)]
    [InlineData(true)]
    public void Sort_BlockBoundaries_ShouldKeepTheInputOrdinal(bool refuseCopy)
    {
        // Arrange
        foreach (int boundary in new[] { 3, 8, 16, 32, 64, 128, 256, 512, 1024, 2048, 4096, 6144, 8192 })
        {
            foreach (int count in new[] { boundary - 1, boundary, boundary + 1 })
            {
                long live = 0, peak = 0;
                bool sorting = false;
                var order = new SqlByteOrder([SqlByteSortCase.Key(DatabaseType.Int32)], bytes =>
                {
                    if (refuseCopy && sorting) { throw SqlExecutionException.StatementMemoryBudget(1); }
                    live += bytes;
                    peak = Math.Max(live, peak);
                }, bytes => live -= bytes, default);
                var rows = new List<object?[]>(count);
                for (int i = 0; i < count; i++)
                {
                    rows.Add([i]);
                    order.Encode([i * 7 % 11]).ShouldBeTrue();
                    order.Add();
                }

                // Act
                sorting = true;
                order.Sort();
                Enumerable.Range(0, count).Select(order.Row).ShouldBe(Enumerable.Range(0, count).OrderBy(i => i * 7 % 11));
                order.Permute(rows);
                order.ReleaseRecords();

                // Assert
                rows.Select(row => (int)row[0]!).ShouldBe(Enumerable.Range(0, count).OrderBy(i => i * 7 % 11));
                peak.ShouldBeGreaterThanOrEqualTo(24L * count + 24 + 56 + 32);
                if (!refuseCopy && count > 3) { peak.ShouldBeGreaterThanOrEqualTo(48L * count + 2 * 24 + 56 + 32); }
                live.ShouldBe(56 + 32);
            }
        }
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Heap replacements preserve encounter order through repeated suffix compactions")]
    [InlineData(false)]
    [InlineData(true)]
    public void Replace_ReusedSlots_ShouldKeepTheEarliestTies(bool scattered)
    {
        // Arrange. Each key comes nine times: in rows that follow each other, or spread over all rows.
        long live = 0, peak = 0;
        var order = new SqlByteOrder([SqlByteSortCase.Key(DatabaseType.String)], bytes =>
        {
            live += bytes;
            peak = Math.Max(peak, live);
        }, bytes => live -= bytes, default);
        const int limit = 23, count = 3000;
        string prefix = new('z', 61);
        var keys = Enumerable.Range(0, count)
            .Select(i => prefix + ((scattered ? i * 7919 % count : count - i) / 9).ToString("D4")).ToArray();

        // Act
        for (int i = 0; i < keys.Length; i++)
        {
            if (i < limit)
            {
                order.Encode([keys[i]]).ShouldBeTrue();
                order.Add();
                continue;
            }
            order.EncodeCandidate([keys[i]], out bool winner).ShouldBeTrue();
            if (winner) { order.Replace((long)int.MaxValue + i); }
        }
        order.Sort();

        // Assert
        var expected = Enumerable.Range(0, keys.Length).OrderBy(i => keys[i], StringComparer.Ordinal).Take(limit);
        Enumerable.Range(0, limit).Select(i => order.Ordinal(order.Row(i)))
            .ShouldBe(expected.Select(i => i < limit ? i : (long)int.MaxValue + i));
        peak.ShouldBeLessThan(16384);
        order.ReleaseRecords();
        live.ShouldBe(24 + 128 + 32);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - A common prefix and a projected suffix give the same stable permutation")]
    [InlineData(false)]
    [InlineData(true)]
    public void Sort_ProjectingLongKeys_ShouldKeepStableTies(bool borrow)
    {
        // Arrange
        long live = 0;
        var order = new SqlByteOrder([SqlByteSortCase.Key(DatabaseType.String, descending: true)],
            bytes => live += bytes, bytes => live -= bytes, default);
        var rows = new List<object?[]>();
        var prefix = new string('A', 51);
        var texts = Enumerable.Range(0, 6000).Select(i => prefix + (i % 23).ToString("D2")).ToArray();
        if (borrow)
        {
            texts[4000] = "Ω";
            texts[4123] = "B";
            texts[5231] = "B" + prefix;
        }

        // Act
        for (int i = 0; i < texts.Length; i++)
        {
            if (borrow && i == 3075) { order.BorrowOutput(rows); }
            order.Keys[0] = texts[i];
            order.Encode(order.Keys).ShouldBeTrue();
            order.Add();
            rows.Add([texts[i], i]);
        }
        order.SortAndPermute(rows);
        order.ReleaseRecords();

        // Assert
        rows.Select(row => (int)row[1]!).ShouldBe(
            Enumerable.Range(0, texts.Length).OrderByDescending(i => texts[i], StringComparer.Ordinal));
        live.ShouldBe(borrow ? 32 : 32 + 24 + 128);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - What follows a common prefix counts whole, whether one record holds it or not")]
    [InlineData(12)]
    [InlineData(15)]
    public void Sort_SuffixAroundTheRecordSize_ShouldCompareAllOfIt(int shared)
    {
        // Arrange
        var order = new SqlByteOrder([SqlByteSortCase.Key(DatabaseType.String)], _ => { }, _ => { }, default);
        var rows = new List<object?[]>();
        var prefix = new string('A', 51);
        var texts = Enumerable.Range(0, 500)
            .Select(i => prefix + new string('B', shared) + (i * 7 % 100).ToString("D2")).Append(prefix + "C").ToArray();

        // Act
        for (int i = 0; i < texts.Length; i++)
        {
            order.Keys[0] = texts[i];
            order.Encode(order.Keys).ShouldBeTrue();
            order.Add();
            rows.Add([texts[i], i]);
        }
        order.SortAndPermute(rows);

        // Assert
        rows.Select(row => (int)row[1]!).ShouldBe(
            Enumerable.Range(0, texts.Length).OrderBy(i => texts[i], StringComparer.Ordinal));
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - A projected text without case sorts as its encoded key does")]
    [InlineData(false)]
    [InlineData(true)]
    public void Sort_ProjectingTextWithoutCase_ShouldKeepStableTies(bool descending)
    {
        // Arrange
        var key = SqlByteSortCase.Key(DatabaseType.String, descending, collation: Collation.CaseInsensitive);
        var order = new SqlByteOrder([key], _ => { }, _ => { }, default);
        var rows = new List<object?[]>();
        var texts = Enumerable.Range(0, 1000).Select(i =>
        {
            string text = new string('k', 12) + (i % 7).ToString("D2") + "tail" + i % 3;
            return i % 2 == 0 ? text : text.ToUpperInvariant();
        }).ToArray();

        // Act
        for (int i = 0; i < texts.Length; i++)
        {
            if (i == 400) { order.BorrowOutput(rows); }
            order.Keys[0] = texts[i];
            order.Encode(order.Keys).ShouldBeTrue();
            order.Add();
            rows.Add([texts[i], i]);
        }
        order.SortAndPermute(rows);

        // Assert
        var input = Enumerable.Range(0, texts.Length);
        rows.Select(row => (int)row[1]!).ShouldBe(descending
            ? input.OrderByDescending(i => texts[i], StringComparer.OrdinalIgnoreCase)
            : input.OrderBy(i => texts[i], StringComparer.OrdinalIgnoreCase));
    }
}
