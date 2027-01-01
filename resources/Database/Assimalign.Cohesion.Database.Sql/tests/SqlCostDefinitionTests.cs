using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Indexing;
using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Sql.Tests;

[Collection(nameof(SqlDatabaseEventSourceCollection))]
public sealed class SqlCostDefinitionTests
{
    [Theory(DisplayName = "Cohesion Test [Sql] - Costing: optional fallback retains mandatory mutation definition checks (#1740)")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Cost_ChangedMutationDefinition_ShouldRetainExecutionRefusal(bool delete)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("cost-definition-writer", new());
        var database = await engine.CreateDatabaseAsync("app", CancellationToken.None);
        await using var writer = await database.CreateSessionAsync(CancellationToken.None);
        await writer.ExecuteAsync("CREATE TABLE t(id INT PRIMARY KEY,b VARCHAR(10),c INT)", cancellationToken: CancellationToken.None);
        await writer.ExecuteAsync("CREATE INDEX by_c ON t(c)", cancellationToken: CancellationToken.None);
        var plan = new SqlPlanner(database.Catalog, null).Plan(SqlQueryRequest.FromSql(delete
            ? "DELETE FROM t WHERE c=7" : "UPDATE t SET c=8 WHERE c=7").Statement.SqlExpression);
        await writer.ExecuteAsync("ALTER TABLE t DROP COLUMN b", cancellationToken: CancellationToken.None);
        var transaction = await database.Coordinator.BeginAsync(IsolationLevel.ReadCommitted, CancellationToken.None);
        var context = new SqlStatementContext(transaction, database.Coordinator);
        var executor = new SqlPlanExecutor(database.DataStorage, database.Catalog, database.IndexManager, database.Definitions);
        try
        {
            // Act
            var costed = executor.Cost(plan, context, CancellationToken.None);
            var failure = await Should.ThrowAsync<DatabaseTransactionAbortedException>(() => executor.ExecuteAsync(costed, context, CancellationToken.None));

            // Assert
            costed.ShouldBeSameAs(plan);
            failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS04006");
        }
        finally { await database.Coordinator.RollbackAsync(transaction, CancellationToken.None); }
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Costing: DROP COLUMN after a completed probe preserves the SELECT's bound shape (#1740)")]
    public async Task ExecuteAsync_DefinitionChangedAfterProbe_ShouldReadBoundShape()
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("cost-definition-reader", new());
        var database = await engine.CreateDatabaseAsync("app", CancellationToken.None);
        await using var writer = await database.CreateSessionAsync(CancellationToken.None);
        await using var reader = await database.CreateSessionAsync(CancellationToken.None);
        await writer.ExecuteAsync("CREATE TABLE t(id INT PRIMARY KEY,b VARCHAR(10),c INT)", cancellationToken: CancellationToken.None);
        await writer.ExecuteAsync("CREATE INDEX by_c ON t(c)", cancellationToken: CancellationToken.None);
        await writer.ExecuteAsync("INSERT INTO t VALUES (1,'old',7)", cancellationToken: CancellationToken.None);
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        int probes = 0;
        SqlPlanExecutor.CostProbeCompleted = _ =>
        {
            Interlocked.Increment(ref probes);
            completed.TrySetResult();
            release.Wait(TimeSpan.FromSeconds(30)).ShouldBeTrue();
        };
        Task<DatabaseResult> select = Task.Factory.StartNew(async () =>
            await reader.ExecuteAsync("SELECT * FROM t WHERE c=7", cancellationToken: CancellationToken.None),
            CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default).Unwrap();
        try
        {
            // Act: the completion event holds the reader until another session commits DDL.
            await completed.Task.WaitAsync(TimeSpan.FromSeconds(30));
            await writer.ExecuteAsync("ALTER TABLE t DROP COLUMN b", cancellationToken: CancellationToken.None);
            release.Set();
            await using var result = (await select.WaitAsync(TimeSpan.FromSeconds(30))).ShouldBeAssignableTo<DatabaseResultSet>();

            // Assert
            Volatile.Read(ref probes).ShouldBe(1);
            result.Columns.Select(column => column.Name).ShouldBe(["id", "b", "c"]);
            var rows = new List<object?[]>();
            await foreach (var row in result.GetRowsAsync(CancellationToken.None))
            { rows.Add(Enumerable.Range(0, row.FieldCount).Select(row.GetValue).ToArray()); }
            rows.ShouldHaveSingleItem().ShouldBe([1, "old", 7]);
        }
        finally
        {
            release.Set();
            try { await select.WaitAsync(TimeSpan.FromSeconds(30)); }
            finally { SqlPlanExecutor.CostProbeCompleted = null; }
        }
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Costing: a complete count of a whole index is also the count of its table")]
    [InlineData("SELECT DISTINCT c FROM t ORDER BY c", 1, new[] { 0, 1, 2, 3, 4, 5, 6, 7, 8, 9 })]
    [InlineData("SELECT id FROM t WHERE c IN (SELECT id FROM k WHERE r=3) ORDER BY id LIMIT 5", 2, new[] { 3, 8, 13, 18, 23 })]
    public async Task ExecuteAsync_WholeIndexCounted_ShouldNotCountTheTableAgain(string sql, int expectedProbes, int[] expectedRows)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("cost-whole-index", new());
        var database = await engine.CreateDatabaseAsync("app", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        string rows = string.Join(',', Enumerable.Range(0, 100).Select(id => $"({id},{id % 10})"));
        string keys = string.Join(',', Enumerable.Range(0, 10).Select(id => $"({id},{id % 5})"));
        foreach (string setup in new[]
        {
            "CREATE TABLE t(id INT PRIMARY KEY,c INT)", "CREATE INDEX by_c ON t(c)", $"INSERT INTO t VALUES {rows}",
            "CREATE TABLE k(id INT PRIMARY KEY,r INT)", $"INSERT INTO k VALUES {keys}",
        })
        { await session.ExecuteAsync(setup, cancellationToken: CancellationToken.None); }
        var probes = new List<BTreeRangeCount>();
        SqlPlanExecutor.CostProbeCompleted = probes.Add;
        try
        {
            // Act
            await using var result = (await session.ExecuteAsync(sql, cancellationToken: CancellationToken.None))
                .ShouldBeAssignableTo<DatabaseResultSet>();
            var actual = new List<int>();
            await foreach (var row in result.GetRowsAsync(CancellationToken.None)) { actual.Add((int)row.GetValue(0)!); }

            // Assert
            actual.ShouldBe(expectedRows);
            probes.Count.ShouldBe(expectedProbes);
            probes.ShouldAllBe(probe => probe.IsComplete);
            probes[^1].Count.ShouldBe(100);
        }
        finally { SqlPlanExecutor.CostProbeCompleted = null; }
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Costing: an estimate, a partial index and a range do not count their table")]
    [InlineData("CREATE INDEX by_c ON t(c)", 1000, "SELECT DISTINCT c FROM t ORDER BY c", 10)]
    [InlineData("CREATE INDEX by_c ON t(c) WHERE v=1", 100, "SELECT DISTINCT c FROM t WHERE v=1 ORDER BY c", 5)]
    [InlineData("CREATE INDEX by_c ON t(c)", 100, "SELECT DISTINCT c FROM t WHERE c>=5 ORDER BY c", 5)]
    public async Task ExecuteAsync_IndexCountedInPart_ShouldCountTheTable(string index, int rows, string sql, int expectedRows)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("cost-part-of-index", new());
        var database = await engine.CreateDatabaseAsync("app", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        string values = string.Join(',', Enumerable.Range(0, rows).Select(id => $"({id},{id % 10},{id % 2})"));
        foreach (string setup in new[] { "CREATE TABLE t(id INT PRIMARY KEY,c INT,v INT)", index, $"INSERT INTO t VALUES {values}" })
        { await session.ExecuteAsync(setup, cancellationToken: CancellationToken.None); }
        var probes = new List<BTreeRangeCount>();
        SqlPlanExecutor.CostProbeCompleted = probes.Add;
        try
        {
            // Act
            await using var result = (await session.ExecuteAsync(sql, cancellationToken: CancellationToken.None))
                .ShouldBeAssignableTo<DatabaseResultSet>();
            int count = 0;
            await foreach (var _ in result.GetRowsAsync(CancellationToken.None)) { count++; }

            // Assert
            count.ShouldBe(expectedRows);
            // The index first, then the table.
            probes.Count.ShouldBe(2);
        }
        finally { SqlPlanExecutor.CostProbeCompleted = null; }
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Costing: a definition that changes while the inputs of a join are counted does not change its rows")]
    [InlineData("DROP INDEX order_customer ON orders", "CREATE INDEX order_customer ON orders(customer)")]
    [InlineData("DROP INDEX line_order ON lines", "CREATE INDEX line_order ON lines(order_id)")]
    [InlineData("DROP INDEX customer_name ON customers", "CREATE INDEX customer_name ON customers(name)")]
    [InlineData("ALTER TABLE lines DROP COLUMN note", "ALTER TABLE lines ADD COLUMN note TEXT")]
    [InlineData("ALTER TABLE orders DROP COLUMN note", "ALTER TABLE orders ADD COLUMN note TEXT")]
    [InlineData("ALTER TABLE customers DROP COLUMN note", "ALTER TABLE customers ADD COLUMN note TEXT")]
    public async Task ExecuteAsync_DefinitionChangedWhileKeysAreFound_ShouldReturnTheSameRows(string change, string undo)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("cost-definition-keys", new());
        var database = await engine.CreateDatabaseAsync("app", CancellationToken.None);
        await using var writer = await database.CreateSessionAsync(CancellationToken.None);
        await using var reader = await database.CreateSessionAsync(CancellationToken.None);
        foreach (string statement in new[]
        {
            "CREATE TABLE customers(id INT PRIMARY KEY,name TEXT,note TEXT)",
            "CREATE TABLE orders(id INT PRIMARY KEY,customer INT,note TEXT)",
            "CREATE TABLE lines(id INT PRIMARY KEY,order_id INT,note TEXT)",
            "INSERT INTO customers SELECT g.v,'n' || CAST(g.v AS TEXT),'x' FROM GENERATE_SERIES(1,50) AS g(v)",
            "INSERT INTO orders SELECT g.v,g.v % 50,'x' FROM GENERATE_SERIES(1,200) AS g(v)",
            "INSERT INTO lines SELECT g.v,g.v % 200,'x' FROM GENERATE_SERIES(1,400) AS g(v)",
            "CREATE INDEX customer_name ON customers(name)",
            "CREATE INDEX order_customer ON orders(customer)",
            "CREATE INDEX line_order ON lines(order_id)",
        }) { await writer.ExecuteAsync(statement, cancellationToken: CancellationToken.None); }
        int changes = 0;

        // Act and assert: the change comes after the first probe of the statement, then after the second one, and so on.
        while (true)
        {
            var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var release = new ManualResetEventSlim();
            int probes = 0;
            SqlPlanExecutor.CostProbeCompleted = _ =>
            {
                if (Interlocked.Increment(ref probes) != changes + 1) { return; }
                reached.TrySetResult();
                release.Wait(TimeSpan.FromSeconds(30)).ShouldBeTrue();
            };
            Task<List<object?>> select = Task.Factory.StartNew(ReadAsync, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default).Unwrap();
            try
            {
                bool isReached = await Task.WhenAny(reached.Task, select).WaitAsync(TimeSpan.FromSeconds(30)) == reached.Task;
                if (isReached) { await writer.ExecuteAsync(change, cancellationToken: CancellationToken.None); }
                release.Set();
                (await select.WaitAsync(TimeSpan.FromSeconds(30))).ShouldBe([7, 57, 107, 157, 207, 257, 307, 357], $"after probe {changes + 1}");
                if (!isReached) { break; }
                await writer.ExecuteAsync(undo, cancellationToken: CancellationToken.None);
                changes++;
            }
            finally
            {
                release.Set();
                try { await select.WaitAsync(TimeSpan.FromSeconds(30)); }
                finally { SqlPlanExecutor.CostProbeCompleted = null; }
            }
        }
        changes.ShouldBe(3); // One observation for each input of the flat join.

        async Task<List<object?>> ReadAsync()
        {
            await using var result = (DatabaseResultSet)await reader.ExecuteAsync("SELECT l.id FROM lines l LEFT JOIN orders o ON o.id=l.order_id " +
                "LEFT JOIN customers c ON c.id=o.customer WHERE c.name='n7' ORDER BY l.id", cancellationToken: CancellationToken.None);
            var ids = new List<object?>();
            await foreach (var row in result.GetRowsAsync(CancellationToken.None)) { ids.Add(row.GetValue(0)); }
            return ids;
        }
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Costing: changed definitions discard seek, scan, join direction and hash estimates (#1740)")]
    [InlineData("seek", 0)]
    [InlineData("seek", 1)]
    [InlineData("alternatives", 0)]
    [InlineData("alternatives", 2)]
    [InlineData("scan", 0)]
    [InlineData("scan", 2)]
    [InlineData("join", 0)]
    [InlineData("join", 2)]
    [InlineData("hash", 0)]
    [InlineData("hash", 2)]
    [InlineData("search", 0)]
    [InlineData("search", 2)]
    [InlineData("searchEarlier", 2)]
    [InlineData("keys", 0)]
    [InlineData("keys", 1)]
    [InlineData("keys", 2)]
    [InlineData("recursive", 0)]
    [InlineData("recursive", 1)]
    public async Task Cost_DefinitionChangedBeforeOrDuringProbe_ShouldKeepBoundPlan(string shape, int dropAfterProbe)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("cost-definition-plans", new());
        var database = await engine.CreateDatabaseAsync("app", CancellationToken.None);
        await using var writer = await database.CreateSessionAsync(CancellationToken.None);
        foreach (string table in shape.StartsWith("search", StringComparison.Ordinal) ? new[] { "t", "s", "r" } : new[] { "t", "s" })
        {
            await writer.ExecuteAsync($"CREATE TABLE {table}(id INT PRIMARY KEY,b VARCHAR(10),c INT,d INT)", cancellationToken: CancellationToken.None);
            if (shape != "hash")
            {
                await writer.ExecuteAsync($"CREATE INDEX by_c ON {table}(c)", cancellationToken: CancellationToken.None);
                await writer.ExecuteAsync($"CREATE INDEX by_d ON {table}(d)", cancellationToken: CancellationToken.None);
            }
            await writer.ExecuteAsync($"INSERT INTO {table} VALUES " + string.Join(',', Enumerable.Range(1, 80).Select(id => $"({id},'old',7,7)")), cancellationToken: CancellationToken.None);
        }
        string sql = shape switch
        {
            "alternatives" => "SELECT * FROM t WHERE c=7 AND d=7",
            "join" or "hash" => "SELECT t.id,s.id FROM t JOIN s ON t.c=s.c",
            "search" or "searchEarlier" => "SELECT t.id,s.id,r.id FROM t JOIN s ON t.c=s.c JOIN r ON s.c=r.c",
            "keys" => "SELECT t.id FROM t LEFT JOIN s ON s.id=t.c WHERE s.id=7",
            // Only the query of q keeps its plan. The rest then reads q and w under other names than it does.
            "recursive" => "WITH RECURSIVE w(n) AS (SELECT 7 UNION ALL SELECT n+1 FROM w WHERE n<9), q AS (SELECT id FROM t WHERE c=7) SELECT s.id FROM w JOIN s ON s.c=w.n JOIN q ON q.id=s.id",
            _ => "SELECT * FROM t WHERE c=7",
        };
        var plan = new SqlPlanner(database.Catalog, null).Plan(SqlQueryRequest.FromSql(sql).Statement.SqlExpression);
        var transaction = await database.Coordinator.BeginAsync(IsolationLevel.ReadCommitted, CancellationToken.None);
        var context = new SqlStatementContext(transaction, database.Coordinator);
        var executor = new SqlPlanExecutor(database.DataStorage, database.Catalog, database.IndexManager, database.Definitions);
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        int probes = 0;
        SqlPlanExecutor.CostProbeCompleted = _ =>
        {
            if (Interlocked.Increment(ref probes) != dropAfterProbe) { return; }
            completed.TrySetResult();
            release.Wait(TimeSpan.FromSeconds(30)).ShouldBeTrue();
        };
        Task<SqlPlan>? costing = null;
        try
        {
            if (dropAfterProbe == 0)
            { await writer.ExecuteAsync("ALTER TABLE t DROP COLUMN b", cancellationToken: CancellationToken.None); }

            // Act
            costing = Task.Factory.StartNew(() => executor.Cost(plan, context, CancellationToken.None),
                CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            if (dropAfterProbe > 0)
            {
                await completed.Task.WaitAsync(TimeSpan.FromSeconds(30));
                // The second join probe observes s; other probes observe t.
                string changed = shape is "join" or "hash" or "search" ? "s" : "t";
                await writer.ExecuteAsync($"ALTER TABLE {changed} DROP COLUMN b", cancellationToken: CancellationToken.None);
                release.Set();
            }
            var costed = await costing.WaitAsync(TimeSpan.FromSeconds(30));

            // Assert: even earlier successful estimates must not change the original access path.
            costed.ShouldBeSameAs(plan);
            Volatile.Read(ref probes).ShouldBe(shape == "searchEarlier" ? 3 : dropAfterProbe);
        }
        finally
        {
            release.Set();
            try { if (costing is not null) { await costing.WaitAsync(TimeSpan.FromSeconds(30)); } }
            finally
            {
                SqlPlanExecutor.CostProbeCompleted = null;
                await database.Coordinator.RollbackAsync(transaction, CancellationToken.None);
            }
        }
    }
}
