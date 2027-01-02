using System;
using System.Buffers.Binary;
using System.IO;
using System.Linq;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Storage.Internal;
using Assimalign.Cohesion.Database.Storage.Tests.TestObjects;

namespace Assimalign.Cohesion.Database.Storage.Tests;

public sealed class JournalFileTests
{
    private const int header = StorageJournalPieces.HeaderSize;
    private const int size = StorageJournalPieces.Size;
    private const int capacity = StorageJournalPieces.Capacity;

    [Fact(DisplayName = "Cohesion Test [Storage] - Journal capacity: fill pieces before use, recycle the first free slot and trim only free space")]
    public void Append_DurableGrowth_ShouldFillOnceAndReuseThroughCheckpoint()
    {
        var point = new CrashPoint();
        using var file = new CrashSimulationStream(crashPoint: point);
        using var journal = StorageJournal.Create(file, leaveOpen: true);
        journal.EnsureDurable(journal.AppendCommit(1));
        file.Length.ShouldBe(StorageJournal.InitialBufferSize);
        journal.EnsureDurable(journal.AppendOperation(1, new byte[capacity - 76]));
        journal.Length.ShouldBe(capacity);
        for (int i = 1; i < 7; i++)
        {
            int before = point.Writes;
            int syncs = file.FlushCount;
            journal.EnsureDurable(journal.AppendOperation(1, new byte[capacity - 38]));
            file.FlushCount.ShouldBe(syncs + 1);
            point.Log.Skip(before).ShouldBe([$"stream Write {i * size} {header}",
                $"stream Write {i * size + header} {capacity}", $"stream Write {i * size + header} {capacity}"]);
            file.Length.ShouldBe((i + 1) * size);
            journal.Length.ShouldBe((i + 1) * capacity);
            journal.PeakLength.ShouldBe(journal.Length);
            journal.PendingBytes.ShouldBe(0);
        }
        long peak = journal.Length + 38;
        journal.Checkpoint([]);
        file.Length.ShouldBe(8 * size);
        journal.Length.ShouldBe(38);
        journal.PeakLength.ShouldBe(peak);
        journal.BytesSinceCheckpoint.ShouldBe(0);
        int writes = point.Writes;
        journal.EnsureDurable(journal.AppendCommit(2));
        point.Writes.ShouldBe(writes + 1);
        journal.EnsureDurable(journal.AppendOperation(2, new byte[capacity - 114]));
        writes = point.Writes;
        journal.Checkpoint([]);
        point.Log[writes].ShouldBe("stream Write 0 512");
        file.Length.ShouldBe(2 * capacity);
        journal.Checkpoint([]);
        file.Length.ShouldBe(size);
        journal.Dispose();
        file.Length.ShouldBe(header + 76);
    }

    [Fact(DisplayName = "Cohesion Test [Storage] - Journal file: shrink the extent only after the checkpoint is durable, even with a large writer list")]
    public void Checkpoint_LoadThenSmallCycle_ShouldCutAfterFlush()
    {
        var point = new CrashPoint { SectorSeed = 625 };
        using var file = new CrashSimulationStream(crashPoint: point);
        using var journal = StorageJournal.Create(file);
        journal.EnsureDurable(journal.AppendOperation(1, new byte[5 * capacity - 38]));
        file.Length.ShouldBe(5 * size);
        journal.Checkpoint([]);
        journal.EnsureDurable(journal.AppendOperation(2, new byte[capacity - 76]));
        int before = point.Writes;
        journal.Checkpoint([]);
        point.Log.Skip(before).ShouldBe(["stream Write 0 512", "stream Write 512 38",
            "stream Sync 0 0", "stream Write 32 24", "stream Sync 0 0", $"stream SetLength {2 * capacity} 0"]);
        file.Length.ShouldBe(2 * capacity);
        // An enormous new active list must itself survive the cut.
        journal.Checkpoint(new long[10000]);
        file.Length.ShouldBe(size);
        journal.ReadAll().Single().Payload.Length.ShouldBe(80000);
        JournalImage.Records(file.CaptureDurable()).Single().Payload.Length.ShouldBe(80000);
    }

