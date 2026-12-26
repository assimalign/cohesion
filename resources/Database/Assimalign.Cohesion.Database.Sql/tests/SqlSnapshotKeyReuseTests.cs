using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Transactions;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Database.Sql.Tests;

/// <summary>
/// A transaction at <see cref="IsolationLevel.Snapshot"/> that writes a unique key which another transaction freed after
/// the snapshot. The snapshot still shows the row that had the key, so the transaction would read two rows with one key.
/// It gets the retryable write conflict instead. Every other statement takes the freed key.
/// </summary>
public sealed class SqlSnapshotKeyReuseTests
{
    private const string before = "1,a,1|2,b,2";
    private const string childrenBefore = "10,|11,1";
    private const string deleteFirst = "DELETE FROM t WHERE id = 1";

    /// <summary>
    /// What the other transaction does, the statement that takes the freed key, its table, and the rows after a retry.
    /// </summary>
    public static TheoryData<string, string, string, string> Reuses => new()
    {
        { deleteFirst, "INSERT INTO t VALUES (1, 'z', 9)", "t", "1,z,9|2,b,2" },
        { deleteFirst, "INSERT INTO t VALUES (3, 'a', 9)", "t", "2,b,2|3,a,9" },
        { deleteFirst, "INSERT INTO t VALUES (4, 'd', 4), (1, 'z', 9)", "t", "1,z,9|2,b,2|4,d,4" },
        { deleteFirst, "INSERT INTO t SELECT id, k, 9 FROM s", "t", "1,a,9|2,b,2" },
        { deleteFirst, "INSERT INTO t VALUES (1, 'z', 9) ON CONFLICT (id) DO UPDATE SET n = t.n + 1", "t", "1,z,9|2,b,2" },
        { deleteFirst, "INSERT INTO t VALUES (3, 'a', 9) ON CONFLICT (id) DO UPDATE SET n = t.n + 1", "t", "2,b,2|3,a,9" },
        { deleteFirst, "INSERT INTO t VALUES (1, 'z', 9) ON CONFLICT DO NOTHING", "t", "1,z,9|2,b,2" },
        { deleteFirst, "INSERT INTO t VALUES (2, 'x', 9) ON CONFLICT (id) DO UPDATE SET k = 'a'", "t", "2,a,2" },
        { deleteFirst, "MERGE INTO t USING s ON t.id = s.id + 4 WHEN NOT MATCHED THEN INSERT (id, k, n) VALUES (s.id + 4, s.k, 9)", "t", "2,b,2|5,a,9" },
        { deleteFirst, "MERGE INTO t USING s ON t.id = s.id + 1 WHEN MATCHED THEN UPDATE SET k = s.k", "t", "2,a,2" },
        { deleteFirst, "UPDATE t SET id = 1 WHERE id = 2", "t", "1,b,2" },
        { deleteFirst, "UPDATE t SET k = 'a' WHERE id = 2", "t", "2,a,2" },
        { deleteFirst, "UPDATE t SET k = s.k FROM s WHERE t.id = s.id + 1", "t", "2,a,2" },
        { deleteFirst, "UPDATE t SET n = 1 WHERE id = 2", "t", "2,b,1" },
        { "UPDATE t SET k = 'c' WHERE id = 1", "UPDATE t SET k = 'a' WHERE id = 2", "t", "1,c,1|2,a,2" },
        { "UPDATE t SET id = 7 WHERE id = 1", "INSERT INTO t VALUES (1, 'z', 9)", "t", "1,z,9|2,b,2|7,a,1" },
        { "DELETE FROM c WHERE id = 10", "UPDATE p SET id = 5 WHERE id = 1", "c", "11," },
        { "DELETE FROM c WHERE id = 10", "DELETE FROM p WHERE id = 1", "c", "11," },
    };

    [Theory(DisplayName = "Cohesion Test [SqlEngine] - Freed key: a transaction at SNAPSHOT that still reads the old row should get the retryable write conflict")]
    [MemberData(nameof(Reuses))]
    public async Task ExecuteAsync_SnapshotShowsTheOldRow_ShouldRefuseTheKeyAsync(string change, string statement, string table, string expected)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("snapshot-key-reuse", new SqlDatabaseEngineOptions());
        var database = await CreateDatabaseAsync(engine);
        await using var other = await database.CreateSessionAsync(TestTimeout.Token());
        await using var session = await database.CreateSessionAsync(TestTimeout.Token());
        await using var transaction = await session.BeginTransactionAsync(IsolationLevel.Snapshot, TestTimeout.Token());
        await ExecuteAsync(other, change);

        // Act
        var conflict = await Should.ThrowAsync<DatabaseTransactionAbortedException>(async () => await ExecuteAsync(session, statement));
        var state = transaction.State;
        string afterConflict = await RowsAsync(session, table);
        await transaction.RollbackAsync(TestTimeout.Token());
        await using var retry = await session.BeginTransactionAsync(IsolationLevel.Snapshot, TestTimeout.Token());
        await ExecuteAsync(session, statement);
        string ownRows = await RowsAsync(session, table);
        await retry.CommitAsync(TestTimeout.Token());

