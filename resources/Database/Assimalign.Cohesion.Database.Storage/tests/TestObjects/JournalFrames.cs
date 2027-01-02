using System;
using System.Buffers.Binary;
using System.IO;

namespace Assimalign.Cohesion.Database.Storage.Tests.TestObjects;

/// <summary>
/// Reads the journal records a write to a journal file carries, off the bytes on the wire, so a
/// fault-injecting medium can fail the write that carries a given record (#1252). Since #1252 an
/// append writes nothing: the append buffer drains whole frames, in one write, at a commit, a
/// reader, the write-ahead gate, a checkpoint, a full buffer and a close, so the write that
/// loses a record is the drain that carries it, wherever that happens.
/// </summary>
/// <remarks>
/// The layout is the journal's frame (Storage DESIGN, "The journal"):
/// <c>[int32 bodyLength][uint32 piece number][body][uint32 CRC-32C(prefix, body)]</c>, little-endian, the body
/// starting <c>[byte version][long lsn][long transactionSequence][byte type]</c>. A write that does
/// not start with a whole frame is not a drain and carries no record.
/// </remarks>
public static class JournalFrames
{
    internal const int PieceHeader = 512;
    internal const uint PieceMark = 0x374c4157;
    private const int prefixSize = sizeof(int) + sizeof(int);
    private const int typeOffset = 1 + sizeof(long) + sizeof(long);
    private const int checksumSize = sizeof(uint);

    /// <summary>
    /// Counts complete, verified frames in a captured file, excluding spare capacity.
    /// </summary>
    /// <param name="image">The captured journal bytes.</param>
    /// <returns>The number of bytes recovered from the last checkpoint.</returns>
    public static long UsedLength(byte[] image)
    {
        using var journal = StorageJournal.Create(new MemoryStream(image));
        return journal.Length;
    }

    // The engine fence tests take a prefix of a single physical piece. Even
    // frames before the redo point occupy bytes until the piece is reused.
    internal static int PhysicalEnd(byte[] image)
    {
        using var journal = StorageJournal.Create(new MemoryStream(image));
        long last = journal.LastLsn;
        if (last == 0) { return 0; }
        int offset = PieceHeader + BinaryPrimitives.ReadInt32LittleEndian(image.AsSpan(20));
        while (offset < image.Length)
        {
            var frame = image.AsSpan(offset);
            offset = checked(offset + prefixSize + BinaryPrimitives.ReadInt32LittleEndian(frame) + checksumSize);
            if (BinaryPrimitives.ReadInt64LittleEndian(frame[(prefixSize + 1)..]) == last) { return offset; }
        }
        throw new InvalidDataException("Expected the complete test journal in the first piece.");
    }

    /// <summary>Fills the append buffer so the next record must first drain it.</summary>
    /// <param name="journal">The journal whose append buffer to fill.</param>
    /// <remarks>
    /// Uses the public journal surface, so engine tests need no additional internals grant. The
    /// 1 MiB capacity and frame overhead are pinned by the storage helper test; engine tests also
    /// require COMMIT not to receive an LSN when the next write fails.
    /// </remarks>
    public static void FillAppendBuffer(StorageJournal journal)
    {
        journal.Flush();
        const int capacity = 1024 * 1024;
        const int bodyHeaderSize = typeOffset + 1 + sizeof(long);
        journal.AppendOperation(0, new byte[capacity - prefixSize - bodyHeaderSize - checksumSize]);
    }

    /// <summary>
    /// Gets whether <paramref name="written"/>, the bytes of one write to a journal file, carries a
    /// record of <paramref name="type"/>.
    /// </summary>
    /// <param name="written">The bytes of the write.</param>
    /// <param name="type">The record type to look for.</param>
    /// <returns>True when a whole frame in the write is a record of that type.</returns>
    public static bool Carries(ReadOnlySpan<byte> written, JournalRecordType type)
    {
        if (written.Length >= PieceHeader && BinaryPrimitives.ReadUInt32LittleEndian(written) == PieceMark)
        {
            if (written.Length == PieceHeader) { return false; }
            // A complete file, as opposed to one frame write.
            using var journal = StorageJournal.Create(new MemoryStream(written.ToArray()));
            foreach (var record in journal.ReadSequential())
            {
                if (record.Type == type) { return true; }
            }
            return false;
        }
        int offset = 0;
        while (written.Length - offset >= prefixSize + typeOffset + 1)
        {
            int bodyLength = BinaryPrimitives.ReadInt32LittleEndian(written[offset..]);
            if (!written.Slice(offset + sizeof(int), sizeof(uint)).SequenceEqual(written.Slice(sizeof(int), sizeof(uint)))
                || written[offset + prefixSize] != 7 || bodyLength < typeOffset + 1 + sizeof(long) || bodyLength > written.Length - offset - prefixSize - checksumSize)
            {
                return false;
            }

            if (written[offset + prefixSize + typeOffset] == (byte)type)
            {
                return true;
            }

            offset += prefixSize + bodyLength + checksumSize;
        }

        return false;
    }
}
