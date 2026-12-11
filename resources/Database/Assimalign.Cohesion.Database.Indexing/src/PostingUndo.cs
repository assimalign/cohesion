using System;
using System.Diagnostics;

using Assimalign.Cohesion.Database.Indexing.Internal;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Indexing;

/// <summary>
/// The owned identities changed by one document operation. The transaction owner retains
/// this receipt after statement commit and replays its receipts in reverse statement order.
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
        var binding = new PostingUndoBinding(_index, this);
        if (Inserted) { ledger.RecordIndexEntryCreated(new(Sequence), binding, default, Reference); }
        else { ledger.RecordIndexEntryTombstoned(new(Sequence), binding, default, Reference); }
    }

    private sealed class DebugView
    {
        public DebugView(PostingUndo value) { _ = value; }
    }
}