    [Fact(DisplayName = "Cohesion Test [Storage] - Journal file: a full buffer inside a filled piece writes only the frames")]
    public void Append_FullBuffer_ShouldWriteOnlyFrames()
    {
        var point = new CrashPoint();
        using var file = new CrashSimulationStream(crashPoint: point);
        using var journal = StorageJournal.Create(file);
        journal.MaximumBufferBytes = 64;
        journal.EnsureDurable(journal.AppendCommit(1));
        journal.AppendCommit(2);
        journal.AppendCommit(3);
        point.Log.ShouldBe(["stream Write 0 512", "stream Write 512 65024", "stream Write 512 38", "stream Write 550 38"]);
    }

    [Fact(DisplayName = "Cohesion Test [Storage] - Journal file: no space to reserve disables filling and permits real writes")]
    public void Append_FillFails_ShouldContinueUntilAFrameFails()
    {
        using var file = new CrashSimulationStream();
        var handle = new FlushFaultingHandle(file) { FailWriteAt = header };
        using var journal = StorageJournal.Create(handle);
        journal.EnsureDurable(journal.AppendCommit(1));
        journal.EnsureDurable(journal.AppendCommit(2));
        journal.EnsureDurable(journal.AppendCommit(3));
        file.Length.ShouldBe(header + 114);
        journal.IsOffline.ShouldBeFalse();
        handle.FailNextWrite();
        Should.Throw<StorageOfflineException>(() => journal.EnsureDurable(journal.AppendCommit(4)));
        journal.IsOffline.ShouldBeTrue();
        JournalImage.Records(file.CaptureDurable()).Select(r => r.Lsn).ShouldBe([1L, 2L, 3L]);
    }

    [Theory(DisplayName = "Cohesion Test [Storage] - Journal file: the checkpoint after a failed fill bounds what it left, and the next interval fills again")]
    [InlineData(0)]
    [InlineData(4096)]
    [InlineData(200000)]
    public void Checkpoint_AfterAFailedFill_ShouldFillAgain(int written)
    {
        var point = new CrashPoint();
        using var file = new CrashSimulationStream(crashPoint: point);
        var handle = new FlushFaultingHandle(file);
        using var journal = StorageJournal.Create(handle, leaveOpen: true);
        handle.OnWriteAt = (header, () => file.Write(new byte[written], header));
        handle.FailWriteAt = header;
        journal.EnsureDurable(journal.AppendCommit(1));
        journal.EnsureDurable(journal.AppendCommit(2));
        journal.EnsureDurable(journal.AppendCommit(3));
        file.Length.ShouldBe(header + Math.Max(114, written));

        journal.Checkpoint([]);
        long filled = Math.Min(header + Math.Max(152, written), StorageJournal.InitialBufferSize);
        file.Length.ShouldBe(filled);
        int before = point.Writes;
        journal.EnsureDurable(journal.AppendOperation(4, new byte[filled - header - 152]));
        long growth = (filled == StorageJournal.InitialBufferSize ? size : StorageJournal.InitialBufferSize) - filled;
        point.Log.Skip(before).ShouldBe([$"stream Write {filled} {growth}", $"stream Write {header + 152} {filled - header - 114}"]);
        journal.Dispose();
        file.Length.ShouldBe(filled + 38);
        JournalImage.Records(file.CaptureLive()).Select(r => r.Lsn).ShouldBe([4L, 5L]);
    }

    [Fact(DisplayName = "Cohesion Test [Storage] - Journal file: None returns free trailing pieces and never reserves space")]
    public void Checkpoint_None_ShouldKeepOnlyLivePieces()
    {
        using var storage = TornStorage.Create(durability: StorageCommitDurability.None);
        storage.Insert("one");
        storage.Insert("two");
        storage.Journal.Length.ShouldBe(storage.JournalLength + header);
        long extent = storage.Journal.Length;
        storage.Checkpoint();
        storage.Journal.Length.ShouldBe(extent + 38);
        storage.Log.DurableLsn.ShouldBe(0);
        using var memory = new MemoryStream();
        using var journal = StorageJournal.Create(memory);
        journal.AppendOperation(1, new byte[capacity - 38]);
        journal.Checkpoint([], forceDurable: false);
        memory.Length.ShouldBe(size + header + 38);
        journal.AppendOperation(2, new byte[capacity - 76]);
        journal.Checkpoint([], forceDurable: false);
        memory.Length.ShouldBe(header + 38);
    }

