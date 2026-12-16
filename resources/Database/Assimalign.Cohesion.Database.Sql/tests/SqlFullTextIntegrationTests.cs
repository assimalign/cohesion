using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Indexing;
using Assimalign.Cohesion.Database.Sql.Tests.TestObjects;
using Assimalign.Cohesion.Database.Transactions;

using static Assimalign.Cohesion.Database.Sql.Tests.SqlPredicateExecutionTests;

namespace Assimalign.Cohesion.Database.Sql.Tests;

public sealed class SqlFullTextIntegrationTests
{
    private const string create = "CREATE INDEX words ON t USING FULLTEXT(body)";
    private const string search = "SELECT id FROM t WHERE to_tsvector(body) @@ to_tsquery('cat') ORDER BY id";

    [Fact(DisplayName = "Cohesion Test [Sql] - Full-text searches see own changes, savepoints and pinned readers")]
    public async Task ExecuteAsync_ConcurrentSessions_ShouldRespectSnapshots()
    {
        await using var engine = CreateEngine();
        var db = await engine.CreateDatabaseAsync("snapshot", CancellationToken.None);
        await using var writer = await db.CreateSessionAsync(CancellationToken.None);
        await using var reader = await db.CreateSessionAsync(CancellationToken.None);
        await ExecuteAsync(writer, "CREATE TABLE t(id INT,body TEXT)");
        await ExecuteAsync(writer, "INSERT INTO t VALUES(1,'cat'),(2,'dog')");
        await ExecuteAsync(writer, create);

        await using var pin = await reader.BeginTransactionAsync(IsolationLevel.Snapshot, CancellationToken.None);
        await ExecuteAsync(writer, "BEGIN");
        await ExecuteAsync(writer, "UPDATE t SET body='cat' WHERE id=2");
        await ExecuteAsync(writer, "SAVEPOINT mark");
        await ExecuteAsync(writer, "DELETE FROM t WHERE id=1");
        (await RowsAsync(writer, search)).Single()[0].ShouldBe(2);
        (await RowsAsync(reader, search)).Single()[0].ShouldBe(1);
        reader.LastStatementMetrics!.AccessPath.ShouldBe("fulltext:words");
        await ExecuteAsync(writer, "ROLLBACK TO mark");
        (await RowsAsync(writer, search)).Count.ShouldBe(2);
        await ExecuteAsync(writer, "COMMIT");
        (await RowsAsync(reader, search)).Single()[0].ShouldBe(1);
        await pin.CommitAsync(CancellationToken.None);
        (await RowsAsync(reader, search)).Count.ShouldBe(2);
        await ExecuteAsync(writer, "BEGIN");
        await ExecuteAsync(writer, "UPDATE t SET body=NULL");
        (await RowsAsync(writer, search)).ShouldBeEmpty();
        await ExecuteAsync(writer, "ROLLBACK");
        (await RowsAsync(writer, search)).Count.ShouldBe(2);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - A reader opened before index creation can still see historical matches")]
    public async Task ExecuteAsync_OlderSnapshot_ShouldIgnoreNewIndex()
    {
        await using var engine = CreateEngine();
        var db = await engine.CreateDatabaseAsync("history", CancellationToken.None);
        await using var writer = await db.CreateSessionAsync(CancellationToken.None);
        await using var reader = await db.CreateSessionAsync(CancellationToken.None);
        await ExecuteAsync(writer, "CREATE TABLE t(id INT,body TEXT)");
        await ExecuteAsync(writer, "INSERT INTO t VALUES(1,'cat')");
        await using var pin = await reader.BeginTransactionAsync(IsolationLevel.Snapshot, CancellationToken.None);
        await ExecuteAsync(writer, "UPDATE t SET body='dog'");
        await ExecuteAsync(writer, create);
        (await RowsAsync(reader, search)).Single()[0].ShouldBe(1);
        reader.LastStatementMetrics!.AccessPath.ShouldBe("scan");
        await pin.CommitAsync(CancellationToken.None);
        (await RowsAsync(reader, search)).ShouldBeEmpty();
        reader.LastStatementMetrics!.AccessPath.ShouldBe("fulltext:words");
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Old physical postings leave on update and delete, including MERGE")]
    public async Task ExecuteAsync_ChangedRows_ShouldRemovePreviousPostings()
    {
        await using var engine = CreateEngine();
        var db = await engine.CreateDatabaseAsync("edits", CancellationToken.None);
        await using var session = await db.CreateSessionAsync(CancellationToken.None);
        await ExecuteAsync(session, "CREATE TABLE t(id INT PRIMARY KEY,body TEXT)");
        await ExecuteAsync(session, create);
        await ExecuteAsync(session, "INSERT INTO t VALUES(1,'cat')");
        await Check("cat", 1);
        await ExecuteAsync(session, "UPDATE t SET body='dog'");
        await Check("cat", 0);
        await Check("dog", 1);
        await ExecuteAsync(session, "MERGE INTO t USING (SELECT 1 AS id) s ON t.id=s.id WHEN MATCHED THEN UPDATE SET body='cat'");
        await Check("dog", 0);
        await Check("cat", 1);
        await ExecuteAsync(session, "DELETE FROM t");
        await Check("cat", 0);
        await ExecuteAsync(session, "MERGE INTO t USING (SELECT 2 AS id) s ON t.id=s.id WHEN NOT MATCHED THEN INSERT (id,body) VALUES(s.id,'cat')");
        await Check("cat", 1);
        await ExecuteAsync(session, "MERGE INTO t USING (SELECT 2 AS id) s ON t.id=s.id WHEN MATCHED THEN DELETE");
        await Check("cat", 0);
        await Refuse(session, "INSERT INTO t VALUES (1,'cat'),(2,'" + new string('a', 1025) + "')", "CS05110");
        await Check("cat", 0);
        (await RowsAsync(session, "SELECT id FROM t")).ShouldBeEmpty();

        async Task Check(string term, int expected)
        {
            db.IndexManager.TryGetPosting(db.Catalog.Tables.Single().ObjectId, "words", out var posting).ShouldBeTrue();
            await using var transaction = await session.BeginTransactionAsync(IsolationLevel.Snapshot, CancellationToken.None);
            await using var scan = posting.OpenCursor(transaction.Context.Snapshot, PostingTerm.EncodeKey(term));
            int count = 0;
            while (await scan.MoveNextAsync(CancellationToken.None)) { count++; }
            count.ShouldBe(expected);
            (await RowsAsync(session, search.Replace("cat", term))).Count.ShouldBe(expected);
            await transaction.CommitAsync(CancellationToken.None);
        }
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Cascades, SET NULL, multiple columns and rewrites maintain exact matches")]
    public async Task ExecuteAsync_ReferencesAndRewrites_ShouldRebuildOrPreserveIndex()
    {
        await using var engine = CreateEngine();
        var db = await engine.CreateDatabaseAsync("rewrite", CancellationToken.None);
        await using var session = await db.CreateSessionAsync(CancellationToken.None);
        await ExecuteAsync(session, "CREATE TABLE p(k TEXT PRIMARY KEY)");
        await ExecuteAsync(session, "CREATE TABLE t(id INT,body TEXT REFERENCES p(k) ON UPDATE CASCADE ON DELETE SET NULL,title TEXT)");
        await ExecuteAsync(session, "INSERT INTO p VALUES('cats'),('dog')");
        await ExecuteAsync(session, "INSERT INTO t VALUES(1,'cats','dog'),(2,'dog','cat')");
        await ExecuteAsync(session, "CREATE INDEX words ON t USING FULLTEXT(body,title)");
        (await RowsAsync(session, search)).Single()[0].ShouldBe(1);
        (await RowsAsync(session, search.Replace("body", "title"))).Single()[0].ShouldBe(2);
        session.LastStatementMetrics!.AccessPath.ShouldBe("fulltext:words");
        await ExecuteAsync(session, "UPDATE p SET k='cat' WHERE k='dog'");
        (await RowsAsync(session, search)).Count.ShouldBe(2);
        await ExecuteAsync(session, "DELETE FROM p WHERE k='cats'");
        (await RowsAsync(session, search)).Single()[0].ShouldBe(2);
        await ExecuteAsync(session, "ALTER TABLE t ADD COLUMN extra INT");
        await ExecuteAsync(session, "ALTER TABLE t DROP COLUMN extra");
        await ExecuteAsync(session, "ALTER TABLE t RENAME COLUMN title TO caption");
        await ExecuteAsync(session, "ALTER TABLE t ALTER COLUMN caption TYPE VARCHAR(40)");
        await Refuse(session, "ALTER TABLE t ALTER COLUMN caption TYPE INT USING CAST(1 AS INT)", "CS05103");
        await Refuse(session, "ALTER TABLE t DROP COLUMN caption", "CS03056");
        (await RowsAsync(session, search.Replace("body", "caption"))).Single()[0].ShouldBe(2);
        session.LastStatementMetrics!.AccessPath.ShouldBe("fulltext:words");
        await ExecuteAsync(session, "TRUNCATE TABLE t");
        (await RowsAsync(session, search)).ShouldBeEmpty();
        await ExecuteAsync(session, "INSERT INTO t VALUES(4,'cat',NULL)");
        (await RowsAsync(session, search)).Single()[0].ShouldBe(4);
        session.LastStatementMetrics!.AccessPath.ShouldBe("fulltext:words");
        await ExecuteAsync(session, "CREATE TABLE child(id INT,body TEXT REFERENCES p(k) ON DELETE CASCADE)");
        await ExecuteAsync(session, "CREATE INDEX sibling ON child USING FULLTEXT(body)");
        await ExecuteAsync(session, "INSERT INTO child VALUES (1,'cat')");
        await ExecuteAsync(session, "DELETE FROM p");
        (await RowsAsync(session, search.Replace("FROM t ", "FROM child "))).ShouldBeEmpty();
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Full-text scripts own their indexes and preserve views and functions on reopen")]
    public async Task OpenDatabaseAsync_DeclaredSearch_ShouldKeepOwnershipAndExpressions()
    {
        var storage = new CrashCaptureSqlStorageStrategy();
        var builder = SqlDatabaseEngine.CreateBuilder("script");
        builder.Options.StorageStrategy = storage;
        builder.AddDatabase("db", database => database.Script("search", "CREATE TABLE t(id INT,body TEXT); " +
            "INSERT INTO t VALUES(1,'cats'); " + create + "; " +
            "CREATE FUNCTION matches_cat(x TEXT) RETURNS BOOLEAN IMMUTABLE RETURN to_tsvector(x) @@ 'cat'::tsquery; " +
            "CREATE VIEW found AS SELECT id,to_tsvector(body) AS v FROM t WHERE to_tsvector(body) @@ (tsquery 'cat' || tsquery 'dog')"));
        await using (var first = await builder.BuildAsync(CancellationToken.None)) { }
        await using var engine = SqlDatabaseEngine.Create("stored", new() { StorageStrategy = storage.CaptureDurableImages() });
        var db = await engine.OpenDatabaseAsync("db", CancellationToken.None);
        await using var session = await db.CreateSessionAsync(CancellationToken.None);
        await Refuse(session, "DROP INDEX words ON t", "CS03066");
        (await RowsAsync(session, "SELECT matches_cat('cats')")).Single()[0].ShouldBe(true);
        (await RowsAsync(session, "SELECT v FROM found")).Single()[0].ShouldBe("'cat':1");
        (await RowsAsync(session, "SELECT ts_rank(v,tsquery 'cat') FROM found WHERE tsquery 'cat' @@ v")).Count.ShouldBe(1);
        foreach (string schema in new[] { "information_schema", "cohesion_schema" })
        {
            (await RowsAsync(session, $"SELECT direction FROM {schema}.indexes WHERE index_name='words'")).Single()[0].ShouldBe("FULLTEXT (english)");
        }
        (await RowsAsync(session, "SELECT return_type FROM cohesion_schema.functions WHERE function_name='TO_TSQUERY'"))
            .Select(row => row[0]).ShouldBe(new object?[] { "TSQUERY", "TSQUERY" });
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Unsupported search definitions and value limits have stable diagnostics")]
    public async Task ExecuteAsync_SearchLimits_ShouldRefuseExcessAndKeepCompleteAnswers()
    {
        await using var engine = CreateEngine();
        var db = await engine.CreateDatabaseAsync("limits", CancellationToken.None);
        await using var session = await db.CreateSessionAsync(CancellationToken.None);
        await ExecuteAsync(session, "CREATE TABLE t(id INT,body TEXT)");
        await Refuse(session, "CREATE TABLE illegal AS SELECT to_tsvector(body) AS v FROM t", "CS05100");
        await Refuse(session, create.Replace("(body)", "(id)"), "CS05103");
        await Refuse(session, create + " WITH (config='invalid')", "CS05101");
        await Refuse(session, create.Replace("words", new string('w', 8300)), "CS05042");
        await Refuse(session, "SELECT to_tsvector(body,'cat') FROM t", "CS05102");
        await Refuse(session, "SELECT '" + new string('q', 2047) + "'::tsquery", "CS05106");
        await Refuse(session, "SELECT '" + new string('!', 4097) + "x'::tsquery", "CS05107");
        await ExecuteAsync(session, create);
        await ExecuteAsync(session, $"INSERT INTO t VALUES(1,'{new string('q', 1024)}')");
        await Refuse(session, $"INSERT INTO t VALUES(2,'{new string('q', 1025)}')", "CS05110");
        await ExecuteAsync(session, "INSERT INTO t VALUES " + string.Join(',', Enumerable.Range(2, 129).Select(i => $"({i},'seed{i}')")));
        (await RowsAsync(session, search.Replace("cat", "seed:*"))).Count.ShouldBe(129);
        session.LastStatementMetrics!.AccessPath.ShouldBe("scan");
        (await RowsAsync(session, search.Replace("cat", "!dog"))).Count.ShouldBe(130);
        (await RowsAsync(session, search.Replace("ORDER BY", "OR id=2 ORDER BY"))).Single()[0].ShouldBe(2);
        (await RowsAsync(session, search.Replace("WHERE", "WHERE NOT (").Replace("ORDER BY", ") ORDER BY"))).Count.ShouldBe(130);
        string[] names = Enumerable.Range(1, 33).Select(i => "c" + i).ToArray();
        await ExecuteAsync(session, "CREATE TABLE many(" + string.Join(',', names.Select(name => name + " TEXT")) + ")");
        await Refuse(session, "CREATE INDEX ix ON many USING FULLTEXT(" + string.Join(',', names) + ")", "CS05103");
        await ExecuteAsync(session, "CREATE INDEX ix ON many USING FULLTEXT(" + string.Join(',', names.Take(32)) + ")");
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Text search boundaries distinguish raw tokens, positions and UTF-8 keys")]
    public async Task ExecuteAsync_ValueBounds_ShouldRetainOnlyRepresentablePositions()
    {
        await using var engine = CreateEngine();
        var db = await engine.CreateDatabaseAsync("bounds", CancellationToken.None);
        await using var session = await db.CreateSessionAsync(CancellationToken.None);
        string token = new string('q', 2046);
        (await RowsAsync(session, $"SELECT '{token}'::tsquery")).Single()[0].ShouldBe($"'{token}'");
        (await RowsAsync(session, $"SELECT to_tsvector('simple','{token}q x')")).Single()[0].ShouldBe("'x':1");
        string positions = string.Join(',', Enumerable.Range(1, 257));
        (await RowsAsync(session, $"SELECT 'x:{positions} y:17000'::tsvector")).Single()[0]
            .ShouldBe("'x':" + string.Join(',', Enumerable.Range(1, 256)) + " 'y':16383");
        string nested = new string('(', 4096) + "x" + new string(')', 4096);
        (await RowsAsync(session, $"SELECT '{nested}'::tsquery")).Single()[0].ShouldBe("'x'");
        string operands = string.Join(" | ", Enumerable.Repeat(token, 514));
        await Refuse(session, $"SELECT '{operands}'::tsquery", "CS05106");

        await ExecuteAsync(session, "CREATE TABLE t(id INT,body TEXT)");
        string longText = string.Concat(Enumerable.Repeat("cat ", 900));
        string max = new string('é', 512);
        await ExecuteAsync(session, $"INSERT INTO t VALUES(1,'{longText}'),(2,'{max}')");
        await ExecuteAsync(session, create + " WITH(config='simple')");
        var result = (await RowsAsync(session, "SELECT to_tsvector('simple',body) FROM t WHERE to_tsvector('simple',body) @@ tsquery 'cat'")).Single();
        result[0].ShouldBe("'cat':" + string.Join(',', Enumerable.Range(1, 255)));
        session.LastStatementMetrics!.AccessPath.ShouldBe("fulltext:words");
        await Refuse(session, $"UPDATE t SET body='{max}q' WHERE id=2", "CS05110");
        (await RowsAsync(session, $"SELECT id FROM t WHERE to_tsvector('simple',body) @@ tsquery '{max}'")).Single()[0].ShouldBe(2);
        (await RowsAsync(session, $"SELECT id FROM t WHERE to_tsvector('simple',body) @@ tsquery '{token}'")).ShouldBeEmpty();
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Full-text build respects the SQL memory grant")]
    public async Task ExecuteAsync_InsufficientGrant_ShouldLeaveNoIndex()
    {
        await using var engine = SqlDatabaseEngine.Create("limited", new() { StatementMemoryBudget = 32768 });
        var db = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await db.CreateSessionAsync(CancellationToken.None);
        await ExecuteAsync(session, "CREATE TABLE t(id INT,body TEXT)");
        await ExecuteAsync(session, "INSERT INTO t VALUES (1,'cat')");
        await Refuse(session, create, "CS05067");
        db.Catalog.GetIndexRegistrations().ShouldBeEmpty();
        (await RowsAsync(session, search)).Count.ShouldBe(1);
    }

    private static async Task Refuse(SqlDatabaseSession session, string sql, string code)
    {
        var failure = await Should.ThrowAsync<DatabaseException>(() => ExecuteAsync(session, sql));
        failure.Diagnostics.ShouldContain(d => d.Code == code, failure.Message);
    }
}
