using System;
using System.Globalization;

using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.KeyValuePair.Internal;

/// <summary>
/// The key-value model's storage binding: an entry-record space on the shared
/// page/WAL substrate. Entries are stored as variable-length byte records in
/// slotted pages; the key-value engine keys the record chain by key-space owner
/// id so a key space's records get per-object page locality.
/// </summary>
/// <remarks>
/// Each <see cref="KeyValueStorage"/> instance manages three file assets: data
/// (<c>.dat</c>), journal (<c>.log</c>), and backup (<c>.bak</c>). Use the static
/// factory methods <see cref="Create(StorageStream, StorageStream, StorageStream, string)"/>
/// and <see cref="Open(StorageStream, StorageStream, StorageStream, bool)"/> to
/// create or open storage instances. The class deliberately exposes only the
/// record surface the key-value engine composes — the physical layout (pages,
/// buffer pool, journal) is the shared kernel's, unchanged.
/// </remarks>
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
    /// Creates a new key-value storage file set backed by the given streams.
    /// </summary>
    /// <param name="data">The storage stream for the data file (<c>.dat</c>).</param>
    /// <param name="journal">The storage stream for the journal file (<c>.log</c>).</param>
    /// <param name="backup">The storage stream for the backup file (<c>.bak</c>).</param>
    /// <param name="name">A name for this storage instance (e.g., database name).</param>
    /// <returns>A new <see cref="KeyValueStorage"/> ready for use.</returns>
    public static KeyValueStorage Create(StorageStream data, StorageStream journal, StorageStream backup, string name)
        => Create(data, journal, backup, name, null);

    /// <summary>
    /// Creates storage with an explicit or backing-derived durability policy.
    /// </summary>
    /// <param name="data">The data storage stream.</param>
    /// <param name="journal">The journal storage stream.</param>
    /// <param name="backup">The backup storage stream.</param>
    /// <param name="name">The storage name.</param>
    /// <param name="durability">The explicit policy, or null to derive it from the backing.</param>
    /// <returns>The initialized storage.</returns>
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

    /// <summary>
    /// Creates a new key-value storage file set backed by arbitrary streams.
    /// </summary>
    /// <param name="data">The data stream (<c>.dat</c>).</param>
    /// <param name="journal">The journal stream (<c>.log</c>).</param>
    /// <param name="backup">The backup stream (<c>.bak</c>).</param>
    /// <param name="name">A name for this storage instance (e.g., database name).</param>
    /// <returns>A new <see cref="KeyValueStorage"/> ready for use.</returns>
    public static KeyValueStorage Create(System.IO.Stream data, System.IO.Stream journal, System.IO.Stream backup, string name)
    {
        return Create(new StorageStream(data), new StorageStream(journal), new StorageStream(backup), name);
    }

    /// <summary>
    /// Opens an existing key-value storage file set from the given streams.
    /// </summary>
    /// <param name="data">The storage stream for the data file (<c>.dat</c>).</param>
    /// <param name="journal">The storage stream for the journal file (<c>.log</c>).</param>
    /// <param name="backup">The storage stream for the backup file (<c>.bak</c>).</param>
    /// <param name="checkpointOnOpen">
    /// When true (the default), a journal with records is checkpointed (truncated)
    /// after recovery. The key-value engine passes false so it can run
    /// transaction-recovery analysis over the recovered journal — classification
    /// reads lifecycle records the truncation would destroy — and checkpoints
    /// itself afterwards.
    /// </param>
    /// <returns>A <see cref="KeyValueStorage"/> loaded from the streams.</returns>
    public static KeyValueStorage Open(StorageStream data, StorageStream journal, StorageStream backup, bool checkpointOnOpen = true)
        => Open(data, journal, backup, checkpointOnOpen, null);

    /// <summary>
    /// Opens storage after resolving durability, before recovery performs any flush.
    /// </summary>
    /// <param name="data">The data storage stream.</param>
    /// <param name="journal">The journal storage stream.</param>
    /// <param name="backup">The backup storage stream.</param>
    /// <param name="checkpointOnOpen">Whether to checkpoint the recovered journal.</param>
    /// <param name="durability">The explicit policy, or null to derive it from the backing.</param>
    /// <returns>The opened storage.</returns>
    /// <remarks>A read-only data stream opens a recovered probe: original bytes never change and mutations are refused (#1744).</remarks>
    public static KeyValueStorage Open(StorageStream data, StorageStream journal, StorageStream backup, bool checkpointOnOpen, StorageCommitDurability? durability)
    {
        var storage = new KeyValueStorage(data, journal, backup);
        try
        {
            storage.ConfigureCommitDurability(durability, nameof(KeyValueStorage));
        }
        catch
        {
            storage.Dispose();
            throw;
        }
        storage.OpenExisting(checkpointOnOpen);
        return storage;
    }

    /// <summary>
    /// Opens an existing key-value storage file set from arbitrary streams.
    /// </summary>
    /// <param name="data">The data stream (<c>.dat</c>).</param>
    /// <param name="journal">The journal stream (<c>.log</c>).</param>
    /// <param name="backup">The backup stream (<c>.bak</c>).</param>
    /// <param name="checkpointOnOpen">When true (the default), a journal with records is checkpointed after recovery; see the primary overload.</param>
    /// <returns>A <see cref="KeyValueStorage"/> loaded from the streams.</returns>
    public static KeyValueStorage Open(System.IO.Stream data, System.IO.Stream journal, System.IO.Stream backup, bool checkpointOnOpen = true)
    {
        return Open(new StorageStream(data), new StorageStream(journal), new StorageStream(backup), checkpointOnOpen);
    }

    /// <summary>
    /// Gets the write-ahead journal, for the engine's transaction coordinator: the
    /// manager's journal-bound transaction log and open-time recovery analysis
    /// (<c>TransactionRecovery.Analyze</c>) both ride the same journal the storage
    /// brackets write page images to.
    /// </summary>
    /// <value>The journal used by this storage instance; ownership remains with the storage.</value>
    /// <exception cref="InvalidOperationException">The storage has not been initialized.</exception>
    /// <remarks>Do not dispose the journal separately from its owning storage.</remarks>
    public StorageJournal WriteAheadJournal => WriteAheadLog;

    /// <summary>
    /// Inserts an entry record into the specified key space's record chain within
    /// a storage transaction. The key-value engine passes its key-space owner id,
    /// giving the key space per-object page locality.
    /// </summary>
    /// <param name="transaction">The owning storage transaction.</param>
    /// <param name="ownerId">The owning key space's object id; zero is the shared space.</param>
    /// <param name="entry">The serialized entry bytes.</param>
    /// <returns>The page and slot location where the entry was written.</returns>
    /// <exception cref="ArgumentException">The owner is reserved for catalog records.</exception>
    public (PageId PageId, int SlotIndex) InsertEntry(StorageTransaction transaction, ulong ownerId, ReadOnlySpan<byte> entry)
    {
        if (ownerId == CatalogOwner)
        {
            throw new ArgumentException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.CatalogOwnerReserved, ownerId), nameof(ownerId));
        }
        return InsertRecord(transaction, ownerId, entry);
    }

    /// <summary>
    /// Inserts a record in the shared space (owner zero), used by database statistics.
    /// </summary>
    /// <param name="transaction">The owning storage transaction.</param>
    /// <param name="entry">The serialized entry bytes.</param>
    /// <returns>The page and slot location where the entry was written.</returns>
    public (PageId PageId, int SlotIndex) InsertEntry(StorageTransaction transaction, ReadOnlySpan<byte> entry)
    {
        return InsertRecord(transaction, entry);
    }

    /// <summary>
    /// Reads an entry record from the specified page and slot.
    /// </summary>
    /// <param name="pageId">The page containing the entry.</param>
    /// <param name="slotIndex">The slot index within the page.</param>
    /// <returns>A copy of the entry bytes.</returns>
    public ReadOnlyMemory<byte> ReadEntry(PageId pageId, int slotIndex)
    {
        return ReadRecord(pageId, slotIndex);
    }

    /// <summary>
    /// Updates an entry record at the specified page and slot within a storage
    /// transaction (the same-length tombstone-stamp write path).
    /// </summary>
    /// <remarks>
    /// The owner check catches a caller's mistake before taking the page for writing.
    /// It provides no isolation. The engine writes catalog records only before publishing
    /// the database or after disposing its coordinator.
    /// </remarks>
    /// <param name="transaction">The owning storage transaction.</param>
    /// <param name="pageId">The page containing the entry.</param>
    /// <param name="slotIndex">The slot index within the page.</param>
    /// <param name="entry">The new entry bytes.</param>
    /// <exception cref="ArgumentException">The page belongs to the catalog.</exception>
    /// <exception cref="StorageException">The page cannot be read or changed.</exception>
    public void UpdateEntry(StorageTransaction transaction, PageId pageId, int slotIndex, ReadOnlySpan<byte> entry)
    {
        if (PageManager.GetPageOwner(pageId) == CatalogOwner)
        {
            throw new ArgumentException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.CatalogOwnerReserved, CatalogOwner), nameof(pageId));
        }
        UpdateRecord(transaction, pageId, slotIndex, entry);
    }

    /// <summary>
    /// Deletes an entry record at the specified page and slot within a storage
    /// transaction (version reclamation and recovery scrub).
    /// </summary>
    /// <remarks>
    /// The owner check catches a caller's mistake before taking the page for writing.
    /// It provides no isolation. The engine writes catalog records only before publishing
    /// the database or after disposing its coordinator.
    /// </remarks>
    /// <param name="transaction">The owning storage transaction.</param>
    /// <param name="pageId">The page containing the entry.</param>
    /// <param name="slotIndex">The slot index within the page.</param>
    /// <exception cref="ArgumentException">The page belongs to the catalog.</exception>
    /// <exception cref="StorageException">The page cannot be read or changed.</exception>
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
