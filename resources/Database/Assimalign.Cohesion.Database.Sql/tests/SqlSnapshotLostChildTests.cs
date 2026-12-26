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
/// A transaction at <see cref="IsolationLevel.Snapshot"/> that takes a parent key away while its snapshot still shows a
/// child that another transaction deleted or moved since. The transaction would read a child without its parent. It gets
/// the retryable write conflict instead.
/// </summary>
public sealed class SqlSnapshotLostChildTests
{
    private const string before = "1|2|3 / 10,1|11,2";
    private const string deleteChild = "DELETE FROM c WHERE id = 10";
    private const string moveChild = "UPDATE c SET pid = 2 WHERE id = 10";

    private static readonly string[] _actions =
    [
        "",
        "ON DELETE RESTRICT ON UPDATE RESTRICT",
        "ON DELETE CASCADE ON UPDATE CASCADE",
        "ON DELETE SET NULL ON UPDATE SET NULL",
        "ON DELETE SET DEFAULT ON UPDATE SET DEFAULT",
        "DEFERRABLE",
    ];

    private static readonly (string Statement, string Parents)[] _statements =
    [
        ("DELETE FROM p WHERE id = 1", "2|3"),
        ("DELETE FROM p USING s WHERE p.id = s.id", "2|3"),
        ("MERGE INTO p USING s ON p.id = s.id WHEN MATCHED THEN DELETE", "2|3"),
        ("UPDATE p SET id = 5 WHERE id = 1", "2|3|5"),
        ("UPDATE p SET id = 5 FROM s WHERE p.id = s.id", "2|3|5"),
        ("MERGE INTO p USING s ON p.id = s.id WHEN MATCHED THEN UPDATE SET id = 5", "2|3|5"),
        ("INSERT INTO p VALUES (1) ON CONFLICT (id) DO UPDATE SET id = 5", "2|3|5"),
    ];

    /// <summary>
    /// The actions of the foreign key, whether its column has an index, what the other transaction does, the statement that
    /// takes the parent key away, and the parents afterwards.
    /// </summary>
    public static TheoryData<string, bool, string, string, string> Removals
    {
        get
        {
            var data = new TheoryData<string, bool, string, string, string>();
            foreach (string action in _actions)
            {
                foreach (var (statement, parents) in _statements)
                {
                    data.Add(action, true, deleteChild, statement, parents);
                    data.Add(action, true, moveChild, statement, parents);
                }
                data.Add(action, false, deleteChild, _statements[0].Statement, _statements[0].Parents);
                data.Add(action, false, moveChild, _statements[3].Statement, _statements[3].Parents);
            }
            return data;
        }
    }

    [Theory(DisplayName = "Cohesion Test [SqlEngine] - Lost child: a transaction at SNAPSHOT that still reads the child should get the retryable write conflict")]
    [MemberData(nameof(Removals))]
    public async Task ExecuteAsync_SnapshotShowsTheChild_ShouldKeepTheParentAsync(string action, bool isIndexed, string change, string statement, string parents)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("snapshot-lost-child", new SqlDatabaseEngineOptions());
        var database = await CreateDatabaseAsync(engine, action, isIndexed);
        await using var other = await database.CreateSessionAsync(TestTimeout.Token());
        await using var session = await database.CreateSessionAsync(TestTimeout.Token());
        await using var transaction = await session.BeginTransactionAsync(IsolationLevel.Snapshot, TestTimeout.Token());
        await ExecuteAsync(other, change);

        // Act
        var conflict = await Should.ThrowAsync<DatabaseTransactionAbortedException>(async () => await ExecuteAsync(session, statement));
        var state = transaction.State;
        string afterConflict = await RowsAsync(session);
        await transaction.RollbackAsync(TestTimeout.Token());
        await using var retry = await session.BeginTransactionAsync(IsolationLevel.Snapshot, TestTimeout.Token());
        await ExecuteAsync(session, statement);
        string ownParents = await ParentsAsync(session);
        string ownOrphans = await OrphansAsync(session);
        await retry.CommitAsync(TestTimeout.Token());

