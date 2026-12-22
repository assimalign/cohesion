using System;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.KeyValuePair.Catalog;
using Assimalign.Cohesion.Database.KeyValuePair.Internal;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.KeyValuePair.Tests;

/// <summary>
/// Exercises each surviving prefix of the first primary build across the two journals.
/// </summary>
public sealed class KeyValueBootstrapPrefixTests
{
    /// <summary>
    /// Replays a cut taken during create and verifies primary ownership across a first write and restart.
    /// </summary>
    /// <param name="cut">The last step whose bytes survive the crash.</param>
    /// <param name="flushes">The number of bootstrap journal drains retained.</param>
    /// <returns>The asynchronous test.</returns>
    [Theory(DisplayName = "Cohesion Test [Database.KeyValuePair] - Open reclaims unregistered roots and keeps the registered primary")]
    [InlineData("empty", 0)]
    [InlineData("root", 1)]
    [InlineData("committed", 2)]
    [InlineData("marker", 3)]
    [InlineData("registered", 4)]
    public async Task OpenDatabaseAsync_FirstPrimaryBootstrapPrefix_ShouldRecoverOneUsablePrimaryAsync(string cut, int flushes)
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = timeout.Token;
        var strategy = new FaultInjectingJournalStorageStrategy(durable: true);
        await using var engine = KeyValueDatabaseEngine.Create("bootstrap", new()
        {
            StorageStrategy = strategy,
            Durability = StorageCommitDurability.Synchronous,
            CheckpointInterval = TimeSpan.FromHours(1),
            MaintenanceInterval = TimeSpan.FromHours(1),
            PageWriteBackInterval = TimeSpan.FromHours(1),
        });

        // BeforeCommitFlush runs after the drain. Model a stop where all bytes up to
        // and including that drain survived, before any later bracket could start.
        int drains = 0;
        strategy.StorageCreated = catalog =>
        {
            if (catalog && flushes == 0) { strategy.CopyDatabase("source", cut); }
        };
        FaultInjectingJournalStorageStrategy.BeforeCommitFlush = () =>
        {
            if (++drains == flushes) { strategy.CopyDatabase("source", cut); }
        };
        KeyValueDatabase source;
        try { source = await engine.CreateDatabaseAsync("source", token); }
        finally
        {
            FaultInjectingJournalStorageStrategy.BeforeCommitFlush = null;
            strategy.StorageCreated = null;
        }
        drains.ShouldBe(4);
        var original = source.Catalog.GetIndexRegistrations().ShouldHaveSingleItem();

        // Check the input before recovery can reclaim or rebuild the tree. The first
        // data commit persists the root while the logical writer is still unproven.
        using (var data = strategy.OpenStorage(cut, catalog: false, readOnly: true))
        using (var metadata = strategy.OpenStorage(cut, catalog: true, readOnly: true))
        {
            var plan = TransactionRecovery.Analyze(data.WriteAheadJournal, token);
            plan.Aborted.Count.ShouldBe(cut == "root" ? 1 : 0);
            plan.Committed.Count.ShouldBe(cut switch { "empty" => 0, "root" => 1, _ => 2 });
            if (cut == "empty")
            {
                data.GetIndexOwners(0).ShouldBeEmpty();
                data.TryReadRecord((PageId)1L, 0, 0, out _).ShouldBeFalse();
            }
            else
            {
                data.GetIndexOwners(0).ShouldHaveSingleItem().OwnerId.ShouldBe(original.ObjectId);
                KeyValueStatisticsRecord.Read(data).ShouldBe((0L, 0L));
            }

            var catalog = KeyValueCatalog.Open(metadata);
            catalog.HasFormatMarker.ShouldBe(cut is "marker" or "registered");
            if (catalog.HasFormatMarker) { catalog.EntrySpaceFormatVersion.ShouldBe(KeyValueRecordCodec.EntrySpaceFormatVersion); }
            if (cut == "registered") { catalog.GetIndexRegistrations().ShouldHaveSingleItem().ShouldBe(original); }
            else { catalog.GetIndexRegistrations().ShouldBeEmpty(); }
        }

        // Act
        var recovered = await engine.OpenDatabaseAsync(cut, token);

        // Assert
        var primary = recovered.Catalog.GetIndexRegistrations().ShouldHaveSingleItem();
        recovered.Catalog.EntrySpaceFormatVersion.ShouldBe(KeyValueRecordCodec.EntrySpaceFormatVersion);
        recovered.DataStorage.GetIndexOwners(0).ShouldHaveSingleItem().OwnerId.ShouldBe(primary.ObjectId);
        KeyValueStatisticsRecord.Read(recovered.DataStorage).ShouldBe((0L, 0L));
        if (cut == "registered") { primary.ShouldBe(original); }
        else if (cut != "empty")
        {
            recovered.DataStorage.GetOwnerIndexPageCount(original.ObjectId).ShouldBe(0);
            primary.ObjectId.ShouldBeGreaterThan(original.ObjectId);
        }

        byte[] key = [1];
        byte[] value = [2, 3];
        await using (var writer = await recovered.CreateSessionAsync(token))
        {
            await recovered.PutAsync(writer, key, value, cancellationToken: token);
        }
        await recovered.DisposeAsync();
        var reopened = await engine.OpenDatabaseAsync(cut, token);
        reopened.Catalog.GetIndexRegistrations().ShouldHaveSingleItem().ShouldBe(primary);
        reopened.DataStorage.GetIndexOwners(0).ShouldHaveSingleItem().OwnerId.ShouldBe(primary.ObjectId);
        await using var reader = await reopened.CreateSessionAsync(token);
        (await reopened.GetAsync(reader, key, token))!.Value.Value.ToArray().ShouldBe(value);
        (await KeyValueStatisticsTests.ReadAsync(reader, token)).ShouldBe((1L, 3L));
    }
}
