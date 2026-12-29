using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Storage.Internal;
using Assimalign.Cohesion.Database.Storage.Tests.TestObjects;
using Assimalign.Cohesion.Database.Storage.Units;

namespace Assimalign.Cohesion.Database.Storage.Tests;

public sealed class JournalCycleTests
{
    [Fact(DisplayName = "Cohesion Test [Storage] - Journal cycles: identical first appends and restarts pick independent numbers with full-frame checksums")]
    public void Append_IdenticalHistories_ShouldChooseFreshCycles()
    {
        var initial = new HashSet<uint>();
        var restarts = new HashSet<uint>();
        for (int i = 0; i < 12; i++)
        {
            using var file = new CrashSimulationStream();
            using var journal = StorageJournal.Create(file);
            journal.EnsureDurable(journal.AppendCommit(1));
            initial.Add(Check(file.CaptureDurable()));
            journal.Checkpoint([]);
            restarts.Add(Check(file.CaptureDurable()));
        }
        initial.Count.ShouldBeGreaterThan(1);
        restarts.Count.ShouldBeGreaterThan(1);

        static uint Check(byte[] image)
        {
            var frame = image.AsSpan(0, 38);
            BinaryPrimitives.ReadInt32LittleEndian(frame).ShouldBe(26);
            frame[8].ShouldBe((byte)6);
            BinaryPrimitives.ReadUInt32LittleEndian(frame[^4..]).ShouldBe(Crc32C.Compute(frame[..^4]));
            return BinaryPrimitives.ReadUInt32LittleEndian(frame[4..]);
        }
    }

    [Fact(DisplayName = "Cohesion Test [Storage] - Journal cycles: both positional readers reject a valid frame from another cycle")]
    public void ReadPageRecord_OtherCycle_ShouldRejectItAtTheSameOffset()
    {
        using var file = new CrashSimulationStream();
        using var journal = StorageJournal.Create(file);
        journal.AppendCommit(1);
        journal.AppendPageRecord(2, (PageId)1L, JournalRecordType.FullPageImage, [1, 2, 3], out var location);
        journal.EnsureDurable(2);
        journal.ReadRecoveryAnalysis(default, out _);
        long[] offsets = [location.Offset | (long)location.Length << StorageRecoveryJournal.RecoveryLengthShift];
        journal.ReadRecoveryPageRecords(offsets, 0, 1).Single().Lsn.ShouldBe(2);
        var image = file.CaptureLive();
        var frame = image.AsSpan((int)location.Offset, location.Length);
        frame[4] ^= 1;
        BinaryPrimitives.WriteUInt32LittleEndian(frame[^4..], Crc32C.Compute(frame[..^4]));
        file.Write(frame, location.Offset);
        Should.Throw<StorageCorruptionException>(() => journal.ReadRecoveryPageRecords(offsets, 0, 1).Single());
        Should.Throw<StorageCorruptionException>(() => journal.ReadPageRecord(location, new byte[3]));
    }

    [Fact(DisplayName = "Cohesion Test [Storage] - Journal cycles: old records of equal size at every byte alignment stop at the new end")]
    public void ReadAll_AlignedOldFrames_ShouldStopAtEveryNewEnd()
    {
        for (int alignment = 0; alignment < 512; alignment++)
        {
            int payload = 512 + alignment - 76;
            byte[] old = [.. Frame(410, 0, 1), .. Frame(410, payload, 2), .. Frame(410, payload, 3)];
            using var file = new CrashSimulationStream(old);
            using var journal = StorageJournal.Create(file);
            journal.Checkpoint([]);
            journal.EnsureDurable(journal.AppendOperation(9, new byte[payload]));
            byte[] crash = file.CaptureDurable();
            int end = (int)journal.Length;
            (end % 512).ShouldBe(alignment);
            crash.AsSpan(end).SequenceEqual(old.AsSpan(end)).ShouldBeTrue();
            JournalImage.Records(crash).Select(r => r.Lsn).ShouldBe([4L, 5L], $"alignment {alignment}");
        }
    }

    [Fact(DisplayName = "Cohesion Test [Storage] - Journal cycles: sector loss leaves a confirmed prefix across repeated restarts and reopens")]
    public void Recover_RandomSectorLoss_ShouldMatchOneCycle()
    {
        for (int seed = 1; seed <= 2000; seed++)
        {
            try { RunHistory(seed); }
            catch (Exception error)
            {
                // Any failure has to name the history that led to it.
                throw new ShouldAssertException($"journal history seed {seed}", error);
            }
        }
    }

