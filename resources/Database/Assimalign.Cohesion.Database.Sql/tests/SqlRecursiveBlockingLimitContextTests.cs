using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Sql.Tests.TestObjects;

namespace Assimalign.Cohesion.Database.Sql.Tests;

/// <summary>
/// Checks when nested queries, recursive iterations and statement consumers evaluate their row counts.
/// </summary>
public sealed class SqlRecursiveBlockingLimitContextTests
{
    [Theory(DisplayName = "Cohesion Test [Sql] - Scalar subquery returns the selected recursive group")]
    [InlineData(100, 1073741824L)]
    [InlineData(100000, 16777216L)]
    [InlineData(100000, 262144L)]
    public async Task ExecuteAsync_LimitedGroupInScalarSubquery_ShouldMatchTable(int count, long grant)
    {
        // Arrange
        await using var fixture = await SqlRecursiveLimitFixture.CreateAsync(count, grant);
        const string query = "SELECT (SELECT n % 10 FROM r GROUP BY n % 10 ORDER BY 1 LIMIT 1 OFFSET 4)";

        // Act
        var expected = await fixture.ReadAsync(query);
        var actual = await fixture.ReadAsync(fixture.Recursive + query);

        // Assert
        expected.ShouldHaveSingleItem()[0].ShouldBe(4L);
        actual.ShouldBe(expected);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Correlated scalar aggregate evaluates its counts once for each outer row")]
    [InlineData(100, 1073741824L)]
    [InlineData(100000, 16777216L)]
    [InlineData(100000, 262144L)]
    public async Task ExecuteAsync_LimitedCorrelatedAggregate_ShouldEvaluateOncePerOuterRow(int count, long grant)
    {
        // Arrange
        await using var fixture = await SqlRecursiveLimitFixture.CreateAsync(count, grant);
        await fixture.Session.ExecuteAsync("CREATE TABLE probes(n BIGINT)", cancellationToken: CancellationToken.None);
        await fixture.Session.ExecuteAsync("INSERT INTO probes VALUES (1),(3),(6)", cancellationToken: CancellationToken.None);
        await fixture.Session.ExecuteAsync("CREATE SEQUENCE page_size", cancellationToken: CancellationToken.None);
        const string query = "SELECT o.n, (SELECT COUNT(*) FROM r AS i WHERE i.n <= o.n " +
            "LIMIT nextval('page_size')) FROM probes AS o ORDER BY o.n";

        // Act
        var expected = await fixture.ReadAsync(query);
        await fixture.ReadAsync("SELECT setval('page_size', 1, false)");
        var actual = await fixture.ReadAsync(fixture.Recursive + query);
        var next = await fixture.ReadAsync("SELECT nextval('page_size')");

        // Assert
        expected.Select(row => row[1]).ShouldBe(new object?[] { 1L, 3L, 6L });
        actual.ShouldBe(expected);
        next.ShouldHaveSingleItem()[0].ShouldBe(4L);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - An outer column in a recursive subquery LIMIT retains its binding error")]
    public async Task ExecuteAsync_OuterColumnInRecursiveSubqueryLimit_ShouldReportColumnOutOfScope()
    {
        // Arrange
        await using var fixture = await SqlRecursiveLimitFixture.CreateAsync(100, 1073741824L);
        string sql = fixture.Recursive + "SELECT (SELECT COUNT(*) FROM r AS i WHERE i.n <= o.n LIMIT o.n) FROM r AS o";

        // Act
        var failure = await Should.ThrowAsync<DatabaseException>(() =>
            fixture.Session.ExecuteAsync(sql, cancellationToken: CancellationToken.None).AsTask());

        // Assert
        failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS01005");
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - A limit in a recursive EXCEPT term is reevaluated each iteration")]
    [InlineData(100, 1073741824L)]
    [InlineData(100000, 16777216L)]
    [InlineData(100000, 262144L)]
    public async Task ExecuteAsync_LimitedExceptInRecursiveTerm_ShouldExtendTheLastTwoGenerations(int count, long grant)
    {
        // Arrange
        await using var fixture = await SqlRecursiveLimitFixture.CreateAsync(count, grant);
        await fixture.Session.ExecuteAsync("CREATE SEQUENCE steps", cancellationToken: CancellationToken.None);
        string sql = $"WITH RECURSIVE walk(n) AS (SELECT n FROM r UNION ALL " +
            $"(SELECT n + 1 FROM walk WHERE n BETWEEN {count} AND {count + 1} EXCEPT SELECT 0 LIMIT nextval('steps'))) " +
            $"SELECT n FROM walk WHERE n >= {count} ORDER BY n";

        // Act
        var actual = await fixture.ReadAsync(sql);
        var next = await fixture.ReadAsync("SELECT nextval('steps')");

        // Assert
        actual.Select(row => row[0]).ShouldBe(new object?[] { (long)count, count + 1L, count + 2L });
        next.ShouldHaveSingleItem()[0].ShouldBe(4L);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - INSERT SELECT writes only the requested recursive groups")]
    public async Task ExecuteAsync_InsertFromLimitedRecursiveGroup_ShouldPersistMatchingTableRows()
    {
        // Arrange
        await using var fixture = await SqlRecursiveLimitFixture.CreateAsync(100, 1073741824L);
        const string select = "SELECT n % 10, COUNT(*) FROM r GROUP BY n % 10 ORDER BY 1 LIMIT 3 OFFSET 2";
        await fixture.Session.ExecuteAsync("CREATE TABLE chosen(k BIGINT, c BIGINT)", cancellationToken: CancellationToken.None);
        var expected = await fixture.ReadAsync(select);

        // Act
        var insert = await fixture.Session.ExecuteAsync("INSERT INTO chosen " + fixture.Recursive + select,
            cancellationToken: CancellationToken.None);
        var actual = await fixture.ReadAsync("SELECT k, c FROM chosen ORDER BY k");

        // Assert
        insert.AffectedCount.ShouldBe(3L);
        actual.ShouldBe(expected);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Recursive INSERT refuses an oversized frontier and writes the fitting series")]
    [InlineData(16777216L)]
    [InlineData(262144L)]
    public async Task ExecuteAsync_RecursiveInsertAtSmallGrant_ShouldWriteOnlyFromTheFittingSource(long grant)
    {
        // Arrange
        await using var fixture = await SqlRecursiveLimitFixture.CreateAsync(100000, grant);
        await fixture.Session.ExecuteAsync("CREATE TABLE chosen(k BIGINT, c BIGINT)", cancellationToken: CancellationToken.None);
        const string query = "SELECT n % 10, COUNT(*) FROM r GROUP BY n % 10 ORDER BY 1 LIMIT 3 OFFSET 2";
        const string narrow = "WITH RECURSIVE r(n) AS (SELECT CAST(1 AS BIGINT) UNION ALL SELECT n+1 FROM r WHERE n < 100000) ";
        var expected = await fixture.ReadAsync(query);

        // Act
        // The self-read preserves the DML refusal. The same independent frontier
        // can spill under the SELECT rules and deliver its three groups to INSERT.
        var guarded = query.Replace("FROM r", "FROM r WHERE NOT EXISTS (SELECT 1 FROM chosen)");
        var failure = await Should.ThrowAsync<DatabaseException>(() =>
            fixture.Session.ExecuteAsync("INSERT INTO chosen " + fixture.Recursive + guarded, cancellationToken: CancellationToken.None).AsTask());
        var afterRefusal = await fixture.ReadAsync("SELECT k, c FROM chosen");
        var insert = await fixture.Session.ExecuteAsync("INSERT INTO chosen " + narrow + query, cancellationToken: CancellationToken.None);
        var actual = await fixture.ReadAsync("SELECT k, c FROM chosen ORDER BY k");

        // Assert
        failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS05067");
        afterRefusal.ShouldBeEmpty();
        insert.AffectedCount.ShouldBe(3L);
        actual.ShouldBe(expected);
        await fixture.Session.ExecuteAsync("TRUNCATE TABLE chosen", cancellationToken: CancellationToken.None);
        var spilled = await fixture.Session.ExecuteAsync("INSERT INTO chosen " + fixture.Recursive + query,
            cancellationToken: CancellationToken.None);
        spilled.AffectedCount.ShouldBe(3L);
        (await fixture.ReadAsync("SELECT k, c FROM chosen ORDER BY k")).ShouldBe(expected);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - EXPLAIN ANALYZE executes a recursive group count once")]
    public async Task ExecuteAsync_AnalyzeLimitedRecursiveGroup_ShouldEvaluateCountOnce()
    {
        // Arrange
        await using var fixture = await SqlRecursiveLimitFixture.CreateAsync(100, 1073741824L);
        await fixture.Session.ExecuteAsync("CREATE SEQUENCE page_size", cancellationToken: CancellationToken.None);
        string query = fixture.Recursive + "SELECT n % 10, COUNT(*) FROM r GROUP BY n % 10 ORDER BY 1 LIMIT nextval('page_size')";

        // Act
        var plain = await fixture.ReadAsync("EXPLAIN " + query);
        var analyzed = await fixture.ReadAsync("EXPLAIN ANALYZE " + query);
        var next = await fixture.ReadAsync("SELECT nextval('page_size')");

        // Assert
        var group = plain.Single(row => Equals(row[2], "Group"));
        group[5].ShouldBeOfType<string>().ShouldContain("limit=expression", Case.Sensitive);
        analyzed.Single(row => Equals(row[2], "Group"))[5].ShouldBe(group[5]);
        analyzed.Single(row => Equals(row[2], "RecursiveUnion"))[5].ShouldBeOfType<string>()
            .ShouldContain("rows=100;", Case.Sensitive);
        next.ShouldHaveSingleItem()[0].ShouldBe(2L);
    }
}
