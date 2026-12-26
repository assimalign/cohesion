using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Sql.Tests.TestObjects;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Sql.Tests;

public sealed partial class SqlLargeValueTests
{
    [Theory(DisplayName = "Cohesion Test [Database] - Large values: Should check a foreign key whose own column is stored outside the row")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ForeignKey_KeyStoredOutsideTheRow_ShouldDecideAsUsualAsync(bool indexed)
    {
        // Arrange
        await using var database = await LargeValueDatabase.CreateAsync();
        await CreateReferencingAsync(database, "");
        if (indexed) { await database.ExecuteAsync("CREATE INDEX ix_c ON c(k)"); }
        await database.ExecuteAsync($"INSERT INTO c VALUES {Child(1, 'a')}");
        database.Chunks("c").ShouldBe(1);

        // Act
        var orphan = await Should.ThrowAsync<DatabaseException>(() => database.ExecuteAsync($"INSERT INTO c VALUES {Child(2, 'x')}"));
        var moved = await Should.ThrowAsync<DatabaseException>(() => database.ExecuteAsync($"UPDATE c SET k = '{Key('x')}'"));
        var referenced = await Should.ThrowAsync<DatabaseException>(() => database.ExecuteAsync("DELETE FROM p WHERE v = 1"));
        await database.ExecuteAsync($"UPDATE c SET k = '{Key('b')}'");
        await database.ExecuteAsync("DELETE FROM p WHERE v = 1");
        database.Purge();

        // Assert
        orphan.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS03039");
        moved.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS03039");
        referenced.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS03039");
        Same(await database.RowsAsync("SELECT id, k FROM c"), [[1, Key('b')]]);
        database.Chunks("c").ShouldBe(1);
    }

    [Theory(DisplayName = "Cohesion Test [Database] - Large values: Should follow a parent whose key the children store outside their rows")]
    [InlineData("ON DELETE CASCADE ON UPDATE CASCADE")]
    [InlineData("ON DELETE CASCADE ON UPDATE CASCADE DEFERRABLE INITIALLY DEFERRED")]
    public async Task ForeignKeyAction_KeyStoredOutsideTheRow_ShouldReachTheChildrenAsync(string action)
    {
        // Arrange
        await using var database = await LargeValueDatabase.CreateAsync();
        await CreateReferencingAsync(database, action);
        await database.ExecuteAsync($"INSERT INTO c VALUES {Child(1, 'a')}, {Child(2, 'b')}, {Child(3, 'a')}");

        // Act
        await database.ExecuteAsync($"UPDATE p SET k = '{Key('z')}' WHERE v = 1");
        await database.ExecuteAsync("DELETE FROM p WHERE v = 2");
        database.Purge();

        // Assert
        Same(await database.RowsAsync("SELECT id, k FROM c ORDER BY id"), [[1, Key('z')], [3, Key('z')]]);
        database.Chunks("c").ShouldBe(2);
    }

    [Fact(DisplayName = "Cohesion Test [Database] - Large values: Should check a deferred foreign key at the commit from the stored key")]
    public async Task Commit_DeferredKeyStoredOutsideTheRow_ShouldCheckItAsync()
    {
        // Arrange
        await using var database = await LargeValueDatabase.CreateAsync();
        await CreateReferencingAsync(database, "DEFERRABLE INITIALLY DEFERRED");

        // Act
        await database.ExecuteAsync("BEGIN");
        await database.ExecuteAsync($"INSERT INTO c VALUES {Child(1, 'x')}");
        await database.ExecuteAsync($"INSERT INTO p VALUES ('{Key('x')}', 3)");
        await database.ExecuteAsync("COMMIT");
        await database.ExecuteAsync("BEGIN");
        await database.ExecuteAsync($"INSERT INTO c VALUES {Child(2, 'y')}");
        await Should.ThrowAsync<DatabaseException>(() => database.ExecuteAsync("COMMIT"));

        // Assert
        Same(await database.RowsAsync("SELECT id, k FROM c"), [[1, Key('x')]]);
        database.Chunks("c").ShouldBe(1);
    }

    [Theory(DisplayName = "Cohesion Test [Database] - Large values: Should not take a value that another transaction is undoing for damage")]
    [InlineData("ROLLBACK", null, 0)]
    [InlineData("ROLLBACK TO SAVEPOINT before", null, 0)]
    [InlineData("ROLLBACK", "with a stored key", 1)]
    [InlineData("ROLLBACK", "without a stored key", 0)]
    public async Task DeleteParent_ChildUndoneDuringTheCheck_ShouldIgnoreItAsync(string undo, string? successor, int chunks)
    {
        // Arrange: the check decodes the row of a running transaction, which ends before the check reads
        // the key. In the last cases another row takes the slot of the row, and one also that of its key.
        await using var database = await LargeValueDatabase.CreateAsync();
        await CreateReferencingAsync(database, "");
        await using var writer = await database.Database.CreateSessionAsync();
        foreach (string sql in new[] { "BEGIN", "SAVEPOINT before", $"INSERT INTO c VALUES {Child(1, 'a')}" }) { await writer.ExecuteAsync(sql); }
        bool undone = false;
        database.Database.DataStorage.LargeValueReading = _ =>
        {
            if (undone) { return; }
            undone = true;
            writer.ExecuteAsync(undo).AsTask().GetAwaiter().GetResult();
            if (successor is null) { return; }
            string row = successor == "with a stored key" ? $"INSERT INTO c VALUES {Child(1, 'c')}" : "INSERT INTO c(id) VALUES (1)";
            writer.ExecuteAsync(row).AsTask().GetAwaiter().GetResult();
        };

        // Act
        await database.ExecuteAsync("DELETE FROM p WHERE v = 2");

        // Assert
        undone.ShouldBeTrue();
        Same(await database.RowsAsync("SELECT v FROM p ORDER BY v"), [[1], [3]]);
        database.Chunks("c").ShouldBe(chunks);
    }

    [Theory(DisplayName = "Cohesion Test [Database] - Large values: Should report a lost key of a decided row to the check that reads it")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DeleteParent_LostKey_ShouldReportItUnlessTheWriterIsUndecidedAsync(bool committed)
    {
        // Arrange: an undo can remove a key before the row that has it.
        await using var database = await LargeValueDatabase.CreateAsync();
        await CreateReferencingAsync(database, "");
        await using var writer = await database.Database.CreateSessionAsync();
        await writer.ExecuteAsync("BEGIN");
        await writer.ExecuteAsync($"INSERT INTO c VALUES {Child(1, 'a')}");
        if (committed) { await writer.ExecuteAsync("COMMIT"); }
        database.RemoveChunk(ChildPointer(database).Location);

        // Act
        var failure = await Record.ExceptionAsync(() => database.ExecuteAsync("DELETE FROM p WHERE v = 2"));

        // Assert
        if (committed) { failure.ShouldNotBeNull().GetBaseException().ShouldBeOfType<StorageCorruptionException>().Message.ShouldContain("'k'", Case.Sensitive); }
        else { failure.ShouldBeNull(); }
    }

    [Fact(DisplayName = "Cohesion Test [Database] - Large values: Should keep every value whole while sessions write, undo, read and purge")]
    public async Task ExecuteAsync_ConcurrentSessions_ShouldReadWholeValuesAsync()
    {
        // Arrange: each text repeats the number that its row has, so a reader can tell a value of another version.
        const int rounds = 40;
        await using var database = await LargeValueDatabase.CreateAsync();
        await database.ExecuteAsync("CREATE TABLE t(id INT PRIMARY KEY, n INT, big TEXT)");
        for (int id = 0; id < 6; id++) { await database.ExecuteAsync($"INSERT INTO t VALUES({id}, 0, @v)", ("v", Repeated(0))); }
        await CreateReferencingAsync(database, "");
        int running = 4;

        // Act
        await Task.WhenAll(
            CountAsync(() => WriteAsync(0)), CountAsync(() => WriteAsync(3)), CountAsync(ReferenceAsync), CountAsync(ReleaseAsync),
            Task.Run(ReadAsync), Task.Run(ReadAsync), Task.Run(PurgeAsync));
        database.Purge();

        // Assert
        foreach (var row in await database.RowsAsync("SELECT n, big FROM t")) { row[1].ShouldBe(Repeated((int)row[0]!)); }
        database.Chunks("t").ShouldBe(6 * ChunksOf(9_000));
        database.Chunks("c").ShouldBe(0);

        // The readers and the purge go on until the last writer ends, also one that fails.
        async Task CountAsync(Func<Task> work)
        {
            try { await Task.Run(work); }
            finally { Interlocked.Decrement(ref running); }
        }

        // Two of these change rows of their own, and every third change is undone.
        async Task WriteAsync(int first)
        {
            await using var session = await database.Database.CreateSessionAsync();
            for (int round = 1; round <= rounds; round++)
            {
                await session.ExecuteAsync("BEGIN");
                await session.ExecuteAsync($"UPDATE t SET n = {round}, big = '{Repeated(round)}' WHERE id >= {first} AND id < {first + 3}");
                await session.ExecuteAsync(round % 3 == 0 ? "ROLLBACK" : "COMMIT");
            }
        }

        async Task ReferenceAsync()
        {
            await using var session = await database.Database.CreateSessionAsync();
            for (int round = 0; round < rounds; round++)
            {
                await session.ExecuteAsync("BEGIN");
                await session.ExecuteAsync("INSERT INTO c VALUES " + string.Join(", ", Enumerable.Range(0, 6).Select(id => Child(id, 'a'))));
                await session.ExecuteAsync("ROLLBACK");
            }
        }

        async Task ReleaseAsync()
        {
            await using var session = await database.Database.CreateSessionAsync();
            for (int round = 0; round < rounds; round++)
            {
                await session.ExecuteAsync($"INSERT INTO p VALUES ('{Key('m')}', 9)");
                await session.ExecuteAsync("DELETE FROM p WHERE v = 9");
            }
        }

        async Task ReadAsync()
        {
            await using var session = await database.Database.CreateSessionAsync();
            while (Volatile.Read(ref running) > 0)
            {
                foreach (var row in await LargeValueDatabase.RowsAsync(session, "SELECT n, big FROM t")) { row[1].ShouldBe(Repeated((int)row[0]!)); }
            }
        }

        async Task PurgeAsync()
        {
            while (Volatile.Read(ref running) > 0)
            {
                database.Purge();
                await Task.Yield();
            }
        }

        static string Repeated(int number) => string.Concat(Enumerable.Repeat($"{number:D3}", 3_000));
    }

    // A key of 891 characters is the longest value of a child row that is just too long, so the row moves the key alone.
    private static async Task CreateReferencingAsync(LargeValueDatabase database, string action)
    {
        await database.ExecuteAsync("CREATE TABLE p(k VARCHAR(900) PRIMARY KEY, v INT)");
        await database.ExecuteAsync($"INSERT INTO p VALUES ('{Key('a')}', 1), ('{Key('b')}', 2), ('{Key('c')}', 3)");
        await database.ExecuteAsync($"CREATE TABLE c(id INT PRIMARY KEY, k VARCHAR(900) REFERENCES p(k) {action}, " +
            string.Join(", ", Enumerable.Range(0, 10).Select(column => $"c{column} VARCHAR(800)")) + ")");
    }

    private static string Key(char first) => first + new string('k', 890);

    private static string Child(int id, char key)
        => $"({id}, '{Key(key)}', {string.Join(", ", Enumerable.Repeat($"'{new string('s', 790)}'", 10))})";

    private static SqlLargeValuePointer ChildPointer(LargeValueDatabase database)
    {
        using var records = database.Database.DataStorage.GetUnitIterator(database.Table("c").ObjectId);
        records.MoveNext().ShouldBeTrue();
        SqlRowCodec.ReadStamps(records.Current.Data.Span).Deleter.ShouldBe(TransactionSequence.None);
        return SqlRowCodec.ReadPointers(records.Current.Data.Span).ShouldNotBeNull().ShouldHaveSingleItem();
    }
}
