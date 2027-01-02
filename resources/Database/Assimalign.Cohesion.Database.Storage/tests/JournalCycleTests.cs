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
    private const int header = StorageJournalPieces.HeaderSize;
    private const int size = StorageJournalPieces.Size;
    private const int capacity = StorageJournalPieces.Capacity;

    [Fact(DisplayName = "Cohesion Test [Storage] - Journal pieces: identical first appends and next pieces pick independent numbers with full-frame checksums")]
    public void Append_IdenticalHistories_ShouldChooseFreshNumbers()
    {
        var initial = new HashSet<uint>();
        var following = new HashSet<uint>();
        for (int i = 0; i < 12; i++)
        {
            using var file = new CrashSimulationStream();
            using var journal = StorageJournal.Create(file);
            journal.EnsureDurable(journal.AppendCommit(1));
            uint first = Check(file.CaptureDurable(), 0, 0);
            initial.Add(first);
            journal.AppendOperation(1, new byte[capacity - 76]);
            journal.Checkpoint([]);
            following.Add(Check(file.CaptureDurable(), 1, first));
        }
        initial.Count.ShouldBeGreaterThan(1);
        following.Count.ShouldBeGreaterThan(1);

        static uint Check(byte[] image, int ordinal, uint previous)
        {
            var piece = image.AsSpan(ordinal * size, header);
            BinaryPrimitives.ReadUInt32LittleEndian(piece).ShouldBe(StorageJournalPieces.Mark);
            BinaryPrimitives.ReadInt64LittleEndian(piece[4..]).ShouldBe(ordinal);
            BinaryPrimitives.ReadUInt32LittleEndian(piece[16..]).ShouldBe(previous);
            piece.Slice(32, 24).Clear();
            BinaryPrimitives.ReadUInt32LittleEndian(piece[^4..]).ShouldBe(Crc32C.Compute(piece[..^4]));
            var frame = image.AsSpan(ordinal * size + header, 38);
            BinaryPrimitives.ReadInt32LittleEndian(frame).ShouldBe(26);
            frame[8].ShouldBe((byte)7);
            BinaryPrimitives.ReadUInt32LittleEndian(frame[^4..]).ShouldBe(Crc32C.Compute(frame[..^4]));
            uint number = BinaryPrimitives.ReadUInt32LittleEndian(frame[4..]);
            number.ShouldBe(BinaryPrimitives.ReadUInt32LittleEndian(piece[12..]));
            return number;
        }
    }

    [Fact(DisplayName = "Cohesion Test [Storage] - Journal pieces: both positional readers reject a valid frame from another cycle")]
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
        var frame = image.AsSpan(header + (int)location.Offset, location.Length);
        frame[4] ^= 1;
        BinaryPrimitives.WriteUInt32LittleEndian(frame[^4..], Crc32C.Compute(frame[..^4]));
        file.Write(frame, header + location.Offset);
        Should.Throw<StorageCorruptionException>(() => journal.ReadRecoveryPageRecords(offsets, 0, 1).Single());
        Should.Throw<StorageCorruptionException>(() => journal.ReadPageRecord(location, new byte[3]));
    }

    [Fact(DisplayName = "Cohesion Test [Storage] - Reused journal pieces: valid old records at every byte alignment stop at the new end")]
    public void ReadAll_AlignedOldFrames_ShouldStopAtEveryNewEnd()
    {
        for (int alignment = 0; alignment < 512; alignment++)
        {
            int payload = 512 + alignment - 76;
            byte[] old = RecycledImage(410);
            Frame(410, 0, 1).CopyTo(old, header);
            Frame(410, payload, 2).CopyTo(old, header + 38);
            Frame(410, payload, 3).CopyTo(old, header + 76 + payload);
            using var file = new CrashSimulationStream(old);
            using var journal = StorageJournal.Create(file);
            journal.EnsureInitialized(redoOffset: capacity);
            journal.Checkpoint([]);
            journal.EnsureDurable(journal.AppendOperation(9, new byte[payload]));
            byte[] crash = file.CaptureDurable();
            int end = header + (int)journal.Length;
            (end % 512).ShouldBe(alignment);
            crash.AsSpan(end, payload + 38).SequenceEqual(old.AsSpan(end, payload + 38)).ShouldBeTrue();
            JournalImage.Records(crash).Select(r => r.Lsn).ShouldBe([5L, 6L], $"alignment {alignment}");
        }
    }

    private static byte[] RecycledImage(uint number)
    {
        var bytes = new byte[2 * size];
        Header(bytes, 0, number, 0);
        Header(bytes.AsSpan(size), 1, 172, number);
        WriteFrame(bytes.AsSpan(size + header), 172, 4);
        return bytes;
    }

    private static void Header(Span<byte> bytes, long ordinal, uint number, uint previous)
    {
        bytes = bytes[..header];
        bytes.Clear();
        BinaryPrimitives.WriteUInt32LittleEndian(bytes, StorageJournalPieces.Mark);
        BinaryPrimitives.WriteInt64LittleEndian(bytes[4..], ordinal);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes[12..], number);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes[16..], previous);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes[^4..], Crc32C.Compute(bytes[..^4]));
    }

    [Fact(DisplayName = "Cohesion Test [Storage] - Journal pieces: sector loss leaves a confirmed prefix across repeated checkpoints and reopens")]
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
        var records = new List<JournalRecord>();
        int confirmed = 0;
        long start = 0;
        int equalSize = random.Next(1, 1100);
        byte[] image = [];
        for (int open = 0; open < 3; open++)
        {
            var point = new CrashPoint { SectorSeed = seed * 3 + open, CrashAtWrite = random.Next(1, 16) };
            using var file = new CrashSimulationStream(image, crashPoint: point);
            // The model's start is the data slot. Abandon the live journal on
            // power loss so disposal cannot alter its crash image.
            var journal = StorageJournal.Create(file, leaveOpen: true);
            journal.EnsureInitialized(redoOffset: start);
            journal.LastLsn.ShouldBe(records.Count == 0 ? 0 : records[^1].Lsn);
            (int Index, long Offset)? pending = null;
            try
            {
                while (!point.HasCrashed)
                {
                    if (pending is { } checkpoint && random.Next(2) == 0)
                    {
                        journal.EnsureDurable(journal.LastLsn);
                        records.RemoveRange(0, checkpoint.Index);
                        confirmed = records.Count;
                        start = checkpoint.Offset;
                        journal.EndCheckpoint(start);
                        pending = null;
                        continue;
                    }
                    if (pending is null && random.Next(4) == 0)
                    {
                        long[] active = [.. Enumerable.Range(1, random.Next(201)).Select(i => (long)i + seed)];
                        byte[] payload = new byte[active.Length * sizeof(long)];
                        for (int i = 0; i < active.Length; i++)
                        {
                            BinaryPrimitives.WriteInt64LittleEndian(payload.AsSpan(i * sizeof(long)), active[i]);
                        }
                        var begin = journal.BeginCheckpoint(active);
                        pending = (records.Count, begin.Offset);
                        records.Add(new JournalRecord(begin.Lsn, 0, JournalRecordType.Checkpoint, default, payload));
                        continue;
                    }

                    int length = seed % 2 == 0 ? equalSize : random.Next(4000);
                    if (random.Next(40) == 0)
                    {
                        // Include ends exactly on a boundary and prefixes
                        // split at each of their eight bytes.
                        int n = (int)((start + journal.Length) % capacity);
                        length = capacity - n - 38 - random.Next(9);
                        if (length < 0) { length += capacity; }
                    }
                    byte[] bytes = new byte[length];
                    random.NextBytes(bytes);
                    long sequence = open * 1000 + records.Count + 1;
                    long next = journal.LastLsn + 1;
                    journal.AppendOperation(sequence, bytes).ShouldBe(next);
                    records.Add(new JournalRecord(next, sequence, JournalRecordType.Operation, default, bytes));
                    if (random.Next(3) == 0)
                    {
                        journal.EnsureDurable(next);
                        confirmed = records.Count;
                    }
                    else if (random.Next(2) == 0) { journal.Flush(); }
                }
            }
            catch (Exception error) when (point.HasCrashed &&
                (error is SimulatedPowerLossException || error.InnerException is SimulatedPowerLossException)) { }

            point.HasCrashed.ShouldBeTrue();
            image = file.CaptureDurable();
            using var reader = StorageJournal.Create(new MemoryStream(image));
            reader.EnsureInitialized(redoOffset: start);
            var actual = reader.ReadAll();
            actual.Count.ShouldBeInRange(confirmed, records.Count);
            for (int i = 0; i < actual.Count; i++)
            {
                var record = actual[i];
                var expected = records[i];
                (record.Lsn, record.Type, record.TransactionSequence).ShouldBe((expected.Lsn, expected.Type, expected.TransactionSequence));
                record.Payload.Span.SequenceEqual(expected.Payload.Span).ShouldBeTrue();
            }
            records.RemoveRange(actual.Count, records.Count - actual.Count);
            confirmed = records.Count;
        }
    }

    [Fact(DisplayName = "Cohesion Test [Storage] - Journal pieces: a record embedded in an old payload cannot extend a new cycle at any sector alignment")]
    public void ReadAll_OldPayloadAtEveryAlignment_ShouldRejectForeignCycles()
    {
        // The old operation starts in slot zero. Overwrite through the middle of its
        // payload with a checkpoint and an operation. A valid high-LSN commit
        // follows at exactly the new end, entirely inside the old payload.
        byte[] forgery = Frame(901, 0, 10000);
        forgery[25] = (byte)JournalRecordType.CommitTransaction;
        BinaryPrimitives.WriteInt64LittleEndian(forgery.AsSpan(17), 42);
        BinaryPrimitives.WriteUInt32LittleEndian(forgery.AsSpan(forgery.Length - 4), Crc32C.Compute(forgery.AsSpan(0, forgery.Length - 4)));
        for (int alignment = 0; alignment < 512; alignment++)
        {
            int end = 512 + alignment;
            byte[] old = RecycledImage(901);
            forgery.CopyTo(old, header + end);
            Header(old.AsSpan(header + 2048), 3, 901, 172);
            WriteFrame(old.AsSpan(header, capacity), 901, 1);
            var point = new CrashPoint();
            using var file = new CrashSimulationStream(old, crashPoint: point);
            using var journal = StorageJournal.Create(file, leaveOpen: true);
            journal.EnsureInitialized(redoOffset: capacity);
            journal.Checkpoint([]);
            journal.AppendOperation(2, new byte[end - 76]);
            journal.EnsureDurable(6);
            point.CrashAtWrite = point.Writes + 1;
            SimulatedPowerLossException.ShouldBeThrownBy(() => journal.EnsureDurable(journal.AppendCommit(2)), $"alignment {alignment}");
            byte[] crash = file.CaptureDurable();
            crash.AsSpan(header + end, forgery.Length).SequenceEqual(forgery).ShouldBeTrue();
            using var reopened = StorageJournal.Create(new MemoryStream(crash));
            reopened.ReadSequential().Select(record => record.Lsn).ShouldBe([5L, 6L], $"alignment {alignment}");
        }
    }

    [Theory(DisplayName = "Cohesion Test [Storage] - Journal pieces: equal lengths cannot join a new prefix to a stale body and checksum")]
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
        byte[] bytes = [.. new byte[header], .. first, .. second, .. third];
        Header(bytes, 0, 71, 0);
        using var journal = StorageJournal.Create(new MemoryStream(bytes));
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
        frame[8] = 7;
        BinaryPrimitives.WriteInt64LittleEndian(frame[9..], lsn);
        frame[25] = (byte)JournalRecordType.Operation;
        BinaryPrimitives.WriteUInt32LittleEndian(frame[^4..], Crc32C.Compute(frame[..^4]));
    }

    [Theory(DisplayName = "Cohesion Test [Storage] - Checkpoint append: a long and a short frame enter a full buffer without a write")]
    [InlineData(59, false)]
    [InlineData(60, false)]
    [InlineData(200, true)]
    public void Checkpoint_FullBuffer_ShouldOnlyWaitAtTheForce(int writers, bool tiny)
    {
        var point = new CrashPoint { SectorSeed = 1 };
        using var file = new CrashSimulationStream(crashPoint: point);
        using var journal = StorageJournal.Create(file);
        int limit = tiny ? 64 : 4096;
        journal.MaximumBufferBytes = limit;
        journal.AppendOperation(1, new byte[limit - 38]);
        int length = 38 + writers * 8;
        var begin = journal.BeginCheckpoint(new long[writers]);
        point.Log.ShouldBeEmpty();
        journal.BytesSinceBegin.ShouldBe(0);
        journal.BytesSinceCheckpoint.ShouldBe(limit + length);
        journal.EnsureDurable(begin.Lsn);
        point.Log.ShouldBe(["stream Write 0 512", "stream Write 512 65024",
            $"stream Write 512 {limit}", $"stream Write {512 + limit} {length}", "stream Sync 0 0"]);
        journal.DurableLsn.ShouldBe(2);
        journal.Length.ShouldBe(length + limit);
        journal.AppendCommit(2);
        journal.EndCheckpoint(begin.Offset);
        journal.Length.ShouldBe(length + 38);
        journal.BytesSinceCheckpoint.ShouldBe(38);
        journal.BytesSinceBegin.ShouldBe(38);
    }

    [Theory(DisplayName = "Cohesion Test [Storage] - Journal pieces: a broken link discards a split frame and every later record")]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void ReadSequential_InterruptedPieceChain_ShouldStopAtThePreviousCompleteFrame(int fault)
    {
        using var file = new CrashSimulationStream();
        using var journal = StorageJournal.Create(file);
        journal.AppendOperation(1, new byte[capacity - 42]);
        journal.AppendOperation(2, new byte[capacity]);
        journal.EnsureDurable(journal.AppendCommit(3));
        byte[] bytes = file.CaptureDurable();
        JournalImage.Records(bytes).Select(record => record.Lsn).ShouldBe([1L, 2L, 3L]);
        var piece = bytes.AsSpan(size, header);
        piece[fault switch { 0 => 0, 1 => 4, 2 => 16, _ => 508 }] ^= 1;
        if (fault != 3) { BinaryPrimitives.WriteUInt32LittleEndian(piece[^4..], Crc32C.Compute(piece[..^4])); }
        using var reopened = StorageJournal.Create(new MemoryStream(bytes));
        reopened.EnsureInitialized(redoOffset: 0);
        reopened.ReadSequential().Single().Lsn.ShouldBe(1);
    }

    [Fact(DisplayName = "Cohesion Test [Storage] - Journal recovery: ignore an unpublished writer list and retain the durable starting record")]
    public void GetRecoverySummary_InterruptedCheckpoint_ShouldReadOnlyTheFirstList()
    {
        using var file = new CrashSimulationStream();
        using var journal = StorageJournal.Create(file);
        journal.AppendCommit(1);
        journal.Checkpoint([4, 8]);
        journal.AppendBegin(12);
        journal.EnsureDurable(journal.BeginCheckpoint([16, 20]).Lsn);
        using var opened = StorageJournal.Create(new MemoryStream(file.CaptureDurable()));
        opened.EnsureInitialized(redoOffset: journal.RedoOffset);
        opened.ReadRecoveryAnalysis(default, out _).CheckpointLsn.ShouldBe(2);
        opened.ReadSequential().Select(record => record.Lsn).ShouldBe([2L, 3L, 4L]);
        opened.GetRecoverySummary().Sequences.Order().ShouldBe([4L, 8L, 12L]);
    }
}
