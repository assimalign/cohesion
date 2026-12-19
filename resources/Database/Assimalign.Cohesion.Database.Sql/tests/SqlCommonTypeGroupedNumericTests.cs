using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Sql.Tests.TestObjects;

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
}
