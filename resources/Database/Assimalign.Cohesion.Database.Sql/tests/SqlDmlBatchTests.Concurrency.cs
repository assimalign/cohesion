using System;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Sql.Tests.TestObjects;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Sql.Tests;

public sealed partial class SqlDmlBatchTests
{
    [Theory(DisplayName = "Cohesion Test [Sql] - UPDATE and DELETE batches: Should judge a row that another transaction changed before the lock as one bracket does")]
    [InlineData("UPDATE t SET b=b+10", fourRowBudget)]
    [InlineData("UPDATE t SET b=b+10", largeBudget)]
    [InlineData("DELETE FROM t", fourRowBudget)]
    [InlineData("DELETE FROM t", largeBudget)]
    public async Task ExecuteAsync_RowChangedBeforeLock_ShouldConflictOrWriteEachRow(string statement, int budget)
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var engine = SqlDatabaseEngine.Create("changed", new() { StatementMemoryBudget = budget });
        var database = await engine.CreateDatabaseAsync("db", timeout.Token);
        await using var setup = await database.CreateSessionAsync(timeout.Token);
        await SetupAsync(setup, _setup);
        using var waits = new LockWaitListener(database.Name);
        int batches = 0;
        SqlPlanExecutor.BetweenDmlBatches = () => { Interlocked.Increment(ref batches); return Task.CompletedTask; };
        try
        {
            foreach (var isolation in new[] { IsolationLevel.ReadCommitted, IsolationLevel.Snapshot })
            {
                foreach (bool commits in new[] { true, false })
                {
                    await using var holderSession = await database.CreateSessionAsync(timeout.Token);
                    await using var holder = await holderSession.BeginTransactionAsync(isolation, timeout.Token);
                    await holderSession.ExecuteAsync("UPDATE t SET n=n+1 WHERE k=7", cancellationToken: timeout.Token);
                    await using var session = await database.CreateSessionAsync(timeout.Token);
                    await using var transaction = await session.BeginTransactionAsync(isolation, timeout.Token);
                    batches = 0;

                    // Act
                    var pending = session.ExecuteAsync(statement, cancellationToken: timeout.Token).AsTask();
                    await waits.WaitForWaitAsync(transaction.Context.Sequence, timeout.Token);
                    int before = batches;
                    if (commits) { await holder.CommitAsync(timeout.Token); }
                    else { await holder.RollbackAsync(timeout.Token); }

                    // Assert: no batch is written before every row is locked. READ COMMITTED begins again.
                    bool conflicts = commits && isolation == IsolationLevel.Snapshot;
                    before.ShouldBe(0);
                    if (conflicts) { await Should.ThrowAsync<DatabaseTransactionAbortedException>(async () => await pending); }
                    else { (await pending).AffectedCount.ShouldBe(12); }
                    batches.ShouldBe(conflicts || budget == largeBudget ? 0 : 3);
                    await transaction.RollbackAsync(timeout.Token);
                    (await ReadAsync(setup, "SELECT COUNT(*),SUM(b) FROM t"))[0].ShouldBe([12, 6]);
                }
            }
        }
        finally { SqlPlanExecutor.BetweenDmlBatches = null; }
        (await ReadAsync(setup, "SELECT n FROM t WHERE k=7"))[0][0].ShouldBe(5);
        setup.LockTimeout = TimeSpan.FromMilliseconds(500);
        (await setup.ExecuteAsync(statement)).AffectedCount.ShouldBe(12);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - DELETE: Should report the write conflict and not the children of the parent that took the key")]
    [InlineData("NO ACTION")]
    [InlineData("RESTRICT")]
    public async Task ExecuteAsync_ReplacedParent_ShouldConflict(string action)
    {
        // Arrange: the snapshot shows row 10 with key 1. Row 20 has that key and its child by now.
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var engine = SqlDatabaseEngine.Create("replaced", new());
        var database = await engine.CreateDatabaseAsync("db", timeout.Token);
        await using var other = await database.CreateSessionAsync(timeout.Token);
        await SetupAsync(other, "CREATE TABLE p(k INT PRIMARY KEY,id INT)", $"CREATE TABLE c(k INT REFERENCES p(k) ON DELETE {action})",
            "INSERT INTO p VALUES(1,10),(2,20)");
        await using var session = await database.CreateSessionAsync(timeout.Token);
        var transaction = await session.BeginTransactionAsync(IsolationLevel.Snapshot, timeout.Token);
        (await ReadAsync(session, "SELECT k FROM p WHERE id=10")).ShouldBe(new int[][] { [1] });
        await SetupAsync(other, "UPDATE p SET k=3-k", "INSERT INTO c VALUES(1)");

        // Act
        await Should.ThrowAsync<DatabaseTransactionAbortedException>(() => session.ExecuteAsync("DELETE FROM p WHERE id=10", cancellationToken: timeout.Token).AsTask());

        // Assert: a new transaction can delete the row.
        await transaction.DisposeAsync();
        (await session.ExecuteAsync("DELETE FROM p WHERE id=10", cancellationToken: timeout.Token)).AffectedCount.ShouldBe(1);
        (await ReadAsync(session, "SELECT k,id FROM p")).ShouldBe(new int[][] { [1, 20] });
    }

