using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Assimalign.Cohesion.Database.Storage.Tests.TestObjects;

/// <summary>
/// Reads and edits the bytes of a journal the way a crash or a damaged medium would leave them:
/// the frames it holds, a copy cut at a byte, a copy without one frame (#1253).
/// </summary>
internal static class JournalImage
{
    /// <summary>
    /// The frames of a journal, in order, up to the first that does not frame.
    /// </summary>
    internal static List<Frame> Frames(byte[] journal)
    {
        var frames = new List<Frame>();
        using var reader = StorageJournal.Create(new MemoryStream(journal));
        var records = reader.ReadAll();
        var pieces = new Dictionary<long, int>();
        const int header = Internal.StorageJournalPieces.HeaderSize;
        const int capacity = Internal.StorageJournalPieces.Capacity;
        for (int slot = 0; slot + header <= journal.Length; slot += Internal.StorageJournalPieces.Size)
        {
            if (BinaryPrimitives.ReadUInt32LittleEndian(journal.AsSpan(slot)) == Internal.StorageJournalPieces.Mark)
            {
                pieces[BinaryPrimitives.ReadInt64LittleEndian(journal.AsSpan(slot + 4))] = slot;
            }
        }
        long offset = reader.RedoOffset;
        foreach (var record in records)
        {
            int physical = pieces[offset / capacity] + header + (int)(offset % capacity);
            int length = StorageJournal.RecoveryFrameOverhead + record.Payload.Length;
            frames.Add(new Frame(physical, length, record.Type, record.Lsn, (long)record.PageId));
            offset += length;
        }

        return frames;
    }

    /// <summary>
    /// A copy of the journal without the frame at <paramref name="frame"/>: the frames around it
    /// still verify, so the gap is invisible to the read scan.
    /// </summary>
    internal static byte[] Without(byte[] journal, Frame frame)
        => [.. journal.AsSpan(0, frame.Offset), .. journal.AsSpan(frame.Offset + frame.Length)];

    /// <summary>
    /// The records a journal holds, decoded.
    /// </summary>
    internal static IReadOnlyList<JournalRecord> Records(byte[] journal)
        => StorageJournal.Create(new MemoryStream(journal)).ReadAll();

    /// <summary>
    /// The page records of a journal for one page, in order.
    /// </summary>
    internal static List<JournalRecord> PageRecords(byte[] journal, long pageId)
        => [.. Records(journal).Where(record => (long)record.PageId == pageId && Internal.StorageRecovery.IsPageRecord(record.Type))];

    /// <summary>
    /// A journal frame: where it lies, its record type, LSN and page.
    /// </summary>
    internal readonly record struct Frame(int Offset, int Length, JournalRecordType Type, long Lsn, long PageId);
}
