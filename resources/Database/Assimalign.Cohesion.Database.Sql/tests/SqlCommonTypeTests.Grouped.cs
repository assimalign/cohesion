using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Execution;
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
        var builder = SqlDatabaseEngine.CreateBuilder("grouped-overloads");
        builder.Functions.Add(SqlScalarFunction.Create("kind", static (int value) => "integer", SqlFunctionVolatility.Immutable));
        builder.Functions.Add(SqlScalarFunction.Create("kind", static (decimal value) => "numeric", SqlFunctionVolatility.Immutable));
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
}
