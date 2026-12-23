using System;
using System.Globalization;
using System.IO;
using System.Threading;

using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Sql.Internal;

/// <summary>
/// Provides a row-oriented storage engine built on the shared page-based storage layer.
/// Rows are stored as variable-length byte records in slotted pages.
/// </summary>
/// <remarks>
/// Each <see cref="SqlStorage"/> instance manages three file assets: data (<c>.dat</c>),
/// journal (<c>.log</c>), and backup (<c>.bak</c>). Use the static factory methods
/// <see cref="Create(StorageStream, StorageStream, StorageStream, string)"/> and
/// <see cref="Open(StorageStream, StorageStream, StorageStream, bool)"/> to create or open
/// storage instances.
/// </remarks>
/// <example>
/// <code>
/// // Create a new SQL storage backed by in-memory streams
/// using var data = StorageStream.FromInMemory();
/// using var journal = StorageStream.FromInMemory();
/// using var backup = StorageStream.FromInMemory();
/// using var storage = SqlStorage.Create(data, journal, backup, "users-table");
///
/// // Serialize row data (e.g., fixed-width columns: int32 Id + 64-byte Name)
/// byte[] row1 = new byte[68];
/// BitConverter.TryWriteBytes(row1, 1);
/// System.Text.Encoding.UTF8.GetBytes("Alice").CopyTo(row1.AsSpan(4));
///
/// using var transaction = storage.BeginTransaction();
/// var (page1, slot1) = storage.InsertRow(transaction, 1, row1);
/// transaction.Commit();
///
/// // Read a row back
/// ReadOnlyMemory&lt;byte&gt; rowData = storage.ReadRow(page1, slot1);
/// int id = BitConverter.ToInt32(rowData.Span);    // 1
///
/// // Flush changes to the underlying streams
/// storage.FlushChanges();
/// </code>
/// </example>
[global::System.Diagnostics.DebuggerDisplay("SqlStorage")]
[global::System.Diagnostics.DebuggerTypeProxy(typeof(global::Assimalign.Cohesion.Database.Sql.Internal.SqlStorage.DebugView))]
internal sealed class SqlStorage : Assimalign.Cohesion.Database.Storage.Storage
{
    internal const ulong CatalogOwner = 0;

    internal Internal.SqlRowVersionLinks RowVersionLinks { get; } = new();

    private SqlStorage(StorageStream data, StorageStream journal, StorageStream backup)
        : base(StorageModel.Sql, data, journal, backup) { }

    /// <summary>
    /// Creates a new SQL storage file set backed by the given streams.
    /// </summary>
    /// <param name="data">The storage stream for the data file (<c>.dat</c>).</param>
    /// <param name="journal">The storage stream for the journal file (<c>.log</c>).</param>
    /// <param name="backup">The storage stream for the backup file (<c>.bak</c>).</param>
    /// <param name="name">A name for this storage instance (e.g., database name).</param>
    /// <returns>A new <see cref="SqlStorage"/> ready for use.</returns>
    public static SqlStorage Create(StorageStream data, StorageStream journal, StorageStream backup, string name)
        => Create(data, journal, backup, name, null);

    /// <summary>Creates storage with an explicit or backing-derived durability policy.</summary>
    /// <param name="data">The data storage stream.</param>
    /// <param name="journal">The journal storage stream.</param>
    /// <param name="backup">The backup storage stream.</param>
    /// <param name="name">The storage name.</param>
    /// <param name="durability">The explicit policy, or null to derive it from the backing.</param>
    /// <returns>The initialized storage.</returns>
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

    /// <summary>
    /// Creates a new SQL storage file set backed by arbitrary streams.
    /// </summary>
    /// <param name="data">The data stream (<c>.dat</c>).</param>
    /// <param name="journal">The journal stream (<c>.log</c>).</param>
    /// <param name="backup">The backup stream (<c>.bak</c>).</param>
    /// <param name="name">A name for this storage instance (e.g., database name).</param>
    /// <returns>A new <see cref="SqlStorage"/> ready for use.</returns>
    public static SqlStorage Create(System.IO.Stream data, System.IO.Stream journal, System.IO.Stream backup, string name)
    {
        return Create(new StorageStream(data), new StorageStream(journal), new StorageStream(backup), name);
    }

    /// <summary>
    /// Opens an existing SQL storage file set from the given streams.
    /// </summary>
    /// <param name="data">The storage stream for the data file (<c>.dat</c>).</param>
    /// <param name="journal">The storage stream for the journal file (<c>.log</c>).</param>
    /// <param name="backup">The storage stream for the backup file (<c>.bak</c>).</param>
    /// <param name="checkpointOnOpen">
    /// When true (the default), a journal with records is checkpointed (truncated)
    /// after recovery. The SQL engine passes false so it can run
    /// transaction-recovery analysis over the recovered journal — classification
    /// reads lifecycle records the truncation would destroy — and checkpoints
    /// itself afterwards.
    /// </param>
    /// <returns>A <see cref="SqlStorage"/> loaded from the streams.</returns>
    public static SqlStorage Open(StorageStream data, StorageStream journal, StorageStream backup, bool checkpointOnOpen = true)
        => Open(data, journal, backup, checkpointOnOpen, null);

