using System;
using System.Collections.Generic;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Sql.Internal;

namespace Assimalign.Cohesion.Database.Sql.Tests;

/// <summary>
/// The rows an executor keeps in memory by the hash of their key.
/// </summary>
public sealed class SqlKeyedRowsTests
{
    private const long budget = 1024 * 1024;

    [Theory(DisplayName = "Cohesion Test [Database] - SQL keyed rows: Should return the rows of a hash in the order they were added")]
    [InlineData(1, 1)]
    [InlineData(16, 1)]
    [InlineData(17, 3)]
    [InlineData(1000, 7)]
    [InlineData(1000, 1000)]
    public void First_WithRowsOfSeveralHashes_ShouldFollowTheOrderAdded(int count, int hashes)
    {
        // Arrange
        var metrics = new SqlStatementMetrics();
        using var rows = new SqlKeyedRows(metrics, budget, budget);
        var expected = new Dictionary<int, List<int>>();
        for (int i = 0; i < count; i++)
        {
            int hash = unchecked((i % hashes) * -7919);
            rows.TryAdd([i], hash).ShouldBeTrue();
            if (!expected.TryGetValue(hash, out var list)) { expected.Add(hash, list = []); }
            list.Add(i);
        }

        // Act / Assert
        rows.Count.ShouldBe(count);
        foreach (var pair in expected) { Entries(rows, pair.Key).ShouldBe(pair.Value); }
        rows.First(1).ShouldBe(-1);
    }

    [Fact(DisplayName = "Cohesion Test [Database] - SQL keyed rows: Should keep apart two hashes of one bucket")]
    public void First_WithTwoHashesInOneBucket_ShouldReturnOnlyItsOwn()
    {
        // Arrange
        using var rows = new SqlKeyedRows(new SqlStatementMetrics(), budget, budget);
        rows.TryAdd(["a"], 3).ShouldBeTrue();
        rows.TryAdd(["b"], 19).ShouldBeTrue();
        rows.TryAdd(["c"], 3).ShouldBeTrue();
        rows.TryAdd(["d"], 19).ShouldBeTrue();

        // Act / Assert: the store has 16 buckets, so 3, 19 and 35 share one.
        Entries(rows, 3).ShouldBe([0, 2]);
        Entries(rows, 19).ShouldBe([1, 3]);
        rows.First(35).ShouldBe(-1);
    }

    [Fact(DisplayName = "Cohesion Test [Database] - SQL keyed rows: Should number a row without a key and never find it")]
    public void TryAddUnkeyed_BetweenKeyedRows_ShouldTakeAnEntryNoLookupReturns()
    {
        // Arrange
        using var rows = new SqlKeyedRows(new SqlStatementMetrics(), budget, budget);

        // Act
        for (int i = 0; i < 100; i++)
        {
            (i % 3 == 0 ? rows.TryAddUnkeyed([i]) : rows.TryAdd([i], 0)).ShouldBeTrue();
        }

        // Assert
        var expected = new List<int>();
        for (int i = 0; i < 100; i++)
        {
            rows.RowAt(i).ShouldBe([i]);
            if (i % 3 != 0) { expected.Add(i); }
        }
        Entries(rows, 0).ShouldBe(expected);
    }

    [Fact(DisplayName = "Cohesion Test [Database] - SQL keyed rows: Should find nothing in an empty store")]
    public void First_WithoutRows_ShouldFindNothing()
    {
        // Arrange
        var metrics = new SqlStatementMetrics();
        using var rows = new SqlKeyedRows(metrics, budget, budget);

        // Act / Assert
        rows.First(0).ShouldBe(-1);
        rows.TryAddUnkeyed([null]).ShouldBeTrue();
        rows.First(0).ShouldBe(-1);
    }

    [Fact(DisplayName = "Cohesion Test [Database] - SQL keyed rows: Should go on with a lookup after rows were added")]
    public void Next_AfterRowsWereAdded_ShouldReturnTheNewRowsOfItsHash()
    {
        // Arrange
        using var rows = new SqlKeyedRows(new SqlStatementMetrics(), budget, budget);
        rows.TryAdd(["first"], 5).ShouldBeTrue();
        int open = rows.First(5);
        rows.Next(open).ShouldBe(-1);

        // Act: enough rows of other hashes to move the entries more than once.
        for (int i = 0; i < 200; i++) { rows.TryAdd([i], 5 + 1 + i).ShouldBeTrue(); }
        rows.TryAdd(["second"], 5).ShouldBeTrue();
        int inner = rows.First(5);

        // Assert
        inner.ShouldBe(open);
        rows.RowAt(rows.Next(open)).ShouldBe(["second"]);
        rows.Next(rows.Next(open)).ShouldBe(-1);
    }

