using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Sql.Schema;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Tests;

public sealed partial class SqlPlanCacheTests
{
    private static async Task<Outcome> CheckChangeAsync(SqlDatabaseSession session, string sql,
        IReadOnlyDictionary<string, object?>? parameters = null)
    {
        var hits = new List<bool>();
        session.Database.PlanCache.Planned = (_, hit) => hits.Add(hit);
        try
        {
            var actual = await ReadAsync(session, sql, parameters);
            var path = session.LastStatementMetrics!.AccessPath;
            var reference = await ReferenceAsync(session, sql, parameters);
            actual.Status.ShouldBe(DatabaseResultStatus.Success, sql);
            actual.Compare(reference);
            session.LastStatementMetrics!.AccessPath.ShouldBe(path);
            hits.ShouldBe([false], sql);
            return actual;
        }
        finally { session.Database.PlanCache.Planned = null; }
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Parameterized lookups refresh their schema and physical owner")]
    [InlineData("CREATE INDEX by_v ON t(v)")]
    [InlineData("DROP INDEX by_v ON t")]
    [InlineData("ALTER TABLE t ALTER COLUMN v SET DATA TYPE BIGINT USING CAST(v AS BIGINT)+1")]
    [InlineData("TRUNCATE t;INSERT INTO t VALUES (2,2)")]
    [InlineData("rewrite")]
    [InlineData("DROP TABLE t;CREATE TABLE t(v BIGINT,id INT);INSERT INTO t VALUES (7,4)")]
    private async Task ExecuteAsync_ParameterPublication_ShouldRebind(string change)
    {
        await using var engine = SqlDatabaseEngine.Create("cache-parameter-ddl", new());
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await ExecuteAsync(session, "CREATE TABLE t(id INT PRIMARY KEY,v INT)", "INSERT INTO t VALUES (1,1)");
        if (change.StartsWith("DROP INDEX", StringComparison.Ordinal)) { await ExecuteAsync(session, "CREATE INDEX by_v ON t(v)"); }
        const string sql = "SELECT * FROM t WHERE v>=@p";
        var args = new Dictionary<string, object?> { ["p"] = 1 };
        await WarmAsync(session, sql, args);
        if (change == "rewrite") { await database.RewriteTableAsync(database.Catalog.Tables.Single(), CancellationToken.None); }
        else { await ExecuteAsync(session, change.Split(';')); }

        var result = await CheckChangeAsync(session, sql, args);
        result.Rows.ShouldHaveSingleItem();
        if (change.StartsWith("CREATE INDEX", StringComparison.Ordinal)) { session.LastStatementMetrics!.AccessPath.ShouldBe("seek:by_v"); }
        if (change.StartsWith("DROP INDEX", StringComparison.Ordinal)) { session.LastStatementMetrics!.AccessPath.ShouldBe("scan"); }
        bool? hit = null;
        database.PlanCache.Planned = (_, reused) => hit = reused;
        args["p"] = 2;
        (await ReadAsync(session, sql, args)).Compare(await ReferenceAsync(session, sql, args));
        hit.ShouldBe(true);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Every catalog publication invalidates the warmed lookup (#1780)")]
    [InlineData("ALTER TABLE t ADD extra INT DEFAULT 7")]
    [InlineData("ALTER TABLE t DROP COLUMN v;ALTER TABLE t ADD v TEXT DEFAULT 'x'")]
    [InlineData("ALTER TABLE t ALTER COLUMN v SET DATA TYPE BIGINT USING CAST(v AS BIGINT)+1")]
    [InlineData("ALTER TABLE t ADD CONSTRAINT positive CHECK (v>0)")]
    [InlineData("ALTER TABLE t RENAME COLUMN v TO renamed")]
    [InlineData("DROP TABLE t;CREATE TABLE t(label TEXT);INSERT INTO t VALUES('new')")]
    [InlineData("CREATE SCHEMA extra")]
    [InlineData("CREATE DOMAIN positive AS INT CHECK (VALUE>0)")]
    [InlineData("CREATE SEQUENCE counter")]
    [InlineData("ALTER SEQUENCE counter RESTART WITH 20", "CREATE SEQUENCE counter")]
    [InlineData("ALTER TABLE t ALTER COLUMN g DROP EXPRESSION", "ALTER TABLE t ADD g INT GENERATED ALWAYS AS (v+1) STORED")]
    [InlineData("ALTER TABLE t ADD g INT GENERATED ALWAYS AS (v+1) VIRTUAL")]
    public async Task ExecuteAsync_CatalogChange_ShouldRebind(string change, string? extra = null)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("cache-ddl", new());
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await ExecuteAsync(session, "CREATE TABLE t(id INT PRIMARY KEY,v INT)", "INSERT INTO t VALUES(1,9)");
        if (extra is not null) { await ExecuteAsync(session, extra); }
        const string sql = "SELECT * FROM t";
        await WarmAsync(session, sql);

        // Act
        await ExecuteAsync(session, change.Split(';'));

        // Assert
        await CheckChangeAsync(session, sql);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - CREATE and DROP INDEX change the physical choice on the next call (#1780)")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ExecuteAsync_IndexChange_ShouldUseCurrentPath(bool create)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("cache-index", new());
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        const string index = "CREATE INDEX ix ON t(v)";
        const string sql = "SELECT id FROM t WHERE v=9";
        await ExecuteAsync(session, "CREATE TABLE t(id INT,v INT)", "INSERT INTO t VALUES(1,9),(2,4)");
        if (!create) { await ExecuteAsync(session, index); }
        await WarmAsync(session, sql);
        session.LastStatementMetrics!.AccessPath.ShouldBe(create ? "scan" : "seek:ix");

        // Act
        await ExecuteAsync(session, create ? index : "DROP INDEX ix ON t");

        // Assert
        await CheckChangeAsync(session, sql);
        session.LastStatementMetrics!.AccessPath.ShouldBe(create ? "seek:ix" : "scan");
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Physical owner changes invalidate even at an unchanged DDL generation (#1780)")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ExecuteAsync_StorageChange_ShouldRebind(bool truncate)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("cache-storage", new());
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await ExecuteAsync(session, "CREATE TABLE t(id INT PRIMARY KEY,v INT)", "INSERT INTO t VALUES(1,9)");
        const string sql = "SELECT * FROM t WHERE id=1";
        await WarmAsync(session, sql);
        var before = database.Catalog.BindingGeneration;

        // Act
        if (truncate) { await ExecuteAsync(session, "TRUNCATE t", "INSERT INTO t VALUES (1,20)"); }
        else { await database.RewriteTableAsync(database.Catalog.Tables.Single(), CancellationToken.None); }

        // Assert
        database.Catalog.BindingGeneration.Definition.ShouldBe(before.Definition);
        database.Catalog.BindingGeneration.Storage.ShouldBeGreaterThan(before.Storage);
        (await CheckChangeAsync(session, sql)).Rows.Single()[1].ShouldBe(truncate ? 20 : 9);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - A change in visible input counts reruns join search without DDL (#1780)")]
    public async Task ExecuteAsync_ChangedStatistics_ShouldSearchAgain()
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("cache-stats", new());
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await ExecuteAsync(session, "CREATE TABLE t(id INT PRIMARY KEY,k INT)", "INSERT INTO t VALUES (1,1)");
        const string sql = "SELECT a.id FROM t a,t b,t c WHERE a.k=b.k AND a.k=c.k ORDER BY a.id";
        await WarmAsync(session, sql);
        var before = database.Catalog.BindingGeneration;

        // Act
        await ExecuteAsync(session, "INSERT INTO t VALUES (2,1)");

        // Assert
        database.Catalog.BindingGeneration.ShouldBe(before);
        (await CheckChangeAsync(session, sql)).Rows.Count.ShouldBe(8);
        bool reused = false;
        database.PlanCache.Planned = (_, hit) => reused = hit;
        (await ReadAsync(session, sql)).Rows.Count.ShouldBe(8);
        reused.ShouldBeTrue();
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Replaced views and functions cannot seed or use a stale expansion (#1780)")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ExecuteAsync_DefinitionChange_ShouldUseNewBody(bool view)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("cache-body", new());
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await ExecuteAsync(session, "CREATE TABLE t(id INT)", "INSERT INTO t VALUES (1)",
            "CREATE FUNCTION advance(p INT) RETURNS INT RETURN p+1", "CREATE VIEW answers AS SELECT advance(id) AS n FROM t");
        const string anchor = "SELECT id FROM t";
        const string query = "SELECT n FROM answers";
        await WarmAsync(session, anchor);
        for (int i = 0; i < 2; i++) { (await ReadAsync(session, query)).Rows.Single()[0].ShouldBe(2); }

        // Act
        await ExecuteAsync(session, view ? "CREATE OR REPLACE VIEW answers AS SELECT advance(2) AS n FROM t"
            : "CREATE OR REPLACE FUNCTION advance(p INT) RETURNS INT RETURN p+2");

        // Assert
        await CheckChangeAsync(session, anchor);
        var result = await ReadAsync(session, query);
        result.Compare(await ReferenceAsync(session, query));
        result.Rows.ShouldHaveSingleItem()[0].ShouldBe(3);
        database.PlanCache.Count.ShouldBe(1);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Explicit transactions isolate staged functions, rollback and savepoints (#1780)")]
    [InlineData("ROLLBACK")]
    [InlineData("COMMIT")]
    [InlineData("ROLLBACK TO SAVEPOINT original")]
    [InlineData("RELEASE SAVEPOINT original")]
    public async Task ExecuteAsync_PrivateReplacement_ShouldNeverPublish(string finish)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("cache-transaction", new());
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var writer = await database.CreateSessionAsync(CancellationToken.None);
        await using var peer = await database.CreateSessionAsync(CancellationToken.None);
        await ExecuteAsync(writer, "CREATE TABLE t(id INT)", "INSERT INTO t VALUES(1)",
            "CREATE FUNCTION advance(p INT) RETURNS INT RETURN p+1", "CREATE VIEW answers AS SELECT advance(id) AS n FROM t");
        const string sql = "SELECT id FROM t";
        const string privateSql = "SELECT id AS private_id FROM t";
        await WarmAsync(peer, sql);
        var hits = new List<bool>();
        database.PlanCache.Planned = (_, hit) => hits.Add(hit);

        // Act
        await ExecuteAsync(writer, "BEGIN", "SAVEPOINT original");
        (await ReadAsync(writer, sql)).Compare(await ReferenceAsync(writer, sql));
        hits.ShouldBe([true]);
        hits.Clear();
        await ExecuteAsync(writer, "CREATE OR REPLACE FUNCTION advance(p INT) RETURNS INT RETURN p+2");
        await CheckBodyAsync(writer, 3);
        await CheckBodyAsync(peer, 2);
        (await ReadAsync(writer, sql)).Compare(await ReferenceAsync(writer, sql));
        (await ReadAsync(writer, privateSql)).Compare(await ReferenceAsync(writer, privateSql));
        database.PlanCache.Count.ShouldBe(1);
        (await ReadAsync(peer, sql)).Compare(await ReferenceAsync(peer, sql));
        hits.Count(h => h).ShouldBe(1);
        await ExecuteAsync(writer, finish);
        if (writer.CurrentTransaction is not null)
        {
            hits.Clear();
            (await ReadAsync(writer, sql)).Compare(await ReferenceAsync(writer, sql));
            (await ReadAsync(writer, privateSql)).Compare(await ReferenceAsync(writer, privateSql));
            hits.ShouldBeEmpty();
            database.PlanCache.Count.ShouldBe(1);
        }
        if (finish.StartsWith("ROLLBACK TO", StringComparison.Ordinal))
        {
            await CheckBodyAsync(writer, 2);
            await ExecuteAsync(writer, "COMMIT");
        }
        if (finish.StartsWith("RELEASE", StringComparison.Ordinal))
        {
            await CheckBodyAsync(writer, 3);
            await ExecuteAsync(writer, "ROLLBACK");
        }

        // Assert
        await CheckBodyAsync(peer, finish == "COMMIT" ? 3 : 2);
        await CheckChangeAsync(peer, privateSql);

        static async Task CheckBodyAsync(SqlDatabaseSession session, int expected)
        {
            const string query = "SELECT n,advance(1) FROM answers";
            var actual = await ReadAsync(session, query);
            actual.Compare(await ReferenceAsync(session, query));
            actual.Rows.Single().ShouldBe(new object?[] { expected, expected });
        }
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - A jointly migrated table has new types and ordinals (#1780)")]
    public async Task ApplySchemaAsync_JointTypeChange_ShouldReplacePlan()
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("cache-joint", new());
        var database = await engine.CreateDatabaseAsync("typed", CancellationToken.None);
        var original = SqlSchema.Create("typed", schema =>
        {
            schema.AllowDestructiveChanges();
            schema.Table<OldRow>("items", table => { table.Key(r => r.Id); table.Column(r => r.Value); });
        });
        var replacement = SqlSchema.Create("typed", schema =>
        {
            schema.AllowDestructiveChanges();
            schema.Table<NewRow>("items", table => { table.Key(r => r.Id); table.Column(r => r.Value); table.Default(r => r.Added, 3); });
        });
        await database.ApplySchemaAsync(original.Compile(), CancellationToken.None);
        const string sql = "SELECT * FROM items";
        await using (var session = await database.CreateSessionAsync(CancellationToken.None))
        {
            await ExecuteAsync(session, "INSERT INTO items VALUES (1,10)");
            await WarmAsync(session, sql);
        }

        // Act
        await database.ApplySchemaAsync(replacement.Compile(), CancellationToken.None);

        // Assert
        database.SchemaProvisioner.JointMetrics!.SelfCommits.ShouldBe(1);
        await using var reader = await database.CreateSessionAsync(CancellationToken.None);
        var actual = await CheckChangeAsync(reader, sql);
        actual.Columns[1].Type.ShouldBe(DatabaseType.Int64);
        actual.Rows.Single().ShouldBe(new object?[] { 1, 10L, 3 });
    }

    private sealed record OldRow(int Id, int Value);
    private sealed record NewRow(int Id, long Value, int Added);

    [Theory(DisplayName = "Cohesion Test [Sql] - Cache ownership follows the open database instance (#1780)")]
    [InlineData("reopen")]
    [InlineData("recreate")]
    [InlineData("peer")]
    public async Task ExecuteAsync_NewDatabase_ShouldNotSharePlans(string mode)
    {
        // Arrange
        string root = Path.Combine(Path.GetTempPath(), "sql-cache-" + Guid.NewGuid().ToString("N"));
        try
        {
            await using var engine = SqlDatabaseEngine.Create("cache-lifecycle", new() { RootPath = root });
            var original = await engine.CreateDatabaseAsync("db", CancellationToken.None);
            const string sql = "SELECT * FROM t";
            await using (var session = await original.CreateSessionAsync(CancellationToken.None))
            {
                await ExecuteAsync(session, "CREATE TABLE t(id INT)", "INSERT INTO t VALUES (1)");
                await WarmAsync(session, sql);
            }

            // Act
            if (mode == "recreate") { await engine.DropDatabaseAsync("db", CancellationToken.None); }
            if (mode == "reopen") { await original.DisposeAsync(); }
            var current = mode == "reopen" ? await engine.OpenDatabaseAsync("db", CancellationToken.None)
                : await engine.CreateDatabaseAsync(mode == "peer" ? "peer" : "db", CancellationToken.None);

            // Assert
            current.PlanCache.ShouldNotBeSameAs(original.PlanCache);
            await using var reader = await current.CreateSessionAsync(CancellationToken.None);
            if (mode != "reopen") { await ExecuteAsync(reader, "CREATE TABLE t(label TEXT)", "INSERT INTO t VALUES ('new')"); }
            var result = await CheckChangeAsync(reader, sql);
            result.Rows.Single()[0].ShouldBe(mode == "reopen" ? (object)1 : "new");
        }
        finally { if (Directory.Exists(root)) { Directory.Delete(root, true); } }
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Every probe uses its own index, binding ordinal and current visibility (#1780)")]
    public async Task ExecuteAsync_LastInputChanges_ShouldInvalidateSearch()
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("cache-mixed", new());
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await ExecuteAsync(session, "CREATE TABLE a(id INT PRIMARY KEY,k INT)", "CREATE TABLE b(k INT)",
            "CREATE TABLE c(id INT,k INT)", "CREATE INDEX z ON c(k)", "CREATE UNIQUE INDEX u ON c(id)",
            "INSERT INTO a VALUES(1,1),(2,2)", "INSERT INTO b VALUES(1)", "INSERT INTO c VALUES(3,1)");
        const string sql = "SELECT a.id,c.id FROM a,b,c WHERE a.k=b.k AND b.k=c.k ORDER BY c.id";
        await WarmAsync(session, sql);

        // Act
        await ExecuteAsync(session, "INSERT INTO c VALUES(4,1)");

        // Assert
        (await CheckChangeAsync(session, sql)).Rows.Count.ShouldBe(2);
    }
}
