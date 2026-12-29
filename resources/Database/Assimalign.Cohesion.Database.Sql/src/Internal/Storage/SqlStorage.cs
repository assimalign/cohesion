using System;
using System.Globalization;
using System.IO;
using System.Threading;

using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Sql.Internal;

/// <summary>
/// Each table has its own chain of slotted pages. Owner zero holds the catalog.
/// </summary>
[global::System.Diagnostics.DebuggerDisplay("SqlStorage")]
[global::System.Diagnostics.DebuggerTypeProxy(typeof(global::Assimalign.Cohesion.Database.Sql.Internal.SqlStorage.DebugView))]
internal sealed partial class SqlStorage : Assimalign.Cohesion.Database.Storage.Storage
{
    internal const ulong CatalogOwner = 0;

    // Row versions and large-value chunks share the record space and its undo format.
    private const int slotBits = 16;

    internal static ulong PackLocation(PageId page, int slot)
        => ((ulong)(long)page << slotBits) | (ushort)slot;

    internal static (PageId PageId, int SlotIndex) UnpackLocation(ulong number)
        => ((PageId)(long)(number >> slotBits), (ushort)number);

    internal SqlRowVersionLinks RowVersionLinks { get; } = new();

    // The catalog that the check of the open has read, for the database to continue with. The storage
    // layer does not know its type. A new storage has none.
    internal object? CheckedCatalog { get; set; }

    private SqlStorage(StorageStream data, StorageStream journal, StorageStream backup)
        : base(StorageModel.Sql, data, journal, backup) { }

    // Resolve durability before either initial page is written.
    public static SqlStorage Create(StorageStream data, StorageStream journal, StorageStream backup, string name, StorageCommitDurability? durability)
    {
        var storage = new SqlStorage(data, journal, backup);
        try
        {
            storage.ConfigureCommitDurability(durability, $"{nameof(SqlStorage)} ({name})");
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
    // A read-only data stream gives a recovered view that refuses mutations (#1744).
    // Cancellation between records or pages closes the streams and retains the journal.
    // The validation reads the recovered pages before recovery writes them, so a file it refuses stays as it was.
    public static SqlStorage Open(StorageStream data, StorageStream journal, StorageStream backup, bool checkpointOnOpen, StorageCommitDurability? durability,
        CancellationToken cancellationToken = default, Action<SqlStorage>? validate = null)
    {
        var storage = new SqlStorage(data, journal, backup);
        try
        {
            storage.ConfigureCommitDurability(durability, nameof(SqlStorage));
            storage.OpenExisting(checkpointOnOpen, cancellationToken, validate is null ? null : () => validate(storage));
        }
        catch
        {
            storage.Dispose();
            throw;
        }
        return storage;
    }

    // The coordinator uses this same journal for transaction records and recovery.
    // The storage owns it and disposes it.
    public StorageJournal WriteAheadJournal => WriteAheadLog;

    // The table object id limits scans to that table's pages.
    public (PageId PageId, int SlotIndex) InsertRow(StorageTransaction transaction, ulong ownerId, ReadOnlySpan<byte> row)
    {
        if (ownerId == CatalogOwner)
        {
            throw new ArgumentException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.CatalogOwnerReserved, ownerId), nameof(ownerId));
        }
        return InsertRecord(transaction, ownerId, row);
    }

    public ReadOnlyMemory<byte> ReadRow(PageId pageId, int slotIndex)
    {
        return ReadRecord(pageId, slotIndex);
    }

    public void UpdateRow(StorageTransaction transaction, PageId pageId, int slotIndex, ReadOnlySpan<byte> row)
    {
        VerifyRowPage(pageId);
        UpdateRecord(transaction, pageId, slotIndex, row);
    }

    public void DeleteRow(StorageTransaction transaction, PageId pageId, int slotIndex)
    {
        VerifyRowPage(pageId);
        DeleteRecord(transaction, pageId, slotIndex);
    }

