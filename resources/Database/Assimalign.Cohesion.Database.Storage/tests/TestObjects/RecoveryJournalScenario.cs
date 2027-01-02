using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;

using Assimalign.Cohesion.Database.Storage.Internal;
using Assimalign.Cohesion.Database.Storage.Units;

namespace Assimalign.Cohesion.Database.Storage.Tests.TestObjects;

internal static class RecoveryJournalScenario
{
    internal static byte[] Create(int seed, int replayMode = 0, bool ordered = false)
    {
        var random = new Random(seed);
        var records = new List<JournalRecord>();
        long lsn = 0;
        void Add(long sequence, JournalRecordType type, long pageId = 0)
        {
            // Gaps exercise raised floors. Leave a number for each optional spacer.
            lsn += !ordered && random.Next(5) == 0 ? random.Next(1, 12) : 1;
            if (replayMode == 1) { lsn++; }
            records.Add(new JournalRecord(lsn, sequence, type, (PageId)pageId, default));
        }

        for (int pageId = 0; pageId <= 9; pageId++)
        {
            Add(20, JournalRecordType.FullPageImage, pageId);
        }
        Add(1, JournalRecordType.BeginTransaction);
        Add(1, JournalRecordType.PageDelta, 1);
        Add(2, JournalRecordType.FullPageImage, 1);
        Add(1, JournalRecordType.CommitTransaction);
        Add(2, JournalRecordType.RollbackTransaction);
        Add(3, JournalRecordType.PageDelta, 1);
        Add(3, JournalRecordType.CommittedPageImage, 2);
        Add(3, JournalRecordType.RollbackTransaction);
        Add(4, JournalRecordType.PageDelta, 1);
        Add(4, JournalRecordType.CommitTransaction);
        Add(3, JournalRecordType.BeginTransaction);
        Add(3, JournalRecordType.CommitTransaction);
        Add(0, JournalRecordType.Checkpoint);

        for (int iteration = 0; iteration < 160; iteration++)
        {
            long sequence = random.Next(1, 12);
            var type = random.Next(9) switch
            {
                0 => JournalRecordType.BeginTransaction,
                1 => JournalRecordType.CommitTransaction,
                2 => JournalRecordType.RollbackTransaction,
                3 => JournalRecordType.Checkpoint,
                4 => JournalRecordType.Operation,
                5 => JournalRecordType.FullPageImage,
                6 => JournalRecordType.CommittedPageImage,
                _ => JournalRecordType.PageDelta,
            };
            Add(sequence, type, StorageRecovery.IsPageRecord(type) ? random.Next(0, 10) : 0);
        }
        if (ordered)
        {
            // Make every change applicable. Keep the final uncommitted image and the
            // earlier rollbacks, including sequences committed after their rollback.
            for (int sequence = 1; sequence <= 11; sequence++) { Add(sequence, JournalRecordType.CommitTransaction); }
        }
        // This uncommitted FPI follows committed changes on the shared page in every seed.
        Add(21, JournalRecordType.FullPageImage, 1);
        if (replayMode == 2)
        {
            // A contiguous page-one run exceeds 256 KiB without an inter-frame gap,
            // so coalescing must split on its span limit rather than its 4 KiB gap rule.
            for (int index = 0; index < 6000; index++) { Add(30, JournalRecordType.PageDelta, 1); }
            Add(30, JournalRecordType.CommitTransaction);
        }

        var committed = records.Where(record => record.Type == JournalRecordType.CommitTransaction)
            .Select(record => record.TransactionSequence).ToHashSet();
        var pages = new Dictionary<long, byte[]>();
        using var encoded = new MemoryStream();
        var frames = new List<(long Start, long End, uint Checksum)>();
        void Write(byte[] frame)
        {
            frames.Add((encoded.Length, encoded.Length + frame.Length, BinaryPrimitives.ReadUInt32LittleEndian(frame.AsSpan(frame.Length - sizeof(uint)))));
            encoded.Write(frame);
        }
        foreach (var record in records)
        {
            byte[] payload = [];
            long pageId = (long)record.PageId;
            if (StorageRecovery.IsPageRecord(record.Type))
            {
                pages.TryGetValue(pageId, out var previous);
                previous ??= new byte[Page.Size];
                var next = (byte[])previous.Clone();
                next[Page.HeaderSize + random.Next(64)] = (byte)random.Next(256);
                BinaryPrimitives.WriteInt64LittleEndian(next, pageId);
                next[Page.TypeFieldOffset] = (byte)PageType.Data;
                payload = new byte[PageImageCodec.MaximumPayloadLength];
                int length;
                if (record.Type == JournalRecordType.FullPageImage)
                {
                    length = PageImageCodec.EncodeImage(next, payload);
                }
                else
                {
                    BinaryPrimitives.WriteInt64LittleEndian(payload,
                        BinaryPrimitives.ReadInt64LittleEndian(previous.AsSpan(Page.LsnFieldOffset)));
                    length = PageImageCodec.BaseLsnSize + (record.Type == JournalRecordType.PageDelta
                        ? PageImageCodec.EncodeRuns(previous, next, payload.AsSpan(PageImageCodec.BaseLsnSize))
                        : PageImageCodec.EncodeImage(next, payload.AsSpan(PageImageCodec.BaseLsnSize)));
                }
                Array.Resize(ref payload, length);
                if (record.Type == JournalRecordType.FullPageImage || committed.Contains(record.TransactionSequence))
                {
                    BinaryPrimitives.WriteInt64LittleEndian(next.AsSpan(Page.LsnFieldOffset), record.Lsn);
                    pages[pageId] = next;
                }
            }
            else if (record.Type == JournalRecordType.Checkpoint)
            {
                payload = new byte[2 * sizeof(long)];
                BinaryPrimitives.WriteInt64LittleEndian(payload, 12);
                BinaryPrimitives.WriteInt64LittleEndian(payload.AsSpan(sizeof(long)), 20);
            }

            byte[] frame = new byte[38 + payload.Length];
            BinaryPrimitives.WriteInt32LittleEndian(frame, 26 + payload.Length);
            BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(4), seed);
            var body = frame.AsSpan(8, 26 + payload.Length);
            body[0] = StorageRecoveryJournal.currentVersion;
            BinaryPrimitives.WriteInt64LittleEndian(body[1..], record.Lsn);
            BinaryPrimitives.WriteInt64LittleEndian(body[9..], record.TransactionSequence);
            body[17] = (byte)record.Type;
            BinaryPrimitives.WriteInt64LittleEndian(body[18..], pageId);
            payload.CopyTo(body[26..]);
            BinaryPrimitives.WriteUInt32LittleEndian(frame.AsSpan(frame.Length - sizeof(uint)), Crc32C.Compute(frame.AsSpan(0, frame.Length - sizeof(uint))));
            Write(frame);
            if (replayMode == 1)
            {
                // More than 4 KiB between relevant frames forces exact single-frame reads.
                byte[] gap = new byte[5038];
                BinaryPrimitives.WriteInt32LittleEndian(gap, gap.Length - 12);
                BinaryPrimitives.WriteInt32LittleEndian(gap.AsSpan(4), seed);
                frame.AsSpan(8, 26).CopyTo(gap.AsSpan(8));
                BinaryPrimitives.WriteInt64LittleEndian(gap.AsSpan(9), record.Lsn + 1);
                gap[25] = (byte)JournalRecordType.Operation;
                BinaryPrimitives.WriteInt64LittleEndian(gap.AsSpan(26), 0);
                BinaryPrimitives.WriteUInt32LittleEndian(gap.AsSpan(gap.Length - 4), Crc32C.Compute(gap.AsSpan(0, gap.Length - 4)));
                Write(gap);
            }
        }
        // Keep the model's frame encoding independent of the journal writer.
        using var file = new MemoryStream();
        ReadOnlySpan<byte> stream = encoded.ToArray();
        int ordinal = 0;
        while (!stream.IsEmpty)
        {
            var header = new byte[StorageJournalPieces.HeaderSize];
            BinaryPrimitives.WriteUInt32LittleEndian(header, StorageJournalPieces.Mark);
            BinaryPrimitives.WriteInt64LittleEndian(header.AsSpan(4), ordinal);
            BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(12), seed);
            if (ordinal > 0)
            {
                BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(16), seed);
                // A frame that crosses the boundary names its rest and its checksum here.
                long boundary = (long)ordinal * StorageJournalPieces.Capacity;
                var crossing = frames.Find(frame => frame.Start < boundary && frame.End > boundary);
                if (crossing.End != 0)
                {
                    BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(20), (int)Math.Min(StorageJournalPieces.Capacity, crossing.End - boundary));
                    BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(24), crossing.Checksum);
                }
            }
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(508), Crc32C.Compute(header.AsSpan(0, 508)));
            file.Write(header);
            int length = Math.Min(StorageJournalPieces.Capacity, stream.Length);
            file.Write(stream[..length]);
            stream = stream[length..];
            ordinal++;
        }
        return file.ToArray();
    }
}