    // UPDATE takes its locks in the order of the rows, whatever the index says. DELETE keeps no lock while it waits.
    [Theory(DisplayName = "Cohesion Test [Sql] - UPDATE and DELETE batches: Should leave the other rows alone while they wait for one")]
    [InlineData("UPDATE r SET n=n+1 WHERE b>=88", 1, 12)]
    [InlineData("DELETE FROM r WHERE b>=88", 12, 1)]
    public async Task ExecuteAsync_WaitingForRow_ShouldLeaveOtherRows(string statement, int held, int free)
    {
        // Arrange: the index on b meets the rows from the last to the first.
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var engine = SqlDatabaseEngine.Create("waiting", new() { StatementMemoryBudget = fourRowBudget });
        var database = await engine.CreateDatabaseAsync("db", timeout.Token);
        await using var holder = await database.CreateSessionAsync(timeout.Token);
        await SetupAsync(holder, "CREATE TABLE r(k INT PRIMARY KEY,b INT UNIQUE,v INT,n INT)", "INSERT INTO r SELECT i,100-i,0,0 FROM generate_series(1,12) s(i)",
            "INSERT INTO r SELECT i,-i,0,0 FROM generate_series(13,2000) s(i)");
        (await ReadAsync(holder, "SELECT k FROM r WHERE b>=88"))[0].ShouldBe([12]);
        using var waits = new LockWaitListener(database.Name);
        await using var holding = await holder.BeginTransactionAsync(timeout.Token);
        (await ReadAsync(holder, $"SELECT k FROM r WHERE k={held} FOR UPDATE")).ShouldBe(new int[][] { [held] });
        await using var session = await database.CreateSessionAsync(timeout.Token);
        await using var transaction = await session.BeginTransactionAsync(timeout.Token);
        await using var other = await database.CreateSessionAsync(timeout.Token);
        other.LockTimeout = TimeSpan.FromMilliseconds(500);

        // Act
        var pending = session.ExecuteAsync(statement, cancellationToken: timeout.Token).AsTask();
        await waits.WaitForWaitAsync(transaction.Context.Sequence, timeout.Token);
        int[][] read = await ReadAsync(other, $"SELECT k FROM r WHERE k={free} FOR UPDATE");
        await holding.RollbackAsync(timeout.Token);

        // Assert
        read.ShouldBe(new int[][] { [free] });
        (await pending).AffectedCount.ShouldBe(12);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - DELETE batches: Should keep the batches before one that waits for a parent row")]
    public async Task ExecuteAsync_LaterBatchWaits_ShouldKeepEarlierBatches()
    {
        // Arrange: only the last batch refers to the parent row that another transaction holds.
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var engine = SqlDatabaseEngine.Create("parent", new() { StatementMemoryBudget = fourRowBudget });
        var database = await engine.CreateDatabaseAsync("db", timeout.Token);
        await using var holder = await database.CreateSessionAsync(timeout.Token);
        await SetupAsync(holder, "CREATE TABLE p(k INT PRIMARY KEY)", "INSERT INTO p VALUES(1),(2)",
            "CREATE TABLE c(k INT PRIMARY KEY,p INT REFERENCES p(k),v INT,n INT)", "INSERT INTO c SELECT i,CASE WHEN i>8 THEN 2 ELSE 1 END,0,0 FROM generate_series(1,12) s(i)");
        using var waits = new LockWaitListener(database.Name);
        await using var holding = await holder.BeginTransactionAsync(timeout.Token);
        await holder.ExecuteAsync("SELECT k FROM p WHERE k=2 FOR UPDATE", cancellationToken: timeout.Token);
        await using var session = await database.CreateSessionAsync(timeout.Token);
        await using var transaction = await session.BeginTransactionAsync(timeout.Token);
        int batches = 0;
        SqlPlanExecutor.BetweenDmlBatches = () => { batches++; return Task.CompletedTask; };

        // Act
        long affected;
        int before;
        try
        {
            var pending = session.ExecuteAsync("DELETE FROM c RETURNING k", cancellationToken: timeout.Token).AsTask();
            await waits.WaitForWaitAsync(transaction.Context.Sequence, timeout.Token);
            before = batches;
            await holding.RollbackAsync(timeout.Token);
            affected = (await pending).AffectedCount;
        }
        finally { SqlPlanExecutor.BetweenDmlBatches = null; }

        // Assert
        before.ShouldBe(2);
        affected.ShouldBe(12);
        batches.ShouldBe(3);
        (await ReadAsync(session, "SELECT COUNT(*) FROM c")).ShouldBe(new int[][] { [0] });
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - UPDATE and DELETE batches: Should take the same locks as one bracket")]
    [InlineData("UPDATE r SET n=n+1", "", 75)]
    [InlineData("UPDATE r SET k=k+1000", "", 150)]
    // Each row refers to one that an earlier batch wrote.
    [InlineData("UPDATE r SET parent=CASE WHEN k=1 THEN 300 ELSE k-1 END", "REFERENCES r(k)", 75)]
    [InlineData("DELETE FROM r", "", 75)]
    public async Task ExecuteAsync_ManyRows_ShouldTakeTheLocksOfOneBracket(string statement, string reference, int expected)
    {
        // Arrange
        int[] entries = new int[2], batches = new int[2];

        // Act
        for (int run = 0; run < 2; run++)
        {
            await using var engine = SqlDatabaseEngine.Create("locks", new() { StatementMemoryBudget = run == 0 ? largeBudget : fourRowBudget });
            var database = await engine.CreateDatabaseAsync("db");
            await using var session = await database.CreateSessionAsync();
            await SetupAsync(session, $"CREATE TABLE r(k INT PRIMARY KEY,parent INT {reference},v INT,n INT)",
                "INSERT INTO r SELECT i,i,0,0 FROM generate_series(1,300) s(i)", "BEGIN");
            int count = 0;
            SqlPlanExecutor.BetweenDmlBatches = () => { count++; return Task.CompletedTask; };
            try { (await session.ExecuteAsync(statement)).AffectedCount.ShouldBe(300); }
            finally { SqlPlanExecutor.BetweenDmlBatches = null; }
            entries[run] = LockTable(database.Coordinator.LockManager).Entries;
            batches[run] = count;
        }

        // Assert
        batches.ShouldBe([0, expected]);
        entries[0].ShouldBeGreaterThanOrEqualTo(300);
        entries[1].ShouldBe(entries[0]);
    }

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "get_TableSize")]
    private static extern (int Entries, int Places) LockTable(LockManager locks);

