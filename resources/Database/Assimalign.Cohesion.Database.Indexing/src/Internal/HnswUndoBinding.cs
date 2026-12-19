using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Indexing.Internal;

// Reopened handles over one physical tree share the same latch identity.
[DebuggerDisplay("HnswUndoBinding")]
[DebuggerTypeProxy(typeof(DebugView))]
internal sealed class HnswUndoBinding : RecordVersionIndex
{
    private readonly HnswIndex _index;

    internal HnswUndoBinding(HnswIndex index) => _index = index;

    public override bool Equals(object? obj) => obj is HnswUndoBinding other && ReferenceEquals(_index.Latch, other._index.Latch);
    public override int GetHashCode() => _index.Latch.GetHashCode();

    protected override ValueTask EraseCoreAsync(StorageTransaction transaction, ReadOnlyMemory<byte> key, ulong entryReference,
        TransactionSequence writer, CancellationToken cancellationToken)
        => _index.UndoAsync(transaction, HnswUndo.Decode(_index, key, entryReference, writer.Value, true), cancellationToken);

    protected override ValueTask ClearDeleterCoreAsync(StorageTransaction transaction, ReadOnlyMemory<byte> key, ulong entryReference,
        TransactionSequence writer, CancellationToken cancellationToken)
        => _index.UndoAsync(transaction, HnswUndo.Decode(_index, key, entryReference, writer.Value, false), cancellationToken);

    private sealed class DebugView
    {
        public DebugView(HnswUndoBinding value) { _ = value; }
    }
}