        // Assert: the statement left nothing behind, and the transaction goes on.
        conflict.Diagnostics[0].Code.ShouldBe("CS04005");
        conflict.Message.ShouldContain($"'dbo.{table}'");
        conflict.Message.ShouldContain("first-updater-wins");
        state.ShouldBe(TransactionState.Active);
        afterConflict.ShouldBe(table == "t" ? before : childrenBefore);
        ownRows.ShouldBe(expected);
        (await RowsAsync(other, table)).ShouldBe(expected);
    }

    [Theory(DisplayName = "Cohesion Test [SqlEngine] - Freed key: a transaction at READ COMMITTED should take it")]
    [MemberData(nameof(Reuses))]
    public async Task ExecuteAsync_ReadCommitted_ShouldTakeTheKeyAsync(string change, string statement, string table, string expected)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("snapshot-key-reuse", new SqlDatabaseEngineOptions());
        var database = await CreateDatabaseAsync(engine);
        await using var other = await database.CreateSessionAsync(TestTimeout.Token());
        await using var session = await database.CreateSessionAsync(TestTimeout.Token());
        await using var transaction = await session.BeginTransactionAsync(IsolationLevel.ReadCommitted, TestTimeout.Token());
        string read = await RowsAsync(session, table);
        await ExecuteAsync(other, change);

        // Act
        await ExecuteAsync(session, statement);
        string ownRows = await RowsAsync(session, table);
        await transaction.CommitAsync(TestTimeout.Token());

        // Assert
        read.ShouldBe(table == "t" ? before : childrenBefore);
        ownRows.ShouldBe(expected);
        (await RowsAsync(other, table)).ShouldBe(expected);
    }

    [Theory(DisplayName = "Cohesion Test [SqlEngine] - Freed key: a statement that waited for the delete should take it, alone and at READ COMMITTED")]
    [InlineData("INSERT INTO t VALUES (1, 'z', 9)", false, "1,z,9|2,b,2")]
    [InlineData("INSERT INTO t VALUES (1, 'z', 9)", true, "1,z,9|2,b,2")]
    [InlineData("INSERT INTO t VALUES (3, 'a', 9)", false, "2,b,2|3,a,9")]
    [InlineData("INSERT INTO t VALUES (3, 'a', 9)", true, "2,b,2|3,a,9")]
    [InlineData("INSERT INTO t VALUES (1, 'z', 9) ON CONFLICT (id) DO UPDATE SET n = t.n + 1", false, "1,z,9|2,b,2")]
    [InlineData("INSERT INTO t VALUES (1, 'z', 9) ON CONFLICT (id) DO UPDATE SET n = t.n + 1", true, "1,z,9|2,b,2")]
    [InlineData("UPDATE t SET k = 'a' WHERE id = 2", false, "2,a,2")]
    [InlineData("UPDATE t SET k = 'a' WHERE id = 2", true, "2,a,2")]
    public async Task ExecuteAsync_WaitedForTheDelete_ShouldTakeTheKeyAsync(string statement, bool readCommitted, string expected)
    {
        // Arrange: the statement takes its snapshot before the delete commits.
        await using var engine = SqlDatabaseEngine.Create("snapshot-key-reuse", new SqlDatabaseEngineOptions());
        var database = await CreateDatabaseAsync(engine);
        await using var other = await database.CreateSessionAsync(TestTimeout.Token());
        await using var session = await database.CreateSessionAsync(TestTimeout.Token());
        await using var transaction = readCommitted ? await session.BeginTransactionAsync(IsolationLevel.ReadCommitted, TestTimeout.Token()) : null;
        await using var deleter = await other.BeginTransactionAsync(IsolationLevel.Snapshot, TestTimeout.Token());
        await ExecuteAsync(other, deleteFirst);
        var pending = session.ExecuteAsync(statement, cancellationToken: TestTimeout.Token()).AsTask();
        pending.IsCompleted.ShouldBeFalse();

        // Act
        await deleter.CommitAsync(TestTimeout.Token());
        var result = await pending;
        if (transaction is not null) { await transaction.CommitAsync(TestTimeout.Token()); }

        // Assert
        result.AffectedCount.ShouldBe(1);
        (await RowsAsync(session)).ShouldBe(expected);
    }

    [Theory(DisplayName = "Cohesion Test [SqlEngine] - Freed key: a snapshot that does not show the old row should take it")]
    [InlineData("", "DELETE FROM t WHERE id = 1; INSERT INTO t VALUES (1, 'z', 9)", "1,z,9|2,b,2")]
    [InlineData("", "UPDATE t SET k = 'c' WHERE id = 1; UPDATE t SET k = 'a' WHERE id = 2", "1,c,1|2,a,2")]
    [InlineData("INSERT INTO t VALUES (4, 'd', 4); DELETE FROM t WHERE id = 4", "INSERT INTO t VALUES (4, 'd', 9)", "1,a,1|2,b,2|4,d,9")]
    [InlineData("INSERT INTO t VALUES (4, 'd', 4); UPDATE t SET k = 'e' WHERE id = 4", "INSERT INTO t VALUES (5, 'd', 9)", "1,a,1|2,b,2|5,d,9")]
    public async Task ExecuteAsync_SnapshotShowsNoOldRow_ShouldTakeTheKeyAsync(string changes, string statements, string expected)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("snapshot-key-reuse", new SqlDatabaseEngineOptions());
        var database = await CreateDatabaseAsync(engine);
        await using var other = await database.CreateSessionAsync(TestTimeout.Token());
        await using var session = await database.CreateSessionAsync(TestTimeout.Token());
        await using var transaction = await session.BeginTransactionAsync(IsolationLevel.Snapshot, TestTimeout.Token());
        foreach (string change in changes.Split("; ", StringSplitOptions.RemoveEmptyEntries)) { await ExecuteAsync(other, change); }

        // Act
        foreach (string statement in statements.Split("; ")) { await ExecuteAsync(session, statement); }

        // Assert
        (await RowsAsync(session)).ShouldBe(expected);
        await transaction.CommitAsync(TestTimeout.Token());
    }

    [Fact(DisplayName = "Cohesion Test [SqlEngine] - Freed key: a key that has a new row should stay a unique violation")]
    public async Task ExecuteAsync_KeyTakenAgain_ShouldReportTheUniqueViolationAsync()
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("snapshot-key-reuse", new SqlDatabaseEngineOptions());
        var database = await CreateDatabaseAsync(engine);
        await using var other = await database.CreateSessionAsync(TestTimeout.Token());
        await using var session = await database.CreateSessionAsync(TestTimeout.Token());
        await using var transaction = await session.BeginTransactionAsync(IsolationLevel.Snapshot, TestTimeout.Token());
        await ExecuteAsync(other, deleteFirst);
        await ExecuteAsync(other, "INSERT INTO t VALUES (1, 'y', 8)");

        // Act
        var violation = await Should.ThrowAsync<SqlConstraintViolationException>(async () => await ExecuteAsync(session, "INSERT INTO t VALUES (1, 'z', 9)"));

        // Assert
        violation.Message.ShouldContain("UNIQUE");
        (await RowsAsync(session)).ShouldBe(before);
    }

    /// <summary>
    /// The table t with two unique keys and a partial unique index over n below 2, its source s, and a child table c of p whose
    /// unique reference takes NULL when the parent goes: one NULL is allowed.
    /// </summary>
    private static async Task<SqlDatabase> CreateDatabaseAsync(SqlDatabaseEngine engine)
    {
        var database = await engine.CreateDatabaseAsync("db", TestTimeout.Token());
        await using var setup = await database.CreateSessionAsync(TestTimeout.Token());
        await ExecuteAsync(setup, "CREATE TABLE t (id INT PRIMARY KEY, k VARCHAR(10) UNIQUE, n INT)");
        await ExecuteAsync(setup, "CREATE UNIQUE INDEX low ON t (n) WHERE n < 2");
        await ExecuteAsync(setup, "INSERT INTO t VALUES (1, 'a', 1), (2, 'b', 2)");
        await ExecuteAsync(setup, "CREATE TABLE s (id INT, k VARCHAR(10))");
        await ExecuteAsync(setup, "INSERT INTO s VALUES (1, 'a')");
        await ExecuteAsync(setup, "CREATE TABLE p (id INT PRIMARY KEY)");
        await ExecuteAsync(setup, "CREATE TABLE c (id INT PRIMARY KEY, pid INT UNIQUE, CONSTRAINT fk_c FOREIGN KEY (pid) REFERENCES p (id) ON DELETE SET NULL ON UPDATE SET NULL)");
        await ExecuteAsync(setup, "INSERT INTO p VALUES (1)");
        await ExecuteAsync(setup, "INSERT INTO c VALUES (10, NULL), (11, 1)");
        return database;
    }

    private static async Task ExecuteAsync(SqlDatabaseSession session, string sql)
        => await session.ExecuteAsync(sql, cancellationToken: TestTimeout.Token());

    private static async Task<string> RowsAsync(SqlDatabaseSession session, string table = "t")
    {
        await using var set = (DatabaseResultSet)await session.ExecuteAsync(
            table == "t" ? "SELECT id, k, n FROM t ORDER BY id, n" : "SELECT id, pid FROM c ORDER BY id", cancellationToken: TestTimeout.Token());
        var rows = new List<string>();
        await foreach (var row in set.GetRowsAsync(TestTimeout.Token())) { rows.Add(string.Join(",", Enumerable.Range(0, row.FieldCount).Select(row.GetValue))); }
        return string.Join("|", rows);
    }
}
