using System.Linq;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Sql.Tests.TestObjects;

namespace Assimalign.Cohesion.Database.Sql.Tests;

[Collection(nameof(SqlDatabaseEventSourceCollection))]
public sealed class SqlOrderingOutputTests
{
    [Theory(DisplayName = "Cohesion Test [Sql] - A sort key names the output column that returns it unchanged")]
    [InlineData("SELECT k, w FROM b ORDER BY w", 1)]
    [InlineData("SELECT k, w COLLATE case_insensitive FROM b ORDER BY w COLLATE case_insensitive", 1)]
    [InlineData("SELECT w, COUNT(*) FROM b GROUP BY w ORDER BY w", 0)]
    [InlineData("SELECT COUNT(*), w FROM b GROUP BY w ORDER BY w DESC, COUNT(*)", 1, 0)]
    [InlineData("SELECT MAX(w), k FROM b GROUP BY k ORDER BY MAX(w), k", 0, 1)]
    [InlineData("SELECT w, COUNT(*) FROM b GROUP BY ROLLUP(w) ORDER BY COUNT(*), w, GROUPING(w)", 1, 0, -1)]
    [InlineData("SELECT k, LAG(w) OVER (ORDER BY k) AS p FROM b ORDER BY p", 1)]
    [InlineData("SELECT DISTINCT ON (w) k, w FROM b ORDER BY w, k + 0", 1, -1)]
    [InlineData("SELECT w || 'x', COUNT(*) FROM b GROUP BY w ORDER BY w", -1)]
    [InlineData("SELECT w, COUNT(*) FROM b GROUP BY w ORDER BY w || 'x', COUNT(*) + 1", -1, -1)]
    [InlineData("SELECT COUNT(*) FROM b GROUP BY w ORDER BY w, MAX(k)", -1, -1)]
    public async Task Plan_SortKey_ShouldFindItsOutputColumn(string sql, params int[] expected)
    {
        // Arrange
        await using var query = new SqlByteSortCase(false, 1 << 20);
        await query.StartAsync();
        await query.Session.ExecuteAsync("CREATE TABLE b(k INT,w TEXT)");

        // Act
        var plan = new SqlPlanner(query.Catalog, null).Plan(SqlQueryRequest.FromSql(sql).Statement.SqlExpression);

        // Assert
        var ordering = plan switch
        {
            SqlGroupPlan group => group.OrderBy,
            SqlWindowAggregatePlan window => window.OrderBy,
            SqlDistinctOnPlan distinct => distinct.Input.ShouldBeOfType<SqlSelectPlan>().OrderBy,
            _ => plan.ShouldBeOfType<SqlSelectPlan>().OrderBy,
        };
        ordering.Select(order => order.OutputIndex).ShouldBe(expected);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - A grouped sort needs no second copy of a key that it returns")]
    [InlineData("SELECT w, COUNT(*) FROM b GROUP BY w ORDER BY w DESC", 900000)]
    [InlineData("SELECT COUNT(*), w FROM b GROUP BY w ORDER BY w LIMIT 15", 750000)]
    [InlineData("SELECT w, COUNT(*) FROM b GROUP BY GROUPING SETS((w), ()) ORDER BY w DESC", 900000)]
    [InlineData("SELECT MAX(w), COUNT(*) FROM b GROUP BY w ORDER BY MAX(w) DESC", 1290000)]
    public async Task ExecuteAsync_GroupKeyInOutput_ShouldNotStoreItsTextAgain(string sql, long grant)
    {
        // Arrange
        // The bytes of these keys take 360,000 bytes, as much as the texts themselves.
        await using var reference = new SqlByteSortCase(false, 1 << 24);
        await using var query = new SqlByteSortCase(false, grant);
        foreach (var target in new[] { reference, query })
        {
            await target.StartAsync();
            await target.Session.ExecuteAsync("CREATE TABLE b(w TEXT)");
            for (int i = 0; i < 20; i++)
            {
                await target.Session.ExecuteAsync($"INSERT INTO b VALUES(RPAD('я{i * 7 % 20:00}',9000,'я'))");
            }
        }
        var expected = await reference.RunAsync(sql, force: true);
        expected.Rows.Count.ShouldBeGreaterThan(14);

        // Act
        var actual = await query.RunAsync(sql);

        // Assert
        actual.Matches(expected, sql);
        query.Paths.ShouldContain("bytes");
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - A sort that returns its long texts holds them once")]
    [InlineData("SELECT b.w, t.id FROM t JOIN b ON t.k = b.id ORDER BY b.w, t.id + 0", 'a')]
    [InlineData("SELECT b.w, t.id FROM t JOIN b ON t.k = b.id ORDER BY b.w, t.id + 0", 'я')]
    [InlineData("SELECT b.w COLLATE case_insensitive, t.id FROM t JOIN b ON t.k = b.id "
        + "ORDER BY b.w COLLATE case_insensitive, t.id", 'я')]
    [InlineData("SELECT t.id, b.w FROM t JOIN b ON t.k = b.id ORDER BY b.w DESC, t.id + 0 LIMIT 50", 'a')]
    public async Task ExecuteAsync_ReturnedLongTexts_ShouldBeHeldOnce(string sql, char letter)
    {
        // Arrange
        // The ten texts take 180,000 bytes in memory. The grant has no room for a second copy of them.
        await using var reference = new SqlByteSortCase(false, 1 << 24);
        await using var query = new SqlByteSortCase(false, 250000);
        foreach (var target in new[] { reference, query })
        {
            await target.StartAsync();
            await target.Session.ExecuteAsync("CREATE TABLE t(id INT PRIMARY KEY,k INT)");
            await target.Session.ExecuteAsync("CREATE TABLE b(id INT PRIMARY KEY,w TEXT)");
            for (int i = 0; i < 10; i++)
            {
                await target.Session.ExecuteAsync(
                    $"INSERT INTO b VALUES({i},RPAD('{letter}{i * 7 % 10:00}',9000,'{letter}'))");
            }

            await target.Session.ExecuteAsync("INSERT INTO t SELECT v,v % 10 FROM GENERATE_SERIES(0,59) AS g(v)");
        }

        var expected = await reference.RunAsync(sql, force: true);
        expected.Rows.Count.ShouldBeGreaterThan(49);

        // Act
        var actual = await query.RunAsync(sql);

        // Assert
        actual.Matches(expected, sql);
    }
}
