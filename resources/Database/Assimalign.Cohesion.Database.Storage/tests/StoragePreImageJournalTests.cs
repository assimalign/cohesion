using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Storage.Tests.TestObjects;
using Assimalign.Cohesion.Database.Storage.Units;

namespace Assimalign.Cohesion.Database.Storage.Tests;

public sealed class StoragePreImageJournalTests
{
    [Fact(DisplayName = "Cohesion Test [Storage] - Cold, warm and spilled journal bytes match")]
    public void Commit_ChangingDenseAndSparsePages_ShouldMatchTheReferenceJournal()
    {
        // Arrange a checkpoint with a dense page and one containing short runs.
        using var storage = TornStorage.Create(consistencyChecks: true);
        PageId dense;
        PageId sparse;
        using (var setup = storage.BeginTransaction())
        {
            using (var first = storage.AllocatePageForWrite(setup, PageType.Index))
            {
                dense = first.Id;
                first.Page.AsBodySpan()[..7000].Fill(73);
                first.MarkDirty();
            }
            using (var second = storage.AllocatePageForWrite(setup, PageType.Index))
            {
                sparse = second.Id;
                second.Page.AsBodySpan()[^1] = 3;
                second.MarkDirty();
            }
            setup.Commit();
        }
        storage.Checkpoint();
        using var bytes = new MemoryStream();
        bytes.Write(storage.CaptureDurable().Journal.AsSpan(0, (int)storage.JournalLength));
        using var expected = StorageJournal.Create(bytes, leaveOpen: true);

        // Act in reverse page order. First-touch images follow that order, commit records
        // follow page ids. A warm page left unchanged contributes no delta.
        PageId added = default;
        for (int pass = 0; pass < 3; pass++)
        {
            if (pass == 2) { storage.PreImageBudget = 1; }
            using var bracket = storage.BeginTransaction();
            long sequence = bracket.Sequence;
            expected.AppendBegin(sequence);
            var bases = new List<(PageId Id, byte[] Page, long Lsn)>();
            Remember(sparse, storage.PageBytes(sparse));
            using (var handle = storage.OpenPageForWrite(bracket, sparse))
            {
                var body = handle.Page.AsBodySpan();
                body[11] = body[31] = body[67] = body[^1] = (byte)(100 + pass);
                handle.MarkDirty();
            }
            Remember(dense, storage.PageBytes(dense));
            using (var handle = storage.OpenPageForWrite(bracket, dense))
            {
                var body = handle.Page.AsBodySpan();
                if (pass == 1) { body[..7000].Clear(); }
                else { body.Slice(800, 57).Fill((byte)(8 + pass)); }
                handle.MarkDirty();
            }
            if (pass == 0)
            {
                using var handle = storage.AllocatePageForWrite(bracket, PageType.Index);
                added = handle.Id;
                var reclaimed = new byte[Page.Size];
                BinaryPrimitives.WriteInt64LittleEndian(reclaimed, (long)added);
                reclaimed[Page.TypeFieldOffset] = (byte)PageType.Reclaimed;
                Remember(added, reclaimed);
                handle.Page.AsBodySpan().Fill(237);
                handle.MarkDirty();
            }
            else
            {
                Remember(added, storage.PageBytes(added));
                storage.OpenPageForWrite(bracket, added).Dispose();
            }
            foreach (var (id, page, lsn) in bases.OrderBy(b => (long)b.Id))
            {
                AppendChange(expected, sequence, id, lsn, page, storage.PageBytes(id));
            }
            expected.AppendCommit(sequence);
            bracket.Commit();

            void Remember(PageId id, byte[] page)
            {
                long lsn = pass == 1
                    ? BinaryPrimitives.ReadInt64LittleEndian(page.AsSpan(Page.LsnFieldOffset))
                    : expected.AppendPageRecord(sequence, id, JournalRecordType.FullPageImage,
                        Encode(new byte[Page.Size], page), out _);
                bases.Add((id, page, lsn));
            }
        }

        // Assert all frames, including the base LSNs, ordering and checksums.
        expected.Flush();
        storage.JournalLength.ShouldBe(expected.Length);
        var actual = storage.CaptureDurable().Journal;
        actual.AsSpan(0, (int)storage.JournalLength).SequenceEqual(
            bytes.GetBuffer().AsSpan(0, (int)expected.Length)).ShouldBeTrue();
    }

    private static void AppendChange(StorageJournal journal, long sequence, PageId id, long lsn,
        byte[] before, byte[] current)
    {
        var runs = Encode(before, current);
        if (runs.Length == 0) { return; }
        var type = JournalRecordType.PageDelta;
        if (runs.Length > Page.Size / 2)
        {
            var image = Encode(new byte[Page.Size], current);
            if (image.Length <= runs.Length + 64)
            {
                type = JournalRecordType.CommittedPageImage;
                runs = image;
            }
        }
        var payload = new byte[8 + runs.Length];
        BinaryPrimitives.WriteInt64LittleEndian(payload, lsn);
        runs.CopyTo(payload, 8);
        journal.AppendPageRecord(sequence, id, type, payload, out _);
    }

    // Independent scalar copy of the journal encoding. Exclude LSN and checksum, round
    // the runs in the body out to 32-byte blocks and trim equal ends on either side.
    private static byte[] Encode(byte[] before, byte[] current)
    {
        using var bytes = new MemoryStream();
        using var writer = new BinaryWriter(bytes);
        WriteSegment(0, 8);
        WriteSegment(20, 32);
        int start = 32;
        for (int block = 32; block < Page.Size; block += 32)
        {
            if (before.AsSpan(block, 32).SequenceEqual(current.AsSpan(block, 32)))
            {
                WriteSegment(start, block);
                start = block + 32;
            }
        }
        WriteSegment(start, Page.Size);
        return bytes.ToArray();

        void WriteSegment(int first, int end)
        {
            while (first < end && before[first] == current[first]) { first++; }
            if (first == end) { return; }
            while (before[end - 1] == current[end - 1]) { end--; }
            writer.Write((ushort)first);
            writer.Write((ushort)(end - first));
            writer.Write(current, first, end - first);
        }
    }
}
