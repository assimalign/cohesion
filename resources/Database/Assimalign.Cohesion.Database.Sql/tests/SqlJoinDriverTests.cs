using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Execution;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Database.Sql.Tests;

/// <summary>
/// Joins two inputs of which only the first has an index for the join, so the second one is read first.
/// The expected rows are those of PostgreSQL 16.
/// </summary>
public sealed class SqlJoinDriverTests
{
    private const string recursion = "WITH RECURSIVE r(n) AS (SELECT 1 UNION ALL SELECT n + 1 FROM r WHERE n < 3) ";

    /// <summary>
    /// Assigns the value of a subquery whose join seeks into one of its first two inputs.
    /// </summary>
    /// <param name="subquery">The assigned subquery.</param>
    /// <param name="expected">The rows of the table after the update.</param>
    /// <returns>A task representing the test.</returns>
    [Theory(DisplayName = "Cohesion Test [Sql] - JOIN: an assigned subquery that seeks into one of its inputs stores the joined value")]
    [InlineData("SELECT SUM(p.price) FROM product p JOIN line l ON l.product = p.id", "1,50;2,50;3,50")]
    [InlineData("SELECT SUM(p.price) FROM line l JOIN product p ON p.id = l.product", "1,50;2,50;3,50")]
    [InlineData("SELECT COUNT(*) FROM product p JOIN line l ON l.product = p.id", "1,3;2,3;3,3")]
    [InlineData("SELECT SUM(p.price) FROM product p JOIN line l ON l.product = p.id WHERE l.id <= total.id", "1,10;2,30;3,50")]
    [InlineData("SELECT p.price FROM product p JOIN line l ON l.product = p.id ORDER BY l.id DESC LIMIT 1", "1,20;2,20;3,20")]
    [InlineData("SELECT SUM(p.price) FROM product p JOIN line l ON l.product = p.id JOIN total t ON t.id = l.id", "1,50;2,50;3,50")]
    [InlineData("SELECT SUM(p.price * t.id) FROM product p JOIN line l ON l.product = p.id, total t", "1,300;2,300;3,300")]
    [InlineData("SELECT COUNT(*) FROM product p JOIN line l ON l.product = p.id LEFT JOIN line c ON c.parent = l.id", "1,4;2,4;3,4")]
    [InlineData("SELECT MAX(g.s) FROM (SELECT SUM(p.price) AS s FROM product p JOIN line l ON l.product = p.id GROUP BY p.id) AS g", "1,40;2,40;3,40")]
    [InlineData("SELECT MAX(g.r) FROM (SELECT ROW_NUMBER() OVER (ORDER BY l.id) AS r FROM product p JOIN line l ON l.product = p.id) AS g", "1,3;2,3;3,3")]
    public async Task Update_SubqueryWithIndexedInput_ShouldStoreTheJoinedValue(string subquery, string expected)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("join-driver", new());
        await using var session = await SeedAsync(engine);

        // Act
        var result = await session.ExecuteAsync($"UPDATE total SET amount = ({subquery})");

