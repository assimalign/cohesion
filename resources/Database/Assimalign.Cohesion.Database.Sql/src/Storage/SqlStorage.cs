using System;
using System.Threading;

namespace Assimalign.Cohesion.Database.Sql.Storage;

using Assimalign.Cohesion.Database.Storage;

/// <summary>
/// Provides a row-oriented storage engine built on the shared page-based storage layer.
/// Rows are stored as variable-length byte records in slotted pages.
/// </summary>
/// <remarks>
/// Each <see cref="SqlStorage"/> instance manages three file assets: data (<c>.dat</c>),
/// journal (<c>.log</c>), and backup (<c>.bak</c>). Use the static factory methods
/// <see cref="Create(StorageStream, StorageStream, StorageStream, string)"/> and
/// <see cref="Open(StorageStream, StorageStream, StorageStream)"/> to create or open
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
/// var (page1, slot1) = storage.InsertRow(row1);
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
[global::System.Diagnostics.DebuggerTypeProxy(typeof(global::Assimalign.Cohesion.Database.Sql.Storage.SqlStorage.DebugView))]
public sealed class SqlStorage : Assimalign.Cohesion.Database.Storage.Storage
{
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
    /// Inserts a row with auto-commit semantics using the selected durability policy.
    /// </summary>
    /// <param name="row">The serialized row bytes.</param>
    /// <returns>The page and slot location where the row was written.</returns>
    public (PageId PageId, int SlotIndex) InsertRow(ReadOnlySpan<byte> row)
    {
        return InsertRecord(row);
    }

    /// <summary>
    /// Inserts a row within a storage transaction.
    /// </summary>
    /// <param name="transaction">The owning storage transaction.</param>
    /// <param name="row">The serialized row bytes.</param>
    /// <returns>The page and slot location where the row was written.</returns>
    public (PageId PageId, int SlotIndex) InsertRow(StorageTransaction transaction, ReadOnlySpan<byte> row)
    {
        return InsertRecord(transaction, row);
    }

    /// <summary>
    /// Inserts a row into the specified owner's record chain within a storage
    /// transaction. The SQL engine passes the owning table's object id, giving each
    /// table per-object page locality: scans scoped to the table touch only its own
    /// pages.
    /// </summary>
    /// <param name="transaction">The owning storage transaction.</param>
    /// <param name="ownerId">The owning table's object id; zero is the shared space.</param>
    /// <param name="row">The serialized row bytes.</param>
    /// <returns>The page and slot location where the row was written.</returns>
    public (PageId PageId, int SlotIndex) InsertRow(StorageTransaction transaction, ulong ownerId, ReadOnlySpan<byte> row)
    {
        return InsertRecord(transaction, ownerId, row);
    }

    /// <summary>
    /// Reads a row from the specified page and slot.
    /// </summary>
    /// <param name="pageId">The page containing the row.</param>
    /// <param name="slotIndex">The slot index within the page.</param>
    /// <returns>A copy of the row bytes.</returns>
    public ReadOnlyMemory<byte> ReadRow(PageId pageId, int slotIndex)
    {
        return ReadRecord(pageId, slotIndex);
    }

    /// <summary>
    /// Updates a row at the specified page and slot with auto-commit semantics.
    /// </summary>
    /// <param name="pageId">The page containing the row.</param>
    /// <param name="slotIndex">The slot index within the page.</param>
    /// <param name="row">The new row bytes.</param>
    public void UpdateRow(PageId pageId, int slotIndex, ReadOnlySpan<byte> row)
    {
        UpdateRecord(pageId, slotIndex, row);
    }

    /// <summary>
    /// Updates a row at the specified page and slot within a storage transaction.
    /// </summary>
    /// <param name="transaction">The owning storage transaction.</param>
    /// <param name="pageId">The page containing the row.</param>
    /// <param name="slotIndex">The slot index within the page.</param>
    /// <param name="row">The new row bytes.</param>
    public void UpdateRow(StorageTransaction transaction, PageId pageId, int slotIndex, ReadOnlySpan<byte> row)
    {
        UpdateRecord(transaction, pageId, slotIndex, row);
    }

    /// <summary>
    /// Deletes a row at the specified page and slot with auto-commit semantics.
    /// </summary>
    /// <param name="pageId">The page containing the row.</param>
    /// <param name="slotIndex">The slot index within the page.</param>
    public void DeleteRow(PageId pageId, int slotIndex)
    {
        DeleteRecord(pageId, slotIndex);
    }

    /// <summary>
    /// Deletes a row at the specified page and slot within a storage transaction.
    /// </summary>
    /// <param name="transaction">The owning storage transaction.</param>
    /// <param name="pageId">The page containing the row.</param>
    /// <param name="slotIndex">The slot index within the page.</param>
    public void DeleteRow(StorageTransaction transaction, PageId pageId, int slotIndex)
    {
        DeleteRecord(transaction, pageId, slotIndex);
    }

    /// <summary>
    /// Flushes all pending changes to the underlying stream.
    /// </summary>
    public void FlushChanges()
    {
        Flush();
    }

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
        private readonly global::Assimalign.Cohesion.Database.Sql.Storage.SqlStorage _target;

        public DebugView(global::Assimalign.Cohesion.Database.Sql.Storage.SqlStorage value)
        {
            _target = value;
        }

        public global::Assimalign.Cohesion.Database.Storage.StorageId Id => _target.Id;
        public global::Assimalign.Cohesion.Database.Storage.Name Name => _target.Name;
        public global::Assimalign.Cohesion.Database.Storage.StorageModel Model => _target.Model;
    }
}
