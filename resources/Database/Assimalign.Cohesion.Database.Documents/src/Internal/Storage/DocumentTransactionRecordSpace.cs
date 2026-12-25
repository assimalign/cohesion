using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Transactions;


using Assimalign.Cohesion.Database.Documents.Protocol;

namespace Assimalign.Cohesion.Database.Documents.Internal;

[global::System.Diagnostics.DebuggerDisplay("DocumentTransactionRecordSpace")]
[global::System.Diagnostics.DebuggerTypeProxy(typeof(global::Assimalign.Cohesion.Database.Documents.Internal.DocumentTransactionRecordSpace.DebugView))]
internal sealed class DocumentTransactionRecordSpace : TransactionRecordSpace
{
    private readonly DocumentStorage _storage;

    /// <summary>
    /// Initializes a new instance of the <see cref="DocumentTransactionRecordSpace"/> class.
    /// </summary>
    /// <param name="storage">The document storage whose records the version store reads and rewrites.</param>
    public DocumentTransactionRecordSpace(DocumentStorage storage)
    {
        _storage = storage;
    }

    internal void RegisterWriteStream(TransactionContext context) => BeginWriteStream(context);
    internal void UnregisterWriteStream(TransactionContext context) => EndWriteStream(context);
    protected override void OnUndoScopesChangedCore(TransactionSequence writer, bool active, RecordSpaceVersionStore ledger) => _storage.UndoScopesChanged?.Invoke(writer, active);
    protected override void OnTransactionEndedCore(TransactionContext context) => _storage.UndoScopesChanged?.Invoke(context.Sequence, false);

    protected override ReadOnlyMemory<byte> ReadCore(PageId pageId, int slotIndex) => _storage.ReadEntry(pageId, slotIndex);
    protected override void UpdateCore(StorageTransaction transaction, PageId pageId, int slotIndex, ReadOnlySpan<byte> record)
    {
        ReportChange(pageId, slotIndex, deleting: false);
        _storage.UpdateEntry(transaction, pageId, slotIndex, record);
    }

    protected override void DeleteCore(StorageTransaction transaction, PageId pageId, int slotIndex)
    {
        ReportChange(pageId, slotIndex, deleting: true);
        _storage.DeleteEntry(transaction, pageId, slotIndex);
    }

    // The version store changes the chunks of documents as well, which the catalog does not know.
    private void ReportChange(PageId pageId, int slotIndex, bool deleting)
    {
        if (_storage.VersionChanging is { } changing && _storage.TryReadRecord(pageId, slotIndex, 0, out var record))
        {
            changing(pageId, slotIndex, record, deleting);
        }
    }

    protected override ulong PackLocationCore(PageId pageId, int slotIndex) => DocumentStorage.PackLocation(pageId, slotIndex);
    protected override (PageId PageId, int SlotIndex) UnpackLocationCore(ulong location) => DocumentStorage.UnpackLocation(location);

    private sealed class DebugView
    {
        public DebugView(global::Assimalign.Cohesion.Database.Documents.Internal.DocumentTransactionRecordSpace value)
        {
            _ = value;
        }
    }
}
