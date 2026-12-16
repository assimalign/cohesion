using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.KeyValuePair.Internal;

/// <summary>
/// The net change of one writer. An explicit transaction may undo a suffix and still
/// commit, so each effect records its previous totals on the existing undo ledger.
/// </summary>
[DebuggerDisplay("KeyValueStatisticsDelta")]
[DebuggerTypeProxy(typeof(DebugView))]
internal sealed class KeyValueStatisticsDelta
{
    private readonly bool _explicitTransaction;
    private (long Entries, long Bytes) _value;

    internal KeyValueStatisticsDelta(bool explicitTransaction)
    {
        _explicitTransaction = explicitTransaction;
    }

    internal (long Entries, long Bytes) Value
    {
        get { lock (this) { return _value; } }
    }

    internal void Add(KeyValueStatementContext context, long entries, long bytes)
    {
        if (entries == 0 && bytes == 0) { return; }

        if (_explicitTransaction)
        {
            context.Coordinator.VersionStore.RecordIndexEntryCreated(context.Transaction.Sequence,
                new BeforeImage(this, _value), ReadOnlyMemory<byte>.Empty, 0);
        }

        lock (this) { _value = (_value.Entries + entries, _value.Bytes + bytes); }
    }

    [DebuggerDisplay("BeforeImage")]
    [DebuggerTypeProxy(typeof(DebugView))]
    private sealed class BeforeImage : RecordVersionIndex
    {
        private readonly KeyValueStatisticsDelta _delta;
        private readonly (long Entries, long Bytes) _before;

        internal BeforeImage(KeyValueStatisticsDelta delta, (long Entries, long Bytes) before)
        {
            _delta = delta;
            _before = before;
        }

        protected override void OnStatementRolledBackCore()
        {
            lock (_delta) { _delta._value = _before; }
        }

        protected override ValueTask EraseCoreAsync(StorageTransaction transaction, ReadOnlyMemory<byte> key,
            ulong entryReference, TransactionSequence writer, CancellationToken cancellationToken)
        {
            OnStatementRolledBackCore();
            return default;
        }

        protected override ValueTask ClearDeleterCoreAsync(StorageTransaction transaction, ReadOnlyMemory<byte> key,
            ulong entryReference, TransactionSequence writer, CancellationToken cancellationToken) => default;

        private sealed class DebugView
        {
            public DebugView(BeforeImage value) { _ = value; }
        }
    }

    private sealed class DebugView
    {
        public DebugView(KeyValueStatisticsDelta value) { _ = value; }
    }
}
