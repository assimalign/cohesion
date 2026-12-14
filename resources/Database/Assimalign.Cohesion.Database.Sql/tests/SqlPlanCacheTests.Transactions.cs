using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Execution;

namespace Assimalign.Cohesion.Database.Sql.Tests;

public sealed partial class SqlPlanCacheTests
{
    [Theory(DisplayName = "Cohesion Test [Sql] - Shared plans respect transaction and savepoint visibility in both directions")]
    [InlineData("BEGIN")]
    [InlineData("BEGIN ISOLATION LEVEL REPEATABLE READ")]
    [InlineData("BEGIN ISOLATION LEVEL READ COMMITTED")]
    [InlineData("BEGIN ISOLATION LEVEL READ UNCOMMITTED")]
    private async Task ExecuteAsync_CleanTransaction_ShouldReadAndPublish(string begin)
    {
        await using var engine = SqlDatabaseEngine.Create("cache-clean", new());
        var db = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var writer = await db.CreateSessionAsync(CancellationToken.None);
        await using var peer = await db.CreateSessionAsync(CancellationToken.None);
        const string warm = "SELECT id FROM t WHERE id>=@p ORDER BY id";
        const string cold = "SELECT id AS n FROM t WHERE id>=@p ORDER BY id";
        var args = new Dictionary<string, object?> { ["p"] = 1 };
        await ExecuteAsync(peer, "CREATE TABLE t(id INT PRIMARY KEY)", "INSERT INTO t VALUES(1)");
        await WarmAsync(peer, warm, args);
        var hits = new List<bool>();
        db.PlanCache.Planned = (_, hit) => hits.Add(hit);

        await ExecuteAsync(writer, begin);
        await CheckAsync(writer, warm, 1);
        await ExecuteAsync(writer, "SAVEPOINT s", "INSERT INTO t VALUES(2)");
        await CheckAsync(writer, warm, 2);
        await CheckAsync(writer, cold, 2);
        await CheckAsync(peer, cold, 1);
        await ExecuteAsync(writer, "ROLLBACK TO SAVEPOINT s");
        await CheckAsync(writer, cold, 1);
        await ExecuteAsync(writer, "COMMIT");
        await CheckAsync(peer, warm, 1);
        hits.ShouldBe([true, true, false, true, true, true]);

        async Task CheckAsync(SqlDatabaseSession session, string sql, int rows)
        {
            var result = await ReadAsync(session, sql, args);
            result.Compare(await ReferenceAsync(session, sql, args));
            result.Rows.Count.ShouldBe(rows);
        }
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Fixed snapshots bypass a newer catalog, refreshed snapshots use current entries")]
    [InlineData("BEGIN", "TRUNCATE t", true)]
    [InlineData("BEGIN ISOLATION LEVEL REPEATABLE READ", "ALTER TABLE t ADD v INT DEFAULT 7", true)]
    [InlineData("BEGIN ISOLATION LEVEL READ COMMITTED", "TRUNCATE t", false)]
    [InlineData("BEGIN ISOLATION LEVEL READ UNCOMMITTED", "ALTER TABLE t ADD v INT DEFAULT 7", false)]
    private async Task ExecuteAsync_CatalogSnapshot_ShouldSeparateGenerations(string begin, string change, bool fixedSnapshot)
    {
        await using var engine = SqlDatabaseEngine.Create("cache-images", new());
        var db = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var reader = await db.CreateSessionAsync(CancellationToken.None);
        await using var writer = await db.CreateSessionAsync(CancellationToken.None);
        const string sql = "SELECT * FROM t WHERE id>=@p ORDER BY id";
        const string other = "SELECT * FROM t WHERE id>=@p ORDER BY id DESC";
        var args = new Dictionary<string, object?> { ["p"] = 1 };
        await ExecuteAsync(writer, "CREATE TABLE t(id INT PRIMARY KEY)", "INSERT INTO t VALUES(1)");
        await ExecuteAsync(reader, begin);
        await WarmAsync(reader, sql, args);
        var hits = new List<bool>();
        db.PlanCache.Planned = (_, hit) => hits.Add(hit);
        await ExecuteAsync(writer, change, "INSERT INTO t(id) VALUES(2)");

        // The new reader cannot consume the old plan. Try an old reader both
        // before and after a new entry exists for its text.
        var current = await CheckAsync(writer, sql);
        var old = await CheckAsync(reader, sql);
        await CheckAsync(reader, other);
        await CheckAsync(writer, other);
        await CheckAsync(writer, sql);
        if (fixedSnapshot)
        {
            hits.ShouldBe([false, false, true]);
            old.Rows.ShouldHaveSingleItem()[0].ShouldBe(1);
            if (change == "TRUNCATE t") { current.Rows.ShouldHaveSingleItem()[0].ShouldBe(2); }
        }
        else
        {
            hits.ShouldBe([false, true, false, true, true]);
            old.Compare(current);
        }
        await ExecuteAsync(reader, "ROLLBACK");
        (await CheckAsync(reader, sql)).Compare(current);
        hits[^1].ShouldBeTrue();

        async Task<Outcome> CheckAsync(SqlDatabaseSession session, string text)
        {
            var actual = await ReadAsync(session, text, args);
            actual.Status.ShouldBe(DatabaseResultStatus.Success);
            actual.Compare(await ReferenceAsync(session, text, args));
            return actual;
        }
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Refused transactional DDL cannot resume caching at a savepoint")]
    [InlineData("TRUNCATE t", "CS04066")]
    [InlineData("ALTER TABLE t ADD x INT", "CS04003")]
    private async Task ExecuteAsync_RefusedDdl_ShouldFenceUntilEnd(string ddl, string code)
    {
        await using var engine = SqlDatabaseEngine.Create("cache-fence", new());
        var db = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await db.CreateSessionAsync(CancellationToken.None);
        const string sql = "SELECT * FROM t";
        await ExecuteAsync(session, "CREATE TABLE t(id INT)", "INSERT INTO t VALUES(1)");
        await WarmAsync(session, sql);
        var hits = new List<bool>();
        db.PlanCache.Planned = (_, hit) => hits.Add(hit);
        await ExecuteAsync(session, "BEGIN", "SAVEPOINT s");
        (await ReadAsync(session, ddl)).Codes.ShouldContain(code);
        await ReadAsync(session, sql);
        await ExecuteAsync(session, "ROLLBACK TO SAVEPOINT s");
        await ReadAsync(session, sql);
        await ReadAsync(session, "SELECT id FROM t");
        db.PlanCache.Count.ShouldBe(1);
        hits.ShouldBeEmpty();
        await ExecuteAsync(session, "ROLLBACK");
        await ReadAsync(session, sql);
        hits.ShouldBe([true]);
    }
}
