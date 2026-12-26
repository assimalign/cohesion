using System;
using System.Buffers.Binary;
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
    [Theory(DisplayName = "Cohesion Test [Database.KeyValuePair] - Close: ends a pause of the admission and saves no registration (#2277)")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Dispose_ChangedRegistrationDuringPause_ShouldSaveNoneAsync(bool asynchronous)
    {
        // Arrange: the loaded registrations differ from those of the index, which nothing but this test can do.
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var strategy = new FaultInjectingJournalStorageStrategy(durable: true);
        await using var engine = CreateEngine(strategy);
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

        // Act
        if (asynchronous) { await database.DisposeAsync(); }
        else { database.Dispose(); }

        // Assert
        gate.IsAdmissionPaused.ShouldBeFalse();
        database.Catalog.GetIndexRegistrations().ShouldBeEmpty();
        await using var reopened = await engine.OpenDatabaseAsync("source", guard.Token);
        reopened.Catalog.GetIndexRegistrations().ShouldHaveSingleItem().ShouldBe(registration);
        reopened.IndexManager.ExportRegistrations().ShouldHaveSingleItem().ShouldBe(registration);
        await using var reader = await reopened.CreateSessionAsync(guard.Token);
        var result = await reopened.GetAsync(reader, new byte[] { 1 }, guard.Token);
        result.ShouldNotBeNull();
        result!.Value.Value.ToArray().ShouldBe(new byte[] { 7 });
    }

    [Fact(DisplayName = "Cohesion Test [Database.KeyValuePair] - Close: the registration of the creation stays right while the primary index grows and shrinks (#2277)")]
    public async Task Dispose_GrownIndex_ShouldNeedNoOtherRegistrationAsync()
    {
        // Arrange
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var strategy = new FaultInjectingJournalStorageStrategy(durable: true);
        await using var engine = CreateEngine(strategy);
        var database = await engine.CreateDatabaseAsync("source", guard.Token);
        var registration = database.Catalog.GetIndexRegistrations().ShouldHaveSingleItem();
        long pages = database.DataStorage.PageManager.PageCount;
        await using (var session = await database.CreateSessionAsync(guard.Token))
        {
            for (int key = 0; key < 1500; key++)
            {
                await database.PutAsync(session, Key(key), new byte[] { 7 }, cancellationToken: guard.Token);
            }
            for (int key = 0; key < 1400; key++) { await database.TryDeleteAsync(session, Key(key), cancellationToken: guard.Token); }
        }

        // Act
        var grown = database.IndexManager.ExportRegistrations().ShouldHaveSingleItem();
        await database.DisposeAsync();
        await using var reopened = await engine.OpenDatabaseAsync("source", guard.Token);

        // Assert
        reopened.DataStorage.PageManager.PageCount.ShouldBeGreaterThan(pages + 20);
        grown.ShouldBe(registration);
        reopened.IndexManager.ExportRegistrations().ShouldHaveSingleItem().ShouldBe(registration);
        await using var reader = await reopened.CreateSessionAsync(guard.Token);
        (await reopened.GetAsync(reader, Key(1450), guard.Token)).ShouldNotBeNull();
        (await reopened.GetAsync(reader, Key(10), guard.Token)).ShouldBeNull();

        static byte[] Key(int number)
        {
            var key = new byte[200];
            BinaryPrimitives.WriteInt32BigEndian(key, number);
            return key;
        }
    }

    private static KeyValueDatabaseEngine CreateEngine(FaultInjectingJournalStorageStrategy strategy) => KeyValueDatabaseEngine.Create("close", new()
    {
        StorageStrategy = strategy,
        Durability = StorageCommitDurability.Synchronous,
        CheckpointJournalSize = 0,
        CheckpointInterval = TimeSpan.FromHours(1),
        PageWriteBackInterval = TimeSpan.FromHours(1),
        MaintenanceInterval = TimeSpan.FromHours(1),
    });

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_registrations")]
    private static extern ref IReadOnlyList<BTreeIndexRegistration> CachedRegistrations(KeyValueCatalog catalog);
}