    private static void RunHistory(int seed)
    {
        var random = new Random(seed);
        var cycle = new List<JournalRecord>();
        int confirmed = 0;
        long floor = 0;
        int equalSize = random.Next(1, 1100);
        byte[] image = [];
        for (int open = 0; open < 3; open++)
        {
            var point = new CrashPoint { SectorSeed = seed * 3 + open, CrashAtWrite = random.Next(1, 13) };
            using var file = new CrashSimulationStream(image, crashPoint: point);
            // Abandon on power loss. Closing would change the image being tested.
            var journal = StorageJournal.Create(file, leaveOpen: true);
            journal.LastLsn.ShouldBe(cycle.Count == 0 ? 0 : cycle[^1].Lsn);
            journal.RaiseLsnFloor(floor);
            JournalRecord? restarting = null;
            try
            {
                for (int step = 0; !point.HasCrashed; step++)
                {
                    if ((step == 0 && open > 0 && (seed + open) % 2 == 0) || random.Next(5) == 0)
                    {
                        // A real checkpoint has already made this prefix and its
                        // header floor durable before starting the new cycle.
                        journal.EnsureDurable(journal.LastLsn);
                        confirmed = cycle.Count;
                        floor = journal.LastLsn;
                        long[] active = [.. Enumerable.Range(1, random.Next(201)).Select(i => (long)i + seed)];
                        byte[] payload = new byte[active.Length * sizeof(long)];
                        for (int i = 0; i < active.Length; i++)
                        {
                            BinaryPrimitives.WriteInt64LittleEndian(payload.AsSpan(i * sizeof(long)), active[i]);
                        }
                        restarting = new JournalRecord(floor + 1, 0, JournalRecordType.Checkpoint, default, payload);
                        journal.Checkpoint(active).ShouldBe(floor + 1);
                        cycle.Clear();
                        cycle.Add(restarting.Value);
                        confirmed = 1;
                        restarting = null;
                        continue;
                    }

                    byte[] bytes = new byte[seed % 2 == 0 ? equalSize : random.Next(4000)];
                    random.NextBytes(bytes);
                    long sequence = open * 1000 + step + 1;
                    long next = journal.LastLsn + 1;
                    journal.AppendOperation(sequence, bytes).ShouldBe(next);
                    cycle.Add(new JournalRecord(next, sequence, JournalRecordType.Operation, default, bytes));
                    if (random.Next(3) == 0)
                    {
                        journal.EnsureDurable(next);
                        confirmed = cycle.Count;
                    }
                    else if (random.Next(2) == 0) { journal.Flush(); }
                }
            }
            catch (Exception error) when (point.HasCrashed &&
                (error is SimulatedPowerLossException || error.InnerException is SimulatedPowerLossException)) { }

            point.HasCrashed.ShouldBeTrue();
            image = file.CaptureDurable();
            using var reader = StorageJournal.Create(new MemoryStream(image));
            var actual = reader.ReadAll();
            if (restarting is { } first && (actual.Count == 0 || actual[0].Lsn == first.Lsn))
            {
                cycle.Clear();
                if (actual.Count != 0) { cycle.Add(first); }
                confirmed = cycle.Count;
            }
            actual.Count.ShouldBeInRange(confirmed, cycle.Count);
            for (int i = 0; i < actual.Count; i++)
            {
                var record = actual[i];
                var expected = cycle[i];
                (record.Lsn, record.Type, record.TransactionSequence).ShouldBe((expected.Lsn, expected.Type, expected.TransactionSequence));
                record.Payload.Span.SequenceEqual(expected.Payload.Span).ShouldBeTrue();
            }
            cycle.RemoveRange(actual.Count, cycle.Count - actual.Count);
            confirmed = cycle.Count;
        }
    }

