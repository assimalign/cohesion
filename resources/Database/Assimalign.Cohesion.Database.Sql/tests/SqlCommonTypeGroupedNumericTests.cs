using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Sql.Tests.TestObjects;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Tests;

public sealed class SqlCommonTypeGroupedNumericTests
{
    [Theory(DisplayName = "Cohesion Test [Sql] - Grouped polymorphic alternatives enforce the declared numeric type")]
    [InlineData("COALESCE(unproved_result(id,CAST(NULL AS BIGINT)),0)")]
    [InlineData("CASE WHEN TRUE THEN unproved_result(id,CAST(NULL AS BIGINT)) ELSE 0 END")]
    public async Task Execute_GroupedTypedNullPolymorphicResult_ShouldRejectText(string expression)
    {
        // Arrange: typed NULL resolves ANYELEMENT's metadata but its call can return text.
        var builder = SqlDatabaseEngine.CreateBuilder("grouped-polymorphic-followup");
        builder.Functions.Add(new HashUnprovedResultFunction(true, text: true));
        await using var engine = await builder.BuildAsync(CancellationToken.None);
        await using var session = await (await engine.CreateDatabaseAsync("db", CancellationToken.None)).CreateSessionAsync(CancellationToken.None);
        await session.ExecuteAsync("CREATE TABLE t(id INT)", cancellationToken: CancellationToken.None);
        await session.ExecuteAsync("INSERT INTO t VALUES(500)", cancellationToken: CancellationToken.None);

        // Act and assert
        foreach (string sql in new[] { $"SELECT {expression} FROM t", $"SELECT {expression}, COUNT(*) FROM t GROUP BY id" })
        {
            var failure = await Should.ThrowAsync<DatabaseException>(async () =>
                await session.ExecuteAsync(sql, cancellationToken: CancellationToken.None));
            failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS02011");
        }
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - A typed NULL gives grouped application results a BIGINT contract")]
    [InlineData("GROUP BY id", 1)]
    [InlineData("GROUP BY GROUPING SETS ((id),())", 2)]
    public async Task Execute_GroupedTypedNull_ShouldEnforceHeader(string grouping, int expectedRows)
    {
        // Arrange
        var builder = SqlDatabaseEngine.CreateBuilder("typed-null-group");
        builder.Functions.Add(new HashUnprovedResultFunction(true, text: true));
        await using var engine = await builder.BuildAsync(CancellationToken.None);
        await using var session = await (await engine.CreateDatabaseAsync("db")).CreateSessionAsync();
        await session.ExecuteAsync("CREATE TABLE t(id INT)");
        await session.ExecuteAsync("INSERT INTO t VALUES(1)");
        const string value = "unproved_result(COALESCE(id,1),NULL::BIGINT)";
        string sql = $"SELECT {value},CASE WHEN TRUE THEN {value} ELSE 0 END,COALESCE({value},0),COUNT(*) FROM t {grouping}";

        // Act / Assert
        for (int pass = 0; pass < 3; pass++)
        {
            if (pass == 2) { await session.ExecuteAsync("CREATE FUNCTION extra() RETURNS INT RETURN 1"); }
            await using var result = (DatabaseResultSet)await session.ExecuteAsync(sql);
            foreach (var column in result.Columns) { column.Type.ShouldBe(DatabaseType.Int64); }
            int count = 0;
            await foreach (var row in result.GetRowsAsync(CancellationToken.None))
            {
                for (int i = 0; i < 4; i++) { row.GetValue(i).ShouldBeOfType<long>().ShouldBe(1L); }
                count++;
            }
            count.ShouldBe(expectedRows);
        }

        // A function called with NULL can return a value outside the declared family.
        await session.ExecuteAsync("INSERT INTO t VALUES(500)");
        string invalid = $"SELECT {value},COUNT(*) FROM t {grouping}";
        for (int pass = 0; pass < 3; pass++)
        {
            if (pass == 2) { await session.ExecuteAsync("DROP FUNCTION extra()"); }
            var failure = await Should.ThrowAsync<DatabaseException>(() => session.ExecuteAsync(invalid).AsTask());
            failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS02011");
        }
    }
}
