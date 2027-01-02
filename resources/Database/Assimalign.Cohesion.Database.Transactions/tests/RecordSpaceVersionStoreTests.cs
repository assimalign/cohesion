using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Database.Transactions.Tests;

using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Storage.Tests;
using Assimalign.Cohesion.Database.Storage.Units;
using Assimalign.Cohesion.Database.Transactions.Tests.TestObjects;

/// <summary>
/// Exercises record-space undo through real storage brackets and the shared
/// composition, including stale locations and retries after partial logical undo.
/// </summary>
public partial class RecordSpaceVersionStoreTests
{
    /// <summary>
    /// Verifies that a rejected owner leaves the writer free to register the correct location.
    /// </summary>
    /// <returns>The test task.</returns>
    [Fact(DisplayName = "Cohesion Test [Database.Transactions] - AppendVersionAsync: a mismatched owner identifies both ids and leaves no undo entry")]
    public async Task AppendVersionAsync_WrongOwner_ShouldRejectBeforeTrackingAsync()
    {
        // Arrange
        using var storage = new RecordStorage();
        await using var coordinator = new TransactionCoordinator(storage, storage.Log, storage.Records);
        var writer = await coordinator.BeginAsync(IsolationLevel.Snapshot, CancellationToken.None);
        var record = Stamped(writer.Sequence, TransactionSequence.None, 7);
        var row = await coordinator.ApplyStatementAsync(writer, bracket => storage.Insert(bracket, record, 137), CancellationToken.None);
        ulong location = storage.PackLocation(row.PageId, row.SlotIndex);
        var versions = coordinator.VersionStore;

        // Act
        var failure = await Should.ThrowAsync<ArgumentException>(async () =>
            await versions.AppendVersionAsync(253, location, record, writer.Sequence, CancellationToken.None));

        // Assert
        failure.ParamName.ShouldBe("objectId");
        failure.Message.ShouldContain("253", Case.Sensitive);
        failure.Message.ShouldContain("137", Case.Sensitive);
        versions.TrackedVersionCount.ShouldBe(0);
        await versions.AppendVersionAsync(137, location, record, writer.Sequence, CancellationToken.None);
        await coordinator.RollbackAsync(writer, CancellationToken.None);
        storage.GetOwnerPageCount(137).ShouldBe(0);
    }

    /// <summary>
    /// A refused owner read must leave the undo ledger untouched on all three entry points.
    /// </summary>
    /// <returns>The test task.</returns>
    [Fact(DisplayName = "Cohesion Test [Database.Transactions] - AppendVersionAsync: a freed page leaves no creation or tombstone to undo")]
    public async Task AppendVersionAsync_FreedPage_ShouldLeaveLedgerUnchangedAsync()
    {
        // Arrange
        using var storage = new RecordStorage();
        await using var coordinator = new TransactionCoordinator(storage, storage.Log, storage.Records);
        var writer = await coordinator.BeginAsync(IsolationLevel.Snapshot, CancellationToken.None);
        var record = Stamped(writer.Sequence, TransactionSequence.None, 7);
        (PageId PageId, int SlotIndex) row;
        using (var bracket = storage.BeginTransaction())
        {
            row = storage.Insert(bracket, record, 37);
            storage.Delete(bracket, row.PageId, row.SlotIndex);
            bracket.Commit();
        }
        storage.FreeSpaceMap.IsAllocated(row.PageId).ShouldBeFalse();
        ulong location = storage.PackLocation(row.PageId, row.SlotIndex);
        var versions = coordinator.VersionStore;
        versions.TrackedVersionCount.ShouldBe(0);

        // Act
        Should.Throw<StorageIOException>(() => versions.RecordCreated(writer.Sequence, row.PageId, row.SlotIndex));
        Should.Throw<StorageIOException>(() => versions.RecordTombstoned(writer.Sequence, row.PageId, row.SlotIndex));
        await Should.ThrowAsync<StorageIOException>(async () =>
            await versions.AppendVersionAsync(37, location, record, writer.Sequence, CancellationToken.None));

        // Assert
        versions.TrackedVersionCount.ShouldBe(0);
        await coordinator.RollbackAsync(writer, CancellationToken.None);
    }

    /// <summary>
    /// Checks both row effects of an aborted replacement against the original physical owner.
    /// </summary>
    /// <param name="owner">The nonzero owner of both versions.</param>
    /// <returns>The test task.</returns>
    [Theory(DisplayName = "Cohesion Test [Database.Transactions] - RollbackAsync: abort removes the new row and restores the old row on the original owner")]
    [InlineData(17UL)]
    [InlineData(1UL << 63)]
    public async Task RollbackAsync_OwnedRows_ShouldRemoveCreationAndRestoreTombstoneAsync(ulong owner)
    {
        // Arrange
        using var storage = new RecordStorage();
        await using var coordinator = new TransactionCoordinator(storage, storage.Log, storage.Records);
        var original = Stamped(TransactionSequence.None, TransactionSequence.None, 11);
        (PageId PageId, int SlotIndex) old;
        using (var seed = storage.BeginTransaction())
        {
            old = storage.Insert(seed, original, owner);
            seed.Commit();
        }
        var writer = await coordinator.BeginAsync(IsolationLevel.Snapshot, CancellationToken.None);
        var created = await coordinator.ApplyStatementAsync(writer, bracket =>
        {
            storage.Update(bracket, old.PageId, old.SlotIndex, RecordVersionStamp.WithDeleter(original, writer.Sequence));
            coordinator.VersionStore.RecordTombstoned(writer.Sequence, old.PageId, old.SlotIndex);
            var row = storage.Insert(bracket, Stamped(writer.Sequence, TransactionSequence.None, 22), owner);
            coordinator.VersionStore.RecordCreated(writer.Sequence, row.PageId, row.SlotIndex);
            return row;
        }, CancellationToken.None);

        // Act
        await coordinator.RollbackAsync(writer, CancellationToken.None);

        // Assert
        storage.TryReadRecord(created.PageId, created.SlotIndex, owner, out _).ShouldBeFalse();
        storage.TryReadRecord(old.PageId, old.SlotIndex, owner, out var restored).ShouldBeTrue();
        restored.ToArray().ShouldBe(original);
    }

    /// <summary>
    /// Exercises the prune candidate transferred directly from the committing writer's ledger.
    /// </summary>
    /// <returns>The test task.</returns>
    [Fact(DisplayName = "Cohesion Test [Database.Transactions] - RunVersionPurgePass: commit preserves the tombstone's nonzero owner for pruning")]
    public async Task RunVersionPurgePass_CommittedOwnedTombstone_ShouldRemoveOneVersionAsync()
    {
        // Arrange
        const ulong owner = 1UL << 63;
        using var storage = new RecordStorage();
        await using var coordinator = new TransactionCoordinator(storage, storage.Log, storage.Records);
        var writer = await coordinator.BeginAsync(IsolationLevel.Snapshot, CancellationToken.None);
        var row = await coordinator.ApplyStatementAsync(writer, bracket =>
        {
            var deleted = storage.Insert(bracket, Stamped(TransactionSequence.None, writer.Sequence, 7), owner);
            coordinator.VersionStore.RecordTombstoned(writer.Sequence, deleted.PageId, deleted.SlotIndex);
            return deleted;
        }, CancellationToken.None);
        await coordinator.CommitAsync(writer, CancellationToken.None);
        coordinator.VersionStore.TrackedVersionCount.ShouldBe(1);
        storage.TryReadRecord(row.PageId, row.SlotIndex, owner, out _).ShouldBeTrue();

        // Act
        long pruned = coordinator.RunVersionPurgePass(CancellationToken.None);

        // Assert
        pruned.ShouldBe(1);
        storage.TryReadRecord(row.PageId, row.SlotIndex, owner, out _).ShouldBeFalse();
        coordinator.VersionStore.TrackedVersionCount.ShouldBe(0);
    }

