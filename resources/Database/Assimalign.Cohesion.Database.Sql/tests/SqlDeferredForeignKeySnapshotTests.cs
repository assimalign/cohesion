using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Sql.Tests.TestObjects;

namespace Assimalign.Cohesion.Database.Sql.Tests;

/// <summary>
/// A deferred foreign key checks at COMMIT, or at SET CONSTRAINTS IMMEDIATE, that the parent is live
/// and, under a fixed snapshot, that the snapshot saw a parent with the key (#2320). Another
/// session's committed change to the parent's other columns does not make the parent missing.
/// Sessions are ordered by awaiting each statement, by a lock-wait event or by the insert-batch hook.
/// </summary>
[Collection(SqlLockWaitCollection.Name)]
public sealed class SqlDeferredForeignKeySnapshotTests
{
    private const string Commit = "COMMIT";
    private const string Immediate = "SET CONSTRAINTS ALL IMMEDIATE";
    private const string RepeatableRead = "REPEATABLE READ";
    private const string ReadCommitted = "READ COMMITTED";

    public static IEnumerable<object[]> ParentTouchCases()
    {
        foreach (string shape in new[] { "single", "pair", "unique", "self", "clustered single", "clustered pair", "clustered unique", "clustered self" })
        {
            foreach (string isolation in new[] { RepeatableRead, ReadCommitted })
            {
                foreach (string order in new[] { "touch-after-insert", "touch-before-insert", "writer-first" })
                {
                    foreach (string validate in new[] { Commit, Immediate })
                    {
                        yield return new object[] { shape, isolation, order, validate };
                    }
                }
            }
        }
    }

    public static IEnumerable<object[]> RefusalCases()
    {
        foreach (string shape in new[] { "single", "pair", "clustered single", "clustered pair" })
        {
            foreach (string isolation in new[] { RepeatableRead, ReadCommitted })
            {
                foreach (string change in new[] { "delete", "rekey", "insert-after-snapshot" })
                {
                    foreach (string validate in new[] { Commit, Immediate })
                    {
                        yield return new object[] { shape, isolation, change, validate };
                    }
                }
            }
        }
    }

