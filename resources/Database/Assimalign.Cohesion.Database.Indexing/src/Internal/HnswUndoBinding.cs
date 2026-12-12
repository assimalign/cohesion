using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Indexing.Internal;

// One ledger entry identifies one stamped graph mutation in a committed physical statement.
[DebuggerDisplay("HnswUndoBinding")]
[DebuggerTypeProxy(typeof(DebugView))]
internal sealed class HnswUndoBinding : RecordVersionIndex
{
    private readonly HnswIndex _index;
    private readonly HnswUndo _receipt;

    internal HnswUndoBinding(HnswIndex index, HnswUndo receipt)
    {
        _index = index;
        _receipt = receipt;
    }

    public override bool Equals(object? obj) => obj is HnswUndoBinding other && ReferenceEquals(_receipt, other._receipt);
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
        public DebugView(HnswUndoBinding value) { _ = value; }
    }
}