    /// <summary>
    /// Uses a fresh coordinator so the only prune candidate comes from the search after recovery.
    /// </summary>
    /// <returns>The test task.</returns>
    [Fact(DisplayName = "Cohesion Test [Database.Transactions] - AnalyzeAndScrub: a committed tombstone on a nonzero owner is pruned after reopen")]
    public async Task AnalyzeAndScrub_OwnedTombstone_ShouldBePrunedAfterReopenAsync()
    {
        // Arrange
        using var storage = new UndoTestStorage();
        await using var coordinator = new TransactionCoordinator(storage, storage.Log, storage.Records);
        var writer = await coordinator.BeginAsync(IsolationLevel.Snapshot, CancellationToken.None);
        var row = await coordinator.ApplyStatementAsync(writer, bracket =>
        {
            var deleted = storage.Insert(bracket, Stamped(TransactionSequence.None, writer.Sequence, 7), 37);
            coordinator.VersionStore.RecordTombstoned(writer.Sequence, deleted.PageId, deleted.SlotIndex);
            return deleted;
        }, CancellationToken.None);
        await coordinator.CommitAsync(writer, CancellationToken.None);
        storage.FlushDurable();
        using var reopened = new UndoTestStorage(image: storage.Capture());
        await using var recovered = new TransactionCoordinator(reopened, reopened.Log, reopened.Records);
        recovered.VersionStore.TrackedVersionCount.ShouldBe(0);

        // Act
        recovered.AnalyzeAndScrub(CancellationToken.None);
        recovered.CompleteRecovery(CancellationToken.None);
        recovered.VersionStore.TrackedVersionCount.ShouldBe(0);
        recovered.HasVersionSearchWork.ShouldBeTrue();
        reopened.TryReadRecord(row.PageId, row.SlotIndex, 37, out _).ShouldBeTrue();
        long pruned = await recovered.VersionStore.PruneAsync(new TransactionSequence(ulong.MaxValue), CancellationToken.None);

        // Assert
        pruned.ShouldBe(1);
        reopened.TryReadRecord(row.PageId, row.SlotIndex, 37, out _).ShouldBeFalse();
        recovered.VersionStore.TrackedVersionCount.ShouldBe(0);
    }

    /// <summary>
    /// Exercises a dead slot and more than two mutation batches on one pinned page.
    /// </summary>
    /// <returns>The test task.</returns>
    [Fact(DisplayName = "Cohesion Test [Database.Transactions] - ScrubRecovered: dead slots are skipped and the scan pin is released before undo")]
    public async Task ScrubRecovered_DensePage_ShouldReleasePinBeforeUndoAsync()
    {
        // Arrange
        using var storage = new RecordStorage();
        await using var coordinator = new TransactionCoordinator(storage, storage.Log, storage.Records);
        var aborted = new TransactionSequence(99);
        var doomed = Stamped(aborted, TransactionSequence.None, 1);
        var stable = Stamped(TransactionSequence.None, TransactionSequence.None, 2);
        (PageId PageId, int SlotIndex) survivor;
        using (var bracket = storage.BeginTransaction())
        {
            var dead = storage.Insert(bracket, doomed, 37);
            for (int i = 0; i < 129; i++) { storage.Insert(bracket, doomed, 37); }
            survivor = storage.Insert(bracket, stable, 37);
            storage.Delete(bracket, dead.PageId, dead.SlotIndex);
            bracket.Commit();
        }
        storage.GetOwnerPages(37).ShouldHaveSingleItem().ShouldBe(survivor.PageId);
        int deletes = 0;
        storage.RecordDeleted = () =>
        {
            using var probe = storage.PageManager.GetPage(survivor.PageId);
            probe.PinCount.ShouldBe(1);
            deletes++;
        };

        // Act
        long changed = coordinator.VersionStore.ScrubRecovered(new HashSet<TransactionSequence> { aborted }, CancellationToken.None);

        // Assert
        changed.ShouldBe(129);
        deletes.ShouldBe(129);
        storage.TryReadRecord(survivor.PageId, survivor.SlotIndex, 37, out var remaining).ShouldBeTrue();
        remaining.ToArray().ShouldBe(stable);
    }

    /// <summary>
    /// Checks that foreign payloads and stamps remain unread.
    /// </summary>
    /// <returns>The test task.</returns>
    [Fact(DisplayName = "Cohesion Test [Database.Transactions] - Version lookup: wrong owners see neither a visible payload nor a short record")]
    public async Task GetVisibleVersionAsync_WrongOwner_ShouldReturnAbsenceBeforeDecodingAsync()
    {
        // Arrange
        using var storage = new RecordStorage();
        await using var coordinator = new TransactionCoordinator(storage, storage.Log, storage.Records);
        var reader = await coordinator.BeginAsync(IsolationLevel.Snapshot, CancellationToken.None);
        var record = Stamped(TransactionSequence.None, TransactionSequence.None, 42);
        ulong visible;
        ulong damaged;
        using (var bracket = storage.BeginTransaction())
        {
            var full = storage.Insert(bracket, record, ulong.MaxValue);
            var shortRecord = storage.Insert(bracket, new byte[15], ulong.MaxValue);
            visible = storage.PackLocation(full.PageId, full.SlotIndex);
            damaged = storage.PackLocation(shortRecord.PageId, shortRecord.SlotIndex);
            bracket.Commit();
        }

        // Act
        var versions = coordinator.VersionStore;
        var wrong = await versions.GetVisibleVersionAsync(0, visible, reader.Snapshot, CancellationToken.None);
        var wrongShort = await versions.GetVisibleVersionAsync(0, damaged, reader.Snapshot, CancellationToken.None);
        var own = await versions.GetVisibleVersionAsync(ulong.MaxValue, visible, reader.Snapshot, CancellationToken.None);

        // Assert
        wrong.ShouldBeNull();
        wrongShort.ShouldBeNull();
        own.GetValueOrDefault().ToArray().ShouldBe(record);
        await coordinator.RollbackAsync(reader, CancellationToken.None);
    }