    [Theory(DisplayName = "Cohesion Test [Sql] - UPDATE and DELETE batches: Should lose and repeat no change with 8 clients under READ COMMITTED")]
    [InlineData("by_k")]
    [InlineData("by_b")]
    public async Task ExecuteAsync_EightClients_ShouldCountEveryChange(string path)
    {
        // Arrange: 400 rows in overlapping ranges, four to a batch. Each client also owns 50 rows that it deletes and writes again.
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        await using var engine = SqlDatabaseEngine.Create("clients", new() { StatementMemoryBudget = fourRowBudget });
        var database = await engine.CreateDatabaseAsync("db", timeout.Token);
        await using var setup = await database.CreateSessionAsync(timeout.Token);
        await SetupAsync(setup, "CREATE TABLE t(k INT PRIMARY KEY,b INT UNIQUE,v INT,n INT)", "CREATE INDEX by_v ON t(v)",
            "INSERT INTO t SELECT i,1000-i,0,0 FROM generate_series(1,400) s(i)", "CREATE TABLE own(k INT PRIMARY KEY,c INT,v INT,n INT)",
            "INSERT INTO own SELECT i,(i-1)/50,0,0 FROM generate_series(1,400) s(i)");
        long changed = 0, conflicts = 0;

        // Act
        await Task.WhenAll(Array.ConvertAll([0, 1, 2, 3, 4, 5, 6, 7], client => Task.Run(() => WorkAsync(client), timeout.Token)));

        // Assert
        _output.WriteLine($"{changed} changes, {conflicts} conflicts");
        changed.ShouldBeGreaterThan(0);
        (await ReadAsync(setup, "SELECT COUNT(*),SUM(v) FROM t"))[0].ShouldBe([400, (int)changed]);
        (await ReadAsync(setup, "SELECT COUNT(*),SUM(v),MIN(v),MAX(v) FROM own"))[0].ShouldBe([400, 400 * 20, 20, 20]);
        setup.LockTimeout = TimeSpan.FromMilliseconds(500);
        (await setup.ExecuteAsync("UPDATE t SET k=k+1000,b=b+1000")).AffectedCount.ShouldBe(400);

        async Task WorkAsync(int client)
        {
            var random = new Random(client);
            await using var session = await database.CreateSessionAsync(timeout.Token);
            for (int round = 0; round < 20; round++)
            {
                int first = random.Next(1, 380), last = Math.Min(400, first + random.Next(5, 60));
                string range = path == "by_k" ? $"k>={first} AND k<={last}" : $"b>={1000 - last} AND b<={1000 - first}";
                long shared = await RunAsync(session, $"UPDATE t SET v=v+1 WHERE {range}");
                shared.ShouldBe(last - first + 1);
                Interlocked.Add(ref changed, shared);
                string mine = $"k>{client * 50} AND k<={client * 50 + 50}";
                (await RunAsync(session, $"UPDATE own SET v=v+1 WHERE {mine}")).ShouldBe(50);
                if (round % 5 != 0) { continue; }
                (await RunAsync(session, $"DELETE FROM own WHERE {mine}")).ShouldBe(50);
                (await RunAsync(session, $"INSERT INTO own SELECT i,{client},{round + 1},0 FROM generate_series({client * 50 + 1},{client * 50 + 50}) s(i)")).ShouldBe(50);
            }
        }

        // A statement that met another writer took back all of its batches, so it runs again.
        async Task<long> RunAsync(SqlDatabaseSession session, string sql)
        {
            while (true)
            {
                await using var transaction = await session.BeginTransactionAsync(IsolationLevel.ReadCommitted, timeout.Token);
                try
                {
                    long count = (await session.ExecuteAsync(sql, cancellationToken: timeout.Token)).AffectedCount;
                    await transaction.CommitAsync(timeout.Token);
                    return count;
                }
                catch (DatabaseTransactionAbortedException)
                {
                    Interlocked.Increment(ref conflicts);
                    if (transaction.State == TransactionState.Active) { await transaction.RollbackAsync(timeout.Token); }
                }
            }
        }
    }
}
