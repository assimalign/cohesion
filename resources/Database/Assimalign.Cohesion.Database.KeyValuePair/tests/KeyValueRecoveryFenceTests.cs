using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.KeyValuePair.Internal;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Storage.Tests.TestObjects;
using Assimalign.Cohesion.Database.Tests;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.KeyValuePair.Tests;

/// <summary>
/// Recovery must retain the evidence for every unfinished writer until both purges finish.
/// </summary>
public sealed class KeyValueRecoveryFenceTests
{
    /// <summary>
    /// Interrupt the real primary purge after record scrub and recover the same files again.
    /// </summary>
    /// <param name="failFirstFence">Also fail the first attempt to construct the offline error.</param>
    /// <returns>The asynchronous test.</returns>
    [Theory(DisplayName = "Cohesion Test [Database.KeyValuePair] - Open: Failed primary purge preserves the journal for retry")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OpenDatabaseAsync_InterruptedPrimaryPurge_ShouldRetainWriterEvidenceForRetryAsync(bool failFirstFence)
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = timeout.Token;
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var (writer, leaf, records) = await CaptureCrashAsync(root.FullName, token);
            string journal = Path.Combine(root.FullName, "kv", "keyvalue.log");
            // Recovery may reuse all bytes after the last verified frame.
            byte[] image = File.ReadAllBytes(journal);
            byte[] evidence = image[..checked((int)JournalFrames.UsedLength(image))];
            evidence.ShouldNotBeEmpty();
            var secondFault = new InvalidOperationException();
            var files = new FailingIndexPurgeStorageStrategy(root.FullName, leaf)
            {
                Failure = failFirstFence ? new UnreadablePurgeException(secondFault) : new InvalidOperationException(),
            };
            await using var engine = KeyValueDatabaseEngine.Create("recovery", new()
            {
                StorageStrategy = files,
                Durability = StorageCommitDurability.Synchronous,
            });

            // Act
            var failure = await Should.ThrowAsync<InvalidOperationException>(async () =>
                await engine.OpenDatabaseAsync("kv", token));

            // Assert
            failure.ShouldBeSameAs(failFirstFence ? secondFault : files.Failure);
            engine.TryGetDatabase("kv", out _).ShouldBeFalse();
            // The row scrub committed before the leaf write failed. Its commit must
            // follow the original lifecycle records, which the next open still needs.
            var retained = File.ReadAllBytes(journal);
            retained.Length.ShouldBeGreaterThanOrEqualTo(evidence.Length);
            retained.AsSpan().StartsWith(evidence).ShouldBeTrue();
            JournalFrames.Carries(retained.AsSpan(evidence.Length), JournalRecordType.CommitTransaction).ShouldBeTrue();
            var offline = files.Data!.OfflineError.ShouldNotBeNull();
            offline.Cause.ShouldBe(StorageOfflineCause.RecoveryInterrupted);
            offline.InnerException.ShouldBeSameAs(failure);
            offline.Message.ShouldContain("Database 'kv' could not finish opening during recovery or the checks that follow it.", Case.Sensitive);
            await AssertCoordinatorReleasedAsync(files.Data);

            await AssertRecoveredAsync(engine, writer, leaf, records, token);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    /// <summary>
    /// Neither attempt to fence the failed purge can construct its offline error.
    /// The engine must leave the storage open so shutdown cannot checkpoint the partial recovery.
    /// </summary>
    /// <returns>The asynchronous test.</returns>
    [Fact(DisplayName = "Cohesion Test [Database.KeyValuePair] - Open: Two failed recovery fences leave the journal and handles intact")]
    public async Task OpenDatabaseAsync_BothRecoveryFencesFail_ShouldLeaveStorageOpenForSafeCleanupAsync()
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = timeout.Token;
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var (writer, leaf, records) = await CaptureCrashAsync(root.FullName, token);
            string journal = Path.Combine(root.FullName, "kv", "keyvalue.log");
            // Recovery may reuse all bytes after the last verified frame.
            byte[] image = File.ReadAllBytes(journal);
            byte[] evidence = image[..checked((int)JournalFrames.UsedLength(image))];
            evidence.ShouldNotBeEmpty();
            var lastFault = new InvalidOperationException();
            var files = new FailingIndexPurgeStorageStrategy(root.FullName, leaf)
            {
                Failure = new UnreadablePurgeException(new UnreadablePurgeException(lastFault)),
            };
            await using var engine = KeyValueDatabaseEngine.Create("recovery", new()
            {
                StorageStrategy = files,
                Durability = StorageCommitDurability.Synchronous,
            });

            try
            {
                // Act
                var failure = await Should.ThrowAsync<InvalidOperationException>(async () =>
                    await engine.OpenDatabaseAsync("kv", token));

                // Assert
                failure.ShouldBeSameAs(lastFault);
                engine.TryGetDatabase("kv", out _).ShouldBeFalse();
                engine.GetInstanceSnapshot().ShouldBeEmpty();
                engine.GetStorageSnapshot().ShouldBeEmpty();
                var storage = files.Data.ShouldNotBeNull();
                storage.IsOffline.ShouldBeFalse();
                storage.OfflineError.ShouldBeNull();
                storage.Data.CanRead.ShouldBeTrue();
                storage.Journal.CanRead.ShouldBeTrue();
                storage.Backup.CanRead.ShouldBeTrue();

                // The engine still holds the file for writing.
                using var input = HeldFile.Open(journal);
                var retained = new byte[checked((int)input.Length)];
                await input.ReadExactlyAsync(retained, token);
                retained.AsSpan().StartsWith(evidence).ShouldBeTrue();
                JournalFrames.Carries(retained.AsSpan(evidence.Length), JournalRecordType.CommitTransaction).ShouldBeTrue();
                JournalFrames.Carries(retained.AsSpan(evidence.Length), JournalRecordType.Checkpoint).ShouldBeFalse();
            }
            finally
            {
                if (files.Data is { } storage)
                {
                    storage.TakeOffline(StorageOfflineCause.RecoveryInterrupted, "Primary index recovery failed.", lastFault);
                    storage.Dispose();
                }
            }

            await AssertRecoveredAsync(engine, writer, leaf, records, token);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    /// <summary>
    /// Fail coordinator configuration after it binds the checkpoint interlock, before recovery can write.
    /// </summary>
    /// <param name="openExisting">Open a completed database or create one.</param>
    /// <returns>The asynchronous test.</returns>
    [Theory(DisplayName = "Cohesion Test [Database.KeyValuePair] - Coordinator setup failure releases the binding and fences only a create")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PublishDatabase_FailedCoordinatorSetup_ShouldReleaseBindingBeforeRecoveryAsync(bool openExisting)
    {
        // Arrange
        var token = TestTimeout.Token();
        var files = new FaultInjectingJournalStorageStrategy();
        await using var engine = KeyValueDatabaseEngine.Create("setup", new() { StorageStrategy = files });
        if (openExisting) { await (await engine.CreateDatabaseAsync("kv", token)).DisposeAsync(); }
        var before = openExisting ? files.Capture("kv") : default;
        engine.EngineOptions.DeferredUndoRetryDelay = TimeSpan.Zero;

        // Act
        await Should.ThrowAsync<ArgumentOutOfRangeException>(async () =>
        {
            if (openExisting) { await engine.OpenDatabaseAsync("kv", token); }
            else { await engine.CreateDatabaseAsync("kv", token); }
        });

        // Assert
        var storage = files.LastStorage.ShouldNotBeNull();
        engine.TryGetDatabase("kv", out _).ShouldBeFalse();
        engine.GetStorageSnapshot().ShouldBeEmpty();
        storage.Data.CanRead.ShouldBeFalse();
        await AssertCoordinatorReleasedAsync(storage);
        if (openExisting)
        {
            storage.OfflineError.ShouldBeNull();
            var after = files.Capture("kv");
            after.Data.ShouldBe(before.Data);
            after.Journal.ShouldBe(before.Journal);
            after.Backup.ShouldBe(before.Backup);
        }
        else
        {
            var offline = storage.OfflineError.ShouldNotBeNull();
            offline.Cause.ShouldBe(StorageOfflineCause.RecoveryInterrupted);
            offline.Message.ShouldContain("Creation of database 'kv' did not finish.", Case.Sensitive);
        }
    }

    /// <summary>
    /// Reject checkpoint wiring after a successful bootstrap, before the database is published.
    /// </summary>
    /// <returns>The asynchronous test.</returns>
    [Fact(DisplayName = "Cohesion Test [Database.KeyValuePair] - Wiring failure closes a completed database without taking it offline")]
    public async Task PublishDatabase_FailedCheckpointWiring_ShouldReleaseCompletedDatabaseAsync()
    {
        // Arrange
        var token = TestTimeout.Token();
        var files = new FaultInjectingJournalStorageStrategy();
        await using var engine = KeyValueDatabaseEngine.Create("wiring", new() { StorageStrategy = files });
        var active = await engine.CreateDatabaseAsync("active", token);
        long threshold = engine.EngineOptions.CheckpointJournalSize;
        engine.EngineOptions.CheckpointJournalSize = -1;

        // Act
        await Should.ThrowAsync<ArgumentOutOfRangeException>(async () => await engine.CreateDatabaseAsync("kv", token));

        // Assert
        var storage = files.LastStorage.ShouldNotBeNull();
        storage.OfflineError.ShouldBeNull();
        storage.Data.CanRead.ShouldBeFalse();
        storage.Journal.CanRead.ShouldBeFalse();
        storage.Backup.CanRead.ShouldBeFalse();
        engine.TryGetDatabase("kv", out _).ShouldBeFalse();
        engine.GetStorageSnapshot().ShouldHaveSingleItem().ShouldBeSameAs(active.DataStorage);
        engine.GetInstanceSnapshot().ShouldHaveSingleItem().ShouldBeSameAs(active);
        await AssertCoordinatorReleasedAsync(storage);
        engine.EngineOptions.CheckpointJournalSize = threshold;
        var reopened = await engine.OpenDatabaseAsync("kv", token);
        reopened.Catalog.GetIndexRegistrations().ShouldHaveSingleItem();
    }

    private static async Task AssertRecoveredAsync(KeyValueDatabaseEngine engine, TransactionSequence writer,
        long leaf, IReadOnlyList<byte[]> records, CancellationToken token)
    {
        var recovered = await engine.OpenDatabaseAsync("kv", token);
        recovered.Catalog.EntrySpaceFormatVersion.ShouldBe(5);
        recovered.Catalog.GetIndexRegistrations().ShouldHaveSingleItem().RootPageId.ShouldBe(leaf);
        var restored = ReadCatalogRecords(recovered);
        restored[0].ShouldBe(records[0]);
        restored[1].ShouldBe(records[1]);
        await using var reader = await recovered.CreateSessionAsync(token);
        (await recovered.GetAsync(reader, new byte[] { 1 }, token)).ShouldNotBeNull();
        (await recovered.GetAsync(reader, new byte[] { 2 }, token)).ShouldBeNull();
        using (var rows = recovered.DataStorage.GetUnitIterator(1))
        {
            rows.MoveNext().ShouldBeTrue();
            RecordVersionStamp.ReadStamps(rows.Current.Data.Span).Writer.ShouldNotBe(writer);
            rows.MoveNext().ShouldBeFalse();
        }

        // A point lookup could hide a dangling leaf entry. A second physical purge
        // for precisely this writer must find neither an entry nor a tombstone.
        using var check = recovered.DataStorage.BeginTransaction();
        (await recovered.IndexManager.PurgeWritersAsync(check, new HashSet<TransactionSequence> { writer }, token))
            .ShouldBe(0L);
    }

    private static async Task AssertCoordinatorReleasedAsync(KeyValueStorage storage)
    {
        // A second live binding is refused. Binding and unbinding alone perform no file I/O.
        var records = new KeyValueTransactionRecordSpace(storage, static (_, _, _, _, _) => { });
        await using var probe = new TransactionCoordinator(storage, storage.WriteAheadJournal, records);
    }

    private static List<byte[]> ReadCatalogRecords(KeyValueDatabase database)
    {
        var records = new List<byte[]>();
        using var iterator = database.DataStorage.GetUnitIterator(1UL << 63);
        while (iterator.MoveNext())
        {
            byte[] record = iterator.Current.Data.ToArray();
            record.Length.ShouldBeGreaterThan(RecordVersionStamp.HeaderSize);
            record.AsSpan(0, RecordVersionStamp.HeaderSize).ContainsAnyExcept((byte)0).ShouldBeFalse();
            records.Add(record);
        }
        records.Count.ShouldBe(2);
        return records;
    }

    private static async Task<(TransactionSequence Writer, long Leaf, List<byte[]> Records)> CaptureCrashAsync(string root, CancellationToken token)
    {
        string source = Path.Combine(root, "source");
        await using var engine = KeyValueDatabaseEngine.Create("source", new()
        {
            RootPath = source,
            Durability = StorageCommitDurability.Synchronous,
            CheckpointInterval = TimeSpan.FromHours(1),
            MaintenanceInterval = TimeSpan.FromHours(1),
            PageWriteBackInterval = TimeSpan.FromHours(1),
        });
        var database = await engine.CreateDatabaseAsync("kv", token);
        await using var session = await database.CreateSessionAsync(token);
        await database.PutAsync(session, new byte[] { 1 }, new byte[] { 11 }, cancellationToken: token);
        database.Coordinator.Checkpoint(token);

        await using var transaction = await session.BeginTransactionAsync(token);
        await database.PutAsync(session, new byte[] { 2 }, new byte[] { 22 }, cancellationToken: token);
        database.DataStorage.WriteAheadJournal.Flush();
        // Copy the committed physical bracket before the session records its logical decision.
        var destination = Directory.CreateDirectory(Path.Combine(root, "kv"));
        foreach (string path in Directory.GetFiles(Path.Combine(source, "kv")))
        {
            using var input = HeldFile.Open(path);
            using var output = File.Create(Path.Combine(destination.FullName, Path.GetFileName(path)));
            await input.CopyToAsync(output, token);
        }
        return (transaction.Context.Sequence, database.Catalog.GetIndexRegistrations().ShouldHaveSingleItem().RootPageId, ReadCatalogRecords(database));
    }
}
