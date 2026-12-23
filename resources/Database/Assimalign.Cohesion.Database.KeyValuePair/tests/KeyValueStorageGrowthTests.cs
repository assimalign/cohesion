using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Storage.Units;

namespace Assimalign.Cohesion.Database.KeyValuePair.Tests;

using static KeyValueTestHarness;

/// <summary>
/// A checkpoint must describe the physical file even when a refused allocation
/// has left a reusable page number beyond its end.
/// </summary>
public sealed class KeyValueStorageGrowthTests
{
    [Theory(DisplayName = "Cohesion Test [Database.KeyValuePair] - A clean close after refused growth preserves every acknowledged row")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OpenDatabaseAsync_GrowthRefusedBeforeClose_ShouldReadEveryCommittedRowAsync(bool pinPool)
    {
        // Arrange. Each row needs its own page.
        var token = TestTimeout.Token();
        var strategy = new FaultInjectingJournalStorageStrategy(durable: true);
        await using var engine = KeyValueDatabaseEngine.Create("growth", new() { StorageStrategy = strategy });
        var database = await engine.CreateDatabaseAsync("sales", token);
        var storage = database.DataStorage;
        string first = new('a', 5000);
        string second = new('b', 5000);
        await using (var writer = await database.CreateSessionAsync(token))
        {
            await database.PutAsync(writer, Bytes("one"), Bytes(first), cancellationToken: token);
            await database.PutAsync(writer, Bytes("two"), Bytes(second), cancellationToken: token);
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
                    await database.PutAsync(writer, Bytes("three"), Bytes(first), cancellationToken: token));
                refusal.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CV06105");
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
        var entries = new List<(string Key, string Value)>();
        await foreach (var entry in reopened.ScanAsync(reader, cancellationToken: token))
        {
            entries.Add((Text(entry.Key), Text(entry.Value)));
        }
        entries.ShouldBe([("one", first), ("two", second)]);
    }
}
