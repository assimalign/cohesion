using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using System.Threading.Tasks.Sources;

namespace Assimalign.Cohesion.Database.Storage;

using Assimalign.Cohesion.Database.Storage.Internal;
using Assimalign.Cohesion.FileSystem;

using static Assimalign.Cohesion.Database.Storage.Internal.StorageRecoveryJournal;

/// <summary>
/// The write-ahead log: LSN assignment, append serialization, the CRC-protected frame codec,
/// the user-space append buffer, and torn-tail-tolerant reading, over a stream-backed medium.
/// Frames append sequentially at increasing logical offsets; durable flushes are carried by an
/// explicit <see cref="IFileSystemFileHandle"/> contract.
/// </summary>
/// <remarks>
/// <para>
/// <b>One sealed type (#1258).</b> The journal used to be an abstract base with one leaf,
/// <c>StreamJournal</c>, in this assembly. A base with a single implementation meets none of
/// <c>database-area.md</c>'s cases for an abstract type, so phase 2 of the concrete-first
/// program folded the leaf into it: the medium operations below are private members. The
/// former leaf's public constructors became the <see cref="Create(Stream, bool)"/> overloads
/// beside its <see cref="FromFile(string)"/> factories, and the journal has no public
/// constructor (owner decision 27 of 2026-10-06).
/// </para>
/// <para>
/// <b>Write ordering rules.</b> Appends are serialized: log sequence numbers (LSNs)
/// are strictly monotonic and match the logical order of records in the journal
/// stream. A transaction's first modification of a page since the last checkpoint
/// appends the page's full image; commit appends the changed bytes of every modified
/// page (a page delta, or a committed full image when most of the page changed) followed
/// by the commit record (storage format 7). In durable storage modes this record must
/// be durable (<see cref="EnsureDurable"/>) before the commit is acknowledged — the write-ahead
/// rule. In those modes a page may be written to the data file only after the journal is
/// durable up to that page's LSN, which the buffer pool enforces through the same
/// <see cref="EnsureDurable"/> gate. Non-durable storage appends the same records and uses
/// ordinary flushes without a persistence guarantee.
/// </para>
/// <para>
/// <b>Recovery.</b> On open, recovery replays the journal in order: every full page
/// image is restored, whatever became of its transaction, and the deltas and committed
/// images of transactions whose commit record is durable are applied on top, each on the
/// LSN it names. That also overwrites the stolen writes of transactions that never
/// committed. Corrupted or torn records at the tail of the journal terminate the scan
/// and are ignored — they belong to work that was never acknowledged.
/// </para>
/// <para>
/// Frame layout: <c>[int bodyLength][uint number][body][uint crc32c(length, number, body)]</c> where the
/// body is <c>[byte version][long lsn][long transactionSequence][byte type][long pageId]
/// [payload]</c>. A record whose length, piece number, LSN order or checksum does not verify
/// terminates the read scan — a torn tail belongs to work that was never acknowledged.
/// </para>
/// <para>
/// <b>The append buffer (#1252).</b> An append encodes its frame in place in a user-space
/// buffer and assigns its LSN. A <em>drain</em> writes each part of the buffer to its
/// piece when the buffer is full and at every point that needs the records
/// on the medium: before a commit is acknowledged in every durability mode
/// (<see cref="EnsureDurable"/>, and the storage's <see cref="EnsureWritten"/> for
/// <see cref="StorageCommitDurability.None"/>), before every reader (<see cref="ReadAll"/>,
/// <see cref="ReadSequential"/>), before the write-ahead gate lets a page reach the data file,
/// before a header names a new redo point, by <see cref="Flush"/>, and when the journal is disposed.
/// So <see cref="LastLsn"/> is the last LSN assigned, <see cref="WrittenLsn"/> the last one the
/// medium holds, and <see cref="DurableLsn"/> the last one a durable flush confirmed. This is
/// PostgreSQL's WAL buffer: <c>XLogInsertRecord</c> copies a record into the WAL buffers
/// (<c>CopyXLogRecordToWAL</c>, <c>src/backend/access/transam/xlog.c:1323</c>),
/// <c>AdvanceXLInsertBuffer</c> writes the oldest buffer out when an insert needs its space
/// (<c>xlog.c:2083-2157</c>), and <c>XLogWrite</c>/<c>XLogFlush</c> write the buffers out in as
/// few <c>pg_pwrite</c> calls as their layout allows, then fsync (<c>xlog.c:2382</c>,
/// <c>2480-2532</c>, <c>2861</c>), tracking the written and flushed positions apart
/// (<c>XLogwrtResult</c>, <c>xlog.c:332-336</c>). Unlike PostgreSQL's
/// <c>synchronous_commit = off</c>, which acknowledges a commit while its record is still in
/// the WAL buffers (<c>RecordTransactionCommit</c>, <c>src/backend/access/transam/xact.c:1553-1565</c>),
/// a commit here is never acknowledged before its record left the process, so a process crash
/// loses no acknowledged commit in any durability mode.
/// </para>
/// <para>
/// <b>A failed drain takes the journal offline (#1252), like a failed durable flush.</b> The
/// buffered records belong to work no caller was told is durable, but pages in the buffer pool
/// already carry their LSNs, and a full page image that never reaches the medium could not be
/// the redo base of a stolen page. The failing call throws <see cref="StorageOfflineException"/> and nothing more
/// is written; the reopen's recovery reads what the medium holds. PostgreSQL raises
/// <c>PANIC</c> on any failed WAL write ("could not write to log file",
/// <c>src/backend/access/transam/xlog.c:2514-2532</c>).
/// </para>
/// <para>
/// A frame whose checksum verifies but whose version byte is not <see cref="currentVersion"/>
/// is not a torn tail: it was written whole, in a format this engine does not read, and
/// stopping the scan there would silently drop it and every record after it. The read
/// refuses it with <see cref="StorageFormatException"/>. Frame version 7 covers the piece and record
/// numbers used in recovery. The data file header gates the whole file set before replay.
/// </para>
/// <para>
/// <b>Page records (storage format 7).</b> A storage journals the full image of a page
/// once per checkpoint interval, on the page's first change since the last checkpoint, and at
/// commit only the byte runs that changed (<see cref="JournalRecordType.PageDelta"/>), or a
/// committed full image when the delta passes half a page. Payloads are byte runs
/// (<c>PageImageCodec</c>), so the free gap of a slotted or B-tree page is never journaled.
/// </para>
/// <para>
/// LSNs never restart: a reopened journal resumes after its last record, and the storage
/// raises it further to the LSN floor its file header persisted at the last checkpoint
/// (<see cref="RaiseLsnFloor"/>), because a checkpoint retires the records that would
/// otherwise witness the LSNs already stamped on data pages.
/// </para>
/// <para>
/// <b>A failed durable flush takes the journal offline (#1243).</b> When a durable flush
/// fails, the records appended since the last successful one may or may not be on stable
/// storage, and a retry may report success for bytes the operating system already dropped
/// (PostgreSQL's "fsyncgate"). The failing call throws <see cref="StorageOfflineException"/>,
/// and every later append, flush and checkpoint of this instance throws it too, so nothing is
/// written after the failure; only reads (of what the medium holds) and the confirmation of an
/// LSN that was already durable, or already written and flushed to the operating system, still
/// succeed. Records still in the append buffer are never written. Reopening the storage runs
/// recovery, which decides what the journal holds. PostgreSQL raises <c>PANIC</c> on a failed WAL
/// fsync for the same reason
/// (<c>issue_xlog_fsync</c>, <c>src/backend/access/transam/xlog.c:9877-9937</c>).
/// </para>
/// </remarks>
[global::System.Diagnostics.DebuggerDisplay("StorageJournal")]
[global::System.Diagnostics.DebuggerTypeProxy(typeof(global::Assimalign.Cohesion.Database.Storage.StorageJournal.DebugView))]
public sealed class StorageJournal : IAsyncDisposable, IDisposable
{
    /// <summary>
    /// The size the append buffer starts at, allocated by the first append: 64 KiB, PostgreSQL's
    /// smallest <c>wal_buffers</c> (eight 8 KiB pages, <c>XLOGChooseNumBuffers</c>,
    /// <c>src/backend/access/transam/xlog.c:5244-5255</c>), which holds a statement's page images.
    /// </summary>
    internal const int InitialBufferSize = 64 * 1024;

    /// <summary>
    /// The size the append buffer may grow to when the records appended between two drains do
    /// not fit it: 1 MiB, the 1/32 of the default 32 MiB buffer pool that PostgreSQL gives its WAL
    /// buffers by default (<c>NBuffers / 32</c>, <c>xlog.c:5248</c>). A frame larger than this is
    /// written directly, after the buffer, from a pooled array.
    /// </summary>
    internal const int MaximumBufferSize = 1024 * 1024;

    /// <summary>
    /// The largest payload a frame can carry: what keeps the frame length an <see cref="int"/>.
    /// </summary>
    internal const int MaximumPayloadLength = int.MaxValue - framePrefixSize - bodyHeaderSize - sizeof(uint);

    // Lock order: transaction -> header -> pool -> medium -> append (_syncRoot).
    // Never acquire _mediumLock while holding _syncRoot. The medium owner may briefly take
    // _syncRoot to detach/publish a prefix, but releases it before every write and flush.
    // Failure latches under _syncRoot before releasing the medium to any later force.
    private readonly object _standaloneCheckpoint = new();
    private readonly object _mediumLock = new();
    private readonly object _syncRoot = new();
    // Buffer ownership and pause depth are guarded by _syncRoot. The medium owner alone
    // detaches a prefix; readers may copy it under _syncRoot until publication or disposal.
    private int _appendPauses;
    private byte[] _spareBuffer = [];
    private byte[] _inFlight = [];
    private int _inFlightLength;
    private long _inFlightOffset;
    private long _inFlightLsn;
    private bool _inFlightPooled;
    private long _lastLsn;
    private long _writtenLsn;
    private long _durableLsn;
    private long _durableLength;
    private volatile bool _initialized;
    private bool _disposed;

    // Under the append lock, count each synchronous force plus at most one
    // asynchronous leader (including the handoff). A synchronous force already
    // waiting for the medium may still be running when the first leader returns.
    private int _flushers;
    private DurableWaiter? _waiters;

    // The append buffer: whole frames after the detached prefix, through _lastLsn, that the
    // medium does not hold yet. Guarded by _syncRoot; allocated by the first append, grown by
    // doubling up to _maximumBufferSize, and never shrunk. A second buffer is reused across drains.
    private byte[] _buffer = [];
    private int _buffered;
    // If BEGIN does not fit, seal the existing buffer in constant time.
    // A cancelled BEGIN can leave more than one segment for the next force.
    private Queue<(byte[] Buffer, int Length, long Offset, long Lsn)>? _sealed;
    private int _sealedBytes;
    private int _maximumBufferSize = MaximumBufferSize;

