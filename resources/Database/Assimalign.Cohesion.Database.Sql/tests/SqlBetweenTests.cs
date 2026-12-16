using System.Linq;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using static Assimalign.Cohesion.Database.Sql.Tests.SqlPredicateExecutionTests;

namespace Assimalign.Cohesion.Database.Sql.Tests;

public sealed class SqlBetweenTests
{
    [Fact(DisplayName = "Cohesion Test [Sql] - An ordered range preserves both comparisons with a NULL bound")]
    public async Task Execute_IndexedRange_ShouldMatchScan()
    {
        await using var engine = CreateEngine();
        var db = await engine.CreateDatabaseAsync("db");
        await using var session = await db.CreateSessionAsync();
        await ExecuteAsync(session, "CREATE TABLE bounds(n INT)");
        await ExecuteAsync(session, "INSERT INTO bounds VALUES (3),(NULL),(2),(1),(0)");
        const string query = """
            SELECT n, n BETWEEN NULL AND 2, n NOT BETWEEN NULL AND 2,
                   n BETWEEN 2 AND NULL, n NOT BETWEEN 2 AND NULL
            FROM bounds WHERE n >= 1 ORDER BY n
            """;
        var scan = await RowsAsync(session, query);
        session.LastStatementMetrics!.AccessPath.ShouldBe("scan");
        scan.Count.ShouldBe(3);
        scan[0].ShouldBe([1, null, null, false, true]);
        scan[1].ShouldBe([2, null, null, null, null]);
        scan[2].ShouldBe([3, false, true, null, null]);

        await ExecuteAsync(session, "CREATE INDEX by_n ON bounds(n)");
        var indexed = await RowsAsync(session, query);
        session.LastStatementMetrics!.AccessPath.ShouldBe("ordered:by_n:forward");
        session.LastStatementMetrics.RecordsExamined.ShouldBe(3);
        indexed.Count.ShouldBe(scan.Count);
        for (int i = 0; i < scan.Count; i++) { indexed[i].ShouldBe(scan[i]); }
        (await RowsAsync(session, "SELECT n FROM bounds WHERE n BETWEEN NULL AND 2 ORDER BY n")).ShouldBeEmpty();
        (await RowsAsync(session, "SELECT n FROM bounds WHERE n NOT BETWEEN NULL AND 2 ORDER BY n")).Single()[0].ShouldBe(3);
        (await RowsAsync(session, "SELECT n FROM bounds WHERE n BETWEEN SYMMETRIC 3 AND 1 ORDER BY n"))
            .Select(row => row[0]).ShouldBe([1, 2, 3]);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - A partial index admits only TRUE results of NOT BETWEEN")]
    public async Task Execute_PartialIndex_ShouldRequireProofAndExcludeUnknown()
    {
        await using var engine = CreateEngine();
        var db = await engine.CreateDatabaseAsync("db");
        await using var session = await db.CreateSessionAsync();
        await ExecuteAsync(session, "CREATE TABLE bounds(n INT)");
        await ExecuteAsync(session, "INSERT INTO bounds VALUES (NULL),(1),(2),(3)");
        const string query = "SELECT n FROM bounds WHERE n>=1 AND n NOT BETWEEN NULL AND 2 ORDER BY n";
        (await RowsAsync(session, query)).Single()[0].ShouldBe(3);
        await ExecuteAsync(session, "CREATE INDEX only_high ON bounds(n) WHERE n NOT BETWEEN NULL AND 2");
        var plan = await RowsAsync(session, "EXPLAIN " + query);
        var proof = plan.Single(row => Equals(row[4], "only_high"))[5].ShouldBeOfType<string>();
        proof.ShouldContain("partial_predicate=");
        proof.ShouldContain("implied_by=");
        proof.ShouldContain("sort_removed=true");
        (await RowsAsync(session, query)).Single()[0].ShouldBe(3);
        session.LastStatementMetrics!.AccessPath.ShouldBe("ordered:only_high:forward");
        session.LastStatementMetrics.RecordsExamined.ShouldBe(1);
        await ExecuteAsync(session, "INSERT INTO bounds VALUES (4),(2)");
        (await RowsAsync(session, query)).Select(row => row[0]).ShouldBe([3, 4]);
        (await RowsAsync(session, "SELECT n FROM bounds WHERE n>=1 ORDER BY n")).Select(row => row[0]).ShouldBe([1, 2, 2, 3, 4]);
        session.LastStatementMetrics!.AccessPath.ShouldBe("scan");
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - CHECK permits UNKNOWN and rejects FALSE with a NULL bound")]
    public async Task Insert_Check_ShouldRejectOnlyFalse()
    {
        await using var engine = CreateEngine();
        var db = await engine.CreateDatabaseAsync("db");
        await using var session = await db.CreateSessionAsync();
        await ExecuteAsync(session, "CREATE TABLE bounds(n INT CHECK(n BETWEEN NULL AND 2))");
        await ExecuteAsync(session, "INSERT INTO bounds VALUES (NULL),(1),(2)");
        var error = await Should.ThrowAsync<DatabaseException>(async () => await ExecuteAsync(session, "INSERT INTO bounds VALUES (3)"));
        error.Diagnostics.Single().Code.ShouldBe("CS03038");
        (await RowsAsync(session, "SELECT n FROM bounds ORDER BY n NULLS FIRST")).Select(row => row[0]).ShouldBe([null, 1, 2]);
    }
}