    /// <summary>
    /// Exercises stale ledger and prune entries against a reused slot.
    /// </summary>
    /// <param name="operation">The path retaining the original location.</param>
    /// <returns>The test task.</returns>
    [Theory(DisplayName = "Cohesion Test [Database.Transactions] - Version cleanup: reuse by another owner defeats even a matching stamp")]
    [InlineData("created")]
    [InlineData("appended")]
    [InlineData("tombstoned")]
    [InlineData("prune")]
    [InlineData("recovered")]
    public async Task PurgeVersion_ReusedPageAndSlot_ShouldPreserveTheNewOwnerAsync(string operation)
    {
        // Arrange
        const ulong original = 1UL << 63;
        using var storage = new RecordStorage();
        await using var coordinator = new TransactionCoordinator(storage, storage.Log, storage.Records);
        var versions = coordinator.VersionStore;
        var writer = await coordinator.BeginAsync(IsolationLevel.Snapshot, CancellationToken.None);
        bool prune = operation is "prune" or "recovered";
        var record = operation is "created" or "appended"
            ? Stamped(writer.Sequence, TransactionSequence.None, 7)
            : Stamped(TransactionSequence.None, writer.Sequence, 8);
        var location = await coordinator.ApplyStatementAsync(writer, bracket =>
        {
            var row = storage.Insert(bracket, record, original);
            if (operation == "created") { versions.RecordCreated(writer.Sequence, row.PageId, row.SlotIndex); }
            if (operation is "tombstoned" or "prune") { versions.RecordTombstoned(writer.Sequence, row.PageId, row.SlotIndex); }
            return row;
        }, CancellationToken.None);
        ulong packed = storage.PackLocation(location.PageId, location.SlotIndex);
        if (operation == "appended")
        {
            await versions.AppendVersionAsync(original, packed, record, writer.Sequence, CancellationToken.None);
        }
        if (prune) { await coordinator.CommitAsync(writer, CancellationToken.None); }
        if (operation == "recovered") { versions.ScrubRecovered(new HashSet<TransactionSequence>(), CancellationToken.None); }
        versions.TrackedVersionCount.ShouldBe(1);
        using (var release = storage.BeginTransaction())
        {
            storage.FreeOwnerPages(release, original).ShouldBe(1);
            release.Commit();
        }
        using (var reuse = storage.BeginTransaction())
        {
            storage.Insert(reuse, record, 9).ShouldBe(location);
            reuse.Commit();
        }

        // Act
        long removed = prune
            ? await versions.PruneAsync(new TransactionSequence(ulong.MaxValue), CancellationToken.None)
            : await versions.PurgeWriterAsync(writer.Sequence, CancellationToken.None);

        // Assert
        removed.ShouldBe(0);
        versions.TrackedVersionCount.ShouldBe(0);
        storage.TryReadRecord(location.PageId, location.SlotIndex, 9, out var replacement).ShouldBeTrue();
        replacement.ToArray().ShouldBe(record);
        if (!prune) { await coordinator.RollbackAsync(writer, CancellationToken.None); }
    }

    /// <summary>
    /// Reopens a checkpointed writer alongside an uncommitted physical bracket.
    /// </summary>
    /// <returns>The test task.</returns>
    [Fact(DisplayName = "Cohesion Test [Database.Transactions] - Recovery: mixed owners retain zero stamps across a raw abort and a checkpointed writer")]
    public async Task AnalyzeAndScrub_CheckpointedWriterAndRawAbort_ShouldScrubEveryOwnerAsync()
    {
        // Arrange
        using var storage = new UndoTestStorage();
        await using var coordinator = new TransactionCoordinator(storage, storage.Log, storage.Records);
        ulong[] owners = [0, ulong.MaxValue, 17];
        var stable = Stamped(TransactionSequence.None, TransactionSequence.None, 1);
        var live = Stamped(TransactionSequence.None, TransactionSequence.None, 2);
        var writer = await coordinator.BeginAsync(IsolationLevel.Snapshot, CancellationToken.None);
        await coordinator.ApplyStatementAsync(writer, bracket =>
        {
            foreach (ulong owner in owners)
            {
                storage.Insert(bracket, stable, owner);
                var deleted = storage.Insert(bracket, RecordVersionStamp.WithDeleter(live, writer.Sequence), owner);
                coordinator.VersionStore.RecordTombstoned(writer.Sequence, deleted.PageId, deleted.SlotIndex);
                var created = storage.Insert(bracket, Stamped(writer.Sequence, TransactionSequence.None, 3), owner);
                coordinator.VersionStore.RecordCreated(writer.Sequence, created.PageId, created.SlotIndex);
            }
            return true;
        }, CancellationToken.None);
        coordinator.Checkpoint(CancellationToken.None);
        using var raw = storage.BeginTransaction();
        storage.Insert(raw, Stamped(TransactionSequence.None, TransactionSequence.None, 4), 17);
        storage.FlushDurable();
        using var reopened = new UndoTestStorage(image: storage.Capture());
        await using var recovered = new TransactionCoordinator(reopened, reopened.Log, reopened.Records);
        var checkpoint = reopened.Log.ReadSequential().First();
        checkpoint.Type.ShouldBe(JournalRecordType.Checkpoint);
        checkpoint.Payload.Length.ShouldBe(sizeof(long));
        BinaryPrimitives.ReadInt64LittleEndian(checkpoint.Payload.Span).ShouldBe((long)writer.Sequence.Value);

        // Act
        var plan = recovered.AnalyzeAndScrub(CancellationToken.None);
        recovered.CompleteRecovery(CancellationToken.None);

        // Assert
        plan.Aborted.ShouldContain(writer.Sequence);
        plan.Aborted.ShouldContain(new TransactionSequence((ulong)raw.Sequence));
        recovered.VersionStore.TrackedVersionCount.ShouldBe(0);
        foreach (ulong owner in owners)
        {
            using var records = reopened.GetUnitIterator(owner);
            records.MoveNext().ShouldBeTrue();
            records.Current.Data.ToArray().ShouldBe(stable);
            records.MoveNext().ShouldBeTrue();
            records.Current.Data.ToArray().ShouldBe(live);
            records.MoveNext().ShouldBeFalse();
        }
    }

    /// <summary>
    /// Retries recovery after cancellation between committed batches.
    /// </summary>
    /// <returns>The test task.</returns>
    [Fact(DisplayName = "Cohesion Test [Database.Transactions] - Recovery: cancellation after a physical batch leaves the next owner for retry")]
    public async Task ScrubRecovered_CancellationBetweenBatches_ShouldResumeInPhysicalOrderAsync()
    {
        // Arrange
        using var storage = new RecordStorage();
        await using var coordinator = new TransactionCoordinator(storage, storage.Log, storage.Records);
        var aborted = new TransactionSequence(99);
        var record = Stamped(aborted, TransactionSequence.None, 1);
        using (var bracket = storage.BeginTransaction())
        {
            for (int i = 0; i < 64; i++) { storage.Insert(bracket, record, ulong.MaxValue); }
            storage.Insert(bracket, record, 1);
            bracket.Commit();
        }
        using var stop = new CancellationTokenSource();
        int deletes = 0;
        storage.RecordDeleted = () => { if (++deletes == 64) { stop.Cancel(); } };
        var writers = new HashSet<TransactionSequence> { aborted };

        // Act
        Should.Throw<OperationCanceledException>(() => coordinator.VersionStore.ScrubRecovered(writers, stop.Token));

        // Assert
        deletes.ShouldBe(64);
        storage.GetOwnerPageCount(ulong.MaxValue).ShouldBe(0);
        storage.GetOwnerPageCount(1).ShouldBeGreaterThan(0);
        coordinator.VersionStore.ScrubRecovered(writers, CancellationToken.None).ShouldBe(1);
        storage.GetOwnerPageCount(1).ShouldBe(0);
    }