    // Whether frames were written to the medium since its last flush: a full buffer, a reader
    // and a checkpoint write without flushing, and a medium that buffers in user space (a
    // FileStream) may still hold them. Guarded by _syncRoot.
    private bool _unflushed;

    // Set once by the first failed drain or durable flush, or by the owning storage.
    // The storage reads this latch through OfflineError, so both keep the first error.
    // Guarded by _syncRoot for writes.
    private StorageOfflineException? _offline;

    // 1 once Offline was raised for the latch above, so it is raised exactly once.
    private int _offlineRaised;

    // Absolute logical byte offsets. The append and force positions advance
    // across checkpoints. Only the base for reporting retained bytes changes.
    private long _length;
    private long _peakLength;

    internal long PeakLength => Volatile.Read(ref _peakLength);
    private long _redoOffset;
    private long _checkpointEnd;
    private bool _checkpointSelected;
    private long _beginEnd;
    private long _beginOffset;
    private uint _frameNumber;
    private bool _closing;
    private readonly StorageJournalPieces _pieces = new();
    internal uint RedoNumber { get; private set; }
    internal bool MissingPrefix => _pieces.MissingPrefix;
    internal bool NeedsPublication => _pieces.NeedsPublication(_redoOffset);
    private bool _publicationPending;
    internal long RedoOffset => _redoOffset;
    private long _scannedLength;
    private StorageRecoveryAnalysis? _recoveryAnalysis;
    private object? _recoveryReplayToken;
    private StorageJournalSummary? _recoverySummary;

    // The size trigger: when an append takes the journal to _checkpointThreshold bytes or
    // more, _checkpointNeeded is invoked once (outside the lock), and again only after the
    // next checkpoint. Guarded by _syncRoot.
    private long _checkpointThreshold;
    private Action? _checkpointNeeded;
    private bool _checkpointSignaled;

    // The medium: the stream the journal reads through, and the handle it writes and flushes
    // through, which carries the durability contract.
    private readonly Stream _stream;
    private readonly IFileSystemFileHandle _handle;
    private readonly bool _leaveOpen;
    // While set, every append and truncation is refused, so a flush has nothing to write.
    internal bool IsReadOnly { get; set; }

    // Medium lock only. Live scans never reposition the writer or arm a cut.
    private long _appendOffset;
    private bool _tailUnchecked;
    private bool _wroteFrames;

    internal bool DurableWrites { get; set; }

    // The one constructor: every public way in is a static factory (database-area.md, rule 1;
    // owner decision 27 of 2026-10-06), so the journal's construction surface is the factory set
    // below and nothing else.
    private StorageJournal(Stream stream, IFileSystemFileHandle handle, bool leaveOpen, bool readOnly = false)
    {
        _stream = stream;
        _handle = handle;
        _leaveOpen = leaveOpen;
        IsReadOnly = readOnly;
        DurableWrites = handle.SupportsDurableFlush;
    }

    /// <summary>
    /// Creates a non-durable journal over a stream. Use a handle or a
    /// <see cref="StorageStream"/> to supply an explicit durability contract.
    /// </summary>
    /// <param name="stream">Readable, writable, seekable stream.</param>
    /// <param name="leaveOpen">When true, the stream is not disposed with the journal.</param>
    /// <returns>The journal.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="stream"/> is null.</exception>
    /// <exception cref="ArgumentException">The stream does not support read, write, and seek.</exception>
    public static StorageJournal Create(Stream stream, bool leaveOpen = false)
    {
        ValidateStream(stream);
        return new StorageJournal(stream, new StorageStream(stream), leaveOpen);
    }

    /// <summary>Creates a journal that retains the storage stream's durability contract.</summary>
    /// <param name="stream">Readable, writable, seekable storage stream.</param>
    /// <param name="leaveOpen">When true, the stream is not disposed with the journal.</param>
    /// <returns>The journal.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="stream"/> is null.</exception>
    /// <exception cref="ArgumentException">The stream does not support read, write, and seek.</exception>
    public static StorageJournal Create(StorageStream stream, bool leaveOpen = false)
    {
        ValidateStream(stream);
        return new StorageJournal(stream, stream, leaveOpen);
    }

    internal static StorageJournal OpenReadOnly(StorageStream stream)
        => new StorageJournal(stream, stream, leaveOpen: true, readOnly: true);

    // Locations pack a 48-bit offset and 16-bit frame length. Read only this page's frames,
    // coalescing nearby frames while every gap is <= 4 KiB and the span is <= 256 KiB.
    internal IEnumerable<JournalRecord> ReadRecoveryPageRecords(long[] offsets, int start, int count)
    {
        lock (_mediumLock)
        {
            byte[] chunk = ArrayPool<byte>.Shared.Rent(readChunkSize);
            // The complete index scan verified this immutable read-only prefix.
            long length = _redoOffset + _scannedLength;
            long chunkOffset = -1;
            int chunkCount = 0;
            try
            {
                for (int i = start; i < start + count; i++)
                {
                    long offset = _redoOffset + (offsets[i] & RecoveryOffsetMask);
                    int frameLength = (int)((ulong)offsets[i] >> RecoveryLengthShift);
                    if (offset < chunkOffset || offset + frameLength > chunkOffset + chunkCount)
                    {
                        long end = offset + frameLength;
                        for (int next = i + 1; next < start + count; next++)
                        {
                            long nextOffset = _redoOffset + (offsets[next] & RecoveryOffsetMask);
                            long nextEnd = nextOffset + (int)((ulong)offsets[next] >> RecoveryLengthShift);
                            if (nextOffset < end || nextOffset - end > 4096 || nextEnd - offset > readChunkSize) { break; }
                            end = nextEnd;
                        }
                        if (!StorageRecoveryJournal.Fill(_handle, _pieces, ref chunk, ref chunkOffset, ref chunkCount,
                            offset, checked((int)(end - offset)), length, readAhead: false))
                        {
                            throw new StorageCorruptionException(ErrorMessages.RecoveryIndexFrameBounds);
                        }
                    }
                    var prefix = chunk.AsSpan((int)(offset - chunkOffset), framePrefixSize);
                    int bodyLength = BinaryPrimitives.ReadInt32LittleEndian(prefix);
                    uint number = BinaryPrimitives.ReadUInt32LittleEndian(prefix[sizeof(int)..]);
                    if (number != _pieces.NumberAt(offset) || bodyLength < bodyHeaderSize
                        || bodyLength > int.MaxValue - framePrefixSize - sizeof(uint)
                        || (long)framePrefixSize + bodyLength + sizeof(uint) != frameLength)
                    {
                        throw new StorageCorruptionException(ErrorMessages.RecoveryIndexFrameBounds);
                    }
                    var frame = chunk.AsMemory((int)(offset - chunkOffset) + framePrefixSize, bodyLength);
                    if (frame.Span[0] != currentVersion)
                    {
                        var page = (PageId)BinaryPrimitives.ReadInt64LittleEndian(frame.Span[18..]);
                        throw StorageFormatException.ForJournalPageFrame(page, offset, frame.Span[0], currentVersion);
                    }
                    yield return StorageRecoveryJournal.DecodeRecord(frame);
                }
            }
            finally { ArrayPool<byte>.Shared.Return(chunk); }
        }
    }

    internal const int RecoveryFrameOverhead = framePrefixSize + bodyHeaderSize + sizeof(uint);

    /// <summary>Creates a journal backed by an explicit random-access file handle.</summary>
    /// <param name="handle">The file handle providing I/O and durability.</param>
    /// <param name="leaveOpen">When true, the handle is not disposed with the journal.</param>
    /// <returns>The journal.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="handle"/> is null.</exception>
    public static StorageJournal Create(IFileSystemFileHandle handle, bool leaveOpen = false)
    {
        ArgumentNullException.ThrowIfNull(handle);
        return Create(new StorageStream(handle), leaveOpen);
    }

    /// <summary>
    /// Creates a file-backed journal.
    /// </summary>
    /// <param name="path">Journal file path.</param>
    /// <returns>Created journal instance.</returns>
    public static StorageJournal FromFile(string path)
    {
        return Create(StorageFileSystem.OpenHandle(path, null, FileShare.Read));
    }

    /// <summary>Creates a journal through the supplied file system.</summary>
    /// <param name="path">Journal path, relative to the supplied file system.</param>
    /// <param name="fileSystem">The file system used to open the journal.</param>
    /// <returns>Created journal instance.</returns>
    /// <remarks>A non-durable provider is rejected at the first requested durable flush.</remarks>
    public static StorageJournal FromFile(string path, IFileSystem fileSystem)
    {
        ArgumentNullException.ThrowIfNull(fileSystem);
        return Create(StorageFileSystem.OpenHandle(path, fileSystem, FileShare.Read));
    }

    private static void ValidateStream(Stream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);