    [Fact(DisplayName = "Cohesion Test [Storage] - Journal cycles: a record embedded in an old payload cannot extend a new cycle at any sector alignment")]
    public void ReadAll_OldPayloadAtEveryAlignment_ShouldRejectForeignCycles()
    {
        // The old operation starts at zero. Overwrite through the middle of its
        // payload with a checkpoint and an operation. A valid high-LSN commit
        // follows at exactly the new end, entirely inside the old payload.
        byte[] forgery = Frame(901, 0, 10000);
        forgery[25] = (byte)JournalRecordType.CommitTransaction;
        BinaryPrimitives.WriteInt64LittleEndian(forgery.AsSpan(17), 42);
        BinaryPrimitives.WriteUInt32LittleEndian(forgery.AsSpan(forgery.Length - 4), Crc32C.Compute(forgery.AsSpan(0, forgery.Length - 4)));
        for (int alignment = 0; alignment < 512; alignment++)
        {
            int end = 512 + alignment;
            byte[] old = new byte[end + forgery.Length + 4];
            forgery.CopyTo(old, end);
            WriteFrame(old, 901, 1);
            var point = new CrashPoint();
            using var file = new CrashSimulationStream(old, crashPoint: point);
            using var journal = StorageJournal.Create(file, leaveOpen: true);
            journal.Checkpoint([]);
            journal.AppendOperation(2, new byte[end - 76]);
            journal.EnsureDurable(3);
            point.CrashAtWrite = point.Writes + 1;
            SimulatedPowerLossException.ShouldBeThrownBy(() => journal.EnsureDurable(journal.AppendCommit(2)), $"alignment {alignment}");
            byte[] crash = file.CaptureDurable();
            crash.AsSpan(end, forgery.Length).SequenceEqual(forgery).ShouldBeTrue();
            using var reopened = StorageJournal.Create(new MemoryStream(crash));
            reopened.ReadSequential().Select(record => record.Lsn).ShouldBe([2L, 3L], $"alignment {alignment}");
        }
    }

    [Theory(DisplayName = "Cohesion Test [Storage] - Journal cycles: equal lengths cannot join a new prefix to a stale body and checksum")]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void Scan_SectorEndsAfterPrefix_ShouldCheckCycleChecksumAndLsn(int fault)
    {
        byte[] first = Frame(71, 504 - 38, 10);
        byte[] second = Frame(71, 16, 18);
        // A legal gap then a record with a decreasing or duplicate LSN, or
        // eight bytes from this cycle followed by a previous cycle's body.
        byte[] third = Frame(fault == 0 ? 99u : 71u, 16, fault == 0 ? 100 : fault == 1 ? 18 : 12);
        if (fault == 0)
        {
            first = Frame(71, 504 - 38 - second.Length, 10);
            second.AsSpan(0, 8).CopyTo(third);
            (first.Length + second.Length + 8).ShouldBe(512);
        }
        using var journal = StorageJournal.Create(new MemoryStream([.. first, .. second, .. third]));
        journal.LastLsn.ShouldBe(18);
        journal.ReadAll().Select(r => r.Lsn).ShouldBe([10L, 18L]);
        journal.ReadSequential().Select(r => r.Lsn).ShouldBe([10L, 18L]);
        journal.ReadRecoveryAnalysis(default, out _).LastLsn.ShouldBe(18);
    }

    private static byte[] Frame(uint cycle, int payload, long lsn)
    {
        var frame = new byte[38 + payload];
        WriteFrame(frame, cycle, lsn);
        return frame;
    }

    private static void WriteFrame(Span<byte> frame, uint cycle, long lsn)
    {
        BinaryPrimitives.WriteInt32LittleEndian(frame, frame.Length - 12);
        BinaryPrimitives.WriteUInt32LittleEndian(frame[4..], cycle);
        frame[8] = 6;
        BinaryPrimitives.WriteInt64LittleEndian(frame[9..], lsn);
        frame[25] = (byte)JournalRecordType.Operation;
        BinaryPrimitives.WriteUInt32LittleEndian(frame[^4..], Crc32C.Compute(frame[..^4]));
    }

    [Theory(DisplayName = "Cohesion Test [Storage] - Journal restart: a long checkpoint retires the first sector before any other sector")]
    [InlineData(59, false)]
    [InlineData(60, false)]
    [InlineData(200, true)]
    public void Checkpoint_FirstSector_ShouldBeDurableBeforeTheRest(int writers, bool direct)
    {
        var point = new CrashPoint { SectorSeed = 1 };
        using var file = new CrashSimulationStream(crashPoint: point);
        using var journal = StorageJournal.Create(file);
        journal.AppendOperation(1, new byte[4096]);
        journal.EnsureDurable(1);
        if (direct) { journal.MaximumBufferBytes = 64; }
        int before = point.Writes;
        journal.Checkpoint(new long[writers]);
        int size = 38 + writers * 8;
        string[] expected = size <= 512
            ? [$"stream Write 0 {size}", "stream Sync 0 0"]
            : ["stream Write 0 512", "stream Sync 0 0", $"stream Write 512 {size - 512}", "stream Sync 0 0"];
        point.Log.Skip(before).ShouldBe(expected);
        journal.DurableLsn.ShouldBe(2);
        journal.Length.ShouldBe(size);
    }
}