    // Catch an incorrect row location before taking the page for writing.
    // The caller still owns concurrency control for the row.
    private void VerifyRowPage(PageId pageId)
    {
        if (PageManager.GetPageOwner(pageId) == CatalogOwner)
        {
            throw new ArgumentException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.CatalogOwnerReserved, CatalogOwner), nameof(pageId));
        }
    }

    // Catalog writes are self-committing. The zero stamp gives recovery and
    // pruning neither a writer to undo nor a deleter to prune.
    internal (PageId PageId, int SlotIndex) WriteCatalogRecord(StorageTransaction transaction,
        (PageId PageId, int SlotIndex)? location, ReadOnlySpan<byte> payload)
    {
        int length = checked(RecordVersionStamp.HeaderSize + payload.Length);
        Span<byte> record = length <= 512 ? stackalloc byte[length] : new byte[length];
        record[..RecordVersionStamp.HeaderSize].Clear();
        payload.CopyTo(record[RecordVersionStamp.HeaderSize..]);
        if (location is { } existing)
        {
            VerifyOwner(existing.PageId, existing.SlotIndex);
            try
            {
                UpdateRecord(transaction, existing.PageId, existing.SlotIndex, record);
                return existing;
            }
            catch (SlottedPageException)
            {
                // The same bracket still owns the checked location.
                DeleteRecord(transaction, existing.PageId, existing.SlotIndex);
            }
        }
        return InsertRecord(transaction, CatalogOwner, record);
    }

    internal void DeleteCatalogRecord(StorageTransaction transaction, PageId pageId, int slotIndex)
    {
        VerifyOwner(pageId, slotIndex);
        DeleteRecord(transaction, pageId, slotIndex);
    }

    private void VerifyOwner(PageId pageId, int slotIndex)
    {
        ulong actual = PageManager.GetPageOwner(pageId);
        if (actual != CatalogOwner)
        {
            throw new StorageCorruptionException(pageId, slotIndex,
                string.Format(CultureInfo.CurrentCulture, ErrorMessages.CatalogOwnerMismatch, CatalogOwner, actual));
        }
    }

    internal static ReadOnlyMemory<byte> CatalogPayload(ReadOnlyMemory<byte> record)
    {
        if (record.Length < RecordVersionStamp.HeaderSize ||
            record.Span[..RecordVersionStamp.HeaderSize].ContainsAnyExcept((byte)0))
        {
            throw new InvalidDataException(ErrorMessages.CatalogRecordStampInvalid);
        }
        return record[RecordVersionStamp.HeaderSize..];
    }

    // The unsynced journal bytes at which a statement or the reclaimer waits between
    // its brackets. Tests lower it.
    internal long PendingCommitByteLimit { get; set; } = 16L * 1024 * 1024;

    internal void ConfirmPendingCommits() => base.ConfirmPendingCommits(PendingCommitByteLimit);

    // A deferred bracket already appended its commit record. Preserve the fail-stop
    // behavior of an inline commit even if a grouped notification itself throws.
    internal void ConfirmDdlCommit(long lsn)
    {
        try { EnsureCommitDurable(lsn); }
        catch (Exception failure) when (failure is not StorageOfflineException)
        {
            TakeOffline(StorageOfflineCause.WriteAheadFlushFailures, nameof(EnsureCommitDurable), failure);
            throw OfflineError!;
        }
    }

    private sealed class DebugView
    {
        private readonly global::Assimalign.Cohesion.Database.Sql.Internal.SqlStorage _target;

        public DebugView(global::Assimalign.Cohesion.Database.Sql.Internal.SqlStorage value)
        {
            _target = value;
        }

        public global::Assimalign.Cohesion.Database.Storage.StorageId Id => _target.Id;
        public global::Assimalign.Cohesion.Database.Storage.Name Name => _target.Name;
        public global::Assimalign.Cohesion.Database.Storage.StorageModel Model => _target.Model;
    }
}