        if (!stream.CanRead || !stream.CanWrite || !stream.CanSeek)
        {
            throw new ArgumentException(ErrorMessages.StorageJournalValidateStreamArgument, nameof(stream));
        }
    }

    /// <summary>
    /// Gets the LSN of the most recently appended record, or zero when the journal
    /// is empty.
    /// </summary>
    /// <remarks>
    /// The record may still be in the append buffer: <see cref="WrittenLsn"/> is the last one
    /// the medium holds. Everything that reads the medium drains the buffer first.
    /// </remarks>
    public long LastLsn
    {
        get
        {
            EnsureInitialized();
            return Volatile.Read(ref _lastLsn);
        }
    }

    /// <summary>
    /// Gets the LSN up to which every record has left the append buffer: the medium was handed it
    /// (a medium that buffers in user space, such as a <see cref="System.IO.FileStream"/>, may hold
    /// it until its next flush), or a checkpoint retired it. Records above it, up to
    /// <see cref="LastLsn"/>, are lost if the process stops before the next drain.
    /// </summary>
    public long WrittenLsn
    {
        get
        {
            EnsureInitialized();
            return Volatile.Read(ref _writtenLsn);
        }
    }

    /// <summary>
    /// Gets the LSN up to which the journal is known durable. Records with LSNs
    /// beyond this value may be lost on a crash.
    /// </summary>
    public long DurableLsn
    {
        get
        {
            EnsureInitialized();
            return Volatile.Read(ref _durableLsn);
        }
    }

    /// <summary>
    /// Gets the number of bytes of frames the journal holds from the durable redo point,
    /// buffered frames included: what a recovery would read once the buffer drains, and what a
    /// checkpoint would discard.
    /// </summary>
    public long Length
    {
        get
        {
            EnsureInitialized();
            return Math.Max(0, Volatile.Read(ref _length) - Volatile.Read(ref _redoOffset));
        }
    }

    /// <summary>
    /// Gets the bytes beyond the last durable flush, including buffered frames.
    /// </summary>
    internal long PendingBytes
    {
        get
        {
            EnsureInitialized();
            long start = Math.Max(Volatile.Read(ref _redoOffset), Volatile.Read(ref _durableLength));
            return Math.Max(0, Volatile.Read(ref _length) - start);
        }
    }

    /// <summary>
    /// Gets the number of bytes in the append buffer that the medium does not hold yet
    /// (diagnostics and tests).
    /// </summary>
    internal int BufferedLength
    {
        get
        {
            lock (_syncRoot)
            {
                return _buffered + _sealedBytes;
            }
        }
    }

    /// <summary>
    /// Gets the append buffer's current capacity in bytes (diagnostics and tests).
    /// </summary>
    internal int BufferCapacity
    {
        get
        {
            lock (_syncRoot)
            {
                return _buffer.Length;
            }
        }
    }

    /// <summary>
    /// Gets or sets the size the append buffer may grow to (<see cref="MaximumBufferSize"/>
    /// unless a test lowers it to exercise a full buffer or a frame written directly). At least
    /// one frame without payload; set it before the first append.
    /// </summary>
    internal int MaximumBufferBytes
    {
        get => _maximumBufferSize;
        set
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(value, framePrefixSize + bodyHeaderSize + sizeof(uint));
            lock (_syncRoot)
            {
                _maximumBufferSize = value;
            }
        }
    }

    /// <summary>
    /// Gets the error that took this journal offline, or null while it is online. Once set it
    /// stays set: every later append, flush and checkpoint throws a
    /// <see cref="StorageOfflineException"/> carrying the same cause.
    /// </summary>
    public StorageOfflineException? OfflineError => Volatile.Read(ref _offline);

    /// <summary>
    /// Gets whether a failed drain or durable flush took this journal offline.
    /// </summary>
    public bool IsOffline => OfflineError is not null;

    /// <summary>
    /// Takes the journal offline on behalf of its owner. The journal keeps the first error,
    /// refuses every subsequent append, flush and checkpoint, and leaves any records still
    /// in the append buffer unwritten.
    /// </summary>
    /// <param name="error">The error that took the owner offline.</param>
    internal void TakeOffline(StorageOfflineException error)
    {
        try
        {
            // Keep the owner's contract: wait for an in-flight write/fsync before latching.
            lock (_mediumLock)
            lock (_syncRoot)
            {
                SetOfflineLocked(error);
            }
        }
        finally
        {
            RaiseOffline();
        }
    }

    /// <summary>
    /// Invoked once, under the journal's lock, when the journal goes offline, so the owning
    /// storage can release anything waiting for a flush that will never come. The handler must
    /// not call back into the journal.
    /// </summary>
    internal Action? WentOffline;

    /// <summary>
    /// Invoked exactly once, with the error that took the journal offline, after the call that
    /// took it offline released the journal's lock and before that call returns or throws: so a
    /// caller that sees the failure sees it after the owner was told. The owning storage uses it
    /// to raise <see cref="Storage.OnOffline"/>.
    /// </summary>
    internal Action<StorageOfflineException>? Offline;

    /// <summary>
    /// Raises <see cref="Offline"/> once the journal is offline and it was not raised yet. Called
    /// outside the journal's lock, in the <c>finally</c> of every call that can take it offline.
    /// </summary>
    private void RaiseOffline()
    {
        if (Volatile.Read(ref _offline) is { } offline && Interlocked.Exchange(ref _offlineRaised, 1) == 0)
        {
            CompleteWaiters(flusher: false);
            Offline?.Invoke(offline);
        }
    }

    private void SetOfflineLocked(StorageOfflineException error)
    {
        if (_offline is null)
        {
            Volatile.Write(ref _offline, error);
            WentOffline?.Invoke();
        }
    }

    internal long BytesSinceCheckpoint => Math.Max(0, Volatile.Read(ref _length) - Volatile.Read(ref _checkpointEnd));
    internal long BytesSinceBegin => Math.Max(0, Volatile.Read(ref _length) - Volatile.Read(ref _beginEnd));

    /// <summary>
    /// Arms the size trigger: once an append takes <see cref="BytesSinceBegin"/> to
    /// <paramref name="threshold"/> bytes or more, <paramref name="checkpointNeeded"/> is invoked
    /// once, outside the journal's lock, and again only after the next checkpoint begins. A threshold of zero or less disarms it.
    /// </summary>
    /// <param name="threshold">The appended journal bytes that ask for a checkpoint.</param>
    /// <param name="checkpointNeeded">The hook to invoke, or null.</param>
    internal void ConfigureCheckpointTrigger(long threshold, Action? checkpointNeeded)
    {
        lock (_syncRoot)
        {
            _checkpointThreshold = threshold;
            _checkpointNeeded = checkpointNeeded;
            _checkpointSignaled = false;
        }
    }

    /// <summary>
    /// Appends a transaction-begin record.
    /// </summary>
    /// <param name="transactionSequence">The storage-level transaction sequence.</param>
    /// <returns>The assigned LSN.</returns>
    /// <exception cref="InvalidOperationException">This thread holds an active journal enumeration.</exception>
    public long AppendBegin(long transactionSequence)
        => Append(transactionSequence, JournalRecordType.BeginTransaction, default, ReadOnlySpan<byte>.Empty);

    /// <summary>
    /// Appends a full page image: the page before a transaction's first change to it
    /// (<see cref="JournalRecordType.FullPageImage"/>, restored by recovery whatever became of
    /// the transaction), or the page after a committed transaction's changes
    /// (<see cref="JournalRecordType.CommittedPageImage"/>, applied only with the transaction's
    /// commit record, on top of the record its LSN field names).
    /// </summary>
    /// <param name="transactionSequence">The storage-level transaction sequence.</param>
    /// <param name="pageId">The page the image describes.</param>
    /// <param name="type">
    /// <see cref="JournalRecordType.FullPageImage"/> or <see cref="JournalRecordType.CommittedPageImage"/>.
    /// </param>
    /// <param name="image">The full page buffer, 8 KiB.</param>
    /// <returns>The assigned LSN.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="type"/> is not a page-image type.</exception>
    /// <exception cref="ArgumentException"><paramref name="image"/> is not a page.</exception>
    /// <remarks>
    /// The image is encoded as its non-zero byte runs (storage format 7): the free gap of
    /// a slotted or B-tree page is not journaled, and neither are the LSN and checksum fields. A
    /// <see cref="JournalRecordType.CommittedPageImage"/> takes its base LSN from the image's own
    /// LSN field: the LSN of the last record applied to the page before this one.
    /// </remarks>
    /// <exception cref="InvalidOperationException">This thread holds an active journal enumeration.</exception>
    public long AppendPageImage(long transactionSequence, PageId pageId, JournalRecordType type, ReadOnlySpan<byte> image)
    {
        if (type is not (JournalRecordType.FullPageImage or JournalRecordType.CommittedPageImage))
        {
            throw new ArgumentOutOfRangeException(nameof(type), type, ErrorMessages.StorageJournalAppendPageImageFailure);
        }

        if (image.Length != Units.Page.Size)
        {
            throw new ArgumentException(string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.StorageJournalAppendPageImageArgument, Units.Page.Size, image.Length), nameof(image));
        }

        byte[] payload = ArrayPool<byte>.Shared.Rent(PageImageCodec.MaximumPayloadLength);
        try
        {
            int length;
            if (type == JournalRecordType.FullPageImage)
            {
                length = PageImageCodec.EncodeImage(image, payload);
            }
            else
            {
                long baseLsn = BinaryPrimitives.ReadInt64LittleEndian(image[Units.Page.LsnFieldOffset..]);
                BinaryPrimitives.WriteInt64LittleEndian(payload, baseLsn);
                length = PageImageCodec.BaseLsnSize + PageImageCodec.EncodeImage(image, payload.AsSpan(PageImageCodec.BaseLsnSize));
            }

            return Append(transactionSequence, type, pageId, payload.AsSpan(0, length));
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(payload);
        }
    }

    /// <summary>
    /// Appends a page record whose payload the storage already encoded (a full page image, a page
    /// delta or a committed page image; <see cref="PageImageCodec"/>), and reports where its frame
    /// lies, so a spilled pre-image can be read back (<see cref="ReadPageRecord"/>).
    /// </summary>
    /// <param name="transactionSequence">The storage-level transaction sequence.</param>
    /// <param name="pageId">The page the record describes.</param>
    /// <param name="type">The page record type.</param>
    /// <param name="payload">The encoded payload.</param>
    /// <param name="location">Where the record's frame lies.</param>
    /// <returns>The assigned LSN.</returns>
    internal long AppendPageRecord(long transactionSequence, PageId pageId, JournalRecordType type, ReadOnlySpan<byte> payload, out StorageJournalLocation location)
    {
        long lsn = Append(transactionSequence, type, pageId, payload, out long offset, out int frameLength);
        location = new StorageJournalLocation(lsn, offset, frameLength);
        return lsn;
    }

    /// <summary>
    /// Reads back the payload of a page record this journal appended (a spilled pre-image, #1253):
    /// from the append buffer or detached in-flight prefix when the frame is still there,
    /// otherwise from the medium, after
    /// checking the frame's length, piece number, checksum, version and LSN.
    /// </summary>
    /// <param name="location">Where the frame lies (<see cref="AppendPageRecord"/>).</param>
    /// <param name="payload">At least <see cref="PageImageCodec.MaximumPayloadLength"/> bytes.</param>
    /// <returns>The number of payload bytes copied.</returns>
    /// <exception cref="StorageCorruptionException">The frame no longer verifies or no longer carries the record.</exception>
    /// <remarks>
    /// Reads also work on an offline journal: frames a failed drain did not write stay in the
    /// detached or append buffer, and the frames before them are on the medium. A checkpoint cannot retire the
    /// journal while the transaction that appended the record is active, so the frame is where it
    /// was appended.
    /// </remarks>
    internal int ReadPageRecord(in StorageJournalLocation location, Span<byte> payload)
    {
        ThrowIfDisposed();
        EnsureInitialized();

        byte[] frame = ArrayPool<byte>.Shared.Rent(location.Length);
        try
        {
            var bytes = frame.AsSpan(0, location.Length);
            bool copied;
            uint? number = null;
            lock (_syncRoot)
            {
                ThrowIfDisposed();
                InvalidateRecovery();
                copied = CopyBufferedFrameLocked(location, bytes);
            }

            if (!copied)
            {
                lock (_mediumLock)
                {
                    lock (_syncRoot)
                    {
                        ThrowIfDisposed();
                        InvalidateRecovery();
                        copied = CopyBufferedFrameLocked(location, bytes);
                    }

                    if (!copied)
                    {
                        ReadAtCore(location.Offset, bytes);
                        number = _pieces.NumberAt(location.Offset);
                    }
                }
            }

            int bodyLength = location.Length - framePrefixSize - sizeof(uint);
            var body = bytes.Slice(framePrefixSize, bodyLength);
            if (bodyLength < bodyHeaderSize
                || BinaryPrimitives.ReadInt32LittleEndian(bytes) != bodyLength
                || (number.HasValue && BinaryPrimitives.ReadUInt32LittleEndian(bytes[sizeof(int)..]) != number)
                || Crc32C.Compute(bytes[..^sizeof(uint)]) != BinaryPrimitives.ReadUInt32LittleEndian(bytes[(framePrefixSize + bodyLength)..])
                || body[0] != currentVersion
                || BinaryPrimitives.ReadInt64LittleEndian(body[1..]) != location.Lsn)
            {
                throw new StorageCorruptionException(
                    string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.StorageJournalReadPageRecordFailure, location.Lsn, location.Offset));
            }

            var source = body[bodyHeaderSize..];
            source.CopyTo(payload);
            return source.Length;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(frame);
        }
    }

    /// <summary>
    /// Appends an opaque logical operation record on behalf of a higher layer.
    /// </summary>
    /// <param name="transactionSequence">The storage-level transaction sequence.</param>
    /// <param name="payload">The logical payload.</param>
    /// <returns>The assigned LSN.</returns>
    /// <exception cref="InvalidOperationException">This thread holds an active journal enumeration.</exception>
    public long AppendOperation(long transactionSequence, ReadOnlySpan<byte> payload)
        => Append(transactionSequence, JournalRecordType.Operation, default, payload);

    /// <summary>
    /// Appends a transaction-commit record. A caller promising durable commits must
    /// make the record durable with <see cref="EnsureDurable"/> before acknowledging it.
    /// </summary>
    /// <param name="transactionSequence">The storage-level transaction sequence.</param>
    /// <returns>The assigned LSN.</returns>
    /// <exception cref="InvalidOperationException">This thread holds an active journal enumeration.</exception>
    public long AppendCommit(long transactionSequence)
        => Append(transactionSequence, JournalRecordType.CommitTransaction, default, ReadOnlySpan<byte>.Empty);

    /// <summary>
    /// Records the commit LSN on the bracket as soon as the frame enters the buffer,
    /// before an offline or checkpoint notification can throw.
    /// </summary>
    internal long AppendCommit(StorageTransaction transaction)
        => Append(transaction.Sequence, JournalRecordType.CommitTransaction, default, ReadOnlySpan<byte>.Empty, out _, out _, transaction);

    /// <summary>
    /// Appends a transaction-rollback record.
    /// </summary>
    /// <param name="transactionSequence">The storage-level transaction sequence.</param>
    /// <returns>The assigned LSN.</returns>
    /// <exception cref="InvalidOperationException">This thread holds an active journal enumeration.</exception>
    public long AppendRollback(long transactionSequence)
        => Append(transactionSequence, JournalRecordType.RollbackTransaction, default, ReadOnlySpan<byte>.Empty);

    /// <summary>
    /// Publishes a checkpoint for a standalone journal. The caller must
    /// have flushed the data through this point first.
    /// </summary>
    /// <param name="activeTransactions">The sequences of active logical writers.</param>
    /// <returns>The LSN of the new checkpoint record.</returns>
    public long Checkpoint(ReadOnlySpan<long> activeTransactions)
        => Checkpoint(activeTransactions, forceDurable: true);

    internal long Checkpoint(ReadOnlySpan<long> activeTransactions, bool forceDurable)
    {
        // A reader on this thread already owns the medium. Another checkpoint
        // could be waiting for it with the standalone lock held.
        if (Monitor.IsEntered(_mediumLock)) { throw new InvalidOperationException(ErrorMessages.StorageJournalAppendFailure); }
        // Serialize standalone checkpoints. Storage owns its own interlock and
        // calls the two halves directly, without holding this lock across I/O.
        lock (_standaloneCheckpoint)
        {
            (long Lsn, long Offset, uint Number) point;
            lock (_mediumLock) { point = BeginCheckpoint(activeTransactions); }
            if (forceDurable) { EnsureDurable(point.Lsn); }
            else { EnsureWritten(point.Lsn); }
            EndCheckpoint(point.Offset);
            return point.Lsn;
        }
    }

    // Storage initializes the log before opening admission. Even a full
    // replacement buffer (another thread may be forcing its predecessor) must
    // accept this one extra frame without waiting for the medium.
    internal (long Lsn, long Offset, uint Number) BeginCheckpoint(
        ReadOnlySpan<long> activeTransactions, Action<long>? publish = null, bool closing = false)
    {
        EnsureInitialized();
        lock (_syncRoot)
        {
            ThrowIfDisposed();
            ThrowIfOfflineLocked();
            if (_appendPauses != 0) { throw new InvalidOperationException(ErrorMessages.StorageJournalAppendFailure); }
            if (activeTransactions.Length > (MaximumPayloadLength - _buffered - _sealedBytes) / sizeof(long))
            {
                throw new JournalException(string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.StorageJournalCheckpointJournal, activeTransactions.Length, int.MaxValue));
            }
            // A quiescent close drained the earlier prefix. A boundary permits
            // relocating this final record without changing its logical place.
            _closing = closing && _buffered == 0;
            if (_closing)
            {
                const int capacity = StorageJournalPieces.Capacity;
                _length = ((_length + capacity - 1) / capacity) * capacity;
            }
            long lsn = BufferFrameLocked(0, JournalRecordType.Checkpoint, default,
                ReadOnlySpan<byte>.Empty, activeTransactions, out _beginOffset, out _);
            _checkpointSignaled = false;
            Volatile.Write(ref _beginEnd, _length);
            publish?.Invoke(lsn);
            return (lsn, _beginOffset, _frameNumber);
        }
    }

    // Called only after the header slot is safe. A failed or cancelled WRITE
    // never reaches this point. The next BEGIN supersedes its tentative state.
    internal void EndCheckpoint(long offset)
    {
        long used;
        lock (_mediumLock)
        lock (_syncRoot)
        {
            ThrowIfDisposed();
            ThrowIfOfflineLocked();
            if (offset != _beginOffset || _appendOffset < _beginEnd)
            {
                throw new InvalidOperationException(ErrorMessages.StorageJournalAppendFailure);
            }
            used = offset - _redoOffset;
            InvalidateRecovery();
            _checkpointSelected = true;
            RedoNumber = _pieces.NumberAt(offset);
            Volatile.Write(ref _redoOffset, offset);
            Volatile.Write(ref _checkpointEnd, _beginEnd);
        }
        try
        {
            bool trimmed = false;
            while (true)
            {
                lock (_mediumLock)
                {
                    ThrowIfDisposed();
                    ThrowIfOfflineLocked();
                    if (!trimmed)
                    {
                        try
                        {
                            if (_pieces.Publish(_handle, offset)) { _publicationPending = true; }
                        }
                        catch (Exception error)
                        {
                            lock (_syncRoot) { throw TakeOfflineLocked("a write of the journal", error); }
                        }
                        if (!_pieces.Recycle(offset)) { continue; }
                        if (_closing) { break; }
                        _pieces.Trim(_handle, !DurableWrites ? 0 : Math.Max(InitialBufferSize, used * 2),
                            _publicationPending ? ForcePublication : null);
                        trimmed = true;
                    }
                    if (_pieces.DropTrimmed()) { break; }
                }
            }
        }
        finally { RaiseOffline(); }
    }

    // A normal commit usually covers the witness. A cut or reuse that
    // arrives first has to force it before destroying any older bytes.
    private void ForcePublication()
    {
        try { FlushCore(DurableWrites); }
        catch (Exception error)
        {
            lock (_syncRoot) { throw TakeOfflineLocked("a durable flush of the journal", error); }
        }
    }

    /// <summary>
    /// Raises the last assigned LSN to at least <paramref name="floor"/>, so the next
    /// record continues above it. The storage calls this once at open, before anything
    /// appends, with the LSN floor persisted in its file header. The journal alone
    /// must never restart LSNs below those already stamped on data pages.
    /// </summary>
    /// <param name="floor">The lowest LSN the next record may follow.</param>
    internal void RaiseLsnFloor(long floor)
    {
        ThrowIfDisposed();
        EnsureInitialized();

        lock (_syncRoot)
        {
            ThrowIfDisposed();
            if (floor > _lastLsn)
            {
                // Called before anything is appended, so the buffer is empty and the medium holds
                // every record below the floor that it will ever hold.
                Volatile.Write(ref _lastLsn, floor);
                if (_buffered == 0)
                {
                    Volatile.Write(ref _writtenLsn, floor);
                }
            }
        }
    }

    /// <summary>
    /// Guarantees the journal is durable up to and including the given LSN,
    /// flushing if necessary.
    /// </summary>
    /// <param name="lsn">The LSN that must be durable.</param>
    /// <remarks>
    /// The append buffer drains first, then the medium is flushed durably. An LSN that was
    /// already durable is confirmed even after the journal went offline or was disposed: its
    /// durability was established before. Any other request on an offline journal throws
    /// <see cref="StorageOfflineException"/>, and a drain or a durable flush that fails takes
    /// the journal offline.
    /// </remarks>
    public void EnsureDurable(long lsn) => EnsureDurableReportingFlush(lsn);

    /// <summary>
    /// Confirms an appended record. The first caller flushes inline. Other callers
    /// release their thread until a flush covers their record.
    /// </summary>
    /// <remarks>Await the task once. A caller that blocks calls <see cref="EnsureDurable"/>.</remarks>
    /// <param name="lsn">The LSN of the appended record.</param>
    /// <returns>A completed wait for a durable record or the caller that flushed it.</returns>
    /// <exception cref="ObjectDisposedException">The journal closed before confirmation.</exception>
    /// <exception cref="StorageOfflineException">The journal went offline before confirmation.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The LSN has not been assigned.</exception>
    public ValueTask EnsureDurableAsync(long lsn)
    {
        EnsureInitialized();
        lock (_syncRoot)
        {
            if (_durableLsn >= lsn) { return default; }
            ThrowIfDisposed();
            ThrowIfOfflineLocked();
            ArgumentOutOfRangeException.ThrowIfGreaterThan(lsn, _lastLsn);
            if (_flushers != 0)
            {
                var waiter = new DurableWaiter(lsn, _waiters);
                _waiters = waiter;
                return new ValueTask(waiter, 0);
            }
            _flushers++;
        }

        try { ForceMedium(lsn); }
        finally { FinishFlush(); }
        return default;
    }

    /// <summary>
    /// Reports whether this caller flushed, for the group gate's self-flush counter.
    /// A blocking caller can lead a batch but never has to wait for a pool worker.
    /// </summary>
    internal bool EnsureDurableReportingFlush(long lsn)
    {
        EnsureInitialized();
        lock (_syncRoot)
        {
            if (_durableLsn >= lsn) { return false; }
            ThrowIfDisposed();
            ThrowIfOfflineLocked();
            _flushers++;
        }

        try { return ForceMedium(lsn); }
        finally { FinishFlush(); }
    }

    private bool ForceMedium(long lsn)
    {
        lock (_mediumLock)
        {
            // A checkpoint or a synchronous force may have got here first.
            lock (_syncRoot)
            {
                if (_durableLsn >= lsn) { return false; }
                ThrowIfDisposed();
                ThrowIfOfflineLocked();
            }
            DrainMedium(durable: true);
            return true;
        }
    }

    private void FinishFlush()
    {
        if (CompleteWaiters(flusher: true) != 0)
        {
            ThreadPool.UnsafeQueueUserWorkItem(static journal => journal.FlushWaiters(), this, preferLocal: false);
        }
        RaiseOffline();
    }

    private void FlushWaiters()
    {
        try
        {
            // Complete what a synchronous caller covered during the handoff first.
            long target;
            while ((target = CompleteWaiters(flusher: true)) != 0)
            {
                ForceMedium(target);
            }
        }
        catch (Exception error)
        {
            // There is no client stack on the worker. Deliver the same outcome
            // each blocked caller would see, including a provider refusal.
            CompleteWaiters(flusher: true, error);
        }
        finally { RaiseOffline(); }
    }

    // Detach covered waiters and relinquish the role atomically with registration.
    // Registration may follow append out of order, so inspect the entire list.
    private long CompleteWaiters(bool flusher, Exception? failure = null)
    {
        DurableWaiter? ready = null;
        long target = 0;
        long durable;
        StorageOfflineException? offline;
        bool closed;
        lock (_syncRoot)
        {
            durable = _durableLsn;
            offline = _offline;
            closed = _disposed;
            ref var link = ref _waiters;
            while (link is { } waiter)
            {
                if (waiter.Lsn <= durable || offline is not null || closed || failure is not null)
                {
                    link = waiter.Next;
                    waiter.Next = ready;
                    ready = waiter;
                }
                else
                {
                    target = Math.Max(target, waiter.Lsn);
                    link = ref waiter.Next;
                }
            }
            // Only the last flusher can continue the batch or hand it off.
            // Close and offline notification just publish outcomes.
            if (flusher && (target == 0 || _flushers > 1))
            {
                _flushers--;
                target = 0;
            }
        }

        while (ready is { } waiter)
        {
            ready = waiter.Next;
            waiter.Next = null;
            if (waiter.Lsn <= durable) { waiter.Confirm(); }
            else if (offline is not null) { waiter.Fail(StorageOfflineException.Refusal(offline)); }
            else if (closed) { waiter.Fail(new ObjectDisposedException(nameof(StorageJournal))); }
            else { waiter.Fail(failure!); }
        }
        return target;
    }

    // One object per outstanding wait, including the list link and continuation.
    [System.Diagnostics.DebuggerDisplay("Waiting for LSN {Lsn}")]
    [System.Diagnostics.DebuggerTypeProxy(typeof(DurableWaiter.DebugView))]
    private sealed class DurableWaiter : IValueTaskSource
    {
        private ManualResetValueTaskSourceCore<bool> _source;
        internal readonly long Lsn;
        internal DurableWaiter? Next;

        internal DurableWaiter(long lsn, DurableWaiter? next)
        {
            Lsn = lsn;
            Next = next;
            _source.RunContinuationsAsynchronously = true;
        }

        internal void Confirm() => _source.SetResult(true);
        internal void Fail(Exception error) => _source.SetException(error);
        void IValueTaskSource.GetResult(short token) => _source.GetResult(token);
        ValueTaskSourceStatus IValueTaskSource.GetStatus(short token) => _source.GetStatus(token);
        void IValueTaskSource.OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
            => _source.OnCompleted(continuation, state, token, flags);

        private sealed class DebugView
        {
            public DebugView(DurableWaiter waiter) => Lsn = waiter.Lsn;
            public long Lsn { get; }
        }
    }

    /// <summary>
    /// Guarantees that every record up to <paramref name="lsn"/> has left the append buffer and
    /// reached the operating system, without a durable flush: what a commit needs before it is
    /// acknowledged under <see cref="StorageCommitDurability.None"/>, and what the write-ahead
    /// gate needs before a page reaches the data file when nothing is flushed durably. A process
    /// crash then loses none of those records; a power loss may.
    /// </summary>
    /// <param name="lsn">The LSN that must have left the buffer.</param>
    /// <remarks>
    /// An LSN that was already written and flushed to the operating system (no write-out since
    /// the last flush of the medium) is confirmed even after the journal went offline; one written
    /// by a write-out whose flush has not run yet (a full buffer or a reader) is
    /// refused, because a medium that buffers in user space may still hold it. Any other request
    /// on an offline journal throws <see cref="StorageOfflineException"/>, and a drain that fails
    /// takes the journal offline.
    /// </remarks>
    internal void EnsureWritten(long lsn)
    {
        ThrowIfDisposed();
        EnsureInitialized();
        try
        {
            lock (_syncRoot)
            {
                ThrowIfDisposed();
                if (_writtenLsn >= lsn && !_unflushed)
                {
                    return;
                }
                ThrowIfOfflineLocked();
            }

            lock (_mediumLock)
            {
                lock (_syncRoot)
                {
                    ThrowIfDisposed();
                    if (_writtenLsn >= lsn && !_unflushed)
                    {
                        return;
                    }
                    ThrowIfOfflineLocked();
                }
                DrainMedium(durable: false);
            }
        }
        finally
        {
            RaiseOffline();
        }
    }

    /// <summary>
    /// Flushes buffered journal data.
    /// </summary>
    /// <param name="forceDurable">When true, requests durable flush semantics where supported.</param>
    /// <remarks>
    /// The append buffer drains first. An offline journal refuses every flush with
    /// <see cref="StorageOfflineException"/>, and a drain or a durable flush that fails takes the
    /// journal offline.
    /// </remarks>
    public void Flush(bool forceDurable = false)
    {
        ThrowIfDisposed();
        EnsureInitialized();
        bool registered = false;
        try
        {
            lock (_mediumLock)
            {
                lock (_syncRoot)
                {
                    ThrowIfDisposed();
                    ThrowIfOfflineLocked();
                    registered = forceDurable;
                    if (registered) { _flushers++; }
                }
                DrainMedium(forceDurable);
            }
        }
        finally
        {
            if (registered) { FinishFlush(); }
            else { RaiseOffline(); }
        }
    }

    /// <summary>
    /// Reads all valid records from the journal in LSN order. A corrupted or torn
    /// tail terminates the scan.
    /// </summary>
    /// <returns>The decoded record list.</returns>
    /// <remarks>
    /// The append buffer drains first, so the list ends at <see cref="LastLsn"/>. On an offline
    /// journal nothing is written: the list is what the medium holds, which is what the reopen's
    /// recovery reads. A drain that fails takes the journal offline and throws
    /// <see cref="StorageOfflineException"/>.
    /// </remarks>
    public IReadOnlyList<JournalRecord> ReadAll()
    {
        ThrowIfDisposed();
        EnsureInitialized();
        try
        {
            lock (_mediumLock)
            {
                PauseAppends(allowOffline: true);
                try
                {
                    InvalidateRecovery();
                    DrainForReadMedium();
                    return ReadAllCore();
                }
                finally
                {
                    ResumeAppends();
                }
            }
        }
        finally
        {
            RaiseOffline();
        }
    }

    /// <summary>Enumerates journal records with independently owned payloads.</summary>
    /// <returns>The verifiable records in append order, ending at the first torn frame.</returns>
    /// <remarks>
    /// Each payload is an owned copy and remains valid after advancing or disposing the enumerator.
    /// Enumeration holds the synchronous medium lock and pauses appends until disposed. Consume it
    /// synchronously on one thread, and do not checkpoint or await within the loop. An append on
    /// that thread throws <see cref="InvalidOperationException"/> while enumeration is active. The
    /// append buffer drains when the enumeration starts, under the medium lock, as for
    /// <see cref="ReadAll"/>.
    /// </remarks>
    /// <exception cref="ObjectDisposedException">The journal was disposed.</exception>
    /// <exception cref="StorageOfflineException">Draining the append buffer failed.</exception>
    /// <exception cref="StorageFormatException">A verified frame has an unsupported version.</exception>
    public IEnumerable<JournalRecord> ReadSequential() => ReadSequentialCore(borrowPayloads: false);

    // Recovery and consistency checks consume payloads before MoveNext. No borrowed memory
    // crosses the public reader boundary.
    internal IEnumerable<JournalRecord> ReadSequentialBorrowed() => ReadSequentialCore(borrowPayloads: true);

    // Only the live consistency check needs the complete appended history after
    // a failed drain. Recovery and ordinary readers must see the medium alone.
    internal IEnumerable<JournalRecord> ReadConsistencyRecords()
    {
        long lastLsn = 0;
        long frameNumber = 0;
        foreach (var record in ReadSequentialBorrowed())
        {
            lastLsn = record.Lsn;
            frameNumber++;
            yield return record;
        }

        if (!IsOffline) { yield break; }

        // Offline buffers are frozen. Keep disposal from returning the detached
        // buffer while its frames are borrowed. A partial write may also have put
        // some complete frames on the medium, so skip those by LSN.
        lock (_mediumLock)
        {
            ThrowIfDisposed();
            var buffers = new List<(byte[] Buffer, int Length)> { (_inFlight, _inFlightLength) };
            if (_sealed is not null)
            {
                foreach (var segment in _sealed) { buffers.Add((segment.Buffer, segment.Length)); }
            }
            buffers.Add((_buffer, _buffered));
            foreach (var (buffer, length) in buffers)
            {
                if (length == 0) { continue; }
                using var tail = new StorageStream(new MemoryStream(buffer, 0, length, writable: false));
                foreach (var frame in StorageRecoveryJournal.ReadFrames(tail))
                {
                    var record = DecodeRecord(frame, frameNumber + 1);
                    if (record.Lsn <= lastLsn) { continue; }
                    lastLsn = record.Lsn;
                    frameNumber++;
                    yield return record;
                }
            }
        }
    }

    // A pass that reads to the end can leave its token valid for the pass after it.
    internal IEnumerable<JournalRecord> ReadRecoveryRecords(object replayToken, bool keepToken = false)
        => ReadSequentialCore(borrowPayloads: true, replayToken, keepToken);

    private IEnumerable<JournalRecord> ReadSequentialCore(bool borrowPayloads, object? replayToken = null, bool keepToken = false)
    {
        ThrowIfDisposed();
        EnsureInitialized();
        try
        {
            lock (_mediumLock)
            {
                PauseAppends(allowOffline: true);
                try
                {
                    bool reuseVerifiedPrefix = replayToken is not null && ReferenceEquals(replayToken, _recoveryReplayToken);
                    if (!reuseVerifiedPrefix) { _recoverySummary = null; }
                    _recoveryReplayToken = null;
                    _recoveryAnalysis = null;
                    DrainForReadMedium();
                    long frameNumber = 0;
                    long verifiedLength = 0;
                    foreach (var frame in ReadFrames(reuseVerifiedPrefix))
                    {
                        var record = DecodeRecord(frame, ++frameNumber);
                        verifiedLength += framePrefixSize + frame.Length + sizeof(uint);
                        yield return borrowPayloads ? record : record with { Payload = record.Payload.ToArray() };
                    }
                    _scannedLength = verifiedLength;
                    if (keepToken && reuseVerifiedPrefix) { _recoveryReplayToken = replayToken; }
                }
                finally
                {
                    ResumeAppends();
                }
            }
        }
        finally
        {
            RaiseOffline();
        }
    }

    /// <inheritdoc />
    /// <remarks>
    /// The append buffer drains before the medium is released, as a clean close must not lose
    /// appended records. An offline journal writes nothing. A drain failure takes the journal
    /// offline and throws <see cref="StorageOfflineException"/>, except when a borrowed medium
    /// was already closed: only this final drain propagates <see cref="ObjectDisposedException"/>
    /// without latching offline. The medium is released in either case.
    /// The journal is marked disposed under its append lock, which every append, flush, read and
    /// checkpoint re-checks under the same lock, so none of them runs after the final drain; a
    /// second or concurrent call returns without releasing the medium again.
    /// </remarks>
    /// <exception cref="ObjectDisposedException">A borrowed medium was closed before the final drain.</exception>
    /// <exception cref="StorageOfflineException">The final drain failed.</exception>
    public void Dispose()
    {
        bool disposing = false;
        try
        {
            lock (_mediumLock)
            {
                lock (_syncRoot)
                {
                    if (_disposed)
                    {
                        return;
                    }
                    _disposed = true;
                    disposing = true;
                }

                try
                {
                    if (_initialized && _offline is null && (_buffered > 0 || _unflushed))
                    {
                        DrainMedium(durable: false, disposing: true);
                    }
                    if (_wroteFrames && _offline is null)
                    {
                        bool copied = false;
                        if (_publicationPending) { ForcePublication(); }
                        if (_closing && _redoOffset == _beginOffset)
                        {
                            try
                            {
                                copied = _pieces.CopyToFront(_handle, _redoOffset);
                                if (copied) { FlushCore(DurableWrites); }
                            }
                            catch (Exception error) when (error is not ObjectDisposedException)
                            {
                                lock (_syncRoot) { throw TakeOfflineLocked("a write of the journal", error); }
                            }
                        }
                        _pieces.Trim(_handle, 0, copied: copied);
                    }
                }
                finally
                {
                    lock (_syncRoot)
                    {
                        _buffer = [];
                        _spareBuffer = [];
                        if (_inFlightPooled)
                        {
                            ArrayPool<byte>.Shared.Return(_inFlight);
                            _inFlightPooled = false;
                        }
                        _inFlight = [];
                        _buffered = _sealedBytes = 0;
                        _sealed = null;
                        _inFlightLength = 0;
                        InvalidateRecovery();
                    }
                    DisposeCore();
                }
            }
        }
        finally
        {
            if (disposing)
            {
                CompleteWaiters(flusher: false);
                RaiseOffline();
            }
        }
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync()
    {
        Dispose();
        return default;
    }

    private long Append(long transactionSequence, JournalRecordType type, PageId pageId, ReadOnlySpan<byte> payload)
        => Append(transactionSequence, type, pageId, payload, out _, out _);

    private long Append(long transactionSequence, JournalRecordType type, PageId pageId, ReadOnlySpan<byte> payload,
        out long offset, out int frameLength, StorageTransaction? commit = null)
    {
        if (IsReadOnly) { throw new NotSupportedException(ErrorMessages.RecoveredViewReadOnly); }
        ThrowIfDisposed();
        EnsureInitialized();
        if (payload.Length > MaximumPayloadLength)
        {
            throw new JournalException(string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.StorageJournalAppendJournal, payload.Length, int.MaxValue));
        }

        long lsn;
        Action? checkpointNeeded = null;
        int size = framePrefixSize + bodyHeaderSize + payload.Length + sizeof(uint);
        try
        {
            while (true)
            {
                lock (_syncRoot)
                {
                    ThrowIfDisposed();
                    ThrowIfOfflineLocked();
                    if (_appendPauses > 0 && Monitor.IsEntered(_mediumLock))
                    {
                        throw new InvalidOperationException(ErrorMessages.StorageJournalAppendFailure);
                    }
                    if (_appendPauses == 0 && size <= _maximumBufferSize && _buffered + _sealedBytes <= _maximumBufferSize - size)
                    {
                        lsn = BufferFrameLocked(transactionSequence, type, pageId, payload, ReadOnlySpan<long>.Empty, out offset, out frameLength, commit);
                        break;
                    }
                }

                // A full buffer waits for the medium outside the append lock. Small appends
                // may still fit the replacement buffer while another thread writes or fsyncs.
                lock (_mediumLock)
                {
                    lock (_syncRoot)
                    {
                        ThrowIfDisposed();
                        ThrowIfOfflineLocked();
                        if (_appendPauses == 0 && size <= _maximumBufferSize && _buffered + _sealedBytes <= _maximumBufferSize - size)
                        {
                            lsn = BufferFrameLocked(transactionSequence, type, pageId, payload, ReadOnlySpan<long>.Empty, out offset, out frameLength, commit);
                            break;
                        }
                    }
                    WriteOutMedium();
                    if (size > _maximumBufferSize)
                    {
                        // Oversized records use a pooled frame, without growing the append buffer.
                        // Pause appends until it is assigned, preserving physical/LSN order.
                        PauseAppends();
                        try
                        {
                            WriteOutMedium();
                            lock (_syncRoot)
                            {
                                lsn = PrepareDirectFrameLocked(transactionSequence, type, pageId, payload, ReadOnlySpan<long>.Empty, out offset, out frameLength);
                            }
                        }
                        finally
                        {
                            ResumeAppends();
                        }
                        WriteInFlightMedium(pooled: true);
                        break;
                    }
                }
            }

            lock (_syncRoot)
            {
                if (_checkpointThreshold > 0 && _length - _beginEnd >= _checkpointThreshold && !_checkpointSignaled)
                {
                    _checkpointSignaled = true;
                    checkpointNeeded = _checkpointNeeded;
                }
            }
        }
        finally
        {
            RaiseOffline();
        }
        checkpointNeeded?.Invoke();
        return lsn;
    }

    private void PauseAppends(bool allowOffline = false)
    {
        lock (_syncRoot)
        {
            ThrowIfDisposed();
            if (!allowOffline)
            {
                ThrowIfOfflineLocked();
            }
            _appendPauses++;
        }
    }

    private void ResumeAppends()
    {
        lock (_syncRoot)
        {
            _appendPauses--;
        }
    }

    private bool CopyBufferedFrameLocked(in StorageJournalLocation location, Span<byte> bytes)
    {
        if (location.Offset < _redoOffset)
        {
            throw new StorageCorruptionException(string.Format(System.Globalization.CultureInfo.CurrentCulture,
                ErrorMessages.StorageJournalReadPageRecordFailure, location.Lsn, location.Offset));
        }
        long end = location.Offset + location.Length;
        long bufferStart = _length - _buffered;
        if (location.Offset >= bufferStart && end <= _length)
        {
            _buffer.AsSpan((int)(location.Offset - bufferStart), location.Length).CopyTo(bytes);
            return true;
        }
        if (_sealedBytes != 0 && location.Offset >= bufferStart - _sealedBytes)
        {
            foreach (var segment in _sealed!)
            {
                if (location.Offset < segment.Offset || end > segment.Offset + segment.Length) { continue; }
                segment.Buffer.AsSpan((int)(location.Offset - segment.Offset), location.Length).CopyTo(bytes);
                return true;
            }
        }
        if (_inFlightLength > 0 && location.Offset >= _inFlightOffset && end <= _inFlightOffset + _inFlightLength)
        {
            _inFlight.AsSpan((int)(location.Offset - _inFlightOffset), location.Length).CopyTo(bytes);
            return true;
        }
        if (end > bufferStart)
        {
            throw new StorageCorruptionException(string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.JournalCopyBufferedFrameLockedFailure, location.Lsn, location.Offset, _length));
        }
        return false;
    }

    // All *Medium methods require _mediumLock, never _syncRoot across I/O.
    private void DrainForReadMedium()
    {
        if (_offline is null)
        {
            WriteOutMedium();
        }
    }

    private void DrainMedium(bool durable, bool disposing = false)
    {
        WriteOutMedium(disposing);
        FlushMedium(durable, disposing);
    }

    private void FlushMedium(bool durable, bool disposing = false)
    {
        long target = _writtenLsn;
        // Only the medium owner advances this offset. Appenders can already
        // be extending _length in the replacement buffer during the flush.
        long written = _appendOffset;
        // An unsupported request on a plain stream is a capability error.
        // Losing the declared capability during a durable cycle is a force failure.
        try
        {
            FlushCore(durable);
        }
        catch (NotSupportedException) when (durable && !DurableWrites)
        {
            throw;
        }
        catch (Exception exception) when (!disposing || exception is not ObjectDisposedException)
        {
            lock (_syncRoot)
            {
                throw TakeOfflineLocked(durable ? "a durable flush of the journal" : "a write of the journal", exception);
            }
        }

        lock (_syncRoot)
        {
            _unflushed = false;
            if (durable)
            {
                Volatile.Write(ref _durableLsn, target);
                Volatile.Write(ref _durableLength, written);
            }
        }
    }

    private void WriteOutMedium(bool disposing = false)
    {
        bool more;
        do
        {
            lock (_syncRoot)
            {
                if (_buffered == 0 && _sealedBytes == 0) { return; }
                ThrowIfOfflineLocked();
                more = _sealedBytes != 0;
                if (more)
                {
                    (_inFlight, _inFlightLength, _inFlightOffset, _inFlightLsn) = _sealed!.Dequeue();
                    _sealedBytes -= _inFlightLength;
                }
                else
                {
                    if (_spareBuffer.Length < _buffer.Length && _buffer.Length <= _maximumBufferSize)
                    {
                        _spareBuffer = new byte[_buffer.Length];
                    }
                    _inFlight = _buffer;
                    _inFlightLength = _buffered;
                    _inFlightOffset = _length - _buffered;
                    _inFlightLsn = _lastLsn;
                    _buffer = _spareBuffer;
                    _spareBuffer = [];
                    _buffered = 0;
                }
            }
            WriteInFlightMedium(pooled: false, disposing);
        }
        while (more);
    }

    private void WriteInFlightMedium(bool pooled, bool disposing = false)
    {
        try
        {
            WriteFramesCore(_inFlight.AsSpan(0, _inFlightLength));
        }
        // Any medium exception can leave a partial frame, so even an unexpected provider
        // exception must fence subsequent writes before releasing the medium lock.
        // This includes full-disk and zero-byte write failures: a provider exception
        // does not prove the medium unchanged. SQL joint-migration space admission runs
        // before its intent save; it deliberately does not weaken this latch (#1447).
        catch (Exception exception) when (!disposing || exception is not ObjectDisposedException)
        {
            // Keep the detached bytes readable after a partial write. Latch before another
            // medium owner can acknowledge any later prefix; no retry writes behind a torn tail.
            lock (_syncRoot)
            {
                throw TakeOfflineLocked("a write of the journal", exception);
            }
        }

        lock (_syncRoot)
        {
            _unflushed = true;
            Volatile.Write(ref _writtenLsn, _inFlightLsn);
            if (pooled)
            {
                ArrayPool<byte>.Shared.Return(_inFlight);
                _inFlightPooled = false;
            }
            else
            {
                _spareBuffer = _inFlight.Length <= _maximumBufferSize ? _inFlight : [];
            }
            _inFlight = [];
            _inFlightLength = 0;
        }
    }

    /// <summary>
    /// Takes the journal offline with a failure of its own medium. Every such failure, a drain of
    /// the append buffer (#1252) or a flush of the medium, durable (#1243) or not, reports
    /// <see cref="StorageOfflineCause.JournalFlush"/>: getting the journal's records onto its file
    /// failed. <paramref name="what"/> keeps the exact operation in the message.
    /// </summary>
    /// <param name="what">What failed, for the message (for example "a write of the journal").</param>
    /// <param name="cause">The failure.</param>
    /// <returns>The exception the caller throws.</returns>
    private StorageOfflineException TakeOfflineLocked(string what, Exception cause)
    {
        var offline = StorageOfflineException.Create(StorageOfflineCause.JournalFlush, what, cause);
        SetOfflineLocked(offline);
        return offline;
    }

    private void ThrowIfOfflineLocked()
    {
        if (_offline is { } offline)
        {
            throw StorageOfflineException.Refusal(offline);
        }
    }

    // Requires the medium and append locks, with earlier buffered frames already written.
    private long PrepareDirectFrameLocked(
        long transactionSequence, JournalRecordType type, PageId pageId,
        ReadOnlySpan<byte> payload, ReadOnlySpan<long> words, out long offset, out int frameLength)
    {
        if (IsReadOnly) { throw new NotSupportedException(ErrorMessages.RecoveredViewReadOnly); }
        long lsn = _lastLsn + 1;
        offset = _length;
        frameLength = framePrefixSize + bodyHeaderSize + payload.Length + words.Length * sizeof(long) + sizeof(uint);
        _inFlight = ArrayPool<byte>.Shared.Rent(frameLength);
        _inFlightPooled = true;
        EncodeFrame(_inFlight.AsSpan(0, frameLength), lsn, transactionSequence, type, pageId, payload, words);
        _inFlightOffset = offset;
        _inFlightLength = frameLength;
        _inFlightLsn = lsn;
        Volatile.Write(ref _lastLsn, lsn);
        InvalidateRecovery();
        Volatile.Write(ref _length, _length + frameLength);
        if (_length - _redoOffset > _peakLength) { Volatile.Write(ref _peakLength, _length - _redoOffset); }
        return lsn;
    }

    /// <summary>
    /// Assigns the next LSN and encodes its frame in place in the append buffer. The caller
    /// has made room or paused appends for a checkpoint. This method performs no medium I/O. The payload is <paramref name="payload"/> followed by <paramref name="words"/>,
    /// little-endian. <paramref name="offset"/> receives the frame's logical position.
    /// </summary>
    private long BufferFrameLocked(
        long transactionSequence, JournalRecordType type, PageId pageId,
        ReadOnlySpan<byte> payload, ReadOnlySpan<long> words, out long offset, out int frameLength, StorageTransaction? commit = null)
    {
        if (IsReadOnly) { throw new NotSupportedException(ErrorMessages.RecoveredViewReadOnly); }
        long lsn = _lastLsn + 1;
        frameLength = framePrefixSize + bodyHeaderSize + payload.Length + words.Length * sizeof(long) + sizeof(uint);
        offset = _length;
        if (_buffer.Length - _buffered < frameLength && type == JournalRecordType.Checkpoint)
        {
            var next = new byte[Math.Max(frameLength, Math.Min(InitialBufferSize, _maximumBufferSize))];
            if (_buffered != 0)
            {
                (_sealed ??= new()).Enqueue((_buffer, _buffered, _length - _buffered, _lastLsn));
                _sealedBytes += _buffered;
                _buffered = 0;
            }
            _buffer = next;
        }
        else if (_buffer.Length - _buffered < frameLength)
        {
            int capacity = Math.Max(_buffer.Length, Math.Min(InitialBufferSize, _maximumBufferSize));
            while (capacity < _buffered + frameLength)
            {
                capacity = (int)Math.Min((long)capacity * 2, Math.Max(_maximumBufferSize, _buffered + frameLength));
            }
            var grown = new byte[capacity];
            _buffer.AsSpan(0, _buffered).CopyTo(grown);
            _buffer = grown;
        }
        EncodeFrame(_buffer.AsSpan(_buffered, frameLength), lsn, transactionSequence, type, pageId, payload, words);
        _buffered += frameLength;
        // A commit has no payload and always fits the minimum append buffer.
        if (commit is not null) { commit.CommitRecordLsn = lsn; }
        Volatile.Write(ref _lastLsn, lsn);
        InvalidateRecovery();
        Volatile.Write(ref _length, _length + frameLength);
        if (_length - _redoOffset > _peakLength) { Volatile.Write(ref _peakLength, _length - _redoOffset); }
        return lsn;
    }

    /// <summary>
    /// Encodes one frame into <paramref name="frame"/>, which is exactly the frame's length.
    /// </summary>
    private void EncodeFrame(
        Span<byte> frame,
        long lsn,
        long transactionSequence,
        JournalRecordType type,
        PageId pageId,
        ReadOnlySpan<byte> payload,
        ReadOnlySpan<long> words)
    {
        int bodyLength = frame.Length - framePrefixSize - sizeof(uint);
        BinaryPrimitives.WriteInt32LittleEndian(frame, bodyLength);
        // Old payloads can contain complete records with arbitrary LSNs.
        _frameNumber = _pieces.BeginFrame(_length);
        BinaryPrimitives.WriteUInt32LittleEndian(frame[sizeof(int)..], _frameNumber);

        var body = frame.Slice(framePrefixSize, bodyLength);
        body[0] = currentVersion;
        BinaryPrimitives.WriteInt64LittleEndian(body[1..], lsn);
        BinaryPrimitives.WriteInt64LittleEndian(body[9..], transactionSequence);
        body[17] = (byte)type;
        BinaryPrimitives.WriteInt64LittleEndian(body[18..], (long)pageId);
        payload.CopyTo(body[bodyHeaderSize..]);

        var tail = body[(bodyHeaderSize + payload.Length)..];
        for (int i = 0; i < words.Length; i++)
        {
            BinaryPrimitives.WriteInt64LittleEndian(tail[(i * sizeof(long))..], words[i]);
        }

        uint checksum = Crc32C.Compute(frame[..^sizeof(uint)]);
        BinaryPrimitives.WriteUInt32LittleEndian(frame[(framePrefixSize + bodyLength)..], checksum);
        _pieces.EndFrame(_length + frame.Length, checksum);
    }

    private IReadOnlyList<JournalRecord> ReadAllCore()
    {
        var records = new List<JournalRecord>();
        foreach (var record in ReadRecordsCore())
        {
            records.Add(record with { Payload = record.Payload.ToArray() });
        }
        return records;
    }

    private IEnumerable<JournalRecord> ReadRecordsCore()
    {
        long frameNumber = 0;
        long verifiedLength = 0;
        foreach (var frame in ReadFrames(reuseVerifiedPrefix: false))
        {
            var record = DecodeRecord(frame, ++frameNumber);
            verifiedLength += framePrefixSize + frame.Length + sizeof(uint);
            yield return record;
        }

        // Reached only when the scan ran to the end of the verified frames.
        _scannedLength = verifiedLength;
    }

    private static JournalRecord DecodeRecord(ReadOnlyMemory<byte> frame, long frameNumber)
    {
        var body = frame.Span;
        // ReadFrames already checked the body length and checksum. A verified frame of
        // another version is unsupported format, never a torn tail to stop quietly at.
        if (body[0] != currentVersion)
        {
            throw StorageFormatException.ForJournalFrame(frameNumber, body[0], currentVersion);
        }

        return StorageRecoveryJournal.DecodeRecord(frame);
    }

    internal void EnsureInitialized(CancellationToken cancellationToken = default,
        Action<JournalRecord>? firstRecord = null, StorageRecoveryBuffer? staged = null, long? redoOffset = null, bool checkpointSelected = true)
    {
        if (_initialized)
        {
            return;
        }

        lock (_mediumLock)
        lock (_syncRoot)
        {
            ThrowIfDisposed();
            if (_initialized)
            {
                return;
            }

            // Marked only once the scan completes: a scan refused for its format leaves the
            // journal uninitialized, so every later access refuses it the same way.
            long originalPosition = _stream.Position;
            try
            {
                _redoOffset = _pieces.Open(_handle, redoOffset, cancellationToken);
                if (!redoOffset.HasValue && _pieces.End > _redoOffset)
                {
                    // A standalone log has no data header. Its checkpoints
                    // publish on flush. Storage always supplies an offset.
                    using var scan = new FrameReader(_handle, _pieces, _redoOffset);
                    while (scan.TryRead(out var frame))
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        if (frame.Span[0] != currentVersion)
                        {
                            throw StorageFormatException.ForJournalFrame(scan.FrameNumber, scan.Version, currentVersion);
                        }
                        if ((JournalRecordType)frame.Span[17] == JournalRecordType.Checkpoint)
                        {
                            _redoOffset = scan.Position - frame.Length - framePrefixSize - sizeof(uint);
                        }
                    }
                }
            }
            finally { _stream.Seek(originalPosition, SeekOrigin.Begin); }
            _checkpointSelected = checkpointSelected;
            var analysis = ScanRecoveryAnalysis(cancellationToken, firstRecord, staged is null ? null : staged.Stage);
            _pieces.FinishScan(_redoOffset, _appendOffset);
            RedoNumber = _scannedLength == 0 ? 0 : _pieces.NumberAt(_redoOffset);
            _tailUnchecked = true;
            if (staged is not null) { staged.Analysis = analysis; }
            Volatile.Write(ref _lastLsn, analysis.LastLsn);
            Volatile.Write(ref _writtenLsn, analysis.LastLsn);
            Volatile.Write(ref _length, _appendOffset);
            if (_length - _redoOffset > _peakLength) { Volatile.Write(ref _peakLength, _length - _redoOffset); }
            _recoveryAnalysis = analysis;
            _initialized = true;
            // Reading existing bytes does not prove a durable flush occurred:
            // a reopened memory store or live OS cache may contain the same bytes.
            // Only a completed explicit durable flush advances DurableLsn.
        }
    }

    private void InvalidateRecovery()
    {
        _recoveryAnalysis = null;
        _recoveryReplayToken = null;
        _recoverySummary = null;
    }

    /// <summary>
    /// Gets the transaction identities in the journal up to the first torn or corrupt frame.
    /// </summary>
    /// <param name="cancellationToken">Cancels a scan between records and checkpoint entries.</param>
    /// <returns>An immutable snapshot of the verified journal, independent of the file header.</returns>
    /// <remarks>
    /// An unchanged recovered journal supplies its open-time snapshot. After an append, checkpoint
    /// or unrelated read, this method drains buffered writes and verifies the medium again without
    /// copying page payloads. An offline journal contributes only records present on the medium.
    /// </remarks>
    /// <exception cref="ObjectDisposedException">The journal was disposed.</exception>
    /// <exception cref="StorageOfflineException">Draining buffered appends failed.</exception>
    /// <exception cref="StorageFormatException">A verified frame has an unsupported version.</exception>
    /// <exception cref="OperationCanceledException">Cancellation was requested.</exception>
    public StorageJournalSummary GetRecoverySummary(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        EnsureInitialized(cancellationToken);
        lock (_mediumLock)
        lock (_syncRoot)
        {
            ThrowIfDisposed();
            cancellationToken.ThrowIfCancellationRequested();
            _recoveryReplayToken = null;
            if (_recoverySummary is { } summary) { return summary; }
        }

        // A live journal may no longer describe the open. Use the ordinary reader's drain,
        // locking and offline rules, retaining only identities from its borrowed frames.
        var sequences = new StorageRecoverySequences(_checkpointSelected);
        foreach (var record in ReadSequentialBorrowed())
        {
            cancellationToken.ThrowIfCancellationRequested();
            sequences.Observe(record, cancellationToken);
        }
        return new StorageJournalSummary(sequences.Seen, sequences.Committed, sequences.Maximum);
    }

    // Initialization classifies commits and plans pages while it verifies frames. Recovery consumes
    // the summary; a later analysis on a live journal drains and verifies it afresh.
    internal StorageRecoveryAnalysis ReadRecoveryAnalysis(CancellationToken cancellationToken, out object replayToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        EnsureInitialized(cancellationToken);
        try
        {
            lock (_mediumLock)
            {
                PauseAppends(allowOffline: true);
                try
                {
                    DrainForReadMedium();
                    var analysis = _recoveryAnalysis;
                    _recoveryAnalysis = null;
                    _recoveryReplayToken = null;
                    if (analysis is null)
                    {
                        _recoverySummary = null;
                        analysis = ScanRecoveryAnalysis(cancellationToken);
                    }
                    // Only the recovery replays that directly follow may reuse this scan's CRCs.
                    // The token retains no planning state and is consumed before enumeration.
                    _recoveryReplayToken = replayToken = new object();
                    return analysis;
                }
                finally
                {
                    ResumeAppends();
                }
            }
        }
        finally
        {
            RaiseOffline();
        }
    }

    // Startup may scan millions of frames but invoke this method only once: enter optimized
    // code immediately instead of waiting for the tiered JIT invocation threshold.
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private StorageRecoveryAnalysis ScanRecoveryAnalysis(CancellationToken cancellationToken,
        Action<JournalRecord>? firstRecord = null, StagePage? stage = null)
    {
        long originalPosition = _stream.Position;
        try
        {
            using var reader = new FrameReader(_handle, _pieces, _redoOffset);
            var analysis = StorageRecoveryJournal.Analyze(reader, cancellationToken, _checkpointSelected, firstRecord: firstRecord, stage: stage)
                ?? throw StorageFormatException.ForJournalFrame(reader.FrameNumber, reader.Version, currentVersion);
            _scannedLength = reader.Position - _redoOffset;
            if (!_initialized)
            {
                _appendOffset = reader.Position;
                _checkpointEnd = _beginEnd = _redoOffset + (_checkpointSelected ? reader.CheckpointLength : 0);
            }
            var sequences = analysis.Sequences;
            _recoverySummary = new StorageJournalSummary(sequences.Seen, sequences.Committed, sequences.Maximum);
            return analysis;
        }
        finally { _stream.Seek(originalPosition, SeekOrigin.Begin); }
    }

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
    }

    // The detached prefix stays readable in full until all its bytes have landed.
    private void WriteFramesCore(ReadOnlySpan<byte> frames)
    {
        if (_tailUnchecked)
        {
            bool cut = _pieces.CutTail(_handle, DurableWrites);
            // A crash can leave the slot durable but its publication
            // witness unwritten. Re-arm it before reusing any older bytes.
            if (_redoOffset >= StorageJournalPieces.Capacity)
            {
                _pieces.Publish(_handle, _redoOffset);
                // A process crash can leave a visible but unforced witness.
                _publicationPending = true;
            }
            if (cut && DurableWrites) { FlushCore(forceDurable: true); }
            _tailUnchecked = false;
        }
        if (_publicationPending && _pieces.WillReuse(_inFlightOffset, frames.Length)) { FlushCore(DurableWrites); }
        _pieces.Write(_handle, _syncRoot, _inFlightOffset, frames, DurableWrites);
        _appendOffset = _inFlightOffset + frames.Length;
        _wroteFrames = true;
    }

    /// <summary>
    /// Flushes the journal bytes the medium was given: to the operating system when
    /// <paramref name="forceDurable"/> is false (a medium that buffers nothing in user space does
    /// nothing), and to durable storage when it is true.
    /// </summary>
    /// <param name="forceDurable">True when durable (power-safe) flush semantics are required.</param>
    private void FlushCore(bool forceDurable)
    {
        _handle.Flush(durable: forceDurable);
        if (forceDurable || !DurableWrites) { _publicationPending = false; }
        if (forceDurable)
        {
            // The journal-flushes-per-second counter: completed durable flushes only, on a path
            // that just waited on the device.
            StorageEventSource.Log.CountJournalFlush();
        }
    }

    /// <summary>
    /// Reads all verifiable frame bodies from the medium in append order, stopping at the first
    /// frame whose length, number, or checksum does not verify.
    /// </summary>
    /// <returns>The frame bodies (excluding prefix and checksum).</returns>
    /// <remarks>
    /// The scan borrows a pooled buffer and yields slices valid until the next MoveNext or
    /// disposal. It reads the medium in <see cref="readChunkSize"/> chunks, one positional read each,
    /// and cuts the frames out of the chunk; a frame larger than a chunk is read whole. It used to
    /// make three reads per frame (prefix, body, checksum), which cost nothing beside two 8 KiB
    /// page images per touched page but dominated recovery once a commit journals a few dozen
    /// bytes per page (#1253): about 470,000 small frames took 37 s to reopen from a file, three
    /// passes of three system calls each.
    /// </remarks>
    private IEnumerable<ReadOnlyMemory<byte>> ReadFrames(bool reuseVerifiedPrefix)
    {
        long originalPosition = _stream.Position;
        try
        {
            foreach (var frame in StorageRecoveryJournal.ReadFrames(_handle, _pieces, _redoOffset, reuseVerifiedPrefix ? _scannedLength : null))
            {
                yield return frame;
            }
        }
        finally { _stream.Seek(originalPosition, SeekOrigin.Begin); }
    }

    /// <summary>
    /// Reads <paramref name="destination"/>'s length of bytes the medium holds at
    /// <paramref name="offset"/> (a logical frame position), under the medium lock: how a
    /// spilled pre-image is read back (#1253).
    /// </summary>
    /// <param name="offset">The offset of the first byte.</param>
    /// <param name="destination">The bytes to fill.</param>
    /// <exception cref="StorageCorruptionException">The medium ends before the range does.</exception>
    private void ReadAtCore(long offset, Span<byte> destination)
    {
        int total = 0;
        while (total < destination.Length)
        {
            int read = _pieces.Read(_handle, destination[total..], offset + total);
            if (read <= 0)
            {
                throw new StorageCorruptionException(
                    string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.StorageJournalReadAtCoreFailure, _handle.Length, destination.Length, offset));
            }

            total += read;
        }
    }

    /// <summary>
    /// Releases the medium, unless the journal was asked to leave it open.
    /// </summary>
    private void DisposeCore()
    {
        if (!_leaveOpen)
        {
            _stream.Dispose();
        }
    }

    private sealed class DebugView
    {
        private readonly global::Assimalign.Cohesion.Database.Storage.StorageJournal _target;

        public DebugView(global::Assimalign.Cohesion.Database.Storage.StorageJournal value)
        {
            _target = value;
        }

        public bool IsOffline => _target.IsOffline;
    }
}
