using System;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.KeyValuePair.Internal;

/// <summary>
/// The net change of one writer. An explicit transaction may undo a suffix and still
/// commit, so each effect records its previous totals on the existing undo ledger, as
/// the key of one adapter for the whole transaction.
/// </summary>
[DebuggerDisplay("KeyValueStatisticsDelta")]
[DebuggerTypeProxy(typeof(DebugView))]
internal sealed class KeyValueStatisticsDelta
{
    private readonly BeforeImages? _undo;
    private (long Entries, long Bytes) _value;

    internal KeyValueStatisticsDelta(bool explicitTransaction)
    {
        _undo = explicitTransaction ? new BeforeImages(this) : null;
    }

    internal (long Entries, long Bytes) Value
    {
        get { lock (this) { return _value; } }
    }

    // At most once per statement: a failed statement restores the totals before its last effect.
    internal void Add(KeyValueStatementContext context, long entries, long bytes)
    {
        if (entries == 0 && bytes == 0) { return; }

        _undo?.Record(context);
        lock (this) { _value = (_value.Entries + entries, _value.Bytes + bytes); }
    }

    [DebuggerDisplay("BeforeImages")]
    [DebuggerTypeProxy(typeof(DebugView))]
    private sealed class BeforeImages : RecordVersionIndex
    {
        private readonly KeyValueStatisticsDelta _delta;
        // The ledger copies the key.
        private readonly byte[] _key = new byte[2 * sizeof(long)];
        private (long Entries, long Bytes) _last;

        internal BeforeImages(KeyValueStatisticsDelta delta)
        {
            _delta = delta;
        }

        internal void Record(KeyValueStatementContext context)
        {
            var before = _delta.Value;
            BinaryPrimitives.WriteInt64LittleEndian(_key, before.Entries);
            BinaryPrimitives.WriteInt64LittleEndian(_key.AsSpan(sizeof(long)), before.Bytes);
            context.Coordinator.VersionStore.RecordIndexEntryCreated(context.Transaction.Sequence, this, _key, 0);
            _last = before;
        }

        protected override void OnStatementRolledBackCore()
        {
            lock (_delta) { _delta._value = _last; }
        }

        protected override ValueTask EraseCoreAsync(StorageTransaction transaction, ReadOnlyMemory<byte> key,
            ulong entryReference, TransactionSequence writer, CancellationToken cancellationToken)
        {
            var before = (BinaryPrimitives.ReadInt64LittleEndian(key.Span), BinaryPrimitives.ReadInt64LittleEndian(key.Span[sizeof(long)..]));
            lock (_delta) { _delta._value = before; }
            return default;
        }

        protected override ValueTask ClearDeleterCoreAsync(StorageTransaction transaction, ReadOnlyMemory<byte> key,
            ulong entryReference, TransactionSequence writer, CancellationToken cancellationToken) => default;

        private sealed class DebugView
        {
            public DebugView(BeforeImages value) { _ = value; }
        }
    }

    private sealed class DebugView
    {
        public DebugView(KeyValueStatisticsDelta value) { _ = value; }
    }
}
