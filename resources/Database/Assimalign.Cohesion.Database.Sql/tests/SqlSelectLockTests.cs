using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Sql.Tests;

public sealed class SqlSelectLockTests
{
    [Theory(DisplayName = "Cohesion Test [Sql] - LockRows rejects unsupported shapes before requesting even table intent")]
    [InlineData("SELECT DISTINCT id FROM t FOR UPDATE", "CS01082")]
    [InlineData("SELECT id FROM t GROUP BY id FOR UPDATE", "CS01083")]
    [InlineData("SELECT 1 FROM t HAVING TRUE FOR UPDATE", "CS01084")]
    [InlineData("SELECT COUNT(*) FROM t FOR UPDATE", "CS01085")]
    [InlineData("SELECT 1 FROM t ORDER BY SUM(id) FOR SHARE", "CS01085")]
    [InlineData("SELECT ROW_NUMBER() OVER (ORDER BY id) FROM t FOR UPDATE", "CS01086")]
    [InlineData("SELECT generate_series(1, id) FROM t FOR SHARE", "CS01087")]
    [InlineData("SELECT generate_series(1,2) FROM t FOR UPDATE", "CS01087")]
    [InlineData("SELECT unnest(id) FROM t FOR UPDATE", "CS01087")]
    [InlineData("SELECT * FROM INFORMATION_SCHEMA.TABLES FOR UPDATE", "CS01088")]
    [InlineData("SELECT * FROM v FOR SHARE", "CS01089")]
    [InlineData("SELECT * FROM (SELECT * FROM t) d FOR UPDATE OF d", "CS01090")]
    [InlineData("WITH c AS (SELECT id FROM t) SELECT * FROM c FOR SHARE", "CS01090")]
    [InlineData("SELECT g FROM generate_series(1,3) AS g FOR UPDATE", "CS01090")]
    [InlineData("SELECT t.id, g FROM t, generate_series(1,2) AS g ORDER BY 1,2 FOR UPDATE", "CS01090")]
    [InlineData("SELECT t.id, g FROM t, generate_series(1,2) AS g ORDER BY 1,2 FOR UPDATE OF g", "CS01090")]
    [InlineData("SELECT t.id, g FROM t, generate_series(1,2) AS g FOR UPDATE", "CS01090")]
    [InlineData("SELECT t.id, g FROM t, generate_series(1,2) AS g FOR UPDATE OF g", "CS01090")]
    [InlineData("SELECT t.id FROM t, generate_series(1,2) AS g FOR UPDATE", "CS01090")]
    [InlineData("SELECT t.id FROM t, generate_series(1,2) AS g FOR UPDATE OF g", "CS01090")]
    [InlineData("SELECT t.id FROM t, LATERAL generate_series(1, t.id) AS g FOR UPDATE", "CS01090")]
    [InlineData("SELECT t.id FROM t, LATERAL generate_series(1, t.id) AS g FOR UPDATE OF g", "CS01090")]
    [InlineData("SELECT t.id, x FROM t, (VALUES (1),(2)) AS v(x) FOR UPDATE", "CS01090")]
    [InlineData("SELECT t.id, x FROM t, (VALUES (1),(2)) AS v(x) FOR UPDATE OF v", "CS01090")]
    [InlineData("SELECT t.id FROM t JOIN f() AS q ON q.id = t.id FOR UPDATE", "CS01090")]
    [InlineData("SELECT t.id FROM t JOIN f() AS q ON q.id = t.id FOR UPDATE OF q", "CS01090")]
    [InlineData("SELECT * FROM t LEFT JOIN u ON t.id=u.id FOR UPDATE", "CS01091")]
    [InlineData("SELECT * FROM t RIGHT JOIN u ON t.id=u.id FOR SHARE OF t", "CS01091")]
    [InlineData("SELECT * FROM t FULL JOIN u ON t.id=u.id FOR UPDATE OF u", "CS01091")]
    [InlineData("SELECT * FROM t RIGHT JOIN u ON t.id=u.id WHERE t.id=1 FOR UPDATE OF t", "CS01091")]
    [InlineData("SELECT * FROM t FULL JOIN u ON t.id=u.id WHERE u.id=1 FOR UPDATE OF u", "CS01091")]
    [InlineData("SELECT * FROM t x CROSS JOIN (t FULL JOIN u ON t.id=u.id) FOR UPDATE OF u", "CS01091")]
    [InlineData("SELECT t.id FROM t LEFT JOIN u ON t.id=u.id WHERE u.id=1 FOR UPDATE OF u", "CS01091")]
    [InlineData("SELECT * FROM t LEFT JOIN (u JOIN t x ON u.id=x.id) ON t.id=u.id FOR UPDATE OF x", "CS01091")]
    [InlineData("SELECT * FROM t x FOR UPDATE OF t", "CS01092")]
    [InlineData("SELECT * FROM t FOR UPDATE OF t, absent", "CS01092")]
    [InlineData("SELECT 1 FOR UPDATE", "CS01092")]
    [InlineData("SELECT * FROM t FOR UPDATE FOR SHARE", "CS01080")]
    [InlineData("SELECT * FROM t UNION SELECT * FROM u FOR UPDATE", "CS01081")]
    [InlineData("SELECT * FROM (SELECT * FROM t FOR SHARE) d", "CS01079")]
    [InlineData("SELECT * FROM t FOR KEY SHARE", "CK00001")]
    [InlineData("SELECT * FROM t FOR NO KEY UPDATE", "CK00001")]
    public async Task ExecuteAsync_InvalidShape_ShouldRefuseBeforeTableAdmission(string sql, string code)
    {
        var token = CancellationToken.None;
        await using var engine = SqlDatabaseEngine.Create("lock-shapes", new());
        var database = await engine.CreateDatabaseAsync("db", token);
        await using var session = await database.CreateSessionAsync(token);
        await SetupAsync(session, token);
        await session.ExecuteAsync("CREATE VIEW v AS SELECT id FROM t", cancellationToken: token);
        await session.ExecuteAsync("CREATE FUNCTION f() RETURNS TABLE (id INT) BEGIN ATOMIC SELECT id FROM t; END",
            cancellationToken: token);
        await using var transaction = await session.BeginTransactionAsync(token);
        var manager = database.Coordinator.LockManager;
        var probe = new TransactionSequence(ulong.MaxValue - 2);
        try
        {
            foreach (string name in new[] { "t", "u" })
            {
                database.Catalog.TryGetTable("dbo", name, out var table).ShouldBeTrue();
                manager.TryAcquire(probe, LockResource.Object(table.ObjectId), LockMode.Exclusive).ShouldBeTrue();
            }
            using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var failure = await Should.ThrowAsync<DatabaseException>(async () =>
                await session.ExecuteAsync(sql, cancellationToken: guard.Token));
            failure.Diagnostics.ShouldContain(item => item.Code == code);
        }
        finally { manager.ReleaseAll(probe); }
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - LockRows retains only selected binding identities through ordering and joins")]
    [InlineData("SELECT a.id FROM t a JOIN u b ON a.id=b.id WHERE a.id>1 ORDER BY 1 LIMIT 1 FOR UPDATE", 2, 2, 2)]
    [InlineData("SELECT a.id FROM t a JOIN u b USING (id) ORDER BY a.id LIMIT 1 OFFSET 1 FOR UPDATE OF a, b", 2, 2, 2)]
    [InlineData("SELECT a.id FROM t a LEFT JOIN u b ON a.id=b.id ORDER BY a.id DESC LIMIT 1 FOR UPDATE OF a", 3, 3, 0)]
    [InlineData("SELECT b.id FROM t a RIGHT JOIN u b ON a.id=b.id WHERE b.id=2 FOR UPDATE OF b", 2, 0, 2)]
    [InlineData("SELECT x.id FROM t a JOIN t x ON a.id=x.id+1 WHERE a.id=3 FOR UPDATE OF x", 2, 2, 0)]
    [InlineData("SELECT d.id FROM t JOIN (SELECT id FROM u) d ON d.id=t.id WHERE t.id=1 FOR UPDATE OF t", 1, 1, 0)]
    [InlineData("SELECT a.id FROM t a WHERE EXISTS (SELECT 1 FROM u WHERE u.id=a.id) ORDER BY a.id LIMIT 1 FOR UPDATE", 1, 1, 0)]
    [InlineData("SELECT 42 FROM t WHERE id=2 FOR UPDATE", 42, 2, 0)]
    [InlineData("WITH c AS (SELECT id FROM u) SELECT t.id FROM t JOIN c ON t.id=c.id WHERE t.id=2 FOR UPDATE OF t", 2, 2, 0)]
    [InlineData("WITH RECURSIVE r(n) AS (SELECT 1 UNION ALL SELECT n+1 FROM r WHERE n<2) SELECT t.id FROM t JOIN r ON r.n=t.id WHERE t.id=2 FOR UPDATE OF t", 2, 2, 0)]
    [InlineData("SELECT id AS x FROM t ORDER BY x DESC LIMIT 1 OFFSET 1 FOR UPDATE", 2, 2, 0)]
    public async Task ExecuteAsync_LockedBindings_ShouldNamePhysicalRows(string sql, int result, int left, int right)
    {
        var token = CancellationToken.None;
        await using var engine = SqlDatabaseEngine.Create("lock-targets", new());
        var database = await engine.CreateDatabaseAsync("db", token);
        await using var session = await database.CreateSessionAsync(token);
        await SetupAsync(session, token);
        await using var transaction = await session.BeginTransactionAsync(token);
        await using var rows = (DatabaseResultSet)await session.ExecuteAsync(sql, cancellationToken: token);
        var values = new List<int>();
        await foreach (var row in rows.GetRowsAsync(token)) { values.Add(Convert.ToInt32(row.GetValue(0))); }
        values.ShouldBe([result]);
        AssertRows(database, "t", left);
        AssertRows(database, "u", right);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - EXPLAIN describes locking and only ANALYZE actually takes locks")]
    [InlineData("", "FOR UPDATE OF t NOWAIT", 0)]
    [InlineData("ANALYZE ", "FOR SHARE OF t SKIP LOCKED", 2)]
    public async Task ExecuteAsync_Explain_ShouldShowLockRows(string analyze, string clause, int locked)
    {
        var token = CancellationToken.None;
        await using var engine = SqlDatabaseEngine.Create("lock-explain", new());
        var database = await engine.CreateDatabaseAsync("db", token);
        await using var session = await database.CreateSessionAsync(token);
        await SetupAsync(session, token);
        await using var transaction = await session.BeginTransactionAsync(token);
        await using var result = (DatabaseResultSet)await session.ExecuteAsync(
            $"EXPLAIN {analyze}SELECT id FROM t WHERE id=2 {clause}", cancellationToken: token);
        var operators = new List<string>();
        await foreach (var row in result.GetRowsAsync(token))
        {
            operators.Add(row.GetString(2)!);
            if (operators.Count == 1) { row.GetString(5).ShouldBe(clause); }
        }
        operators.ShouldBe(["LockRows", "Select", "IndexSeek"]);
        AssertRows(database, "t", locked);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Volatile output is evaluated only for a returned candidate")]
    public async Task ExecuteAsync_FilteredVolatileOutput_ShouldAdvanceOnce()
    {
        var token = CancellationToken.None;
        await using var engine = SqlDatabaseEngine.Create("lock-sequence", new());
        var database = await engine.CreateDatabaseAsync("db", token);
        await using var session = await database.CreateSessionAsync(token);
        await SetupAsync(session, token);
        await session.ExecuteAsync("CREATE SEQUENCE s", cancellationToken: token);
        await using var transaction = await session.BeginTransactionAsync(token);
        await using var result = (DatabaseResultSet)await session.ExecuteAsync(
            "SELECT nextval('s'), id FROM t ORDER BY id+1 DESC LIMIT 1 FOR UPDATE SKIP LOCKED", cancellationToken: token);
        var values = new List<long>();
        await foreach (var row in result.GetRowsAsync(token)) { values.Add(Convert.ToInt64(row.GetValue(0))); }
        values.ShouldBe([1L]);
        await using var next = (DatabaseResultSet)await session.ExecuteAsync("SELECT nextval('s')", cancellationToken: token);
        await foreach (var row in next.GetRowsAsync(token)) { values.Add(Convert.ToInt64(row.GetValue(0))); }
        values.ShouldBe([1L, 2L]);
        AssertRows(database, "t", 3);
        await using var ordered = (DatabaseResultSet)await session.ExecuteAsync(
            "SELECT NEXT VALUE FOR s AS x, NEXT VALUE FOR s AS y FROM t WHERE id=3 ORDER BY x FOR UPDATE", cancellationToken: token);
        await foreach (var row in ordered.GetRowsAsync(token))
        {
            values.Add(Convert.ToInt64(row.GetValue(0)));
            values.Add(Convert.ToInt64(row.GetValue(1)));
        }
        values.ShouldBe([1L, 2L, 3L, 3L]);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Late projection failures undo grants and release statement memory")]
    [InlineData("10 / (id-2)")]
    [InlineData("RPAD('x', 65536, 'x')")]
    public async Task ExecuteAsync_FailedProjection_ShouldRestoreGrantsAndBudget(string expression)
    {
        var token = CancellationToken.None;
        await using var engine = SqlDatabaseEngine.Create("lock-budget", new() { StatementMemoryBudget = 32768 });
        var database = await engine.CreateDatabaseAsync("db", token);
        await using var session = await database.CreateSessionAsync(token);
        await SetupAsync(session, token);
        await using var transaction = await session.BeginTransactionAsync(token);
        var failure = await Should.ThrowAsync<DatabaseException>(async () => await session.ExecuteAsync(
            $"SELECT {expression} FROM t ORDER BY id FOR UPDATE", cancellationToken: token));
        if (expression.StartsWith("RPAD", StringComparison.Ordinal))
        { failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS05067"); }
        session.LastStatementMetrics!.PlainSelectMemoryBytes.ShouldBe(0);
        session.LastStatementMetrics.HashMemoryBytes.ShouldBe(0);
        AssertRows(database, "t", 0);
        database.Catalog.TryGetTable("dbo", "t", out var table).ShouldBeTrue();
        Probe(database, LockResource.Object(table.ObjectId), LockMode.Exclusive).ShouldBeTrue();
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - The row lock ceiling counts distinct keys per statement and never escalates")]
    [InlineData("", null, 1)]
    [InlineData(", generate_series(1,2) AS s", null, 2)]
    [InlineData(", (VALUES (1),(2)) AS s(n)", null, 2)]
    [InlineData(", f() AS s", "RETURNS TABLE (n INT)", 2)]
    [InlineData(", f() AS s(n)", "RETURNS SETOF INT", 2)]
    [InlineData(", f() AS s(n INT)", "RETURNS SETOF RECORD", 2)]
    public async Task ExecuteAsync_ExcessKeys_ShouldUndoOnlyTheFailingStatement(string join, string? declaration, int rowsPerKey)
    {
        var token = CancellationToken.None;
        await using var engine = SqlDatabaseEngine.Create("lock-limit", new());
        var database = await engine.CreateDatabaseAsync("db", token);
        await using var session = await database.CreateSessionAsync(token);
        await session.ExecuteAsync("CREATE TABLE t (id INT)", cancellationToken: token);
        for (int i = 0; i < 10; i++)
        {
            string values = string.Join(",", Enumerable.Range(i * 1000 + 1, 1000).Select(id => $"({id})"));
            await session.ExecuteAsync("INSERT INTO t VALUES " + values, cancellationToken: token);
        }
        await session.ExecuteAsync("INSERT INTO t VALUES (10001)", cancellationToken: token);
        if (declaration is not null)
        {
            await session.ExecuteAsync($"CREATE FUNCTION f() {declaration} " +
                "BEGIN ATOMIC SELECT n FROM (VALUES (1),(2)) AS v(n); END", cancellationToken: token);
        }
        string select = "SELECT id FROM t" + join;
        await using var transaction = await session.BeginTransactionAsync(token);
        await using var first = (DatabaseResultSet)await session.ExecuteAsync("SELECT id FROM t WHERE id=1 FOR SHARE", cancellationToken: token);
        var failure = await Should.ThrowAsync<DatabaseException>(async () =>
            await session.ExecuteAsync(select + " FOR UPDATE OF t", cancellationToken: token));
        failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS04078");
        session.LastStatementMetrics!.PlainSelectMemoryBytes.ShouldBe(0);
        AssertRows(database, "t", 1);
        // The last candidate is busy. Its unsuccessful upgrade must not
        // count as a 10,001st key or disturb either existing share.
        await using var other = await database.CreateSessionAsync(token);
        await using var sharing = await other.BeginTransactionAsync(token);
        await using var held = (DatabaseResultSet)await other.ExecuteAsync("SELECT id FROM t WHERE id=1 FOR SHARE", cancellationToken: token);
        await using var last = (DatabaseResultSet)await session.ExecuteAsync(
            select + " ORDER BY 1 DESC FOR UPDATE OF t SKIP LOCKED", cancellationToken: token);
        int count = 0;
        await foreach (var row in last.GetRowsAsync(token)) { row.GetValue(0).ShouldBe(10001 - count++ / rowsPerKey); }
        count.ShouldBe(10000 * rowsPerKey);
        database.Catalog.TryGetTable("dbo", "t", out var table).ShouldBeTrue();
        Probe(database, LockResource.Object(table.ObjectId), LockMode.IntentExclusive).ShouldBeTrue();
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - READ ONLY remains unavailable before either locking strength can run")]
    [InlineData("BEGIN READ ONLY")]
    [InlineData("START TRANSACTION READ ONLY")]
    public async Task ExecuteAsync_ReadOnly_ShouldRefuseAtAdmission(string sql)
    {
        var token = CancellationToken.None;
        await using var engine = SqlDatabaseEngine.Create("lock-read-only", new());
        var database = await engine.CreateDatabaseAsync("db", token);
        await using var session = await database.CreateSessionAsync(token);
        var failure = await Should.ThrowAsync<DatabaseException>(async () => await session.ExecuteAsync(sql, cancellationToken: token));
        failure.Diagnostics.ShouldContain(item => item.Code == "CK00001");
        session.CurrentTransaction.ShouldBeNull();
    }

    private static async Task SetupAsync(SqlDatabaseSession session, CancellationToken token)
    {
        foreach (string name in new[] { "t", "u" })
        {
            await session.ExecuteAsync($"CREATE TABLE {name} (id INT PRIMARY KEY)", cancellationToken: token);
            await session.ExecuteAsync($"INSERT INTO {name} VALUES (1),(2)" + (name == "t" ? ",(3)" : ""), cancellationToken: token);
        }
    }

    private static void AssertRows(SqlDatabase database, string name, int locked)
    {
        database.Catalog.TryGetTable("dbo", name, out var table).ShouldBeTrue();
        using var units = database.DataStorage.GetUnitIterator(table.ObjectId);
        while (units.MoveNext())
        {
            var unit = units.Current;
            int id = (int)SqlRowCodec.Decode(unit.Data.Span, table, out _, out _, out _)[0]!;
            var resource = SqlRowVersions.Lock(table, SqlRowId.Stored(unit.PageId, unit.SlotIndex));
            Probe(database, resource, LockMode.Exclusive).ShouldBe(id != locked, $"{name} row {id}");
        }
    }

    private static bool Probe(SqlDatabase database, LockResource resource, LockMode mode)
    {
        var manager = database.Coordinator.LockManager;
        var probe = new TransactionSequence(ulong.MaxValue - 2);
        try { return manager.TryAcquire(probe, resource, mode); }
        finally { manager.ReleaseAll(probe); }
    }
}
