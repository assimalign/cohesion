using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Indexing;
using Assimalign.Cohesion.Database.KeyValuePair.Internal;
using Assimalign.Cohesion.Database.KeyValuePair.Tests;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.KeyValuePair.Catalog.Tests;

public sealed class KeyValueCatalogCloseTests
{
    [Theory(DisplayName = "Cohesion Test [Database.KeyValuePair] - Close drains paused admission and confirms a changed registration after coordinator shutdown")]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Dispose_ChangedRegistrationDuringPause_ShouldReopenWithExactlyOnePrimaryAsync(bool asynchronous, bool failFlush)
    {
        // Arrange: roots stay fixed on splits. Make only the cached export stale so both
        // crash images still have a valid primary and the close must refresh the export.
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var strategy = new FaultInjectingJournalStorageStrategy(durable: true);
        await using var engine = KeyValueDatabaseEngine.Create("close", new()
        {
            StorageStrategy = strategy,
            Durability = StorageCommitDurability.Synchronous,
            CheckpointJournalSize = 0,
            CheckpointInterval = TimeSpan.FromHours(1),
            PageWriteBackInterval = TimeSpan.FromHours(1),
            MaintenanceInterval = TimeSpan.FromHours(1),
        });
        var database = await engine.CreateDatabaseAsync("source", guard.Token);
        await using (var session = await database.CreateSessionAsync(guard.Token))
        {
            await database.PutAsync(session, new byte[] { 1 }, new byte[] { 7 }, cancellationToken: guard.Token);
        }
        var registration = database.Catalog.GetIndexRegistrations().ShouldHaveSingleItem();
        CachedRegistrations(database.Catalog) = [];
        var storage = database.DataStorage;
        storage.OnCheckpointNeeded = null;
        var gate = TransactionCheckpointInterlock.ForStorage(storage);
        gate.JournalSizeLimit = 2;
        gate.ObserveAdmissionPause().ShouldBeTrue();
        strategy.CopyDatabase("source", "before");
        long before = strategy.Capture("source").Journal.LongLength;

        // Act: cut after the registration commit drain and before its flush returns.
        Exception? failure;
        int cuts = 0;
        FaultInjectingJournalStorageStrategy.BeforeCommitFlush = () =>
        {
            if (++cuts == 1) { strategy.CopyDatabase("source", "during"); }
        };
        try
        {
            using var fault = FaultInjectingJournalStorageStrategy.FailJournalFlushes(failFlush ? 1 : 0);
            failure = await Record.ExceptionAsync(async () =>
            {
                if (asynchronous) { await database.DisposeAsync(); }
                else { database.Dispose(); }
            });
            fault.Remaining.ShouldBe(0);
        }
        finally
        {
            FaultInjectingJournalStorageStrategy.BeforeCommitFlush = null;
        }

        // Assert
        gate.IsAdmissionPaused.ShouldBeFalse();
        cuts.ShouldBeGreaterThan(0);
        strategy.Capture("during").Journal.LongLength.ShouldBeGreaterThan(before);
        if (failFlush)
        {
            failure.ShouldBeOfType<DatabaseTransactionCommitUnconfirmedException>()
                .Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CV06102");
            database.Catalog.GetIndexRegistrations().ShouldBeEmpty();
            strategy.Capture("source").Journal.ShouldBe(strategy.Capture("during").Journal);
        }
        else
        {
            failure.ShouldBeNull();
            database.Catalog.GetIndexRegistrations().ShouldHaveSingleItem().ShouldBe(registration);
        }

        foreach (var image in new[] { "before", "during", "source" })
        {
            await using var reopened = await engine.OpenDatabaseAsync(image, guard.Token);
            reopened.Catalog.GetIndexRegistrations().ShouldHaveSingleItem().ShouldBe(registration);
            reopened.IndexManager.ExportRegistrations().ShouldHaveSingleItem().ShouldBe(registration);
            await using var session = await reopened.CreateSessionAsync(guard.Token);
            var result = await reopened.GetAsync(session, new byte[] { 1 }, guard.Token);
            result.ShouldNotBeNull();
            result!.Value.Value.ToArray().ShouldBe(new byte[] { 7 });
        }
    }

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_registrations")]
    private static extern ref IReadOnlyList<BTreeIndexRegistration> CachedRegistrations(KeyValueCatalog catalog);
}
