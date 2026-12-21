using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Sql.Client;
using Assimalign.Cohesion.Database.Sql.Client.Tests;
using Assimalign.Cohesion.Database.Sql.Tests.TestObjects;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Tests;

public sealed partial class SqlCommonTypeTests
{
    [Theory(DisplayName = "Cohesion Test [Sql] - Grouped CHAR and NULL alternatives use their common type")]
    [InlineData("CASE WHEN TRUE THEN CAST('c' AS CHAR(4)) ELSE '11' END", DatabaseType.Character, "c   ")]
    [InlineData("CASE WHEN FALSE THEN CAST('c' AS CHAR(4)) ELSE '11' END", DatabaseType.Character, "11")]
    [InlineData("COALESCE(CAST('c' AS CHAR(4)), '11')", DatabaseType.Character, "c   ")]
    [InlineData("COALESCE(CAST(NULL AS CHAR(4)), '11')", DatabaseType.Character, "11")]
    [InlineData("CASE WHEN TRUE THEN '11' ELSE CAST('c' AS CHAR(4)) END", DatabaseType.Character, "11")]
    [InlineData("CASE WHEN FALSE THEN '11' ELSE CAST('c' AS CHAR(4)) END", DatabaseType.Character, "c   ")]
    [InlineData("COALESCE('11', CAST('c' AS CHAR(4)))", DatabaseType.Character, "11")]
    [InlineData("CASE WHEN TRUE THEN NULL ELSE NULL END", DatabaseType.String, null)]
    [InlineData("CASE WHEN FALSE THEN NULL ELSE NULL END", DatabaseType.String, null)]
    [InlineData("COALESCE(NULL, NULL)", DatabaseType.String, null)]
    public async Task Execute_GroupedCharacterAndNull_ShouldUseCommonType(string expression, DatabaseType type, string? expected)
    {
        // Arrange
        await using var engine = SqlPredicateExecutionTests.CreateEngine();
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await Execute(session, "CREATE TABLE t(id INT)");
        await Execute(session, "INSERT INTO t VALUES(1)");

        foreach (string grouping in new[] { "", " GROUP BY id", " GROUP BY ROLLUP(id)" })
        {
            // Act
            await using var result = (DatabaseResultSet)await session.ExecuteAsync(
                $"SELECT {expression}, COUNT(*) FROM t{grouping}", cancellationToken: CancellationToken.None);

            // Assert
            result.Columns[0].Type.ShouldBe(type);
            int rows = 0;
            await foreach (var row in result.GetRowsAsync(CancellationToken.None))
            { rows++; row.GetValue(0).ShouldBe(expected); row.GetValue(1).ShouldBe(1L); }
            rows.ShouldBe(grouping.Contains("ROLLUP", System.StringComparison.Ordinal) ? 2 : 1);
        }
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Grouped alternatives select the numeric overload for either branch")]
    public async Task Execute_GroupedFunctionArgument_ShouldSelectNumericOverload()
    {
        // Arrange
        var builder = CreateOverloadBuilder();
        await using var engine = await builder.BuildAsync(CancellationToken.None);
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);

        // Act
        var rows = await SqlPredicateExecutionTests.RowsAsync(session, """
            SELECT kind(CASE WHEN TRUE THEN 1 ELSE 2.5 END), kind(COALESCE(1, 2.5)),
                   kind(CASE WHEN FALSE THEN 1 ELSE 2.5 END), kind(COALESCE(NULL::INT, 2.5)), COUNT(*)
            """);

        // Assert
        rows.ShouldBe(new object?[][] { ["numeric", "numeric", "numeric", "numeric", 1L] });
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Native numeric overloads use the common type in group filters, ordering and windows")]
    [InlineData("CASE WHEN FALSE THEN 1 ELSE 2.5 END")]
    [InlineData("COALESCE(NULL::INT, 2.5)")]
    public async Task Execute_GroupedOverload_ShouldUseCommonTypeEverywhere(string expression)
    {
        // Arrange
        var builder = CreateOverloadBuilder();
        await using var engine = await builder.BuildAsync(CancellationToken.None);
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await Execute(session, "CREATE TABLE t(id INT)");
        await Execute(session, "INSERT INTO t VALUES(1)");
        string call = $"kind({expression})";
        string[] statements =
        [
            $"SELECT {call}, COUNT(*)",
            $"SELECT {call}, COUNT(*) FROM t GROUP BY id HAVING {call} = 'numeric' ORDER BY {call}",
            $"SELECT FIRST_VALUE({call}) OVER (ORDER BY id), COUNT(*) FROM t GROUP BY id",
        ];

        // Act / Assert
        for (int pass = 0; pass < 3; pass++)
        {
            if (pass == 2) { await Execute(session, "CREATE FUNCTION extra() RETURNS INT RETURN 1"); }
            foreach (string sql in statements)
            {
                var actual = await Pass2Observe(session, null, sql);
                actual.Types.ShouldBe([DatabaseType.String, DatabaseType.Int64]);
                actual.Rows.ShouldBe(new object?[][] { ["numeric", 1L] });
            }
        }
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - The SQL client receives the planned group types and application diagnostics")]
    public async Task Execute_GroupedApplicationResults_ShouldMatchOverTcp()
    {
        // Arrange
        var builder = CreateOverloadBuilder();
        builder.Functions.Add(new HashUnprovedResultFunction(true, text: true));
        await using var harness = await SqlClientTestHarness.StartAsync(tcp: true, engine: await builder.BuildAsync());
        await using var connection = await harness.Client.ConnectAsync();
        const string sql = """
            SELECT COALESCE(unproved_result(id,NULL::BIGINT),0),kind(CASE WHEN FALSE THEN 1 ELSE 2.5 END),
                   kind(COALESCE(NULL::INT,2.5)),COUNT(*) FROM users WHERE id=1 GROUP BY id
            """;

        // Act
        var failure = await Should.ThrowAsync<SqlClientException>(() => connection.QueryAsync(
            "SELECT COALESCE(v,0) FROM (SELECT unproved_result(id,NULL) AS v FROM users) q").AsTask());
        var result = await connection.QueryAsync(sql);

        // Assert
        failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS02080");
        result.Columns.Select(c => c.Type).ShouldBe([DatabaseType.Int64, DatabaseType.String, DatabaseType.String, DatabaseType.Int64]);
        var row = result.ShouldHaveSingleItem();
        row.GetValue(0).ShouldBeOfType<long>().ShouldBe(1L);
        row.GetValue(1).ShouldBe("numeric");
        row.GetValue(2).ShouldBe("numeric");
        row.GetValue(3).ShouldBe(1L);
    }

    private static SqlDatabaseEngineBuilder CreateOverloadBuilder()
    {
        var builder = SqlDatabaseEngine.CreateBuilder("grouped-overloads");
        builder.Functions.Add(SqlScalarFunction.Create("kind", static (int value) => "integer", SqlFunctionVolatility.Immutable));
        builder.Functions.Add(SqlScalarFunction.Create("kind", static (decimal value) => "numeric", SqlFunctionVolatility.Immutable));
        return builder;
    }
}