    [Theory(DisplayName = "Cohesion Test [Storage] - Journal file: live readers preserve the filled extent and write offset")]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void Read_LiveJournal_ShouldNeverArmAnotherCut(int reader)
    {
        var point = new CrashPoint();
        using var file = new CrashSimulationStream(crashPoint: point);
        using var journal = StorageJournal.Create(file);
        journal.EnsureDurable(journal.AppendCommit(1));
        journal.EnsureDurable(journal.AppendCommit(2));
        int before = point.Writes;
        switch (reader)
        {
            case 0: journal.ReadAll(); break;
            case 1: journal.ReadSequential().Count().ShouldBe(2); break;
            case 2: journal.GetRecoverySummary(); break;
            default: journal.ReadRecoveryAnalysis(default, out _); break;
        }
        journal.EnsureDurable(journal.AppendCommit(3));
        point.Log.Skip(before).ShouldBe(["stream Write 588 38"]);
        file.Length.ShouldBe(65536);
    }

    [Theory(DisplayName = "Cohesion Test [Storage] - Journal file: closing a reader leaves even a hole and the intact record after it alone")]
    [InlineData(false)]
    [InlineData(true)]
    public void Append_AfterAHole_ShouldFenceTailBeforeFillingIt(bool durable)
    {
        byte[] bytes = Hole();
        var point = new CrashPoint { SectorSeed = 61 };
        using var file = new CrashSimulationStream(bytes, crashPoint: point);
        using (var reader = StorageJournal.Create(file, leaveOpen: true))
        {
            reader.ReadAll().Count.ShouldBe(1);
        }
        point.Writes.ShouldBe(0);
        file.CaptureLive().ShouldBe(bytes);
        using var journal = StorageJournal.Create(file);
        journal.DurableWrites = durable;
        journal.AppendCommit(200).ShouldBe(2);
        journal.Flush(durable);
        string[] expected = durable
            ? ["stream Write 550 76", "stream Sync 0 0", "stream Write 550 38", "stream Sync 0 0"]
            : ["stream Write 550 76", "stream Write 550 38", "stream Flush 0 0"];
        point.Log.ShouldBe(expected);
        journal.ReadAll().Select(r => r.TransactionSequence).ShouldBe([1L, 200L]);
    }

