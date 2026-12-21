using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Sql.Tests.TestObjects;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Tests;

public sealed partial class SqlSortSpillConformanceTests
{
    [Theory(DisplayName = "Cohesion Test [Sql] - Common group keys preserve values, CLR types and metadata across hash spill (#1788, #1789)")]
    [InlineData("COALESCE(d,r)")]
    [InlineData("CASE WHEN id%2=0 THEN id ELSE r END")]
    [InlineData("COALESCE(c4,'x')")]
    public async Task ExecuteAsync_CommonTypeGroupKeys_ShouldMatchFittingAndSpilling(string key)
    {
        // Arrange: every key has thousands of groups; the small grant must spill.
        await using var fitting = await Create("common-group-fit", 67108864);
        await using var spilling = await Create("common-group-spill", 262144);
        await using var a = await (await fitting.CreateDatabaseAsync("db")).CreateSessionAsync();
        await using var b = await (await spilling.CreateDatabaseAsync("db")).CreateSessionAsync();
        foreach (var session in new[] { a, b })
        {
            await session.ExecuteAsync("CREATE TABLE choices(id INT,d NUMERIC(12,2),r REAL,c4 CHAR(4))", cancellationToken: CancellationToken.None);
            for (int first = 0; first < 8000; first += 200)
            {
                string values = string.Join(',', Enumerable.Range(first, 200).Select(i =>
                    $"({i},{(i % 2 == 0 ? i.ToString(System.Globalization.CultureInfo.InvariantCulture) : "NULL")},{i},{(i == 7997 ? "NULL" : i == 7998 ? "'x'" : i == 7999 ? "'q'" : $"'{i:D4}'")})"));
                await session.ExecuteAsync("INSERT INTO choices VALUES" + values, cancellationToken: CancellationToken.None);
            }
        }
        string sql = $"SELECT {key} AS k,COUNT(*) FROM choices GROUP BY {key}";

        // Act.
        await using var left = (DatabaseResultSet)await a.ExecuteAsync(sql, cancellationToken: CancellationToken.None);
        var tail = new Queue<long>();
        var replayed = new HashSet<long>();
        SqlPlanExecutor.ObserveHashSpill = (phase, ordinal) =>
        {
            if (phase == "input") { tail.Enqueue(ordinal); if (tail.Count > 3) { tail.Dequeue(); } }
        };
        SqlPlanExecutor.ObserveHashReplay = ordinal => { replayed.Add(ordinal); };
        DatabaseResultSet spilledResult;
        try { spilledResult = (DatabaseResultSet)await b.ExecuteAsync(sql, cancellationToken: CancellationToken.None); }
        finally { SqlPlanExecutor.ObserveHashSpill = null; SqlPlanExecutor.ObserveHashReplay = null; }
        await using var right = spilledResult;
        var expected = await Rows(left);
        var actual = await Rows(right);

        // Assert: RowValues compares CLR types and exact numeric representations too.
        actual.ShouldBe(expected);
        actual.Length.ShouldBe(key == "COALESCE(c4,'x')" ? 7999 : 8000);
        if (key == "COALESCE(c4,'x')")
        {
            actual.ShouldContain(row => Equals(row.Cells[0], "x") && Equals(row.Cells[1], 2L));
            actual.ShouldContain(row => Equals(row.Cells[0], "q   "));
        }
        right.Columns.Select(c => (c.Ordinal, c.Name, c.Type, c.MaxLength, c.IsNullable)).ShouldBe(
            left.Columns.Select(c => (c.Ordinal, c.Name, c.Type, c.MaxLength, c.IsNullable)));
        SqlHashSpillMetrics.For(a.LastStatementMetrics!).ShouldBeNull();
        SqlHashSpillMetrics.For(b.LastStatementMetrics!).ShouldNotBeNull().Batches.ShouldBeGreaterThan(0);
        // The last three appended inputs are exactly ids 7997..7999, including both
        // padding-equivalent x members. All must be observed inside partition replay.
        tail.Count.ShouldBe(3);
        foreach (long ordinal in tail) { replayed.ShouldContain(ordinal); }
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Hash spill preserves the typed NULL application result and its grouped header")]
    public async Task ExecuteAsync_CommonTypeApplicationResult_ShouldKeepBigIntOnReplay()
    {
        // Arrange
        var builder = SqlDatabaseEngine.CreateBuilder("common-application-spill");
        builder.Options.TempDirectory = Path.Combine(_root, ".application");
        builder.Options.StatementMemoryBudget = 262144;
        builder.Options.StatementTempSpaceQuota = 67108864;
        builder.Functions.Add(new HashUnprovedResultFunction(true, text: true));
        await using var engine = await builder.BuildAsync(CancellationToken.None);
        await using var session = await (await engine.CreateDatabaseAsync("db")).CreateSessionAsync();
        await Seed(session);
        const string sql = """
            SELECT unproved_result(id,NULL::BIGINT),COALESCE(unproved_result(id,NULL::BIGINT),0),
                   CASE WHEN TRUE THEN unproved_result(id,NULL::BIGINT) ELSE 0 END,COUNT(*)
            FROM t WHERE id <> 500 GROUP BY id
            """;

        // Act
        await using var result = (DatabaseResultSet)await session.ExecuteAsync(sql, cancellationToken: CancellationToken.None);
        var rows = await Rows(result);

        // Assert
        SqlHashSpillMetrics.For(session.LastStatementMetrics!).ShouldNotBeNull().Batches.ShouldBeGreaterThan(0);
        foreach (var column in result.Columns) { column.Type.ShouldBe(DatabaseType.Int64); }
        rows.Length.ShouldBe(3999);
        foreach (var row in rows) { row.Cells.ShouldBe(new object?[] { 1L, 1L, 1L, 1L }); }

        // An invalid result must also fail when the group is projected after replay.
        bool replayed = false;
        SqlPlanExecutor.ObserveHashReplay = _ => replayed = true;
        try
        {
            var failure = await Should.ThrowAsync<DatabaseException>(() => session.ExecuteAsync(
                "SELECT unproved_result(id,NULL::BIGINT),COUNT(*) FROM t GROUP BY id").AsTask());
            failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS02011");
            replayed.ShouldBeTrue();
        }
        finally { SqlPlanExecutor.ObserveHashReplay = null; }
    }
}