    /// <summary>Opens storage after resolving durability, before recovery performs any flush.</summary>
    /// <param name="data">The data storage stream.</param>
    /// <param name="journal">The journal storage stream.</param>
    /// <param name="backup">The backup storage stream.</param>
    /// <param name="checkpointOnOpen">Whether to checkpoint the recovered journal.</param>
    /// <param name="durability">The explicit policy, or null to derive it from the backing.</param>
    /// <returns>The opened storage.</returns>
    /// <param name="cancellationToken">Cancels physical recovery between journal records and pages.</param>
    /// <exception cref="OperationCanceledException">Recovery was canceled; streams were disposed and the journal retained.</exception>
    /// <remarks>A read-only data stream opens a recovered probe: original bytes never change and mutations are refused (#1744).</remarks>
    public static SqlStorage Open(StorageStream data, StorageStream journal, StorageStream backup, bool checkpointOnOpen, StorageCommitDurability? durability,
        CancellationToken cancellationToken = default)
    {
        var storage = new SqlStorage(data, journal, backup);
        try
        {
            storage.ConfigureCommitDurability(durability, nameof(SqlStorage));
            storage.OpenExisting(checkpointOnOpen, cancellationToken);
        }
        catch
        {
            storage.Dispose();
            throw;
        }
        return storage;
    }

    /// <summary>
    /// Opens an existing SQL storage file set from arbitrary streams.
    /// </summary>
    /// <param name="data">The data stream (<c>.dat</c>).</param>
    /// <param name="journal">The journal stream (<c>.log</c>).</param>
    /// <param name="backup">The backup stream (<c>.bak</c>).</param>
    /// <param name="checkpointOnOpen">When true (the default), a journal with records is checkpointed after recovery; see the primary overload.</param>
    /// <returns>A <see cref="SqlStorage"/> loaded from the streams.</returns>
    public static SqlStorage Open(System.IO.Stream data, System.IO.Stream journal, System.IO.Stream backup, bool checkpointOnOpen = true)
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
    /// Inserts a row into the specified owner's record chain within a storage
    /// transaction. The SQL engine passes the owning table's object id, giving each
    /// table per-object page locality: scans scoped to the table touch only its own
    /// pages.
    /// </summary>
    /// <param name="transaction">The owning storage transaction.</param>
    /// <param name="ownerId">The owning table's nonzero object id.</param>
    /// <param name="row">The serialized row bytes.</param>
    /// <returns>The page and slot location where the row was written.</returns>
    /// <exception cref="ArgumentException"><paramref name="ownerId"/> is reserved for the catalog.</exception>
    public (PageId PageId, int SlotIndex) InsertRow(StorageTransaction transaction, ulong ownerId, ReadOnlySpan<byte> row)
    {
        if (ownerId == CatalogOwner)
        {
            throw new ArgumentException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.CatalogOwnerReserved, ownerId), nameof(ownerId));
        }
        return InsertRecord(transaction, ownerId, row);
    }

    /// <summary>
    /// Reads a row from the specified page and slot.
    /// </summary>
    /// <param name="pageId">The page containing the row.</param>
    /// <param name="slotIndex">The slot index within the page.</param>
    /// <returns>A copy of the row bytes.</returns>
    /// <exception cref="StorageException">The page cannot be read.</exception>
    public ReadOnlyMemory<byte> ReadRow(PageId pageId, int slotIndex)
    {
        return ReadRecord(pageId, slotIndex);
    }

    /// <summary>
    /// Updates a row at the specified page and slot within a storage transaction.
    /// </summary>
    /// <param name="transaction">The owning storage transaction.</param>
    /// <param name="pageId">The page containing the row.</param>
    /// <param name="slotIndex">The slot index within the page.</param>
    /// <param name="row">The new row bytes.</param>
    /// <exception cref="ArgumentException">The page belongs to the catalog.</exception>
    /// <exception cref="StorageException">The page cannot be read or changed.</exception>
    public void UpdateRow(StorageTransaction transaction, PageId pageId, int slotIndex, ReadOnlySpan<byte> row)
    {
        VerifyRowPage(pageId);
        UpdateRecord(transaction, pageId, slotIndex, row);
    }

    /// <summary>
    /// Deletes a row at the specified page and slot within a storage transaction.
    /// </summary>
    /// <param name="transaction">The owning storage transaction.</param>
    /// <param name="pageId">The page containing the row.</param>
    /// <param name="slotIndex">The slot index within the page.</param>
    /// <exception cref="ArgumentException">The page belongs to the catalog.</exception>
    /// <exception cref="StorageException">The page cannot be read or changed.</exception>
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

    /// <summary>
    /// Flushes all pending changes to the underlying stream.
    /// </summary>
    public void FlushChanges()
    {
        Flush();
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
