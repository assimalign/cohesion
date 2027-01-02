using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.KeyValuePair.Internal;
using Assimalign.Cohesion.Database.KeyValuePair.Tests.TestObjects;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Storage.Internal;
using Assimalign.Cohesion.Database.Storage.Tests.TestObjects;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.KeyValuePair.Tests;

/// <summary>
/// Exercises each surviving prefix of the first primary build through the coordinated checkpoint.
/// </summary>
public sealed class KeyValueBootstrapPrefixTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "cohesion-bootstrap", Guid.NewGuid().ToString("N"));

    /// <inheritdoc />
    public void Dispose()
    {
        if (Directory.Exists(_root)) { Directory.Delete(_root, recursive: true); }
    }

    /// <summary>
    /// Only a verified completion slot lets the creation check disregard a read failure.
    /// </summary>
    /// <param name="drains">Capture the marker, registration or checkpoint drain.</param>
    /// <param name="block">The half of page zero that cannot be read.</param>
    /// <returns>The asynchronous test.</returns>
    [Theory(DisplayName = "Cohesion Test [Database.KeyValuePair] - Creation: a failed read requires independent proof of completion")]
    [InlineData(3, 0)]
    [InlineData(3, 1)]
    [InlineData(4, 0)]
    [InlineData(4, 1)]
    [InlineData(5, 0)]
    [InlineData(5, 1)]
    public async Task CheckState_UnreadableSlot_ShouldRequireProofFromOtherSlotAsync(int drains, int block)
    {
        // Arrange
        var strategy = new FaultInjectingJournalStorageStrategy(durable: true);
        await using var engine = KeyValueDatabaseEngine.Create("bootstrap", new() { StorageStrategy = strategy });
        int count = 0;
        strategy.JournalWritten = frames =>
        {
            if (frames && ++count == drains) { strategy.CopyDatabase("source", "cut"); }
        };
        try { await engine.CreateDatabaseAsync("source", TestTimeout.Token()); }
        finally { strategy.JournalWritten = null; }
        // The fifth drain writes BEGIN. The completed storage has also published slot one.
        var image = strategy.Capture(drains == 5 ? "source" : "cut");
        using var view = OpenImage(image);
        var catalog = KeyValueCatalog.Open(view);
        var faults = new DeviceFaults { UnreadableHeaderBlock = block };
        using var primary = new StorageStream(faults.WrapData(new StorageStream(new MemoryStream(image.Data, writable: false))));

        // Act / Assert. A declaration can resume after registration. Only the
        // checkpoint puts generation 2 in slot one.
        void Check() => KeyValueCreation.CheckState("source", view, primary, catalog, resume: drains == 4);
        if (drains == 5 && block == 0)
        {
            DatabaseCreation.IsComplete(primary).ShouldBeTrue();
            Check();
        }
        else
        {
            Should.Throw<IOException>(() => DatabaseCreation.IsComplete(primary));
            Should.Throw<IOException>(Check);
        }
        faults.HeaderReadFailures.ShouldBe(2);
    }

    /// <summary>
    /// Replays a cut taken during create and verifies primary ownership across a first write and restart.
    /// </summary>
    /// <param name="cut">The last step whose bytes survive the crash.</param>
    /// <param name="flushes">The number of bootstrap journal drains retained.</param>
    /// <param name="durability">The policy for the initial writes and recovery.</param>
    /// <returns>The asynchronous test.</returns>
    [Theory(DisplayName = "Cohesion Test [Database.KeyValuePair] - Creation resumes unfinished prefixes only by declaration and preserves one primary")]
    [InlineData("empty", 0, StorageCommitDurability.Synchronous)]
    [InlineData("root", 1, StorageCommitDurability.Synchronous)]
    [InlineData("committed", 2, StorageCommitDurability.Synchronous)]
    [InlineData("marker", 3, StorageCommitDurability.Synchronous)]
    [InlineData("registered", 4, StorageCommitDurability.Synchronous)]
    [InlineData("torn", 5, StorageCommitDurability.Synchronous)]
    [InlineData("begin", 5, StorageCommitDurability.Synchronous)]
    [InlineData("checkpoint", 5, StorageCommitDurability.Synchronous)]
    [InlineData("empty", 0, StorageCommitDurability.Grouped)]
    [InlineData("root", 1, StorageCommitDurability.Grouped)]
    [InlineData("committed", 2, StorageCommitDurability.Grouped)]
    [InlineData("marker", 3, StorageCommitDurability.Grouped)]
    [InlineData("registered", 4, StorageCommitDurability.Grouped)]
    [InlineData("torn", 5, StorageCommitDurability.Grouped)]
    [InlineData("begin", 5, StorageCommitDurability.Grouped)]
    [InlineData("checkpoint", 5, StorageCommitDurability.Grouped)]
    [InlineData("empty", 0, StorageCommitDurability.None)]
    [InlineData("root", 1, StorageCommitDurability.None)]
    [InlineData("committed", 2, StorageCommitDurability.None)]
    [InlineData("marker", 3, StorageCommitDurability.None)]
    [InlineData("registered", 4, StorageCommitDurability.None)]
    [InlineData("torn", 5, StorageCommitDurability.None)]
    [InlineData("begin", 5, StorageCommitDurability.None)]
    [InlineData("checkpoint", 5, StorageCommitDurability.None)]
    public async Task OpenDatabaseAsync_FirstPrimaryBootstrapPrefix_ShouldRecoverOneUsablePrimaryAsync(string cut, int flushes, StorageCommitDurability durability)
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = timeout.Token;
        var strategy = new FaultInjectingJournalStorageStrategy(durable: durability != StorageCommitDurability.None);
        await using var engine = KeyValueDatabaseEngine.Create("bootstrap", new()
        {
            StorageStrategy = strategy,
            Durability = durability,
            CheckpointInterval = TimeSpan.FromHours(1),
            MaintenanceInterval = TimeSpan.FromHours(1),
            PageWriteBackInterval = TimeSpan.FromHours(1),
        });

        // Capture the actual drain, including worker-thread and non-durable writes.
        // These bytes survive this cut even if the policy requires no fsync.
        int drains = 0;
        int allocationWrites = 0;
        strategy.StorageCreated = () =>
        {
            if (flushes == 0) { strategy.CopyDatabase("source", cut); }
        };
        strategy.JournalWritten = frames =>
        {
            if (!frames) { allocationWrites++; return; }
            if (++drains == flushes) { strategy.CopyDatabase("source", cut); }
        };
        KeyValueDatabase source;
        try { source = await engine.CreateDatabaseAsync("source", token); }
        finally
        {
            strategy.JournalWritten = null;
            strategy.StorageCreated = null;
        }
        drains.ShouldBe(5);
        // One piece header and, in durable modes, its zero fill.
        allocationWrites.ShouldBe(durability == StorageCommitDurability.None ? 1 : 2);
        var original = source.Catalog.GetIndexRegistrations().ShouldHaveSingleItem();

        // Check the input before recovery can reclaim or rebuild the tree. The first
        // data commit persists the root while the logical writer is still unproven.
        // Keep the fifth drain alone for BEGIN. Pair it with a whole or torn
        // published slot to cover the other two cuts.
        var image = strategy.Capture(cut);
        if (cut is "checkpoint" or "torn")
        {
            image.Data = strategy.Capture("source").Data;
            if (cut == "torn")
            {
                image.Data.AsSpan(StorageHeaderSlotFormat.Slot1Offset, StorageHeaderSlotFormat.SlotSize)
                    [StorageHeaderSlotFormat.LsnFloorOffset..].Clear();
            }
        }
        using (var data = OpenImage(image))
        {
            var plan = TransactionRecovery.Analyze(data.WriteAheadJournal, token);
            plan.Aborted.Count.ShouldBe(cut == "root" ? 1 : 0);
            plan.Committed.Count.ShouldBe(cut == "checkpoint" ? 0 : Math.Min(flushes, 4));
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

            var catalog = KeyValueCatalog.Open(data);
            catalog.HasFormatMarker.ShouldBe(flushes >= 3);
            if (catalog.HasFormatMarker) { catalog.EntrySpaceFormatVersion.ShouldBe(KeyValueRecordCodec.EntrySpaceFormatVersion); }
            if (flushes >= 4) { catalog.GetIndexRegistrations().ShouldHaveSingleItem().ShouldBe(original); }
            else { catalog.GetIndexRegistrations().ShouldBeEmpty(); }
        }

        bool published = cut == "checkpoint";
        using (var data = new StorageStream(new MemoryStream(image.Data, writable: false)))
        {
            DatabaseCreation.IsComplete(data).ShouldBe(published);
        }
        string folder = Directory.CreateDirectory(Path.Combine(_root, "source")).FullName;
        File.WriteAllBytes(Path.Combine(folder, "keyvalue.dat"), image.Data);
        File.WriteAllBytes(Path.Combine(folder, "keyvalue.log"), image.Journal);
        File.WriteAllBytes(Path.Combine(folder, "keyvalue.bak"), image.Backup);
        var before = FormatProbeCrash.Snapshot(_root);

        // Act
        await using (var ordinary = KeyValueDatabaseEngine.Create("ordinary", new() { RootPath = _root, Durability = durability }))
        {
            if (published)
            {
                var complete = await ordinary.OpenDatabaseAsync("source", token);
                complete.Catalog.GetIndexRegistrations().ShouldHaveSingleItem().ShouldBe(original);
                (await ordinary.OpenDatabaseAsync("source", token)).ShouldBeSameAs(complete);
            }
            else
            {
                var failure = await Should.ThrowAsync<DatabaseException>(async () => await ordinary.OpenDatabaseAsync("source", token));
                failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CV06106");
                failure.Message.ShouldBe("Creation of database 'source' did not finish. Declare it on the engine builder with AddDatabase " +
                    "so the engine finishes creation at startup, or call DropDatabaseAsync and then CreateDatabaseAsync to start again.");
                ordinary.TryGetDatabase("source", out _).ShouldBeFalse();
            }
        }
        if (!published) { FormatProbeCrash.AssertUnchanged(_root, before); }
        var builder = KeyValueDatabaseEngine.CreateBuilder("declared");
        builder.Options.RootPath = _root;
        builder.Options.Durability = durability;
        builder.AddDatabase("source");
        await using var declared = await builder.BuildAsync(token);
        var recovered = await declared.OpenDatabaseAsync("source", token);

        // Assert
        var primary = recovered.Catalog.GetIndexRegistrations().ShouldHaveSingleItem();
        recovered.Catalog.EntrySpaceFormatVersion.ShouldBe(KeyValueRecordCodec.EntrySpaceFormatVersion);
        recovered.DataStorage.GetIndexOwners(0).ShouldHaveSingleItem().OwnerId.ShouldBe(primary.ObjectId);
        KeyValueStatisticsRecord.Read(recovered.DataStorage).ShouldBe((0L, 0L));
        if (flushes >= 4) { primary.ShouldBe(original); }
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
        var reopened = await declared.OpenDatabaseAsync("source", token);
        reopened.Catalog.GetIndexRegistrations().ShouldHaveSingleItem().ShouldBe(primary);
        reopened.DataStorage.GetIndexOwners(0).ShouldHaveSingleItem().OwnerId.ShouldBe(primary.ObjectId);
        await using var reader = await reopened.CreateSessionAsync(token);
        (await reopened.GetAsync(reader, key, token))!.Value.Value.ToArray().ShouldBe(value);
        (await KeyValueStatisticsTests.ReadAsync(reader, token)).ShouldBe((1L, 3L));
    }

    [Fact(DisplayName = "Cohesion Test [Database.KeyValuePair] - A resume cancelled at registration leaves one usable primary for the next declaration")]
    public async Task BuildAsync_ResumeCancelledAtRegistration_ShouldCompleteOnNextDeclarationAsync()
    {
        // Arrange. Stop the first create after the format marker has drained.
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = timeout.Token;
        var strategy = new FaultInjectingJournalStorageStrategy(durable: true);
        int drains = 0;
        strategy.JournalWritten = frames =>
        {
            if (frames && ++drains == 3) { strategy.CopyDatabase("source", "resume"); }
        };
        await using (var engine = KeyValueDatabaseEngine.Create("create", new() { StorageStrategy = strategy }))
        {
            await engine.CreateDatabaseAsync("source", token);
        }
        strategy.JournalWritten = null;
        ulong unregistered;
        using (var marker = OpenImage(strategy.Capture("resume")))
        {
            var catalog = KeyValueCatalog.Open(marker);
            catalog.HasFormatMarker.ShouldBeTrue();
            catalog.GetIndexRegistrations().ShouldBeEmpty();
            unregistered = marker.GetIndexOwners(0).ShouldHaveSingleItem().OwnerId;
        }

        // Act. At each synchronous flush inspect only a copy of the bytes already drained.
        // Cancel as soon as the rebuilt root is registered, before the completion checkpoint.
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
        var first = CreateBuilder();
        byte[]? registrationJournal = null;
        FaultInjectingJournalStorageStrategy.BeforeCommitFlush = () =>
        {
            var image = strategy.Capture("resume");
            using var pending = OpenImage(image);
            if (KeyValueCatalog.Open(pending).HasRegistrationRecord)
            {
                registrationJournal = image.Journal;
                cancellation.Cancel();
            }
        };
        try
        {
            var failure = await Should.ThrowAsync<OperationCanceledException>(async () =>
            {
                await using var unexpected = await first.BuildAsync(cancellation.Token);
            });
            failure.CancellationToken.ShouldBe(cancellation.Token);
        }
        finally { FaultInjectingJournalStorageStrategy.BeforeCommitFlush = null; }

        // Assert. Disposal retained the second prefix. Recovery must reuse this exact registration.
        var error = strategy.ResumedStorage.ShouldNotBeNull().OfflineError.ShouldNotBeNull();
        error.Cause.ShouldBe(StorageOfflineCause.RecoveryInterrupted);
        error.Message.ShouldContain("Creation of database 'resume' did not finish. If the next open fails, follow the instructions in its error message.", Case.Sensitive);
        var interrupted = strategy.Capture("resume");
        interrupted.Journal.ShouldBe(registrationJournal.ShouldNotBeNull());
        using var view = OpenImage(interrupted);
        DatabaseCreation.IsComplete(view.Data).ShouldBeFalse();
        var registration = KeyValueCatalog.Open(view).GetIndexRegistrations().ShouldHaveSingleItem();
        registration.ObjectId.ShouldBeGreaterThan(unregistered);
        view.GetIndexOwners(0).ShouldHaveSingleItem().OwnerId.ShouldBe(registration.ObjectId);
        await using var declared = await CreateBuilder().BuildAsync(token);
        var recovered = await declared.OpenDatabaseAsync("resume", token);
        recovered.Catalog.GetIndexRegistrations().ShouldHaveSingleItem().ShouldBe(registration);
        recovered.DataStorage.GetIndexOwners(0).ShouldHaveSingleItem().OwnerId.ShouldBe(registration.ObjectId);
        await using var session = await recovered.CreateSessionAsync(token);
        byte[] key = [1];
        byte[] value = [2];
        await recovered.PutAsync(session, key, value, cancellationToken: token);
        (await recovered.GetAsync(session, key, token))!.Value.Value.ToArray().ShouldBe(value);

        KeyValueDatabaseEngineBuilder CreateBuilder()
        {
            var builder = KeyValueDatabaseEngine.CreateBuilder("declared");
            builder.Options.StorageStrategy = strategy;
            builder.Options.Durability = StorageCommitDurability.Synchronous;
            builder.AddDatabase("resume");
            return builder;
        }
    }

    private static KeyValueStorage OpenImage((byte[] Data, byte[] Journal, byte[] Backup) image)
        => KeyValueStorage.Open(new MemoryStream(image.Data, writable: false), new MemoryStream(image.Journal, writable: false),
            new MemoryStream(image.Backup, writable: false), checkpointOnOpen: false);

    [Fact(DisplayName = "Cohesion Test [Database.KeyValuePair] - Open: dirty recovery uses one storage open and a cached request uses none")]
    public async Task OpenDatabaseAsync_DirtyThenCached_ShouldOpenOnceAsync()
    {
        // Arrange
        var token = TestTimeout.Token();
        var strategy = new FaultInjectingJournalStorageStrategy(durable: true);
        await using var engine = KeyValueDatabaseEngine.Create("cache", new()
        {
            StorageStrategy = strategy,
            Durability = StorageCommitDurability.Synchronous,
            CheckpointInterval = TimeSpan.FromHours(1),
        });
        var source = await engine.CreateDatabaseAsync("source", token);
        await using (var session = await source.CreateSessionAsync(token))
        {
            await source.PutAsync(session, new byte[] { 1 }, new byte[] { 2 }, cancellationToken: token);
        }
        strategy.CopyDatabase("source", "dirty");
        int opens = 0;
        strategy.OpenFailure = () => { ++opens; return null; };

        // Act
        var cold = await engine.OpenDatabaseAsync("dirty", token);
        var cached = await engine.OpenDatabaseAsync("DIRTY", token);

        // Assert
        cached.ShouldBeSameAs(cold);
        opens.ShouldBe(1);
        await using var reader = await cached.CreateSessionAsync(token);
        (await cached.GetAsync(reader, new byte[] { 1 }, token))!.Value.Value.ToArray().ShouldBe(new byte[] { 2 });
    }
}