    public static IEnumerable<object[]> ReinsertCases()
    {
        foreach (string shape in new[] { "single", "pair", "unique", "self", "clustered single", "clustered pair", "clustered unique", "clustered self" })
        {
            foreach (string isolation in new[] { RepeatableRead, ReadCommitted })
            {
                foreach (string validate in new[] { Commit, Immediate })
                {
                    yield return new object[] { shape, isolation, validate };
                }
            }
        }
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Deferred snapshot check: a committed update of the parent's other columns keeps the reference (#2320)")]
    [MemberData(nameof(ParentTouchCases))]
    public async Task ExecuteAsync_ParentOtherColumnsUpdated_ShouldAcceptReference(string shape, string isolation, string order, string validate)
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        var sql = Statements.For(shape);
        await using var engine = SqlDatabaseEngine.Create("deferred-snapshot-touch", new());
        var database = await engine.CreateDatabaseAsync("db", token);
        await using var child = await database.CreateSessionAsync(token);
        await using var other = await database.CreateSessionAsync(token);
        await ExecuteAsync(other, token, sql.Create);
        await ExecuteAsync(other, token, sql.Parent);
        if (order == "writer-first")
        {
            await ExecuteAsync(other, token, "BEGIN ISOLATION LEVEL READ COMMITTED", sql.Touch);
        }
        await ExecuteAsync(child, token, "BEGIN ISOLATION LEVEL " + isolation, sql.Count);
        if (order == "touch-before-insert") { await ExecuteAsync(other, token, sql.Touch); }
        await ExecuteAsync(child, token, sql.Child);
        if (order == "touch-after-insert") { await ExecuteAsync(other, token, sql.Touch); }
        if (order == "writer-first") { await ExecuteAsync(other, token, Commit); }

        // Act
        await ExecuteAsync(child, token, validate);
        if (validate == Immediate)
        {
            child.CurrentTransaction.ShouldNotBeNull().PendingForeignKeyCount.ShouldBe(0);
            await ExecuteAsync(child, token, Commit);
        }

        // Assert
        child.CurrentTransaction.ShouldBeNull();
        (await ScalarAsync(other, sql.Count, token)).ShouldBe(1L);
        (await ScalarAsync(other, sql.Version, token)).ShouldBe(1);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Deferred snapshot check: validation waits for an update of the parent's other columns, then accepts (#2320)")]
    [InlineData("single", RepeatableRead, Commit)]
    [InlineData("single", RepeatableRead, Immediate)]
    [InlineData("single", ReadCommitted, Commit)]
    [InlineData("single", ReadCommitted, Immediate)]
    [InlineData("pair", RepeatableRead, Commit)]
    [InlineData("unique", RepeatableRead, Immediate)]
    [InlineData("self", RepeatableRead, Commit)]
    [InlineData("clustered single", RepeatableRead, Commit)]
    [InlineData("clustered single", ReadCommitted, Immediate)]
    [InlineData("clustered unique", RepeatableRead, Immediate)]
    [InlineData("clustered self", RepeatableRead, Commit)]
    public async Task ExecuteAsync_ParentUpdateInProgress_ShouldWaitAndAcceptReference(string shape, string isolation, string validate)
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        var sql = Statements.For(shape);
        await using var engine = SqlDatabaseEngine.Create("deferred-snapshot-wait", new());
        var database = await engine.CreateDatabaseAsync("db", token);
        await using var child = await database.CreateSessionAsync(token);
        await using var other = await database.CreateSessionAsync(token);
        await ExecuteAsync(other, token, sql.Create);
        await ExecuteAsync(other, token, sql.Parent);
        await ExecuteAsync(child, token, "BEGIN ISOLATION LEVEL " + isolation, sql.Child);
        await ExecuteAsync(other, token, "BEGIN ISOLATION LEVEL READ COMMITTED", sql.Touch);
        using var listener = new LockWaitListener(database.Name);
        var waiting = ObserveWait(listener, child.CurrentTransaction.ShouldNotBeNull());

        // Act
        var pending = child.ExecuteAsync(validate, cancellationToken: token).AsTask();
        database.Catalog.TryGetTable("dbo", "p", out var table).ShouldBeTrue();
        (await waiting.WaitAsync(token)).ShouldBe(($"Entry:{table.ObjectId}", "Shared"));
        pending.IsCompleted.ShouldBeFalse();
        await ExecuteAsync(other, token, Commit);
        (await pending).Status.ShouldBe(DatabaseResultStatus.Success);
        if (validate == Immediate) { await ExecuteAsync(child, token, Commit); }

        // Assert
        child.CurrentTransaction.ShouldBeNull();
        (await ScalarAsync(other, sql.Count, token)).ShouldBe(1L);
        (await ScalarAsync(other, sql.Version, token)).ShouldBe(1);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Deferred snapshot check: a single statement accepts a parent updated while it runs and refuses a deleted one (#2320)")]
    [InlineData("single", "touch")]
    [InlineData("pair", "touch")]
    [InlineData("unique", "touch")]
    [InlineData("self", "touch")]
    [InlineData("clustered single", "touch")]
    [InlineData("clustered unique", "touch")]
    [InlineData("clustered self", "touch")]
    [InlineData("single", "delete")]
    [InlineData("pair", "delete")]
    [InlineData("clustered single", "delete")]
    public async Task ExecuteAsync_SingleStatementWhileParentChanges_ShouldCheckLiveParent(string shape, string change)
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        var sql = Statements.For(shape);
        await using var engine = SqlDatabaseEngine.Create("deferred-snapshot-statement", new() { StatementMemoryBudget = 4096 });
        var database = await engine.CreateDatabaseAsync("db", token);
        await using var child = await database.CreateSessionAsync(token);
        await using var other = await database.CreateSessionAsync(token);
        await ExecuteAsync(other, token, sql.Create);
        await ExecuteAsync(other, token, sql.Parent, "CREATE TABLE src(i INT)", "INSERT INTO src VALUES(101),(102),(103),(104)");
        int gaps = 0;
        SqlPlanExecutor.BetweenInsertBatches = async () =>
        {
            if (++gaps == 1) { await ExecuteAsync(other, token, change == "touch" ? sql.Touch : sql.Delete); }
        };

        try
        {
            // Act
            Func<Task> insert = async () => await ExecuteAsync(child, token, sql.ChildSelect);

            // Assert
            if (change == "touch")
            {
                await insert();
                (await ScalarAsync(other, sql.Count, token)).ShouldBe(4L);
                (await ScalarAsync(other, sql.Version, token)).ShouldBe(1);
            }
            else
            {
                var failure = await SqlConstraintAssertions.ThrowAsync(insert);
                failure.ConstraintName.ShouldBe("fk_target");
                (await ScalarAsync(other, sql.Count, token)).ShouldBe(0L);
            }
            gaps.ShouldBeGreaterThan(0);
            child.CurrentTransaction.ShouldBeNull();
        }
        finally
        {
            SqlPlanExecutor.BetweenInsertBatches = null;
        }
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Deferred snapshot check: a deleted or re-keyed parent fails, and a parent new to the snapshot fails under REPEATABLE READ (#2320)")]
    [MemberData(nameof(RefusalCases))]
    public async Task ExecuteAsync_ParentGoneOrNewToSnapshot_ShouldRefuseReference(string shape, string isolation, string change, string validate)
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        var sql = Statements.For(shape);
        await using var engine = SqlDatabaseEngine.Create("deferred-snapshot-refusal", new());
        var database = await engine.CreateDatabaseAsync("db", token);
        await using var child = await database.CreateSessionAsync(token);
        await using var other = await database.CreateSessionAsync(token);
        await ExecuteAsync(other, token, sql.Create);
        if (change != "insert-after-snapshot") { await ExecuteAsync(other, token, sql.Parent); }
        await ExecuteAsync(child, token, "BEGIN ISOLATION LEVEL " + isolation, sql.Count, sql.Child);
        await ExecuteAsync(other, token, change switch { "delete" => sql.Delete, "rekey" => sql.Rekey, _ => sql.Parent });
        bool accepted = change == "insert-after-snapshot" && isolation == ReadCommitted;

        // Act
        Func<Task> validation = async () => await ExecuteAsync(child, token, validate);

        // Assert
        if (accepted)
        {
            await validation();
            if (validate == Immediate) { await ExecuteAsync(child, token, Commit); }
            (await ScalarAsync(other, sql.Count, token)).ShouldBe(1L);
            return;
        }

        var failure = await SqlConstraintAssertions.ThrowAsync(validation);
        failure.ConstraintName.ShouldBe("fk_target");
        if (validate == Immediate)
        {
            child.CurrentTransaction.ShouldNotBeNull().PendingForeignKeyCount.ShouldBe(1);
            await ExecuteAsync(child, token, "ROLLBACK");
        }
        child.CurrentTransaction.ShouldBeNull();
        (await ScalarAsync(other, sql.Count, token)).ShouldBe(0L);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Deferred snapshot check: a parent deleted and inserted again under the same key keeps the reference (#2320)")]
    [MemberData(nameof(ReinsertCases))]
    public async Task ExecuteAsync_ParentDeletedAndInsertedAgain_ShouldAcceptReference(string shape, string isolation, string validate)
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        var sql = Statements.For(shape);
        await using var engine = SqlDatabaseEngine.Create("deferred-snapshot-reinsert", new());
        var database = await engine.CreateDatabaseAsync("db", token);
        await using var child = await database.CreateSessionAsync(token);
        await using var other = await database.CreateSessionAsync(token);
        await ExecuteAsync(other, token, sql.Create);
        await ExecuteAsync(other, token, sql.Parent);
        await ExecuteAsync(child, token, "BEGIN ISOLATION LEVEL " + isolation, sql.Count, sql.Child);
        await ExecuteAsync(other, token, sql.Delete, sql.ParentAgain);

        // Act
        await ExecuteAsync(child, token, validate);
        if (validate == Immediate) { await ExecuteAsync(child, token, Commit); }

        // Assert
        child.CurrentTransaction.ShouldBeNull();
        (await ScalarAsync(other, sql.Count, token)).ShouldBe(1L);
        (await ScalarAsync(other, sql.Version, token)).ShouldBe(5);
    }

    private static async Task ExecuteAsync(SqlDatabaseSession session, CancellationToken token, params string[] statements)
    {
        foreach (string statement in statements)
        {
            var result = await session.ExecuteAsync(statement, cancellationToken: token);
            result.Status.ShouldBe(DatabaseResultStatus.Success, statement);
            if (result is IAsyncDisposable disposable) { await disposable.DisposeAsync(); }
        }
    }

    private static async Task<object?> ScalarAsync(SqlDatabaseSession session, string sql, CancellationToken token)
    {
        await using var result = (await session.ExecuteAsync(sql, cancellationToken: token)).ShouldBeAssignableTo<DatabaseResultSet>();
        object? value = null;
        await foreach (var row in result.GetRowsAsync(token)) { value = row.GetValue(0); }
        return value;
    }

    private static Task<(string Resource, string Mode)> ObserveWait(LockWaitListener listener, SqlDatabaseTransaction transaction)
    {
        var waiting = new TaskCompletionSource<(string, string)>(TaskCreationOptions.RunContinuationsAsynchronously);
        long sequence = (long)transaction.Context.Sequence.Value;
        listener.Observed = written =>
        {
            if (written.EventName == "LockWaitStart" && written.Payload is { Count: 4 } payload && Equals(payload[1], sequence))
            {
                waiting.TrySetResult(((string)payload[2]!, (string)payload[3]!));
            }
        };
        return waiting.Task;
    }

    /// <summary>
    /// The statements of one table shape. The parent's key is 10 (with 11 in the two-column key); its
    /// other column <c>v</c> starts at 0, an update adds 1 and a parent inserted again has 5. A shape
    /// named "clustered" has the same tables with their rows in the order of the primary key.
    /// </summary>
    private sealed record Statements(string[] Create, string Parent, string ParentAgain, string Child, string ChildSelect,
        string Touch, string Delete, string Rekey, string Count, string Version)
    {
        private const string clustered = "clustered ";

        internal static Statements For(string shape)
        {
            if (!shape.StartsWith(clustered, StringComparison.Ordinal)) { return ForRecords(shape); }
            var records = ForRecords(shape[clustered.Length..]);
            return records with
            {
                Create = [.. records.Create.Select(static table => table.Replace("PRIMARY KEY", "PRIMARY KEY CLUSTERED", StringComparison.Ordinal))],
            };
        }

        private static Statements ForRecords(string shape) => shape switch
        {
            "single" => new(
                ["CREATE TABLE p(id INT PRIMARY KEY, v INT)",
                 "CREATE TABLE c(id INT PRIMARY KEY, k INT CONSTRAINT fk_target REFERENCES p(id) DEFERRABLE INITIALLY DEFERRED)"],
                "INSERT INTO p VALUES(10, 0)", "INSERT INTO p VALUES(10, 5)",
                "INSERT INTO c VALUES(1, 10)", "INSERT INTO c SELECT i, 10 FROM src",
                "UPDATE p SET v = v + 1 WHERE id = 10", "DELETE FROM p WHERE id = 10", "UPDATE p SET id = 20 WHERE id = 10",
                "SELECT COUNT(*) FROM c", "SELECT v FROM p WHERE id = 10"),
            // The foreign key lists the primary key's columns in the other order.
            "pair" => new(
                ["CREATE TABLE p(a INT, b INT, v INT, PRIMARY KEY(a, b))",
                 "CREATE TABLE c(id INT PRIMARY KEY, x INT, y INT, CONSTRAINT fk_target FOREIGN KEY (y, x) REFERENCES p(b, a) DEFERRABLE INITIALLY DEFERRED)"],
                "INSERT INTO p VALUES(10, 11, 0)", "INSERT INTO p VALUES(10, 11, 5)",
                "INSERT INTO c VALUES(1, 10, 11)", "INSERT INTO c SELECT i, 10, 11 FROM src",
                "UPDATE p SET v = v + 1 WHERE a = 10 AND b = 11", "DELETE FROM p WHERE a = 10 AND b = 11",
                "UPDATE p SET b = 12 WHERE a = 10 AND b = 11",
                "SELECT COUNT(*) FROM c", "SELECT v FROM p WHERE a = 10 AND b = 11"),
            // The parent inserted again is a new row: another primary key, the same unique code.
            "unique" => new(
                ["CREATE TABLE p(id INT PRIMARY KEY, code INT UNIQUE, v INT)",
                 "CREATE TABLE c(id INT PRIMARY KEY, k INT CONSTRAINT fk_target REFERENCES p(code) DEFERRABLE INITIALLY DEFERRED)"],
                "INSERT INTO p VALUES(1, 10, 0)", "INSERT INTO p VALUES(2, 10, 5)",
                "INSERT INTO c VALUES(1, 10)", "INSERT INTO c SELECT i, 10 FROM src",
                "UPDATE p SET v = v + 1 WHERE code = 10", "DELETE FROM p WHERE code = 10", "UPDATE p SET code = 20 WHERE code = 10",
                "SELECT COUNT(*) FROM c", "SELECT v FROM p WHERE code = 10"),
            "self" => new(
                ["CREATE TABLE p(id INT PRIMARY KEY, up INT CONSTRAINT fk_target REFERENCES p(id) DEFERRABLE INITIALLY DEFERRED, v INT)"],
                "INSERT INTO p VALUES(10, NULL, 0)", "INSERT INTO p VALUES(10, NULL, 5)",
                "INSERT INTO p VALUES(1, 10, 0)", "INSERT INTO p SELECT i, 10, 0 FROM src",
                "UPDATE p SET v = v + 1 WHERE id = 10", "DELETE FROM p WHERE id = 10", "UPDATE p SET id = 20 WHERE id = 10",
                "SELECT COUNT(*) FROM p WHERE up = 10", "SELECT v FROM p WHERE id = 10"),
            _ => throw new ArgumentOutOfRangeException(nameof(shape), shape, null),
        };
    }
}
