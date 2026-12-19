using System;
using System.IO;
using Assimalign.Cohesion.Database.Graph.Internal;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Graph.Storage;

/// <summary>Owns graph pages and delegates journaling, allocation, and recovery to the shared kernel.</summary>
[global::System.Diagnostics.DebuggerDisplay("GraphStorage {Name,nq}")]
[global::System.Diagnostics.DebuggerTypeProxy(typeof(global::Assimalign.Cohesion.Database.Graph.Storage.GraphStorage.DebugView))]
public sealed class GraphStorage : Assimalign.Cohesion.Database.Storage.Storage
{
    private GraphStorage(StorageStream data, StorageStream journal, StorageStream backup) : base(StorageModel.Graph, data, journal, backup)
        => Records = new RecordSpace(this);
    /// <summary>Gets this file set's write-ahead journal.</summary>
    public StorageJournal WriteAheadJournal => WriteAheadLog;
    /// <summary>Gets the stamped-record adapter for the transaction coordinator.</summary>
    public TransactionRecordSpace Records { get; }
    internal Action<PageId, int, ReadOnlyMemory<byte>>? CatalogVersionDeleted { get; set; }
    internal Action<TransactionSequence, bool, RecordSpaceVersionStore>? UndoScopesChanged { get; set; }
    internal Action<TransactionContext>? UndoTransactionEnded { get; set; }
    /// <summary>Creates a graph file set, taking ownership of its streams.</summary>
    /// <param name="data">Data stream.</param><param name="journal">Journal stream.</param><param name="backup">Backup stream.</param><param name="name">Database name.</param>
    /// <returns>The initialized storage.</returns>
    public static GraphStorage Create(StorageStream data, StorageStream journal, StorageStream backup, string name)
        => Create(data, journal, backup, name, null);

    /// <summary>Creates a graph file set with durability resolved before initialization.</summary>
    /// <param name="data">The data stream.</param>
    /// <param name="journal">The journal stream.</param>
    /// <param name="backup">The backup stream.</param>
    /// <param name="name">The logical database name.</param>
    /// <param name="durability">The requested durability, or null to derive it from the backing store.</param>
    /// <returns>The initialized storage.</returns>
    public static GraphStorage Create(StorageStream data, StorageStream journal, StorageStream backup, string name, StorageCommitDurability? durability)
    {
        var result = new GraphStorage(data, journal, backup);
        result.ConfigureCommitDurability(durability, $"{nameof(GraphStorage)} ({name})");
        result.InitializeNew((Name)name);
        return result;
    }
    /// <summary>Creates a graph file set, taking ownership of its streams.</summary>
    /// <param name="data">Data stream.</param><param name="journal">Journal stream.</param><param name="backup">Backup stream.</param><param name="name">Database name.</param>
    /// <returns>The initialized storage.</returns>
    public static GraphStorage Create(Stream data, Stream journal, Stream backup, string name)
        => Create(new StorageStream(data), new StorageStream(journal), new StorageStream(backup), name);
    /// <summary>Opens graph pages through physical recovery; engines defer checkpoint until logical recovery completes.</summary>
    /// <param name="data">Data stream.</param><param name="journal">Journal stream.</param><param name="backup">Backup stream.</param><param name="checkpointOnOpen">Whether to checkpoint immediately.</param>
    /// <returns>The recovered storage.</returns>
    public static GraphStorage Open(StorageStream data, StorageStream journal, StorageStream backup, bool checkpointOnOpen = false)
        => Open(data, journal, backup, checkpointOnOpen, null);

