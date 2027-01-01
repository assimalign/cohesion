using System.Collections.Generic;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Execution;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Database.Sql.Tests;

/// <summary>
/// Three transactions: one updates a parent row, one deletes or moves a child of it, and one deletes the parent. The
/// second must hold the parent row that the third will lock, whichever way the first one ends. It used to lock the
/// first one's new version. After a rollback of both, a committed child pointed at a parent that was gone.
/// </summary>
public sealed class SqlReleasedParentTests
{
    private static readonly string[] _statements =
    [
        "DELETE FROM c WHERE id = 10",
        "DELETE FROM c USING s WHERE c.id = s.id",
        "MERGE INTO c USING s ON c.id = s.id WHEN MATCHED THEN DELETE",
        "UPDATE c SET pid = 2 WHERE id = 10",
        "UPDATE c SET pid = 2 FROM s WHERE c.id = s.id",
        "MERGE INTO c USING s ON c.id = s.id WHEN MATCHED THEN UPDATE SET pid = 2",
        "INSERT INTO c VALUES (10, 2, 1) ON CONFLICT (id) DO UPDATE SET pid = EXCLUDED.pid",
        // A cascade reaches the child from its other parent.
        "DELETE FROM q WHERE id = 1",
    ];

    public static TheoryData<string, string, string, string, string> Releases
    {
        get
        {
            var data = new TheoryData<string, string, string, string, string>();
            foreach (string key in new[] { "PRIMARY KEY", "PRIMARY KEY CLUSTERED" })
            {
                foreach (string statement in _statements)
                {
                    foreach (string end in new[] { "ROLLBACK", "COMMIT" })
                    {
                        data.Add(key, statement, "READ COMMITTED", end, "NO ACTION");
                        data.Add(key, statement, "REPEATABLE READ", end, "NO ACTION");
                        data.Add(key, statement, "READ COMMITTED", end, "CASCADE");
                    }
                }
            }
            return data;
        }
    }

    [Theory(DisplayName = "Cohesion Test [SqlEngine] - Released parent: a transaction that takes a child away should hold the parent row that a delete will lock")]
    [MemberData(nameof(Releases))]
    public async Task ExecuteAsync_ParentUpdatedAtTheSameTime_ShouldNotStrandTheRestoredChildAsync(string key, string statement, string level, string end, string action)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("released-parent", new SqlDatabaseEngineOptions());
        var database = await CreateDatabaseAsync(engine, action, key);
        await using var updater = await database.CreateSessionAsync(TestTimeout.Token());
        await using var child = await database.CreateSessionAsync(TestTimeout.Token());
        await using var parent = await database.CreateSessionAsync(TestTimeout.Token());
        await ExecuteAsync(updater, "BEGIN");
        await ExecuteAsync(updater, "UPDATE p SET v = 1 WHERE id = 1");
        await ExecuteAsync(child, "BEGIN TRANSACTION ISOLATION LEVEL " + level);

        // Act: the child waits for the update, then the delete of the parent waits for the child.
        var release = ExecuteAsync(child, statement);
        bool hasWaited = !release.IsCompleted;
        await ExecuteAsync(updater, end);
        await release;
        var deletion = ExecuteAsync(parent, "DELETE FROM p WHERE id = 1");
        bool hasWaitedForTheChild = !deletion.IsCompleted;
        await ExecuteAsync(child, "ROLLBACK");

