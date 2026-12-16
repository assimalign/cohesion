using System;

using Assimalign.Cohesion.Database.KeyValuePair.Storage;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.KeyValuePair.Internal;

/// <summary>
/// Binds the shared version ledger to key-value entries and their existing packed locations.
/// </summary>
[global::System.Diagnostics.DebuggerDisplay("KeyValueTransactionRecordSpace")]
[global::System.Diagnostics.DebuggerTypeProxy(typeof(global::Assimalign.Cohesion.Database.KeyValuePair.Internal.KeyValueTransactionRecordSpace.DebugView))]
internal sealed class KeyValueTransactionRecordSpace : TransactionRecordSpace
{
    private readonly KeyValueStorage _storage;
    private readonly Action<StorageTransaction, PageId, int, ReadOnlySpan<byte>, int> _adjustTotals;

    internal KeyValueTransactionRecordSpace(KeyValueStorage storage,
        Action<StorageTransaction, PageId, int, ReadOnlySpan<byte>, int> adjustTotals)
    {
        _storage = storage;
        _adjustTotals = adjustTotals;
    }

    /// <inheritdoc />
    protected override ReadOnlyMemory<byte> ReadCore(PageId pageId, int slotIndex)
        => _storage.ReadEntry(pageId, slotIndex);

    /// <inheritdoc />
    protected override void UpdateCore(StorageTransaction transaction, PageId pageId, int slotIndex, ReadOnlySpan<byte> record)
    {
        // The version store only updates a record to clear its deleter during undo.
        _storage.UpdateEntry(transaction, pageId, slotIndex, record);
        _adjustTotals(transaction, pageId, slotIndex, record, 1);
    }

    /// <inheritdoc />
    protected override void DeleteCore(StorageTransaction transaction, PageId pageId, int slotIndex)
    {
        var record = _storage.ReadEntry(pageId, slotIndex);
        if (RecordVersionStamp.ReadStamps(record.Span).Deleter == TransactionSequence.None)
        {
            _adjustTotals(transaction, pageId, slotIndex, record.Span, -1);
        }

        _storage.DeleteEntry(transaction, pageId, slotIndex);
    }

    /// <inheritdoc />
    protected override ulong PackLocationCore(PageId pageId, int slotIndex)
        => KeyValueRecordLocation.Pack(pageId, slotIndex);

    /// <inheritdoc />
    protected override (PageId PageId, int SlotIndex) UnpackLocationCore(ulong location)
        => KeyValueRecordLocation.Unpack(location);

    private sealed class DebugView
    {
        public DebugView(global::Assimalign.Cohesion.Database.KeyValuePair.Internal.KeyValueTransactionRecordSpace value)
        {
            _ = value;
        }
    }
}
