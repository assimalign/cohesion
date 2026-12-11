using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Indexing.Internal;

// One effect is a whole document operation. The receipt owns its key vector and
// exact incarnation stamps, so the ledger only needs to retain the binding.
[DebuggerDisplay("PostingUndoBinding")]
[DebuggerTypeProxy(typeof(DebugView))]
internal sealed class PostingUndoBinding : RecordVersionIndex
{
    private readonly PostingIndex _index;
    private readonly PostingUndo _receipt;

    internal PostingUndoBinding(PostingIndex index, PostingUndo receipt)
    {
        _index = index;
        _receipt = receipt;
    }

    public override bool Equals(object? obj) => obj is PostingUndoBinding other && ReferenceEquals(_receipt, other._receipt);
    public override int GetHashCode() => _receipt.GetHashCode();

    protected override ValueTask EraseCoreAsync(StorageTransaction transaction, ReadOnlyMemory<byte> key, ulong entryReference,
        TransactionSequence writer, CancellationToken cancellationToken)
        => Apply(transaction, entryReference, writer, true, cancellationToken);

    protected override ValueTask ClearDeleterCoreAsync(StorageTransaction transaction, ReadOnlyMemory<byte> key, ulong entryReference,
        TransactionSequence writer, CancellationToken cancellationToken)
        => Apply(transaction, entryReference, writer, false, cancellationToken);

    private ValueTask Apply(StorageTransaction bracket, ulong reference, TransactionSequence writer, bool inserted, CancellationToken token)
        => reference == _receipt.Reference && writer.Value == _receipt.Sequence && inserted == _receipt.Inserted
            ? _index.UndoAsync(bracket, _receipt, token) : default;

    private sealed class DebugView
    {
        public DebugView(PostingUndoBinding value) { _ = value; }
    }
}