    [Theory(DisplayName = "Cohesion Test [Database] - SQL keyed rows: Should refuse a row past the limit or the budget and keep the others")]
    [InlineData(4096, 1024 * 1024)]
    [InlineData(1024 * 1024, 4096)]
    public void TryAdd_PastTheLimit_ShouldRefuseTheRowAndKeepTheOthers(long limit, long statementBudget)
    {
        // Arrange
        var metrics = new SqlStatementMetrics();
        using var rows = new SqlKeyedRows(metrics, statementBudget, limit);
        int count = 0;
        while (rows.TryAdd([count, new string('x', 20)], count % 2)) { count++; }

        // Act
        long before = rows.Bytes;
        bool keyed = rows.TryAdd([count, new string('x', 20)], 0);
        bool unkeyed = rows.TryAddUnkeyed([count, new string('x', 20)]);

        // Assert
        keyed.ShouldBeFalse();
        unkeyed.ShouldBeFalse();
        count.ShouldBeGreaterThan(8);
        rows.Count.ShouldBe(count);
        rows.Bytes.ShouldBe(before);
        rows.Bytes.ShouldBeLessThanOrEqualTo(Math.Min(limit, statementBudget));
        metrics.HashMemoryBytes.ShouldBe(before);
        Entries(rows, 0).Count.ShouldBe((count + 1) / 2);
    }

    [Theory(DisplayName = "Cohesion Test [Database] - SQL keyed rows: Should give every byte back to the ledger that owns the store")]
    [InlineData(false)]
    [InlineData(true)]
    public void Dispose_AfterRowsWereAdded_ShouldGiveBackEveryByte(bool stage)
    {
        // Arrange
        var metrics = new SqlStatementMetrics();
        using var memory = stage ? new SqlWindowMemory(metrics, budget) : null;
        long before = metrics.HashMemoryBytes;
        var rows = new SqlKeyedRows(metrics, budget, budget, memory);
        for (int i = 0; i < 100; i++) { rows.TryAdd([i, "text"], i).ShouldBeTrue(); }
        long charged = metrics.HashMemoryBytes - before;
        long plain = metrics.PlainSelectMemoryBytes;

        // Act
        rows.Dispose();
        rows.Dispose();

        // Assert
        charged.ShouldBeGreaterThan(100 * (24 + 16 + 32 + 32));
        plain.ShouldBe(stage ? 0 : charged);
        metrics.HashMemoryBytes.ShouldBe(before);
        metrics.PlainSelectMemoryBytes.ShouldBe(0);
        rows.Bytes.ShouldBe(0);
        rows.Count.ShouldBe(0);
        rows.First(1).ShouldBe(-1);
    }

    [Fact(DisplayName = "Cohesion Test [Database] - SQL keyed rows: Should allocate nothing for a lookup")]
    public void First_WalkedToTheEnd_ShouldAllocateNothing()
    {
        // Arrange
        using var rows = new SqlKeyedRows(new SqlStatementMetrics(), budget, budget);
        for (int i = 0; i < 1000; i++) { rows.TryAdd([i], i % 10).ShouldBeTrue(); }
        Walk(rows).ShouldBe(1000);

        // Act
        long before = GC.GetAllocatedBytesForCurrentThread();
        int found = Walk(rows);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        // Assert
        found.ShouldBe(1000);
        allocated.ShouldBe(0);
    }

    private static int Walk(SqlKeyedRows rows)
    {
        int found = 0;
        for (int hash = 0; hash < 10; hash++)
        {
            for (int entry = rows.First(hash); entry >= 0; entry = rows.Next(entry)) { found++; }
        }
        return found;
    }

    private static List<int> Entries(SqlKeyedRows rows, int hash)
    {
        var found = new List<int>();
        for (int entry = rows.First(hash); entry >= 0; entry = rows.Next(entry)) { found.Add(entry); }
        return found;
    }
}