        // Assert
        result.AffectedCount.ShouldBe(3);
        (await RowsAsync(session, "SELECT id, amount FROM total ORDER BY id")).ShouldBe(expected);
    }

    /// <summary>
    /// Inserts the value of such a subquery.
    /// </summary>
    /// <returns>A task representing the test.</returns>
    [Fact(DisplayName = "Cohesion Test [Sql] - JOIN: an inserted subquery that seeks into its first input stores the joined value")]
    public async Task Insert_SubqueryWithIndexedFirstInput_ShouldStoreTheJoinedValue()
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("join-driver", new());
        await using var session = await SeedAsync(engine);

        // Act
        string returned = await RowsAsync(session, "INSERT INTO total VALUES " +
            "(4, (SELECT SUM(p.price) FROM product p JOIN line l ON l.product = p.id)), " +
            "(5, (SELECT COUNT(*) FROM line p JOIN line c ON c.parent = p.id)) RETURNING id, amount");

        // Assert
        returned.ShouldBe("4,50;5,3");
        (await RowsAsync(session, "SELECT id, amount FROM total WHERE id > 3 ORDER BY id")).ShouldBe("4,50;5,3");
    }

    /// <summary>
    /// Updates and inserts the value of such a subquery in one MERGE.
    /// </summary>
    /// <returns>A task representing the test.</returns>
    [Fact(DisplayName = "Cohesion Test [Sql] - JOIN: the subqueries of a MERGE that seek into their first input store the joined value")]
    public async Task Merge_SubqueryWithIndexedFirstInput_ShouldStoreTheJoinedValue()
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("join-driver", new());
        await using var session = await SeedAsync(engine);

        // Act
        var result = await session.ExecuteAsync("MERGE INTO total USING line ON total.id = line.id " +
            "WHEN MATCHED THEN UPDATE SET amount = (SELECT SUM(p.price) FROM product p JOIN line l ON l.product = p.id) " +
            "WHEN NOT MATCHED THEN INSERT VALUES (line.id, (SELECT COUNT(*) FROM product p JOIN line l ON l.product = p.id))");

        // Assert
        result.AffectedCount.ShouldBe(4);
        (await RowsAsync(session, "SELECT id, amount FROM total ORDER BY id")).ShouldBe("1,50;2,50;3,50;4,3");
    }

    /// <summary>
    /// Joins a table with itself in a statement that has a recursive query.
    /// </summary>
    /// <param name="sql">The statement.</param>
    /// <param name="expected">The rows of the statement.</param>
    /// <returns>A task representing the test.</returns>
    [Theory(DisplayName = "Cohesion Test [Sql] - JOIN: a table joined with itself beside a recursive query returns every pair")]
    [InlineData(recursion + "SELECT p.id, c.id FROM line p JOIN line c ON c.parent = p.id ORDER BY 1, 2", "1,2;1,3;3,4")]
    [InlineData(recursion + "SELECT p.id, c.id FROM line c JOIN line p ON c.parent = p.id ORDER BY 1, 2", "1,2;1,3;3,4")]
    [InlineData(recursion + "SELECT p.id, c.id, r.n FROM line p JOIN line c ON c.parent = p.id JOIN r ON r.n = c.id ORDER BY 1, 2", "1,2,2;1,3,3")]
    [InlineData("SELECT p.id, c.id FROM line p JOIN line c ON c.parent = p.id JOIN numbers ON numbers.n = c.id ORDER BY 1, 2", "1,2;1,3")]
    [InlineData("WITH RECURSIVE r(id) AS (SELECT c.id FROM line p JOIN line c ON c.parent = p.id " +
        "UNION ALL SELECT line.id FROM r JOIN line ON line.parent = r.id) SELECT id FROM r ORDER BY 1", "2;3;4;4")]
    public async Task Execute_SelfJoinBesideRecursion_ShouldReturnEveryPair(string sql, string expected)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("join-driver", new());
        await using var session = await SeedAsync(engine);
        await session.ExecuteAsync($"CREATE VIEW numbers AS {recursion}SELECT n FROM r");

        // Act
        string rows = await RowsAsync(session, sql);

        // Assert
        rows.ShouldBe(expected);
    }

    /// <summary>
    /// Reads the second input once and the first one by its key.
    /// </summary>
    /// <returns>A task representing the test.</returns>
    [Fact(DisplayName = "Cohesion Test [Sql] - JOIN: a pair beside a recursive query reads the indexed first input by its key")]
    public async Task Execute_IndexedFirstInputBesideRecursion_ShouldSeekIntoIt()
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("join-driver", new());
        await using var session = await SeedAsync(engine);
        const string sql = recursion + "SELECT p.id, l.id FROM product p JOIN line l ON l.product = p.id ORDER BY p.id, l.id";

        // Act
        string plan = await RowsAsync(session, "EXPLAIN " + sql);
        string rows = await RowsAsync(session, sql);

        // Assert
        rows.ShouldBe("1,1;2,2;2,3");
        plan.ShouldContain("chosen_order=l,p; reordered=true");
        plan.ShouldContain("id = l.product");
        session.LastStatementMetrics.ShouldNotBeNull().JoinCandidatePairs.ShouldBe(3);
    }

    private static async Task<SqlDatabaseSession> SeedAsync(SqlDatabaseEngine engine)
    {
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        var session = await database.CreateSessionAsync(CancellationToken.None);
        await session.ExecuteAsync("CREATE TABLE product (id INT PRIMARY KEY, price INT)");
        await session.ExecuteAsync("CREATE TABLE line (id INT PRIMARY KEY, product INT, parent INT)");
        await session.ExecuteAsync("CREATE TABLE total (id INT PRIMARY KEY, amount BIGINT)");
        await session.ExecuteAsync("INSERT INTO product VALUES (1, 10), (2, 20), (5, 50)");
        await session.ExecuteAsync("INSERT INTO line VALUES (1, 1, NULL), (2, 2, 1), (3, 2, 1), (4, 9, 3)");
        await session.ExecuteAsync("INSERT INTO total VALUES (1, 0), (2, 0), (3, 0)");
        return session;
    }

    private static async Task<string> RowsAsync(SqlDatabaseSession session, string sql)
    {
        await using var result = (DatabaseResultSet)await session.ExecuteAsync(sql);
        var rows = new List<string>();
        await foreach (var row in result.GetRowsAsync())
        {
            var values = new object?[row.FieldCount];
            for (int i = 0; i < values.Length; i++) { values[i] = row.GetValue(i) ?? "NULL"; }
            rows.Add(string.Join(',', values));
        }
        return string.Join(';', rows);
    }
}