    [Theory(DisplayName = "Cohesion Test [Database.Transactions] - Version decoding: a present short record is corruption with its location (#1372)")]
    [InlineData(1)]
    [InlineData(15)]
    public async Task GetVisibleVersionAsync_ShortPresentRecord_ShouldReportItsLocation(int length)
    {
        // Arrange
        using var storage = new RecordStorage();
        await using var coordinator = new TransactionCoordinator(storage, storage.Log, storage.Records);
        (PageId PageId, int SlotIndex) location;
        using (var bracket = storage.BeginTransaction())
        {
            location = storage.Insert(bracket, new byte[length]);
            bracket.Commit();
        }
        var reader = await coordinator.BeginAsync(IsolationLevel.Snapshot, CancellationToken.None);
        try
        {
            // Act
            var failure = await Should.ThrowAsync<StorageCorruptionException>(async () =>
                await coordinator.VersionStore.GetVisibleVersionAsync(0,
                    storage.PackLocation(location.PageId, location.SlotIndex), reader.Snapshot, CancellationToken.None));

            // Assert
            failure.PageId.ShouldBe(location.PageId);
            failure.Code.ShouldBe("CK06003");
            failure.Message.ShouldContain($"slot {location.SlotIndex}", Case.Sensitive);
        }
        finally { await coordinator.RollbackAsync(reader, CancellationToken.None); }
    }

    [Theory(DisplayName = "Cohesion Test [Database.Transactions] - Recovery decoding: a short stamped record cannot disappear from scrub (#1372)")]
    [InlineData(1)]
    [InlineData(15)]
    public async Task ScrubRecovered_ShortPresentRecord_ShouldReportItsLocation(int length)
    {
        // Arrange
        using var storage = new RecordStorage();
        await using var coordinator = new TransactionCoordinator(storage, storage.Log, storage.Records);
        (PageId PageId, int SlotIndex) location;
        using (var bracket = storage.BeginTransaction())
        {
            location = storage.Insert(bracket, new byte[length]);
            bracket.Commit();
        }

        // Act
        var failure = Should.Throw<StorageCorruptionException>(() =>
            coordinator.VersionStore.ScrubRecovered(new HashSet<TransactionSequence>(), CancellationToken.None));

        // Assert
        failure.PageId.ShouldBe(location.PageId);
        failure.Code.ShouldBe("CK06003");
        failure.Message.ShouldContain($"slot {location.SlotIndex}", Case.Sensitive);
        CountRecords(storage).ShouldBe(1);
    }

    [Theory(DisplayName = "Cohesion Test [Database.Transactions] - Version decoding: short undo and prune targets remain tracked until repaired (#1372)")]
    [InlineData("created")]
    [InlineData("tombstone")]
    [InlineData("prune")]
    public async Task PurgeVersion_ShortTarget_ShouldRetainItsWorkAndRetryAfterRepair(string operation)
    {
        // Arrange
        using var storage = new RecordStorage();
        await using var coordinator = new TransactionCoordinator(storage, storage.Log, storage.Records);
        var writer = await coordinator.BeginAsync(IsolationLevel.Snapshot, CancellationToken.None);
        var versions = coordinator.VersionStore;
        byte[] valid = Stamped(operation == "created" ? writer.Sequence : TransactionSequence.None,
            operation == "created" ? TransactionSequence.None : writer.Sequence, 9);
        (PageId PageId, int SlotIndex) location = default;
        await coordinator.ApplyStatementAsync(writer, bracket =>
        {
            location = storage.Insert(bracket, valid);
            if (operation == "created") { versions.RecordCreated(writer.Sequence, location.PageId, location.SlotIndex); }
            else { versions.RecordTombstoned(writer.Sequence, location.PageId, location.SlotIndex); }
            return 0;
        }, CancellationToken.None);
        if (operation == "prune") { await coordinator.CommitAsync(writer, CancellationToken.None); }
        using (var bracket = storage.BeginTransaction())
        {
            storage.Update(bracket, location.PageId, location.SlotIndex, new byte[15]);
            bracket.Commit();
        }
        bool settled = false;
        try
        {
            // Act
            var failure = await Should.ThrowAsync<StorageCorruptionException>(async () =>
            {
                if (operation == "prune")
                {
                    await versions.PruneAsync(new TransactionSequence(ulong.MaxValue), CancellationToken.None);
                }
                else { await versions.PurgeWriterAsync(writer.Sequence, CancellationToken.None); }
            });

            // Assert: damage cannot settle an outstanding undo or prune candidate.
            failure.PageId.ShouldBe(location.PageId);
            failure.Message.ShouldContain($"slot {location.SlotIndex}", Case.Sensitive);
            versions.TrackedVersionCount.ShouldBe(1);
            if (operation != "prune") { versions.PendingAbortedPurges.ShouldContain(writer.Sequence.Value); }
            using (var bracket = storage.BeginTransaction())
            {
                storage.Update(bracket, location.PageId, location.SlotIndex, valid);
                bracket.Commit();
            }
            long repaired = operation == "prune"
                ? await versions.PruneAsync(new TransactionSequence(ulong.MaxValue), CancellationToken.None)
                : await versions.PurgeWriterAsync(writer.Sequence, CancellationToken.None);
            repaired.ShouldBe(1);
            settled = true;
            versions.TrackedVersionCount.ShouldBe(0);
            versions.PendingAbortedPurges.ShouldBeEmpty();
            CountRecords(storage).ShouldBe(operation == "tombstone" ? 1 : 0);
        }
        finally
        {
            if (!settled)
            {
                using var repair = storage.BeginTransaction();
                storage.Update(repair, location.PageId, location.SlotIndex, valid);
                repair.Commit();
            }
            if (writer.State == TransactionState.Active) { await coordinator.RollbackAsync(writer, CancellationToken.None); }
        }
    }

