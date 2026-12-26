using System;

using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Graph.Internal;

/// <summary>
/// Owns graph pages and delegates journaling, allocation, and recovery to the shared kernel.
/// </summary>
[global::System.Diagnostics.DebuggerDisplay("GraphStorage {Name,nq}")]
[global::System.Diagnostics.DebuggerTypeProxy(typeof(global::Assimalign.Cohesion.Database.Graph.Internal.GraphStorage.DebugView))]
internal sealed class GraphStorage : Assimalign.Cohesion.Database.Storage.Storage
{
    private GraphStorage(StorageStream data, StorageStream journal, StorageStream backup) : base(StorageModel.Graph, data, journal, backup)
        => Records = new RecordSpace(this);

    public StorageJournal WriteAheadJournal => WriteAheadLog;
    public TransactionRecordSpace Records { get; }
    internal Action<PageId, int, ReadOnlyMemory<byte>>? CatalogVersionDeleted { get; set; }
    internal Action<TransactionSequence, bool, RecordSpaceVersionStore>? UndoScopesChanged { get; set; }
    internal Action<TransactionContext>? UndoTransactionEnded { get; set; }

    // Resolve durability before either initial page is written.
    public static GraphStorage Create(StorageStream data, StorageStream journal, StorageStream backup, string name, StorageCommitDurability? durability)
    {
        var result = new GraphStorage(data, journal, backup);
        result.ConfigureCommitDurability(durability, $"{nameof(GraphStorage)} ({name})");
        result.InitializeNew((Name)name);
        return result;
    }

    // Recovery needs the policy before its first flush. The engine defers checkpointing
    // until it has read the transaction records that truncation would discard.
    // The check reads the recovered pages before recovery writes them, so a file it refuses stays as it was.
    public static GraphStorage Open(StorageStream data, StorageStream journal, StorageStream backup, bool checkpointOnOpen,
        StorageCommitDurability? durability, Action<GraphStorage>? validate = null)
    {
        var result = new GraphStorage(data, journal, backup);
        try
        {
            result.ConfigureCommitDurability(durability, nameof(GraphStorage));
            result.OpenExisting(checkpointOnOpen, validate: validate is null ? null : () => validate(result));
            return result;
        }
        catch
        {
            result.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Inserts a stamped catalog record on owner-zero pages.
    /// </summary>
    public (PageId PageId, int SlotIndex) InsertEntry(StorageTransaction transaction, ReadOnlySpan<byte> entry) => InsertRecord(transaction, entry);

    /// <summary>
    /// Reads a checksum-validated record.
    /// </summary>
    public ReadOnlyMemory<byte> ReadEntry(PageId pageId, int slotIndex) => ReadRecord(pageId, slotIndex);

    public void UpdateEntry(StorageTransaction transaction, PageId pageId, int slotIndex, ReadOnlySpan<byte> entry) => UpdateRecord(transaction, pageId, slotIndex, entry);

    public void DeleteEntry(StorageTransaction transaction, PageId pageId, int slotIndex) => DeleteRecord(transaction, pageId, slotIndex);

    // A nonzero location packs the page into the high 48 bits and the slot into the low 16.
    public static ulong PackLocation(PageId pageId, int slotIndex) => ((ulong)(long)pageId << 16) | checked((ushort)slotIndex);

    public static (PageId PageId, int SlotIndex) UnpackLocation(ulong location) => ((PageId)(long)(location >> 16), (int)(location & 0xffff));

    internal (PageId PageId, int SlotIndex) InsertOwned(StorageTransaction transaction, ulong owner, ReadOnlySpan<byte> bytes) => InsertRecord(transaction, owner, bytes);

    [global::System.Diagnostics.DebuggerDisplay("RecordSpace")]
    [global::System.Diagnostics.DebuggerTypeProxy(typeof(global::Assimalign.Cohesion.Database.Graph.Internal.GraphStorage.RecordSpace.DebugView))]
    private sealed class RecordSpace : TransactionRecordSpace
    {
        private readonly GraphStorage _storage;

        public RecordSpace(GraphStorage storage)
        {
            _storage = storage;
        }
        protected override void OnUndoScopesChangedCore(TransactionSequence writer, bool active, RecordSpaceVersionStore ledger) => _storage.UndoScopesChanged?.Invoke(writer, active, ledger);
        protected override void OnTransactionEndedCore(TransactionContext context) => _storage.UndoTransactionEnded?.Invoke(context);
        protected override ReadOnlyMemory<byte> ReadCore(PageId pageId, int slotIndex) => _storage.ReadEntry(pageId, slotIndex);
        protected override void UpdateCore(StorageTransaction transaction, PageId pageId, int slotIndex, ReadOnlySpan<byte> record) => _storage.UpdateEntry(transaction, pageId, slotIndex, record);
        protected override void DeleteCore(StorageTransaction transaction, PageId pageId, int slotIndex)
        {
            // Catalog and entity format numbers can coincide. Capture ownership before deletion:
            // deleting the last slot may free the page and clear its owner tag.
            bool catalog;
            using (var handle = _storage.PageManager.GetPage(pageId)) { catalog = handle.Page.OwnerId == 0; }
            var record = catalog && _storage.CatalogVersionDeleted is not null ? _storage.ReadEntry(pageId, slotIndex) : default;
            _storage.DeleteEntry(transaction, pageId, slotIndex);
            if (!record.IsEmpty) { _storage.CatalogVersionDeleted?.Invoke(pageId, slotIndex, record); }
        }
        protected override ulong PackLocationCore(PageId pageId, int slotIndex) => GraphStorage.PackLocation(pageId, slotIndex);
        protected override (PageId PageId, int SlotIndex) UnpackLocationCore(ulong location) => GraphStorage.UnpackLocation(location);

        private sealed class DebugView
        {
            public DebugView(global::Assimalign.Cohesion.Database.Graph.Internal.GraphStorage.RecordSpace value)
            {
                _ = value;
            }
        }
    }

    private sealed class DebugView
    {
        private readonly global::Assimalign.Cohesion.Database.Graph.Internal.GraphStorage _target;

        public DebugView(global::Assimalign.Cohesion.Database.Graph.Internal.GraphStorage value)
        {
            _target = value;
        }

        public global::Assimalign.Cohesion.Database.Transactions.TransactionRecordSpace Records => _target.Records;
        public global::Assimalign.Cohesion.Database.Storage.StorageId Id => _target.Id;
        public global::Assimalign.Cohesion.Database.Storage.Name Name => _target.Name;
        public global::Assimalign.Cohesion.Database.Storage.StorageModel Model => _target.Model;
    }
}