        // Assert: the statement left nothing behind, and the transaction goes on.
        conflict.Diagnostics[0].Code.ShouldBe("CS04005");
        conflict.Message.ShouldContain("'dbo.c'");
        conflict.Message.ShouldContain("first-updater-wins");
        state.ShouldBe(TransactionState.Active);
        afterConflict.ShouldBe(before);
        ownParents.ShouldBe(parents);
        ownOrphans.ShouldBeEmpty();
        (await ParentsAsync(other)).ShouldBe(parents);
        (await OrphansAsync(other)).ShouldBeEmpty();
    }

    [Theory(DisplayName = "Cohesion Test [SqlEngine] - Lost child: a transaction at READ COMMITTED should take the parent away")]
    [MemberData(nameof(Removals))]
    public async Task ExecuteAsync_ReadCommitted_ShouldTakeTheParentAwayAsync(string action, bool isIndexed, string change, string statement, string parents)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("snapshot-lost-child", new SqlDatabaseEngineOptions());
        var database = await CreateDatabaseAsync(engine, action, isIndexed);
        await using var other = await database.CreateSessionAsync(TestTimeout.Token());
        await using var session = await database.CreateSessionAsync(TestTimeout.Token());
        await using var transaction = await session.BeginTransactionAsync(IsolationLevel.ReadCommitted, TestTimeout.Token());
        string read = await RowsAsync(session);
        await ExecuteAsync(other, change);

        // Act
        await ExecuteAsync(session, statement);
        string ownParents = await ParentsAsync(session);
        string ownOrphans = await OrphansAsync(session);
        await transaction.CommitAsync(TestTimeout.Token());

        // Assert
        read.ShouldBe(before);
        ownParents.ShouldBe(parents);
        ownOrphans.ShouldBeEmpty();
        (await OrphansAsync(other)).ShouldBeEmpty();
    }

    [Theory(DisplayName = "Cohesion Test [SqlEngine] - Lost child: a statement that waited for the child's writer should fail only under a fixed snapshot")]
    [InlineData(deleteChild, "snapshot")]
    [InlineData(deleteChild, "read committed")]
    [InlineData(deleteChild, "single")]
    [InlineData(moveChild, "snapshot")]
    [InlineData(moveChild, "read committed")]
    [InlineData(moveChild, "single")]
    public async Task ExecuteAsync_WaitedForTheChild_ShouldFollowTheIsolationLevelAsync(string change, string mode)
    {
        // Arrange: the statement takes its snapshot before the other transaction commits.
        await using var engine = SqlDatabaseEngine.Create("snapshot-lost-child", new SqlDatabaseEngineOptions());
        var database = await CreateDatabaseAsync(engine, "", true);
        await using var other = await database.CreateSessionAsync(TestTimeout.Token());
        await using var session = await database.CreateSessionAsync(TestTimeout.Token());
        await using var transaction = mode == "single" ? null : await session.BeginTransactionAsync(
            mode == "snapshot" ? IsolationLevel.Snapshot : IsolationLevel.ReadCommitted, TestTimeout.Token());
        await using var writer = await other.BeginTransactionAsync(IsolationLevel.Snapshot, TestTimeout.Token());
        await ExecuteAsync(other, change);
        var pending = session.ExecuteAsync("DELETE FROM p WHERE id = 1", cancellationToken: TestTimeout.Token()).AsTask();
        pending.IsCompleted.ShouldBeFalse();

        // Act
        await writer.CommitAsync(TestTimeout.Token());
        var failure = await Record.ExceptionAsync(async () => await pending);
        string orphans = await OrphansAsync(session);

        // Assert
        if (mode == "snapshot") { failure.ShouldBeOfType<DatabaseTransactionAbortedException>().Diagnostics[0].Code.ShouldBe("CS04005"); }
        else { failure.ShouldBeNull(); }
        orphans.ShouldBeEmpty();
    }

    [Theory(DisplayName = "Cohesion Test [SqlEngine] - Lost child: a snapshot that shows no child of the key should let it go")]
    [InlineData("", "DELETE FROM c WHERE id = 10; DELETE FROM p WHERE id = 1", "2|3 / 11,2")]
    [InlineData("", "UPDATE c SET pid = 2 WHERE id = 10; DELETE FROM p WHERE id = 1", "2|3 / 10,2|11,2")]
    [InlineData("INSERT INTO c VALUES (12, 3); DELETE FROM c WHERE id = 12", "DELETE FROM p WHERE id = 3", "1|2 / 10,1|11,2")]
    [InlineData("INSERT INTO c VALUES (12, 3); UPDATE c SET pid = 1 WHERE id = 12", "DELETE FROM p WHERE id = 3", "1|2 / 10,1|11,2")]
    [InlineData("DELETE FROM c WHERE id = 10", "DELETE FROM p WHERE id = 3", "1|2 / 10,1|11,2")]
    [InlineData("DELETE FROM c WHERE id = 10", "UPDATE p SET id = 3 - id WHERE id < 3", "1|2|3 / 10,1|11,2")]
    [InlineData("DELETE FROM c WHERE id = 10", "MERGE INTO p USING m ON p.id = m.id WHEN MATCHED THEN DELETE WHEN NOT MATCHED THEN INSERT (id) VALUES (1)", "1|2|3 / 10,1|11,2")]
    [InlineData("DELETE FROM c WHERE id = 10", "INSERT INTO p VALUES (1) ON CONFLICT (id) DO UPDATE SET id = 1", "1|2|3 / 10,1|11,2")]
    public async Task ExecuteAsync_SnapshotShowsNoChild_ShouldTakeTheParentAwayAsync(string changes, string statements, string expected)
    {
        foreach (bool isIndexed in new[] { true, false })
        {
            // Arrange
            await using var engine = SqlDatabaseEngine.Create("snapshot-lost-child", new SqlDatabaseEngineOptions());
            var database = await CreateDatabaseAsync(engine, "", isIndexed);
            await using var other = await database.CreateSessionAsync(TestTimeout.Token());
            await using var session = await database.CreateSessionAsync(TestTimeout.Token());
            await using var transaction = await session.BeginTransactionAsync(IsolationLevel.Snapshot, TestTimeout.Token());
            foreach (string change in changes.Split("; ", StringSplitOptions.RemoveEmptyEntries)) { await ExecuteAsync(other, change); }

            // Act
            foreach (string statement in statements.Split("; ")) { await ExecuteAsync(session, statement); }

            // Assert
            (await RowsAsync(session)).ShouldBe(expected);
            (await OrphansAsync(session)).ShouldBeEmpty();
            await transaction.CommitAsync(TestTimeout.Token());
            (await OrphansAsync(other)).ShouldBeEmpty();
        }
    }

    [Theory(DisplayName = "Cohesion Test [SqlEngine] - Lost child: one lost child beside a current one should keep the parent")]
    [InlineData("ON DELETE CASCADE", true, 10)]
    [InlineData("ON DELETE CASCADE", true, 12)]
    [InlineData("ON DELETE CASCADE", false, 10)]
    [InlineData("ON DELETE CASCADE", false, 12)]
    [InlineData("ON DELETE SET NULL", true, 10)]
    [InlineData("ON DELETE SET NULL", true, 12)]
    [InlineData("ON DELETE SET NULL", false, 10)]
    [InlineData("ON DELETE SET NULL", false, 12)]
    public async Task ExecuteAsync_OneOfTwoChildrenIsLost_ShouldKeepTheParentAsync(string action, bool isIndexed, int lost)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("snapshot-lost-child", new SqlDatabaseEngineOptions());
        var database = await CreateDatabaseAsync(engine, action, isIndexed);
        await using var other = await database.CreateSessionAsync(TestTimeout.Token());
        await using var session = await database.CreateSessionAsync(TestTimeout.Token());
        await ExecuteAsync(other, "INSERT INTO c VALUES (12, 1)");
        await using var transaction = await session.BeginTransactionAsync(IsolationLevel.Snapshot, TestTimeout.Token());
        await ExecuteAsync(other, $"DELETE FROM c WHERE id = {lost}");

        // Act
        var conflict = await Should.ThrowAsync<DatabaseTransactionAbortedException>(async () => await ExecuteAsync(session, "DELETE FROM p WHERE id = 1"));

        // Assert
        conflict.Diagnostics[0].Code.ShouldBe("CS04005");
        (await RowsAsync(session)).ShouldBe("1|2|3 / 10,1|11,2|12,1");
    }

    [Theory(DisplayName = "Cohesion Test [SqlEngine] - Lost child: a deferred foreign key should be checked at COMMIT only")]
    [InlineData("")]
    [InlineData("ON DELETE CASCADE")]
    [InlineData("ON DELETE SET NULL")]
    public async Task ExecuteAsync_Deferred_ShouldTakeTheParentAwayAsync(string action)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("snapshot-lost-child", new SqlDatabaseEngineOptions());
        var database = await CreateDatabaseAsync(engine, $"{action} DEFERRABLE INITIALLY DEFERRED", true);
        await using var other = await database.CreateSessionAsync(TestTimeout.Token());
        await using var session = await database.CreateSessionAsync(TestTimeout.Token());
        await using var transaction = await session.BeginTransactionAsync(IsolationLevel.Snapshot, TestTimeout.Token());
        await ExecuteAsync(other, deleteChild);

        // Act
        await ExecuteAsync(session, "DELETE FROM p WHERE id = 1");
        await transaction.CommitAsync(TestTimeout.Token());

        // Assert
        (await RowsAsync(other)).ShouldBe("2|3 / 11,2");
    }

    [Theory(DisplayName = "Cohesion Test [SqlEngine] - Lost child: a snapshot older than a TRUNCATE of the children should keep the parent")]
    [InlineData("", true)]
    [InlineData("", false)]
    [InlineData("ON DELETE CASCADE", true)]
    [InlineData("ON DELETE SET NULL", false)]
    public async Task ExecuteAsync_ChildrenTruncated_ShouldKeepTheParentAsync(string action, bool isIndexed)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("snapshot-lost-child", new SqlDatabaseEngineOptions());
        var database = await CreateDatabaseAsync(engine, action, isIndexed);
        await using var other = await database.CreateSessionAsync(TestTimeout.Token());
        await using var session = await database.CreateSessionAsync(TestTimeout.Token());
        await using var transaction = await session.BeginTransactionAsync(IsolationLevel.Snapshot, TestTimeout.Token());
        await ExecuteAsync(other, "TRUNCATE TABLE c");

        // Act
        var replaced = await Should.ThrowAsync<DatabaseException>(async () => await ExecuteAsync(session, "DELETE FROM p WHERE id = 1"));

        // Assert
        replaced.Diagnostics[0].Code.ShouldBe("CS04006");
        (await RowsAsync(session)).ShouldBe(before);
        await transaction.RollbackAsync(TestTimeout.Token());
        await ExecuteAsync(session, "DELETE FROM p WHERE id = 1");
        (await RowsAsync(other)).ShouldBe("2|3 / ");
    }

    [Theory(DisplayName = "Cohesion Test [SqlEngine] - Lost child: every row that a cascade reaches should be checked")]
    [InlineData("DELETE FROM p WHERE id = 1")]
    [InlineData("UPDATE p SET id = 5 WHERE id = 1")]
    [InlineData("DELETE FROM t WHERE id = 1")]
    [InlineData("UPDATE t SET id = 5 WHERE id = 1")]
    public async Task ExecuteAsync_ChildBelowACascade_ShouldKeepTheParentAsync(string statement)
    {
        // Arrange: p <- a <- b by the same column, and the chain 1 <- 2 <- 3 inside t. The last row of each is gone.
        await using var engine = SqlDatabaseEngine.Create("snapshot-lost-child", new SqlDatabaseEngineOptions());
        var database = await engine.CreateDatabaseAsync("db", TestTimeout.Token());
        await using var other = await database.CreateSessionAsync(TestTimeout.Token());
        await using var session = await database.CreateSessionAsync(TestTimeout.Token());
        await ExecuteAsync(other, "CREATE TABLE p (id INT PRIMARY KEY)");
        await ExecuteAsync(other, "CREATE TABLE a (id INT PRIMARY KEY REFERENCES p (id) ON DELETE CASCADE ON UPDATE CASCADE)");
        await ExecuteAsync(other, "CREATE TABLE b (id INT PRIMARY KEY REFERENCES a (id))");
        await ExecuteAsync(other, "CREATE TABLE t (id INT PRIMARY KEY, up INT REFERENCES t (id) ON DELETE CASCADE ON UPDATE CASCADE)");
        foreach (string row in new[] { "p VALUES (1)", "a VALUES (1)", "b VALUES (1)", "t VALUES (1, NULL)", "t VALUES (2, 1)", "t VALUES (3, 2)" })
        { await ExecuteAsync(other, $"INSERT INTO {row}"); }
        bool isChain = statement.Contains(" t ", StringComparison.Ordinal);
        await using var transaction = await session.BeginTransactionAsync(IsolationLevel.Snapshot, TestTimeout.Token());
        await ExecuteAsync(other, isChain && statement.StartsWith("UPDATE", StringComparison.Ordinal) ? "DELETE FROM t WHERE id >= 2"
            : isChain ? "DELETE FROM t WHERE id = 3" : "DELETE FROM b WHERE id = 1");

        // Act
        var conflict = await Should.ThrowAsync<DatabaseTransactionAbortedException>(async () => await ExecuteAsync(session, statement));

        // Assert
        conflict.Diagnostics[0].Code.ShouldBe("CS04005");
        conflict.Message.ShouldContain(isChain ? "'dbo.t'" : "'dbo.b'");
        transaction.State.ShouldBe(TransactionState.Active);
    }

    /// <summary>
    /// The parents p, their children c with a foreign key of the given actions, and the sources s and m.
    /// </summary>
    private static async Task<SqlDatabase> CreateDatabaseAsync(SqlDatabaseEngine engine, string action, bool isIndexed)
    {
        var database = await engine.CreateDatabaseAsync("db", TestTimeout.Token());
        await using var setup = await database.CreateSessionAsync(TestTimeout.Token());
        await ExecuteAsync(setup, "CREATE TABLE p (id INT PRIMARY KEY)");
        await ExecuteAsync(setup, "INSERT INTO p VALUES (1), (2), (3)");
        await ExecuteAsync(setup, $"CREATE TABLE c (id INT PRIMARY KEY, pid INT DEFAULT 2, CONSTRAINT fk_c FOREIGN KEY (pid) REFERENCES p (id) {action})");
        if (isIndexed) { await ExecuteAsync(setup, "CREATE INDEX ix_c ON c (pid)"); }
        await ExecuteAsync(setup, "INSERT INTO c VALUES (10, 1), (11, 2)");
        await ExecuteAsync(setup, "CREATE TABLE s (id INT)");
        await ExecuteAsync(setup, "INSERT INTO s VALUES (1)");
        await ExecuteAsync(setup, "CREATE TABLE m (id INT)");
        await ExecuteAsync(setup, "INSERT INTO m VALUES (1), (9)");
        return database;
    }

    private static async Task ExecuteAsync(SqlDatabaseSession session, string sql)
        => await session.ExecuteAsync(sql, cancellationToken: TestTimeout.Token());

    private static async Task<string> RowsAsync(SqlDatabaseSession session)
        => await ParentsAsync(session) + " / " + await ReadAsync(session, "SELECT id, pid FROM c ORDER BY id");

    private static Task<string> ParentsAsync(SqlDatabaseSession session)
        => ReadAsync(session, "SELECT id FROM p ORDER BY id");

    private static Task<string> OrphansAsync(SqlDatabaseSession session)
        => ReadAsync(session, "SELECT id, pid FROM c WHERE pid IS NOT NULL AND NOT EXISTS (SELECT 1 FROM p WHERE p.id = c.pid) ORDER BY id");

    private static async Task<string> ReadAsync(SqlDatabaseSession session, string sql)
    {
        await using var set = (DatabaseResultSet)await session.ExecuteAsync(sql, cancellationToken: TestTimeout.Token());
        var rows = new List<string>();
        await foreach (var row in set.GetRowsAsync(TestTimeout.Token())) { rows.Add(string.Join(",", Enumerable.Range(0, row.FieldCount).Select(row.GetValue))); }
        return string.Join("|", rows);
    }
}
