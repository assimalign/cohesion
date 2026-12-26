using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Sql.Internal;

// Names the constraint and the side of a deferred check in the undo ledger. The check exists only
// there, so its undo has nothing to do.
[DebuggerDisplay("SqlDeferredForeignKeyCheck")]
[DebuggerTypeProxy(typeof(DebugView))]
internal sealed class SqlDeferredForeignKeyCheck : RecordVersionIndex
{
    internal SqlDeferredForeignKeyCheck(SqlBoundReference reference, bool isParentRemoval)
    {
        Reference = reference;
        IsParentRemoval = isParentRemoval;
    }

    internal SqlBoundReference Reference { get; }

    // The location is that of a parent row version whose key went, not that of a child row.
    internal bool IsParentRemoval { get; }

    protected override ValueTask EraseCoreAsync(StorageTransaction transaction, ReadOnlyMemory<byte> key,
        ulong entryReference, TransactionSequence writer, CancellationToken cancellationToken) => default;

    protected override ValueTask ClearDeleterCoreAsync(StorageTransaction transaction, ReadOnlyMemory<byte> key,
        ulong entryReference, TransactionSequence writer, CancellationToken cancellationToken) => default;

    private sealed class DebugView
    {
        public DebugView(SqlDeferredForeignKeyCheck value)
        {
            Reference = value.Reference;
            IsParentRemoval = value.IsParentRemoval;
        }

        public SqlBoundReference Reference { get; }
        public bool IsParentRemoval { get; }
    }
}
