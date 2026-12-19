using System;
using System.Buffers.Binary;
using System.Diagnostics;

using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Indexing;

/// <summary>
/// The owned identities changed by one document operation. Recording copies the
/// receipt into the transaction ledger for replay in reverse statement order.
/// </summary>
[DebuggerDisplay("PostingUndo")]
[DebuggerTypeProxy(typeof(DebugView))]
public sealed class PostingUndo
{
    private readonly PostingIndex _index;

    internal PostingUndo(PostingIndex index, ulong reference, ulong sequence, bool inserted, int documentLength, Entry[] entries)
    {
        _index = index;
        Reference = reference;
        Sequence = sequence;
        Inserted = inserted;
        DocumentLength = documentLength;
        Entries = entries;
    }

    internal StoragePageLatch Latch => _index.Latch;
    internal ulong Reference { get; }
    internal ulong Sequence { get; }
    internal bool Inserted { get; }
    internal int DocumentLength { get; }
    internal Entry[] Entries { get; }
    internal readonly record struct Entry(IndexKey Term, ulong Order, ulong Writer, ulong DeleteOrder);

    /// <summary>
    /// Enlists this document effect in the shared transaction ledger. Call inside the
    /// statement apply callback so its marker covers the posting and the record effects.
    /// </summary>
    /// <param name="ledger">The logical writer's record-space version store.</param>
    /// <exception cref="ArgumentNullException">The ledger is null.</exception>
    public void Record(RecordSpaceVersionStore ledger)
    {
        ArgumentNullException.ThrowIfNull(ledger);
        var key = Encode();
        if (Inserted) { ledger.RecordIndexEntryCreated(new(Sequence), _index.UndoBinding, key, Reference); }
        else { ledger.RecordIndexEntryTombstoned(new(Sequence), _index.UndoBinding, key, Reference); }
    }

    // The ledger already carries the writer, reference and operation. Slot
    // zero is the private document marker and participates even with no terms.
    private const int entryHeader = sizeof(ushort) + 3 * sizeof(ulong);

    private byte[] Encode()
    {
        int length = 2 * sizeof(int) + entryHeader * Entries.Length;
        foreach (var entry in Entries) { length = checked(length + entry.Term.Length); }
        var key = new byte[length];
        BinaryPrimitives.WriteInt32LittleEndian(key, DocumentLength);
        BinaryPrimitives.WriteInt32LittleEndian(key.AsSpan(4), Entries.Length);
        var remaining = key.AsSpan(8);
        foreach (var entry in Entries)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(remaining, checked((ushort)entry.Term.Length));
            BinaryPrimitives.WriteUInt64LittleEndian(remaining[2..], entry.Order);
            BinaryPrimitives.WriteUInt64LittleEndian(remaining[10..], entry.Writer);
            BinaryPrimitives.WriteUInt64LittleEndian(remaining[18..], entry.DeleteOrder);
            entry.Term.Encoded.Span.CopyTo(remaining[entryHeader..]);
            remaining = remaining[(entryHeader + entry.Term.Length)..];
        }
        return key;
    }

    internal static PostingUndo Decode(PostingIndex index, ReadOnlyMemory<byte> key, ulong reference, ulong sequence, bool inserted)
    {
        int length = BinaryPrimitives.ReadInt32LittleEndian(key.Span);
        var entries = new Entry[BinaryPrimitives.ReadInt32LittleEndian(key.Span[4..])];
        var remaining = key[8..];
        for (int i = 0; i < entries.Length; i++)
        {
            int size = BinaryPrimitives.ReadUInt16LittleEndian(remaining.Span);
            entries[i] = new Entry(new IndexKey(remaining.Slice(entryHeader, size)),
                BinaryPrimitives.ReadUInt64LittleEndian(remaining.Span[2..]),
                BinaryPrimitives.ReadUInt64LittleEndian(remaining.Span[10..]),
                BinaryPrimitives.ReadUInt64LittleEndian(remaining.Span[18..]));
            remaining = remaining[(entryHeader + size)..];
        }
        return new PostingUndo(index, reference, sequence, inserted, length, entries);
    }

    private sealed class DebugView
    {
        public DebugView(PostingUndo value) { _ = value; }
    }
}