    /// <summary>Opens a graph file set with durability resolved before recovery.</summary>
    /// <param name="data">The data stream.</param>
    /// <param name="journal">The journal stream.</param>
    /// <param name="backup">The backup stream.</param>
    /// <param name="checkpointOnOpen">Whether to checkpoint immediately.</param>
    /// <param name="durability">The requested durability, or null to derive it from the backing store.</param>
    /// <returns>The recovered storage.</returns>
    /// <remarks>A read-only data stream opens a recovered probe: original bytes never change and mutations are refused (#1744).</remarks>
    public static GraphStorage Open(StorageStream data, StorageStream journal, StorageStream backup, bool checkpointOnOpen, StorageCommitDurability? durability)
    {
        var result = new GraphStorage(data, journal, backup);
        result.ConfigureCommitDurability(durability, nameof(GraphStorage));
        result.OpenExisting(checkpointOnOpen);
        return result;
    }
    /// <summary>Opens a graph file set, taking ownership of its streams.</summary>
    /// <param name="data">Data stream.</param><param name="journal">Journal stream.</param><param name="backup">Backup stream.</param><param name="checkpointOnOpen">Whether to checkpoint immediately.</param>
    /// <returns>The recovered storage.</returns>
    public static GraphStorage Open(Stream data, Stream journal, Stream backup, bool checkpointOnOpen = false)
        => Open(new StorageStream(data), new StorageStream(journal), new StorageStream(backup), checkpointOnOpen);
    /// <summary>Inserts a stamped catalog record on owner-zero pages.</summary>
    /// <param name="transaction">Physical statement bracket.</param><param name="entry">Stamped record.</param><returns>The record location.</returns>
    public (PageId PageId, int SlotIndex) InsertEntry(StorageTransaction transaction, ReadOnlySpan<byte> entry) => InsertRecord(transaction, entry);
    /// <summary>Reads a checksum-validated record.</summary>
    /// <param name="pageId">Page identity.</param><param name="slotIndex">Slot number.</param><returns>The record bytes.</returns>
    public ReadOnlyMemory<byte> ReadEntry(PageId pageId, int slotIndex) => ReadRecord(pageId, slotIndex);
    /// <summary>Replaces a record within a statement bracket.</summary>
    /// <param name="transaction">Physical statement bracket.</param><param name="pageId">Page identity.</param><param name="slotIndex">Slot number.</param><param name="entry">Replacement record.</param>
    public void UpdateEntry(StorageTransaction transaction, PageId pageId, int slotIndex, ReadOnlySpan<byte> entry) => UpdateRecord(transaction, pageId, slotIndex, entry);
    /// <summary>Reclaims a record within a statement bracket.</summary>
    /// <param name="transaction">Physical statement bracket.</param><param name="pageId">Page identity.</param><param name="slotIndex">Slot number.</param>
    public void DeleteEntry(StorageTransaction transaction, PageId pageId, int slotIndex) => DeleteRecord(transaction, pageId, slotIndex);
    /// <summary>Packs a page and slot into a stable physical reference.</summary>
    /// <param name="pageId">Page identity.</param><param name="slotIndex">Slot number.</param><returns>The packed location.</returns>
    public static ulong PackLocation(PageId pageId, int slotIndex) => ((ulong)(long)pageId << 16) | checked((ushort)slotIndex);
    /// <summary>Decodes a packed physical reference.</summary>
    /// <param name="location">Packed location.</param><returns>The page and slot.</returns>
    public static (PageId PageId, int SlotIndex) UnpackLocation(ulong location) => ((PageId)(long)(location >> 16), (int)(location & 0xffff));
    internal (PageId PageId, int SlotIndex) InsertOwned(StorageTransaction transaction, ulong owner, ReadOnlySpan<byte> bytes) => InsertRecord(transaction, owner, bytes);
    [global::System.Diagnostics.DebuggerDisplay("RecordSpace")]
    [global::System.Diagnostics.DebuggerTypeProxy(typeof(global::Assimalign.Cohesion.Database.Graph.Storage.GraphStorage.RecordSpace.DebugView))]
    private sealed class RecordSpace : TransactionRecordSpace
    {
        private readonly GraphStorage _storage;
        /// <summary>Initializes a new instance of the <see cref="RecordSpace"/> class.</summary>
        /// <param name="storage">The graph storage whose records the adapter exposes.</param>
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
            public DebugView(global::Assimalign.Cohesion.Database.Graph.Storage.GraphStorage.RecordSpace value)
            {
                _ = value;
            }
        }
    }

    private sealed class DebugView
    {
        private readonly global::Assimalign.Cohesion.Database.Graph.Storage.GraphStorage _target;

        public DebugView(global::Assimalign.Cohesion.Database.Graph.Storage.GraphStorage value)
        {
            _target = value;
        }

        public global::Assimalign.Cohesion.Database.Transactions.TransactionRecordSpace Records => _target.Records;
        public global::Assimalign.Cohesion.Database.Storage.StorageId Id => _target.Id;
        public global::Assimalign.Cohesion.Database.Storage.Name Name => _target.Name;
        public global::Assimalign.Cohesion.Database.Storage.StorageModel Model => _target.Model;
    }
}
