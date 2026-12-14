using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Transactions;

using static Assimalign.Cohesion.Database.Sql.Tests.SqlPredicateExecutionTests;

namespace Assimalign.Cohesion.Database.Sql.Tests;

public sealed partial class SqlVirtualGenerationTests
{
    [Fact(DisplayName = "Cohesion Test [Sql] - Star reads a virtual expression between stored columns and null extends an absent input")]
    public async Task Select_Star_ShouldRespectPresenceAndPosition()
    {
        await using var engine = CreateEngine();
        var db = await engine.CreateDatabaseAsync("db");
        await using var session = await db.CreateSessionAsync();
        await ExecuteAsync(session, "CREATE TABLE t (n INT, g INT GENERATED ALWAYS AS (COALESCE(n, 6)+1), k INT)");
        await ExecuteAsync(session, "INSERT INTO t(n,k) VALUES(NULL,9)");

        (await RowsAsync(session, "SELECT * FROM t")).Single().ShouldBe(new object?[] { null, 7, 9 });
        (await RowsAsync(session, "SELECT t.* FROM (SELECT 1 AS k) p LEFT JOIN t ON p.k=t.k"))
            .Single().ShouldBe(new object?[] { null, null, null });
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - An unconstrained virtual ADD leaves every heap page intact without decoding a row")]
    public async Task AlterTable_AddVirtual_ShouldOnlyPublishMetadata()
    {
        await using var engine = CreateEngine();
        var db = await engine.CreateDatabaseAsync("db");
        await using var session = await db.CreateSessionAsync();
        await ExecuteAsync(session, "CREATE TABLE t (n INT, payload TEXT)");
        for (int i = 0; i < 4; i++)
        {
            await ExecuteAsync(session, "INSERT INTO t VALUES " + string.Join(",", Enumerable.Repeat("(0,'" + new string('a', 130) + "')", 80)));
        }
        var table = db.Catalog.Tables.Single();
        var storage = db.DataStorage;
        var pages = storage.GetOwnerPages(table.ObjectId).ToArray();
        pages.Length.ShouldBeGreaterThan(1);
        var count = storage.PageManager.PageCount;
        var contents = pages.Select(id =>
        {
            using var handle = storage.PageManager.GetPage(id);
            return handle.Page.AsBodySpan().ToArray();
        }).ToArray();
        int decoded = 0;

        SqlPlanExecutor.RowDecoded = _ => decoded++;
        try { await ExecuteAsync(session, "ALTER TABLE t ADD g INT GENERATED ALWAYS AS (12/n) VIRTUAL"); }
        finally { SqlPlanExecutor.RowDecoded = null; }

        decoded.ShouldBe(0);
        storage.PageManager.PageCount.ShouldBe(count);
        storage.GetOwnerPages(table.ObjectId).ShouldBe(pages);
        for (int i = 0; i < pages.Length; i++)
        {
            using var handle = storage.PageManager.GetPage(pages[i]);
            handle.Page.AsBodySpan().SequenceEqual(contents[i]).ShouldBeTrue();
        }
        var changed = db.Catalog.Tables.Single();
        changed.ObjectId.ShouldBe(table.ObjectId);
        var writer = new TransactionSequence(5);
        SqlRowCodec.Encode(changed, [1, "text", 12], writer).ShouldBe(SqlRowCodec.Encode(table, [1, "text"], writer));
        await RefuseAsync(session, "SELECT g FROM t", "CS02001");
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Dropped slots, absent tails and frozen ADD values survive mixed generation and reopen")]
    public async Task Reopen_MixedGeneration_ShouldKeepPhysicalPositions()
    {
        string root = Path.Combine(Path.GetTempPath(), "virtual-layout-" + Guid.NewGuid().ToString("N"));
        try
        {
            await using (var engine = SqlDatabaseEngine.Create("write", new() { RootPath = root }))
            {
                var db = await engine.CreateDatabaseAsync("db");
                await using var session = await db.CreateSessionAsync();
                await ExecuteAsync(session, "CREATE TABLE t (junk INT, id INT, g INT GENERATED ALWAYS AS (b+id), b INT, s INT GENERATED ALWAYS AS (id*5) STORED)");
                await ExecuteAsync(session, "INSERT INTO t(junk,id,b) VALUES(90,1,8)");
                await ExecuteAsync(session, "ALTER TABLE t DROP COLUMN junk");
                await ExecuteAsync(session, "ALTER TABLE t ADD n INT DEFAULT 7");
                await ExecuteAsync(session, "ALTER TABLE t ALTER n SET DEFAULT 13");
                await ExecuteAsync(session, "ALTER TABLE t ADD h INT GENERATED ALWAYS AS (n+id)");
                await ExecuteAsync(session, "INSERT INTO t(id,b) VALUES(2,30)");
                var table = db.Catalog.Tables.Single();
                var raw = SqlRowCodec.Encode(table, [2, 32, 30, 10, 13, 15], new TransactionSequence(4));
                var values = SqlRowCodec.Decode(raw, table, out _, out _, out int stored);
                stored.ShouldBe(5);
                values.ShouldBe(new object?[] { 2, null, 30, 10, 13, null });
            }
            await using (var engine = SqlDatabaseEngine.Create("read", new() { RootPath = root }))
            {
                var db = await engine.OpenDatabaseAsync("db");
                await using var session = await db.CreateSessionAsync();
                var rows = await RowsAsync(session, "SELECT * FROM t ORDER BY id");
                rows[0].ShouldBe(new object?[] { 1, 9, 8, 5, 7, 8 });
                rows[1].ShouldBe(new object?[] { 2, 32, 30, 10, 13, 15 });
                await RefuseAsync(session, "ALTER TABLE t DROP COLUMN b", "CS03056");
                await ExecuteAsync(session, "ALTER TABLE t ADD z INT DEFAULT 88");
                await ExecuteAsync(session, "ALTER TABLE t DROP COLUMN g");
                await ExecuteAsync(session, "ALTER TABLE t DROP COLUMN b");
                await ExecuteAsync(session, "ALTER TABLE t ADD u INT GENERATED ALWAYS AS (n*2) STORED");
                await ExecuteAsync(session, "UPDATE t SET n=n+1 WHERE id=1");
                await ExecuteAsync(session, "ALTER TABLE t ADD w INT GENERATED ALWAYS AS (z+id) VIRTUAL");
                await ExecuteAsync(session, "INSERT INTO t(id,z) VALUES (3,5)");
            }
            await using var reopened = SqlDatabaseEngine.Create("again", new() { RootPath = root });
            await using var reader = await (await reopened.OpenDatabaseAsync("db")).CreateSessionAsync();
            var result = await RowsAsync(reader, "SELECT * FROM t ORDER BY id");
            result[0].ShouldBe(new object?[] { 1, 5, 8, 9, 88, 16, 89 });
            result[1].ShouldBe(new object?[] { 2, 10, 13, 15, 88, 26, 90 });
            result[2].ShouldBe(new object?[] { 3, 15, 13, 16, 5, 26, 8 });
        }
        finally { if (Directory.Exists(root)) { Directory.Delete(root, true); } }
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Views, SQL functions, checks, partial predicates and generation follow renames across reopen")]
    public async Task Reopen_ViewAndFunction_ShouldFollowRenamedDependencies()
    {
        string root = Path.Combine(Path.GetTempPath(), "virtual-rename-" + Guid.NewGuid().ToString("N"));
        try
        {
            await using (var engine = SqlDatabaseEngine.Create("write", new() { RootPath = root }))
            {
                var db = await engine.CreateDatabaseAsync("db");
                await using var session = await db.CreateSessionAsync();
                await ExecuteAsync(session, "CREATE TABLE t (id INT, n INT, g INT GENERATED ALWAYS AS (t.n+1), s INT GENERATED ALWAYS AS (n*2) STORED, CONSTRAINT ck CHECK(g<10))");
                await ExecuteAsync(session, "CREATE INDEX ix ON t(n) WHERE n>0");
                await ExecuteAsync(session, "INSERT INTO t(id,n) VALUES (1,4)");
                await ExecuteAsync(session, "CREATE VIEW v AS SELECT * FROM t");
                await ExecuteAsync(session, "CREATE VIEW merged AS SELECT g FROM t JOIN (SELECT 5 AS g UNION SELECT 7 AS g) r USING(g)");
                await ExecuteAsync(session, "CREATE VIEW named AS SELECT src.g, 't.g' AS label FROM t AS src WHERE src.g>0");
                await ExecuteAsync(session, "CREATE FUNCTION lookup_g(p INT) RETURNS INT STABLE RETURN (SELECT g FROM t WHERE id=p)");
                await ExecuteAsync(session, "CREATE FUNCTION read_g(p INT) RETURNS SETOF INT LANGUAGE SQL STABLE BEGIN ATOMIC SELECT g FROM t WHERE id=p; END");
                await VerifyAsync(session, 4);
                await ExecuteAsync(session, "ALTER TABLE t RENAME COLUMN n TO amount");
                await ExecuteAsync(session, "ALTER TABLE t RENAME COLUMN g TO computed");
                await ExecuteAsync(session, "ALTER TABLE t RENAME TO renamed");
                await VerifyAsync(session, 4);
            }
            await using var reopened = SqlDatabaseEngine.Create("read", new() { RootPath = root });
            var database = await reopened.OpenDatabaseAsync("db");
            await using var reader = await database.CreateSessionAsync();
            await VerifyAsync(reader, 4);
            var computed = database.Catalog.Tables.Single().FindColumn("computed")!;
            computed.IsVirtual.ShouldBeTrue();
            var metadata = await RowsAsync(reader, "SELECT is_generated,generation_expression,column_default FROM information_schema.columns " +
                "WHERE table_name='renamed' AND column_name='computed'");
            metadata.Single().ShouldBe(new object?[] { "ALWAYS", computed.GenerationExpression, null });
            await RefuseAsync(reader, "UPDATE renamed SET amount=12", "CS03038");
            await ExecuteAsync(reader, "UPDATE renamed SET amount=6");
            await VerifyAsync(reader, 6);
            (await RowsAsync(reader, "SELECT computed FROM renamed WHERE amount=6")).Single()[0].ShouldBe(7);
            await RefuseAsync(reader, "ALTER TABLE renamed DROP COLUMN computed", "CS03302");
            await ExecuteAsync(reader, "DROP VIEW v");
            await ExecuteAsync(reader, "DROP VIEW merged");
            await ExecuteAsync(reader, "DROP VIEW named");
            await RefuseAsync(reader, "ALTER TABLE renamed DROP COLUMN computed", "CS03302");
            await ExecuteAsync(reader, "DROP FUNCTION lookup_g(INT)");
            await ExecuteAsync(reader, "DROP FUNCTION read_g(INT)");
            await RefuseAsync(reader, "ALTER TABLE renamed DROP COLUMN computed", "CS05060");
            await ExecuteAsync(reader, "ALTER TABLE renamed DROP CONSTRAINT ck");
            await ExecuteAsync(reader, "ALTER TABLE renamed DROP COLUMN computed");
        }
        finally { if (Directory.Exists(root)) { Directory.Delete(root, true); } }

        static async Task VerifyAsync(SqlDatabaseSession session, int n)
        {
            (await RowsAsync(session, "SELECT id,n,g,s FROM v")).Single().ShouldBe(new object?[] { 1, n, n+1, n*2 });
            (await RowsAsync(session, "SELECT g,label FROM named")).Single().ShouldBe(new object?[] { n+1, "t.g" });
            (await RowsAsync(session, "SELECT g FROM merged")).Single()[0].ShouldBe(n+1);
            (await RowsAsync(session, "SELECT lookup_g(1)")).Single()[0].ShouldBe(n+1);
            (await RowsAsync(session, "SELECT * FROM read_g(1)")).Single()[0].ShouldBe(n+1);
        }
    }
}
