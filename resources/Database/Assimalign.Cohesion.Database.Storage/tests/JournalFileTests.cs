using System;
using System.Buffers.Binary;
using System.IO;
using System.Linq;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Storage.Tests.TestObjects;

namespace Assimalign.Cohesion.Database.Storage.Tests;

public sealed class JournalFileTests
{
    [Fact(DisplayName = "Cohesion Test [Storage] - Journal capacity: double filled space up to a one MiB step and keep used bytes independent")]
    public void Append_DurableGrowth_ShouldFillOnceAndReuseThroughCheckpoint()
    {
        var point = new CrashPoint();
        using var file = new CrashSimulationStream(crashPoint: point);
        using var journal = StorageJournal.Create(file, leaveOpen: true);
        journal.EnsureDurable(journal.AppendCommit(1));
        file.Length.ShouldBe(38);
        const int minimum = 64 * 1024;
        const int maximum = 1024 * 1024;
        for (int i = 0; i < 7; i++)
        {
            int filled = (int)file.Length;
            int step = Math.Clamp(filled, minimum, maximum);
            // End just beyond the old extent, still writing less than a step.
            while (filled - journal.Length >= step - 38)
            {
                journal.EnsureDurable(journal.AppendOperation(1, new byte[step / 2]));
            }
            int before = point.Writes;
            int syncs = file.FlushCount;
            journal.EnsureDurable(journal.AppendOperation(1, new byte[filled - journal.Length]));
            file.FlushCount.ShouldBe(syncs + 1);
            point.Log[before].ShouldBe($"stream Write {filled} {step}");
            file.Length.ShouldBe(filled + step);
            journal.Length.ShouldBe(filled + 38);
            journal.PeakLength.ShouldBe(journal.Length);
            journal.PendingBytes.ShouldBe(0);
            file.CaptureLive().AsSpan((int)journal.Length).IndexOfAnyExcept((byte)0).ShouldBe(-1);
        }
        long capacity = file.Length;
        long peak = journal.Length;
        journal.Checkpoint([]);
        file.Length.ShouldBe(capacity);
        journal.Length.ShouldBe(38);
        journal.PeakLength.ShouldBe(peak);
        journal.BytesSinceCheckpoint.ShouldBe(0);

        int writes = point.Writes;
        journal.EnsureDurable(journal.AppendCommit(2));
        point.Writes.ShouldBe(writes + 1);
        journal.Checkpoint([]);
        file.Length.ShouldBe(minimum);
        journal.Dispose();
        file.Length.ShouldBe(38);
    }

    [Fact(DisplayName = "Cohesion Test [Storage] - Journal file: a load bypasses fill and a small cycle cuts the retained file only after the new record is durable")]
    public void Checkpoint_LoadThenSmallCycle_ShouldCutAfterFlush()
    {
        var point = new CrashPoint { SectorSeed = 625 };
        using var file = new CrashSimulationStream(crashPoint: point);
        using var journal = StorageJournal.Create(file);
        journal.EnsureDurable(journal.AppendCommit(1));
        int before = point.Writes;
        journal.EnsureDurable(journal.AppendOperation(2, new byte[65536 - 38]));
        point.Log.Skip(before).ShouldBe(["stream Write 38 65536", "stream Sync 0 0"]);
        journal.AppendOperation(3, new byte[2 * 1024 * 1024]);
        journal.EnsureDurable(3);
        file.Length.ShouldBe(journal.Length);
        journal.Checkpoint([]);
        journal.EnsureDurable(journal.AppendOperation(4, new byte[40000]));
        long limit = journal.Length * 2;
        before = point.Writes;
        journal.Checkpoint([]);
        point.Log.Skip(before).ShouldBe(["stream Write 0 38", "stream Sync 0 0", $"stream SetLength {limit} 0"]);
        file.Length.ShouldBe(limit);
        // An enormous new active list is itself part of the used bytes.
        journal.Checkpoint(new long[10000]);
        file.Length.ShouldBe(80038);
        journal.ReadAll().Single().Payload.Length.ShouldBe(80000);
    }

    [Fact(DisplayName = "Cohesion Test [Storage] - Journal file: a full append buffer never waits for a speculative write")]
    public void Append_FullBuffer_ShouldWriteOnlyFrames()
    {
        var point = new CrashPoint();
        using var file = new CrashSimulationStream(crashPoint: point);
        using var journal = StorageJournal.Create(file);
        journal.MaximumBufferBytes = 64;
        journal.EnsureDurable(journal.AppendCommit(1));
        journal.AppendCommit(2);
        journal.AppendCommit(3);
        point.Log.ShouldBe(["stream Write 0 38", "stream Write 38 38"]);
    }

    [Fact(DisplayName = "Cohesion Test [Storage] - Journal file: no space to reserve disables filling and permits real writes")]
    public void Append_FillFails_ShouldContinueUntilAFrameFails()
    {
        using var file = new CrashSimulationStream();
        var handle = new FlushFaultingHandle(file);
        using var journal = StorageJournal.Create(handle);
        journal.EnsureDurable(journal.AppendCommit(1));
        handle.FailNextWrite();
        journal.EnsureDurable(journal.AppendCommit(2));
        journal.EnsureDurable(journal.AppendCommit(3));
        file.Length.ShouldBe(114);
        journal.IsOffline.ShouldBeFalse();
        handle.FailNextWrite();
        Should.Throw<StorageOfflineException>(() => journal.EnsureDurable(journal.AppendCommit(4)));
        journal.IsOffline.ShouldBeTrue();
        JournalImage.Records(file.CaptureDurable()).Select(r => r.Lsn).ShouldBe([1L, 2L, 3L]);
    }

