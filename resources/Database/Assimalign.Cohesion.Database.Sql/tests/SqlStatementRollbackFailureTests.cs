using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Sql.Tests.TestObjects;
using Assimalign.Cohesion.Database.Storage;

namespace Assimalign.Cohesion.Database.Sql.Tests;

/// <summary>
/// A statement larger than the buffer pool fails because a page could not be written, and taking it
/// back needs the same device: the pages it changed are read again, and their frames written first.
/// </summary>
public sealed class SqlStatementRollbackFailureTests
{
    private const string databaseName = "shop";
    private const int rows = 300;

    [Fact(DisplayName = "Cohesion Test [SqlEngine] - Statement rollback: a device that works again after a few writes fails the statement alone")]
    public async Task ExecuteAsync_WritesFailAndRecover_ShouldFailTheStatementAlone()
    {
        // Arrange
        var strategy = new FaultInjectingJournalSqlStorageStrategy(durable: true);
        await using var engine = SqlDatabaseEngine.Create("sql-engine", Options(strategy));
        var database = await SeedAsync(engine);
        await using var session = await database.CreateSessionAsync();
        var faults = strategy.Faults(databaseName);

        // Act: one eviction of the statement fails, and so do the next two writes, which its rollback needs.
        FailAfterTheNextWrite(strategy, () => faults.FailNextPageWrites(3));
        var error = await Should.ThrowAsync<DatabaseException>(async () => await session.ExecuteAsync(update));

        // Assert: the pages are free again, so the same statement and a checkpoint run.
        error.ShouldNotBeOfType<DatabaseOfflineException>();
        faults.PageWriteFailures.ShouldBe(3);
        database.IsOffline.ShouldBeFalse();
        database.DataStorage.HasActiveTransactions.ShouldBeFalse();
        await ShouldHoldTheRowsAsync(database, group: 1);
        await session.ExecuteAsync(update);
        await ShouldHoldTheRowsAsync(database, group: 2);
        database.DataStorage.Checkpoint();
    }

    [Fact(DisplayName = "Cohesion Test [SqlEngine] - Statement rollback: a device that keeps failing takes the database offline, and the reopen holds the committed rows")]
    public async Task ExecuteAsync_WritesKeepFailing_ShouldTakeTheDatabaseOffline()
    {
        // Arrange
        var strategy = new FaultInjectingJournalSqlStorageStrategy(durable: true);
        await using var engine = SqlDatabaseEngine.Create("sql-engine", Options(strategy));
        var database = await SeedAsync(engine);
        await using var session = await database.CreateSessionAsync();
        var faults = strategy.Faults(databaseName);

        // Act
        FailAfterTheNextWrite(strategy, () => faults.FailPageWrites = true);
        await Should.ThrowAsync<DatabaseException>(async () => await session.ExecuteAsync(update));
        var refusal = await Should.ThrowAsync<DatabaseOfflineException>(async () => await session.ExecuteAsync("SELECT COUNT(*) FROM t"));
        faults.Clear();
        var reopened = await engine.OpenDatabaseAsync(databaseName);

        // Assert
        refusal.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS04004");
        refusal.Message.ShouldContain("the restore of a rolled-back page of its storage failed");
        StorageOfflineException.Find(refusal)!.Cause.ShouldBe(StorageOfflineCause.PageRestore);
        reopened.IsOffline.ShouldBeFalse();
        engine.OfflineDatabases.ShouldBeEmpty();
        await ShouldHoldTheRowsAsync(reopened, group: 1);
        await using var next = await reopened.CreateSessionAsync();
        await next.ExecuteAsync(update);
        await ShouldHoldTheRowsAsync(reopened, group: 2);
    }

    private const string update = "UPDATE t SET grp = grp + 1, payload = UPPER(payload)";

    private static SqlDatabaseEngineOptions Options(FaultInjectingJournalSqlStorageStrategy strategy) => new()
    {
        StorageStrategy = strategy,
        BufferPoolCapacity = 1024 * 1024,
        CheckpointInterval = TimeSpan.FromHours(1),
        PageWriteBackInterval = TimeSpan.FromHours(1),
        MaintenanceInterval = TimeSpan.FromHours(1),
    };

    // Two rows fill a page, so the table alone is larger than the pool of 128 pages.
    private static async Task<SqlDatabase> SeedAsync(SqlDatabaseEngine engine)
    {
        var database = await engine.CreateDatabaseAsync(databaseName);
        await using var session = await database.CreateSessionAsync();
        await session.ExecuteAsync("CREATE TABLE t (id INT NOT NULL PRIMARY KEY, grp INT NOT NULL, payload VARCHAR(4000) NOT NULL)");
        await session.ExecuteAsync("CREATE INDEX ix_t ON t (grp, id)");
        for (int first = 0; first < rows; first += 50)
        {
            string values = string.Join(", ", Enumerable.Range(first, 50).Select(id => $"({id}, 1, '{new string('x', 3500)}')"));
            await session.ExecuteAsync("INSERT INTO t (id, grp, payload) VALUES " + values);
        }

        database.DataStorage.Checkpoint();
        return database;
    }

    private static void FailAfterTheNextWrite(FaultInjectingJournalSqlStorageStrategy strategy, Action fail)
    {
        int armed = 0;
        strategy.BeforeDataWrite = _ =>
        {
            if (Interlocked.Exchange(ref armed, 1) == 0) { fail(); }
        };
    }

    private static async Task ShouldHoldTheRowsAsync(SqlDatabase database, int group)
    {
        await using var session = await database.CreateSessionAsync();
        foreach (string source in new[] { "t", $"t WHERE grp = {group}", $"t WHERE grp = {group} AND id >= 0" })
        {
            var result = await session.ExecuteAsync("SELECT COUNT(*), SUM(id), MIN(grp), MAX(grp) FROM " + source);
            await using var set = result.ShouldBeAssignableTo<DatabaseResultSet>().ShouldNotBeNull();
            var read = new List<long[]>();
            await foreach (var row in set.GetRowsAsync())
            {
                read.Add(Enumerable.Range(0, 4).Select(column => Convert.ToInt64(row.GetValue(column))).ToArray());
            }

            read.ShouldHaveSingleItem().ShouldBe(new long[] { rows, rows * (rows - 1) / 2, group, group }, source);
        }
    }
}
