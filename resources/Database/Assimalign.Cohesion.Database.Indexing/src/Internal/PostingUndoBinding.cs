using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Indexing.Internal;

// Reopened handles over one physical tree share the same latch identity.
[DebuggerDisplay("PostingUndoBinding")]
[DebuggerTypeProxy(typeof(DebugView))]
internal sealed class PostingUndoBinding : RecordVersionIndex
{
    private readonly PostingIndex _index;

    internal PostingUndoBinding(PostingIndex index) => _index = index;

    public override bool Equals(object? obj) => obj is PostingUndoBinding other && ReferenceEquals(_index.Latch, other._index.Latch);
    public override int GetHashCode() => _index.Latch.GetHashCode();

    protected override ValueTask EraseCoreAsync(StorageTransaction transaction, ReadOnlyMemory<byte> key, ulong entryReference,
        TransactionSequence writer, CancellationToken cancellationToken)
        => _index.UndoAsync(transaction, PostingUndo.Decode(_index, key, entryReference, writer.Value, true), cancellationToken);

    protected override ValueTask ClearDeleterCoreAsync(StorageTransaction transaction, ReadOnlyMemory<byte> key, ulong entryReference,
        TransactionSequence writer, CancellationToken cancellationToken)
        => _index.UndoAsync(transaction, PostingUndo.Decode(_index, key, entryReference, writer.Value, false), cancellationToken);

    private sealed class DebugView
    {
        public DebugView(PostingUndoBinding value) { _ = value; }
    }
}
