using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Internal;
using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Sql.Tests.TestObjects;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Tests;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Sql.Tests;

/// <summary>
/// A rollback takes back the rows that a transaction wrote before the transaction has ended, and so does the close
/// of the database. A statement that still runs then reads fewer rows. It reports the end, as a statement that
/// meets the end when it starts does, and never returns the rows, the count or the number of changed rows that it found.
/// </summary>
[Collection(SqlLockWaitCollection.Name)]
public sealed class SqlResultAfterEndTests
{
    private const int rows = 2000;

    private static readonly (string Name, string Sql, long Whole)[] _statements =
    [
        ("rows", "SELECT hold(id) FROM t", rows),
        ("sorted", "SELECT hold(id) FROM t ORDER BY v, id", rows),
        ("locking", "SELECT hold(id) FROM t FOR UPDATE", rows),
        ("explained", "EXPLAIN ANALYZE SELECT hold(id) FROM t FOR UPDATE", 0),
        ("count", "SELECT COUNT(*) FROM t WHERE hold(id) >= 0", rows),
        ("groups", "SELECT v, COUNT(*) FROM t WHERE hold(id) >= 0 GROUP BY v", 10),
        ("join", "SELECT a.id FROM t a JOIN t b ON a.id = b.id WHERE hold(a.id) >= 0", rows),
        ("subquery", "SELECT 1 WHERE EXISTS (SELECT id FROM t WHERE hold(id) = 1999)", 1),
        ("update", "UPDATE t SET v = v WHERE hold(id) = 1999", 1),
        ("returning", "UPDATE t SET v = v WHERE hold(id) = 1999 RETURNING id", 1),
        ("delete", "DELETE FROM t WHERE hold(id) = 1999", 1),
        ("insert", "INSERT INTO copy SELECT hold(id), v FROM t", rows),
    ];

    /// <summary>
    /// Every statement with a rollback, and three of them with every other end. READ COMMITTED also has a snapshot of its own per statement.
    /// </summary>
    public static IEnumerable<object[]> Cases()
    {
        foreach (var statement in _statements)
        {
            // A statement that writes waits for the rollback, and the kernel refuses its next step.
            yield return !Writes(statement.Name) ? [statement.Name, "rollback", "CK04006", IsolationLevel.Snapshot]
                : [statement.Name, "rolled back", "CS04005", IsolationLevel.Snapshot];
        }
        yield return ["rows", "rolled back", "CK04005", IsolationLevel.Snapshot];
        yield return ["rows", "rolled back", "CK04005", IsolationLevel.ReadCommitted];
        yield return ["rows", "rollback", "CK04006", IsolationLevel.ReadCommitted];
        foreach (string statement in new[] { "rows", "count", "update" })
        {
            yield return [statement, "session", "CS04005", IsolationLevel.Snapshot];
            yield return [statement, "close", "CS04005", IsolationLevel.Snapshot];
            yield return [statement, "drop", "CS04005", IsolationLevel.Snapshot];
        }
        yield return ["rows", "close", "CS04005", IsolationLevel.ReadCommitted];
    }

    /// <summary>
    /// The transaction ends between two rows of a statement, and its other rows are gone before the statement goes on.
    /// </summary>
    /// <param name="statement">The statement.</param>
    /// <param name="end">
    /// How the transaction ends: "rollback", a rollback that has taken back the rows and has not finished; "session", "close" and
    /// "drop", the same with the disposal of the session, and of the database, and with DROP DATABASE; "rolled back", a finished rollback.
    /// </param>
    /// <param name="code">The code of the error.</param>
    /// <param name="isolation">The isolation level of the transaction.</param>
    [Theory(DisplayName = "Cohesion Test [Sql] - Session: a statement whose transaction ends meanwhile reports the end")]
    [MemberData(nameof(Cases))]
    public async Task ExecuteAsync_TransactionEndsBetweenTwoRows_ShouldReportTheEndAsync(string statement, string end, string code, IsolationLevel isolation)
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var (_, sql, whole) = _statements.Single(candidate => candidate.Name == statement);
        Action row = () => { };
        var builder = SqlDatabaseEngine.CreateBuilder("ends");
        builder.Functions.Add(SqlScalarFunction.Create("hold", (int value) => { row(); return value; }));
        await using var engine = builder.Build();
        var database = await engine.CreateDatabaseAsync("app", timeout.Token);
        await using var session = await database.CreateSessionAsync(timeout.Token);
        await session.ExecuteAsync("CREATE TABLE t (id INT PRIMARY KEY, v INT)", cancellationToken: timeout.Token);
        await session.ExecuteAsync("CREATE TABLE copy (id INT, v INT)", cancellationToken: timeout.Token);
        await using var transaction = await session.BeginTransactionAsync(isolation, timeout.Token);
        using var held = new HeldEnd(database.Coordinator, transaction.Context);
        await session.ExecuteAsync("INSERT INTO t VALUES " + string.Join(',', Enumerable.Range(0, rows).Select(id => $"({id},{id % 10})")),
            cancellationToken: timeout.Token);
        if (statement is not ("delete" or "explained")) { (await CountAsync(session, sql, statement == "count", timeout.Token)).ShouldBe(whole); }
        row = held.Row;
        held.Arm(() => end switch
        {
            "session" => session.DisposeAsync(),
            "close" => database.DisposeAsync(),
            "drop" => engine.DropDatabaseAsync("app", timeout.Token),
            _ => transaction.RollbackAsync(timeout.Token),
        }, finish: end == "rolled back" || Writes(statement));

