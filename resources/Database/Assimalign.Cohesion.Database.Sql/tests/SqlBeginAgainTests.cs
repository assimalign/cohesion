using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Sql.Tests.TestObjects;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Sql.Tests;

/// <summary>
/// A statement outside an explicit transaction, or at READ COMMITTED, begins again when another transaction changed a
/// row that it writes or locks. Its caller sees what the statement would have done a moment later, never the conflict.
/// A transaction at SNAPSHOT keeps the refusal (<see cref="SqlMvccConflictTests"/>).
/// </summary>
[Collection(SqlLockWaitCollection.Name)]
public sealed class SqlBeginAgainTests
{
    // Statement, change of another session after the statement read its first row, affected rows, values of t in the order of the id.
    private static readonly (string Statement, string Change, long Affected, string Expected)[] _changes =
    [
        ("UPDATE t SET v = grow(v) WHERE id = 2", "UPDATE t SET v = 10 WHERE id = 2", 1, "0,1,11,3,4"),
        ("UPDATE t SET v = v + 1 WHERE grow(v) > 0", "UPDATE t SET v = 10 WHERE id = 4", 5, "1,2,3,4,11"),
        ("UPDATE t SET v = v + 1 WHERE grow(v) > 0", "DELETE FROM t WHERE id = 4", 4, "1,2,3,4"),
        ("UPDATE t SET v = v + 1 WHERE v >= 0 AND grow(v) > 0", "UPDATE t SET v = -5 WHERE id = 4", 4, "1,2,3,4,-5"),
        ("UPDATE t SET v = grow(s.n) FROM s WHERE s.id = t.id", "UPDATE t SET v = 10 WHERE id = 1", 2, "0,101,2,103,4"),
        ("DELETE FROM t WHERE grow(v) > 3", "UPDATE t SET v = 0 WHERE id = 4", 1, "0,1,2,0"),
        ("DELETE FROM t WHERE grow(v) > 3", "DELETE FROM t WHERE id = 3", 1, "0,1,2"),
        ("DELETE FROM t USING s WHERE s.id = t.id AND grow(s.n) > 0", "UPDATE t SET v = 10 WHERE id = 1", 2, "0,2,4"),
        ("INSERT INTO t SELECT id, grow(n) FROM s WHERE id = 3 ON CONFLICT (id) DO UPDATE SET v = t.v + excluded.v", "UPDATE t SET v = 10 WHERE id = 3", 1, "0,1,2,113,4"),
        ("INSERT INTO t SELECT id + 6, grow(n) FROM s ON CONFLICT DO NOTHING", "INSERT INTO t VALUES (7, 70)", 1, "0,1,2,3,4,70,103"),
        ("MERGE INTO t USING s ON s.id = t.id WHEN MATCHED THEN UPDATE SET v = t.v + grow(s.n) WHEN NOT MATCHED THEN INSERT VALUES (s.id, s.n)",
            "UPDATE t SET v = 10 WHERE id = 3", 2, "0,102,2,113,4"),
    ];

