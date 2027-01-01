using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Diagnostics.Tracing;
using System.IO;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Assimalign.Cohesion.Database.Storage;

using Assimalign.Cohesion.Database.Storage.Internal;
using Assimalign.Cohesion.Database.Storage.Units;

/// <summary>
/// Abstract base class for all storage implementations. Manages three file assets
/// (data, journal, backup), page allocation, buffer caching, record-level I/O
/// through slotted pages, and storage-level transactions over the write-ahead log.
/// </summary>
/// <remarks>
/// <para>
/// Derived classes (SQL, Document, Graph, KeyValue, Blob) provide model-specific APIs that
/// delegate to the record operations defined here. All models share the same
/// page-based storage infrastructure operating on the <see cref="Data"/> stream, with
/// a per-database write-ahead log backed by the <see cref="Journal"/> stream. Each logical
/// database an engine manages gets its own instance with isolated file streams.
/// </para>
/// <para>
/// The base is the contract the transaction layer, the indexes and the catalogs program
/// against; there is no interface beside it. Its five leaves live in the model storage
/// assemblies, so the constructor is <c>protected</c>.
/// </para>
/// <para>
/// <b>Durability model (steal / no-force).</b> Record mutations run inside an
/// <see cref="StorageTransaction"/>: the first change of a page since the last checkpoint
/// journals its full image, commit journals the bytes each page changed (a delta) plus a
/// commit record and returns once the journal meets the selected durability policy
/// (storage format 6). Data pages flush lazily: the
/// buffer pool may steal (evict) dirty pages early because the write-ahead gate
/// flushes the journal first, durably when required by that policy, and commit
/// never forces data pages. Opening a storage file replays the
/// journal in order from the checkpoint: every page is rebuilt from its full image and
/// the committed changes after it, which also overwrites uncommitted work that reached
/// the file.
/// </para>
/// <para>
/// Journal records are appended to a user-space buffer (#1252,
/// <see cref="StorageJournal"/>), which drains to the operating system before every commit is
/// acknowledged, in every durability mode, and before the write-ahead gate lets a page through.
/// </para>
/// <para>
/// The file-header page (page 0) is deliberately unlogged (storage format 6, see
/// <see cref="StorageFileHeader"/>): an identity block written once at creation, and two
/// alternating header slots carrying recomputable bookkeeping, the LSN and transaction
/// sequence floors, and the checkpoint anchor (<see cref="CheckpointActiveTransactions"/>).
/// None of it needs the journal: every checkpoint writes a new header generation into the
/// slot that does not hold the newest one and makes it durable before it restarts the
/// journal, and a write torn by a crash leaves the other slot to open from.
/// </para>
/// </remarks>
// Deviates from the repo interface-first rule per design decision: Database engines are concrete-first — abstract bases with protected cores and sealed model leaves (owner, 2026-10-04; database-area.md).
public abstract partial class Storage : IAsyncDisposable, IDisposable
{
    // A rollback repeats a failed page restore: five attempts, with 100 ms of pauses between them.
    private const int restoreAttempts = 5;
    private const int restorePauseMilliseconds = 10;

    private readonly StorageBufferPool _bufferPool;
    // Set while the pages are read as recovery is going to leave them: for the whole life of a storage
    // over a read-only file, and in an open that is checked before recovery writes.
    private StorageRecoveredStream? _recoveredView;
    internal long ProbeRetainedPageBytes => _recoveredView is null ? 0 : _recoveredView.RetainedPageBytes + (long)_bufferPool.Count * Page.Size;
    internal long ProbeIndexedRecordCount => _recoveredView?.IndexedRecordCount ?? 0;
    private readonly StorageFreeSpaceMap _freeSpaceMap;
    private readonly Dictionary<long, StorageTransaction> _pageWriteLocks = new();
    private readonly object _transactionLock = new();
    private readonly StorageGroupCommitGate _groupCommitGate = new();
    private readonly StorageModel _model;

    // Per-owner record chains: which data pages belong to which owner, and each
    // owner's current write page. Rebuilt from page headers on open (the same scan
    // that rebuilds the free-space map), maintained on allocation and release.
    // Page headers on disk stay the source of truth.
    // Releases take _ownerLock inside _transactionLock. Nothing takes
    // _transactionLock while it holds _ownerLock.
    private readonly Dictionary<ulong, SortedSet<long>> _ownerPages = new();
    private readonly Dictionary<ulong, SortedSet<long>> _indexOwnerPages = new();
    private readonly Dictionary<ulong, PageId> _currentWritePages = new();
    private readonly StorageRecordFreeBytes _recordFreeBytes = new();
    private readonly object _ownerLock = new();

    private StoragePageManager? _pageManager;
    private StorageJournal? _journal;
    private long _nextTransactionSequence;
    private int _activeTransactionCount;
    private readonly Dictionary<StorageTransaction, (string Class, long Owner)> _activeBrackets = new();
    private long _checkpointRefusals;

    // The commit durability (a StorageCommitDurability) and the group-commit window in ticks.
    // Written by their setters only, the durability under _transactionLock (owner decision 26 of
    // 2026-10-06): a checkpoint holds that lock throughout, so it reads one value, and a commit
    // or a separate confirmation reads the field once. Commits read without the lock.
    private int _commitDurability = (int)StorageCommitDurability.Synchronous;
    private long _groupCommitWindowTicks = TimeSpan.FromMilliseconds(5).Ticks;

    private StorageId _id;
    private Name _name;
    private bool _disposed;

    // The journal position and sequence counter an existing file set opened at,
    // once recovery finished; null for a file set this instance created. Shutdown
    // compares against it to recognize a storage nothing was written through.
    private (long Lsn, long Sequence)? _openedAt;

    // The checkpoint anchor the newest header generation holds: read at open, replaced by
    // every checkpoint.
    private long[] _checkpointActives = [];

    // Page 0's alternating header slots (storage format 6). Header writes are serialized by
    // _headerLock, which a checkpoint takes inside _transactionLock and nothing takes the
    // other way round. _headerSlot holds the newest durable generation; the next write goes
    // to the other slot, and only a write that reached durable storage moves _headerSlot.
    private readonly object _headerLock = new();
    private int _headerSlot;
    private long _headerGeneration;
    private long _lsnFloor;
    private long _sequenceFloor;

    // The identity block every header slot carries a copy of. When open had to take it from a
    // slot (the identity block on page 0 failed its checksum or magic), the next write to slot 0
    // rewrites page 0's whole leading block with it.
    private byte[] _identity = new byte[StorageFileHeader.ByteSize];
    private bool _identityNeedsRepair;

    // Set when a header write failed after its slot write was issued: that slot may already be
    // the newest generation on the media, so no further header write may run in this process.
    // The failure took the storage offline too (#1268), which is what refuses every later write;
    // the flag records which failure it was (diagnostics and tests).
    private bool _headerFaulted;

    // The checkpoint anchor pages each slot's generation chains, in order. A slot owns its
    // chain alone, so rewriting one slot never touches the pages the other slot reads.
    private readonly List<long>[] _anchorChains = [new List<long>(), new List<long>()];

    // The offline latch until the journal is attached. From then on every path to offline
    // uses the journal's latch. OfflineError reports the first error, the one OnOffline
    // was raised with, for the life of the instance (#1243, #1252, #1268).
    private StorageOfflineException? _offline;

    // The hook raised once when the storage goes offline, and 1 once it was raised.
    private Action<StorageOfflineException>? _onOffline;
    private int _offlineRaised;

    // The storage's place in the event source's current-storages gauge: 0 until a create or an
    // open completes, 1 while it is counted, 2 once the first close uncounted it. _disposed is a
    // plain bool two closes can both read false, so the gauge's transitions go through this.
    private int _gaugeState;

    // The checkpoint size trigger (forwarded to the journal once it exists) and the bookkeeping
    // IsCheckpointDue reads: when the last checkpoint completed (or the storage was created or
    // opened), and the journal's last LSN at that moment.
    private long _checkpointJournalSize;
    private Action? _onCheckpointNeeded;
    private long _lastCheckpointTimestamp = System.Diagnostics.Stopwatch.GetTimestamp();
    private long _lastCheckpointLsn;

    // The redo point (#1253): the LSN of the checkpoint the journal starts at, or the header's LSN
    // floor when that is higher. A page whose LSN is at or below it has no record in the journal,
    // so its first change journals a full page image (invariant P). Written only while no storage
    // transaction is active (open, checkpoint), so a transaction reads one value throughout.
    private long _redoLsn;

    // The pre-images of active storage transactions (#1253): the bytes they keep in memory, the
    // peak of that total, the pre-images spilled to the journal, and the budget past which a
    // transaction spills. A zero budget means the default (PreImageBudget).
    private long _preImageBytes;
    private long _peakPreImageBytes;
    private long _spilledPreImages;
    private long _preImageBudget;

    // Reserve the entire return stack on the first loan. Even a failed commit can
    // give back its buffers without allocating. The cap applies only to idle copies.
    internal const int PreImageBufferLimit = 1024;
    private readonly Stack<byte[]> _preImageBuffers = new();
    private const int compactImageLimit = Page.Size / 2;

    // The debug consistency check (#1253): null unless requested by the environment or a test.
    private bool _consistencyRequested = StorageConsistencyCheck.RequestedByEnvironment;
    private StorageConsistencyCheck? _consistency;

    /// <summary>
    /// The buffer pool capacity a storage gets when its constructor is not given one: 4,096
    /// pages, 32 MiB of page buffers (#1254).
    /// </summary>
    /// <remarks>
    /// The pool allocates its 8 KiB buffers as pages are first loaded, so a storage that touches
    /// fewer pages costs less; a storage under load reaches the capacity and stays there. The
    /// previous default, 128 pages (1 MiB), could not keep a 4 MiB index resident, and random
    /// inserts into one paid a steal and a reload per touch (#1236).
    /// </remarks>
    public const int DefaultBufferPoolCapacity = 4096;

    /// <summary>
    /// The smallest buffer pool, in bytes, an engine accepts for a database: 1 MiB, 128 pages,
    /// the pool every engine ran with before #1254, which holds every page one operation pins at
    /// once with room to spare.
    /// </summary>
    public const long MinimumBufferPoolBytes = 128L * Page.Size;

    /// <summary>
    /// Converts a buffer pool capacity in bytes, as engine options state it, to pages, after
    /// checking it: a whole number of 8 KiB pages, at least <see cref="MinimumBufferPoolBytes"/>,
    /// and no more pages than an <see cref="int"/> counts.
    /// </summary>
    /// <param name="capacityBytes">The capacity in bytes.</param>
    /// <param name="paramName">The name of the option, for the exception.</param>
    /// <returns>The capacity in pages.</returns>
    /// <exception cref="ArgumentOutOfRangeException">The capacity is not a valid pool size.</exception>
    public static int GetBufferPoolPageCount(long capacityBytes, string paramName = "capacityBytes")
    {
        if (capacityBytes < MinimumBufferPoolBytes || capacityBytes % Page.Size != 0 || capacityBytes / Page.Size > int.MaxValue)
        {
            throw new ArgumentOutOfRangeException(paramName, capacityBytes,
                string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.StorageGetBufferPoolPageCountFailure, Page.Size, MinimumBufferPoolBytes, MinimumBufferPoolBytes / Page.Size, (long)int.MaxValue * Page.Size));
        }

