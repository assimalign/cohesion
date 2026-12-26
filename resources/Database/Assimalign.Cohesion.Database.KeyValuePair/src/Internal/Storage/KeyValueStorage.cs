using System;
using System.Globalization;
using System.Threading;

using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.KeyValuePair.Internal;

/// <summary>
/// Each key space has its own chain of variable-length records in slotted pages.
/// </summary>
[global::System.Diagnostics.DebuggerDisplay("KeyValueStorage {Name,nq}")]
[global::System.Diagnostics.DebuggerTypeProxy(typeof(global::Assimalign.Cohesion.Database.KeyValuePair.Internal.KeyValueStorage.DebugView))]
internal sealed class KeyValueStorage : Assimalign.Cohesion.Database.Storage.Storage
{
    internal const ulong KeySpaceOwner = 1;

    // Storage sequences are positive signed integers. This owner cannot be allocated to a tree.
    internal const ulong CatalogOwner = 1UL << 63;

    private KeyValueStorage(StorageStream data, StorageStream journal, StorageStream backup)
        : base(StorageModel.KeyValue, data, journal, backup) { }

    /// <summary>
    /// Called before a command reads the record of an index entry. Only tests set it, to stop a command between two entries.
    /// </summary>
    internal Action? EntryReading { get; set; }

    // Resolve durability before either initial page is written.
    public static KeyValueStorage Create(StorageStream data, StorageStream journal, StorageStream backup, string name, StorageCommitDurability? durability)
    {
        var storage = new KeyValueStorage(data, journal, backup);
        try
        {
            storage.ConfigureCommitDurability(durability, $"{nameof(KeyValueStorage)} ({name})");
        }
        catch
        {
            storage.Dispose();
            throw;
        }
        storage.InitializeNew((Name)name);
        return storage;
    }

    // Recovery needs the policy before its first flush. The engine defers checkpointing
    // until it has read the transaction records that truncation would discard.
    // A read-only data stream gives a recovered probe that refuses mutations (#1744).
    // The check reads the recovered pages before recovery writes them, so a file it refuses stays as it was.
    public static KeyValueStorage Open(StorageStream data, StorageStream journal, StorageStream backup, bool checkpointOnOpen,
        StorageCommitDurability? durability, CancellationToken cancellationToken = default, Action<KeyValueStorage>? validate = null)
    {
        var storage = new KeyValueStorage(data, journal, backup);
        try
        {
            storage.ConfigureCommitDurability(durability, nameof(KeyValueStorage));
            storage.OpenExisting(checkpointOnOpen, cancellationToken, validate is null ? null : () => validate(storage));
            return storage;
        }
        catch
        {
            storage.Dispose();
            throw;
        }
    }

    // The coordinator uses this same journal for transaction records and recovery.
    // The storage owns it and disposes it.
    public StorageJournal WriteAheadJournal => WriteAheadLog;

    // The key space supplies its owner id. The catalog has a reserved owner.
    public (PageId PageId, int SlotIndex) InsertEntry(StorageTransaction transaction, ulong ownerId, ReadOnlySpan<byte> entry)
    {
        if (ownerId == CatalogOwner)
        {
            throw new ArgumentException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.CatalogOwnerReserved, ownerId), nameof(ownerId));
        }
        return InsertRecord(transaction, ownerId, entry);
    }

    // Statistics use owner zero.
    public (PageId PageId, int SlotIndex) InsertEntry(StorageTransaction transaction, ReadOnlySpan<byte> entry)
    {
        return InsertRecord(transaction, entry);
    }

    public ReadOnlyMemory<byte> ReadEntry(PageId pageId, int slotIndex)
    {
        return ReadRecord(pageId, slotIndex);
    }

    // Tombstones replace the stamp without changing the record length.
    // Both update and delete check the owner before taking the page for writing.
    // The check provides no isolation. Catalog changes run before publication or
    // after the coordinator has been disposed.
    public void UpdateEntry(StorageTransaction transaction, PageId pageId, int slotIndex, ReadOnlySpan<byte> entry)
    {
        if (PageManager.GetPageOwner(pageId) == CatalogOwner)
        {
            throw new ArgumentException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.CatalogOwnerReserved, CatalogOwner), nameof(pageId));
        }
        UpdateRecord(transaction, pageId, slotIndex, entry);
    }

    // Version reclamation and recovery scrub remove the entry.
    public void DeleteEntry(StorageTransaction transaction, PageId pageId, int slotIndex)
    {
        if (PageManager.GetPageOwner(pageId) == CatalogOwner)
        {
            throw new ArgumentException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.CatalogOwnerReserved, CatalogOwner), nameof(pageId));
        }
        DeleteRecord(transaction, pageId, slotIndex);
    }

    // Sole catalog write adapter. A raw bracket never adopts a logical writer. The zero
    // prefix tells the version store there is neither a writer nor a deleter to undo.
    internal (PageId PageId, int SlotIndex) WriteCatalogRecord(
        StorageTransaction transaction, (PageId PageId, int SlotIndex)? location, ReadOnlySpan<byte> payload)
    {
        byte[] record = new byte[RecordVersionStamp.HeaderSize + payload.Length];
        payload.CopyTo(record.AsSpan(RecordVersionStamp.HeaderSize));
        if (location is { } existing)
        {
            if (!TryReadRecord(existing.PageId, existing.SlotIndex, CatalogOwner, out _))
            {
                throw new StorageCorruptionException(existing.PageId, existing.SlotIndex, ErrorMessages.CatalogLocationInvalid);
            }
            try
            {
                UpdateRecord(transaction, existing.PageId, existing.SlotIndex, record);
            }
            catch (SlottedPageException)
            {
                DeleteRecord(transaction, existing.PageId, existing.SlotIndex);
                location = null;
            }
        }
        location ??= InsertRecord(transaction, CatalogOwner, record);
        return location.Value;
    }

    private sealed class DebugView
    {
        private readonly global::Assimalign.Cohesion.Database.KeyValuePair.Internal.KeyValueStorage _target;

        public DebugView(global::Assimalign.Cohesion.Database.KeyValuePair.Internal.KeyValueStorage value)
        {
            _target = value;
        }

        public global::Assimalign.Cohesion.Database.Storage.StorageId Id => _target.Id;
        public global::Assimalign.Cohesion.Database.Storage.Name Name => _target.Name;
        public global::Assimalign.Cohesion.Database.Storage.StorageModel Model => _target.Model;
    }
}