    /// <summary>
    /// Every statement alone and in a transaction at READ COMMITTED.
    /// </summary>
    public static IEnumerable<object[]> Changes()
    {
        foreach (var (statement, change, affected, expected) in _changes)
        {
            yield return [statement, change, false, affected, expected];
            yield return [statement, change, true, affected, expected];
        }
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Begin again: Should lose no update of 8 clients that add 1 to the same rows")]
    [InlineData("UPDATE t SET v = v + 1 WHERE id = 1", false)]
    [InlineData("UPDATE t SET v = v + 1 WHERE id = 1", true)]
    [InlineData("UPDATE t SET v = v + 1", false)]
    [InlineData("INSERT INTO t VALUES (1, 1) ON CONFLICT (id) DO UPDATE SET v = t.v + 1", false)]
    public async Task ExecuteAsync_ManyClientsAddOne_ShouldLoseNoUpdateAsync(string update, bool readCommitted)
    {
        // Arrange
        const int clients = 8, updates = 40;
        await using var test = await StartAsync();
        var sessions = new List<SqlDatabaseSession>();
        for (int client = 0; client < clients; client++) { sessions.Add(await test.Database.CreateSessionAsync(test.Token)); }

        // Act
        await Task.WhenAll(sessions.Select(session => Task.Run(async () =>
        {
            for (int count = 0; count < updates; count++)
            {
                await using var transaction = readCommitted ? await session.BeginTransactionAsync(IsolationLevel.ReadCommitted, test.Token) : null;
                (await session.ExecuteAsync(update, cancellationToken: test.Token)).AffectedCount.ShouldBeGreaterThan(0);
                if (transaction is not null) { await transaction.CommitAsync(test.Token); }
            }
        }, test.Token)));

        // Assert
        (await test.ValuesAsync("SELECT v FROM t WHERE id = 1")).ShouldBe([1 + clients * updates]);
        foreach (var session in sessions) { await session.DisposeAsync(); }
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Begin again: Should do what the statement would do a moment later")]
    [MemberData(nameof(Changes))]
    public async Task ExecuteAsync_ChangedMeanwhile_ShouldSeeTheChangeAsync(string statement, string change, bool readCommitted, long affected, string expected)
    {
        // Arrange
        await using var test = await StartAsync();
        test.Change(change);
        await using var transaction = readCommitted ? await test.Session.BeginTransactionAsync(IsolationLevel.ReadCommitted, test.Token) : null;

        // Act
        var result = await test.Session.ExecuteAsync(statement, cancellationToken: test.Token);
        if (transaction is not null) { await transaction.CommitAsync(test.Token); }

        // Assert
        result.AffectedCount.ShouldBe(affected);
        var values = expected.Split(',').Select(value => int.Parse(value, CultureInfo.InvariantCulture)).ToArray();
        (await test.ValuesAsync("SELECT v FROM t ORDER BY id")).ShouldBe(values);
        // The index holds the values of the last run only.
        (await test.ValuesAsync("SELECT v FROM t WHERE v >= -100 ORDER BY v")).ShouldBe(values.Order().ToArray());
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - A restarted write reads the new independent keys")]
    public async Task ExecuteAsync_ReplacedKeySet_ShouldOpenTheNewPoint()
    {
        // Arrange. The first write changes its own source of keys while the target is locked.
        await using var test = await StartAsync();
        test.Change("UPDATE t SET v = 3 WHERE id = 2");

        // Act
        var returned = await test.ValuesAsync(
            "UPDATE t SET v = grow(v) WHERE id IN (SELECT v FROM t WHERE id = 2) RETURNING id", test.Session);

        // Assert
        returned.ShouldBe([3]);
        test.Calls.ShouldBe(2);
        test.Session.LastStatementMetrics!.AccessPath.ShouldBe("seek:PrimaryKey_t_id_0");
        (await test.ValuesAsync("SELECT v FROM t ORDER BY id")).ShouldBe([0, 1, 3, 4, 4]);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Begin again: Should lock the rows of SELECT as they are now")]
    [InlineData("FOR UPDATE", false)]
    [InlineData("FOR UPDATE", true)]
    [InlineData("FOR SHARE", true)]
    [InlineData("FOR UPDATE NOWAIT", true)]
    [InlineData("FOR UPDATE SKIP LOCKED", true)]
    public async Task ExecuteAsync_LockingReadChangedMeanwhile_ShouldReturnTheChangedRowAsync(string clause, bool readCommitted)
    {
        // Arrange
        await using var test = await StartAsync();
        test.Change("UPDATE t SET v = 10 WHERE id = 3");
        await using var transaction = readCommitted ? await test.Session.BeginTransactionAsync(IsolationLevel.ReadCommitted, test.Token) : null;

        // Act
        var values = await test.ValuesAsync("SELECT v FROM t WHERE grow(v) > 3 ORDER BY id " + clause, test.Session);

        // Assert
        values.ShouldBe([10, 4]);
        if (transaction is null) { return; }
        await using var other = await test.Other.BeginTransactionAsync(IsolationLevel.ReadCommitted, test.Token);
        (await Should.ThrowAsync<DatabaseException>(() => test.ValuesAsync("SELECT v FROM t WHERE id = 3 FOR UPDATE NOWAIT", test.Other)))
            .Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS04077");
        (await test.ValuesAsync("SELECT v FROM t WHERE id = 0 FOR UPDATE NOWAIT", test.Other)).ShouldBe([0]);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Begin again: Should return each row once, as the last run wrote it")]
    public async Task ExecuteAsync_ReturningChangedMeanwhile_ShouldReturnTheLastRunAsync()
    {
        // Arrange
        await using var test = await StartAsync();
        test.Change("UPDATE t SET v = 10 WHERE id = 2");

        // Act
        var returned = await test.ValuesAsync("UPDATE t SET v = grow(v) RETURNING v", test.Session);

        // Assert: a function of the application runs in both runs.
        returned.Order().ShouldBe([1, 2, 4, 5, 11]);
        test.Calls.ShouldBe(10);
        (await test.ValuesAsync("SELECT v FROM t ORDER BY id")).ShouldBe([1, 2, 11, 4, 5]);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Begin again: Should draw new numbers from a sequence and use each number once")]
    public async Task ExecuteAsync_SequenceChangedMeanwhile_ShouldSkipNumbersAsync()
    {
        // Arrange
        await using var test = await StartAsync();
        await test.ExecuteAsync("CREATE SEQUENCE numbers AS INT");
        test.Change("UPDATE t SET v = 10 WHERE id = 1");

        // Act
        await test.Session.ExecuteAsync("UPDATE t SET v = NEXT VALUE FOR numbers WHERE id < 2 AND grow(v) > 0", cancellationToken: test.Token);

        // Assert
        (await test.ValuesAsync("SELECT v FROM t WHERE id < 2 ORDER BY v")).ShouldBe([3, 4]);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Begin again: Should insert a row under a parent that was changed meanwhile")]
    [InlineData("", false)]
    [InlineData("", true)]
    [InlineData(" DEFERRABLE INITIALLY DEFERRED", false)]
    [InlineData(" DEFERRABLE INITIALLY DEFERRED", true)]
    public async Task ExecuteAsync_ParentChangedMeanwhile_ShouldInsertAsync(string deferrable, bool readCommitted)
    {
        // Arrange: the change of c lets the statement begin again. Its new rows refer to a parent of a later transaction.
        await using var test = await StartAsync();
        await test.ExecuteAsync("CREATE TABLE p (id INT PRIMARY KEY, v INT)");
        await test.ExecuteAsync("CREATE TABLE c (id INT PRIMARY KEY, p INT REFERENCES p (id)" + deferrable + ")");
        // An immediate key checks each run, so its parent is there in both.
        await test.ExecuteAsync("INSERT INTO p VALUES (1, 0)" + (deferrable.Length > 0 ? "" : ", (2, 0)"));
        await test.ExecuteAsync("INSERT INTO c VALUES (1, 1), (2, 1)");
        test.Change(deferrable.Length > 0 ? "INSERT INTO p VALUES (2, 0)" : "UPDATE p SET v = 1 WHERE id = 2", "UPDATE c SET p = NULL WHERE id = 2");
        await using var transaction = readCommitted ? await test.Session.BeginTransactionAsync(IsolationLevel.ReadCommitted, test.Token) : null;

        // Act
        var result = await test.Session.ExecuteAsync("UPDATE c SET p = grow(1) WHERE id < 5", cancellationToken: test.Token);
        if (transaction is not null) { await transaction.CommitAsync(test.Token); }

        // Assert
        result.AffectedCount.ShouldBe(2);
        (await test.ValuesAsync("SELECT p FROM c ORDER BY id")).ShouldBe([2, 2]);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Begin again: Should insert under a parent whose row was replaced meanwhile")]
    public async Task ExecuteAsync_ParentReplacedMeanwhile_ShouldInsertAsync()
    {
        // Arrange
        await using var test = await StartAsync();
        await test.ExecuteAsync("CREATE TABLE c (id INT PRIMARY KEY, t INT REFERENCES t (id))");
        test.Change("UPDATE t SET v = 10 WHERE id = 1");

        // Act
        var result = await test.Session.ExecuteAsync("INSERT INTO c SELECT id, grow(0) FROM s", cancellationToken: test.Token);

        // Assert
        result.AffectedCount.ShouldBe(2);
        (await test.ValuesAsync("SELECT t FROM c ORDER BY id")).ShouldBe([1, 1]);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Begin again: Should cascade to the children of now")]
    [InlineData("CASCADE", 0)]
    [InlineData("SET NULL", 3)]
    public async Task ExecuteAsync_ChildInsertedMeanwhile_ShouldCascadeAsync(string action, int left)
    {
        // Arrange
        await using var test = await StartAsync();
        await test.ExecuteAsync("CREATE TABLE c (id INT PRIMARY KEY, t INT REFERENCES t (id) ON DELETE " + action + ")");
        await test.ExecuteAsync("INSERT INTO c VALUES (1, 1), (2, 1)");
        test.Change("INSERT INTO c VALUES (3, 1)", "UPDATE c SET t = 1 WHERE id = 2");

        // Act
        var result = await test.Session.ExecuteAsync("DELETE FROM t WHERE grow(id) = 2", cancellationToken: test.Token);

        // Assert
        result.AffectedCount.ShouldBe(1);
        (await test.ValuesAsync("SELECT id FROM c WHERE t IS NULL")).Length.ShouldBe(left);
        (await test.ValuesAsync("SELECT id FROM c")).Length.ShouldBe(left);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Begin again: Should end with the conflict after the last try, and hold no lock")]
    [InlineData("UPDATE t SET v = grow(v) WHERE id = 1", "CS04005")]
    [InlineData("SELECT v FROM t WHERE id = 1 AND grow(v) > 0 FOR UPDATE", "CS04064")]
    public async Task ExecuteAsync_ChangedInEveryTry_ShouldEndWithTheConflictAsync(string statement, string code)
    {
        // Arrange
        await using var test = await StartAsync();
        int run = 0;
        test.Row = () => { run++; test.RunOther("DELETE FROM t WHERE id = 1"); test.RunOther($"INSERT INTO t VALUES (1, {run})"); };

        // Act: every try finds the row that another transaction inserted, and loses it again.
        var failure = await Should.ThrowAsync<DatabaseTransactionAbortedException>(async () => await test.Session.ExecuteAsync(statement, cancellationToken: test.Token));

        // Assert
        failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe(code);
        run.ShouldBe(SqlDatabaseSession.MaximumTries);
        test.Row = null;
        (await test.Other.ExecuteAsync("UPDATE t SET v = 7", cancellationToken: test.Token)).AffectedCount.ShouldBe(5);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Begin again: Should keep the refusal in a transaction at SNAPSHOT, which has shown its snapshot")]
    public async Task ExecuteAsync_SnapshotTransaction_ShouldRefuseAsync()
    {
        // Arrange
        await using var test = await StartAsync();
        test.Change("UPDATE t SET v = 10 WHERE id = 1");
        await using var transaction = await test.Session.BeginTransactionAsync(IsolationLevel.Snapshot, test.Token);

        // Act
        var failure = await Should.ThrowAsync<DatabaseTransactionAbortedException>(async () =>
            await test.Session.ExecuteAsync("UPDATE t SET v = grow(v) WHERE id = 1", cancellationToken: test.Token));

        // Assert
        failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS04005");
        test.Calls.ShouldBe(1);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Begin again: Should keep the earlier work of a READ COMMITTED transaction")]
    public async Task ExecuteAsync_ReadCommittedTransaction_ShouldKeepItsEarlierWorkAsync()
    {
        // Arrange
        await using var test = await StartAsync();
        test.Change("UPDATE t SET v = 10 WHERE id = 2");
        await using var transaction = await test.Session.BeginTransactionAsync(IsolationLevel.ReadCommitted, test.Token);
        await test.Session.ExecuteAsync("UPDATE t SET v = 50 WHERE id = 1", cancellationToken: test.Token);
        await test.Session.ExecuteAsync("INSERT INTO t VALUES (9, 9)", cancellationToken: test.Token);

        // Act
        (await test.Session.ExecuteAsync("UPDATE t SET v = grow(v) WHERE id > 0", cancellationToken: test.Token)).AffectedCount.ShouldBe(5);
        await transaction.CommitAsync(test.Token);

        // Assert
        (await test.ValuesAsync("SELECT v FROM t ORDER BY id")).ShouldBe([0, 51, 11, 4, 5, 10]);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Begin again: Should wait for the version of now under one timeout")]
    [InlineData("statement", false)]
    [InlineData("statement", true)]
    [InlineData("lock", false)]
    [InlineData("lock", true)]
    [InlineData("caller", false)]
    [InlineData("caller", true)]
    public async Task ExecuteAsync_LatestVersionStaysLocked_ShouldEndWithTheTimeoutAsync(string limit, bool readCommitted)
    {
        // Arrange: another transaction replaces the row and commits. A third one holds the new version.
        await using var test = await StartAsync();
        await using var holder = await test.Database.CreateSessionAsync(test.Token);
        test.Row = () =>
        {
            test.Row = null;
            test.RunOther("UPDATE t SET v = 10 WHERE id = 1");
            holder.BeginTransactionAsync(IsolationLevel.ReadCommitted, test.Token).AsTask().GetAwaiter().GetResult();
            holder.ExecuteAsync("UPDATE t SET v = 20 WHERE id = 1", cancellationToken: test.Token).AsTask().GetAwaiter().GetResult();
        };
        await using var transaction = readCommitted ? await test.Session.BeginTransactionAsync(IsolationLevel.ReadCommitted, test.Token) : null;
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(test.Token);
        if (limit == "statement") { test.Session.StatementTimeout = TimeSpan.FromSeconds(3); }
        if (limit == "lock") { test.Session.LockTimeout = TimeSpan.FromMilliseconds(400); }
        using var waits = new LockWaitListener(test.Database.Name);
        if (limit == "caller") { waits.Observed = written => { if (written.EventName == "LockWaitStart") { caller.CancelAfter(50); } }; }

        // Act
        var failure = await Record.ExceptionAsync(async () => await test.Session.ExecuteAsync("UPDATE t SET v = grow(v) WHERE id < 2", cancellationToken: caller.Token));

        // Assert: the first run locked both rows. Only a cancelled statement of a transaction keeps them.
        if (limit == "caller") { failure.ShouldNotBeNull().ShouldBeAssignableTo<OperationCanceledException>(); }
        else { failure.ShouldBeAssignableTo<DatabaseException>()!.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe(limit == "lock" ? "CS04044" : "CS05043"); }
        if (limit != "caller" || !readCommitted)
        {
            await test.ExecuteAsync("UPDATE t SET v = 5 WHERE id = 0");
        }
        await holder.CurrentTransaction!.CommitAsync(test.Token);
        test.Session.StatementTimeout = test.Session.LockTimeout = null;
        (await test.Session.ExecuteAsync("UPDATE t SET v = v + 1 WHERE id = 1", cancellationToken: test.Token)).AffectedCount.ShouldBe(1);
        if (transaction is not null) { await transaction.CommitAsync(test.Token); }
        (await test.ValuesAsync("SELECT v FROM t WHERE id = 1")).ShouldBe([21]);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Begin again: Should give back the rows of every try when a wait ends with the timeout")]
    public async Task ExecuteAsync_TimeoutAfterAnEarlierTry_ShouldGiveBackItsRowsAsync()
    {
        // Arrange: the first run loses row 1 and waits for it. The second one loses row 3, and an open transaction has
        // locked the new version of that row, but not its key.
        await using var test = await StartAsync();
        await using var holder = await test.Database.CreateSessionAsync(test.Token);
        await holder.BeginTransactionAsync(IsolationLevel.ReadCommitted, test.Token);
        test.Row = () =>
        {
            if (test.Calls == 1) { test.RunOther("UPDATE t SET v = 10 WHERE id = 1"); }
            else if (test.Calls == 3)
            {
                test.RunOther("UPDATE t SET v = 30 WHERE id = 3");
                Task.Run(() => test.ValuesAsync("SELECT v FROM t WHERE id = 3 FOR UPDATE", holder)).GetAwaiter().GetResult();
            }
        };
        await using var transaction = await test.Session.BeginTransactionAsync(IsolationLevel.ReadCommitted, test.Token);
        test.Session.LockTimeout = TimeSpan.FromMilliseconds(400);
        test.Other.LockTimeout = TimeSpan.FromSeconds(5);

        // Act
        var failure = await Record.ExceptionAsync(async () => await test.Session.ExecuteAsync("UPDATE t SET v = grow(v) WHERE id IN (1, 3)", cancellationToken: test.Token));

        // Assert: the transaction is still open, and row 1 is free.
        failure.ShouldBeAssignableTo<DatabaseException>()!.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS04044");
        test.Session.LastRepeats.ShouldBe(1);
        await test.ExecuteAsync("UPDATE t SET v = 5 WHERE id = 1");
        await holder.CurrentTransaction!.RollbackAsync(test.Token);
        await transaction.CommitAsync(test.Token);
        (await test.ValuesAsync("SELECT v FROM t WHERE id IN (1, 3) ORDER BY id")).ShouldBe([5, 30]);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Begin again: Should follow the row to the version that the last writer commits")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExecuteAsync_ReplacedDuringTheWait_ShouldFollowTheRowAsync(bool readCommitted)
    {
        // Arrange
        await using var test = await StartAsync();
        await using var holder = await test.Database.CreateSessionAsync(test.Token);
        using var waits = new LockWaitListener(test.Database.Name);
        test.Row = () =>
        {
            test.Row = null;
            test.RunOther("UPDATE t SET v = 10 WHERE id = 1");
            holder.BeginTransactionAsync(IsolationLevel.ReadCommitted, test.Token).AsTask().GetAwaiter().GetResult();
            holder.ExecuteAsync("UPDATE t SET v = 20 WHERE id = 1", cancellationToken: test.Token).AsTask().GetAwaiter().GetResult();
            holder.ExecuteAsync("UPDATE t SET v = 30 WHERE id = 1", cancellationToken: test.Token).AsTask().GetAwaiter().GetResult();
            waits.Observed = written =>
            {
                if (written.EventName != "LockWaitStart") { return; }
                waits.Observed = null;
                _ = Task.Run(() => holder.CurrentTransaction!.CommitAsync(test.Token).AsTask());
            };
        };
        await using var transaction = readCommitted ? await test.Session.BeginTransactionAsync(IsolationLevel.ReadCommitted, test.Token) : null;

        // Act
        var result = await test.Session.ExecuteAsync("UPDATE t SET v = grow(v) WHERE id = 1", cancellationToken: test.Token);
        if (transaction is not null) { await transaction.CommitAsync(test.Token); }

        // Assert: one wait for the row was enough.
        result.AffectedCount.ShouldBe(1);
        test.Calls.ShouldBe(2);
        test.Session.LastRepeats.ShouldBe(1);
        (await test.ValuesAsync("SELECT v FROM t WHERE id = 1")).ShouldBe([31]);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Begin again: Should hold no old version while it waits for the new one")]
    public async Task ExecuteAsync_WaitForTheNewVersion_ShouldHoldNoOldOneAsync()
    {
        // Arrange: the statement loses row 1 and waits for the version that the holder has locked. The reader sees the
        // old version.
        await using var test = await StartAsync();
        await using var holder = await test.Database.CreateSessionAsync(test.Token);
        await using var reader = await test.Database.CreateSessionAsync(test.Token);
        using var waits = new LockWaitListener(test.Database.Name);
        await reader.BeginTransactionAsync(IsolationLevel.Snapshot, test.Token);
        (await test.ValuesAsync("SELECT v FROM t WHERE id = 1", reader)).ShouldBe([1]);
        await holder.BeginTransactionAsync(IsolationLevel.ReadCommitted, test.Token);
        test.Row = () =>
        {
            test.Row = null;
            test.RunOther("UPDATE t SET v = 10 WHERE id = 1");
            Task.Run(() => test.ValuesAsync("SELECT v FROM t WHERE id = 1 FOR UPDATE", holder)).GetAwaiter().GetResult();
        };
        await using var transaction = await test.Session.BeginTransactionAsync(IsolationLevel.ReadCommitted, test.Token);
        var waiting = Task.Run(() => test.Session.ExecuteAsync("UPDATE t SET v = grow(v) WHERE id = 1", cancellationToken: test.Token).AsTask());
        await waits.WaitForWaitAsync(transaction.Context.Sequence, test.Token);

        // Act
        var failure = await Record.ExceptionAsync(() => test.ValuesAsync("SELECT v FROM t WHERE id = 1 FOR UPDATE NOWAIT", reader));
        await holder.CurrentTransaction!.CommitAsync(test.Token);
        await waiting;
        await transaction.CommitAsync(test.Token);

        // Assert: the reader had the lock of the old version at once and found the row changed.
        failure.ShouldBeAssignableTo<DatabaseException>()!.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS04064");
        (await test.ValuesAsync("SELECT v FROM t WHERE id = 1")).ShouldBe([11]);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Begin again: Should give up its row when the lock would close a cycle")]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task ExecuteAsync_RowClosesACycle_ShouldReleaseItAndSucceedAsync(bool duringTheWait, bool readCommitted)
    {
        // Arrange: the second run holds row 1, for which the first one waited. The holder takes row 0 and wants row 1.
        await using var test = await StartAsync();
        await using var holder = await test.Database.CreateSessionAsync(test.Token);
        await holder.BeginTransactionAsync(IsolationLevel.ReadCommitted, test.Token);
        await using var transaction = readCommitted ? await test.Session.BeginTransactionAsync(IsolationLevel.ReadCommitted, test.Token) : null;
        using var waits = new LockWaitListener(test.Database.Name);
        Task<int[]>? wanting = null;
        async Task HoldAsync()
        {
            (await test.ValuesAsync("SELECT id FROM t WHERE id = 0 FOR UPDATE", holder)).ShouldBe([0]);
            wanting = Task.Run(() => test.ValuesAsync("SELECT id FROM t WHERE id = 1 FOR UPDATE", holder));
            await waits.WaitForWaitAsync(holder.CurrentTransaction!.Context.Sequence, test.Token);
        }

        test.Row = () =>
        {
            test.RunOther("UPDATE t SET v = 10 WHERE id = 1");
            test.Row = () =>
            {
                if (test.Session.LastRepeats == 0) { return; }
                test.Row = null;
                if (duringTheWait)
                {
                    test.RunOther("UPDATE t SET v = 20 WHERE id = 0");
                    test.Session.ConflictFound = HoldAsync;
                }
                else { HoldAsync().GetAwaiter().GetResult(); }
            };
        };

        // Act
        var pending = test.Session.ExecuteAsync("UPDATE t SET v = grow(v) WHERE id < 2", cancellationToken: test.Token).AsTask();
        while (wanting is null) { await Task.Delay(5, test.Token); }
        (await wanting).ShouldBe([1]);
        test.Session.ConflictFound = null;
        await holder.CurrentTransaction!.CommitAsync(test.Token);

        // Assert
        (await pending).AffectedCount.ShouldBe(2);
        if (transaction is not null) { await transaction.CommitAsync(test.Token); }
        (await test.ValuesAsync("SELECT v FROM t WHERE id < 2 ORDER BY id")).ShouldBe([duringTheWait ? 21 : 1, 11]);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Begin again: Should give back its locks when they close a cycle, and succeed")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExecuteAsync_OwnLocksCloseACycle_ShouldReleaseThemAndSucceedAsync(bool readCommitted)
    {
        // Arrange: the statement has row 0 and waits for row 1. Then somebody who has row 2 waits for row 0.
        await using var test = await StartAsync();
        await using var first = await test.Database.CreateSessionAsync(test.Token);
        await using var second = await test.Database.CreateSessionAsync(test.Token);
        await first.BeginTransactionAsync(IsolationLevel.ReadCommitted, test.Token);
        await second.BeginTransactionAsync(IsolationLevel.ReadCommitted, test.Token);
        (await test.ValuesAsync("SELECT id FROM t WHERE id = 1 FOR UPDATE", first)).ShouldBe([1]);
        (await test.ValuesAsync("SELECT id FROM t WHERE id = 2 FOR UPDATE", second)).ShouldBe([2]);
        await using var transaction = readCommitted ? await test.Session.BeginTransactionAsync(IsolationLevel.ReadCommitted, test.Token) : null;
        using var waits = new LockWaitListener(test.Database.Name);
        var waiting = new TaskCompletionSource();
        waits.Observed = written => { if (written.EventName == "LockWaitStart") { waiting.TrySetResult(); } };
        var pending = Task.Run(() => test.Session.ExecuteAsync("UPDATE t SET v = v + 10 WHERE id < 3", cancellationToken: test.Token).AsTask());
        await waiting.Task.WaitAsync(test.Token);
        var wanting = Task.Run(() => test.ValuesAsync("SELECT id FROM t WHERE id = 0 FOR UPDATE", second));
        await waits.WaitForWaitAsync(second.CurrentTransaction!.Context.Sequence, test.Token);

        // Act: the statement gets row 1 and asks for row 2, which closes the cycle.
        await first.CurrentTransaction!.CommitAsync(test.Token);
        (await wanting.WaitAsync(test.Token)).ShouldBe([0]);
        await second.CurrentTransaction!.CommitAsync(test.Token);
        var result = await pending;
        if (transaction is not null) { await transaction.CommitAsync(test.Token); }

        // Assert
        result.AffectedCount.ShouldBe(3);
        test.Session.LastRepeats.ShouldBe(1);
        (await test.ValuesAsync("SELECT v FROM t ORDER BY id")).ShouldBe([10, 11, 12, 3, 4]);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Begin again: Should end with the second deadlock in a row when an earlier statement has the lock")]
    public async Task ExecuteAsync_EarlierLockClosesTheFirstCycle_ShouldTryOnceMoreAsync()
    {
        // Arrange: the transaction has row 0 and the holder waits for it. No lock of the statement keeps that cycle closed.
        await using var test = await StartAsync();
        await using var holder = await test.Database.CreateSessionAsync(test.Token);
        await holder.BeginTransactionAsync(IsolationLevel.ReadCommitted, test.Token);
        (await test.ValuesAsync("SELECT id FROM t WHERE id = 1 FOR UPDATE", holder)).ShouldBe([1]);
        await using var transaction = await test.Session.BeginTransactionAsync(IsolationLevel.ReadCommitted, test.Token);
        await test.Session.ExecuteAsync("UPDATE t SET v = 20 WHERE id = 0", cancellationToken: test.Token);
        using var waits = new LockWaitListener(test.Database.Name);
        var wanting = Task.Run(() => test.ValuesAsync("SELECT id FROM t WHERE id = 0 FOR UPDATE", holder));
        await waits.WaitForWaitAsync(holder.CurrentTransaction!.Context.Sequence, test.Token);

        // Act
        var failure = await Record.ExceptionAsync(async () => await test.Session.ExecuteAsync("UPDATE t SET v = 10 WHERE id = 1", cancellationToken: test.Token));

        // Assert
        failure.ShouldBeAssignableTo<DatabaseException>()!.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS04065");
        test.Session.LastRepeats.ShouldBe(1);
        await transaction.RollbackAsync(test.Token);
        (await wanting).ShouldBe([0]);
        await holder.CurrentTransaction!.CommitAsync(test.Token);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Begin again: Should end with the deadlock when a lock of an earlier statement closes the cycle")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExecuteAsync_EarlierLockClosesACycle_ShouldEndWithTheDeadlockAsync(bool duringTheWait)
    {
        // Arrange: the transaction has row 2. The holder takes a row that the statement needs, and wants row 2.
        int held = duringTheWait ? 1 : 3;
        await using var test = await StartAsync();
        await using var holder = await test.Database.CreateSessionAsync(test.Token);
        await holder.BeginTransactionAsync(IsolationLevel.ReadCommitted, test.Token);
        await using var transaction = await test.Session.BeginTransactionAsync(IsolationLevel.ReadCommitted, test.Token);
        await test.Session.ExecuteAsync("UPDATE t SET v = 20 WHERE id = 2", cancellationToken: test.Token);
        using var waits = new LockWaitListener(test.Database.Name);
        Task<int[]>? wanting = null;
        async Task HoldAsync()
        {
            test.Session.ConflictFound = null;
            (await test.ValuesAsync($"SELECT id FROM t WHERE id = {held} FOR UPDATE", holder)).ShouldBe([held]);
            wanting = Task.Run(() => test.ValuesAsync("SELECT id FROM t WHERE id = 2 FOR UPDATE", holder));
            await waits.WaitForWaitAsync(holder.CurrentTransaction!.Context.Sequence, test.Token);
        }

        test.Row = () =>
        {
            test.RunOther("UPDATE t SET v = 10 WHERE id = 1");
            test.Row = null;
            if (duringTheWait) { test.Session.ConflictFound = HoldAsync; }
            else
            {
                test.Row = () =>
                {
                    if (test.Session.LastRepeats == 0) { return; }
                    test.Row = null;
                    HoldAsync().GetAwaiter().GetResult();
                };
            }
        };

        // Act
        var failure = await Record.ExceptionAsync(async () => await test.Session.ExecuteAsync("UPDATE t SET v = grow(v) WHERE id IN (1, 3)", cancellationToken: test.Token));

        // Assert: the statement gave back the row it waited for, and did not try the same cycle ten times.
        failure.ShouldBeAssignableTo<DatabaseException>()!.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS04065");
        test.Session.LastRepeats.ShouldBe(duringTheWait ? 1 : 2);
        await transaction.RollbackAsync(test.Token);
        (await wanting!).ShouldBe([2]);
        await holder.CurrentTransaction!.CommitAsync(test.Token);
        (await test.ValuesAsync("SELECT v FROM t WHERE id IN (1, 2) ORDER BY id")).ShouldBe([10, 2]);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Begin again: Should release the row it waited for when a later try fails")]
    public async Task ExecuteAsync_LaterTryFails_ShouldReleaseTheRowAsync()
    {
        // Arrange
        await using var test = await StartAsync();
        await using var transaction = await test.Session.BeginTransactionAsync(IsolationLevel.ReadCommitted, test.Token);
        test.Row = () =>
        {
            test.RunOther("UPDATE t SET v = 10 WHERE id = 1");
            test.Row = () => throw new InvalidOperationException("later");
        };

        // Act
        var failure = await Record.ExceptionAsync(async () => await test.Session.ExecuteAsync("UPDATE t SET v = grow(v) WHERE id = 1", cancellationToken: test.Token));

        // Assert
        failure.ShouldNotBeNull();
        test.Session.LastRepeats.ShouldBe(1);
        test.Other.LockTimeout = TimeSpan.FromSeconds(5);
        await test.ExecuteAsync("UPDATE t SET v = 11 WHERE id = 1");
        await transaction.CommitAsync(test.Token);
        (await test.ValuesAsync("SELECT v FROM t WHERE id = 1")).ShouldBe([11]);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Begin again: Should take back the stronger lock of a SELECT that fails in a later try")]
    public async Task ExecuteAsync_LaterTryOfALockingReadFails_ShouldTakeBackItsUpgradeAsync()
    {
        // Arrange: the transaction shares row 0. The first try makes that lock exclusive and loses row 1.
        await using var test = await StartAsync();
        await using var holder = await test.Database.CreateSessionAsync(test.Token);
        await using var transaction = await test.Session.BeginTransactionAsync(IsolationLevel.ReadCommitted, test.Token);
        (await test.ValuesAsync("SELECT id FROM t WHERE id = 0 FOR SHARE", test.Session)).ShouldBe([0]);
        test.Row = () =>
        {
            test.Row = null;
            test.RunOther("UPDATE t SET v = 10 WHERE id = 1");
            holder.BeginTransactionAsync(IsolationLevel.ReadCommitted, test.Token).AsTask().GetAwaiter().GetResult();
            test.ValuesAsync("SELECT id FROM t WHERE id = 1 FOR UPDATE", holder).GetAwaiter().GetResult().ShouldBe([1]);
        };

        // Act
        var failure = await Record.ExceptionAsync(async () => await test.ValuesAsync("SELECT id FROM t WHERE id < 2 AND grow(v) > 0 ORDER BY id FOR UPDATE NOWAIT", test.Session));

        // Assert: another session can share row 0 again.
        failure.ShouldBeAssignableTo<DatabaseException>()!.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS04077");
        test.Session.LastRepeats.ShouldBe(1);
        (await test.ValuesAsync("SELECT id FROM t WHERE id = 0 FOR SHARE NOWAIT")).ShouldBe([0]);
        await holder.CurrentTransaction!.CommitAsync(test.Token);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Begin again: Should take back the rows an INSERT wrote before it lost its parent")]
    public async Task ExecuteAsync_InsertLosesAfterItsFirstBatch_ShouldInsertEachRowOnceAsync()
    {
        // Arrange: the source has more rows than one batch, and the parent of the last row changes after the first batch.
        await using var test = await StartAsync();
        await test.ExecuteAsync("CREATE TABLE c (id INT PRIMARY KEY, p INT REFERENCES t (id))");
        await test.ExecuteAsync("CREATE TABLE source (id INT PRIMARY KEY, p INT)");
        await test.ExecuteAsync("INSERT INTO source SELECT a.id * 1000 + b.id * 200 + c.id * 40 + d.id * 8 + e.id, 2 FROM t a CROSS JOIN t b CROSS JOIN t c CROSS JOIN t d CROSS JOIN t e");
        await test.ExecuteAsync("INSERT INTO source VALUES (9999, 1)");
        test.Row = () =>
        {
            if (test.Calls != 2000) { return; }
            test.Row = null;
            test.RunOther("UPDATE t SET v = 10 WHERE id = 1");
        };

        // Act
        var result = await test.Session.ExecuteAsync("INSERT INTO c SELECT id, p FROM source WHERE grow(id) > 0 ORDER BY id", cancellationToken: test.Token);

        // Assert
        int rows = (await test.ValuesAsync("SELECT COUNT(*) FROM source"))[0];
        result.AffectedCount.ShouldBe(rows);
        test.Session.LastRepeats.ShouldBe(1);
        (await test.ValuesAsync("SELECT COUNT(*) FROM c")).ShouldBe([rows]);
        (await test.ValuesAsync("SELECT COUNT(DISTINCT id) FROM c")).ShouldBe([rows]);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Begin again: Should write each row once when a statement of many batches begins again")]
    [InlineData("UPDATE c SET n = n + 1, p = CASE WHEN id = 3000 THEN 1 + grow(id) * 0 ELSE 2 END", "UPDATE t SET v = 10 WHERE id = 1", false, 3000, 3000)]
    [InlineData("UPDATE c SET n = n + 1, p = CASE WHEN id = 3000 THEN 1 + grow(id) * 0 ELSE 2 END", "UPDATE t SET v = 10 WHERE id = 1", true, 3000, 3000)]
    [InlineData("UPDATE c SET n = n + 1 WHERE CASE WHEN id = 1 THEN grow(id) ELSE 1 END > 0", "UPDATE c SET n = 5 WHERE id = 2900", false, 3000, 3005)]
    [InlineData("UPDATE c SET n = n + 1 WHERE CASE WHEN id = 1 THEN grow(id) ELSE 1 END > 0", "UPDATE c SET n = 5 WHERE id = 2900", true, 3000, 3005)]
    [InlineData("DELETE FROM c WHERE n = 0 AND CASE WHEN id = 1 THEN grow(id) ELSE 1 END > 0", "UPDATE c SET n = 5 WHERE id = 2900", false, 2999, 5)]
    [InlineData("DELETE FROM c WHERE n = 0 AND CASE WHEN id = 1 THEN grow(id) ELSE 1 END > 0", "UPDATE c SET n = 5 WHERE id = 2900", true, 2999, 5)]
    public async Task ExecuteAsync_BatchesLoseARow_ShouldWriteEachRowOnceAsync(string statement, string change, bool readCommitted, int affected, int sum)
    {
        // Arrange: a row changes after the search met the first one, or a parent after two batches are written.
        await using var test = await StartAsync();
        await test.ExecuteAsync("CREATE TABLE c (id INT PRIMARY KEY, p INT REFERENCES t (id), n INT)");
        await test.ExecuteAsync("INSERT INTO c SELECT i, 2, 0 FROM generate_series(1, 3000) s(i)");
        await using var transaction = readCommitted ? await test.Session.BeginTransactionAsync(IsolationLevel.ReadCommitted, test.Token) : null;
        test.Change(change);

        // Act
        var result = await test.Session.ExecuteAsync(statement, cancellationToken: test.Token);
        if (transaction is not null) { await transaction.CommitAsync(test.Token); }

        // Assert: the last two statements would wait for a lock that is left behind.
        result.AffectedCount.ShouldBe(affected);
        test.Session.LastRepeats.ShouldBe(1);
        (await test.ValuesAsync("SELECT SUM(n) FROM c")).ShouldBe([sum]);
        await test.ExecuteAsync("UPDATE c SET n = 1");
        await test.ExecuteAsync("UPDATE t SET v = 11");
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Begin again: Should lose no update of 8 clients that write many batches")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExecuteAsync_ManyClientsWriteBatches_ShouldLoseNoUpdateAsync(bool readCommitted)
    {
        // Arrange
        await using var test = await StartAsync();
        await test.ExecuteAsync("CREATE TABLE c (id INT PRIMARY KEY, n INT)");
        await test.ExecuteAsync("INSERT INTO c SELECT i, 0 FROM generate_series(1, 2500) s(i)");
        var sessions = new List<SqlDatabaseSession>();
        for (int client = 0; client < 8; client++) { sessions.Add(await test.Database.CreateSessionAsync(test.Token)); }

        // Act
        await Task.WhenAll(sessions.Select(session => Task.Run(async () =>
        {
            for (int count = 0; count < 3; count++)
            {
                await using var transaction = readCommitted ? await session.BeginTransactionAsync(IsolationLevel.ReadCommitted, test.Token) : null;
                (await session.ExecuteAsync("UPDATE c SET n = n + 1", cancellationToken: test.Token)).AffectedCount.ShouldBe(2500);
                if (transaction is not null) { await transaction.CommitAsync(test.Token); }
            }
        }, test.Token)));

        // Assert
        (await test.ValuesAsync("SELECT MIN(n) FROM c")).ShouldBe([24]);
        (await test.ValuesAsync("SELECT MAX(n) FROM c")).ShouldBe([24]);
        foreach (var session in sessions) { await session.DisposeAsync(); }
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Begin again: Should stay in its transaction when a control statement is refused during the wait")]
    [InlineData("BEGIN")]
    [InlineData("COMMIT")]
    [InlineData("SAVEPOINT a")]
    public async Task ExecuteAsync_RefusedControlDuringTheWait_ShouldStayInItsTransactionAsync(string control)
    {
        // Arrange
        await using var test = await StartAsync();
        test.Change("UPDATE t SET v = 10 WHERE id = 1");
        await using var transaction = await test.Session.BeginTransactionAsync(IsolationLevel.ReadCommitted, test.Token);
        bool refused = false;
        test.Session.ConflictFound = async () =>
        {
            test.Session.ConflictFound = null;
            try { refused = (await test.Session.ExecuteAsync(control, cancellationToken: test.Token)).Diagnostics.Count > 0; }
            catch (Exception exception) when (exception is InvalidOperationException or DatabaseException) { refused = true; }
        };

        // Act
        var result = await test.Session.ExecuteAsync("UPDATE t SET v = grow(v) WHERE id = 1", cancellationToken: test.Token);

        // Assert
        refused.ShouldBeTrue();
        result.AffectedCount.ShouldBe(1);
        (await test.ValuesAsync("SELECT v FROM t WHERE id = 1")).ShouldBe([10]);
        await transaction.RollbackAsync(test.Token);
        (await test.ValuesAsync("SELECT v FROM t WHERE id = 1")).ShouldBe([10]);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Begin again: Should report the end of the transaction or the database during the wait")]
    [InlineData("rollback", true, "CK04005")]
    [InlineData("ROLLBACK", true, "CK04005")]
    [InlineData("close", true, "CS04005")]
    [InlineData("close", false, "CS04005")]
    public async Task ExecuteAsync_EndedDuringTheWait_ShouldReportTheEndAsync(string end, bool readCommitted, string code)
    {
        // Arrange
        await using var test = await StartAsync();
        test.Change("UPDATE t SET v = 10 WHERE id = 1");
        await using var transaction = readCommitted ? await test.Session.BeginTransactionAsync(IsolationLevel.ReadCommitted, test.Token) : null;
        test.Session.ConflictFound = async () =>
        {
            test.Session.ConflictFound = null;
            switch (end)
            {
                case "rollback": await transaction!.RollbackAsync(test.Token); break;
                case "ROLLBACK": await test.Session.ExecuteAsync(end, cancellationToken: test.Token); break;
                default: await test.Database.DisposeAsync(); break;
            }
        };

        // Act
        var failure = await Record.ExceptionAsync(async () => await test.Session.ExecuteAsync("UPDATE t SET v = grow(v) WHERE id = 1", cancellationToken: test.Token));

        // Assert
        failure.ShouldBeAssignableTo<DatabaseException>()!.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe(code);
        test.Calls.ShouldBe(1);
        if (end != "close") { (await test.ValuesAsync("SELECT v FROM t WHERE id = 1")).ShouldBe([10]); }
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Begin again: Should give each try the whole memory budget")]
    public async Task ExecuteAsync_LargeStatementChangedMeanwhile_ShouldFitTheBudgetAsync()
    {
        // Arrange: one run needs more than half of the budget.
        await using var test = await StartAsync(memory: 1_000_000);
        await test.ExecuteAsync("INSERT INTO t SELECT a.id * 1000 + b.id * 100 + c.id * 10 + d.id + 10000, 1 FROM t a CROSS JOIN t b CROSS JOIN t c CROSS JOIN t d");
        test.Change("UPDATE t SET v = 10 WHERE id = 4");

        // Act
        var result = await test.Session.ExecuteAsync("UPDATE t SET v = v + 1 WHERE id IN (SELECT id FROM t WHERE grow(v) > 0)", cancellationToken: test.Token);

        // Assert
        result.AffectedCount.ShouldBe(630);
        test.Session.LastRepeats.ShouldBe(1);
    }

    private static async Task<BeginAgainTest> StartAsync(int? memory = null)
    {
        var test = new BeginAgainTest(memory);
        await test.StartAsync();
        return test;
    }

    private sealed class BeginAgainTest : IAsyncDisposable
    {
        private readonly CancellationTokenSource _timeout = new(TimeSpan.FromSeconds(60));
        private readonly SqlDatabaseEngine _engine;

        internal BeginAgainTest(int? memory)
        {
            var builder = SqlDatabaseEngine.CreateBuilder("again");
            if (memory is { } budget) { builder.Options.StatementMemoryBudget = budget; }
            builder.Functions.Add(SqlScalarFunction.Create("grow", (int value) => { Calls++; Row?.Invoke(); return value + 1; }));
            _engine = builder.Build();
        }

        internal CancellationToken Token => _timeout.Token;
        internal SqlDatabase Database { get; private set; } = null!;
        internal SqlDatabaseSession Session { get; private set; } = null!;
        internal SqlDatabaseSession Other { get; private set; } = null!;

        /// <summary>
        /// Gets how often a statement called the function.
        /// </summary>
        internal int Calls { get; private set; }

        /// <summary>
        /// Gets or sets what happens while a statement calls the function.
        /// </summary>
        internal Action? Row { get; set; }

        internal async Task StartAsync()
        {
            Database = await _engine.CreateDatabaseAsync("app", Token);
            Session = await Database.CreateSessionAsync(Token);
            Other = await Database.CreateSessionAsync(Token);
            await ExecuteAsync("CREATE TABLE t (id INT PRIMARY KEY, v INT)");
            await ExecuteAsync("CREATE INDEX ix_v ON t (v)");
            await ExecuteAsync("INSERT INTO t VALUES (0, 0), (1, 1), (2, 2), (3, 3), (4, 4)");
            await ExecuteAsync("CREATE TABLE s (id INT PRIMARY KEY, n INT)");
            await ExecuteAsync("INSERT INTO s VALUES (1, 100), (3, 102)");
        }

        // Another session commits the changes when the statement calls the function for the first time.
        internal void Change(params string[] changes)
            => Row = () =>
            {
                Row = null;
                foreach (string change in changes) { RunOther(change); }
            };

        internal void RunOther(string sql)
            => Task.Run(() => Other.ExecuteAsync(sql, cancellationToken: Token).AsTask()).GetAwaiter().GetResult();

        internal async Task ExecuteAsync(string sql) => await Other.ExecuteAsync(sql, cancellationToken: Token);

        internal async Task<int[]> ValuesAsync(string sql, SqlDatabaseSession? session = null)
        {
            await using var rows = (DatabaseResultSet)await (session ?? Other).ExecuteAsync(sql, cancellationToken: Token);
            var values = new List<int>();
            await foreach (var row in rows.GetRowsAsync(Token)) { values.Add(Convert.ToInt32(row.GetValue(0), CultureInfo.InvariantCulture)); }
            return [.. values];
        }

        public async ValueTask DisposeAsync()
        {
            await Session.DisposeAsync();
            await Other.DisposeAsync();
            await _engine.DisposeAsync();
            _timeout.Dispose();
        }
    }
}
