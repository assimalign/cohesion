using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Sql.Tests.TestObjects;

namespace Assimalign.Cohesion.Database.Sql.Tests;

/// <summary>
/// Compares pagination over a recursive work table with the same queries over a stored table.
/// </summary>
public sealed class SqlRecursiveBlockingLimitTests
{
    private const string grouped = "SELECT n % 10, COUNT(*) FROM r GROUP BY n % 10";
    private const string ordered = grouped + " ORDER BY 1";
    private const string intersect = "SELECT n, n FROM r INTERSECT SELECT n, n FROM r WHERE n > 5 ORDER BY 1 LIMIT 3";
    private const string except = "SELECT n, n FROM r EXCEPT SELECT n, n FROM r WHERE n > 50 ORDER BY 1 LIMIT 3";
    private const string window = "SELECT n, ROW_NUMBER() OVER (ORDER BY n DESC) FROM r ORDER BY n LIMIT 3";

    public static TheoryData<string, int> Pages => new()
    {
        { ordered + " LIMIT 3", 3 },
        { ordered + " LIMIT 1", 1 },
        { ordered + " LIMIT 10", 10 },
        { ordered + " LIMIT 20", 10 },
        { ordered + " FETCH FIRST 3 ROWS ONLY", 3 },
        { grouped + " HAVING COUNT(*) > 1 ORDER BY 1 LIMIT 3", 3 },
        { grouped + " LIMIT 3", 3 },
        { "SELECT COUNT(*), SUM(n) FROM r LIMIT 1", 1 },
        { window, 3 },
        { intersect, 3 },
        { except, 3 },
        { "SELECT k, c FROM (SELECT n % 10 AS k, COUNT(*) AS c FROM r GROUP BY n % 10 ORDER BY 1 LIMIT 3) d ORDER BY 1", 3 },
        { ordered + " OFFSET 2", 8 },
        { ordered + " LIMIT 3 OFFSET 2", 3 },
        { ordered + " LIMIT @take OFFSET @skip", 4 },
        { ordered + " LIMIT 0", 0 },
        { ordered + " OFFSET 11", 0 },
    };

