using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Sql.Tests.TestObjects;

namespace Assimalign.Cohesion.Database.Sql.Tests;

public sealed class SqlByteSortSelectionTests
{
    [Fact(DisplayName = "Cohesion Test [Sql] - Ordinary, grouped, bounded and DISTINCT sorts use byte records")]
    public async Task ExecuteAsync_FixedKeys_ShouldChooseBytes()
    {
        // Arrange
        await using var query = new SqlByteSortCase(false, 1 << 24);
        await query.SeedAsync(60);
        string[] statements =
        [
            "SELECT id FROM t ORDER BY id", "SELECT id FROM t ORDER BY id DESC", "SELECT k FROM t ORDER BY CAST(id AS BIGINT)",
            "SELECT n FROM t ORDER BY n", "SELECT id FROM t ORDER BY CAST(k AS DOUBLE PRECISION)",
            "SELECT id FROM t ORDER BY DATE '2020-01-01' + k", "SELECT id FROM t ORDER BY TIMESTAMP '2020-01-01 01:00:00'",
            "SELECT v FROM t ORDER BY v", "SELECT v FROM t ORDER BY v COLLATE case_insensitive",
            "SELECT id FROM t ORDER BY RPAD('a',52,'a')||CAST(id AS TEXT)", "SELECT k,id FROM t ORDER BY k,id",
            "SELECT k,id,n FROM t ORDER BY k DESC,id NULLS FIRST,n", "SELECT k FROM t ORDER BY k",
            "SELECT * FROM t ORDER BY id", "SELECT id FROM t ORDER BY id+0",
            "SELECT id FROM t ORDER BY k LIMIT 10", "SELECT id,v FROM t ORDER BY v LIMIT 1000",
            "SELECT DISTINCT v FROM t ORDER BY v", "SELECT k,COUNT(*) FROM t GROUP BY k ORDER BY 2 DESC,1",
            "SELECT id,SUM(k) FROM t GROUP BY id ORDER BY 2 DESC",
        ];
        foreach (string sql in statements)
        {
            // Act
            var result = await query.RunAsync(sql);

            // Assert
            result.Code.ShouldBeNull(sql);
            query.Paths.ShouldContain("bytes", sql);
        }
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Deferred, recursive and application keys retain the value comparison path")]
    public async Task ExecuteAsync_UnsafeKeys_ShouldChooseValues()
    {
        // Arrange
        var builder = SqlDatabaseEngine.CreateBuilder("sort-choice");
        builder.Functions.Add(SqlScalarFunction.Create("custom_key", (int id) => new byte[] { (byte)id }));
        await using var engine = await builder.BuildAsync();
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        var paths = new List<string>();
        database.Catalog.ObserveSortForTest = paths.Add;
        await session.ExecuteAsync("CREATE TABLE t(id INT,name TEXT)");
        await session.ExecuteAsync("INSERT INTO t VALUES(1,'a'),(2,'A'),(3,'b')");
        foreach (string sql in new[]
        {
            "SELECT id FROM t ORDER BY custom_key(id)",
            "SELECT id FROM t ORDER BY ('x' IN (SELECT u.name COLLATE case_insensitive FROM t u WHERE u.id=t.id)) || name",
            "WITH RECURSIVE r(n) AS (SELECT 0 UNION ALL SELECT n+1 FROM r WHERE n<9) SELECT n FROM r ORDER BY n DESC",
        })
        {
            paths.Clear();

            // Act
            await session.ExecuteAsync(sql);

            // Assert
            paths.ShouldContain("values", sql);
        }
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - A materialized list keeps volatile projection calls in final order through handoff")]
    [InlineData(18)]
    [InlineData(1800)]
    public async Task ExecuteAsync_VolatileOutput_ShouldSortSourcesBeforeCalling(int count)
    {
        // Arrange
        var calls = new List<int>();
        await using var query = new SqlByteSortCase(true, 196608, calls);
        await query.SeedAsync(1);
        await query.Session.ExecuteAsync("CREATE TABLE nums(id INT)");
        await query.Session.ExecuteAsync($"INSERT INTO nums SELECT i FROM generate_series(1,{count}) s(i)");
        const string sql = "SELECT stamp(id) FROM nums ORDER BY id+0 DESC";

        // Act
        var result = await query.RunAsync(sql);

        // Assert
        result.Code.ShouldBeNull();
        query.Paths.ShouldContain("list");
        calls.ShouldBe(Enumerable.Range(1, count).Reverse());
        result.Rows.Select(row => (int)row[0]!).ShouldBe(calls);
        (result.Written > 0).ShouldBe(count > 1000);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Enum labels use declaration order in row numbering and final sorting")]
    public async Task ExecuteAsync_EnumKeys_ShouldUseLabelBytes()
    {
        // Arrange
        await using var query = new SqlByteSortCase(false, 1 << 20);
        await query.SeedAsync(1);
        await query.Session.ExecuteAsync("CREATE TYPE mood AS ENUM ('zulu','blue','red')");
        await query.Session.ExecuteAsync("CREATE TABLE labels(id INT,v mood)");
        await query.Session.ExecuteAsync("INSERT INTO labels VALUES(1,'blue'),(2,'red'),(3,'zulu'),(4,'blue')");
        const string sql = "SELECT id FROM labels ORDER BY v,id";

        // Act
        var expected = await query.RunAsync(sql, force: true);
        var actual = await query.RunAsync(sql);

        // Assert
        actual.Matches(expected, sql);
        query.Paths.ShouldContain("bytes");
        actual.Rows.Select(row => (int)row[0]!).ShouldBe([3, 1, 4, 2]);
        var ranks = await query.RunAsync("SELECT id,ROW_NUMBER() OVER(ORDER BY v,id) FROM labels ORDER BY id");
        ranks.Rows.Select(row => (long)row[1]!).ShouldBe([2L, 4L, 1L, 3L]);
    }
}