        return (int)(capacityBytes / Page.Size);
    }

    /// <summary>
    /// Initializes the storage with the specified backing streams for data, journal, and backup.
    /// </summary>
    /// <param name="model">The storage model the leaf implements; fixed for the life of the instance.</param>
    /// <param name="data">The data stream providing page-level I/O for the <c>.dat</c> file.</param>
    /// <param name="journal">The journal stream for the <c>.log</c> file (write-ahead log).</param>
    /// <param name="backup">The backup stream for the <c>.bak</c> file.</param>
    /// <param name="bufferPoolCapacity">
    /// Maximum number of pages to cache in memory; <see cref="DefaultBufferPoolCapacity"/>
    /// (32 MiB) unless given. <see cref="BufferPoolCapacity"/> changes it later.
    /// </param>
    protected Storage(StorageModel model, StorageStream data, StorageStream journal, StorageStream backup, int bufferPoolCapacity = DefaultBufferPoolCapacity)
    {
        ArgumentNullException.ThrowIfNull(data);
        ArgumentNullException.ThrowIfNull(journal);
        ArgumentNullException.ThrowIfNull(backup);

        _model = model;
        _recoveredView = data.CanWrite ? null : new StorageRecoveredStream(data);
        Data = _recoveredView is null ? data : new StorageStream(_recoveredView);
        Journal = journal;
        Backup = backup;
        _bufferPool = new StorageBufferPool(bufferPoolCapacity) { WriteGuard = GuardWrite, IsReadOnly = _recoveredView is not null };
        _freeSpaceMap = new StorageFreeSpaceMap();
    }

    /// <summary>
    /// Gets the unique identifier for this storage resource.
    /// </summary>
    public StorageId Id => _id;

    /// <summary>
    /// Gets the name of this storage resource.
    /// </summary>
    public Name Name => _name;

    /// <summary>
    /// Gets the storage model implemented within this storage resource.
    /// </summary>
    /// <remarks>
    /// Fixed per storage, so the leaf passes it to the protected constructor and the getter reads
    /// a field (<c>database-area.md</c>, type shape rule 6).
    /// </remarks>
    public StorageModel Model => _model;

    /// <summary>
    /// Gets the data stream providing page-level I/O for the <c>.dat</c> file.
    /// </summary>
    /// <remarks>
    /// All page-based operations (record storage, indexes, catalog metadata) are performed
    /// against this stream through the <see cref="PageManager"/>.
    /// </remarks>
    public StorageStream Data { get; private set; }

    /// <summary>
    /// Gets the journal stream providing sequential I/O for the <c>.log</c> file.
    /// </summary>
    /// <remarks>
    /// The journal stream backs the write-ahead log that guarantees ACID durability.
    /// Transaction records are appended sequentially and flushed on commit.
    /// </remarks>
    public StorageStream Journal { get; }

    /// <summary>
    /// Gets the backup stream for the <c>.bak</c> file.
    /// </summary>
    /// <remarks>
    /// Used for point-in-time backup snapshots. The backup stream is separate from
    /// the data and journal streams to avoid contention during normal operations.
    /// </remarks>
    public StorageStream Backup { get; }

    /// <summary>
    /// Gets the page manager that coordinates page allocation, retrieval, and flushing
    /// against the <see cref="Data"/> stream.
    /// </summary>
    public StoragePageManager PageManager =>
        _pageManager ?? throw new InvalidOperationException(ErrorMessages.StorageFailure);

    /// <summary>
    /// Gets the buffer pool that caches pages in memory with pin-counting and clock eviction.
    /// Only the storage itself and its own tests read it.
    /// </summary>
    internal StorageBufferPool BufferPool =>
        _bufferPool ?? throw new InvalidOperationException(ErrorMessages.StorageFailure);

    /// <summary>
    /// Gets the free space map that tracks allocated and free pages in the data file.
    /// </summary>
    public StorageFreeSpaceMap FreeSpaceMap =>
        _freeSpaceMap ?? throw new InvalidOperationException(ErrorMessages.StorageFailure);

    /// <summary>
    /// Gets or sets the number of pages the buffer pool may hold; 8 KiB each
    /// (<see cref="DefaultBufferPoolCapacity"/> unless the constructor was given another).
    /// </summary>
    /// <remarks>
    /// Resizing waits for in-flight pool I/O to drain. Shrinking evicts clock-selected unpinned pages,
    /// writing dirty ones back first through the write-ahead gate, until the resident pages fit.
    /// Engines set it from their buffer-pool option right after a storage is created or opened,
    /// before any work runs on it.
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">The value is less than one page.</exception>
    /// <exception cref="StorageIOException">More pages than the new capacity are pinned; the pool is unchanged.</exception>
    public int BufferPoolCapacity
    {
        get => _bufferPool.Capacity;
        set => _bufferPool.Resize(value, Data);
    }

    /// <summary>
    /// Gets the number of bytes the journal holds since its last restart, the records still in
    /// its append buffer included (#1252): what the next checkpoint discards, and what a recovery
    /// reads once the buffer has drained. Zero before the storage is initialized.
    /// </summary>
    public long JournalLength => _journal?.Length ?? 0;

    /// <summary>
    /// Gets the journal bytes appended since the last completed checkpoint, excluding its
    /// checkpoint record. Before the first checkpoint, includes the whole journal.
    /// </summary>
    /// <remarks>A concurrent checkpoint can make this advisory count briefly stale.</remarks>
    public long JournalBytesSinceCheckpoint => _journal?.BytesSinceCheckpoint ?? 0;

    /// <summary>
    /// Gets or sets the appended journal bytes at which the storage asks for a checkpoint
    /// (#1254): the first append that takes <see cref="JournalBytesSinceCheckpoint"/> to this size or past it
    /// invokes <see cref="OnCheckpointNeeded"/>, once per checkpoint cycle, and
    /// <see cref="IsCheckpointDue"/> tests <see cref="JournalBytesSinceCheckpoint"/> so the
    /// completed checkpoint record alone never makes storage due. Zero (the default) disables
    /// the size trigger.
    /// </summary>
    /// <remarks>
    /// PostgreSQL requests a checkpoint the same way once the WAL written since the last redo
    /// point passes its share of <c>max_wal_size</c> (<c>XLogCheckpointNeeded</c> and
    /// <c>RequestCheckpoint(CHECKPOINT_CAUSE_XLOG)</c> in <c>XLogWrite</c>,
    /// <c>src/backend/access/transam/xlog.c:2358-2367</c>, <c>2579-2584</c>).
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">The value is negative.</exception>
    public long CheckpointJournalSize
    {
        get => Volatile.Read(ref _checkpointJournalSize);
        set
        {
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            Volatile.Write(ref _checkpointJournalSize, value);
            _journal?.ConfigureCheckpointTrigger(value, _onCheckpointNeeded);
        }
    }

    /// <summary>
    /// Gets or sets the hook invoked when an append takes <see cref="JournalBytesSinceCheckpoint"/> to
    /// <see cref="CheckpointJournalSize"/> or past it, so an engine's checkpoint worker can be
    /// woken. Invoked outside storage locks, at most once per checkpoint cycle.
    /// </summary>
    public Action? OnCheckpointNeeded
    {
        get => _onCheckpointNeeded;
        set
        {
            _onCheckpointNeeded = value;
            _journal?.ConfigureCheckpointTrigger(CheckpointJournalSize, value);
        }
    }

    /// <summary>
    /// Gets the error that took this storage offline, or null while it is online: a durable
    /// flush of its journal or its data file failed (#1243), a write of the journal's append
    /// buffer did (#1252), a write of its file header failed after the header slot write was
    /// issued (#1268), restoring a page of a rolled-back transaction kept failing, or its engine gave
    /// up on it because a background worker's work on it kept failing or its journal passed the
    /// engine's cap (owner decision 25;
    /// <see cref="TakeOffline(StorageOfflineCause, string, Exception)"/>). Once set it stays set
    /// for the life of this instance, and it is the error
    /// <see cref="OnOffline"/> was raised with: when two failures race, the first is kept and the
    /// later one is refused with it. Only reopening the storage, which runs recovery, brings the
    /// file set back.
    /// </summary>
    /// <remarks>
    /// While offline the storage writes nothing: every journal append, flush and checkpoint,
    /// every page write-back and file extension, every header write, every new storage
    /// transaction and every record change throws <see cref="StorageOfflineException"/>, and
    /// closing it writes nothing either. Reads of resident and on-disk pages still work; the
    /// engines refuse every operation of an offline database before it reaches the storage.
    /// </remarks>
    public StorageOfflineException? OfflineError => _journal?.OfflineError ?? Volatile.Read(ref _offline);

    /// <summary>
    /// Gets whether a failure took this storage offline (see <see cref="OfflineError"/>).
    /// </summary>
    public bool IsOffline => OfflineError is not null;

    /// <summary>
    /// Takes this storage offline because its engine gave up on it (owner decision 25 of
    /// 2026-10-06): a background worker's work on the storage failed as many times in a row as the
    /// engine allows, or the journal grew past the engine's hard cap while its checkpoints kept
    /// failing. The storage goes offline exactly as after a failed durable flush: nothing more is
    /// written to either file, <see cref="OnOffline"/> is raised once, and only a reopen, whose
    /// recovery reads the journal, brings the file set back.
    /// </summary>
    /// <param name="cause">
    /// The engine's cause, naming the worker whose work kept failing or the journal cap:
    /// <see cref="StorageOfflineCause.CheckpointFailures"/>,
    /// <see cref="StorageOfflineCause.PageWriteBackFailures"/>,
    /// <see cref="StorageOfflineCause.WriteAheadFlushFailures"/>,
    /// <see cref="StorageOfflineCause.VersionPurgeFailures"/> or
    /// <see cref="StorageOfflineCause.JournalSizeLimit"/>.
    /// </param>
    /// <param name="reason">What the engine gave up on, naming the worker, for the message.</param>
    /// <param name="failure">The worker's last failure: the inner exception of <see cref="OfflineError"/>.</param>
    /// <returns>
    /// True when this call took the storage offline; false when it was offline already, whose
    /// first error <see cref="OfflineError"/> keeps reporting.
    /// </returns>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="cause"/> is a failure of the storage's own device operations
    /// (<see cref="StorageOfflineCause.JournalFlush"/>, <see cref="StorageOfflineCause.DataFlush"/>,
    /// <see cref="StorageOfflineCause.HeaderWrite"/> or <see cref="StorageOfflineCause.PageRestore"/>),
    /// which only the storage reports.
    /// </exception>
    /// <exception cref="ArgumentException"><paramref name="reason"/> is null, empty or white space.</exception>
    /// <exception cref="ArgumentNullException"><paramref name="failure"/> is null.</exception>
    /// <remarks>
    /// Called outside every storage lock. It waits for the journal's medium lock, then latches
    /// under its append lock, so it still waits for an in-flight fsync; an engine
    /// therefore calls it on a thread of its own, never on a background worker's, whose other
    /// databases would wait with it. If the storage is already offline, the call returns
    /// at once without taking the journal's lock.
    /// </remarks>
    public bool TakeOffline(StorageOfflineCause cause, string reason, Exception failure)
    {
        if (!StorageOfflineException.IsEngineCause(cause))
        {
            throw new ArgumentOutOfRangeException(nameof(cause), cause,
                ErrorMessages.StorageTakeOfflineFailure);
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        ArgumentNullException.ThrowIfNull(failure);
        if (IsOffline)
        {
            return false;
        }

        var offline = StorageOfflineException.EngineGaveUp(cause, reason, failure);
        return ReferenceEquals(GoOffline(offline), offline);
    }

    /// <summary>
    /// Gets or sets the hook invoked once with <see cref="OfflineError"/> when the storage
    /// goes offline, including when its engine calls
    /// <see cref="TakeOffline(StorageOfflineCause, string, Exception)"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Raised by the call that took the storage offline, before that call returns or throws, so
    /// whoever sees the failure sees it after the hook ran. It runs outside this storage's
    /// journal and group-commit locks, but the failing call may hold the storage's header,
    /// transaction or buffer-pool lock, or the page latches of the structures a rollback
    /// restores. A handler may end the database's lock waits through
    /// the transaction coordinator's <c>AbandonLockWaits</c>, which does no lock-table work on
    /// the calling thread. It must never call back into the storage or throw.
    /// </para>
    /// <para>
    /// Set it before the storage does any work; a storage already offline when it is set does
    /// not raise it again.
    /// </para>
    /// </remarks>
    public Action<StorageOfflineException>? OnOffline
    {
        get => Volatile.Read(ref _onOffline);
        set => Volatile.Write(ref _onOffline, value);
    }

    /// <summary>
    /// Raises <see cref="OnOffline"/> once, whichever path took the storage offline first.
    /// </summary>
    /// <param name="error">The error that took the storage offline.</param>
    private void RaiseOffline(StorageOfflineException error)
    {
        if (Interlocked.Exchange(ref _offlineRaised, 1) == 0)
        {
            StorageEventSource.Log.StorageOffline(this, error);
            OnOffline?.Invoke(error);
        }
    }

    /// <summary>
    /// Reports whether this storage should be checkpointed now: it is online, and either the
    /// <see cref="JournalBytesSinceCheckpoint"/> reached <see cref="CheckpointJournalSize"/> (when that is set), or
    /// <paramref name="interval"/> has passed since the last checkpoint (or since the storage
    /// was created or opened) and something was written to the journal since then.
    /// </summary>
    /// <param name="interval">The time backstop: the longest a written journal waits for a checkpoint.</param>
    /// <returns>True when a checkpoint is due.</returns>
    /// <remarks>
    /// The size trigger bounds recovery time and journal disk use under load; the time backstop
    /// bounds them for a slow trickle of writes, as PostgreSQL's <c>checkpoint_timeout</c> does
    /// (<c>CheckpointerMain</c>, <c>src/backend/postmaster/checkpointer.c:405-412</c>). Like
    /// PostgreSQL, which skips a checkpoint when no important WAL was written since the last one
    /// (<c>CreateCheckPoint</c>, <c>src/backend/access/transam/xlog.c:7759-7775</c>), an idle
    /// storage is not checkpointed by time alone.
    /// </remarks>
    public bool IsCheckpointDue(TimeSpan interval)
    {
        if (_journal is not { } journal || IsOffline)
        {
            return false;
        }

        long threshold = CheckpointJournalSize;
        if (threshold > 0 && JournalBytesSinceCheckpoint >= threshold)
        {
            return true;
        }

        return interval != TimeSpan.MaxValue && journal.LastLsn > Volatile.Read(ref _lastCheckpointLsn)
            && System.Diagnostics.Stopwatch.GetElapsedTime(Volatile.Read(ref _lastCheckpointTimestamp)) >= interval;
    }

    /// <summary>
    /// Gets the write-ahead log for this storage instance.
    /// </summary>
    /// <remarks>
    /// Available to derived classes and the transaction layer for logical operation
    /// records. Physical durability (page images, commit records, recovery) is
    /// managed by the storage transaction scope — derived classes should not append
    /// page images directly.
    /// </remarks>
    protected StorageJournal WriteAheadLog =>
        _journal ?? throw new InvalidOperationException(ErrorMessages.StorageFailure);

    /// <summary>
    /// Gets the logical transaction sequences the last checkpoint recorded as in flight,
    /// as the file header's checkpoint anchor holds them: read when an existing file set
    /// opens, and replaced by every checkpoint.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A checkpoint retires the begin records of the logical transactions still in flight
    /// while their row versions stay in the data pages. A torn first frame can leave no
    /// verifiable journal record naming them. To prevent those versions from being read
    /// as committed, the checkpoint first writes the same list into a new generation
    /// of page 0 and makes it durable before restarting the journal.
    /// </para>
    /// <para>
    /// The transaction layer passes only its writers — transactions that can have stamped
    /// row versions or still owe an undo; a reader stamps nothing and needs no entry — and
    /// the anchor has no capacity limit: a header slot holds the first sequences itself and
    /// chains <see cref="PageType.CheckpointAnchor"/> pages for the rest (storage format 6).
    /// </para>
    /// <para>
    /// The transaction layer's recovery treats every sequence listed here exactly like one
    /// listed in a checkpoint record: aborted, unless the journal holds its commit record
    /// (<c>TransactionRecovery.Analyze</c> in <c>Database.Transactions</c>). Page 0 is not
    /// journaled, so the list survives only through that durable write; an open whose
    /// checkpoint is not deferred replaces it before anyone reads it, as it restarts the
    /// journal.
    /// </para>
    /// </remarks>
    public IReadOnlyList<long> CheckpointActiveTransactions => Volatile.Read(ref _checkpointActives);

    /// <summary>
    /// Gets the newest durable header generation, the slot of page 0 holding it, the LSN
    /// floor it persisted and its checkpoint anchor chain (diagnostics and tests).
    /// </summary>
    internal (long Generation, int Slot, long LsnFloor, IReadOnlyList<long> AnchorChain) HeaderState
    {
        get
        {
            lock (_headerLock)
            {
                return (_headerGeneration, _headerSlot, _lsnFloor, _anchorChains[_headerSlot].ToArray());
            }
        }
    }

    /// <summary>
    /// Gets whether open took the identity from a header slot because page 0's identity block
    /// did not verify, and the next write to slot 0 has yet to restore it (diagnostics and tests).
    /// </summary>
    internal bool IdentityRepairPending
    {
        get
        {
            lock (_headerLock)
            {
                return _identityNeedsRepair;
            }
        }
    }

    /// <summary>Gets whether a storage-level transaction is active; a checkpoint is refused while true.</summary>
    /// <remarks>Engine plumbing for checkpoint retry admission. A transaction may begin immediately after this read.</remarks>
    public bool HasActiveTransactions => Volatile.Read(ref _activeTransactionCount) != 0;

    /// <summary>
    /// Gets the number of storage-level transactions begun and not yet completed (diagnostics and
    /// tests): a checkpoint runs only while it is zero.
    /// </summary>
    internal int ActiveTransactions
    {
        get
        {
            lock (_transactionLock)
            {
                return _activeTransactionCount;
            }
        }
    }

    /// <summary>
    /// Gets whether an active transaction holds the page's write lock (diagnostics and tests).
    /// </summary>
    /// <param name="pageId">The page.</param>
    internal bool IsPageWriteLocked(PageId pageId)
    {
        lock (_transactionLock)
        {
            return _pageWriteLocks.ContainsKey((long)pageId);
        }
    }

    /// <summary>
    /// Gets whether a header write failed after its slot write was issued, which took this
    /// instance offline until the storage is reopened (diagnostics and tests).
    /// </summary>
    internal bool HeaderFaulted
    {
        get
        {
            lock (_headerLock)
            {
                return _headerFaulted;
            }
        }
    }

    /// <summary>
    /// At the minimum, 24 MiB allows more than 2,600 page copies including the table
    /// reserve. Another 16 MiB admits compact images after that.
    /// </summary>
    internal const long MinimumPreImageBudget = 40L * 1024 * 1024;

    /// <summary>
    /// Gets or sets the budget for admitting pre-images, including their table.
    /// The table can grow past it when even spilled locations need more space.
    /// Zero selects five quarters of the pool size, at least <see cref="MinimumPreImageBudget"/>.
    /// A test override sets a single limit for copies and runs. Set it only while no
    /// storage transaction is active.
    /// </summary>
    internal long PreImageBudget
    {
        get
        {
            long configured = Volatile.Read(ref _preImageBudget);
            return configured > 0
                ? configured
                : Math.Max(MinimumPreImageBudget, (long)_bufferPool.Capacity * Page.Size * 5 / 4);
        }
        set
        {
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            Volatile.Write(ref _preImageBudget, value);
        }
    }

    internal int RetainedPreImageBuffers
    {
        get { lock (_transactionLock) { return _preImageBuffers.Count; } }
    }

    /// <summary>
    /// Gets the bytes the pre-images of the active storage transactions keep in memory
    /// (diagnostics and tests).
    /// </summary>
    internal long PreImageBytes => Interlocked.Read(ref _preImageBytes);

    /// <summary>
    /// Gets the most bytes the pre-images of active storage transactions held in memory at once
    /// since the storage was opened or created (diagnostics and tests).
    /// </summary>
    internal long PeakPreImageBytes => Interlocked.Read(ref _peakPreImageBytes);

    /// <summary>
    /// Gets the number of pre-images spilled to the journal since the storage was opened or
    /// created (diagnostics and tests).
    /// </summary>
    internal long SpilledPreImages => Interlocked.Read(ref _spilledPreImages);

    /// <summary>
    /// Gets the redo point: the LSN at or below which a page has no record in the journal, so its
    /// next change journals a full page image first (diagnostics and tests).
    /// </summary>
    internal long RedoLsn => Volatile.Read(ref _redoLsn);

    /// <summary>
    /// Gets the debug consistency check, or null while it is off (tests).
    /// </summary>
    internal StorageConsistencyCheck? ConsistencyCheck => _consistency;

    /// <summary>
    /// Turns the debug consistency check on (<see cref="StorageConsistencyCheck"/>), as the
    /// <c>COHESION_STORAGE_CONSISTENCY_CHECKS</c> environment variable does for every storage of a
    /// process. Call it while no storage transaction is active; pages imaged before it was turned
    /// on get their shadows from the journal when next touched.
    /// </summary>
    internal void EnableConsistencyChecks()
    {
        _consistencyRequested = true;
        if (_journal is { } journal && _consistency is null)
        {
            StartConsistencyCheck(journal);
        }
    }

    /// <summary>
    /// Creates the debug consistency check over the journal and hooks its write-back audit into
    /// the buffer pool.
    /// </summary>
    private void StartConsistencyCheck(StorageJournal journal)
    {
        var check = new StorageConsistencyCheck(journal);
        _consistency = check;
        _bufferPool.WriteBackAudit = (pageId, pageLsn) => check.CheckWriteBack(pageId, pageLsn, Volatile.Read(ref _redoLsn));
    }

    /// <summary>
    /// Gets or sets how commits reach stable storage. The default,
    /// <see cref="StorageCommitDurability.Synchronous"/>, waits for a durable journal
    /// prefix covering the commit. <see cref="StorageCommitDurability.Grouped"/> batches
    /// concurrent commits behind one durable flush performed by a flush worker
    /// (see <see cref="FlushPendingCommits"/>). Both modes acknowledge a commit only
    /// after its records are durable. <see cref="StorageCommitDurability.None"/>
    /// retains the same commit records without requesting or claiming durability.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Before the storage is initialized any change is allowed. Each model storage's
    /// <c>Create</c>/<c>Open</c> resolves the setting through
    /// <see cref="ConfigureCommitDurability"/> before it initializes the storage; the Sql and
    /// KeyValuePair engines then apply the same option again to the initialized storage, which never
    /// changes the value (owner decision 26 of 2026-10-06).
    /// </para>
    /// <para>
    /// Once it is initialized, the two durable modes may replace each other at any time,
    /// transactions active or not, as PostgreSQL's <c>synchronous_commit</c> may
    /// (<c>PGC_USERSET</c>, <c>src/backend/utils/misc/guc_parameters.dat:2973</c>): "the behavior
    /// for any one transaction is determined by the setting in effect when it commits"
    /// (<c>doc/src/sgml/config.sgml:3458-3460</c>; <c>RecordTransactionCommit</c> reads it once,
    /// <c>src/backend/access/transam/xact.c:1540-1542</c>). Here a commit reads it once, when its
    /// storage bracket starts to commit, and uses that one value for its durability check and its
    /// wait. A separate <see cref="StorageTransaction.ConfirmCommit"/> reads it once when
    /// called. Both <see cref="EnsureCommitDurable"/> and <see cref="EnsureCommitDurableAsync"/>
    /// do the same for a logical commit record.
    /// Both durable modes flush the data file and the journal alike and differ only in who issues a
    /// commit's fsync, so a checkpoint is durable under either. The setter takes the lock a
    /// checkpoint holds throughout, so a change waits for a running checkpoint and a checkpoint
    /// reads one value from start to end.
    /// </para>
    /// <para>
    /// <see cref="StorageCommitDurability.None"/> is fixed once the storage is initialized: a change
    /// into it or out of it is refused, and setting the current value stays allowed.
    /// <c>None</c> is PostgreSQL's <c>fsync = off</c>, not <c>synchronous_commit = off</c>
    /// (<c>config.sgml:3412-3418</c> contrasts the two): a checkpoint under it truncates the
    /// journal without flushing the data file durably, so the truncation can reach the media ahead
    /// of the pages it stands for. Entering it would expose every commit acknowledged durable before
    /// the change to that truncation: a logical commit still waiting under the durable mode would
    /// make the truncation durable with its own fsync while the pages stay volatile, and a power loss
    /// would then take that commit and the earlier ones with it. Leaving it, the first durable
    /// journal flush would do the same to a truncation made under <c>None</c>. PostgreSQL changes <c>fsync</c> only through its configuration file
    /// (<c>PGC_SIGHUP</c>, <c>guc_parameters.dat:1117</c>; <c>config.sgml:3375-3376</c>), warns that
    /// turning it off risks "unrecoverable data corruption" (<c>config.sgml:3339-3341</c>), and
    /// forces all modified buffers to durable storage before it is turned back on
    /// (<c>config.sgml:3360-3365</c>). The equivalent here is a reopen with the new mode configured
    /// before the open; a durable open's recovery checkpoint flushes the data file durably before it
    /// truncates the journal.
    /// </para>
    /// <para>
    /// The setter does not check that the backing store can flush durably; a commit asking for a
    /// durability its journal cannot provide is refused before anything is journaled (#1018).
    /// </para>
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">The value is not a defined durability mode.</exception>
    /// <exception cref="InvalidOperationException">
    /// The storage is initialized, and the value enters or leaves
    /// <see cref="StorageCommitDurability.None"/>.
    /// </exception>
    public StorageCommitDurability CommitDurability
    {
        get => (StorageCommitDurability)Volatile.Read(ref _commitDurability);
        set
        {
            if (value is not (StorageCommitDurability.Synchronous or StorageCommitDurability.Grouped or StorageCommitDurability.None))
            {
                throw new ArgumentOutOfRangeException(nameof(value), value, ErrorMessages.StorageFailure2);
            }

            lock (_transactionLock)
            {
                var current = (StorageCommitDurability)_commitDurability;
                if (_journal is not null
                    && (current == StorageCommitDurability.None) != (value == StorageCommitDurability.None))
                {
                    throw new InvalidOperationException(
                        string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.StorageFailure3, _name, current, value));
                }

                Volatile.Write(ref _commitDurability, (int)value);
            }
        }
    }

    /// <summary>
    /// Gets whether both the data and journal handles can flush to durable storage.
    /// The backup handle does not participate in commit or checkpoint durability.
    /// </summary>
    public bool SupportsDurableFlush => Data.SupportsDurableFlush && Journal.SupportsDurableFlush;

    /// <summary>
    /// Resolves an unset durability choice from the backing handles, or validates
    /// an explicit choice before an engine begins using this storage.
    /// </summary>
    /// <param name="durability">The explicit choice, or null to derive the default.</param>
    /// <param name="storageName">The store name used in configuration errors.</param>
    /// <exception cref="NotSupportedException">An explicit durable setting cannot be provided by the backing store.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The setting is not a defined durability mode.</exception>
    /// <exception cref="InvalidOperationException">
    /// Called after initialization with a setting that enters or leaves
    /// <see cref="StorageCommitDurability.None"/> (see <see cref="CommitDurability"/>).
    /// </exception>
    public void ConfigureCommitDurability(StorageCommitDurability? durability, string storageName)
    {
        var resolved = durability ?? (SupportsDurableFlush
            ? StorageCommitDurability.Synchronous
            : StorageCommitDurability.None);

        if (resolved is not (StorageCommitDurability.Synchronous or StorageCommitDurability.Grouped or StorageCommitDurability.None))
        {
            throw new ArgumentOutOfRangeException(nameof(durability), durability, ErrorMessages.StorageFailure2);
        }

        if (resolved != StorageCommitDurability.None && !SupportsDurableFlush)
        {
            throw new NotSupportedException(
                string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.ConfigureCommitDurabilityNotSupported, storageName, resolved));
        }

        CommitDurability = resolved;
    }

    /// <summary>
    /// Applies this storage's durability policy to an already appended commit
    /// record. Non-durable mode makes no durable request or promise, but it still drains the
    /// journal's append buffer through the record, so a process crash never loses a commit
    /// that was acknowledged (#1252).
    /// </summary>
    /// <param name="lsn">The appended commit record's log sequence number.</param>
    /// <remarks>
    /// Reads <see cref="CommitDurability"/> once: the setting in effect when the call starts
    /// decides the whole wait, whatever a concurrent change sets.
    /// </remarks>
    /// <exception cref="StorageOfflineException">
    /// The storage is offline, or the drain or durable flush this call made failed and took it
    /// offline.
    /// </exception>
    public void EnsureCommitDurable(long lsn)
    {
        if (_journal is null)
        {
            throw new InvalidOperationException(ErrorMessages.StorageFailure);
        }

        AwaitCommitDurable(lsn, CommitDurability);
    }

    /// <summary>
    /// Confirms an appended commit under the policy in effect when this call starts.
    /// In synchronous mode a concurrent flush can serve the caller without blocking it.
    /// </summary>
    /// <remarks>Await the task once. A caller that blocks calls <see cref="EnsureCommitDurable"/>.</remarks>
    /// <param name="lsn">The appended commit record's log sequence number.</param>
    /// <returns>The durability wait, already complete in grouped and non-durable modes.</returns>
    /// <exception cref="InvalidOperationException">The storage has no journal.</exception>
    /// <exception cref="StorageOfflineException">Confirmation failed or the storage is offline.</exception>
    /// <exception cref="ObjectDisposedException">The journal closed before confirmation.</exception>
    public ValueTask EnsureCommitDurableAsync(long lsn)
    {
        var journal = _journal ?? throw new InvalidOperationException(ErrorMessages.StorageFailure);
        var durability = CommitDurability;
        if (durability == StorageCommitDurability.Synchronous) { return journal.EnsureDurableAsync(lsn); }
        AwaitCommitDurable(lsn, durability);
        return default;
    }

    /// <summary>
    /// Confirms the journal through its last record when at least <paramref name="byteLimit"/>
    /// bytes have accumulated since the last durable flush.
    /// </summary>
    /// <param name="byteLimit">The positive number of pending journal bytes that triggers a wait.</param>
    /// <remarks>
    /// An operation that commits many brackets without waiting calls this between brackets.
    /// Checking after each bracket leaves a later commit at most the limit plus one bracket
    /// to sync from that work. The check includes all writers on this storage. The operation
    /// still needs a waiting commit before it publishes its changes.
    /// <para>
    /// Reads <see cref="CommitDurability"/> once. Below the limit or under
    /// <see cref="StorageCommitDurability.None"/> the call returns without waiting or draining.
    /// </para>
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="byteLimit"/> is zero or negative.</exception>
    /// <exception cref="InvalidOperationException">The storage has no journal.</exception>
    /// <exception cref="StorageOfflineException">
    /// Confirmation failed. The storage is offline and <see cref="StorageOfflineException.CommitRecordWritten"/>
    /// is set because the commit records are already in the journal.
    /// </exception>
    public void ConfirmPendingCommits(long byteLimit)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(byteLimit);
        var durability = CommitDurability;
        if (durability == StorageCommitDurability.None) { return; }
        var journal = WriteAheadLog;
        if (journal.PendingBytes < byteLimit) { return; }
        long target = journal.LastLsn;
        try
        {
            if (journal.DurableLsn < target) { AwaitCommitDurable(target, durability); }
        }
        catch (Exception failure)
        {
            // A failed group notification also leaves the appended commits unconfirmed.
            throw StorageOfflineException.CommitUnconfirmed(FenceCommitFailure(failure));
        }
    }

    /// <summary>
    /// Applies one durability setting, read once by the caller, to an appended commit record.
    /// </summary>
    /// <param name="lsn">The appended commit record's log sequence number.</param>
    /// <param name="durability">The setting the commit read.</param>
    private void AwaitCommitDurable(long lsn, StorageCommitDurability durability)
    {
        switch (durability)
        {
            case StorageCommitDurability.None:
                // The record leaves the process before the commit is acknowledged, as it did when
                // every append was its own write: only a power loss can take it now.
                _journal!.EnsureWritten(lsn);
                return;
            case StorageCommitDurability.Grouped:
                _groupCommitGate.AwaitDurable(lsn, GroupCommitWindow, _journal!);
                return;
            case StorageCommitDurability.Synchronous:
                _journal!.EnsureDurable(lsn);
                return;
            default:
                // The setter accepts only defined values.
                throw new InvalidOperationException(string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.StorageAwaitCommitDurableFailure, durability));
        }
    }

    /// <summary>
    /// The longest <see cref="GroupCommitWindow"/>: the longest timeout a monitor wait takes,
    /// <see cref="int.MaxValue"/> milliseconds (about 24.8 days).
    /// </summary>
    public static readonly TimeSpan MaximumGroupCommitWindow = TimeSpan.FromMilliseconds(int.MaxValue);

    /// <summary>
    /// Gets or sets the bounded window a grouped commit waits for the flush worker
    /// before flushing inline itself. Only meaningful when
    /// <see cref="CommitDurability"/> is <see cref="StorageCommitDurability.Grouped"/>.
    /// </summary>
    /// <remarks>
    /// Zero makes every grouped commit flush inline at once. Each wait reads the window once, so
    /// a change applies from the next grouped commit; a commit already waiting keeps its window.
    /// The bound is a <see cref="Monitor.Wait(object, TimeSpan)"/> timeout's: a longer window
    /// failed the waiting commit after its record was journaled, leaving it unconfirmed (owner
    /// decision 26 of 2026-10-06).
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">
    /// The value is negative or longer than <see cref="MaximumGroupCommitWindow"/>.
    /// </exception>
    public TimeSpan GroupCommitWindow
    {
        get => TimeSpan.FromTicks(Volatile.Read(ref _groupCommitWindowTicks));
        set
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(value, TimeSpan.Zero);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(value, MaximumGroupCommitWindow);
            Volatile.Write(ref _groupCommitWindowTicks, value.Ticks);
        }
    }

    /// <summary>
    /// Gets or sets the hook invoked when a grouped commit registers for durability,
    /// so an engine-level flush worker can be woken. Invoked outside storage locks.
    /// </summary>
    public Action? OnCommitPending
    {
        get => _groupCommitGate.CommitPending;
        set => _groupCommitGate.CommitPending = value;
    }

    /// <summary>
    /// Creates a new storage file set with the specified name, writing the file header
    /// and allocating the first data page.
    /// </summary>
    /// <param name="name">The name for this storage instance.</param>
    protected unsafe void InitializeNew(Name name)
    {
        _name = name;
        _id = StorageId.NewId();
        NameComponents();
        _pageManager = new StoragePageManager(Data, _bufferPool, _freeSpaceMap) { WroteOutsideJournal = ForgetShadow };
        AttachJournal();

        // Page 0: the identity block and header slot 0 at generation 1 (slot 1 stays zero,
        // which never verifies). Written directly — page 0 never enters the buffer pool, and
        // the page manager reserves it.
        StorageHeaderPage.ComposeIdentity(_identity, _id, _name, Model, DateTime.UtcNow.Ticks);
        var headerPage = new byte[Page.Size];
        StorageHeaderPage.ComposePageStart(headerPage, _identity);
        StorageHeaderPage.WriteSlot(
            headerPage.AsSpan(StorageHeaderPage.Slot0Offset, StorageHeaderPage.SlotSize),
            new StorageHeaderSlot(
                Generation: 1,
                LsnFloor: 0,
                SequenceFloor: 0,
                TotalPageCount: 2,
                FreePageCount: 0,
                ModifiedAtUtcTicks: DateTime.UtcNow.Ticks,
                AnchorCount: 0,
                AnchorInlineCount: 0,
                AnchorChainHead: 0,
                AnchorChainPageCount: 0),
            _identity,
            ReadOnlySpan<long>.Empty);

        // Allocate first data page (page 1) — the shared (owner-zero) space's
        // initial write page.
        var dataHandle = _pageManager.AllocatePage(PageType.Data);
        var slotted = new SlottedPage(dataHandle.Page);
        slotted.Initialize();
        dataHandle.MarkDirty();
        RegisterOwnerPage(0, dataHandle.Id, empty: true);
        dataHandle.Dispose();

        // Allocation extended the file to both pages. A verified header must prove that
        // page 1 reached the medium first, even when the first commit precedes any checkpoint.
        try
        {
            if (_bufferPool.FlushSome(Data, 1) != 1) { throw new StorageIOException(ErrorMessages.PinnedDirtyPages); }
            FlushData();
            Data.WritePage((PageId)0L, headerPage);
            FlushData();
        }
        catch
        {
            // No storage was returned to the caller. Release its handles without a
            // shutdown checkpoint that could publish a partially initialized file.
            _pageManager = null;
            Dispose();
            throw;
        }

        _headerSlot = 0;
        _headerGeneration = 1;
        _consistency?.AllWrittenBack();
        MarkCheckpointed();

        // The journal is empty and every page carries LSN zero: each one's first change journals a
        // full page image.
        Volatile.Write(ref _redoLsn, _journal!.LastLsn);

        CountOpen();
        StorageEventSource.Log.StorageCreated(this);
    }

    /// <summary>
    /// Hands the storage's name to the buffer pool and the group-commit gate, which report it as
    /// the <c>database</c> of their events (<see cref="StorageEventSource"/>): once
    /// <see cref="InitializeNew"/> or <see cref="OpenExisting"/> has learned it.
    /// </summary>
    private void NameComponents()
    {
        _bufferPool.StorageName = _name;
        _groupCommitGate.StorageName = _name;
    }

    /// <summary>
    /// Counts the storage in the event source's <c>current-storages</c> gauge once its create or
    /// open completed.
    /// </summary>
    private void CountOpen()
    {
        if (_recoveredView is null && Interlocked.CompareExchange(ref _gaugeState, 1, 0) == 0)
        {
            StorageEventSource.Log.CountStorageOpened();
        }
    }

    /// <summary>
    /// Uncounts the storage from the <c>current-storages</c> gauge and writes its close, on the first
    /// close of a storage that was counted; a storage whose create or open failed was never counted.
    /// </summary>
    /// <param name="closing">The timestamp <see cref="StorageEventSource.StorageClosing"/> returned.</param>
    private void ReportClosed(long closing)
    {
        if (Interlocked.CompareExchange(ref _gaugeState, 2, 1) == 1)
        {
            StorageEventSource.Log.CountStorageClosed();
            StorageEventSource.Log.StorageClosed(this, closing);
        }
    }

    /// <summary>
    /// Creates the journal over the journal stream and wires it to the storage: the buffer
    /// pool's write-ahead gate, the group-commit waiters it releases when it goes offline, and
    /// the checkpoint size trigger.
    /// </summary>
    private void AttachJournal()
    {
        var journal = _recoveredView is null ? StorageJournal.Create(Journal, leaveOpen: true) : StorageJournal.OpenReadOnly(Journal);
        // None disables reuse even on a capable handle. A non-durable handle
        // never offered a durable flush and retains its capability refusal.
        if (!RequiresDurableFlush) { journal.DurableWrites = false; }
        journal.WentOffline = _groupCommitGate.Abandon;
        journal.Offline = RaiseOffline;
        journal.ConfigureCheckpointTrigger(CheckpointJournalSize, _onCheckpointNeeded);
        _journal = journal;
        _bufferPool.WriteAheadGate = FlushWriteAhead;
        if (_consistencyRequested)
        {
            StartConsistencyCheck(journal);
        }
    }

    /// <summary>
    /// Records that the journal holds nothing a checkpoint would need to make durable: after a
    /// checkpoint, and when the storage was created or opened.
    /// </summary>
    private void MarkCheckpointed()
    {
        Volatile.Write(ref _lastCheckpointLsn, _journal?.LastLsn ?? 0);
        Volatile.Write(ref _lastCheckpointTimestamp, System.Diagnostics.Stopwatch.GetTimestamp());
    }

    /// <summary>
    /// Opens an existing storage file set: validates the file header, replays the
    /// write-ahead log (ordered redo of every page's full image and the committed changes
    /// after it, which overwrites uncommitted work), reconstructs the
    /// free-space map from page headers, and — unless the caller defers it —
    /// checkpoints so the journal starts clean.
    /// </summary>
    /// <param name="checkpointOnOpen">
    /// When true (the default), a journal with records is checkpointed (restarted)
    /// once recovery completes. An engine that must analyze the recovered journal
    /// first (transaction-recovery classification reads lifecycle records
    /// a restart would retire) passes false and checkpoints itself afterwards.
    /// </param>
    /// <exception cref="StorageFormatException">
    /// The file is a Cohesion storage file in another storage format, or its journal holds a
    /// verified frame of another frame format; there is no upgrade path (#1152).
    /// </exception>
    /// <exception cref="StorageCorruptionException">
    /// Both halves of page 0 were read and neither header slot verifies, or the newest
    /// slot's identity copy or checkpoint anchor chain does not verify.
    /// </exception>
    /// <exception cref="StorageIOException">
    /// The file is not a Cohesion storage file, or a header half ended prematurely and no
    /// journal-covered fallback is available.
    /// </exception>
    /// <exception cref="IOException">
    /// A header half could not be read and no verified slot with journal coverage is available.
    /// </exception>
    /// <remarks>With a read-only data stream, recovery is a lazy in-memory view; no original stream is written and no checkpoint runs.</remarks>
    /// <param name="cancellationToken">Cancels journal replay and page reconstruction between records.</param>
    /// <param name="validate">
    /// Checks the recovered pages before recovery writes any of them. While it runs, this storage reads each page
    /// as the journal leaves it and refuses every change. When it throws, the open fails and all files stay as they were.
    /// </param>
    /// <exception cref="OperationCanceledException">Recovery was canceled; the journal remains available for retry.</exception>
    protected unsafe void OpenExisting(bool checkpointOnOpen = true, CancellationToken cancellationToken = default, Action? validate = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var file = Data;
        bool readOnly = _recoveredView is not null;
        var header = ReadHeader(out long[] anchor, out _, out var headerReadFailure);
        NameComponents();
        _checkpointActives = anchor;
        var protectedPages = new HashSet<long>(_anchorChains[0]);
        protectedPages.UnionWith(_anchorChains[1]);

        // Recover before anything reads pages: replay, in order, every page's full image and the
        // committed changes after it, which also overwrites the stolen writes of transactions that
        // never committed (#1253).
        AttachJournal();
        using var staged = !readOnly ? new StorageRecoveryBuffer(_bufferPool.Capacity) : null;
        bool covered = false;
        _journal!.EnsureInitialized(cancellationToken, headerReadFailure is null ? null
            : first => covered = JournalCoversHeader(first, header, anchor), staged);
        if (headerReadFailure is not null)
        {
            // An unreadable slot may be a durable, newer checkpoint that already discarded
            // the readable generation's journal. Refuse before replay writes any data (#1270).
            if (!covered)
            {
                ExceptionDispatchInfo.Capture(headerReadFailure).Throw();
            }

            if (!readOnly) { StorageEventSource.Log.HeaderReadFallback(this, _headerSlot, header.Generation, header.LsnFloor, headerReadFailure); }
        }
        bool journalHadRecords = _journal!.LastLsn > 0;
        long checkpointLsn;

        // LSNs resume above both the journal's last record and the floor the newest header
        // generation persisted. A torn restart can lose its first frame. The journal
        // alone would then restart LSNs below the ones data pages already carry (#1242).
        _journal.RaiseLsnFloor(header.LsnFloor);

        // Zero unless the event source is listening: the recovery's start and stop events then
        // bracket the replay and the page scan, and the stop is written whether or not they
        // complete, so its activity always closes.
        long recoveryStarted = !readOnly ? StorageEventSource.Log.RecoveryStart(this) : 0;
        try
        {
            StorageRecoveryPlan plan;
            if (validate is null && !readOnly)
            {
                plan = StorageRecovery.GetPlan(_journal, file.Length, protectedPages, cancellationToken);
                StorageRecovery.Write(file, _journal, plan, RequiresDurableFlush, _bufferPool.Capacity, cancellationToken, staged);
            }
            else
            {
                // The rest of the open reads the recovered pages out of the journal.
                if (_recoveredView is null)
                {
                    _recoveredView = new StorageRecoveredStream(file);
                    Data = new StorageStream(_recoveredView);
                    _bufferPool.IsReadOnly = _journal.IsReadOnly = true;
                }
                plan = _recoveredView.Initialize(_journal, protectedPages, cancellationToken);
            }
            var recovery = plan.ToResult();

            // Sequence assignment resumes above both the journal's highest observed
            // sequence and the header floor persisted at the last checkpoint — the
            // journal alone is insufficient because checkpoints restart it while row
            // version stamps persist in data pages.
            _nextTransactionSequence = Math.Max(recovery.MaxSequence, header.SequenceFloor);

            // The redo point: every LSN a page carries from before the journal's checkpoint is at or
            // below that checkpoint's record, and below the LSN floor when the record was lost after
            // the truncation, so a page above it has a full page image in the journal (invariant P;
            // recovery stamped every page it rebuilt with the LSN of its last record). Without the
            // floor a lost checkpoint record would leave the redo point at zero, no page would be
            // imaged again, and the next delta of a page would have no image to chain onto. The page
            // scan below can raise it further.
            checkpointLsn = recovery.CheckpointLsn;
            long redoLsn = Math.Max(header.LsnFloor, checkpointLsn);

            // Rebuild the free-space map and the per-owner page directory in one pass
            // over the on-disk page headers. The stream length is the source of truth
            // for the page count (the file header trails it if the process stopped
            // between an allocation and the next header update). Page headers are also
            // the single source of truth for chain membership — there is no persisted
            // directory to drift from reality (the free-space-map precedent).
            _freeSpaceMap.MarkAllocated((PageId)0L);

            long pageCount = Data.Length / Page.Size;
            var pageHeader = new byte[Page.HeaderSize];
            byte[]? pageBuffer = null;
            long strayLsn = 0;

            for (long i = 1; i < pageCount; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                bool stamped = _recoveredView?.TryReadHeader(i, pageHeader) == true;
                if (!stamped) { Data.ReadPageHeader((PageId)i, pageHeader); }

                PageType type;
                ulong pageOwner;
                long pageLsn;
                fixed (byte* headerPtr = pageHeader)
                {
                    type = ((Page.Header*)headerPtr)->Type;
                    pageOwner = ((Page.Header*)headerPtr)->OwnerId;
                    pageLsn = ((Page.Header*)headerPtr)->Lsn;
                }

                // Type zero is reserved for wholly zero, never-initialized pages (format 6).
                // Validate reclaimable pages before trusting their headers: a zeroed first
                // sector must not turn a live page into reusable space. Reclaimed pages use a
                // distinct nonzero type and retain a checksum over their metadata and body.
                bool leftoverAnchor = type == PageType.CheckpointAnchor && !protectedPages.Contains(i);
                if (!leftoverAnchor && (type is PageType.Free or PageType.Reclaimed
                    || !stamped && System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(pageHeader.AsSpan(Page.ChecksumFieldOffset)) == 0))
                {
                    pageBuffer ??= new byte[Page.Size];
                    Data.ReadPage((PageId)i, pageBuffer);
                    PageChecksum.Verify(pageBuffer, (PageId)i);
                    if (type == PageType.Free && pageBuffer.AsSpan().IndexOfAnyExcept((byte)0) >= 0)
                    {
                        throw new StorageCorruptionException((PageId)i, string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.FreePageNonzero, i));
                    }
                }

                // Only an anchor outside both slots' valid chains can be a torn, unjournaled
                // leftover. Its bytes are never read again: allocation overwrites without reading.
                if (type is PageType.Free or PageType.Reclaimed || leftoverAnchor)
                {
                    _freeSpaceMap.MarkFree((PageId)i);
                }
                else
                {
                    _freeSpaceMap.MarkAllocated((PageId)i);

                    if (type == PageType.Data)
                    {
                        // Ascending scan: the last page seen per owner becomes that
                        // owner's current write page.
                        RegisterOwnerPage(pageOwner, (PageId)i);
                        lock (_ownerLock)
                        {
                            _recordFreeBytes.RegisterHeader(pageOwner, i,
                                System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(pageHeader.AsSpan(22)),
                                System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(pageHeader.AsSpan(24)));
                        }
                    }
                    else if (type == PageType.Index && pageOwner != 0)
                    {
                        RegisterIndexOwnerPage(pageOwner, (PageId)i);
                    }

                    // A page recovery did not rebuild has no image in the journal, so invariant P
                    // needs its LSN at or below the redo point. One above it outlived the journal
                    // records that stamped it: under CommitDurability.None the write-ahead gate only
                    // drains the journal, so a power loss can keep a stolen page and lose the journal
                    // tail its image and deltas were in; a journal file lost or restored from an older
                    // copy does the same. Its LSN is taken only from a page whose stamped checksum
                    // verifies, as every write-back leaves it: a damaged header must not move LSNs (the
                    // page fails its checksum when it is read), and neither may a page whose checksum
                    // field reads zero, which must be entirely zero-filled as checked above.
                    if (pageLsn > redoLsn && pageLsn > strayLsn && !recovery.RebuiltPages.Contains(i))
                    {
                        pageBuffer ??= new byte[Page.Size];
                        Data.ReadPage((PageId)i, pageBuffer);
                        if (PageChecksum.TryVerify(pageBuffer, out uint stored, out _) && stored != 0)
                        {
                            strayLsn = pageLsn;
                        }
                    }
                }
            }

            if (strayLsn > redoLsn)
            {
                // LSNs resume above the stray page, so they never fall below one a page carries, and the
                // redo point moves up to it: the page's next first touch journals its full image, which
                // its later deltas chain onto. Without this the next LSNs restarted below the page's,
                // no image was journaled for it (its LSN was above the redo point), and its next delta
                // named a base no record in the journal produced — the following open refused the file
                // set with a chain gap (#1253 review). Nothing has been appended since open, which
                // RaiseLsnFloor requires.
                if (!readOnly) { StorageEventSource.Log.JournalTailLost(this, strayLsn, redoLsn); }
                _journal.RaiseLsnFloor(strayLsn);
                redoLsn = strayLsn;
            }

            Volatile.Write(ref _redoLsn, redoLsn);
            _pageManager = CreatePageManager();

            if (validate is not null && !readOnly)
            {
                validate();

                // Nothing is in the files yet. What the open has read so far stays right: recovery
                // writes the same pages that the view returned.
                _journal.IsReadOnly = false;
                StorageRecovery.Write(file, _journal, plan, RequiresDurableFlush, _bufferPool.Capacity, cancellationToken, staged);
                _recoveredView = null;
                Data = file;
                _bufferPool.IsReadOnly = false;
                _pageManager = CreatePageManager();
            }

            if (!readOnly) { StorageEventSource.Log.RecoveryStop(this, succeeded: true, recovery.RebuiltPages.Count, recovery.MaxSequence, redoLsn, recoveryStarted); }
            recoveryStarted = 0;
        }
        finally
        {
            // A recovery that threw: its stop carries zeros and Error, and the open's exception is the failure.
            // A no-op after the stop above, and while nobody listens.
            if (!readOnly) { StorageEventSource.Log.RecoveryStop(this, succeeded: false, 0, 0, 0, recoveryStarted); }
        }

        // Everything the journal described is now in the data file; start it clean.
        if (!readOnly && journalHadRecords && checkpointOnOpen)
        {
            Checkpoint();
        }

        _openedAt = (_journal.LastLsn, _nextTransactionSequence);

        // A deferred open-time checkpoint is the owner's to take (an engine's CompleteRecovery);
        // the time backstop counts from the open either way.
        Volatile.Write(ref _lastCheckpointTimestamp, System.Diagnostics.Stopwatch.GetTimestamp());
        if (!journalHadRecords || checkpointOnOpen || checkpointLsn == _journal.LastLsn)
        {
            Volatile.Write(ref _lastCheckpointLsn, _journal.LastLsn);
        }

        CountOpen();

        StoragePageManager CreatePageManager() => new(Data, _bufferPool, _freeSpaceMap) { WroteOutsideJournal = ForgetShadow };
    }

    /// <summary>
    /// Begins a storage-level transaction: the unit of atomicity and durability for
    /// record mutations. See <see cref="StorageTransaction"/> for the semantics.
    /// </summary>
    /// <returns>The new transaction scope.</returns>
    public StorageTransaction BeginTransaction() => BeginTransaction("Raw");

    /// <summary>Begins a physical bracket with its checkpoint-blocking attribution.</summary>
    /// <param name="bracketClass">The operation class, for example Statement, Undo or SqlCatalog.</param>
    /// <param name="owner">An optional logical writer or physical object identity.</param>
    /// <returns>The new transaction scope.</returns>
    /// <exception cref="ArgumentException"><paramref name="bracketClass"/> is empty.</exception>
    /// <exception cref="StorageOfflineException">The storage is offline.</exception>
    /// <exception cref="InvalidOperationException">The storage has not been initialized or opened.</exception>
    public StorageTransaction BeginTransaction(string bracketClass, long owner = 0)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(bracketClass);
        if (_journal is null)
        {
            throw new InvalidOperationException(ErrorMessages.StorageFailure);
        }

        GuardWrite();
        long sequence;
        StorageTransaction transaction;
        lock (_transactionLock)
        {
            sequence = Interlocked.Increment(ref _nextTransactionSequence);
            transaction = new StorageTransaction(this, sequence);

            // Counted under the same lock the checkpoint holds, so a checkpoint can
            // never restart the journal between a transaction's begin and its
            // completion (which would discard the full page images its changes chain onto).
            try
            {
                _activeBrackets.Add(transaction, (bracketClass, owner));
                _activeTransactionCount++;
            }
            catch { transaction.MarkCompleted(); throw; }
        }

        try
        {
            _journal.AppendBegin(sequence);
        }
        catch
        {
            // No transaction exists for the caller to complete, so nothing else would
            // return the count, and every later checkpoint would refuse to run.
            lock (_transactionLock)
            {
                transaction.MarkCompleted();
                _activeBrackets.Remove(transaction);
                _activeTransactionCount--;
            }

            throw;
        }

        return transaction;
    }

    /// <summary>
    /// Reserves the next transaction sequence from this storage's monotonic
    /// sequence space without beginning a transaction. This is the seam an
    /// MVCC transaction manager layered above the storage uses as its sequence
    /// allocator, so logical (manager) and physical (storage) transactions share
    /// one sequence namespace in the journal — a prerequisite for recovery
    /// classification to be collision-free.
    /// </summary>
    /// <returns>The reserved sequence, unique within this storage instance.</returns>
    public long ReserveTransactionSequence()
    {
        if (_journal is null)
        {
            throw new InvalidOperationException(ErrorMessages.StorageFailure);
        }

        ThrowIfOffline();
        // Manager begin holds its snapshot/active-table lock while reserving. Taking the
        // checkpoint's transaction lock here would stall every begin and transaction end.
        // All sequence producers use Interlocked, including physical brackets and adoption.
        return Interlocked.Increment(ref _nextTransactionSequence);
    }

    /// <summary>
    /// Begins a storage-level transaction that adopts a sequence previously
    /// obtained from <see cref="ReserveTransactionSequence"/> — the physical
    /// write-ahead bracket paired with a logical transaction that owns the same
    /// sequence. Unlike <see cref="BeginTransaction()"/>, no begin record is
    /// appended: the reserving caller's transaction log owns the lifecycle
    /// records; the adopted bracket contributes page images and its commit or
    /// rollback record under the shared sequence.
    /// </summary>
    /// <param name="sequence">The reserved sequence the transaction runs under.</param>
    /// <returns>The new transaction scope.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="sequence"/> is not positive.</exception>
    public StorageTransaction BeginTransaction(long sequence)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(sequence);

        if (_journal is null)
        {
            throw new InvalidOperationException(ErrorMessages.StorageFailure);
        }

        GuardWrite();
        var transaction = new StorageTransaction(this, sequence);
        try
        {
            lock (_transactionLock)
            {
                // Adopted sequences normally come from ReserveTransactionSequence, but
                // keep the counter monotonic even for a caller that minted its own —
                // a later internally assigned sequence must never collide.
                long observed = Interlocked.Read(ref _nextTransactionSequence);
                while (sequence > observed)
                {
                    long previous = Interlocked.CompareExchange(ref _nextTransactionSequence, sequence, observed);
                    if (previous == observed)
                    {
                        break;
                    }

                    observed = previous;
                }

                _activeBrackets.Add(transaction, ("Adopted", sequence));
                _activeTransactionCount++;
            }
        }
        catch { transaction.MarkCompleted(); throw; }

        // Deliberately no begin record: the reserving caller's transaction log owns
        // the lifecycle records (see the summary above); page images
        // journaled by this bracket carry the sequence, which is all recovery needs.
        return transaction;
    }

    /// <summary>
    /// Pins a page for modification inside a transaction: acquires the page's write
    /// lock for the transaction and captures its pre-image on first touch, so the
    /// mutation is covered by the write-ahead log like any record operation. Used by
    /// subsystems that own their page layout (index structures, catalogs).
    /// Dispose the handle promptly after mutation: its lifetime brackets the frame's write
    /// sequence, so other threads' unlatched record readers wait until the scope closes.
    /// Mutable access ends when the transaction completes, even if the pin remains alive.
    /// </summary>
    /// <param name="transaction">The owning storage transaction.</param>
    /// <param name="pageId">The page to modify.</param>
    /// <returns>A handle to the pinned page; the caller marks it dirty after mutating.</returns>
    /// <exception cref="StorageTransactionException">The transaction belongs to another storage, is not active, the page is owned by another transaction, or a mutable scope for the page is open on another thread.</exception>
    /// <exception cref="StorageIOException">The page is not allocated, or it is page 0, the file header, which is never a data page.</exception>
    public StoragePageHandle OpenPageForWrite(StorageTransaction transaction, PageId pageId)
    {
        var owner = ValidateTransaction(transaction);
        var handle = TouchPage(owner, pageId);
        InvalidateRecordFreeBytes(handle);
        handle.EnterMutableScope();
        return handle;
    }

    /// <summary>
    /// Pins a page of a latched structure for modification inside a transaction (see
    /// <see cref="OpenPageForWrite(StorageTransaction, PageId)"/>), and enlists the structure's latch
    /// with the transaction, so a rollback restores the page's pre-image only while it holds the
    /// latch exclusively and the structure's readers never see the page half restored (#1371).
    /// </summary>
    /// <param name="transaction">The owning storage transaction.</param>
    /// <param name="pageId">The page to modify.</param>
    /// <param name="latch">The latch the structure's readers hold while they read the page; the caller holds it exclusively.</param>
    /// <returns>A handle to the pinned page; the caller marks it dirty after mutating.</returns>
    /// <exception cref="InvalidOperationException">The current thread does not hold <paramref name="latch"/> exclusively.</exception>
    /// <exception cref="StorageTransactionException">The transaction belongs to another storage, is not active, the page is owned by another transaction, or a mutable scope for the page is open on another thread.</exception>
    /// <exception cref="StorageIOException">The page is not allocated, or it is page 0, the file header, which is never a data page.</exception>
    public StoragePageHandle OpenPageForWrite(StorageTransaction transaction, PageId pageId, StoragePageLatch latch)
    {
        var owner = ValidateTransaction(transaction);
        EnlistLatch(owner, latch);
        var handle = TouchPage(owner, pageId);
        owner.MarkLatchedPage((long)pageId);
        InvalidateRecordFreeBytes(handle);
        handle.EnterMutableScope();
        return handle;
    }

    /// <summary>
    /// Releases one page of a latched structure inside a transaction: the page is retyped
    /// <see cref="PageType.Reclaimed"/> under the write-ahead log, commit returns it to the
    /// free-space map, and rollback restores it under the latch.
    /// </summary>
    /// <param name="transaction">The owning storage transaction.</param>
    /// <param name="pageId">The page to release; no other page may still point to it.</param>
    /// <param name="latch">The latch the structure's readers hold while they read its pages; the caller holds it exclusively.</param>
    /// <exception cref="ArgumentNullException">The transaction or latch is null.</exception>
    /// <exception cref="InvalidOperationException">The caller does not hold the latch exclusively.</exception>
    /// <exception cref="StorageTransactionException">The transaction is inactive or foreign, or the page is busy.</exception>
    /// <exception cref="StorageIOException">The id names the header or an unallocated page.</exception>
    public unsafe void FreePage(StorageTransaction transaction, PageId pageId, StoragePageLatch latch)
    {
        var owner = ValidateTransaction(transaction);
        EnlistLatch(owner, latch);
        using var handle = TouchPage(owner, pageId);
        owner.MarkLatchedPage((long)pageId);
        var page = handle.Page;
        ulong pageOwner = page.OwnerId;
        ClearBody(page);
        page.Type = PageType.Reclaimed;
        page.OwnerId = 0;
        new SlottedPage(page).Initialize();
        handle.MarkDirty();
        owner.RegisterPendingFree((long)pageId, pageOwner);
        lock (_ownerLock) { _recordFreeBytes.Remove((long)pageId); }
    }

    /// <summary>
    /// Allocates a fresh page inside a transaction, covered by the write-ahead log.
    /// Rollback returns the page to the allocator. Recovery also finds it
    /// reclaimed unless this storage transaction committed.
    /// </summary>
    /// <param name="transaction">The owning storage transaction.</param>
    /// <param name="type">The type of page to allocate.</param>
    /// <param name="ownerId">The object's stable identity for an index page; zero for an unowned page.</param>
    /// <returns>A handle to the new pinned page.</returns>
    /// <exception cref="StorageTransactionException">The transaction belongs to another storage or is not active.</exception>
    public StoragePageHandle AllocatePageForWrite(StorageTransaction transaction, PageType type, ulong ownerId = 0)
    {
        var owner = ValidateTransaction(transaction);
        var handle = AllocateTouchedPage(owner, type, ownerId);
        handle.EnterMutableScope();
        return handle;
    }

    /// <summary>
    /// Allocates a fresh page for a latched structure inside a transaction (see
    /// <see cref="AllocatePageForWrite(StorageTransaction, PageType, ulong)"/>), and enlists the
    /// structure's latch with the transaction, as
    /// <see cref="OpenPageForWrite(StorageTransaction, PageId, StoragePageLatch)"/> does.
    /// </summary>
    /// <param name="transaction">The owning storage transaction.</param>
    /// <param name="type">The type of page to allocate.</param>
    /// <param name="latch">The latch the structure's readers hold while they read its pages; the caller holds it exclusively.</param>
    /// <param name="ownerId">The object's stable identity for an index page; zero for an unowned page.</param>
    /// <returns>A handle to the new pinned page.</returns>
    /// <exception cref="InvalidOperationException">The current thread does not hold <paramref name="latch"/> exclusively.</exception>
    /// <exception cref="StorageTransactionException">The transaction belongs to another storage or is not active.</exception>
    public StoragePageHandle AllocatePageForWrite(StorageTransaction transaction, PageType type, StoragePageLatch latch, ulong ownerId = 0)
    {
        var owner = ValidateTransaction(transaction);
        EnlistLatch(owner, latch);
        var handle = AllocateTouchedPage(owner, type, ownerId);
        owner.MarkLatchedPage((long)handle.Id);
        handle.EnterMutableScope();
        return handle;
    }

    /// <summary>
    /// Enlists a structure's latch with a transaction that is about to change one of its pages,
    /// after checking the caller holds it exclusively: a page a latched structure's readers read
    /// changes only under the latch, the rollback's restore included.
    /// </summary>
    private static void EnlistLatch(StorageTransaction transaction, StoragePageLatch latch)
    {
        ArgumentNullException.ThrowIfNull(latch);

        if (!latch.IsWriteHeld)
        {
            throw new InvalidOperationException(
                string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.StorageEnlistLatchFailure, transaction.Sequence));
        }

        transaction.EnlistLatch(latch);
    }

    private StoragePageHandle AllocateTouchedPage(StorageTransaction owner, PageType type, ulong ownerId, bool initializeSlots = false)
    {
        var handle = _pageManager!.AllocatePage(PageType.Reclaimed, publish: false);

        try
        {
            // Recovery always applies the first image. Keep initialization in the
            // commit delta and the reservation private until it has a write lock.
            RegisterTouch(owner, handle, allocationOwnerId: ownerId);
            var page = handle.Page;
            page.Type = type;
            page.OwnerId = ownerId;
            if (initializeSlots)
            {
                new SlottedPage(page).Initialize();
                RegisterOwnerPage(ownerId, handle.Id, empty: true);
            }
            else if (type == PageType.Index && ownerId != 0)
            {
                RegisterIndexOwnerPage(ownerId, handle.Id);
            }
            handle.MarkDirty();
            _freeSpaceMap.Publish(handle.Id);
            return handle;
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Checkpoints the storage: flushes all page state to the data stream using the
    /// storage's durability policy and restarts the journal, so the next open
    /// recovers instantly. Non-durable storage does not promise crash persistence.
    /// </summary>
    /// <exception cref="StorageTransactionException">A transaction is still active.</exception>
    public void Checkpoint() => Checkpoint(ReadOnlySpan<long>.Empty);

    /// <summary>
    /// Checkpoints the storage while logical (manager-level) transactions are in
    /// flight above it: the new checkpoint record carries the given
    /// sequences, so recovery classification still sees them even though their
    /// begin records were retired. Storage-level transactions must still be
    /// quiescent — the active-count interlock is unchanged. The sequences are also
    /// recorded in the file header before the truncation
    /// (<see cref="CheckpointActiveTransactions"/>), so they stay classified when the
    /// checkpoint record itself is lost; the header holds any number of them.
    /// </summary>
    /// <param name="activeTransactionSequences">
    /// The logical transactions in flight whose row versions the truncation must leave
    /// classifiable: the transaction layer passes its writers (transactions that can have
    /// stamped versions or still owe an undo). A reader stamps nothing and needs no entry.
    /// </param>
    /// <remarks>
    /// <para>
    /// The order is PostgreSQL's (<c>CreateCheckPoint</c> in
    /// <c>src/backend/access/transam/xlog.c</c>: the data flush, then the control file, then
    /// WAL recycling), with the header carrying what the journal is about to lose:
    /// </para>
    /// <list type="number">
    /// <item><description>The checkpoint anchor's overflow pages of the slot being written, then every dirty page, then a durable data flush.</description></item>
    /// <item><description>A new header generation into the other slot of page 0 — the sequence floor, the LSN floor (the journal's last LSN) and the anchor — then a durable data flush.</description></item>
    /// <item><description>The journal restart and its checkpoint record.</description></item>
    /// </list>
    /// <para>
    /// So a torn checkpoint record loses nothing: the anchor still
    /// classifies the transactions it lists (<see cref="CheckpointActiveTransactions"/>), and
    /// the LSN floor keeps the next LSN above every LSN a data page carries.
    /// </para>
    /// </remarks>
    /// <exception cref="StorageTransactionException">
    /// A storage-level transaction is still active: the checkpoint changed nothing, and a
    /// later one can succeed.
    /// </exception>
    /// <exception cref="StorageOfflineException">
    /// The storage is offline, or a durable flush this checkpoint made, or its header slot write,
    /// failed and took it offline.
    /// </exception>
    public void Checkpoint(ReadOnlySpan<long> activeTransactionSequences)
    {
        // The whole checkpoint runs under the transaction lock: BeginTransaction
        // increments the active count under the same lock, so no transaction can
        // start (and journal no page image) between the emptiness check and the
        // journal restart. Lock order is transaction lock → header → pool flush gate.
        // Mapping snapshots briefly take the pool monitor; I/O then takes its stripe →
        // journal with the monitor released. Eviction never takes
        // the flush gate. Page release takes transaction lock → owner lock → free-space
        // map on commit and rollback. No path takes those in the opposite order.
        (string Class, long Owner, long Sequence)[]? busy = null;
        long busyRefusal = 0;
        try
        {
            lock (_transactionLock)
            {
                ThrowIfOffline();

                if (_activeTransactionCount > 0)
                {
                    long refusal = ++_checkpointRefusals;
                    if (StorageEventSource.Log.IsEnabled(EventLevel.Verbose, StorageEventSource.Keywords.Checkpoints))
                    {
                        busy = new (string Class, long Owner, long Sequence)[_activeBrackets.Count];
                        busyRefusal = refusal;
                        int index = 0;
                        foreach (var bracket in _activeBrackets)
                        { busy[index++] = (bracket.Value.Class, bracket.Value.Owner, bracket.Key.Sequence); }
                    }
                    throw new StorageTransactionException(ErrorMessages.StorageCheckpointFailure);
                }

                // Zero unless the event source is listening. A refused checkpoint (above) changed
                // nothing and writes no start; one that starts writes its stop whether or not it
                // completes, so its activity always closes.
                StorageEventSource.Log.CheckpointJournalPeak(this, _journal?.PeakLength ?? 0);
                long checkpointStarted = StorageEventSource.Log.CheckpointStart(this, activeTransactionSequences.Length);
                try
                {
                    // The anchor and both floors reach durable storage before the journal
                    // restart retires the records they stand in for.
                    WriteHeader(activeTransactionSequences);

                    // The debug consistency check compares every page it shadows with what recovery would
                    // rebuild from the records the restart is about to discard.
                    _consistency?.Checkpointing(ReadPageForAudit);

                    // Read once: a CommitDurability change racing the checkpoint must not make it flush
                    // without an fsync and then publish that LSN to the gate as durable. The setter takes
                    // this checkpoint's transaction lock too (owner decision 26 of 2026-10-06), so the
                    // header write above, its page write-backs and this flush all saw the same value. And
                    // an initialized storage never enters or leaves None, so a commit waiting durably in
                    // the gate never meets a truncation this checkpoint made without flushing the data file.
                    bool durable = RequiresDurableFlush;
                    long? checkpointLsn = _journal?.Checkpoint(activeTransactionSequences, forceDurable: durable);

                    if (checkpointLsn is not null)
                    {
                        // Every page now carries an LSN below the checkpoint record's, and the journal holds
                        // no record of any page: each one's next change journals a full page image first.
                        // Under the transaction lock with no transaction active, so no transaction sees the
                        // redo point move.
                        Volatile.Write(ref _redoLsn, checkpointLsn.Value);

                        if (durable)
                        {
                            // Wake any group-commit bookkeeping past the restart point. The journal's own
                            // durable LSN, not the checkpoint's: the gate publishes only what an fsync confirmed.
                            _groupCommitGate.PublishDurable(_journal!.DurableLsn);
                        }
                    }

                    MarkCheckpointed();
                    StorageEventSource.Log.CountCheckpoint();
                    StorageEventSource.Log.CheckpointStop(this, succeeded: true, checkpointLsn ?? 0, checkpointStarted);
                    checkpointStarted = 0;
                }
                finally
                {
                    // A checkpoint that threw: its stop carries Error and checkpoint LSN zero, and the caller's
                    // exception is the failure. A no-op after the stop above, and while nobody listens.
                    StorageEventSource.Log.CheckpointStop(this, succeeded: false, 0, checkpointStarted);
                }
            }
        }
        finally
        {
            // Listeners run after the transaction monitor is released. The refusal
            // snapshot names the brackets observed by this exact attempt.
            if (busy is not null)
            {
                foreach (var bracket in busy)
                { StorageEventSource.Log.CheckpointBusy(this, bracket.Class, bracket.Owner, bracket.Sequence, busyRefusal); }
            }
        }
    }

    /// <summary>Gets whether a grouped committer is waiting for journal durability.</summary>
    /// <remarks>A scheduling hint only; a commit can register immediately after this read.</remarks>
    public bool HasPendingCommits => !_disposed && _journal is not null && RequiresDurableFlush
        && !IsOffline && _groupCommitGate.HasPendingCommits;

    /// <summary>Gets the number of dirty resident pages, including pinned pages.</summary>
    /// <remarks>
    /// This constant-time scheduling hint performs no I/O. A concurrent change can dirty a page
    /// after the read; the next paced pass observes it. A write of an older image leaves it dirty.
    /// </remarks>
    public int DirtyPageCount => _disposed ? 0 : _bufferPool?.DirtyPageCount ?? 0;

    /// <summary>
    /// Performs one group-commit flush pass on behalf of a write-ahead flush worker:
    /// makes the journal durable up to the highest commit currently waiting on the
    /// grouped durability gate and wakes every covered committer. A no-op when
    /// nothing is pending (including in the synchronous durability mode).
    /// </summary>
    /// <returns>True when a durable flush was performed; false when nothing was pending.</returns>
    /// <remarks>An offline storage flushes nothing and returns false.</remarks>
    public bool FlushPendingCommits()
    {
        if (_journal is null || !RequiresDurableFlush || IsOffline)
        {
            return false;
        }

        try
        {
            return _groupCommitGate.FlushPending(_journal);
        }
        catch (StorageOfflineException)
        {
            // This flush took the storage offline. The committers waiting on it are released
            // (the journal abandoned the gate) and each gets the error from its own flush.
            return false;
        }
    }

    /// <summary>
    /// Writes back up to <paramref name="maxPages"/> dirty buffered pages to the data
    /// stream — the paced write-back a page-writer worker performs between
    /// checkpoints so a checkpoint's flush does not spike. Honors the write-ahead
    /// rule: durable storage makes the journal durable past each page's LSN before
    /// the page is written; non-durable storage flushes it ordinarily first.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Pinned dirty pages are skipped: a pin is how a writer changes a page, so only an
    /// unpinned page is written as the complete image its last writer left. A skipped page
    /// stays dirty until a later pass, an eviction, or a checkpoint writes it. The return
    /// value can therefore be smaller than <paramref name="maxPages"/> while dirty pages
    /// remain, and a return of zero does not mean the pool is clean.
    /// </para>
    /// <para>An offline storage writes nothing and returns zero.</para>
    /// </remarks>
    /// <param name="maxPages">The maximum number of dirty pages to write in this pass.</param>
    /// <returns>The number of pages written.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="maxPages"/> is not positive.</exception>
    public int WriteBackDirtyPages(int maxPages)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxPages);

        if (_pageManager is null || _disposed || IsOffline)
        {
            return 0;
        }

        long started = StorageEventSource.Log.WriteBackStarting();
        int written = _bufferPool.FlushSome(Data, maxPages);
        StorageEventSource.Log.PagesWrittenBack(this, written, started);
        return written;
    }

    /// <summary>
    /// Inserts a record into the shared (owner-zero) record space within a storage
    /// transaction. Automatically allocates a new data page if the current page is full.
    /// </summary>
    /// <param name="transaction">The owning storage transaction.</param>
    /// <param name="data">The record data to insert.</param>
    /// <returns>The page identifier and slot index where the record was stored.</returns>
    /// <exception cref="SlottedPageException">The record is larger than a single page can hold.</exception>
    /// <exception cref="StorageTransactionException">The transaction belongs to another storage, is not active, or the target page is owned by another transaction.</exception>
    protected (PageId PageId, int SlotIndex) InsertRecord(StorageTransaction transaction, ReadOnlySpan<byte> data)
        => InsertRecord(transaction, 0, data);

    /// <summary>
    /// Inserts a record into the specified owner's record chain within a storage
    /// transaction: the record lands on the owner's current write page (a new page
    /// is allocated and tagged with the owner when needed), so scans scoped to the
    /// owner touch only its own pages.
    /// </summary>
    /// <param name="transaction">The owning storage transaction.</param>
    /// <param name="ownerId">The owner whose chain receives the record; zero is the shared space.</param>
    /// <param name="data">The record data to insert.</param>
    /// <returns>The page identifier and slot index where the record was stored.</returns>
    /// <exception cref="SlottedPageException">The record is larger than a single page can hold.</exception>
    /// <exception cref="StorageTransactionException">The transaction belongs to another storage, is not active, or the target page is owned by another transaction.</exception>
    protected unsafe (PageId PageId, int SlotIndex) InsertRecord(StorageTransaction transaction, ulong ownerId, ReadOnlySpan<byte> data)
    {
        var owner = ValidateTransaction(transaction);

        if (data.Length > SlottedPage.MaxRecordSize)
        {
            throw new SlottedPageException(
                string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.StorageInsertRecordSlottedPage, data.Length, SlottedPage.MaxRecordSize));
        }

        StoragePageHandle handle;
        SlottedPage slotted;

        PageId? currentWritePage = null;
        long generation = 0;
        // A later raw-writer invalidation remains unknown: Adjust never promotes it.
        bool needsMeasurement = false;
        lock (_ownerLock)
        {
            if (_currentWritePages.TryGetValue(ownerId, out var current)
                && _freeSpaceMap.TryGetAllocationGeneration(current, out generation))
            {
                currentWritePage = current;
                needsMeasurement = _recordFreeBytes.IsUnknown((long)current) || !_recordFreeBytes.MayFit((long)current, data.Length);
            }
        }

        OwnerPageIdsReadForWrite?.Invoke();

        // The current write page may have been freed since the last insert.
        HashSet<long>? excluded = null;
        while (true)
        {
            StoragePageHandle? currentHandle = null;
            if (currentWritePage is { } target)
            {
                try
                {
                    if (!needsMeasurement || MeasureRecordCandidate(owner, target, generation, ownerId, data.Length))
                    {
                        TryTouchPage(owner, target, out currentHandle, generation, skipLocked: true);
                    }
                }
                catch (StorageCorruptionException)
                {
                    // A damaged page has no room for a record. The reads of its own records report it.
                    lock (_ownerLock) { _recordFreeBytes.Measure((long)target, 0, nestedWriter: false); }
                }
            }

            if (currentHandle is not null)
            {
                handle = currentHandle;
                try
                {
                    slotted = new SlottedPage(handle.Page);
                    bool suitable = handle.Page.Type == PageType.Data && handle.Page.OwnerId == ownerId;
                    bool skip = !suitable || handle.Entry.HasNestedWriter;
                    if (suitable && !slotted.CanFit(data.Length))
                    {
                        // Preserve borrowed input before packing, or releasing this pin.
                        if (new ReadOnlySpan<byte>(handle.Page.Pointer, Page.Size).Overlaps(data)) { data = data.ToArray(); }
                        suitable = slotted.TryCompactForInsert(data.Length, out int capacity);
                        lock (_ownerLock) { _recordFreeBytes.Measure((long)handle.Id, capacity, handle.Entry.HasNestedWriter); }
                        if (suitable)
                        {
                            handle.MarkDirty();
                            RecordPageCompacted?.Invoke(handle.Id);
                        }
                    }
                    else if (suitable && needsMeasurement) { MeasureRecordFreeBytes(handle, slotted); }
                    if (suitable)
                    {
                        break;
                    }
                    if (skip) { (excluded ??= new()).Add((long)handle.Id); }
                    handle.Dispose();
                }
                catch
                {
                    handle.Dispose();
                    throw;
                }
            }
            else if (currentWritePage is not null) { (excluded ??= new()).Add((long)currentWritePage.Value); }

            currentWritePage = null;
            lock (_ownerLock)
            {
                while (_recordFreeBytes.TryGet(ownerId, data.Length, excluded, out long candidate))
                {
                    if (_freeSpaceMap.TryGetAllocationGeneration((PageId)candidate, out generation))
                    {
                        currentWritePage = (PageId)candidate;
                        needsMeasurement = _recordFreeBytes.IsUnknown(candidate);
                        break;
                    }
                    // An allocating page is already in the owner directory before
                    // publication. Keep its hint, but exclude it from this search.
                    (excluded ??= new()).Add(candidate);
                }
            }
            if (currentWritePage is null) { handle = AllocateDataPage(owner, ownerId, out slotted); break; }
            RecordPageSelectedForReuse?.Invoke(currentWritePage.Value);
        }

        using (handle)
        {
            int slotIndex = slotted.InsertSlot(data);
            // A flusher may already have cleaned the intermediate compacted image.
            handle.MarkDirty();
            lock (_ownerLock)
            {
                _recordFreeBytes.Adjust((long)handle.Id, -data.Length - sizeof(PageSlot), handle.Entry.HasNestedWriter);
                _currentWritePages[ownerId] = handle.Id;
            }
            return (handle.Id, slotIndex);
        }
    }

    /// <summary>
    /// Inserts a record with auto-commit semantics: a single-operation transaction
    /// that commits (durably) before returning.
    /// </summary>
    /// <param name="data">The record data to insert.</param>
    /// <returns>The page identifier and slot index where the record was stored.</returns>
    protected (PageId PageId, int SlotIndex) InsertRecord(ReadOnlySpan<byte> data)
    {
        using var transaction = BeginTransaction();
        var location = InsertRecord(transaction, data);
        transaction.Commit();
        return location;
    }

    /// <summary>
    /// Inserts a tuple into storage by serializing it to record bytes.
    /// </summary>
    /// <param name="tuple">The tuple to insert.</param>
    /// <returns>The page identifier and slot index where the tuple was stored.</returns>
    protected (PageId PageId, int SlotIndex) InsertTuple(in StorageTuple tuple)
    {
        return InsertRecord(tuple.ToBytes());
    }

    /// <summary>
    /// Reads a record from the specified page and slot.
    /// </summary>
    /// <param name="pageId">The page containing the record.</param>
    /// <param name="slotIndex">The slot index within the page.</param>
    /// <returns>A copy of the record data.</returns>
    /// <remarks>
    /// The length and payload copy are confirmed together against the frame's sequence, as
    /// <see cref="TryReadRecord(PageId, int, ulong, out ReadOnlyMemory{byte})"/>'s are. An overlapping
    /// forward write or rollback, including an unconfirmed geometry failure, retries once the
    /// frame is stable; confirmed failures retain their identity (D1, #1365).
    /// </remarks>
    protected unsafe ReadOnlyMemory<byte> ReadRecord(PageId pageId, int slotIndex)
    {
        using var handle = _pageManager!.GetPage(pageId);
        var entry = handle.Entry;
        while (true)
        {
            long restore = entry.BeginRead();
            try
            {
                var slotted = new SlottedPage(handle.Page);
                int length = slotted.GetSlotLength(slotIndex);
                var buffer = new byte[length];
                slotted.ReadSlot(slotIndex, buffer);
                if (entry.IsUnchangedSince(restore))
                {
                    return buffer;
                }
            }
            catch (Exception exception) when (exception is StorageException or ArgumentOutOfRangeException && !entry.IsUnchangedSince(restore))
            {
            }
        }
    }

    /// <summary>
    /// Reads the record at a location captured earlier (an index entry, a cached directory
    /// reference) when the location still holds a record on a data page of any owner.
    /// </summary>
    /// <remarks>
    /// The classification is the one <see cref="TryReadRecord(PageId, int, ulong, out ReadOnlyMemory{byte})"/>
    /// describes, without the owner check: a caller that does not know the record's owner
    /// validates the record it gets by other means.
    /// </remarks>
    /// <param name="pageId">The page the reference names.</param>
    /// <param name="slotIndex">The slot the reference names.</param>
    /// <param name="record">A copy of the record when the method returns <c>true</c>; otherwise, empty.</param>
    /// <returns><c>true</c> when the location still holds a record; <c>false</c> when the record was reclaimed beneath the reference.</returns>
    /// <exception cref="StorageCorruptionException">The page failed its checksum, or it is malformed.</exception>
    /// <exception cref="StorageIOException">The stream ended inside the page, or every buffer-pool frame is pinned.</exception>
    /// <exception cref="System.IO.IOException">The device failed the read.</exception>
    /// <exception cref="InvalidOperationException">The storage has not been initialized.</exception>
    public bool TryReadRecord(PageId pageId, int slotIndex, out ReadOnlyMemory<byte> record)
        => TryReadRecordAt(pageId, slotIndex, null, whole: true, default, out _, out record);

    /// <summary>
    /// Reads the record at a location captured earlier (an index entry, a cached directory
    /// reference) when the location still holds a record of <paramref name="ownerId"/>'s chain.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A reference outlives its record when the record is reclaimed beneath it: the version
    /// purge deleted the slot, a bracket rollback restored a pre-image without the slot, or
    /// the emptied page was freed, and then perhaps reallocated to another owner or as a page
    /// that is not a data page, such as an index node. Each of these is checked positively and
    /// returns <c>false</c>, so the caller treats the reference as stale. PostgreSQL's
    /// <c>heap_fetch</c> makes the same checks for a TID an index returned: an offset past the
    /// page's line pointers, or a line pointer that is no longer normal, is "not found".
    /// </para>
    /// <para>
    /// A page that cannot be read was not reclaimed. A failed checksum, a malformed page and an
    /// I/O error throw, so a reader fails rather than reading a damaged record as absent
    /// (#1342), as PostgreSQL raises <c>ERRCODE_DATA_CORRUPTED</c> for an invalid page instead
    /// of skipping its tuples. No read failure is classified as reclamation: a page the free-space
    /// map no longer allocates is not read at all, and a page freed, or reallocated, after that
    /// check is pinned anyway and fails the type, owner or slot check.
    /// </para>
    /// <para>
    /// A rollback can also restore an existing page that holds committed records.
    /// The read is confirmed against the page's restore and repeated if it overlapped the copy,
    /// so a committed record beside the failed bracket's changes is always found (#1371).
    /// </para>
    /// </remarks>
    /// <param name="pageId">The page the reference names.</param>
    /// <param name="slotIndex">The slot the reference names.</param>
    /// <param name="ownerId">The owner whose chain the record belongs to; zero is the shared space.</param>
    /// <param name="record">A copy of the record when the method returns <c>true</c>; otherwise, empty.</param>
    /// <returns><c>true</c> when the location still holds a record; <c>false</c> when the record was reclaimed beneath the reference.</returns>
    /// <exception cref="StorageCorruptionException">The page failed its checksum, or it is malformed.</exception>
    /// <exception cref="StorageIOException">The stream ended inside the page, or every buffer-pool frame is pinned.</exception>
    /// <exception cref="System.IO.IOException">The device failed the read.</exception>
    /// <exception cref="InvalidOperationException">The storage has not been initialized.</exception>
    public bool TryReadRecord(PageId pageId, int slotIndex, ulong ownerId, out ReadOnlyMemory<byte> record)
        => TryReadRecordAt(pageId, slotIndex, ownerId, whole: true, default, out _, out record);

    /// <summary>
    /// Copies the first bytes of the record at a location captured earlier when the location still
    /// holds a record of <paramref name="ownerId"/>'s chain. A reader that needs only a record's
    /// header does not pay for the rest of it.
    /// </summary>
    /// <remarks>
    /// The classification and the confirmation of the copy are those of
    /// <see cref="TryReadRecord(PageId, int, ulong, out ReadOnlyMemory{byte})"/>.
    /// </remarks>
    /// <param name="pageId">The page the reference names.</param>
    /// <param name="slotIndex">The slot the reference names.</param>
    /// <param name="ownerId">The owner whose chain the record belongs to; zero is the shared space.</param>
    /// <param name="prefix">
    /// Receives as much of the record as fits. Its content is undefined after <c>false</c> and past <paramref name="length"/>.
    /// </param>
    /// <param name="length">
    /// The number of bytes copied: all of <paramref name="prefix"/>, or the record's length when it is shorter.
    /// Zero when no record is there.
    /// </param>
    /// <returns><c>true</c> when the location still holds a record; <c>false</c> when the record was reclaimed beneath the reference.</returns>
    /// <exception cref="StorageCorruptionException">The page failed its checksum, or it is malformed.</exception>
    /// <exception cref="StorageIOException">The stream ended inside the page, or every buffer-pool frame is pinned.</exception>
    /// <exception cref="System.IO.IOException">The device failed the read.</exception>
    /// <exception cref="InvalidOperationException">The storage has not been initialized.</exception>
    public bool TryReadRecordPrefix(PageId pageId, int slotIndex, ulong ownerId, Span<byte> prefix, out int length)
        => TryReadRecordAt(pageId, slotIndex, ownerId, whole: false, prefix, out length, out _);

    // Returns a copy of the whole record, or else fills the prefix.
    private bool TryReadRecordAt(PageId pageId, int slotIndex, ulong? ownerId, bool whole, Span<byte> prefix, out int length,
        out ReadOnlyMemory<byte> record)
    {
        length = 0;
        record = ReadOnlyMemory<byte>.Empty;

        // A page freed after this check, and perhaps reallocated, is pinned anyway and fails the
        // type, owner or slot check below; catching the pin's "not allocated" failure and checking
        // the map again would read a page freed and reallocated in between as an error.
        if (!PageManager.TryGetPage(pageId, out var handle))
        {
            return false;
        }

        using (handle)
        {
            // The pin is not a latch: a failed bracket's rollback can rewrite the page while it is
            // read, and the read must not report a committed record that shares the page as
            // reclaimed. It is confirmed against the page's restore sequence and read again when a
            // restore overlapped it; a malformed read that a restore overlapped is the restore's
            // half-written page, not damage (#1371).
            var entry = handle.Entry;
            while (true)
            {
                long restore = entry.BeginRead();
                try
                {
                    bool found = TryReadSlotOf(handle.Page, slotIndex, ownerId, whole, prefix, out int copied, out byte[] bytes);
                    if (entry.IsUnchangedSince(restore))
                    {
                        if (found)
                        {
                            length = copied;
                            record = bytes;
                        }

                        return found;
                    }
                }
                catch (StorageCorruptionException) when (!entry.IsUnchangedSince(restore))
                {
                }
            }
        }
    }

    /// <summary>
    /// Copies the record in a slot of a pinned page when the page is a data page (of
    /// <paramref name="ownerId"/>'s chain, when given) and the slot holds a record; one attempt of
    /// <see cref="TryReadRecordAt"/>, which confirms it against the page's restore.
    /// </summary>
    private static bool TryReadSlotOf(Page page, int slotIndex, ulong? ownerId, bool whole, Span<byte> prefix, out int length,
        out byte[] record)
    {
        length = 0;
        record = [];
        if (page.Type != PageType.Data || (ownerId is { } owner && page.OwnerId != owner))
        {
            return false;
        }

        var slotted = new SlottedPage(page);
        return whole ? slotted.TryReadSlot(slotIndex, out record) : slotted.TryReadSlotPrefix(slotIndex, prefix, out length);
    }

    /// <summary>
    /// Reads and deserializes a tuple from the specified page and slot.
    /// </summary>
    /// <param name="pageId">The page containing the tuple.</param>
    /// <param name="slotIndex">The slot index within the page.</param>
    /// <returns>The deserialized tuple.</returns>
    protected StorageTuple ReadTuple(PageId pageId, int slotIndex)
    {
        var data = ReadRecord(pageId, slotIndex);
        return StorageTuple.FromBytes(data.Span);
    }

    /// <summary>
    /// Deletes a record within a storage transaction and releases its page when no live slots remain.
    /// </summary>
    /// <param name="transaction">The owning storage transaction.</param>
    /// <param name="pageId">The page containing the record.</param>
    /// <param name="slotIndex">The slot index within the page.</param>
    /// <exception cref="StorageTransactionException">The transaction belongs to another storage, is not active, or the target page is owned by another transaction.</exception>
    protected unsafe void DeleteRecord(StorageTransaction transaction, PageId pageId, int slotIndex)
    {
        var owner = ValidateTransaction(transaction);

        using var handle = TouchPage(owner, pageId);
        var slotted = new SlottedPage(handle.Page);
        int oldLength = slotted.GetSlotLength(slotIndex);
        slotted.DeleteSlot(slotIndex);
        handle.MarkDirty();
        lock (_ownerLock) { _recordFreeBytes.Adjust((long)pageId, oldLength, handle.Entry.HasNestedWriter); }

        for (int index = 0; index < slotted.SlotCount; index++)
        {
            if (slotted.GetSlotLength(index) != 0)
            {
                return;
            }
        }

        // Reclaim through the same commit-time free path as FreeOwnerPages.
        // Rollback restores an existing page or returns a new allocation.
        var page = handle.Page;
        ulong pageOwner = page.OwnerId;
        RecordPageReclaiming?.Invoke(pageId);
        ClearBody(page);
        page.Type = PageType.Reclaimed;
        page.OwnerId = 0;
        slotted.Initialize();
        handle.MarkDirty();
        owner.RegisterPendingFree((long)pageId, pageOwner);
        lock (_ownerLock) { _recordFreeBytes.Remove((long)pageId); }
    }

    /// <summary>
    /// Deletes a record with auto-commit semantics.
    /// </summary>
    /// <param name="pageId">The page containing the record.</param>
    /// <param name="slotIndex">The slot index within the page.</param>
    protected void DeleteRecord(PageId pageId, int slotIndex)
    {
        using var transaction = BeginTransaction();
        DeleteRecord(transaction, pageId, slotIndex);
        transaction.Commit();
    }

    /// <summary>
    /// Updates a record within a storage transaction with new data.
    /// </summary>
    /// <param name="transaction">The owning storage transaction.</param>
    /// <param name="pageId">The page containing the record.</param>
    /// <param name="slotIndex">The slot index within the page.</param>
    /// <param name="data">The new record data.</param>
    /// <exception cref="StorageTransactionException">The transaction belongs to another storage, is not active, or the target page is owned by another transaction.</exception>
    protected unsafe void UpdateRecord(StorageTransaction transaction, PageId pageId, int slotIndex, ReadOnlySpan<byte> data)
    {
        var owner = ValidateTransaction(transaction);

        using var handle = TouchPage(owner, pageId);
        var slotted = new SlottedPage(handle.Page);
        int oldLength = slotted.GetSlotLength(slotIndex);
        bool compacted = false;
        if (data.Length > slotted.FreeSpace && data.Length > oldLength)
        {
            if (new ReadOnlySpan<byte>(handle.Page.Pointer, Page.Size).Overlaps(data)) { data = data.ToArray(); }
            if (slotted.TryCompactForUpdate(slotIndex, data.Length))
            {
                handle.MarkDirty();
                compacted = true;
            }
        }
        slotted.UpdateSlot(slotIndex, data);
        // Publish dirtiness after the replacement even if compaction was marked earlier.
        handle.MarkDirty();
        if (oldLength != data.Length || handle.Entry.HasNestedWriter)
        {
            lock (_ownerLock) { _recordFreeBytes.Adjust((long)pageId, oldLength - data.Length, handle.Entry.HasNestedWriter); }
        }
        if (compacted) { RecordPageCompacted?.Invoke(pageId); }
    }

    /// <summary>
    /// Updates a record with auto-commit semantics.
    /// </summary>
    /// <param name="pageId">The page containing the record.</param>
    /// <param name="slotIndex">The slot index within the page.</param>
    /// <param name="data">The new record data.</param>
    protected void UpdateRecord(PageId pageId, int slotIndex, ReadOnlySpan<byte> data)
    {
        using var transaction = BeginTransaction();
        UpdateRecord(transaction, pageId, slotIndex, data);
        transaction.Commit();
    }

    /// <summary>
    /// Updates a tuple at the specified page and slot by replacing its serialized bytes.
    /// </summary>
    /// <param name="pageId">The page containing the tuple.</param>
    /// <param name="slotIndex">The slot index within the page.</param>
    /// <param name="tuple">The updated tuple value.</param>
    protected void UpdateTuple(PageId pageId, int slotIndex, in StorageTuple tuple)
    {
        UpdateRecord(pageId, slotIndex, tuple.ToBytes());
    }

    /// <summary>
    /// Flushes all dirty pages to the underlying data stream, flushes the journal
    /// according to the selected durability policy, and updates the file header.
    /// </summary>
    protected void Flush()
    {
        ThrowIfOffline();
        WriteHeader(Volatile.Read(ref _checkpointActives));
        _journal?.Flush(forceDurable: RequiresDurableFlush);
    }

    /// <summary>
    /// Gets an iterator for scanning all storage units (records) across data pages.
    /// </summary>
    /// <remarks>
    /// Best for performing raw full-table scans through the entire storage resource.
    /// </remarks>
    /// <returns>A new storage unit iterator.</returns>
    public StorageUnitIterator GetUnitIterator()
    {
        return new StorageUnitIterator(_pageManager!, _freeSpaceMap);
    }

    /// <summary>
    /// Gets an iterator scoped to one owner's record chain: only data pages tagged
    /// with <paramref name="ownerId"/> are visited, so a scan of one object touches
    /// O(object) pages instead of O(storage). Owner zero iterates the shared,
    /// untagged record space.
    /// </summary>
    /// <param name="ownerId">The owner whose pages to scan.</param>
    /// <returns>A new storage unit iterator over the owner's pages.</returns>
    public StorageUnitIterator GetUnitIterator(ulong ownerId)
    {
        return new StorageUnitIterator(_pageManager!, _freeSpaceMap, SnapshotOwnerPages(ownerId), ownerId);
    }

    /// <summary>
    /// Gets an iterator over the records of one owner's chain that a filter admits. The filter
    /// decides from each record's first bytes, so a record it refuses costs neither a copy nor an
    /// allocation.
    /// </summary>
    /// <param name="ownerId">The owner whose pages to scan.</param>
    /// <param name="prefixLength">How many of a record's first bytes the filter reads, 256 at most.</param>
    /// <param name="filter">Decides which records the iterator returns. What it throws ends the move.</param>
    /// <returns>A new storage unit iterator over the admitted records of the owner's pages.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="prefixLength"/> is not between 1 and 256.</exception>
    /// <exception cref="ArgumentNullException"><paramref name="filter"/> is <c>null</c>.</exception>
    public StorageUnitIterator GetUnitIterator(ulong ownerId, int prefixLength, StorageUnitFilter filter)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(prefixLength);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(prefixLength, StorageUnitIterator.MaxPrefixLength);
        ArgumentNullException.ThrowIfNull(filter);

        var pages = SnapshotOwnerPages(ownerId);
        return new StorageUnitIterator(_pageManager!, _freeSpaceMap, pages, ownerId, prefixLength, filter);
    }

    /// <summary>
    /// Reports whether the specified owner has allocated data pages without loading pages
    /// or allocating a page-directory snapshot. The query takes constant time.
    /// </summary>
    /// <param name="ownerId">The owner whose record chain to inspect.</param>
    /// <returns>True when the owner has data pages; otherwise false.</returns>
    /// <remarks>
    /// This describes physical allocation, including retained versions. Releasing an owner's
    /// final page becomes visible here when its transaction commits, as with <see cref="GetOwnerPages"/>.
    /// </remarks>
    public bool HasOwnerPages(ulong ownerId)
    {
        lock (_ownerLock)
        {
            return _ownerPages.TryGetValue(ownerId, out var pages) && pages.Count != 0;
        }
    }

    /// <summary>Counts the owner's allocated index pages without copying its page directory.</summary>
    /// <param name="ownerId">The physical index owner to inspect.</param>
    /// <returns>The number of index pages currently held by the owner.</returns>
    /// <remarks>Runs in constant time. A release becomes visible when its storage transaction commits.</remarks>
    public int GetOwnerIndexPageCount(ulong ownerId)
    {
        lock (_ownerLock)
        {
            return _indexOwnerPages.TryGetValue(ownerId, out var pages) ? pages.Count : 0;
        }
    }

    /// <summary>Copies a bounded, ordered snapshot of nonzero index owners from the resident allocation directory.</summary>
    /// <param name="afterOwner">The exclusive lower owner identity; zero starts enumeration.</param>
    /// <param name="maximumOwners">The positive maximum number of owners to return.</param>
    /// <returns>Owner identities and each owner's lowest allocated index page, in ascending owner order.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="maximumOwners"/> is not positive.</exception>
    /// <remarks>No page is read. Each call snapshots independently; concurrent directory mutations may
    /// change later batches. Open-time consumers enumerate before admitting sessions.</remarks>
    public IReadOnlyList<(ulong OwnerId, PageId Page)> GetIndexOwners(ulong afterOwner, int maximumOwners = 64)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumOwners);
        lock (_ownerLock)
        {
            var selected = new PriorityQueue<(ulong OwnerId, PageId Page), ulong>(
                Comparer<ulong>.Create(static (left, right) => right.CompareTo(left)));
            foreach (var pair in _indexOwnerPages)
            {
                if (pair.Key <= afterOwner || pair.Value.Count == 0) { continue; }
                if (selected.Count == maximumOwners)
                {
                    selected.TryPeek(out _, out ulong largest);
                    if (pair.Key >= largest) { continue; }
                    selected.Dequeue();
                }
                selected.Enqueue((pair.Key, (PageId)pair.Value.Min), pair.Key);
            }
            var result = new List<(ulong OwnerId, PageId Page)>(selected.Count);
            while (selected.TryDequeue(out var item, out _)) { result.Add(item); }
            result.Sort(static (left, right) => left.OwnerId.CompareTo(right.OwnerId));
            return result;
        }
    }

    /// <summary>
    /// Gets a point-in-time snapshot of the data pages currently belonging to the
    /// specified owner's record chain, in ascending page order.
    /// </summary>
    /// <param name="ownerId">The owner whose pages to list.</param>
    /// <returns>The owner's data pages; empty when the owner holds none.</returns>
    public IReadOnlyList<PageId> GetOwnerPages(ulong ownerId)
    {
        long[] pages = SnapshotOwnerPages(ownerId);
        var result = new PageId[pages.Length];

        for (int i = 0; i < pages.Length; i++)
        {
            result[i] = (PageId)pages[i];
        }

        return result;
    }

    /// <summary>
    /// Gets a point-in-time snapshot of the index pages currently belonging to the
    /// specified owner, in ascending page order, including unregistered trees.
    /// </summary>
    /// <param name="ownerId">The owner whose index pages to list.</param>
    /// <returns>The owner's index pages; empty when the owner holds none.</returns>
    /// <remarks>
    /// The snapshot is independent of later allocations and releases. Released pages
    /// leave the directory when their transaction commits. Open rebuilds the directory
    /// from recovered page headers, including pages of trees no longer registered.
    /// </remarks>
    public IReadOnlyList<PageId> GetOwnerIndexPages(ulong ownerId)
    {
        lock (_ownerLock)
        {
            if (!_indexOwnerPages.TryGetValue(ownerId, out var pages) || pages.Count == 0)
            {
                return Array.Empty<PageId>();
            }

            var result = new PageId[pages.Count];
            int index = 0;
            foreach (long page in pages)
            {
                result[index++] = (PageId)page;
            }

            return result;
        }
    }

    /// <summary>
    /// Releases a bounded batch of the specified owner's data and index pages inside a
    /// transaction: each page is retyped <see cref="PageType.Reclaimed"/> under the
    /// write-ahead log. Commit returns the pages to the free-space map. Rollback
    /// restores the original chain and returns only new allocations to the map.
    /// </summary>
    /// <param name="transaction">The owning storage transaction.</param>
    /// <param name="ownerId">The owner whose chain to release.</param>
    /// <param name="maximumPages">The positive maximum number of pages to release; defaults to the whole owner.</param>
    /// <returns>The number of pages released; pages freed or reused after the directory snapshot are skipped.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="maximumPages"/> is not positive.</exception>
    /// <exception cref="StorageTransactionException">The transaction belongs to another storage, is not active, or a chain page is owned by another transaction.</exception>
    public unsafe int FreeOwnerPages(StorageTransaction transaction, ulong ownerId, int maximumPages = int.MaxValue)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumPages);
        var owner = ValidateTransaction(transaction);
        (PageId Id, long Generation)[] pages;
        lock (_ownerLock)
        {
            // Copy only the batch, never the whole chain. Index pages are kept out of
            // the record directory so row scans and empty-table probes remain unchanged.
            var batch = new List<(PageId, long)>(Math.Min(maximumPages, 64));
            if (_ownerPages.TryGetValue(ownerId, out var records))
            {
                foreach (long page in records)
                {
                    if (_freeSpaceMap.TryGetAllocationGeneration((PageId)page, out long generation))
                    {
                        batch.Add(((PageId)page, generation));
                    }
                    if (batch.Count == maximumPages) { break; }
                }
            }
            if (batch.Count < maximumPages && _indexOwnerPages.TryGetValue(ownerId, out var indexes))
            {
                foreach (long page in indexes)
                {
                    if (_freeSpaceMap.TryGetAllocationGeneration((PageId)page, out long generation))
                    {
                        batch.Add(((PageId)page, generation));
                    }
                    if (batch.Count == maximumPages) { break; }
                }
            }
            pages = batch.ToArray();
        }

        OwnerPageIdsReadForWrite?.Invoke();

        int released = 0;
        foreach (var (pageId, generation) in pages)
        {
            // Deleting the last record in this bracket may already have retyped
            // the page and cleared its tag. Its pending free still names this owner,
            // and its held write lock prevents reuse until the bracket commits.
            if (owner.PendingFrees is { } pending
                && pending.TryGetValue((long)pageId, out ulong pendingOwner) && pendingOwner == ownerId)
            {
                released++;
                continue;
            }

            // Retype under the transaction. A committed release replays as
            // Reclaimed, and the header scan rebuilds the map and directory.
            if (!TryTouchPage(owner, pageId, out var handle, generation))
            {
                continue;
            }

            using (handle)
            {
                var page = handle.Page;
                if (page.OwnerId != ownerId)
                {
                    continue;
                }

                ClearBody(page);
                page.Type = PageType.Reclaimed;
                page.OwnerId = 0;

                var slotted = new SlottedPage(page);
                slotted.Initialize();

                handle.MarkDirty();
                owner.RegisterPendingFree((long)pageId, ownerId);
                lock (_ownerLock) { _recordFreeBytes.Remove((long)pageId); }
                released++;
            }
        }

        return released;
    }

    /// <summary>
    /// Records a data page as belonging to an owner's chain and makes it the
    /// owner's current write page.
    /// </summary>
    private void RegisterOwnerPage(ulong ownerId, PageId pageId, bool empty = false)
    {
        lock (_ownerLock)
        {
            if (!_ownerPages.TryGetValue(ownerId, out var pages))
            {
                pages = new SortedSet<long>();
                _ownerPages[ownerId] = pages;
            }

            pages.Add((long)pageId);
            _unitScanPages?.Remove(ownerId);
            _currentWritePages[ownerId] = pageId;
            _recordFreeBytes.Register(ownerId, (long)pageId, empty ? SlottedPage.MaxRecordSize : null);
        }
    }

    private void RegisterIndexOwnerPage(ulong ownerId, PageId pageId)
    {
        lock (_ownerLock)
        {
            if (!_indexOwnerPages.TryGetValue(ownerId, out var pages))
            {
                pages = new SortedSet<long>();
                _indexOwnerPages.Add(ownerId, pages);
            }
            pages.Add((long)pageId);
        }
    }

    /// <summary>
    /// Snapshots an owner's page ids in ascending order.
    /// </summary>
    private long[] SnapshotOwnerPages(ulong ownerId)
    {
        lock (_ownerLock)
        {
            if (!_ownerPages.TryGetValue(ownerId, out var pages) || pages.Count == 0)
            {
                return Array.Empty<long>();
            }

            var snapshot = new long[pages.Count];
            pages.CopyTo(snapshot);
            return snapshot;
        }
    }

    /// <summary>
    /// Applies a committed transaction's page releases: the pages return to the
    /// free-space map and leave the owner directory. Deferred to commit so the
    /// allocator can never hand out a page whose release might still roll back.
    /// </summary>
    /// <remarks>
    /// Runs under the transaction lock, after the transaction's page write locks are released
    /// (<see cref="CompleteCommitted"/>). Each page is freed once, however many times the
    /// transaction released it (<see cref="StorageTransaction.RegisterPendingFree"/>): a second
    /// free could put the page back on the free list after another allocation took it.
    /// </remarks>
    private void ApplyPendingFrees(StorageTransaction transaction)
    {
        var pendingFrees = transaction.PendingFrees;

        if (pendingFrees is null)
        {
            return;
        }

        lock (_ownerLock)
        {
            foreach (var (pageId, ownerId) in pendingFrees)
            {
                ReleasePage(pageId, ownerId);
            }
        }
    }

    // Caller holds _transactionLock and _ownerLock, with the page unlocked.
    // Free publishes the id immediately, so nothing here may touch it afterwards.
    private void ReleasePage(long pageId, ulong ownerId)
    {
        _recordFreeBytes.Remove(pageId);
        if (_ownerPages.TryGetValue(ownerId, out var pages))
        {
            pages.Remove(pageId);
            _unitScanPages?.Remove(ownerId);
            if (pages.Count == 0) { _ownerPages.Remove(ownerId); }
        }
        if (_currentWritePages.TryGetValue(ownerId, out var current) && (long)current == pageId)
        {
            _currentWritePages.Remove(ownerId);
        }
        if (_indexOwnerPages.TryGetValue(ownerId, out var indexes))
        {
            indexes.Remove(pageId);
            if (indexes.Count == 0) { _indexOwnerPages.Remove(ownerId); }
        }
        _freeSpaceMap.Free((PageId)pageId);
    }

    /// <summary>
    /// Commits a storage transaction: appends, for every touched page it changed, the byte runs
    /// that differ from the page's pre-image (a page delta, or a committed full image when the
    /// delta passes half a page and the image is hardly longer), then a commit record, then — unless
    /// the caller owns durability through a later record — applies the selected journal
    /// durability policy before returning (#1253).
    /// </summary>
    /// <remarks>
    /// Each record names the LSN the page carried, the LSN of the page's last record (its full
    /// page image when this transaction journaled one), and the page is then stamped with the new
    /// record's LSN: the chain recovery follows. A page the transaction touched and left unchanged
    /// journals nothing and keeps its LSN.
    /// </remarks>
    internal unsafe void CommitTransaction(StorageTransaction transaction, bool awaitDurability = true)
    {
        TransactionCommitting?.Invoke(transaction);
        // Read once: the setting in effect when the commit starts decides both the check below and
        // the wait after the commit record, so a concurrent change cannot pass the check under one
        // mode and wait under another (owner decision 26 of 2026-10-06; PostgreSQL reads
        // synchronous_commit once per commit, xact.c:1540-1542).
        var durability = CommitDurability;

        // A durable wait the journal cannot provide is refused before anything is journaled
        // (#1018): the bracket stays active and the caller rolls it back, which recovery agrees
        // with because no commit record exists. Refused after the commit record instead, the
        // caller's rollback restored pre-images and their base LSNs that the journal had already
        // moved past, the page's next delta named that old base, and the next open refused the
        // whole file set with a chain gap (#1253 review). Engines never get here:
        // ConfigureCommitDurability refuses a durable mode on such a store first, but the public
        // CommitDurability setter does not, and the journal's handle can change underneath.
        if (awaitDurability && durability != StorageCommitDurability.None && !Journal.SupportsDurableFlush)
        {
            throw new NotSupportedException(
                string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.StorageCommitTransactionNotSupported, transaction.Sequence, durability));
        }

        // Deterministic page order keeps the journal replayable and testable.
        var pageIds = new List<long>(transaction.PreImages.Keys);
        pageIds.Sort();

        byte[]? before = null;
        byte[] delta = ArrayPool<byte>.Shared.Rent(PageImageCodec.MaximumPayloadLength);
        byte[]? image = null;
        try
        {
            foreach (long pageId in pageIds)
            {
                using var handle = _pageManager!.GetPage((PageId)pageId);
                var page = handle.Page;
                var current = new ReadOnlySpan<byte>(page.Pointer, Page.Size);
                var preImage = transaction.PreImages[pageId];
                ReadOnlySpan<byte> reference = preImage.Copy;
                if (reference.IsEmpty)
                {
                    before ??= ArrayPool<byte>.Shared.Rent(Page.Size);
                    var decoded = before.AsSpan(0, Page.Size);
                    LoadPreImage(preImage, decoded);
                    reference = decoded;
                }
                ThrowIfLsnMoved(pageId, page.Lsn, preImage.BaseLsn);

                int runsLength = PageImageCodec.EncodeRuns(
                    reference, current, delta.AsSpan(PageImageCodec.BaseLsnSize));
                if (runsLength == 0)
                {
                    _consistency?.CommittedUnchanged(pageId, current);
                    continue;
                }

                var type = JournalRecordType.PageDelta;
                var payload = delta;
                if (runsLength > PageImageCodec.CommittedImageThreshold)
                {
                    // Most of the page changed (a rewritten Blob page, a page a delete cleared): its
                    // full image may be shorter than the delta, and needs no base content to apply.
                    image ??= ArrayPool<byte>.Shared.Rent(PageImageCodec.MaximumPayloadLength);
                    int imageLength = PageImageCodec.EncodeImage(current, image.AsSpan(PageImageCodec.BaseLsnSize));
                    if (imageLength <= runsLength + PageImageCodec.CommittedImageSlack)
                    {
                        type = JournalRecordType.CommittedPageImage;
                        payload = image;
                        runsLength = imageLength;
                    }
                }

                // The base: the LSN of the page's last record, which recovery's rebuilt page carries.
                BinaryPrimitives.WriteInt64LittleEndian(payload, preImage.BaseLsn);
                var record = payload.AsSpan(0, PageImageCodec.BaseLsnSize + runsLength);
                long lsn = _journal!.AppendPageRecord(transaction.Sequence, (PageId)pageId, type, record, out var location);
                _consistency?.CommitRecordJournaled(transaction.Sequence, pageId, type, location, record, current);

                handle.BeginWrite(transaction);
                page.Lsn = lsn;
                handle.MarkDirty();
            }
        }
        finally
        {
            if (before is not null) { ArrayPool<byte>.Shared.Return(before); }
            ArrayPool<byte>.Shared.Return(delta);
            if (image is not null)
            {
                ArrayPool<byte>.Shared.Return(image);
            }
        }

        try
        {
            long commitLsn = _journal!.AppendCommit(transaction);
            _consistency?.CommitRecordAppended(transaction.Sequence);
            if (awaitDurability)
            {
                AwaitCommitDurable(commitLsn, durability);
            }
            CompleteCommitted(transaction);
        }
        catch (Exception failure) when (transaction.CommitRecordLsn != 0)
        {
            // Every failure after append, including a notification in AppendCommit,
            // must fence the storage before the bracket can be mistaken for an abort.
            throw UnconfirmedCommit(transaction, failure);
        }
    }

    internal void ConfirmCommit(StorageTransaction transaction)
    {
        var durability = CommitDurability;
        long commitLsn = transaction.CommitRecordLsn;
        try
        {
            // A flush outside the group gate can cover a deferred record without
            // notifying the gate. In that case even signaling a worker is unnecessary.
            if (_journal!.DurableLsn >= commitLsn) { return; }
            AwaitCommitDurable(commitLsn, durability);
        }
        catch (Exception failure)
        {
            // The bracket has ended. Every confirmation failure still requires the fence.
            throw UnconfirmedCommit(transaction, failure);
        }
    }

    private StorageOfflineException FenceCommitFailure(Exception failure)
        => OfflineError ?? GoOffline(StorageOfflineException.Create(StorageOfflineCause.JournalFlush,
            ErrorMessages.CommitConfirmation, failure));

    private StorageOfflineException UnconfirmedCommit(StorageTransaction transaction, Exception failure)
    {
        var offline = FenceCommitFailure(failure);
        lock (_transactionLock)
        {
            // A failed free may have retired the writer without ending the bracket.
            // Leave any remaining frees to recovery. A deferred wait already ended it.
            if (_activeBrackets.ContainsKey(transaction))
            {
                if (transaction.IsActive) { ReleasePageWriteLocks(transaction); }
                EndBracket(transaction);
            }
        }
        StorageEventSource.Log.StorageCommitUnconfirmed(this, transaction.Sequence, transaction.CommitRecordLsn, offline);
        return StorageOfflineException.CommitUnconfirmed(offline);
    }

    /// <summary>
    /// Ends a bracket whose commit record is in the journal. Its page locks are
    /// released before its pending frees take effect, all under the transaction lock.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Every page write lock is taken under the transaction lock (<see cref="RegisterTouch"/>), so
    /// dropping the bracket's locks before its pages reach the free-space map, inside that one
    /// hold, means no page is ever on the free list while this bracket write-locks it. Another
    /// transaction may take a freed page from the map the moment it is there: its touch of the
    /// page waits for the transaction lock, and then finds the page unlocked. The two steps used
    /// to run the other way round under separate locks, and an allocation that took a freed page
    /// between them failed with "write-locked by" this bracket (the #1157 concurrency test on CI
    /// runners with fewer cores than the test has threads).
    /// </para>
    /// <para>
    /// PostgreSQL meets the same hazard on the allocating side: an index page the free-space map
    /// reports is used only if its buffer lock can be taken without waiting, because a page someone
    /// holds is not really free (<c>_bt_allocbuf</c>, <c>src/backend/access/nbtree/nbtpage.c:862-951</c>),
    /// and VACUUM records a deleted page in the map only once no transaction can still reach it
    /// (<c>_bt_pendingfsm_finalize</c>, <c>nbtpage.c:3013-3068</c>). Here a page reaches the map only
    /// after its last holder let go of it, so an allocation never has to skip one.
    /// </para>
    /// </remarks>
    private void CompleteCommitted(StorageTransaction transaction)
    {
        lock (_transactionLock)
        {
            ReleasePageWriteLocks(transaction);
            ApplyPendingFrees(transaction);
            EndBracket(transaction);
        }
    }

    /// <summary>
    /// Decodes a page's runs into <paramref name="destination"/> with the content outside the LSN
    /// and checksum fields, and the LSN of the page's last record. A spilled pre-image is read back
    /// from its full page image record in the journal.
    /// </summary>
    /// <param name="preImage">The pre-image.</param>
    /// <param name="destination">A page, <see cref="Page.Size"/> bytes.</param>
    private void LoadPreImage(in StoragePreImage preImage, Span<byte> destination)
    {
        string? problem;
        if (preImage.Runs is { } runs)
        {
            problem = PageImageCodec.TryApplyImage(runs, destination);
        }
        else
        {
            byte[] payload = ArrayPool<byte>.Shared.Rent(PageImageCodec.MaximumPayloadLength);
            try
            {
                int length = _journal!.ReadPageRecord(preImage.Location, payload);
                problem = PageImageCodec.TryApplyImage(payload.AsSpan(0, length), destination);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(payload);
            }
        }

        if (problem is not null)
        {
            // The runs were encoded by this process (or verified by their frame's checksum when
            // read back), so this is a defect, not damage on disk.
            throw new InvalidOperationException(string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.StorageLoadPreImageFailure, problem));
        }

        BinaryPrimitives.WriteInt64LittleEndian(destination[Page.LsnFieldOffset..], preImage.BaseLsn);
    }

    /// <summary>
    /// Restores one page a rolling-back transaction touched to its pre-image, in the buffer pool,
    /// so that a reader holding only a pin never sees it half restored (#1371).
    /// </summary>
    /// <remarks>
    /// A copy is already a complete private page. Otherwise the restored page is built in
    /// <paramref name="image"/> first, including any journal read. Only then is the live page
    /// changed, by one copy of the whole image inside the page's restore sequence
    /// (<see cref="StorageBufferPool.BufferEntry.BeginRestore"/>). A byte the pre-image shares with
    /// the page, such as every committed record beside the failed bracket's inserts, keeps its
    /// value throughout; a read that overlaps the copy sees the sequence move and reads again.
    /// Applying the pre-image to the live page directly, as before, cleared the page and then
    /// rewrote it run by run: a committed record on the page read as reclaimed meanwhile, and the
    /// models above skipped its row.
    /// </remarks>
    /// <param name="transaction">The physical bracket restoring the page.</param>
    /// <param name="pageId">The page.</param>
    /// <param name="preImage">Its pre-image.</param>
    /// <param name="image">A scratch buffer of at least <see cref="Page.Size"/> bytes.</param>
    private unsafe void RestorePage(StorageTransaction transaction, long pageId, in StoragePreImage preImage, byte[] image)
    {
        using var handle = _pageManager!.GetPage((PageId)pageId);
        var page = new Span<byte>(handle.Page.Pointer, Page.Size);
        // The content and the LSN of the page's last record together: the page as recovery
        // rebuilds it, so the next transaction's delta names the right base.
        ReadOnlySpan<byte> restored = preImage.Copy;
        if (restored.IsEmpty)
        {
            var decoded = image.AsSpan(0, Page.Size);
            page.CopyTo(decoded);
            LoadPreImage(preImage, decoded);
            restored = decoded;
        }

        var entry = handle.Entry;
        entry.BeginRestore(transaction);
        try
        {
            restored.CopyTo(page);
        }
        finally
        {
            entry.EndRestore();
        }

        handle.MarkDirty();
        _consistency?.RolledBack(pageId, page);
        // ReleasePage removes new pages' hints with their directory entries.
        if (preImage.AllocationOwnerId.HasValue) { return; }
        lock (_ownerLock)
        {
            if (handle.Page.Type == PageType.Data && _ownerPages.TryGetValue(handle.Page.OwnerId, out var pages) && pages.Contains(pageId))
            {
                var slotted = new SlottedPage(handle.Page);
                _recordFreeBytes.RegisterHeader(handle.Page.OwnerId, pageId, slotted.SlotCount, slotted.FreeDataEnd);
            }
            else { _recordFreeBytes.Remove(pageId); }
        }
    }

    /// <summary>
    /// Restores one page (<see cref="RestorePage"/>), and repeats a failure
    /// <see cref="restoreAttempts"/> times in all with a growing pause: a device that failed once
    /// often works again, and a pool whose frames are all pinned frees one soon.
    /// </summary>
    /// <param name="transaction">The physical bracket restoring the page.</param>
    /// <param name="pageId">The page.</param>
    /// <param name="preImage">Its pre-image.</param>
    /// <param name="image">A scratch buffer of at least <see cref="Page.Size"/> bytes.</param>
    private void RestorePageWithRetry(StorageTransaction transaction, long pageId, in StoragePreImage preImage, byte[] image)
    {
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                if (attempt > 1) { Thread.Sleep((attempt - 1) * restorePauseMilliseconds); }
                RestorePage(transaction, pageId, preImage, image);
                return;
            }
            // Any failure of the device or the pool, an interrupted pause included: a restore changes
            // the page only once everything it needs is in memory, so repeating it is safe. An
            // InvalidOperationException is a closed pool or a fault of the engine itself, which the
            // consistency check reports; repeating the restore would hide it.
            catch (Exception exception) when (attempt < restoreAttempts && !IsOffline && exception is not InvalidOperationException)
            {
            }
        }
    }

    /// <summary>
    /// Refuses to journal a page change whose page no longer carries the LSN its transaction found:
    /// only the transaction's own first touch stamps a page's LSN until it completes, so another
    /// LSN means the page was changed outside the storage transaction, and a delta naming either
    /// LSN would leave recovery a page it cannot rebuild.
    /// </summary>
    private static void ThrowIfLsnMoved(long pageId, long pageLsn, long baseLsn)
    {
        if (pageLsn != baseLsn)
        {
            throw new InvalidOperationException(
                string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.StorageThrowIfLsnMovedFailure, pageId, pageLsn, baseLsn));
        }
    }

    /// <summary>
    /// Tells the debug consistency check that a page was rewritten outside the journal on purpose
    /// (the page manager's allocation clear and its raw <see cref="StoragePageManager.FreePage"/>).
    /// </summary>
    private void ForgetShadow(long pageId) => _consistency?.Forget(pageId);

    /// <summary>
    /// Reads the data file's copy of a page for the consistency check's audit of an imaging touch;
    /// false when the file does not reach the page.
    /// </summary>
    private bool ReadStoredPage(long pageId, byte[] buffer) => _bufferPool.TryReadStored((PageId)pageId, Data, buffer);

    /// <summary>
    /// Reads a page as the storage holds it now, for the consistency check's checkpoint audit: the
    /// buffer pool's copy when the page is resident, otherwise the data file's.
    /// </summary>
    private unsafe void ReadPageForAudit(long pageId, byte[] buffer)
    {
        if (_bufferPool.TryGet((PageId)pageId, out var handle) && handle is not null)
        {
            using (handle)
            {
                new ReadOnlySpan<byte>(handle.Page.Pointer, Page.Size).CopyTo(buffer);
            }

            return;
        }

        if (!ReadStoredPage(pageId, buffer))
        {
            // A shadowed page past the end of the data file: its records describe a page the file
            // never reached, which is an inconsistency the compare reports against zeros.
            Array.Clear(buffer);
        }
    }

    /// <summary>
    /// Rolls a storage transaction back: restores every touched page to its pre-image
    /// in the buffer pool and appends a rollback record.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The rollback record is advisory: recovery redoes no change of a transaction without
    /// a commit record. Once the pages are restored the transaction therefore ends even
    /// when the record cannot be appended: its page write locks and its place in the
    /// active count are released before the append failure propagates, so a journal
    /// failure cannot leave the storage refusing every later checkpoint.
    /// </para>
    /// <para>
    /// Restoring a page needs the device when the pool evicted it: the page is read back, and the
    /// frame it takes may hold a changed page that has to be written first. A failure there is
    /// repeated a few times (<see cref="RestorePageWithRetry"/>). When it persists the storage
    /// goes offline (<see cref="StorageOfflineCause.PageRestore"/>) and the transaction ends: no
    /// caller repeats a rollback, so leaving it active would keep its page write locks and refuse
    /// every checkpoint for the life of the process, over pages that hold half of its changes.
    /// The latches the transaction enlisted refuse every later hold
    /// (<see cref="StoragePageLatch"/>), so a reader that waited for one gets the storage's error
    /// and not a structure restored in part. The reopen's recovery rebuilds the pages without the
    /// transaction.
    /// </para>
    /// <para>
    /// The pages are restored in place, and no reader sees one half restored (#1371). Each page
    /// has a complete private image before it is copied over the live page in one
    /// pass (<see cref="RestorePage"/>), so the bytes the pre-image shares with the page never
    /// change, and the copy is bracketed by the page's restore sequence, which a record read
    /// confirms against. The pages of latched structures (<see cref="StoragePageLatch"/>), whose
    /// readers must see the structure whole and not only each page whole, are restored last,
    /// while every latch the transaction enlisted is held exclusively, so such a reader sees the
    /// structure as the transaction left it or as it was before, never a parent restored before
    /// its child. Every other page is restored first, with no latch held, so a large statement's
    /// record pages, and the journal reads of their spilled pre-images, do not hold off the
    /// readers of the indexes it changed. The latches are released before the rollback record is
    /// appended.
    /// </para>
    /// </remarks>
    /// <exception cref="StorageOfflineException">
    /// The pages could not be restored, or the rollback record could not be appended.
    /// </exception>
    internal void RollbackTransaction(StorageTransaction transaction)
    {
        if (transaction.CommitRecordLsn > 0)
        {
            // A defect, whatever the check mode: a bracket whose commit record is in the journal
            // always ends committed (CommitTransaction), because recovery redoes it. Rolling it back
            // would restore bases its deltas moved past and break the pages' chains (#1018).
            throw new InvalidOperationException(
                string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.StorageRollbackTransactionFailure, transaction.Sequence, transaction.CommitRecordLsn));
        }

        byte[] image = ArrayPool<byte>.Shared.Rent(Page.Size);
        List<StoragePageLatch>? latches = null;
        try
        {
            // Pages read under a pin first, with no latch held: their readers need no latch, and
            // need not see them restored together with the latched structures' pages. Stamped
            // index versions use snapshot visibility; unversioned physical entries keep their
            // inline payload on the latched page itself. Mutable pages referenced by an
            // unversioned entry must share its latch to restore atomically.
            bool latchedPages = false;
            bool allocations = false;
            foreach (var (pageId, preImage) in transaction.PreImages)
            {
                allocations |= preImage.AllocationOwnerId.HasValue;
                if (transaction.IsLatchedPage(pageId))
                {
                    latchedPages = true;
                    continue;
                }

                RestorePageWithRetry(transaction, pageId, preImage, image);
            }

            if (latchedPages)
            {
                latches = transaction.EnterLatchesForRestore();
                // A child can have been allocated before its parent was touched.
                // Remove every existing pointer before reclaiming the new pages.
                foreach (var (pageId, preImage) in transaction.PreImages)
                {
                    if (!preImage.AllocationOwnerId.HasValue && transaction.IsLatchedPage(pageId))
                    {
                        RestorePageWithRetry(transaction, pageId, preImage, image);
                    }
                }
                if (allocations)
                {
                    foreach (var (pageId, preImage) in transaction.PreImages)
                    {
                        if (preImage.AllocationOwnerId.HasValue && transaction.IsLatchedPage(pageId))
                        {
                            RestorePageWithRetry(transaction, pageId, preImage, image);
                        }
                    }
                }
            }

            // Once any id is reusable, this bracket must never restore another pre-image.
            _consistency?.Abandon(transaction.Sequence);
            lock (_transactionLock)
            {
                ReleasePageWriteLocks(transaction);
                if (allocations)
                {
                    lock (_ownerLock)
                    {
                        foreach (var (pageId, preImage) in transaction.PreImages)
                        {
                            if (preImage.AllocationOwnerId is ulong ownerId) { ReleasePage(pageId, ownerId); }
                        }
                    }
                }
            }
        }
        // Any failure but a closed pool, which has no page left to restore: whatever it was, the
        // pages still hold changes of the transaction.
        catch (Exception exception) when (exception is not ObjectDisposedException)
        {
            var offline = GoOffline(StorageOfflineException.PageRestoreFailed(exception));
            foreach (var latch in transaction.Latches) { latch.Refuse(offline); }
            lock (_transactionLock)
            {
                if (transaction.IsActive) { ReleasePageWriteLocks(transaction); }
                EndBracket(transaction);
            }
            throw offline;
        }
        finally
        {
            StorageTransaction.ExitLatches(latches);
            ArrayPool<byte>.Shared.Return(image);
        }

        // Keep checkpoints excluded through the advisory record without holding
        // a structure latch or a storage monitor across the journal append.
        try
        {
            _journal!.AppendRollback(transaction.Sequence);
        }
        finally
        {
            lock (_transactionLock) { EndBracket(transaction); }
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (!_disposed)
        {
            long closing = StorageEventSource.Log.StorageClosing();
            try
            {
                ShutdownFlush();
                _journal?.Dispose();
            }
            finally
            {
                _bufferPool.Dispose();

                // Dispose all three streams
                Data.Dispose();
                Journal.Dispose();
                Backup.Dispose();

                _disposed = true;
                ReportClosed(closing);
            }
        }
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (!_disposed)
        {
            long closing = StorageEventSource.Log.StorageClosing();
            try
            {
                ShutdownFlush();

                if (_journal != null)
                {
                    await _journal.DisposeAsync().ConfigureAwait(false);
                }
            }
            finally
            {
                _bufferPool.Dispose();

                // Dispose all three streams. No await captures the caller's context: a second
                // database Dispose, and an engine's drop and offline reopen, block on this close.
                await Data.DisposeAsync().ConfigureAwait(false);
                await Journal.DisposeAsync().ConfigureAwait(false);
                await Backup.DisposeAsync().ConfigureAwait(false);

                _disposed = true;
                ReportClosed(closing);
            }
        }
    }

    private void GuardWrite()
    {
        if (_recoveredView is not null) { throw new NotSupportedException(ErrorMessages.RecoveredViewReadOnly); }
        ThrowIfOffline();
    }

    /// <summary>
    /// Flushes state on shutdown: a clean checkpoint when no transactions are active
    /// (so the next open recovers instantly), otherwise flushes according to the
    /// selected durability policy. The write-ahead gate has kept the journal ahead
    /// of any stolen page, so recovery rebuilds every page an abandoned transaction
    /// changed from the full page image it journaled first. Non-durable mode makes no promise that those bytes survive.
    /// </summary>
    /// <remarks>
    /// An opened file set that nothing was written through writes nothing on
    /// shutdown: the files stay byte-identical, and a journal whose open-time
    /// checkpoint the owner deferred (to analyze it first) is not truncated
    /// unanalyzed — closing then is equivalent to a crash right after recovery,
    /// which the next open already handles. That is what lets an engine refuse a
    /// database at open (an unsupported format, say) without writing to it on the
    /// way out; the open's own recovery has still run.
    /// </remarks>
    private void ShutdownFlush()
    {
        if (_recoveredView is not null || _pageManager is null || _journal is null)
        {
            return;
        }

        if (IsOffline)
        {
            // A durable flush (#1243), a drain of the journal's append buffer (#1252), a header
            // slot write (#1268) or a page restore failed, or the engine gave up: nothing may be
            // written after it, and the records still in the buffer are never written. The journal on the media is what the next open's
            // recovery reads; it decides every unconfirmed commit, and pages left dirty in the pool
            // are rebuilt from it or were never committed.
            StorageEventSource.Log.ShutdownFlushSkipped(this, OfflineError);
            return;
        }

        if (IsUnwrittenSinceOpen())
        {
            return;
        }

        bool idle;
        lock (_transactionLock)
        {
            idle = _activeTransactionCount == 0;
        }

        if (idle)
        {
            Checkpoint();
        }
        else
        {
            // Not a checkpoint: the journal keeps its records, and the new header generation
            // carries the anchor the last checkpoint wrote, so it still matches the journal's
            // truncation point.
            WriteHeader(Volatile.Read(ref _checkpointActives));
            _journal.Flush(forceDurable: RequiresDurableFlush);
        }
    }

    /// <summary>
    /// Whether nothing has been written through this opened file set. Sequence
    /// reservations include logical readers that append no lifecycle records.
    /// An unchanged journal position, an unchanged sequence counter (no reservation
    /// either) and no active physical transaction mean no page was dirtied and
    /// no header field moved since recovery finished.
    /// </summary>
    private bool IsUnwrittenSinceOpen()
    {
        if (_openedAt is not { } openedAt)
        {
            return false;
        }

        lock (_transactionLock)
        {
            if (_activeTransactionCount > 0 || _nextTransactionSequence != openedAt.Sequence)
            {
                return false;
            }
        }

        return _journal!.LastLsn == openedAt.Lsn;
    }

    private bool RequiresDurableFlush => CommitDurability != StorageCommitDurability.None;

    /// <summary>
    /// Throws <see cref="StorageOfflineException"/> when the storage is offline (see
    /// <see cref="OfflineError"/>).
    /// </summary>
    private void ThrowIfOffline()
    {
        if (OfflineError is { } offline)
        {
            throw StorageOfflineException.Refusal(offline);
        }
    }

    /// <summary>
    /// Takes the storage offline after a failed durable flush of its data file: the journal is
    /// latched too, so nothing more is appended, and the group-commit waiters are released.
    /// PostgreSQL panics on a failed data-file fsync unless <c>data_sync_retry</c> is on, because
    /// the write-back may have been dropped while the pages left the buffer pool clean, and a
    /// later fsync "might falsely report success" (<c>data_sync_elevel</c>,
    /// <c>src/backend/storage/file/fd.c:3966-3987</c>); a later checkpoint here would then
    /// truncate the journal over the lost pages.
    /// </summary>
    /// <param name="cause">The failed flush.</param>
    /// <returns>The exception the caller throws.</returns>
    private StorageOfflineException TakeOffline(Exception cause)
        => GoOffline(StorageOfflineException.Create(StorageOfflineCause.DataFlush, cause));

    /// <summary>
    /// Takes the storage offline with <paramref name="offline"/>, unless it already is (see
    /// <see cref="Latch"/>).
    /// </summary>
    /// <param name="offline">The error that takes the storage offline.</param>
    /// <returns>
    /// <paramref name="offline"/> when it took the storage offline; otherwise the refusal of the
    /// error that did, so a failure that lost a race reports the error <see cref="OfflineError"/>
    /// and <see cref="OnOffline"/> carry, not its own.
    /// </returns>
    private StorageOfflineException GoOffline(StorageOfflineException offline)
    {
        Latch(offline);
        var first = OfflineError ?? offline;
        return ReferenceEquals(first, offline) ? offline : StorageOfflineException.Refusal(first);
    }

    /// <summary>
    /// Takes the storage offline with <paramref name="error"/>, unless it already is. With a journal
    /// attached, the journal's latch is the storage's: it keeps the first error whichever path set
    /// it (its own failed drain or fsync included), releases the group-commit waiters
    /// (<see cref="StorageJournal.WentOffline"/>) and raises <see cref="OnOffline"/> once with that
    /// first error, on this thread when no other raised it yet. Before #1268's review the storage
    /// kept a latch of its own beside the journal's and <see cref="OfflineError"/> read it first, so
    /// a header slot write or data-file fsync that failed after a drain had already taken the
    /// journal offline replaced the error <see cref="OnOffline"/> had been raised with.
    /// </summary>
    /// <param name="error">The error that takes the storage offline.</param>
    private void Latch(StorageOfflineException error)
    {
        if (_journal is { } journal)
        {
            // Idempotent: a journal already offline keeps its error and raises at most once.
            journal.TakeOffline(error);
        }
        else if (Interlocked.CompareExchange(ref _offline, error, null) is null)
        {
            _groupCommitGate.Abandon();
            RaiseOffline(error);
        }
    }

    /// <summary>
    /// Flushes the data file by the durability policy. A durable flush that fails takes the
    /// storage offline (<see cref="TakeOffline(Exception)"/>) and throws <see cref="StorageOfflineException"/>.
    /// </summary>
    private void FlushData()
    {
        if (!RequiresDurableFlush)
        {
            Data.Flush(durable: false);
            return;
        }

        try
        {
            Data.Flush(durable: true);
        }
        catch (Exception exception) when (exception is not (StorageOfflineException or ObjectDisposedException or NotSupportedException))
        {
            throw TakeOffline(exception);
        }
    }

    /// <summary>
    /// The write-ahead gate: before a page whose LSN is <paramref name="lsn"/> reaches the data
    /// file, the journal holds every record up to it — durably when the policy flushes durably,
    /// and at least out of the append buffer otherwise (#1252), so the full page image a
    /// stolen page is rebuilt from is never still in the process when the page is on the file.
    /// </summary>
    private void FlushWriteAhead(long lsn)
    {
        if (RequiresDurableFlush)
        {
            _journal!.EnsureDurable(lsn);
        }
        else
        {
            // Preserve journal-before-page write ordering without claiming that
            // an ordinary flush makes either memory or buffered bytes durable.
            _journal!.EnsureWritten(lsn);
        }
    }

    private StorageTransaction ValidateTransaction(StorageTransaction transaction)
    {
        ArgumentNullException.ThrowIfNull(transaction);

        if (!ReferenceEquals(transaction.Owner, this))
        {
            throw new StorageTransactionException(StorageTransactionErrorCode.ForeignStorage, string.Format(System.Globalization.CultureInfo.CurrentCulture,
                ErrorMessages.TransactionStorageMismatch, transaction.Sequence, transaction.Owner.Name, Name));
        }

        if (!transaction.IsActive)
        {
            throw new StorageTransactionException(string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.StorageValidateTransactionFailure, transaction.Sequence));
        }

        // A record change would extend the file or dirty a page that can never be written.
        ThrowIfOffline();
        return transaction;
    }

    /// <summary>
    /// Pins a page for modification by a transaction: acquires the page write lock
    /// and captures the pre-image on first touch.
    /// </summary>
    private StoragePageHandle TouchPage(StorageTransaction transaction, PageId pageId)
    {
        if (!TryTouchPage(transaction, pageId, out var handle))
        {
            throw new StorageIOException(string.Format(System.Globalization.CultureInfo.CurrentCulture,
                ErrorMessages.PageNotAllocated, (long)pageId));
        }

        return handle;
    }

    // Called before commit journals any page or ends the physical bracket.
    internal Action<StorageTransaction>? TransactionCommitting { get; set; }

    // Test rendezvous after an owner-directory read, with _ownerLock released.
    internal Action? OwnerPageIdsReadForWrite;

    // Test rendezvous after the pin, before the allocation is revalidated and locked.
    // No map or pool monitor is held; a handler may complete a different bracket.
    internal Action<PageId>? PagePinnedForWrite;

    // Cold-path test rendezvous while the compacted page still has its D1 mutable scope.
    internal Action<PageId>? RecordPageCompacted;
    internal Action<PageId>? RecordPageSelectedForReuse;
    internal Action<PageId>? RecordPageReclaiming;

    private void InvalidateRecordFreeBytes(StoragePageHandle handle)
    {
        if (handle.Page.Type != PageType.Data) { return; }
        lock (_ownerLock) { _recordFreeBytes.MarkUnknown((long)handle.Id); }
    }

    private void MeasureRecordFreeBytes(StoragePageHandle handle, SlottedPage slotted)
    {
        int capacity = slotted.GetInsertionCapacity();
        lock (_ownerLock) { _recordFreeBytes.Measure((long)handle.Id, capacity, handle.Entry.HasNestedWriter); }
    }

    private unsafe bool MeasureRecordCandidate(StorageTransaction transaction, PageId pageId, long generation, ulong ownerId, int minimum)
    {
        if (!_pageManager!.TryGetPage(pageId, out var pin, out _)) { return false; }
        using (pin)
        {
            PagePinnedForWrite?.Invoke(pageId);
            lock (_transactionLock)
            {
                if (!_freeSpaceMap.IsAllocationCurrent(pageId, generation)
                    || _pageWriteLocks.TryGetValue((long)pageId, out var writer) && !ReferenceEquals(writer, transaction)) { return false; }
            }
            // Copy only geometry under a read pin. No write lock, pre-image, LSN
            // stamp or dirtying is needed to reject a full candidate after reopen.
            byte* copy = stackalloc byte[Page.Size];
            var destination = new Span<byte>(copy, Page.Size);
            var entry = pin.Entry;
            while (true)
            {
                if (!entry.TryBeginRead(out long sequence)) { return false; }
                var source = new ReadOnlySpan<byte>(pin.Page.Pointer, Page.Size);
                source[..Page.HeaderSize].CopyTo(destination);
                int slots = ((Page.Header*)copy)->SlotCount;
                int bytes = Math.Min(slots, (Page.Size - Page.HeaderSize) / sizeof(PageSlot)) * sizeof(PageSlot);
                source[(Page.Size - bytes)..].CopyTo(destination[(Page.Size - bytes)..]);
                if (!entry.IsUnchangedSince(sequence)) { continue; }
                var page = new Page(copy);
                if (page.Type != PageType.Data || page.OwnerId != ownerId) { return false; }
                int capacity = new SlottedPage(page).GetInsertionCapacity();
                lock (_transactionLock)
                {
                    if (!_freeSpaceMap.IsAllocationCurrent(pageId, generation)
                        || _pageWriteLocks.TryGetValue((long)pageId, out var writer) && !ReferenceEquals(writer, transaction)) { return false; }
                    lock (_ownerLock)
                    {
                        if (!entry.IsUnchangedSince(sequence)) { continue; }
                        _recordFreeBytes.Measure((long)pageId, capacity, entry.HasWriter);
                    }
                }
                return capacity >= minimum;
            }
        }
    }

    private bool TryTouchPage(StorageTransaction transaction, PageId pageId, [NotNullWhen(true)] out StoragePageHandle? handle, long? learnedGeneration = null, bool skipLocked = false)
    {
        handle = null;
        if (!_pageManager!.TryGetPage(pageId, out var pinned, out long generation))
        {
            return false;
        }

        try
        {
            PagePinnedForWrite?.Invoke(pageId);
            if (!RegisterTouch(transaction, pinned, learnedGeneration ?? generation, skipLocked: skipLocked))
            {
                pinned.Dispose();
                return false;
            }

            pinned.BeginWrite(transaction);
            handle = pinned;
            return true;
        }
        catch
        {
            pinned.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Initializes the slots and owner tag after first touch so rollback and
    /// recovery both restore an unowned, reclaimed page.
    /// </summary>
    private StoragePageHandle AllocateDataPage(StorageTransaction transaction, ulong ownerId, out SlottedPage slotted)
    {
        var handle = AllocateTouchedPage(transaction, PageType.Data, ownerId, initializeSlots: true);
        slotted = new SlottedPage(handle.Page);
        return handle;
    }

    private void ReleaseFailedAllocation(StoragePageHandle handle)
    {
        // RegisterTouch has dropped the write lock under _transactionLock.
        // The page is still Reclaimed and has never entered an owner directory.
        var id = handle.Id;
        handle.Dispose();
        lock (_ownerLock) { _freeSpaceMap.Free(id); }
    }

    private unsafe bool RegisterTouch(StorageTransaction transaction, StoragePageHandle handle, long? freeGeneration = null, ulong? allocationOwnerId = null, bool skipLocked = false)
    {
        long pageId = (long)handle.Id;
        bool locked = false;

        // First-touch order: any structure latch -> page pin (pool monitor released) ->
        // _transactionLock -> free-map lock (generation recheck). Never hold the map
        // lock across a pin or a wait for _transactionLock. Neither first touch nor
        // bracket completion takes a structure latch under _transactionLock.
        // Completion takes _ownerLock -> free-map lock inside it;
        // page lookup/allocation releases those locks before it comes here. Checkpoint's
        // separate, idle-only transaction -> header -> pool -> journal order is documented
        // at Checkpoint. Lock owners are bracket identities, including their Storage,
        // never per-storage sequence numbers (#1286).
        lock (_transactionLock)
        {
            bool hasOwner = _pageWriteLocks.TryGetValue(pageId, out var owner);
            bool alreadyLocked = hasOwner && ReferenceEquals(owner, transaction);

            // A held write lock prevents any committed free. Otherwise check before
            // granting (or reporting a rival's lock): reuse must invalidate the learned
            // allocation even when its replacement transaction is still active.
            if (!alreadyLocked && freeGeneration is long generation && !_freeSpaceMap.IsAllocationCurrent(handle.Id, generation))
            {
                return false;
            }

            if (hasOwner)
            {
                if (!alreadyLocked)
                {
                    if (skipLocked) { return false; }
                    throw new StorageTransactionException(
                        string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.StorageRegisterTouchFailure, pageId, owner!.Sequence));
                }
            }
            else
            {
                _pageWriteLocks[pageId] = transaction;
                locked = true;
            }
        }

        if (transaction.HasTouched(pageId))
        {
            return true;
        }

        var page = handle.Page;
        var current = new ReadOnlySpan<byte>(page.Pointer, Page.Size);
        long previousBytes = transaction.PreImageBytes;
        byte[]? scratch = null;
        try
        {
            bool imageNeeded = page.Lsn <= Volatile.Read(ref _redoLsn);
            long budget = transaction.ReserveBudget(PreImageBudget);
            // Leave a full half-pool (at least 16 MiB) for compact images. Even a
            // bracket touching thousands of sparse warm pages can still fit its runs.
            long copyBudget = Volatile.Read(ref _preImageBudget) == 0 ? budget * 3 / 5 : budget;
            bool canCopy = !transaction.ShouldSpill(Page.Size, copyBudget);
            if (!imageNeeded)
            {
                // Even a spill must compare against the existing shadow before an
                // image makes these bytes committed.
                _consistency?.CheckUnimagedTouch(pageId, current);
                if (canCopy)
                {
                    CopyPreImage(transaction, pageId, current, page.Lsn, allocationOwnerId);
                    return true;
                }
            }

            scratch = ArrayPool<byte>.Shared.Rent(PageImageCodec.MaximumRunsLength);
            int length = PageImageCodec.EncodeImage(current, scratch);
            var runs = scratch.AsSpan(0, length);

            // Rule F: a page at or below the redo point has no record in the journal, so its first
            // change journals its full image, the base every later record of the page chains onto
            // (invariant P). Past the transaction's pre-image budget the image is journaled anyway,
            // so the transaction keeps only where it lies (the spill).
            bool spill = !canCopy && transaction.ShouldSpill(length, budget);
            if (imageNeeded || spill)
            {
                if (imageNeeded && _consistency is { } check)
                {
                    check.CheckImagingTouch(pageId, current, ReadStoredPage);
                }

                long lsn = _journal!.AppendPageRecord(transaction.Sequence, handle.Id, JournalRecordType.FullPageImage, runs, out var location);
                _consistency?.ImageJournaled(pageId, location, runs);

                // Stamp the page so the write-ahead gate makes the image durable before any stolen
                // write of the page reaches the data file, and keep the stamp: a page evicted clean
                // would reload with its older LSN, and the next delta would name the wrong base.
                handle.BeginWrite(transaction);
                page.Lsn = lsn;
                handle.MarkDirty();

                if (spill)
                {
                    transaction.RecordSpilledPreImage(pageId, location, allocationOwnerId);
                    Interlocked.Increment(ref _spilledPreImages);
                    StorageEventSource.Log.CountPreImageSpilled();
                    return true;
                }

                if (canCopy && length > compactImageLimit)
                {
                    // Take the copy after stamping the base LSN and before any caller
                    // changes the page. Rollback can copy it back in one pass.
                    CopyPreImage(transaction, pageId, current, lsn, allocationOwnerId);
                    return true;
                }
            }

            transaction.RecordPreImage(pageId, runs.ToArray(), page.Lsn, allocationOwnerId,
                isCopy: false);
            return true;
        }
        catch
        {
            // The page has no pre-image in this transaction, so neither its commit nor its rollback
            // (both release by pre-image) would release the lock taken above, and every later
            // transaction touching the page would be refused. Its image may be in the journal
            // already (a failure after the append); that only repeats the page's committed content.
            if (locked && !transaction.HasTouched(pageId))
            {
                lock (_transactionLock)
                {
                    _pageWriteLocks.Remove(pageId);
                    if (allocationOwnerId.HasValue)
                    {
                        ReleaseFailedAllocation(handle);
                    }
                }
            }

            throw;
        }
        finally
        {
            // ShouldSpill can grow the table before the image is recorded. Even
            // if the append fails, the bracket retains that capacity until it ends.
            long added = transaction.PreImageBytes - previousBytes;
            if (added != 0) { AccountPreImage(added); }

            if (scratch is not null)
            {
                ArrayPool<byte>.Shared.Return(scratch);
            }
        }
    }

    private void CopyPreImage(
        StorageTransaction transaction, long pageId, ReadOnlySpan<byte> page,
        long baseLsn, ulong? allocationOwnerId)
    {
        byte[] copy;
        lock (_transactionLock)
        {
            if (!_preImageBuffers.TryPop(out copy!))
            {
                _preImageBuffers.EnsureCapacity(PreImageBufferLimit);
                copy = GC.AllocateUninitializedArray<byte>(Page.Size);
            }
        }
        // ShouldSpill already reserved the table slot. Overwrite every byte,
        // including the page LSN, before publishing the copy.
        page.CopyTo(copy);
        transaction.RecordPreImage(pageId, copy, baseLsn, allocationOwnerId, isCopy: true);
    }

    /// <summary>
    /// Adds a pre-image's cost to the storage's total of pre-image bytes and its peak.
    /// </summary>
    private void AccountPreImage(long cost)
    {
        long total = Interlocked.Add(ref _preImageBytes, cost);
        long peak = Interlocked.Read(ref _peakPreImageBytes);
        while (total > peak)
        {
            long seen = Interlocked.CompareExchange(ref _peakPreImageBytes, total, peak);
            if (seen == peak)
            {
                break;
            }

            peak = seen;
        }
    }

    /// <summary>
    /// Zeroes a pooled page's body. The length is the pool buffer's fixed size, never the
    /// overflow size recorded in the page's own header: a header is page content, and a
    /// corrupt one must not decide how far past the buffer a clear runs.
    /// </summary>
    private static unsafe void ClearBody(Page page)
        => new Span<byte>(page.Pointer + Page.HeaderSize, Page.Size - Page.HeaderSize).Clear();

    // Caller holds _transactionLock through the subsequent frees. Marking
    // the writer inactive retires even a mutable handle that outlives its bracket.
    private void ReleasePageWriteLocks(StorageTransaction transaction)
    {
        foreach (long pageId in transaction.PreImages.Keys)
        {
            if (_pageWriteLocks.TryGetValue(pageId, out var owner) && ReferenceEquals(owner, transaction))
            {
                _pageWriteLocks.Remove(pageId);
            }
        }
        transaction.MarkCompleted();
    }

    // Paired with BeginTransaction under _transactionLock, after the last journal operation.
    private void EndBracket(StorageTransaction transaction)
    {
        if (!_activeBrackets.Remove(transaction)) { return; }
        // No commit, restore retry or allocation release can still need a pre-image.
        // A failed pre-commit append leaves the bracket active and never comes here.
        Interlocked.Add(ref _preImageBytes, -transaction.PreImageBytes);
        transaction.ReleasePreImages(_preImageBuffers);
        _activeTransactionCount--;
        if (_activeTransactionCount == 0)
        {
            // No bracket can retain a learned generation. Begin takes this same
            // lock, so resetting cannot race the next bracket's first lookup.
            _freeSpaceMap.ResetFreeGenerations();
        }
    }

    /// <summary>
    /// Writes a new header generation into the slot of page 0 that does not hold the newest
    /// one: the anchor's overflow pages of that slot first, the journal through its last
    /// record, every dirty page and a durable data flush, then the slot itself and another
    /// durable data flush. Only once the slot is durable does it become the newest; a failure
    /// or a crash before that leaves the other slot as the header open reads, and a torn slot
    /// write fails its checksum.
    /// </summary>
    /// <param name="anchor">The checkpoint anchor the generation records.</param>
    /// <remarks>
    /// <para>
    /// <b>The write-ahead rule for unjournaled pages.</b> The anchor's overflow pages are
    /// written outside the journal, and allocation can hand them a page whose free is still
    /// in a journal tail that is not durable: a bracket committed with
    /// <c>awaitDurability: false</c> returns its pages to the allocator as soon as its commit
    /// record is appended. Overwriting such a page durably before that commit record is
    /// durable would lose its content with nothing left to restore it. So the journal is made
    /// durable through its last record once the chain's pages are allocated, and each chain
    /// page carries that LSN, so the buffer pool's write-ahead gate enforces the same order on
    /// any write-back of it (an eviction or the page writer) that comes first. PostgreSQL
    /// flushes WAL up to a buffer's LSN before every data write (<c>FlushBuffer</c>,
    /// <c>src/backend/storage/buffer/bufmgr.c:4567-4585</c>), and flushes the checkpoint
    /// record before it updates the control file (<c>CreateCheckPoint</c>,
    /// <c>src/backend/access/transam/xlog.c:8055</c> and <c>8140</c>).
    /// </para>
    /// <para>
    /// <b>A failed slot write takes the storage offline (#1268).</b> Once the slot write is
    /// issued, a failure (a failed write or fsync) leaves the slot either the previous generation
    /// or, on the media already, the newest one pointing at this chain. A retry would rewrite that
    /// chain in place at the same generation, and a crash during it would leave the newest slot
    /// pointing at pages that do not verify, so no header write may run again in this process,
    /// as PostgreSQL stops on a failed control-file write or fsync
    /// (<c>src/common/controldata_utils.c:245-265</c>). Without header writes no checkpoint can
    /// truncate the journal, so the storage goes offline exactly as a failed durable flush takes it
    /// (<see cref="StorageOfflineException"/>): every later write is refused, its close writes
    /// nothing, and the engines refuse every operation of its database until it is reopened.
    /// Before #1268 the storage only refused later header writes, and its database kept accepting
    /// commits while its journal grew without bound.
    /// </para>
    /// <para>
    /// The LSN floor is the journal's last LSN: every LSN a data page carries came from a
    /// journal record, so the floor bounds them all even after the journal is truncated. The
    /// sequence floor bounds stamps whose journal witnesses a checkpoint may discard.
    /// Readers may reserve higher sequences concurrently without stamping pages; a later
    /// promotion appends fresh begin and page records to the retained journal. Reopen resumes
    /// above the maximum of the persisted floor and the surviving journal's sequences.
    /// </para>
    /// </remarks>
    /// <exception cref="StorageOfflineException">
    /// The storage is offline, a durable flush this write made failed, or the slot write or the
    /// flush after it failed; the last two take the storage offline.
    /// </exception>
    private void WriteHeader(ReadOnlySpan<long> anchor)
    {
        if (_pageManager is null || _journal is null || _disposed)
        {
            return;
        }

        lock (_headerLock)
        {
            // A failed slot write took the storage offline (the catch below), so this refuses
            // every header write after one too.
            ThrowIfOffline();

            int target = 1 - _headerSlot;
            long generation = _headerGeneration + 1;
            long sequenceFloor = Math.Max(_sequenceFloor, Interlocked.Read(ref _nextTransactionSequence));

            // Checkpoint excludes physical brackets and the coordinator excludes writer
            // enrollment through truncation. Thus this floor bounds every stamp whose WAL
            // the checkpoint can discard. A concurrent reservation above it stamps nothing;
            // promotion after checkpoint appends BEGIN and page records to the retained WAL.
            // A non-checkpoint header write truncates nothing, so its later stamps likewise
            // retain their journal witness. Reopen resumes above max(header floor, WAL max).

            int inline = Math.Min(anchor.Length, StorageHeaderPage.InlineAnchorCapacity);
            var overflow = anchor[inline..];
            var retired = ResizeAnchorChain(target, (overflow.Length + StorageHeaderPage.AnchorPageCapacity - 1) / StorageHeaderPage.AnchorPageCapacity);

            // Read after allocation to cover the prior free's commit or the
            // reclaimed image of a rolled-back allocation that supplied the id.
            long writeAheadLsn = _journal.LastLsn;
            long chainHead = WriteAnchorChain(target, generation, overflow, writeAheadLsn);
            long lsnFloor = Math.Max(_lsnFloor, writeAheadLsn);

            // The journal first, then everything the new generation points at, durable before
            // the generation is. A durable flush that fails here takes the storage offline: the
            // pages just written back are recorded clean, so a retry's flush could succeed over
            // write-backs the operating system dropped and truncate the journal that holds them.
            FlushWriteAhead(writeAheadLsn);
            _pageManager.FlushAll();
            // A refused allocation can leave a free id beyond EOF. Count only whole
            // physical pages covered by the flush that precedes this slot.
            long totalPageCount = Data.Length / Page.Size;
            FlushData();

            var state = new StorageHeaderSlot(
                Generation: generation,
                LsnFloor: lsnFloor,
                SequenceFloor: sequenceFloor,
                TotalPageCount: totalPageCount,
                FreePageCount: _pageManager.FreePageCount,
                ModifiedAtUtcTicks: DateTime.UtcNow.Ticks,
                AnchorCount: anchor.Length,
                AnchorInlineCount: inline,
                AnchorChainHead: chainHead,
                AnchorChainPageCount: _anchorChains[target].Count);

            // A write to slot 0 restores page 0's identity block when open had to take the
            // identity from a slot: the block shares slot 0's 4 KiB block, so the whole block
            // is written at once, and slot 1 keeps a full copy until this write is durable.
            // Writing the identity block beside slot 1 would put the newest slot (0) at risk.
            bool repair = _identityNeedsRepair && target == 0;
            byte[] bytes;
            long offset;
            if (repair)
            {
                bytes = new byte[StorageHeaderPage.LeadingBlockSize];
                StorageHeaderPage.ComposePageStart(bytes, _identity);
                StorageHeaderPage.WriteSlot(bytes.AsSpan(StorageHeaderPage.Slot0Offset), state, _identity, anchor[..inline]);
                offset = 0;
            }
            else
            {
                bytes = new byte[StorageHeaderPage.SlotSize];
                StorageHeaderPage.WriteSlot(bytes, state, _identity, anchor[..inline]);
                offset = StorageHeaderPage.SlotOffset(target);
            }

            try
            {
                Data.Write(bytes, offset);
                FlushData();
            }
            catch (Exception exception)
            {
                // Whatever failed, the slot may already be on the media (see the remarks), so the
                // storage goes offline. A failed durable flush already took it offline (FlushData);
                // any other failure takes it offline here, unless something else (a drain of the
                // journal on another thread) already had, which this write then reports instead of
                // its own failure. An OutOfMemoryException propagates as itself once the storage is
                // offline.
                _headerFaulted = true;
                if (exception is StorageOfflineException)
                {
                    throw;
                }

                var offline = GoOffline(StorageOfflineException.HeaderWriteFailed(exception));
                if (exception is OutOfMemoryException)
                {
                    throw;
                }

                throw offline;
            }

            _headerSlot = target;
            _headerGeneration = generation;
            _lsnFloor = lsnFloor;
            _sequenceFloor = sequenceFloor;
            _identityNeedsRepair &= !repair;
            Volatile.Write(ref _checkpointActives, anchor.ToArray());

            // Until the target slot is durable its old chain still belongs to a valid header.
            // Flush and non-idle shutdown do not hold the transaction lock: an early free could
            // be allocated and committed while recovery would still exclude that page as an anchor.
            // A failed header write deliberately leaves these pages allocated until reopen.
            if (retired is not null)
            {
                foreach (long pageId in retired)
                {
                    FreeAnchorPage(pageId);
                }
            }
        }
    }

    /// <summary>
    /// Sizes a slot's chain of anchor pages, collecting retired pages for release only after
    /// the replacement header slot is durable, and growing it from the free-space map.
    /// </summary>
    private unsafe List<long>? ResizeAnchorChain(int slot, int pagesNeeded)
    {
        var chain = _anchorChains[slot];
        List<long>? retired = null;

        while (chain.Count > pagesNeeded)
        {
            (retired ??= []).Add(chain[^1]);
            chain.RemoveAt(chain.Count - 1);
        }

        while (chain.Count < pagesNeeded)
        {
            // Keep the page pinned until its repair image is recorded. Only then add it to the
            // chain: a failed initialization must not leave a retry using an unimaged page.
            using var allocated = _pageManager!.AllocatePage(PageType.CheckpointAnchor);

            // Publish a recovery image while the initialized page is still pinned, before any
            // write-back can tear its conversion from Free/Reclaimed. In particular, a write
            // whose second half lands first still has its old non-anchor header. Recovery must
            // repair it rather than exempt an arbitrary damaged free page from verification.
            byte[]? scratch = null;
            try
            {
                scratch = ArrayPool<byte>.Shared.Rent(PageImageCodec.MaximumRunsLength);
                var page = allocated.Page;
                int length = PageImageCodec.EncodeImage(new ReadOnlySpan<byte>(page.Pointer, Page.Size), scratch);
                page.Lsn = _journal!.AppendPageRecord(0, allocated.Id, JournalRecordType.FullPageImage,
                    scratch.AsSpan(0, length), out _);
                allocated.MarkDirty();
                chain.Add((long)allocated.Id);
            }
            catch
            {
                // The initialized page never joined the chain when its repair image failed.
                // Leave its anchor bytes intact, as for ordinary retirement, but return the id.
                FreeAnchorPage((long)allocated.Id);
                throw;
            }
            finally
            {
                if (scratch is not null)
                {
                    ArrayPool<byte>.Shared.Return(scratch);
                }
            }
        }

        return retired;
    }

    /// <summary>
    /// Writes the anchor sequences a slot cannot hold onto that slot's chain of anchor pages,
    /// which <see cref="ResizeAnchorChain"/> sized. The pages are written through the buffer
    /// pool, where the caller's flush makes them durable.
    /// </summary>
    /// <param name="slot">The header slot that owns the chain.</param>
    /// <param name="generation">The generation being written.</param>
    /// <param name="overflow">The anchor sequences the slot does not hold.</param>
    /// <param name="lsn">The page LSN each chain page carries (see <see cref="WriteHeader"/>).</param>
    /// <returns>The first page of the chain, or zero when the slot holds the whole anchor.</returns>
    private long WriteAnchorChain(int slot, long generation, ReadOnlySpan<long> overflow, long lsn)
    {
        var chain = _anchorChains[slot];
        int pagesNeeded = chain.Count;

        for (int index = 0; index < pagesNeeded; index++)
        {
            int start = index * StorageHeaderPage.AnchorPageCapacity;
            int count = Math.Min(StorageHeaderPage.AnchorPageCapacity, overflow.Length - start);
            long next = index + 1 < pagesNeeded ? chain[index + 1] : 0L;

            // Written outside the journal, on purpose: recovery never replays onto the live chain.
            _consistency?.Forget(chain[index]);
            using var handle = _pageManager!.PinForOverwrite((PageId)chain[index]);
            unsafe
            {
                StorageHeaderPage.WriteAnchorPage(
                    new Span<byte>(handle.Page.Pointer, Page.Size),
                    chain[index],
                    lsn,
                    generation,
                    slot,
                    index,
                    overflow.Slice(start, count),
                    next);
            }

            handle.MarkDirty();
        }

        return pagesNeeded > 0 ? chain[0] : 0L;
    }

    /// <summary>
    /// Returns a retired anchor to the in-memory allocator without changing its on-disk type.
    /// Open reclaims anchors outside both slots' valid chains, including torn leftovers (#1251).
    /// Retyping here without a journal image could turn a harmless torn write into an ordinary
    /// damaged Reclaimed page, which open must refuse (#1160).
    /// </summary>
    private void FreeAnchorPage(long pageId)
    {
        _consistency?.Forget(pageId);
        _freeSpaceMap.Free((PageId)pageId);
    }

    /// <summary>
    /// Reads page 0 of an existing file: the format fence first, from the raw bytes and
    /// before any checksum, then the newest header slot that verifies, the identity block
    /// (or, when it does not verify, the newest slot's copy of it), and the slot's checkpoint
    /// anchor chain. Sets the identity and the header state.
    /// </summary>
    /// <param name="anchor">The checkpoint anchor the newest generation records.</param>
    /// <param name="anchorChain">The anchor pages of that generation, in chain order.</param>
    /// <param name="readFailure">A half-page read failure whose fallback requires journal coverage before replay.</param>
    /// <returns>The newest valid header slot.</returns>
    /// <remarks>
    /// The identity block shares slot 0's 4 KiB block. On a drive with 4 KiB physical sectors
    /// that emulates 512-byte ones, power lost during a slot-0 write can leave that whole
    /// physical sector unreadable or garbage — magic and format version included — while slot
    /// 1 is intact. A page 0 whose magic or identity checksum fails is therefore opened from
    /// the newest valid slot's copy of the identity block. If no slot verifies after a read
    /// error, the unreadable half may contain the only valid slot, so open rethrows the
    /// read failure. A valid fallback still requires journal coverage before replay.
    /// </remarks>
    private StorageHeaderSlot ReadHeader(out long[] anchor, out List<long> anchorChain, out Exception? readFailure)
    {
        if (Data.Length < Page.Size)
        {
            throw new StorageIOException(
                string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.StorageReadHeaderStorageIO, Data.Length, Page.Size));
        }

        var page0 = new byte[Page.Size];
        readFailure = null;
        for (int offset = 0; offset < Page.Size; offset += StorageHeaderPage.LeadingBlockSize)
        {
            var block = page0.AsSpan(offset, StorageHeaderPage.LeadingBlockSize);
            try
            {
                int total = 0;
                while (total < block.Length)
                {
                    int read = Data.Read(block[total..], (long)offset + total);
                    if (read == 0)
                    {
                        throw new StorageIOException(string.Format(System.Globalization.CultureInfo.CurrentCulture,
                            ErrorMessages.HeaderBlockIncomplete, offset));
                    }
                    total += read;
                }
            }
            catch (Exception exception) when (exception is IOException or StorageIOException)
            {
                // A failed read may have copied a prefix: invalidate the entire physical block.
                // The other 4 KiB block has an independent slot and identity copy (#1270).
                block.Clear();
                readFailure ??= exception;
            }
        }

        // The format fence reads the two fields every storage format keeps at the same
        // offsets, before any checksum: the checksum algorithm is itself part of the format,
        // so a file of another format would otherwise be reported as corrupt (PostgreSQL's
        // ReadControlFile checks pg_control_version before its CRC for the same reason).
        var (magic, formatVersion) = StorageHeaderPage.ReadFormat(page0);
        if (magic == StorageFileHeader.ExpectedMagic && formatVersion != StorageFileHeader.CurrentFormatVersion)
        {
            throw StorageFormatException.ForDataFile(formatVersion);
        }

        StorageHeaderSlot? newest = null;
        int newestSlot = -1;
        for (int slot = 0; slot < 2; slot++)
        {
            if (StorageHeaderPage.TryReadSlot(page0, slot, out var candidate) && (newest is null || candidate!.Generation > newest.Generation))
            {
                newest = candidate;
                newestSlot = slot;
            }
        }

        var identity = StorageHeaderPage.IdentityBlock(page0);
        if (newest is null && readFailure is not null)
        {
            ExceptionDispatchInfo.Throw(readFailure);
        }
        if (magic != StorageFileHeader.ExpectedMagic || !StorageHeaderPage.VerifyIdentity(identity))
        {
            if (newest is null)
            {
                throw magic != StorageFileHeader.ExpectedMagic
                    ? new StorageIOException(ErrorMessages.StorageReadHeaderStorageIO2)
                    : new StorageCorruptionException(
                        (PageId)0L,
                        ErrorMessages.StorageReadHeaderFailure);
            }

            identity = StorageHeaderPage.SlotIdentity(page0.AsSpan(StorageHeaderPage.SlotOffset(newestSlot), StorageHeaderPage.SlotSize));
            var (copyMagic, copyVersion) = StorageHeaderPage.ReadIdentityFormat(identity);
            if (copyMagic != StorageFileHeader.ExpectedMagic || !StorageHeaderPage.VerifyIdentity(identity))
            {
                throw new StorageCorruptionException(
                    (PageId)0L,
                    string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.StorageReadHeaderFailure2, newestSlot, newest.Generation));
            }

            if (copyVersion != StorageFileHeader.CurrentFormatVersion)
            {
                throw StorageFormatException.ForDataFile(copyVersion);
            }

            _identityNeedsRepair = true;
        }
        else if (newest is null)
        {
            throw new StorageCorruptionException(
                (PageId)0L,
                ErrorMessages.StorageReadHeaderFailure3);
        }

        _identity = identity.ToArray();
        (_id, _name) = StorageHeaderPage.ReadIdentity(_identity);

        anchor = new long[newest.AnchorCount];
        StorageHeaderPage.ReadInlineAnchor(
            page0.AsSpan(StorageHeaderPage.SlotOffset(newestSlot), StorageHeaderPage.SlotSize),
            anchor.AsSpan(0, newest.AnchorInlineCount));
        anchorChain = ReadAnchorChain(newest, newestSlot, anchor.AsSpan(newest.AnchorInlineCount));
        _anchorChains[newestSlot].AddRange(anchorChain);

        // The older slot can still have a complete chain. Keep it allocated and exclude it
        // from replay too. A chain rewritten before a crashed slot update is no longer live;
        // only the newest slot's chain is required to verify for open to succeed.
        int olderSlot = 1 - newestSlot;
        if (StorageHeaderPage.TryReadSlot(page0, olderSlot, out var older))
        {
            try
            {
                var entries = new long[older!.AnchorCount - older.AnchorInlineCount];
                _anchorChains[olderSlot].AddRange(ReadAnchorChain(older, olderSlot, entries));
            }
            catch (StorageCorruptionException)
            {
                // The newest generation remains authoritative; a retired chain may be torn.
            }
        }

        _headerSlot = newestSlot;
        _headerGeneration = newest.Generation;
        _lsnFloor = newest.LsnFloor;
        _sequenceFloor = newest.SequenceFloor;
        return newest;
    }

    /// <summary>
    /// Proves that the retained journal covers a header selected after a page-0 read failure.
    /// A checkpoint's record immediately follows the LSN floor its header persisted; its anchor
    /// must match too. An empty or torn prefix proves nothing. Called before replay or appends.
    /// </summary>
    private static bool JournalCoversHeader(JournalRecord first, StorageHeaderSlot header, ReadOnlySpan<long> anchor)
    {
        // Checkpoints discard their entire prefix, so the first verified record is either
        // at/below the floor, or must be this generation's checkpoint at floor + 1.
        if (first.Lsn > 0 && first.Lsn <= header.LsnFloor)
        {
            return true;
        }

        if (first.Type != JournalRecordType.Checkpoint || first.Lsn <= 0 || first.Lsn - 1 != header.LsnFloor
            || first.Payload.Length % sizeof(long) != 0 || first.Payload.Length / sizeof(long) != anchor.Length)
        {
            return false;
        }

        var payload = first.Payload.Span;
        for (int index = 0; index < anchor.Length; index++)
        {
            if (BinaryPrimitives.ReadInt64LittleEndian(payload[(index * sizeof(long))..]) != anchor[index])
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Reads a header generation's anchor chain straight from the data stream. Every page was
    /// durable before the slot that points at it was written, so a page that does not verify
    /// is damage, not a torn write, and the open fails rather than classify the transactions
    /// the anchor names from a partial list.
    /// </summary>
    private List<long> ReadAnchorChain(StorageHeaderSlot header, int slot, Span<long> destination)
    {
        var chain = new List<long>(header.AnchorChainPageCount);
        long pageCount = Data.Length / Page.Size;
        long pageId = header.AnchorChainHead;
        int read = 0;
        var buffer = new byte[Page.Size];

        for (int index = 0; index < header.AnchorChainPageCount; index++)
        {
            if (pageId <= 0 || pageId >= pageCount || chain.Contains(pageId))
            {
                throw new StorageCorruptionException(
                    (PageId)pageId,
                    string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.StorageReadAnchorChainFailure, slot, header.Generation, pageId, index));
            }

            Data.ReadPage((PageId)pageId, buffer);
            string? problem = StorageHeaderPage.TryReadAnchorPage(buffer, pageId, header.Generation, slot, index, out int count, out long next);
            if (problem is null && count > destination.Length - read)
            {
                problem = $"it holds {count} entries, more than the {destination.Length - read} the header slot has left";
            }

            if (problem is not null)
            {
                throw new StorageCorruptionException(
                    (PageId)pageId,
                    string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.StorageReadAnchorChainFailure2, pageId, slot, header.Generation, problem));
            }

            StorageHeaderPage.ReadAnchorEntries(buffer, destination.Slice(read, count));
            read += count;
            chain.Add(pageId);
            pageId = next;
        }

        if (read != destination.Length || pageId != 0)
        {
            throw new StorageCorruptionException(
                (PageId)0L,
                string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.StorageReadAnchorChainFailure3, slot, header.Generation, destination.Length, read));
        }

        return chain;
    }
}