        // Assert
        if (action == "CASCADE") { await deletion; }
        else { (await Should.ThrowAsync<DatabaseException>(() => deletion)).Diagnostics[0].Code.ShouldBe("CS03039"); }
        (await ReadAsync(updater, "SELECT id, pid FROM c")).ShouldBe(action == "CASCADE" ? "" : "10,1");
        (await ReadAsync(updater, "SELECT id, v FROM p ORDER BY id")).ShouldBe(action == "CASCADE" ? "2,0" : end == "COMMIT" ? "1,1|2,0" : "1,0|2,0");
        hasWaited.ShouldBeTrue();
        hasWaitedForTheChild.ShouldBeTrue();
    }

    public static TheoryData<string, string, string> MovedKeys
    {
        get
        {
            var data = new TheoryData<string, string, string>();
            foreach (string key in new[] { "PRIMARY KEY", "PRIMARY KEY CLUSTERED" })
            {
                foreach (string level in new[] { "READ COMMITTED", "REPEATABLE READ" })
                {
                    data.Add(key, level, "UPDATE c SET code = NULL WHERE id = 10");
                    data.Add(key, level, "UPDATE c SET code = NULL FROM s WHERE c.id = s.id");
                    data.Add(key, level, "INSERT INTO c VALUES (10, NULL) ON CONFLICT (id) DO UPDATE SET code = EXCLUDED.code");
                    data.Add(key, level, "MERGE INTO c USING s ON c.id = s.id WHEN MATCHED THEN UPDATE SET code = NULL");
                    data.Add(key, level, "DELETE FROM c WHERE id = 10");
                }
            }
            return data;
        }
    }

    [Theory(DisplayName = "Cohesion Test [SqlEngine] - Released parent: a transaction that takes a child away should hold the row that has the parent key now")]
    [MemberData(nameof(MovedKeys))]
    public async Task ExecuteAsync_ParentKeyMovedToAnotherRow_ShouldHoldTheNewRowAsync(string key, string level, string statement)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("released-parent", new SqlDatabaseEngineOptions());
        var database = await engine.CreateDatabaseAsync("db", TestTimeout.Token());
        await using var updater = await database.CreateSessionAsync(TestTimeout.Token());
        await using var child = await database.CreateSessionAsync(TestTimeout.Token());
        await using var parent = await database.CreateSessionAsync(TestTimeout.Token());
        await ExecuteAsync(updater, $"CREATE TABLE p (id INT {key}, code INT UNIQUE)");
        await ExecuteAsync(updater, "INSERT INTO p VALUES (1, 1), (2, 2)");
        await ExecuteAsync(updater, $"CREATE TABLE c (id INT {key}, code INT REFERENCES p (code))");
        await ExecuteAsync(updater, "INSERT INTO c VALUES (10, 1)");
        await ExecuteAsync(updater, "CREATE TABLE s (id INT)");
        await ExecuteAsync(updater, "INSERT INTO s VALUES (10)");
        await ExecuteAsync(updater, "BEGIN");
        await ExecuteAsync(updater, "UPDATE p SET code = 3 - code");
        await ExecuteAsync(child, "BEGIN TRANSACTION ISOLATION LEVEL " + level);

        // Act: the child waits for the update that gives its parent key to the other row.
        var release = ExecuteAsync(child, statement);
        bool hasWaited = !release.IsCompleted;
        await ExecuteAsync(updater, "COMMIT");
        await release;
        var deletion = ExecuteAsync(parent, "DELETE FROM p WHERE id = 2");
        bool hasWaitedForTheChild = !deletion.IsCompleted;
        await ExecuteAsync(child, "ROLLBACK");

        // Assert
        (await Should.ThrowAsync<DatabaseException>(() => deletion)).Diagnostics[0].Code.ShouldBe("CS03039");
        (await ReadAsync(updater, "SELECT id, code FROM c")).ShouldBe("10,1");
        (await ReadAsync(updater, "SELECT id, code FROM p ORDER BY id")).ShouldBe("1,2|2,1");
        hasWaited.ShouldBeTrue();
        hasWaitedForTheChild.ShouldBeTrue();
    }

    [Theory(DisplayName = "Cohesion Test [SqlEngine] - Released parent: a child of a parent that nobody updates should go without a wait")]
    [InlineData("UPDATE p SET v = 1 WHERE id = 2")]
    [InlineData("INSERT INTO p VALUES (3, 0)")]
    [InlineData("DELETE FROM p WHERE id = 2")]
    public async Task ExecuteAsync_OtherParentUpdated_ShouldNotWaitAsync(string other)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("released-parent", new SqlDatabaseEngineOptions());
        var database = await CreateDatabaseAsync(engine, "NO ACTION");
        await using var updater = await database.CreateSessionAsync(TestTimeout.Token());
        await using var child = await database.CreateSessionAsync(TestTimeout.Token());
        await ExecuteAsync(updater, "BEGIN");
        await ExecuteAsync(updater, other);

        // Act
        var release = ExecuteAsync(child, "DELETE FROM c WHERE id = 10");
        bool hasWaited = !release.IsCompleted;
        await ExecuteAsync(updater, "ROLLBACK");
        await release;

        // Assert
        hasWaited.ShouldBeFalse();
        (await ReadAsync(updater, "SELECT id FROM c")).ShouldBeEmpty();
    }

    [Theory(DisplayName = "Cohesion Test [SqlEngine] - Released parent: a transaction should take away the child of a parent that it updated itself")]
    [InlineData("DELETE FROM c WHERE id = 10; DELETE FROM p WHERE id = 1", "", "2,0")]
    [InlineData("UPDATE c SET pid = 2 WHERE id = 10; DELETE FROM p WHERE id = 1", "10,2", "2,0")]
    [InlineData("UPDATE p SET v = 2 WHERE id = 1; DELETE FROM c WHERE id = 10", "", "1,2|2,0")]
    public async Task ExecuteAsync_OwnParentUpdate_ShouldNotWaitAsync(string statements, string children, string parents)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("released-parent", new SqlDatabaseEngineOptions());
        var database = await CreateDatabaseAsync(engine, "NO ACTION");
        await using var session = await database.CreateSessionAsync(TestTimeout.Token());
        await ExecuteAsync(session, "BEGIN");
        await ExecuteAsync(session, "UPDATE p SET v = 1 WHERE id = 1");

        // Act
        foreach (string statement in statements.Split(';')) { await ExecuteAsync(session, statement); }
        await ExecuteAsync(session, "COMMIT");

        // Assert
        (await ReadAsync(session, "SELECT id, pid FROM c")).ShouldBe(children);
        (await ReadAsync(session, "SELECT id, v FROM p ORDER BY id")).ShouldBe(parents);
    }

    /// <summary>
    /// The parents p and q, one child of both, and the source s that names the child.
    /// </summary>
    private static async Task<SqlDatabase> CreateDatabaseAsync(SqlDatabaseEngine engine, string action, string key = "PRIMARY KEY")
    {
        var database = await engine.CreateDatabaseAsync("db", TestTimeout.Token());
        await using var setup = await database.CreateSessionAsync(TestTimeout.Token());
        await ExecuteAsync(setup, $"CREATE TABLE p (id INT {key}, v INT)");
        await ExecuteAsync(setup, "INSERT INTO p VALUES (1, 0), (2, 0)");
        await ExecuteAsync(setup, $"CREATE TABLE q (id INT {key})");
        await ExecuteAsync(setup, "INSERT INTO q VALUES (1)");
        await ExecuteAsync(setup, $"CREATE TABLE c (id INT {key}, pid INT REFERENCES p (id) ON DELETE {action}, qid INT REFERENCES q (id) ON DELETE CASCADE)");
        await ExecuteAsync(setup, "INSERT INTO c VALUES (10, 1, 1)");
        await ExecuteAsync(setup, "CREATE TABLE s (id INT)");
        await ExecuteAsync(setup, "INSERT INTO s VALUES (10)");
        return database;
    }

    private static async Task ExecuteAsync(SqlDatabaseSession session, string sql)
        => await session.ExecuteAsync(sql, cancellationToken: TestTimeout.Token());

    private static async Task<string> ReadAsync(SqlDatabaseSession session, string sql)
    {
        var rows = new List<string>();
        await using var result = (await session.ExecuteAsync(sql, cancellationToken: TestTimeout.Token())).ShouldBeAssignableTo<DatabaseResultSet>();
        await foreach (var row in result.GetRowsAsync(TestTimeout.Token()))
        {
            var values = new object?[row.FieldCount];
            for (int index = 0; index < values.Length; index++) { values[index] = row.GetValue(index); }
            rows.Add(string.Join(",", values));
        }
        return string.Join("|", rows);
    }
}