    [Theory(DisplayName = "Cohesion Test [Storage] - Journal file: the checkpoint after a failed fill bounds what it left, and the next cycle fills again")]
    [InlineData(0, 114)]
    [InlineData(4096, 4134)]
    [InlineData(200000, 65536)]
    public void Checkpoint_AfterAFailedFill_ShouldFillAgain(int written, int filled)
    {
        // Arrange: the fill writes some of its zeros and fails.
        var point = new CrashPoint();
        using var file = new CrashSimulationStream(crashPoint: point);
        var handle = new FlushFaultingHandle(file);
        using var journal = StorageJournal.Create(handle, leaveOpen: true);
        journal.EnsureDurable(journal.AppendCommit(1));
        handle.OnWriteAt = (38, () => file.Write(new byte[written], 38));
        handle.FailWriteAt = 38;
        journal.EnsureDurable(journal.AppendCommit(2));
        journal.EnsureDurable(journal.AppendCommit(3));
        file.Length.ShouldBe(Math.Max(114, 38 + written));

        // Act
        journal.Checkpoint([]);
        file.Length.ShouldBe(filled);
        journal.EnsureDurable(journal.AppendOperation(4, new byte[(filled - 38) / 2]));
        int before = point.Writes;
        long start = journal.Length;
        journal.EnsureDurable(journal.AppendOperation(5, new byte[filled - start]));

        // Assert
        point.Log.Skip(before).ShouldBe([$"stream Write {filled} 65536", $"stream Write {start} {filled - start + 38}"]);
        journal.Dispose();
        file.Length.ShouldBe(filled + 38);
        JournalImage.Records(file.CaptureLive()).Select(r => r.Lsn).ShouldBe([4L, 5L, 6L]);
    }

    [Fact(DisplayName = "Cohesion Test [Storage] - Journal file: None cuts the journal and never reserves space on a capable file")]
    public void Checkpoint_None_ShouldKeepOnlyTheCheckpoint()
    {
        using var storage = TornStorage.Create(durability: StorageCommitDurability.None);
        storage.Insert("one");
        storage.Insert("two");
        storage.Journal.Length.ShouldBe(storage.JournalLength);
        storage.Checkpoint();
        storage.Journal.Length.ShouldBe(38);
        storage.Log.DurableLsn.ShouldBe(0);
        using var memory = new MemoryStream();
        using var journal = StorageJournal.Create(memory);
        journal.AppendOperation(1, new byte[200000]);
        journal.Checkpoint([], forceDurable: false);
        memory.Length.ShouldBe(38);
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
        point.Log.Skip(before).ShouldBe(["stream Write 76 38"]);
        file.Length.ShouldBe(65536 + 38);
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
            ? ["stream SetLength 38 0", "stream Sync 0 0", "stream Write 38 65536", "stream Write 38 38", "stream Sync 0 0"]
            : ["stream SetLength 38 0", "stream Write 38 38", "stream Flush 0 0"];
        point.Log.ShouldBe(expected);
        journal.ReadAll().Select(r => r.TransactionSequence).ShouldBe([1L, 200L]);
    }

    [Fact(DisplayName = "Cohesion Test [Storage] - Journal file: restart at open bypasses the cut and selects a fresh cycle")]
    public void Checkpoint_AfterAHole_ShouldReplaceTheCycleWithoutCutting()
    {
        byte[] bytes = Hole();
        var point = new CrashPoint();
        using var file = new CrashSimulationStream(bytes, crashPoint: point);
        using var journal = StorageJournal.Create(file);
        journal.Checkpoint([]);
        point.Log.ShouldBe(["stream Write 0 38"]);
        byte[] image = file.CaptureDurable();
        image.AsSpan(38).SequenceEqual(bytes.AsSpan(38)).ShouldBeTrue();
        BinaryPrimitives.ReadUInt32LittleEndian(image.AsSpan(4)).ShouldNotBe(BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(4)));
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
        point.Log.ShouldBe(["stream SetLength 38 0"]);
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

    [Theory(DisplayName = "Cohesion Test [Storage] - Journal restart: either sector force failing fences every subsequent append")]
    [InlineData(1)]
    [InlineData(2)]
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
        if (failAt == 1) { point.Log.ShouldNotContain(entry => entry.StartsWith("stream Write 512 ", StringComparison.Ordinal)); }
    }

    [Fact(DisplayName = "Cohesion Test [Storage] - Journal file: failure to remove a hole is fatal before any new bytes reach the file")]
    public void Append_CutFails_ShouldLeaveTheHoleIntact()
    {
        byte[] before = Hole();
        var file = new FaultingMemoryStream();
        file.Write(before);
        file.FailTruncations = 1;
        using var journal = StorageJournal.Create(new SimulatedDurableFileHandle(file));

        Should.Throw<StorageOfflineException>(() => journal.EnsureDurable(journal.AppendCommit(20)));

        journal.IsOffline.ShouldBeTrue();
        file.ToArray().ShouldBe(before);
        file.FailTruncations.ShouldBe(0);
    }

    [Fact(DisplayName = "Cohesion Test [Storage] - Journal file: the first append after a crash cannot uncover a valid record beyond the hole")]
    public void Append_CrashAgainAfterAHole_ShouldNeverUncoverTheOldCommit()
    {
        for (int write = 1; write <= 5; write++)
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
        bytes.AsSpan(38, 38).Clear();
        return bytes;
    }
}