    [Fact(DisplayName = "Cohesion Test [Database.Transactions] - Version decoding: the exact stamp header remains a valid empty payload (#1372)")]
    public async Task GetVisibleVersionAsync_ExactStampHeader_ShouldRemainVisible()
    {
        using var storage = new RecordStorage();
        await using var coordinator = new TransactionCoordinator(storage, storage.Log, storage.Records);
        (PageId PageId, int SlotIndex) location;
        using (var bracket = storage.BeginTransaction())
        {
            location = storage.Insert(bracket, new byte[16]);
            bracket.Commit();
        }
        var reader = await coordinator.BeginAsync(IsolationLevel.Snapshot, CancellationToken.None);
        var visible = await coordinator.VersionStore.GetVisibleVersionAsync(0,
            storage.PackLocation(location.PageId, location.SlotIndex), reader.Snapshot, CancellationToken.None);
        visible.HasValue.ShouldBeTrue();
        visible.GetValueOrDefault().Length.ShouldBe(16);
        await coordinator.RollbackAsync(reader, CancellationToken.None);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Transactions] - MVCC: a version page that fails its checksum fails lookup with its page and code (#1160)")]
    public async Task GetVisibleVersionAsync_CorruptPage_ShouldThrowInsteadOfReturningAbsence()
    {
        // Arrange: keep the media accessible so the corruption happens after write-back.
        using var media = new MemoryStream();
        using var storage = new RecordStorage(media);
        await using var coordinator = new TransactionCoordinator(storage, storage.Log, storage.Records);
        (PageId PageId, int SlotIndex) location;
        PageId other;
        using (var bracket = storage.BeginTransaction())
        {
            location = storage.Insert(bracket, new byte[7000]);
            other = storage.Insert(bracket, new byte[7000]).PageId;
            bracket.Commit();
        }
        storage.BufferPoolCapacity = 1;
        using (storage.PageManager.GetPage(other)) { }
        int offset = checked((int)((long)location.PageId * Page.Size + Page.HeaderSize + 100));
        media.GetBuffer()[offset] ^= 0x80;
        var reader = await coordinator.BeginAsync(IsolationLevel.Snapshot, CancellationToken.None);

        // Act
        var failure = await Should.ThrowAsync<StorageCorruptionException>(async () =>
            await coordinator.VersionStore.GetVisibleVersionAsync(0,
                storage.PackLocation(location.PageId, location.SlotIndex), reader.Snapshot, CancellationToken.None));

        // Assert: failed loads never enter the cache; a repaired device returns the version.
        failure.PageId.ShouldBe(location.PageId);
        failure.Code.ShouldBe("CK06003");
        media.GetBuffer()[offset] ^= 0x80;
        (await coordinator.VersionStore.GetVisibleVersionAsync(0,
            storage.PackLocation(location.PageId, location.SlotIndex), reader.Snapshot, CancellationToken.None)).HasValue.ShouldBeTrue();
        await coordinator.RollbackAsync(reader, CancellationToken.None);
    }

    [Fact]
    public async Task PurgeWriter_FailureAfterCommittedBatches_RetriesIdempotently()
    {
        using var storage = new RecordStorage();
        await using var coordinator = new TransactionCoordinator(storage, storage.Log, storage.Records);
        var writer = await coordinator.BeginAsync(IsolationLevel.Snapshot);
        // Reverse undo commits 128 creates before the oldest effect fails in its final batch.
        var failing = new FailingIndex();
        coordinator.VersionStore.RecordIndexEntryTombstoned(writer.Sequence, failing, new byte[] { 1 }, 0);
        for (int index = 0; index < 130; index++)
        {
            await coordinator.ApplyStatementAsync(writer, bracket =>
            {
                var bytes = new byte[8000];
                RecordVersionStamp.WriteWriter(bytes, writer.Sequence);
                var (page, slot) = storage.Insert(bracket, bytes);
                coordinator.VersionStore.RecordCreated(writer.Sequence, page, slot);
                return true;
            });
        }

        await Should.ThrowAsync<IOException>(() => coordinator.VersionStore.PurgeWriterAsync(writer.Sequence).AsTask());
        CountRecords(storage).ShouldBe(2);
        storage.PageManager.FreePageCount.ShouldBe(128);
        coordinator.VersionStore.PendingAbortedPurges.ShouldContain(writer.Sequence.Value);

        (await coordinator.VersionStore.PurgeWriterAsync(writer.Sequence)).ShouldBe(3);
        CountRecords(storage).ShouldBe(0);
        storage.PageManager.FreePageCount.ShouldBe(130);
        coordinator.VersionStore.PendingAbortedPurges.ShouldBeEmpty();
        await coordinator.RollbackAsync(writer);
    }

    /// <summary>
    /// An index failure rolls record changes back and preserves copied ledger keys for retry.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [Database.Transactions] - Record undo: failed index undo requeues complete ledger")]
    public async Task PurgeWriter_IndexUndoFails_ShouldRollbackAndRetryCopiedLedger()
    {
        // Arrange
        using var storage = new RecordStorage();
        await using var coordinator = new TransactionCoordinator(storage, storage.Log, storage.Records);
        var writer = await coordinator.BeginAsync(IsolationLevel.Snapshot, CancellationToken.None);
        var versions = coordinator.VersionStore;
        var index = new FailingIndex();
        byte[] key = [1, 2, 3];
        (PageId PageId, int SlotIndex) oldLocation = default;
        (PageId PageId, int SlotIndex) newLocation = default;

        await coordinator.ApplyStatementAsync(writer, bracket =>
        {
            oldLocation = storage.Insert(bracket, Stamped(TransactionSequence.None, writer.Sequence, 11));
            newLocation = storage.Insert(bracket, Stamped(writer.Sequence, TransactionSequence.None, 22));
            // Arrange the logical effects so the clear callback is last in reverse undo:
            // both real row mutations must be restored when that callback fails.
            versions.RecordIndexEntryTombstoned(writer.Sequence, index, key, storage.PackLocation(oldLocation.PageId, oldLocation.SlotIndex));
            versions.RecordIndexEntryCreated(writer.Sequence, index, key, storage.PackLocation(newLocation.PageId, newLocation.SlotIndex));
            versions.RecordTombstoned(writer.Sequence, oldLocation.PageId, oldLocation.SlotIndex);
            versions.RecordCreated(writer.Sequence, newLocation.PageId, newLocation.SlotIndex);
            return 0;
        }, CancellationToken.None);
        key[0] = 99;

        // Act: the last operation fails after both record undo mutations ran.
        await Should.ThrowAsync<IOException>(() => versions.PurgeWriterAsync(writer.Sequence, CancellationToken.None).AsTask());

        // Assert: disposal of the failed bracket restored both physical records.
        versions.TrackedVersionCount.ShouldBe(4);
        versions.PendingAbortedPurges.ShouldContain(writer.Sequence.Value);
        RecordVersionStamp.ReadStamps(storage.Read(oldLocation.PageId, oldLocation.SlotIndex).Span).Deleter.ShouldBe(writer.Sequence);
        RecordVersionStamp.ReadStamps(storage.Read(newLocation.PageId, newLocation.SlotIndex).Span).Writer.ShouldBe(writer.Sequence);

        // Act: the same ledger now completes, including its copied index keys.
        long removed = await versions.PurgeWriterAsync(writer.Sequence, CancellationToken.None);

        // Assert
        removed.ShouldBe(4);
        versions.TrackedVersionCount.ShouldBe(0);
        versions.PendingAbortedPurges.ShouldBeEmpty();
        RecordVersionStamp.ReadStamps(storage.Read(oldLocation.PageId, oldLocation.SlotIndex).Span).Deleter.ShouldBe(TransactionSequence.None);
        CountRecords(storage).ShouldBe(1);
        index.Calls.Select(call => call.Operation).ShouldBe(new[] { "erase", "clear", "erase", "clear" });
        foreach (var call in index.Calls)
        {
            call.Key.ShouldBe(new byte[] { 1, 2, 3 });
            call.Writer.ShouldBe(writer.Sequence);
            call.EntryReference.ShouldBe(call.Operation == "erase"
                ? storage.PackLocation(newLocation.PageId, newLocation.SlotIndex)
                : storage.PackLocation(oldLocation.PageId, oldLocation.SlotIndex));
        }

        await coordinator.RollbackAsync(writer, CancellationToken.None);
    }

    /// <summary>
    /// A failed statement's ledger can reference a reverted slot or another writer's replacement.
    /// </summary>
    [Theory(DisplayName = "Cohesion Test [Database.Transactions] - Record undo: failed statement ledger cannot delete replacement")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PurgeWriter_FailedStatementLeavesStaleLocation_ShouldPreserveOtherVersions(bool reuseSlot)
    {
        // Arrange
        using var storage = new RecordStorage();
        await using var coordinator = new TransactionCoordinator(storage, storage.Log, storage.Records);
        var writer = await coordinator.BeginAsync(IsolationLevel.Snapshot, CancellationToken.None);
        (PageId PageId, int SlotIndex) revertedLocation = default;

        await Should.ThrowAsync<IOException>(() => coordinator.ApplyStatementAsync<int>(writer, bracket =>
        {
            revertedLocation = storage.Insert(bracket, Stamped(writer.Sequence, TransactionSequence.None, 1));
            coordinator.VersionStore.RecordCreated(writer.Sequence, revertedLocation.PageId, revertedLocation.SlotIndex);
            throw new IOException("Injected statement failure.");
        }, CancellationToken.None).AsTask());
        CountRecords(storage).ShouldBe(0);
        coordinator.PairedTransactionCount.ShouldBe(0);

        if (reuseSlot)
        {
            var replacement = await coordinator.BeginAsync(IsolationLevel.Snapshot, CancellationToken.None);
            await coordinator.ApplyStatementAsync(replacement, bracket =>
            {
                var location = storage.Insert(bracket, Stamped(replacement.Sequence, TransactionSequence.None, 2));
                location.ShouldBe(revertedLocation);
                coordinator.VersionStore.RecordCreated(replacement.Sequence, location.PageId, location.SlotIndex);
                return 0;
            }, CancellationToken.None);
            await coordinator.CommitAsync(replacement, CancellationToken.None);
        }

        // Act
        long removed = await coordinator.VersionStore.PurgeWriterAsync(writer.Sequence, CancellationToken.None);

        // Assert
        removed.ShouldBe(0);
        coordinator.VersionStore.TrackedVersionCount.ShouldBe(0);
        coordinator.VersionStore.PendingAbortedPurges.ShouldBeEmpty();
        CountRecords(storage).ShouldBe(reuseSlot ? 1 : 0);
        if (reuseSlot)
        {
            storage.Read(revertedLocation.PageId, revertedLocation.SlotIndex).Span[16].ShouldBe((byte)2);
        }

        await coordinator.RollbackAsync(writer, CancellationToken.None);
    }

    /// <summary>
    /// A version the snapshot cannot see reads as no version, not as an empty payload.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [Database.Transactions] - Record visibility: an invisible version reads as null")]
    public async Task GetVisibleVersion_WriterInFlight_ShouldReturnNull()
    {
        // Arrange
        using var storage = new RecordStorage();
        await using var coordinator = new TransactionCoordinator(storage, storage.Log, storage.Records);
        var writer = await coordinator.BeginAsync(IsolationLevel.Snapshot, CancellationToken.None);
        var reader = await coordinator.BeginAsync(IsolationLevel.Snapshot, CancellationToken.None);
        (PageId PageId, int SlotIndex) location = default;
        await coordinator.ApplyStatementAsync(writer, bracket =>
        {
            location = storage.Insert(bracket, Stamped(writer.Sequence, TransactionSequence.None, 7));
            coordinator.VersionStore.RecordCreated(writer.Sequence, location.PageId, location.SlotIndex);
            return 0;
        }, CancellationToken.None);
        ulong packed = storage.PackLocation(location.PageId, location.SlotIndex);

        // Act
        var hidden = await coordinator.VersionStore.GetVisibleVersionAsync(0, packed, reader.Snapshot);
        var own = await coordinator.VersionStore.GetVisibleVersionAsync(0, packed, writer.Snapshot);

        // Assert
        hidden.HasValue.ShouldBeFalse();
        own.HasValue.ShouldBeTrue();
        own!.Value.Span[RecordVersionStamp.HeaderSize].ShouldBe((byte)7);
        await coordinator.RollbackAsync(writer, CancellationToken.None);
        await coordinator.CommitAsync(reader, CancellationToken.None);
    }

    /// <summary>
    /// A committed tombstone whose page cannot be read is not a reclaimed one (#1342): the prune
    /// fails and keeps the candidate for the next pass, where before the fix it read the failure
    /// as "already gone" and dropped the candidate, leaving the dead version on its page for good.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [Database.Transactions] - Record prune: a version page that cannot be read fails the pass and keeps its candidate (#1342)")]
    public async Task Prune_VersionPageMalformed_ShouldFailAndKeepTheCandidate()
    {
        // Arrange: a committed tombstone below the bound, its slot entry then made to address
        // bytes past the page.
        using var storage = new RecordStorage();
        await using var coordinator = new TransactionCoordinator(storage, storage.Log, storage.Records);
        var deleter = await coordinator.BeginAsync(IsolationLevel.Snapshot, CancellationToken.None);
        (PageId PageId, int SlotIndex) location = default;
        await coordinator.ApplyStatementAsync(deleter, bracket =>
        {
            location = storage.Insert(bracket, Stamped(TransactionSequence.None, deleter.Sequence, 5));
            coordinator.VersionStore.RecordTombstoned(deleter.Sequence, location.PageId, location.SlotIndex);
            return 0;
        }, CancellationToken.None);
        await coordinator.CommitAsync(deleter, CancellationToken.None);
        byte[] slotEntry;
        using (var handle = storage.PageManager.GetPage(location.PageId))
        {
            var entry = handle.Page.AsSpan().Slice(Page.Size - ((location.SlotIndex + 1) * 4), 4);
            slotEntry = entry.ToArray();
            BinaryPrimitives.WriteUInt16LittleEndian(entry, Page.Size - 1);
        }

        // Act
        var failure = Should.Throw<StorageCorruptionException>(() => coordinator.RunVersionPurgePass(CancellationToken.None));
        int trackedAfterTheFailure = coordinator.VersionStore.TrackedVersionCount;
        using (var handle = storage.PageManager.GetPage(location.PageId))
        {
            slotEntry.CopyTo(handle.Page.AsSpan().Slice(Page.Size - ((location.SlotIndex + 1) * 4), 4));
        }

        long pruned = coordinator.RunVersionPurgePass(CancellationToken.None);

        // Assert
        failure.PageId.ShouldBe(location.PageId);
        trackedAfterTheFailure.ShouldBe(1);
        pruned.ShouldBe(1);
        CountRecords(storage).ShouldBe(0);
        coordinator.VersionStore.TrackedVersionCount.ShouldBe(0);
    }

    /// <summary>
    /// One unreadable version page must not stop reclamation for the whole record space. Before the
    /// fix the prune threw at the first candidate it could not read: the batch bracket holding the
    /// readable candidates rolled back, the batches after it never ran, and every later pass met the
    /// same page first.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [Database.Transactions] - Record prune: an unreadable version page keeps its candidate and the pass still reclaims the others (#1342)")]
    public async Task Prune_OneVersionPageMalformed_ShouldReclaimTheOthersAndKeepIt()
    {
        // Arrange: two committed tombstones on pages of their own, the first one's slot entry then
        // made to address bytes past its page.
        using var storage = new RecordStorage();
        await using var coordinator = new TransactionCoordinator(storage, storage.Log, storage.Records);
        var deleter = await coordinator.BeginAsync(IsolationLevel.Snapshot, CancellationToken.None);
        var locations = new List<(PageId PageId, int SlotIndex)>();
        await coordinator.ApplyStatementAsync(deleter, bracket =>
        {
            for (int index = 0; index < 2; index++)
            {
                var record = new byte[8000];
                RecordVersionStamp.WriteWriter(record, TransactionSequence.None);
                var location = storage.Insert(bracket, RecordVersionStamp.WithDeleter(record, deleter.Sequence));
                coordinator.VersionStore.RecordTombstoned(deleter.Sequence, location.PageId, location.SlotIndex);
                locations.Add(location);
            }

            return 0;
        }, CancellationToken.None);
        await coordinator.CommitAsync(deleter, CancellationToken.None);
        var (unreadable, readable) = (locations[0], locations[1]);
        readable.PageId.ShouldNotBe(unreadable.PageId);
        byte[] slotEntry = Malform(storage, unreadable);

        // Act
        var failure = Should.Throw<StorageCorruptionException>(() => coordinator.RunVersionPurgePass(CancellationToken.None));
        bool readableReclaimed = !storage.FreeSpaceMap.IsAllocated(readable.PageId);
        int trackedAfterTheFailure = coordinator.VersionStore.TrackedVersionCount;
        Restore(storage, unreadable, slotEntry);
        long prunedOnceReadable = coordinator.RunVersionPurgePass(CancellationToken.None);

        // Assert
        failure.PageId.ShouldBe(unreadable.PageId);
        readableReclaimed.ShouldBeTrue();
        trackedAfterTheFailure.ShouldBe(1);
        prunedOnceReadable.ShouldBe(1);
        CountRecords(storage).ShouldBe(0);
        coordinator.VersionStore.TrackedVersionCount.ShouldBe(0);
    }

    /// <summary>
    /// A writer queued by a direct <see cref="VersionStore.PurgeWriterAsync"/> caller whose undo keeps
    /// failing does not stop the prune: before the fix the pass threw at the queued writer and never
    /// reached the committed tombstones.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [Database.Transactions] - Record prune: a queued undo that fails again is rethrown after the prune ran (#1342)")]
    public async Task RunVersionPurgePass_QueuedUndoFailsAgain_ShouldStillPrune()
    {
        // Arrange: a committed tombstone below the bound, then a writer whose direct undo failed and
        // whose retry will fail once more.
        using var storage = new RecordStorage();
        await using var coordinator = new TransactionCoordinator(storage, storage.Log, storage.Records);
        var deleter = await coordinator.BeginAsync(IsolationLevel.Snapshot, CancellationToken.None);
        await coordinator.ApplyStatementAsync(deleter, bracket =>
        {
            var location = storage.Insert(bracket, Stamped(TransactionSequence.None, deleter.Sequence, 5));
            coordinator.VersionStore.RecordTombstoned(deleter.Sequence, location.PageId, location.SlotIndex);
            return 0;
        }, CancellationToken.None);
        await coordinator.CommitAsync(deleter, CancellationToken.None);
        var writer = await coordinator.BeginAsync(IsolationLevel.Snapshot, CancellationToken.None);
        var failing = new FailingIndex(clearFailures: 2);
        coordinator.VersionStore.RecordIndexEntryTombstoned(writer.Sequence, failing, new byte[] { 1 }, 0);
        await Should.ThrowAsync<IOException>(() => coordinator.VersionStore.PurgeWriterAsync(writer.Sequence).AsTask());

        // Act
        Should.Throw<IOException>(() => coordinator.RunVersionPurgePass(CancellationToken.None));
        int recordsAfterTheFailedPass = CountRecords(storage);
        var pendingAfterTheFailedPass = coordinator.VersionStore.PendingAbortedPurges.ToArray();
        coordinator.RunVersionPurgePass(CancellationToken.None);

        // Assert: the tombstone was reclaimed by the pass that failed; the writer waited for the next.
        recordsAfterTheFailedPass.ShouldBe(0);
        pendingAfterTheFailedPass.ShouldBe([writer.Sequence.Value]);
        coordinator.VersionStore.PendingAbortedPurges.ShouldBeEmpty();
        failing.Calls.Count(call => call.Operation == "clear").ShouldBe(3);
        await coordinator.RollbackAsync(writer, CancellationToken.None);
    }

    /// <summary>
    /// A transaction the manager has begun is covered by the prune bound from the moment its
    /// snapshot exists. Before the fix the bound started from the oldest active sequence and was
    /// lowered only by the coordinator's open transactions, which a new transaction joins after the
    /// manager began it: a purge in between reclaimed a version the new snapshot still saw. The
    /// reader here is begun on the manager alone, which is that window's state, held open.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [Database.Transactions] - Record prune: a snapshot the manager began, not yet tracked by the coordinator, keeps the version it sees")]
    public async Task Prune_SnapshotBegunOnTheManagerAlone_ShouldKeepTheVersionItSees()
    {
        // Arrange: a version tombstoned by a writer still in flight when the reader begins, then
        // the writer commits.
        using var storage = new RecordStorage();
        await using var coordinator = new TransactionCoordinator(storage, storage.Log, storage.Records);
        var deleter = await coordinator.BeginAsync(IsolationLevel.Snapshot, CancellationToken.None);
        ulong packed = await TombstoneOneVersion(storage, coordinator, deleter);
        var reader = await coordinator.Manager.BeginAsync(IsolationLevel.Snapshot, CancellationToken.None);
        await coordinator.CommitAsync(deleter, CancellationToken.None);

        // Act
        long pruned = coordinator.RunVersionPurgePass(CancellationToken.None);
        var seen = await coordinator.VersionStore.GetVisibleVersionAsync(0, packed, reader.Snapshot);
        await coordinator.Manager.CommitAsync(reader, CancellationToken.None);
        long prunedAfterTheReader = coordinator.RunVersionPurgePass(CancellationToken.None);

        // Assert: the reader saw the deleter in flight, so the version stayed until it ended.
        reader.Snapshot.Minimum.ShouldBe(deleter.Sequence);
        pruned.ShouldBe(0);
        seen.HasValue.ShouldBeTrue();
        prunedAfterTheReader.ShouldBe(1);
    }

    /// <summary>
    /// A read-committed transaction holds the bound at its own sequence between statements, not at
    /// the floor it began with: its snapshot is captured afresh on every access. A statement that
    /// must keep an older floor pins it with a snapshot transaction of its own, which the bound
    /// covers from its begin.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [Database.Transactions] - Record prune: a read-committed transaction holds the bound only through a statement's snapshot pin")]
    public async Task Prune_ReadCommittedTransaction_ShouldHoldTheBoundOnlyThroughAStatementPin()
    {
        // Arrange: the read-committed reader begins while the deleter is in flight, and its
        // statement pins its floor with a snapshot transaction begun first, as the Documents,
        // Graph and Blob operations do; then the deleter commits.
        using var storage = new RecordStorage();
        await using var coordinator = new TransactionCoordinator(storage, storage.Log, storage.Records);
        var deleter = await coordinator.BeginAsync(IsolationLevel.Snapshot, CancellationToken.None);
        ulong packed = await TombstoneOneVersion(storage, coordinator, deleter);
        var reader = await coordinator.BeginAsync(IsolationLevel.ReadCommitted, CancellationToken.None);
        var pin = await coordinator.BeginAsync(IsolationLevel.Snapshot, CancellationToken.None);
        var statement = reader.PinStatementSnapshot();
        await coordinator.CommitAsync(deleter, CancellationToken.None);

        // Act
        long prunedDuringTheStatement = coordinator.RunVersionPurgePass(CancellationToken.None);
        var seenByTheStatement = await coordinator.VersionStore.GetVisibleVersionAsync(0, packed, statement.Snapshot);
        await coordinator.CommitAsync(pin, CancellationToken.None);
        long prunedAfterTheStatement = coordinator.RunVersionPurgePass(CancellationToken.None);

        // Assert: the statement kept its version; once it ended, the still-active read-committed
        // transaction did not hold the bound back at its begin-time floor.
        statement.Snapshot.Minimum.ShouldBe(deleter.Sequence);
        prunedDuringTheStatement.ShouldBe(0);
        seenByTheStatement.HasValue.ShouldBeTrue();
        prunedAfterTheStatement.ShouldBe(1);
        reader.State.ShouldBe(TransactionState.Active);
        await coordinator.CommitAsync(reader, CancellationToken.None);
    }

    /// <summary>
    /// Writes one version, visible to every snapshot, that <paramref name="deleter"/> tombstones,
    /// and returns its packed location.
    /// </summary>
    private static async Task<ulong> TombstoneOneVersion(RecordStorage storage, TransactionCoordinator coordinator, TransactionContext deleter)
    {
        (PageId PageId, int SlotIndex) location = default;
        await coordinator.ApplyStatementAsync(deleter, bracket =>
        {
            location = storage.Insert(bracket, Stamped(TransactionSequence.None, deleter.Sequence, 5));
            coordinator.VersionStore.RecordTombstoned(deleter.Sequence, location.PageId, location.SlotIndex);
            return 0;
        }, CancellationToken.None);
        return storage.PackLocation(location.PageId, location.SlotIndex);
    }

    private static byte[] Malform(RecordStorage storage, (PageId PageId, int SlotIndex) location)
    {
        using var handle = storage.PageManager.GetPage(location.PageId);
        var entry = handle.Page.AsSpan().Slice(Page.Size - ((location.SlotIndex + 1) * 4), 4);
        byte[] original = entry.ToArray();
        BinaryPrimitives.WriteUInt16LittleEndian(entry, Page.Size - 1);
        return original;
    }

    private static void Restore(RecordStorage storage, (PageId PageId, int SlotIndex) location, byte[] slotEntry)
    {
        using var handle = storage.PageManager.GetPage(location.PageId);
        slotEntry.CopyTo(handle.Page.AsSpan().Slice(Page.Size - ((location.SlotIndex + 1) * 4), 4));
    }

    private static byte[] Stamped(TransactionSequence writer, TransactionSequence deleter, byte payload)
    {
        byte[] record = new byte[RecordVersionStamp.HeaderSize + 1];
        RecordVersionStamp.WriteWriter(record, writer);
        record[16] = payload;
        return RecordVersionStamp.WithDeleter(record, deleter);
    }

    private static int CountRecords(Storage storage)
    {
        using var iterator = storage.GetUnitIterator();
        int count = 0;
        while (iterator.MoveNext())
        {
            count++;
        }

        return count;
    }

    private sealed class FailingIndex : RecordVersionIndex
    {
        private int _clearFailures;

        internal FailingIndex(int clearFailures = 1)
        {
            _clearFailures = clearFailures;
        }

        internal List<(string Operation, byte[] Key, ulong EntryReference, TransactionSequence Writer)> Calls { get; } = new();

        protected override ValueTask EraseCoreAsync(StorageTransaction transaction, ReadOnlyMemory<byte> key, ulong entryReference, TransactionSequence writer, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            transaction.IsActive.ShouldBeTrue();
            Calls.Add(("erase", key.ToArray(), entryReference, writer));
            return default;
        }

        protected override ValueTask ClearDeleterCoreAsync(StorageTransaction transaction, ReadOnlyMemory<byte> key, ulong entryReference, TransactionSequence writer, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            transaction.IsActive.ShouldBeTrue();
            Calls.Add(("clear", key.ToArray(), entryReference, writer));
            if (_clearFailures > 0)
            {
                _clearFailures--;
                throw new IOException("Injected index undo failure.");
            }

            return default;
        }
    }

    // Only the model's record access is adapted; WAL brackets and slotted records are real.
    private sealed class RecordStorage : Assimalign.Cohesion.Database.Storage.Storage
    {
        internal RecordStorage(Stream? media = null)
            : base(StorageModel.Custom, new StorageStream(new SimulatedDurableFileHandle(media ?? new MemoryStream())), new StorageStream(new SimulatedDurableFileHandle()), StorageStream.FromInMemory())
        {
            InitializeNew((Name)"record-version-test");
        }

        internal StorageJournal Log => WriteAheadLog;

        internal Action? RecordDeleted { get; set; }

        internal (PageId PageId, int SlotIndex) Insert(StorageTransaction transaction, ReadOnlySpan<byte> record, ulong ownerId = 0)
            => InsertRecord(transaction, ownerId, record);

        internal ReadOnlyMemory<byte> Read(PageId pageId, int slotIndex) => ReadRecord(pageId, slotIndex);

        internal void Update(StorageTransaction transaction, PageId pageId, int slotIndex, ReadOnlySpan<byte> record)
            => UpdateRecord(transaction, pageId, slotIndex, record);

        internal void Delete(StorageTransaction transaction, PageId pageId, int slotIndex)
        {
            DeleteRecord(transaction, pageId, slotIndex);
            RecordDeleted?.Invoke();
        }

        internal ulong PackLocation(PageId pageId, int slotIndex)
            => ((ulong)(long)pageId << 16) | (ushort)slotIndex;

        internal (PageId PageId, int SlotIndex) UnpackLocation(ulong location)
            => ((PageId)(long)(location >> 16), (int)(location & 0xFFFF));

        /// <summary>
        /// Gets the coordinator's record space over this storage's records. The double used to be
        /// the record space itself; both are abstract classes now, so it is split (plan C9).
        /// </summary>
        internal TransactionRecordSpace Records => _records ??= new RecordSpace(this);

        private RecordSpace? _records;

        private sealed class RecordSpace : TransactionRecordSpace
        {
            private readonly RecordStorage _storage;

            internal RecordSpace(RecordStorage storage)
            {
                _storage = storage;
            }

            protected override ReadOnlyMemory<byte> ReadCore(PageId pageId, int slotIndex) => _storage.Read(pageId, slotIndex);

            protected override void UpdateCore(StorageTransaction transaction, PageId pageId, int slotIndex, ReadOnlySpan<byte> record)
                => _storage.Update(transaction, pageId, slotIndex, record);

            protected override void DeleteCore(StorageTransaction transaction, PageId pageId, int slotIndex)
                => _storage.Delete(transaction, pageId, slotIndex);

            protected override ulong PackLocationCore(PageId pageId, int slotIndex) => _storage.PackLocation(pageId, slotIndex);

            protected override (PageId PageId, int SlotIndex) UnpackLocationCore(ulong location) => _storage.UnpackLocation(location);
        }
    }
}