    [Theory(DisplayName = "Cohesion Test [Sql] - A blocking recursive page returns the same rows as its table")]
    [MemberData(nameof(Pages))]
    public async Task ExecuteAsync_BlockingRecursivePage_ShouldMatchTable(string sql, int count)
    {
        // Arrange
        await using var fixture = await SqlRecursiveLimitFixture.CreateAsync(100, 1L << 30);

        // Act / Assert
        await CheckPageAsync(fixture, sql, count);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Existing recursive page shapes retain their rows")]
    [InlineData("SELECT n FROM r ORDER BY n LIMIT 3", 3)]
    [InlineData("SELECT DISTINCT n % 10 FROM r ORDER BY 1 LIMIT 3", 3)]
    [InlineData("SELECT n FROM r UNION SELECT n FROM r ORDER BY 1 LIMIT 3", 3)]
    [InlineData("SELECT k, c FROM (SELECT n % 10 AS k, COUNT(*) AS c FROM r GROUP BY n % 10) d ORDER BY 1 LIMIT 3", 3)]
    public async Task ExecuteAsync_ExistingRecursivePage_ShouldMatchTable(string sql, int count)
    {
        // Arrange
        await using var fixture = await SqlRecursiveLimitFixture.CreateAsync(100, 1L << 30);

        // Act / Assert
        await CheckPageAsync(fixture, sql, count);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - A negative count identifies the recursive page expression")]
    [InlineData("LIMIT")]
    [InlineData("OFFSET")]
    public async Task ExecuteAsync_NegativeRecursivePage_ShouldLocateCount(string clause)
    {
        // Arrange
        await using var fixture = await SqlRecursiveLimitFixture.CreateAsync(100, 1L << 30);
        string sql = ordered + $" {clause} @n";
        var parameters = new Dictionary<string, object?> { ["n"] = -1L };

        // Act
        var expected = await Should.ThrowAsync<DatabaseException>(() => fixture.ReadAsync(sql, parameters));
        var actual = await Should.ThrowAsync<DatabaseException>(() => fixture.ReadAsync(fixture.Recursive + sql, parameters));

        // Assert
        var diagnostic = actual.Diagnostics.ShouldHaveSingleItem();
        diagnostic.Code.ShouldBe("CS02018");
        diagnostic.Code.ShouldBe(expected.Diagnostics.ShouldHaveSingleItem().Code);
        diagnostic.Start.ShouldBe(fixture.Recursive.Length + sql.Length - "@n".Length);
        diagnostic.End.ShouldBe(fixture.Recursive.Length + sql.Length);
        actual.Message.ShouldBe(expected.Message);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Blocking pages over a spilled recursive worktable retain their table results")]
    [InlineData(16777216L)]
    [InlineData(262144L)]
    public async Task ExecuteAsync_SpilledRecursivePages_ShouldMatchTable(long grant)
    {
        // Arrange
        await using var fixture = await SqlRecursiveLimitFixture.CreateAsync(100000, grant);

        // Act
        var analysis = await fixture.ReadAsync("EXPLAIN ANALYZE " + fixture.Recursive + ordered + " LIMIT 3");

        // Assert
        var detail = analysis.Single(row => Equals(row[2], "RecursiveUnion"))[5].ShouldBeOfType<string>();
        detail.ShouldMatch(@"spilled_bytes=[1-9]\d*");
        foreach (var page in Pages.Where(page => (string)page[0] != window))
        {
            // Each operand scans the full spilled worktable. Filtering before the set
            // operation also lets its two in-memory operands fit at both grants.
            string sql = (string)page[0] switch
            {
                intersect => "SELECT n, n FROM r WHERE n <= 100 INTERSECT SELECT n, n FROM r WHERE n BETWEEN 6 AND 100 ORDER BY 1 LIMIT 3",
                except => "SELECT n, n FROM r WHERE n <= 100 EXCEPT SELECT n, n FROM r WHERE n BETWEEN 51 AND 100 ORDER BY 1 LIMIT 3",
                var original => original,
            };
            await CheckPageAsync(fixture, sql, (int)page[1]);
        }
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - A limited window returns its table rows when both inputs spill")]
    [InlineData(16777216L)]
    [InlineData(262144L)]
    public async Task ExecuteAsync_SpilledRecursiveWindow_ShouldMatchTable(long grant)
    {
        // Arrange. UNION keeps the seen set for this narrow chain. Its worktable and
        // the window can each reserve their spill workspace even at 256 KiB.
        await using var fixture = await SqlRecursiveLimitFixture.CreateAsync(100000, grant);
        fixture.Session.Database.Catalog.ForceRowWindowsForTest = true;
        const string recursive = "WITH RECURSIVE r(n) AS (SELECT CAST(1 AS BIGINT) UNION " +
            "SELECT n + 1 FROM r WHERE n < 100000) ";
        var expected = await fixture.ReadAsync(window);

        // Act
        var actual = await fixture.ReadAsync(recursive + window);
        var analysis = await fixture.ReadAsync("EXPLAIN ANALYZE " + recursive + window);

        // Assert
        expected.Length.ShouldBe(3);
        actual.ShouldBe(expected);
        foreach (string owner in new[] { "RecursiveUnion", "WindowAgg" })
        {
            analysis.Single(row => Equals(row[2], owner))[5].ShouldBeOfType<string>().ShouldMatch(@"spilled_bytes=[1-9]\d*");
        }
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Paging preserves the full-width recursive set operand refusal")]
    [InlineData(intersect, 16777216L)]
    [InlineData(intersect, 262144L)]
    [InlineData(except, 16777216L)]
    [InlineData(except, 262144L)]
    public async Task ExecuteAsync_FullWidthRecursiveSetPage_ShouldPreserveOperandRefusal(string sql, long grant)
    {
        // Arrange
        await using var fixture = await SqlRecursiveLimitFixture.CreateAsync(100000, grant);
        var expected = await fixture.ReadAsync(sql);

        // Act
        var refusal = await Should.ThrowAsync<DatabaseException>(() => fixture.ReadAsync(fixture.Recursive + sql));

        // Assert
        expected.Length.ShouldBe(3);
        refusal.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS05067");
    }

    private static async Task CheckPageAsync(SqlRecursiveLimitFixture fixture, string sql, int count)
    {
        var parameters = new Dictionary<string, object?> { ["take"] = 4L, ["skip"] = 3L };
        var expected = await fixture.ReadAsync(sql, parameters);
        var actual = await fixture.ReadAsync(fixture.Recursive + sql, parameters);

        expected.Length.ShouldBe(count, sql);
        actual.Length.ShouldBe(count, sql);
        for (int index = 0; index < count; index++)
        {
            actual[index].ShouldBe(expected[index], sql);
        }
    }
}
