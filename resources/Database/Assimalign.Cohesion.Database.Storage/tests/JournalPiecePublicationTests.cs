using System;
using System.IO;
using System.Linq;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Storage.Internal;
using Assimalign.Cohesion.Database.Storage.Tests.TestObjects;

namespace Assimalign.Cohesion.Database.Storage.Tests;

public sealed class JournalPiecePublicationTests
{
    private const int capacity = StorageJournalPieces.Capacity;
    private const int size = StorageJournalPieces.Size;
    private const int header = StorageJournalPieces.HeaderSize;

    [Theory(DisplayName = "Cohesion Test [Storage] - Journal publication: a new split length cannot revive a rejected continuation after a second crash")]
    [InlineData(false)]
    [InlineData(true)]
    public void Append_ReplacingSplitFrame_ShouldBindTheContinuationToItsNewHeader(bool loseHeader)
    {
        // Arrange. A crash drops only the length at the end of the first
        // piece. The entire remainder of the unconfirmed record survives.
        using var first = new CrashSimulationStream();
        using var journal = StorageJournal.Create(first);
        journal.EnsureDurable(journal.AppendOperation(1, new byte[capacity - 38 - 4]));
        journal.EnsureWritten(journal.AppendCommit(2));
        byte[] image = first.CaptureLive();
        image.AsSpan(size - 4, 4).Clear();
        if (loseHeader) { image.AsSpan(size, header).Clear(); }
        using var second = new CrashSimulationStream(image);
        using var reopened = StorageJournal.Create(second);
        reopened.LastLsn.ShouldBe(1);

        // Act. Only the new length and piece header reach the medium.
        reopened.EnsureWritten(reopened.AppendCommit(3));
        byte[] torn = second.CaptureLive();
        image.AsSpan(size + header).CopyTo(torn.AsSpan(size + header));

        // Assert
        JournalImage.Records(second.CaptureLive()).Select(record => record.TransactionSequence).ShouldBe([1L, 3L]);
        JournalImage.Records(torn).Single().TransactionSequence.ShouldBe(1);
    }

    [Fact(DisplayName = "Cohesion Test [Storage] - Journal publication: a cached header survives power loss before the first reuse on a no-replay open")]
    public void Open_NoReplayAfterProcessCrash_ShouldForceTheSlotBeforeReuse()
    {
        // Arrange. A process died after the slot write but before its force.
        using var storage = TornStorage.Create();
        storage.Log.AppendOperation(1, new byte[capacity - 38]);
        storage.Log.EnsureDurable(storage.Log.LastLsn);
        using var data = new CrashSimulationStream(storage.CaptureDurable().Data) { DurableFlushesOnly = true };
        storage.Checkpoint([7]);
        var visible = storage.CaptureLive();
        data.Write(visible.Data, 0);
        visible.Journal.AsSpan(size + 32, 24).Clear();
        using var file = new CrashSimulationStream(visible.Journal) { DurableFlushesOnly = true };

        // Act. Reuse the origin before any other data flush, then lose power.
        using var opened = TornStorage.Open(data, file);
        opened.Log.EnsureDurable(opened.Log.AppendOperation(2, new byte[capacity]));
        using var recovered = TornStorage.Open((data.CaptureDurable(), file.CaptureDurable()));

        // Assert
        recovered.CheckpointWriters.ShouldBe([7L]);
        recovered.Log.LastLsn.ShouldBe(opened.Log.LastLsn);
    }

