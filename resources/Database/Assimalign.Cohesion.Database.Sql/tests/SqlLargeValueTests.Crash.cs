using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Sql.Tests.TestObjects;
using Assimalign.Cohesion.Database.Storage;

namespace Assimalign.Cohesion.Database.Sql.Tests;

public sealed partial class SqlLargeValueTests
{
    [Theory(DisplayName = "Cohesion Test [Database] - Large values: Should recover one complete state and no stray page at every crash point")]
    [InlineData("INSERT INTO t VALUES(3, @v, 3)", StorageCommitDurability.Synchronous)]
    [InlineData("INSERT INTO t VALUES(3, @v, 3)", StorageCommitDurability.Grouped)]
    [InlineData("INSERT INTO t VALUES(3, @v, 3)", StorageCommitDurability.None)]
    [InlineData("UPDATE t SET big = @v WHERE id = 1", StorageCommitDurability.Synchronous)]
    [InlineData("UPDATE t SET big = @v WHERE id = 1", StorageCommitDurability.None)]
    [InlineData("UPDATE t SET other = 7", StorageCommitDurability.Synchronous)]
    [InlineData("DELETE FROM t WHERE id = 1", StorageCommitDurability.Synchronous)]
    [InlineData("DELETE FROM t WHERE id = 1", StorageCommitDurability.None)]
    [InlineData("CREATE TABLE c AS SELECT * FROM t", StorageCommitDurability.Synchronous)]
    [InlineData("ALTER TABLE t ALTER COLUMN big TYPE VARCHAR(200000)", StorageCommitDurability.Synchronous)]
    [InlineData("TRUNCATE TABLE t", StorageCommitDurability.Synchronous)]
    [InlineData("DROP TABLE t", StorageCommitDurability.Synchronous)]
    public async Task Open_CrashAtEachWrite_ShouldKeepOneCompleteStateAsync(string sql, StorageCommitDurability durability)
    {
        // Arrange
        var storage = new CrashCaptureSqlStorageStrategy(durability);
        CrashCaptureSqlStorageStrategy.CrashPointRecorder recorder;
        string before, after;
        await using (var database = await LargeValueDatabase.CreateAsync(new() { StorageStrategy = storage, Durability = durability }))
        {
            await SeedAsync(database, rows: 2);
            database.Database.CheckpointDataStorage();
            before = await StateAsync(database);
            using (recorder = storage.RecordCrashPoints())
            {
                recorder.Capture();

                // Act: the write is on disk before its commit, so a crash also meets an open transaction.
                if (sql.StartsWith("CREATE", StringComparison.Ordinal) || sql.StartsWith("ALTER", StringComparison.Ordinal) ||
                    sql.StartsWith("DROP", StringComparison.Ordinal) || sql.StartsWith("TRUNCATE", StringComparison.Ordinal))
                {
                    await database.ExecuteAsync(sql);
                }
                else
                {
                    await database.ExecuteAsync("BEGIN");
                    await database.ExecuteAsync(sql, ("v", LargeValueDatabase.Text(large, 40)));
                    database.Database.CheckpointDataStorage();
                    recorder.Capture();
                    await database.ExecuteAsync("COMMIT");
                }
                database.Database.CheckpointDataStorage();
                database.Purge();
                database.Database.CheckpointDataStorage();
            }
            after = await StateAsync(database);
        }

        // Assert
        after.ShouldNotBe(before);
        recorder.Count.ShouldBeGreaterThan(3);
        var states = new HashSet<string>();
        for (int point = 0; point < recorder.Count; point++)
        {
            await using var recovered = await LargeValueDatabase.OpenAsync(new() { StorageStrategy = recorder.Open(point), Durability = durability });
            states.Add(await StateAsync(recovered));
        }
        states.SetEquals([before, after]).ShouldBeTrue();
    }

    [Fact(DisplayName = "Cohesion Test [Database] - Large values: Should recover a savepoint rollback at every crash point")]
    public async Task Open_CrashAroundSavepointRollback_ShouldKeepOneCompleteStateAsync()
    {
        // Arrange
        var storage = new CrashCaptureSqlStorageStrategy();
        CrashCaptureSqlStorageStrategy.CrashPointRecorder recorder;
        string before, after;
        await using (var database = await LargeValueDatabase.CreateAsync(new() { StorageStrategy = storage }))
        {
            await SeedAsync(database, rows: 2);
            database.Database.CheckpointDataStorage();
            before = await StateAsync(database);

            // Act
            using (recorder = storage.RecordCrashPoints())
            {
                await database.ExecuteAsync("BEGIN");
                await database.ExecuteAsync("UPDATE t SET big = @v WHERE id = 1", ("v", LargeValueDatabase.Text(large, 41)));
                database.Database.CheckpointDataStorage();
                await database.ExecuteAsync("SAVEPOINT s");
                await database.ExecuteAsync("UPDATE t SET big = @v", ("v", LargeValueDatabase.Text(large, 42)));
                await database.ExecuteAsync("INSERT INTO t VALUES(5, @v, 5)", ("v", LargeValueDatabase.Text(large, 43)));
                database.Database.CheckpointDataStorage();
                recorder.Capture();
                await database.ExecuteAsync("ROLLBACK TO SAVEPOINT s");
                database.Database.CheckpointDataStorage();
                recorder.Capture();
                await database.ExecuteAsync("COMMIT");
                database.Database.CheckpointDataStorage();
            }
            after = await StateAsync(database);
        }

        // Assert
        var states = new HashSet<string>();
        for (int point = 0; point < recorder.Count; point++)
        {
            await using var recovered = await LargeValueDatabase.OpenAsync(new() { StorageStrategy = recorder.Open(point) });
            states.Add(await StateAsync(recovered));
        }
        states.SetEquals([before, after]).ShouldBeTrue();
    }

    // The rows of every table and, after a purge, how many chunks its values take. A stray chunk or
    // page is a difference: the count is compared with what the live rows need.
    private static async Task<string> StateAsync(LargeValueDatabase database)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await ReclamationWait.DrainReclamationAsync(database.Database, timeout.Token);
        database.Purge();
        var state = new List<string>();
        int needed = 0, found = 0;
        foreach (var table in database.Database.Catalog.Tables.OrderBy(table => table.Name, StringComparer.Ordinal))
        {
            var rows = await database.RowsAsync($"SELECT id, big, other FROM {table.Name} ORDER BY id");
            needed += rows.Count(row => row[1] is not null) * ChunksOf(large);
            found += database.Chunks(table.ObjectId);
            state.Add($"{table.Name}({table.Columns[1].Type.Type} {table.Columns[1].Type.MaxLength}): " + string.Join(";", rows.Select(row => $"{row[0]}={((string?)row[1])?[..20]}/{((string?)row[1])?.Length}/{row[2]}")));
        }
        found.ShouldBe(needed);
        OwnedPages(database).ShouldBe(database.Database.Catalog.Tables.Sum(table => (long)database.Pages(table.ObjectId)));
        return string.Join("|", state);
    }

    // Every page whose owner is in the range of the large values, also of a table that is gone.
    private static long OwnedPages(LargeValueDatabase database)
    {
        long count = 0;
        var pages = database.Database.DataStorage.PageManager;
        for (long page = 1; page < pages.PageCount; page++)
        {
            ulong owner;
            try { owner = pages.GetPageOwner(page); }
            catch (StorageException) { continue; }
            if (owner is > (1UL << 63) and < ulong.MaxValue - 1) { count++; }
        }
        return count;
    }
}
