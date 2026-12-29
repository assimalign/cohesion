using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using static Assimalign.Cohesion.Database.Sql.Tests.SqlPartialIndexTests;

namespace Assimalign.Cohesion.Database.Sql.Tests;

public sealed class SqlSharedRelationTests
{
    [Theory(DisplayName = "Cohesion Test [Sql] - A WITH query gives its rows once to FROM and to the subqueries of its conditions")]
    [InlineData("SELECT p.id FROM k JOIN p ON p.id = k.id WHERE k.n IN (SELECT n FROM k WHERE n > 2)")]
    [InlineData("SELECT p.id FROM k JOIN p ON p.id = k.id WHERE k.n > (SELECT MIN(n) + 1 FROM k)")]
    [InlineData("SELECT p.id FROM k JOIN p ON p.id = k.id AND k.n = ANY (SELECT n FROM k WHERE n > 2)")]
    [InlineData("SELECT p.id FROM k JOIN p ON p.id = k.id WHERE k.n IN (SELECT n FROM k WHERE n > 2) GROUP BY p.id HAVING MAX(k.n) >= (SELECT MIN(n) FROM k)")]
    [InlineData("SELECT p.id, COUNT(*) OVER () FROM k JOIN p ON p.id = k.id WHERE k.n IN (SELECT n FROM k WHERE n > 2)")]
    [InlineData("SELECT DISTINCT ON (p.id) p.id FROM k JOIN p ON p.id = k.id WHERE k.n IN (SELECT n FROM k WHERE n > 2) ORDER BY p.id")]
    [InlineData("SELECT p.id FROM k JOIN p ON p.id = k.id WHERE k.n IN (SELECT n FROM k WHERE n > 2) FOR UPDATE OF p")]
    [InlineData("SELECT d.id FROM (SELECT id, n FROM k) AS d JOIN p ON p.id = d.id WHERE d.n IN (SELECT n FROM k WHERE n > 2)")]
    [InlineData("SELECT q.id FROM q WHERE EXISTS (SELECT 1 FROM k JOIN p ON p.id = k.id WHERE k.id = q.id AND k.n IN (SELECT n FROM k WHERE n > 2))")]
    [InlineData("UPDATE p SET x = 100 FROM k WHERE k.id = p.id AND k.n IN (SELECT n FROM k WHERE n > 2) RETURNING p.id")]
    [InlineData("DELETE FROM p USING k WHERE k.id = p.id AND k.n IN (SELECT n FROM k WHERE n > 2) RETURNING p.id")]
    [InlineData("INSERT INTO w SELECT p.id FROM k JOIN p ON p.id = k.id WHERE k.n IN (SELECT n FROM k WHERE n > 2) RETURNING id")]
    [InlineData("MERGE INTO p USING k ON k.id = p.id AND k.n IN (SELECT n FROM k WHERE n > 2) WHEN MATCHED THEN UPDATE SET x = 100 RETURNING p.id")]
    [InlineData("MERGE INTO p USING k ON k.id = p.id AND k.n IN (SELECT n FROM k WHERE n > 2) " +
        "WHEN MATCHED THEN UPDATE SET x = (SELECT h.m FROM (SELECT MAX(n) AS m FROM k) AS h) RETURNING p.id")]
    public async Task ExecuteAsync_RelationReadBySubqueries_ShouldComputeItOnce(string query)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("shared-relation", new());
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await SeedAsync(session);
        await Execute(session, "CREATE SEQUENCE s");

        // Act
        var rows = await Rows(session, "WITH k AS (SELECT id, nextval('s') AS n FROM q) " + query);

        // Assert
        rows.Select(row => row[0]).Order().ShouldBe([3, 4, 5, 6]);
        (await Rows(session, "SELECT nextval('s')")).ShouldHaveSingleItem()[0].ShouldBe(7L);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - A recursive term compares its rows with the values of a subquery")]
    [InlineData("SELECT p.id FROM r JOIN p ON p.id = r.n + 1 WHERE p.x IN (SELECT x FROM q)")]
    [InlineData("SELECT p.id FROM p, r WHERE p.id = r.n + 1 AND p.x = ANY (SELECT x FROM q)")]
    [InlineData("SELECT p.id FROM r JOIN p ON p.id = r.n + 1 WHERE p.id <= (SELECT MAX(id) FROM q)")]
    [InlineData("SELECT p.id FROM r JOIN p ON p.id = r.n + 1 WHERE p.id IN (SELECT id FROM k)")]
    [InlineData("SELECT p.id FROM r JOIN p ON p.id = r.n + 1 JOIN k ON k.id = p.id WHERE k.x IN (SELECT x FROM k)")]
    [InlineData("SELECT r.n + 1 FROM r WHERE r.n < (SELECT MAX(id) FROM k)")]
    [InlineData("SELECT r.n + 1 FROM r WHERE r.n IN (SELECT id FROM k WHERE id < 6)")]
    public async Task ExecuteAsync_RecursiveTermWithSubquery_ShouldReadTheLastIteration(string term)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("shared-recursion", new());
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await SeedAsync(session);

        // Act
        var rows = await Rows(session, $"""
            WITH RECURSIVE k AS (SELECT id, x FROM q), r (n) AS (SELECT 1 UNION ALL {term})
            SELECT r.n FROM r JOIN p ON p.id = r.n WHERE r.n IN (SELECT n FROM r WHERE n > 1)
            """);

        // Assert
        rows.Select(row => row[0]).Order().ShouldBe([2, 3, 4, 5, 6]);
    }

    // The table p has 200 rows and an index on x. The table q has the first six of them.
    private static async Task SeedAsync(SqlDatabaseSession session)
    {
        await Execute(session, "CREATE TABLE p (id INT PRIMARY KEY, x INT)");
        await Execute(session, "CREATE TABLE q (id INT PRIMARY KEY, x INT)");
        await Execute(session, "CREATE TABLE w (id INT)");
        await Execute(session, "CREATE INDEX p_x ON p (x)");
        await Execute(session, "INSERT INTO p SELECT g.n, g.n FROM GENERATE_SERIES(1, 200) AS g (n)");
        await Execute(session, "INSERT INTO q SELECT g.n, g.n FROM GENERATE_SERIES(1, 6) AS g (n)");
    }
}