    [Theory(DisplayName = "Cohesion Test [Storage] - Journal publication: fallback cannot cross a gap even if it has its own redo record")]
    [InlineData(false)]
    [InlineData(true)]
    public void Open_InteriorPieceRecycled_ShouldRefuseAnOlderSlotWithoutWriting(bool crash)
    {
        using var storage = TornStorage.Create();
        var log = storage.Log;
        log.AppendOperation(1, new byte[capacity - 38]);
        storage.Checkpoint([7]);
        long older = log.RedoOffset;
        older.ShouldBe(capacity);
        // Slot one holds the older checkpoint. Slot zero is reused for
        // ordinal two, then recycled again while ordinal one still exists.
        log.AppendOperation(2, new byte[2 * capacity - log.Length - 38]);
        storage.Checkpoint([7, 11]);
        log.RedoOffset.ShouldBe(3L * capacity);
        // A crash between the header slot and the witness leaves the witness to the next open.
        var crashed = storage.CaptureDurable();
        crashed.Journal.AsSpan(2 * size + 32, 24).Clear();
        using var survivor = crash ? TornStorage.Open(crashed) : null;
        var current = survivor ?? storage;
        var slot = current.HeaderState.Slot;
        current.Log.EnsureDurable(current.Log.AppendOperation(3, new byte[capacity]));
        var image = current.CaptureDurable();
        using var fallback = StorageJournal.Create(new MemoryStream(image.Journal));
        fallback.EnsureInitialized(redoOffset: older);
        fallback.ReadAll().First().Type.ShouldBe(JournalRecordType.Checkpoint);
        fallback.MissingPrefix.ShouldBeTrue();

        using var data = new CrashSimulationStream(image.Data);
        using var journal = new CrashSimulationStream(image.Journal);
        var faults = new DeviceFaults { UnreadableHeaderBlock = slot };
        Should.Throw<IOException>(() => TornStorage.Open(data, journal, faults: faults));
        data.CaptureLive().ShouldBe(image.Data);
        journal.CaptureLive().ShouldBe(image.Journal);
        using var intact = TornStorage.Open(image);
        intact.CheckpointWriters.ShouldBe([7L, 11L]);
    }

    [Fact(DisplayName = "Cohesion Test [Storage] - Journal publication: a torn first write can leave a later header without the origin")]
    public void Open_UnconfirmedFirstAppendMissingItsFirstSector_ShouldRecoverEmpty()
    {
        using var file = new CrashSimulationStream();
        using var journal = StorageJournal.Create(file);
        journal.AppendOperation(1, new byte[capacity + 100]);
        journal.EnsureDurable(journal.AppendCommit(1));
        byte[] bytes = file.CaptureDurable();
        bytes.AsSpan(0, header).Clear();
        // A standalone reader must not take the intact commit after the
        // continuation as the beginning of this unconfirmed journal.
        JournalImage.Records(bytes).ShouldBeEmpty();
        using var reopened = StorageJournal.Create(new MemoryStream(bytes));
        reopened.EnsureInitialized(redoOffset: 0, checkpointSelected: false);
        reopened.MissingPrefix.ShouldBeFalse();
        reopened.ReadAll().ShouldBeEmpty();
        reopened.AppendCommit(4).ShouldBe(1);
        reopened.ReadAll().Single().TransactionSequence.ShouldBe(4);
    }

    [Fact(DisplayName = "Cohesion Test [Storage] - Journal publication: a first BEGIN at zero without a header carries no writer evidence")]
    public void GetRecoverySummary_NoPublishedCheckpoint_ShouldIgnoreAnInitialBegin()
    {
        using var file = new CrashSimulationStream();
        using var journal = StorageJournal.Create(file);
        journal.EnsureDurable(journal.BeginCheckpoint([11]).Lsn);
        using var reopened = StorageJournal.Create(new MemoryStream(file.CaptureDurable()));
        reopened.EnsureInitialized(redoOffset: 0, checkpointSelected: false);
        reopened.GetRecoverySummary().Sequences.ShouldBeEmpty();
        reopened.BytesSinceCheckpoint.ShouldBe(46);
        reopened.ReadAll().Single().Type.ShouldBe(JournalRecordType.Checkpoint);
        reopened.GetRecoverySummary().Sequences.ShouldBeEmpty();
    }

    [Theory(DisplayName = "Cohesion Test [Storage] - Journal publication: coalesce the witness with the next force unless a slot must be reused first")]
    [InlineData(false)]
    [InlineData(true)]
    public void EnsureDurable_AfterCrossPieceCheckpoint_ShouldProtectTheEarlierSlot(bool reuse)
    {
        var point = new CrashPoint { SectorSeed = 21 };
        using var file = new CrashSimulationStream(crashPoint: point);
        using var journal = StorageJournal.Create(file);
        journal.EnsureDurable(journal.AppendOperation(1, new byte[capacity - 38]));
        journal.Checkpoint([]);
        file.FlushCount.ShouldBe(2);
        point.Log.Last().ShouldBe($"stream Write {size + 32} 24");
        int before = point.Writes;

        journal.EnsureDurable(journal.AppendOperation(2, new byte[reuse ? capacity : 1]));

        file.FlushCount.ShouldBe(reuse ? 4 : 3);
        point.Log[before].ShouldBe(reuse ? "stream Sync 0 0" : $"stream Write {size + header + 38} 39");
        JournalImage.Records(file.CaptureDurable()).Select(record => record.Lsn).ShouldBe([2L, 3L]);
    }

