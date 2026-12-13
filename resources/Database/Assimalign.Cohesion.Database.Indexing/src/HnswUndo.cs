using System;
using System.Diagnostics;

using Assimalign.Cohesion.Database.Indexing.Internal;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Indexing;

/// <summary>
/// The element identity and stamps changed by one vector operation. The transaction owner retains
/// this receipt after statement commit and replays its receipts in reverse statement order.
/// </summary>
[DebuggerDisplay("HnswUndo")]
[DebuggerTypeProxy(typeof(DebugView))]
public sealed class HnswUndo
{
    private readonly HnswIndex _index;

    internal HnswUndo(HnswIndex index, ulong reference, ulong sequence, bool inserted, long element, ulong deleteOrdinal)
    {
        _index = index;
        Reference = reference;
        Sequence = sequence;
        Inserted = inserted;
        Element = element;
        DeleteOrdinal = deleteOrdinal;
    }

    internal StoragePageLatch Latch => _index.Latch;
    internal ulong Reference { get; }
    internal ulong Sequence { get; }
    internal bool Inserted { get; }
    internal long Element { get; }
    internal ulong DeleteOrdinal { get; }

    /// <summary>
    /// Enlists this graph mutation in the shared transaction ledger. Call inside the
    /// statement apply callback so its marker covers the graph and record effects.
    /// </summary>
    /// <param name="ledger">The logical writer's record-space version store.</param>
    /// <exception cref="ArgumentNullException">The ledger is null.</exception>
    public void Record(RecordSpaceVersionStore ledger)
    {
        ArgumentNullException.ThrowIfNull(ledger);
        var binding = new HnswUndoBinding(_index, this);
        if (Inserted) { ledger.RecordIndexEntryCreated(new(Sequence), binding, default, Reference); }
        else { ledger.RecordIndexEntryTombstoned(new(Sequence), binding, default, Reference); }
    }

    private sealed class DebugView
    {
        public DebugView(HnswUndo value) { _ = value; }
    }
}