    [Fact(DisplayName = "Cohesion Test [Storage] - Journal file: a checkpoint after a hole fences the old tail before appending")]
    public void Checkpoint_AfterAHole_ShouldFenceTheHole()
    {
        byte[] bytes = Hole();
        var point = new CrashPoint();
        using var file = new CrashSimulationStream(bytes, crashPoint: point);
        using var journal = StorageJournal.Create(file);
        journal.Checkpoint([]);
        point.Log.ShouldBe(["stream Write 550 76", "stream Write 550 38"]);
        byte[] image = file.CaptureDurable();
        image.AsSpan(header + 76).IndexOfAnyExcept((byte)0).ShouldBe(-1);
        BinaryPrimitives.ReadUInt32LittleEndian(image.AsSpan(header + 42)).ShouldBe(BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(header + 4)));
        JournalImage.Records(image).ShouldHaveSingleItem().Lsn.ShouldBe(2);
    }

    [Fact(DisplayName = "Cohesion Test [Storage] - Journal file: a failed sync of the cut takes the journal offline before reusing the tail")]
    public void Append_CutSyncFails_ShouldWriteNoFrames()
    {
        var point = new CrashPoint();
        using var file = new CrashSimulationStream(Hole(), crashPoint: point);
        var handle = new FlushFaultingHandle(file);
        using var journal = StorageJournal.Create(handle);
        handle.FailNextFlush();
        journal.AppendCommit(4);
        Should.Throw<StorageOfflineException>(() => journal.Flush());
        journal.IsOffline.ShouldBeTrue();
        point.Log.ShouldBe(["stream Write 550 76"]);
    }

    [Fact(DisplayName = "Cohesion Test [Storage] - Journal file: an unsuccessful optional close cut does not fail close")]
    public void Dispose_FailedTrim_ShouldKeepTheReadableRecords()
    {
        var stream = new FaultingMemoryStream();
        var journal = StorageJournal.Create(new SimulatedDurableFileHandle(stream), leaveOpen: true);
        journal.EnsureDurable(journal.AppendCommit(1));
        journal.EnsureDurable(journal.AppendCommit(2));
        stream.FailTruncations = 1;
        journal.Dispose();
        stream.FailTruncations.ShouldBe(0);
        journal.IsOffline.ShouldBeFalse();
        JournalImage.Records(stream.ToArray()).Count.ShouldBe(2);
    }

    [Theory(DisplayName = "Cohesion Test [Storage] - Journal checkpoint: a failing force fences every subsequent append")]
    [InlineData(1)]
    public void Checkpoint_FailedRestartFlush_ShouldNeverConfirmTheNewFrame(int failAt)
    {
        int forces = 0;
        var point = new CrashPoint { SectorSeed = 51 };
        using var file = new CrashSimulationStream(crashPoint: point);
        using var journal = StorageJournal.Create(file);
        journal.EnsureDurable(journal.AppendOperation(1, new byte[4096]));
        point.CrashWhen = (_, operation, _, _) => operation == "Sync" && ++forces == failAt;

        var failure = Should.Throw<StorageOfflineException>(() => journal.Checkpoint(new long[200]));

        failure.InnerException.ShouldBeOfType<SimulatedPowerLossException>();
        journal.DurableLsn.ShouldBe(1);
        journal.OfflineError.ShouldBeSameAs(failure);
        Should.Throw<StorageOfflineException>(() => journal.AppendCommit(2));
        point.Log.TakeLast(2).ShouldBe(["stream Write 4646 1638", "stream Sync 0 0"]);
    }

    [Fact(DisplayName = "Cohesion Test [Storage] - Journal file: failure to remove a hole is fatal before any new bytes reach the file")]
    public void Append_CutFails_ShouldLeaveTheHoleIntact()
    {
        byte[] before = Hole();
        using var file = new CrashSimulationStream(before);
        var handle = new FlushFaultingHandle(file) { FailWriteAt = 550 };
        using var journal = StorageJournal.Create(handle);

        Should.Throw<StorageOfflineException>(() => journal.EnsureDurable(journal.AppendCommit(20)));

        journal.IsOffline.ShouldBeTrue();
        file.CaptureLive().ShouldBe(before);
        handle.FailWriteAt.ShouldBeNull();
    }

    [Fact(DisplayName = "Cohesion Test [Storage] - Journal file: the first append after a crash cannot uncover a valid record beyond the hole")]
    public void Append_CrashAgainAfterAHole_ShouldNeverUncoverTheOldCommit()
    {
        for (int write = 1; write <= 4; write++)
        {
            for (int seed = 1; seed <= 32; seed++)
            {
                var point = new CrashPoint { CrashAtWrite = write, SectorSeed = seed };
                using var file = new CrashSimulationStream(Hole(), crashPoint: point);
                using var journal = StorageJournal.Create(file);
                string at = $"seed {seed}, write {write}";
                SimulatedPowerLossException.ShouldBeThrownBy(() => journal.EnsureDurable(journal.AppendCommit(20)), at);
                var records = JournalImage.Records(file.CaptureDurable());
                records.Count.ShouldBeInRange(1, 2, at);
                records[0].TransactionSequence.ShouldBe(1, at);
                if (records.Count == 2) { records[1].TransactionSequence.ShouldBe(20, at); }
            }
        }
    }

    [Theory(DisplayName = "Cohesion Test [Storage] - A second loss while clearing the tail cannot repair a rejected zero payload")]
    [InlineData(512)]
    [InlineData(511)]
    [InlineData(510)]
    [InlineData(509)]
    public void Append_InterruptedTailCut_ShouldNeverReinstateARejectedRecord(int first)
    {
        // Arrange. Lose a sector in an otherwise complete record full of zeros.
        using var medium = new MemoryStream();
        using (var seed = StorageJournal.Create(medium, leaveOpen: true))
        {
            seed.AppendOperation(1, new byte[first - 38]);
            seed.AppendOperation(2, new byte[2048]);
            seed.AppendCommit(2);
        }
        byte[] bytes = medium.ToArray();
        bytes[header + first + 600] = 1;
        var point = new CrashPoint
        {
            CrashWhen = (_, operation, _, count) => operation == "Write" && count > 512,
            DurableSectorOffset = 1,
            DurableSectors = 1,
        };
        using var file = new CrashSimulationStream(bytes, writeThrough: true, crashPoint: point);
        using var journal = StorageJournal.Create(file, leaveOpen: true);
        journal.ReadAll().Single().TransactionSequence.ShouldBe(1);

        // Act. Of the clearing write only the damaged part lands.
        long replacement = journal.AppendCommit(3);
        Should.Throw<StorageOfflineException>(() => journal.EnsureDurable(replacement));

        // Assert
        point.HasCrashed.ShouldBeTrue();
        var after = file.CaptureDurable();
        after[header + first + 600].ShouldBe((byte)0);
        JournalImage.Records(after).Single().TransactionSequence.ShouldBe(1);
    }

    [Theory(DisplayName = "Cohesion Test [Storage] - A second loss while clearing the last bytes of a piece cannot repair a rejected length")]
    [InlineData(1)]
    [InlineData(2)]
    public void Append_InterruptedCutOfASplitLength_ShouldNeverReinstateARejectedRecord(int kept)
    {
        // Arrange. The length of the second record begins with two zeros and crosses into the next piece.
        // One of the zeros is damaged, so clearing the end of the piece would make the record whole again.
        using var medium = new MemoryStream();
        using (var seed = StorageJournal.Create(medium, leaveOpen: true))
        {
            seed.AppendOperation(1, new byte[capacity - kept - 38]);
            seed.AppendOperation(2, new byte[65536 - 26]);
            seed.AppendCommit(2);
        }
        byte[] bytes = medium.ToArray();
        bytes[size - kept] = 1;
        for (int sectors = 0; sectors < 16; sectors++)
        {
            var point = new CrashPoint
            {
                SectorSeed = sectors,
                CrashWhen = (_, operation, _, count) => operation == "Write" && count == kept,
            };
            using var file = new CrashSimulationStream(bytes, crashPoint: point);
            using var journal = StorageJournal.Create(file, leaveOpen: true);
            journal.ReadAll().Single().TransactionSequence.ShouldBe(1);

            // Act. Each of the clearing writes lands or is lost on its own.
            long replacement = journal.AppendCommit(3);
            Should.Throw<StorageOfflineException>(() => journal.EnsureDurable(replacement));

            // Assert
            point.HasCrashed.ShouldBeTrue();
            JournalImage.Records(file.CaptureDurable()).Single().TransactionSequence.ShouldBe(1);
        }
    }

    [Fact(DisplayName = "Cohesion Test [Storage] - Journal file: a piece behind a lost record cannot continue its replacement")]
    public void Append_FillingThePieceBeforeAnOldOne_ShouldNotReviveItsRecords()
    {
        // Arrange. The record that fills the first piece is lost, the commit behind it survives in the next one.
        using var medium = new MemoryStream();
        using (var seed = StorageJournal.Create(medium, leaveOpen: true))
        {
            seed.AppendCommit(1);
            seed.AppendOperation(2, new byte[capacity - 76]);
            seed.AppendCommit(2);
        }
        byte[] bytes = medium.ToArray();
        bytes.AsSpan(header + 38, 38).Clear();
        using var file = new CrashSimulationStream(bytes);
        using var journal = StorageJournal.Create(file, leaveOpen: true);
        journal.ReadAll().Single().TransactionSequence.ShouldBe(1);

        // Act. The replacement ends exactly where the old piece begins.
        journal.EnsureDurable(journal.AppendOperation(3, new byte[capacity - 76]));

        // Assert
        JournalImage.Records(file.CaptureDurable()).Select(record => record.TransactionSequence).ShouldBe([1L, 3L]);
    }

    private static byte[] Hole()
    {
        using var stream = new MemoryStream();
        using (var writer = StorageJournal.Create(stream, leaveOpen: true))
        {
            writer.AppendCommit(1);
            writer.AppendCommit(2);
            writer.AppendCommit(3);
        }
        var bytes = stream.ToArray();
        bytes.AsSpan(header + 38, 38).Clear();
        return bytes;
    }
}