    [Theory(DisplayName = "Cohesion Test [Storage] - Journal publication: the first append after a crash forces the witness before it reuses a slot")]
    [InlineData(false)]
    [InlineData(true)]
    public void EnsureDurable_AfterCrashBeforeTheWitnessWasForced_ShouldProtectTheEarlierSlot(bool visible)
    {
        // Arrange. A power loss takes the unforced witness away. The end of the
        // process leaves it in the cache, with a record that fills its piece.
        using var first = new CrashSimulationStream { DurableFlushesOnly = true };
        using var journal = StorageJournal.Create(first);
        journal.EnsureDurable(journal.AppendOperation(1, new byte[capacity - 38]));
        journal.Checkpoint([]);
        long redo = journal.RedoOffset;
        journal.EnsureWritten(journal.AppendOperation(2, new byte[capacity - 2 * 38]));
        var point = new CrashPoint { SectorSeed = 21 };
        using var file = new CrashSimulationStream(first.CaptureDurable(), crashPoint: point);
        if (visible) { file.Write(first.CaptureLive(), 0); }
        using var opened = StorageJournal.Create(file);
        opened.EnsureInitialized(redoOffset: redo);
        int before = point.Writes;

        // Act
        opened.EnsureDurable(opened.AppendOperation(3, new byte[capacity]));

        // Assert. Nothing is cut behind a full piece, so there only the witness asks for the force.
        string[] expected = visible
            ? ["stream Sync 0 0"]
            : [$"stream Write {size + header + 38} {capacity - 38}", $"stream Write {size + 32} 24", "stream Sync 0 0"];
        point.Log.Skip(before).Take(expected.Length).ShouldBe(expected);
        JournalImage.Records(file.CaptureDurable()).Select(record => record.Lsn).ShouldBe(visible ? [2L, 3L, 4L] : [2L, 3L]);
    }

    [Fact(DisplayName = "Cohesion Test [Storage] - Journal publication: a torn witness leaves the immutable header usable")]
    public void EndCheckpoint_PartialWitnessWriteFails_ShouldRecoverTheNewSlot()
    {
        using var file = new CrashSimulationStream(writeThrough: true);
        var handle = new FlushFaultingHandle(file);
        using var journal = StorageJournal.Create(handle);
        journal.AppendOperation(1, new byte[capacity - 38]);
        var point = journal.BeginCheckpoint([7, 13]);
        journal.EnsureDurable(point.Lsn);
        handle.OnWriteAt = (size + 32, () => file.Write([1, 2, 3, 4], size + 32));
        handle.FailWriteAt = size + 32;

        Should.Throw<StorageOfflineException>(() => journal.EndCheckpoint(point.Offset));

        journal.IsOffline.ShouldBeTrue();
        using var opened = StorageJournal.Create(new MemoryStream(file.CaptureDurable()));
        opened.EnsureInitialized(redoOffset: point.Offset);
        opened.RedoNumber.ShouldBe(point.Number);
        opened.GetRecoverySummary().Sequences.Order().ShouldBe([7L, 13L]);
    }

    [Fact(DisplayName = "Cohesion Test [Storage] - Journal publication: losing power at every copy and trim step preserves the closing checkpoint")]
    public void Dispose_PartialRelocation_ShouldAlwaysFindTheClosingCheckpoint()
    {
        for (int seed = 1; seed <= 16; seed++)
        {
            for (int step = 1; step <= 5; step++)
            {
                var point = new CrashPoint { SectorSeed = seed };
                using var file = new CrashSimulationStream(crashPoint: point);
                var journal = StorageJournal.Create(file, leaveOpen: true);
                journal.EnsureDurable(journal.AppendCommit(1));
                var closing = journal.BeginCheckpoint([], closing: true);
                journal.EnsureDurable(closing.Lsn);
                journal.EndCheckpoint(closing.Offset);
                point.CrashAtWrite = point.Writes + step;

                try { journal.Dispose(); }
                catch (StorageOfflineException failure) when (failure.InnerException is SimulatedPowerLossException) { }

                string where = $"seed {seed}, copy step {step}";
                point.HasCrashed.ShouldBeTrue(where);
                using var reopened = StorageJournal.Create(new MemoryStream(file.CaptureDurable()));
                reopened.EnsureInitialized(redoOffset: closing.Offset);
                reopened.RedoNumber.ShouldBe(closing.Number, where);
                reopened.ReadAll().Single().Lsn.ShouldBe(closing.Lsn, where);
            }
        }
    }
}
