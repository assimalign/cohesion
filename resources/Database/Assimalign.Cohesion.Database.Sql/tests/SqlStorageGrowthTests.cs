using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Sql.Tests.TestObjects;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Storage.Units;

namespace Assimalign.Cohesion.Database.Sql.Tests;

/// <summary>
/// A checkpoint must describe the physical file even when a refused allocation
/// has left a reusable page number beyond its end.
/// </summary>
public sealed class SqlStorageGrowthTests
{
    [Theory(DisplayName = "Cohesion Test [Database.Sql] - A clean close after refused growth preserves every acknowledged row")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OpenDatabaseAsync_GrowthRefusedBeforeClose_ShouldReadEveryCommittedRowAsync(bool pinPool)
    {
        // Arrange. Each row needs its own page.
        var token = TestTimeout.Token();
        var strategy = new FaultInjectingJournalSqlStorageStrategy(durable: true);
        await using var engine = SqlDatabaseEngine.Create("growth", new() { StorageStrategy = strategy });
        var database = await engine.CreateDatabaseAsync("sales", token);
        var storage = database.DataStorage;
        string first = new('a', 5000);
        string second = new('b', 5000);
        await using (var writer = await database.CreateSessionAsync(token))
        {
            await writer.ExecuteAsync("CREATE TABLE t (id INT, body TEXT)", cancellationToken: token);
            await writer.ExecuteAsync($"INSERT INTO t VALUES (1, '{first}'), (2, '{second}')", cancellationToken: token);
            long length = storage.Data.Length;
            storage.PageManager.PageCount.ShouldBe(length / Page.Size);
            storage.PageManager.FreePageCount.ShouldBe(0L);
            var pins = new List<StoragePageHandle>();
            var faults = strategy.Faults("sales");
            try
            {
                if (pinPool)
                {
                    // Page zero lives outside the pool.
                    storage.BufferPoolCapacity = (int)storage.PageManager.PageCount - 1;
                    for (long page = 1; page < storage.PageManager.PageCount; ++page)
                    {
                        pins.Add(storage.PageManager.GetPage((PageId)page));
                    }
                }
                else { faults.BeforeDataGrowth = () => throw new IOException("Disk full."); }

                // Act. Both failures return the reserved page number before the file grows.
                var refusal = await Should.ThrowAsync<DatabaseException>(async () =>
                    await writer.ExecuteAsync($"INSERT INTO t VALUES (3, '{first}')", cancellationToken: token));
                refusal.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS06041");
                refusal.Message.ShouldContain(pinPool ? "all pages are pinned" : "Disk full.", Case.Sensitive);
                storage.IsOffline.ShouldBeFalse();
                storage.Data.Length.ShouldBe(length);
                storage.PageManager.PageCount.ShouldBe(length / Page.Size + 1);
                storage.PageManager.FreePageCount.ShouldBe(1L);
            }
            finally
            {
                foreach (var pin in pins) { pin.Dispose(); }
                faults.BeforeDataGrowth = null;
            }
        }
        await database.DisposeAsync();

        // Assert
        var reopened = await engine.OpenDatabaseAsync("sales", token);
        reopened.ShouldNotBeSameAs(database);
        await using var reader = await reopened.CreateSessionAsync(token);
        await using var result = (await reader.ExecuteAsync("SELECT id, body FROM t ORDER BY id", cancellationToken: token))
            .ShouldBeAssignableTo<DatabaseResultSet>().ShouldNotBeNull();
        var rows = new List<(int Id, string Body)>();
        await foreach (var row in result.GetRowsAsync(token))
        {
            rows.Add((Convert.ToInt32(row.GetValue(0)), row.GetValue(1).ShouldBeOfType<string>()));
        }
        rows.ShouldBe([(1, first), (2, second)]);
    }
}