        // Act
        var failure = await Record.ExceptionAsync(async () => await session.ExecuteAsync(sql, cancellationToken: timeout.Token));

        // Assert
        held.Failure.ShouldBeNull();
        held.Reached.ShouldBeTrue();
        failure.ShouldBeAssignableTo<DatabaseException>()!.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe(code);
        await held.FinishAsync();
        if (end is "rollback" or "rolled back")
        {
            (await CountAsync(session, "SELECT COUNT(*) FROM t", scalar: true, timeout.Token)).ShouldBe(0);
        }
    }

    /// <summary>
    /// A statement fails after the start of a rollback. The error reports the end, and not that the savepoint of the statement is gone.
    /// </summary>
    /// <param name="sql">The statement.</param>
    /// <param name="damage">Whether the statement's own failure is a report of damage, which other code would search for and report.</param>
    /// <param name="kept">Whether the error carries the statement's own failure.</param>
    [Theory(DisplayName = "Cohesion Test [Sql] - Session: a statement that fails after its transaction began to end reports the end")]
    [InlineData("SELECT fail(id) FROM t", false, true)]
    [InlineData("SELECT fail(id) FROM t", true, false)]
    [InlineData("SELECT fail(id) FROM t FOR UPDATE", false, true)]
    [InlineData("EXPLAIN ANALYZE SELECT fail(id) FROM t FOR UPDATE", false, true)]
    [InlineData("INSERT INTO copy SELECT id, v FROM t", false, true)]
    [InlineData("INSERT INTO copy SELECT id, v FROM t", true, false)]
    public async Task ExecuteAsync_FailsAfterTheStartOfARollback_ShouldReportTheEndAsync(string sql, bool damage, bool kept)
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        Action row = () => { };
        var builder = SqlDatabaseEngine.CreateBuilder("ends");
        builder.Functions.Add(SqlScalarFunction.Create("fail", (int value) => { row(); return value; }));
        await using var engine = builder.Build();
        var database = await engine.CreateDatabaseAsync("app", timeout.Token);
        await using var session = await database.CreateSessionAsync(timeout.Token);
        await session.ExecuteAsync("CREATE TABLE t (id INT PRIMARY KEY, v INT)", cancellationToken: timeout.Token);
        await session.ExecuteAsync("CREATE TABLE copy (id INT, v INT)", cancellationToken: timeout.Token);
        await using var transaction = await session.BeginTransactionAsync(IsolationLevel.Snapshot, timeout.Token);
        using var held = new HeldEnd(database.Coordinator, transaction.Context);
        await session.ExecuteAsync("INSERT INTO t VALUES " + string.Join(',', Enumerable.Range(0, rows).Select(id => $"({id},{id % 10})")),
            cancellationToken: timeout.Token);
        row = () =>
        {
            held.Row();
            if (held.Reached) { throw damage ? new StorageCorruptionException("Own failure.") : new InvalidOperationException("Own failure."); }
        };
        held.Arm(() => transaction.RollbackAsync(timeout.Token), row: 1);
        // An INSERT SELECT fails after its first 1,024 rows, for which it has a savepoint.
        SqlPlanExecutor.BetweenInsertBatches = () => { row(); return Task.CompletedTask; };

        // Act
        Exception? failure;
        try { failure = await Record.ExceptionAsync(async () => await session.ExecuteAsync(sql, cancellationToken: timeout.Token)); }
        finally { SqlPlanExecutor.BetweenInsertBatches = null; }

        // Assert
        held.Failure.ShouldBeNull();
        held.Reached.ShouldBeTrue();
        failure.ShouldBeAssignableTo<DatabaseException>()!.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CK04006");
        DatabaseFailure.IsCorruption(failure!).ShouldBeFalse();
        DatabaseFailure.Walk(failure!).Any(error => error.Message.Contains("Own failure.", StringComparison.Ordinal)).ShouldBe(kept);
        await held.FinishAsync();
    }

    /// <summary>
    /// The caller cancels a statement outside a transaction while the database closes. The close has already ended the statement's
    /// own transaction, and the statement still reports the cancellation.
    /// </summary>
    /// <param name="sql">The statement.</param>
    [Theory(DisplayName = "Cohesion Test [Sql] - Session: a statement that its caller cancels while the database closes reports the cancellation")]
    [InlineData("SELECT stop(id) FROM t")]
    [InlineData("SELECT stop(id) FROM t FOR UPDATE")]
    [InlineData("INSERT INTO copy SELECT id, v FROM t")]
    public async Task ExecuteAsync_CancelledWhileTheDatabaseCloses_ShouldReportTheCancellationAsync(string sql)
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var caller = new CancellationTokenSource();
        Action row = () => { };
        var builder = SqlDatabaseEngine.CreateBuilder("ends");
        builder.Functions.Add(SqlScalarFunction.Create("stop", (int value) => { if (value == 1500) { row(); } return value; }));
        await using var engine = builder.Build();
        var database = await engine.CreateDatabaseAsync("app", timeout.Token);
        await using var session = await database.CreateSessionAsync(timeout.Token);
        await session.ExecuteAsync("CREATE TABLE t (id INT PRIMARY KEY, v INT)", cancellationToken: timeout.Token);
        await session.ExecuteAsync("CREATE TABLE copy (id INT, v INT)", cancellationToken: timeout.Token);
        await session.ExecuteAsync("INSERT INTO t VALUES " + string.Join(',', Enumerable.Range(0, rows).Select(id => $"({id},{id % 10})")),
            cancellationToken: timeout.Token);
        row = () =>
        {
            database.DisposeAsync().AsTask().Wait(timeout.Token);
            caller.Cancel();
        };
        SqlPlanExecutor.BetweenInsertBatches = () => { row(); return Task.CompletedTask; };

        // Act
        Exception? failure;
        try { failure = await Record.ExceptionAsync(async () => await session.ExecuteAsync(sql, cancellationToken: caller.Token)); }
        finally { SqlPlanExecutor.BetweenInsertBatches = null; }

        // Assert
        failure.ShouldNotBeNull().ShouldBeAssignableTo<OperationCanceledException>();
    }

    /// <summary>
    /// SET CONSTRAINTS waits for a lock and gets it. A rollback then takes back what the transaction wrote, before the check looks at it.
    /// The check has nothing to do, finds nothing wrong, or finds a row whose parent is already gone.
    /// </summary>
    /// <param name="mode">The new mode of the constraints. The check only runs for IMMEDIATE.</param>
    /// <param name="parent">Whether the row has a parent, which the rollback takes back first.</param>
    /// <param name="codes">The codes the error can have. CS04005 comes from the kernel, when the statement meets it before its own check.</param>
    [Theory(DisplayName = "Cohesion Test [Sql] - SET CONSTRAINTS: a statement whose transaction ends meanwhile reports the end")]
    [InlineData("DEFERRED", false, "CK04006")]
    [InlineData("IMMEDIATE", false, "CS04005")]
    [InlineData("IMMEDIATE", true, "CK04006 CS04005")]
    public async Task ExecuteAsync_TransactionEndsBeforeTheDeferredCheck_ShouldReportTheEndAsync(string mode, bool parent, string codes)
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var engine = SqlDatabaseEngine.Create("ends", new());
        var database = await engine.CreateDatabaseAsync($"set-constraints-{mode}-{parent}", timeout.Token);
        await using var session = await database.CreateSessionAsync(timeout.Token);
        foreach (string definition in new[]
        {
            "CREATE TABLE p (id INT PRIMARY KEY)",
            "CREATE TABLE c (id INT PRIMARY KEY, p INT, CONSTRAINT fk_c FOREIGN KEY (p) REFERENCES p (id) DEFERRABLE INITIALLY DEFERRED)",
            "CREATE TABLE other (id INT PRIMARY KEY, p INT, CONSTRAINT fk_other FOREIGN KEY (p) REFERENCES p (id) DEFERRABLE INITIALLY DEFERRED)",
        })
        { await session.ExecuteAsync(definition, cancellationToken: timeout.Token); }
        database.Catalog.TryGetTable("dbo", "other", out var other).ShouldBeTrue();
        var blocker = await database.Coordinator.BeginAsync(IsolationLevel.Snapshot, timeout.Token);
        await database.Coordinator.LockManager.AcquireAsync(blocker.Sequence, LockResource.Object(other!.ObjectId), LockMode.Exclusive, timeout.Token);
        using var waits = new LockWaitListener(database.Name);
        await using var transaction = await session.BeginTransactionAsync(IsolationLevel.Snapshot, timeout.Token);
        if (parent) { await session.ExecuteAsync("INSERT INTO c VALUES (1, 404)", cancellationToken: timeout.Token); }
        using var held = new HeldEnd(database.Coordinator, transaction.Context);
        await session.ExecuteAsync(parent ? "INSERT INTO p VALUES (404)" : "INSERT INTO c VALUES (1, 404)", cancellationToken: timeout.Token);
        held.Arm(() => transaction.RollbackAsync(timeout.Token));
        // The kernel writes this event on the thread of the statement, after it got the lock.
        waits.Observed = written =>
        {
            if (written.EventName == "LockWaitStop" && Equals(written.Payload![1], (long)transaction.Context.Sequence.Value)) { held.Start(); }
        };

        // Act
        var check = Task.Run(async () => await session.ExecuteAsync($"SET CONSTRAINTS fk_c, fk_other {mode}", cancellationToken: timeout.Token));
        await waits.WaitForWaitAsync(transaction.Context.Sequence, timeout.Token);
        await database.Coordinator.RollbackAsync(blocker, timeout.Token);
        var failure = await Record.ExceptionAsync(async () => await check);

        // Assert
        held.Failure.ShouldBeNull();
        held.Reached.ShouldBeTrue();
        codes.Split(' ').ShouldContain(failure.ShouldBeAssignableTo<DatabaseException>()!.Diagnostics.ShouldHaveSingleItem().Code);
        await held.FinishAsync();
    }

    /// <summary>
    /// COPY sends its rows while it reads them. It sends nothing after the start of the close of the database.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [Sql] - COPY: an export whose database closes meanwhile sends no more rows and reports the close")]
    public async Task CopyToAsync_DatabaseClosesBetweenTwoRows_ShouldReportTheCloseAsync()
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var engine = SqlDatabaseEngine.Create("ends", new());
        var database = await engine.CreateDatabaseAsync("app", timeout.Token);
        await using var session = await database.CreateSessionAsync(timeout.Token);
        await session.ExecuteAsync("CREATE TABLE t (id INT, v VARCHAR(100))", cancellationToken: timeout.Token);
        string filler = new('x', 100);
        await session.ExecuteAsync("INSERT INTO t VALUES " + string.Join(',', Enumerable.Range(0, rows).Select(id => $"({id},'{filler}')")),
            cancellationToken: timeout.Token);
        using var output = new MemoryStream();
        var close = Task.CompletedTask;
        long sent = 0;
        SqlPlanExecutor.CopyUnitRead = _ =>
        {
            if (output.Length == 0 || database.IsClosed) { return; }
            sent = output.Length;
            close = Task.Run(async () => await database.DisposeAsync());
            SpinWait.SpinUntil(() => database.IsClosed, TimeSpan.FromSeconds(30));
        };

        // Act
        Exception? failure;
        try { failure = await Record.ExceptionAsync(async () => await session.CopyToAsync("COPY t TO STDOUT", output, timeout.Token)); }
        finally { SqlPlanExecutor.CopyUnitRead = null; }

        // Assert
        failure.ShouldBeOfType<ObjectDisposedException>();
        sent.ShouldBeGreaterThan(0);
        output.Length.ShouldBe(sent);
        await close;
    }

    private static bool Writes(string statement) => statement is "update" or "returning" or "delete" or "insert";

    private static async Task<long> CountAsync(SqlDatabaseSession session, string sql, bool scalar, CancellationToken cancellationToken)
    {
        var result = await session.ExecuteAsync(sql, cancellationToken: cancellationToken);
        if (result is not DatabaseResultSet set) { return result.AffectedCount; }
        await using var _ = set;
        long count = 0;
        await foreach (var row in set.GetRowsAsync(cancellationToken)) { count += scalar ? row.GetInt64(0) : 1; }
        return count;
    }
}
