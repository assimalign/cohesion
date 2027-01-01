using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Threading;

namespace Assimalign.Cohesion.Database.Storage;

using Assimalign.Cohesion.Database.Storage.Internal;

/// <summary>
/// A storage-level transaction scope: the unit of atomicity and durability for
/// record mutations against a storage file.
/// </summary>
/// <remarks>
/// <para>
/// Mutations made through a transaction are staged in the buffer pool and protected
/// by the write-ahead log: the first modification of a page since the last checkpoint
/// journals its full image, and <see cref="Commit()"/> journals the bytes each page changed
/// (a page delta) followed by a commit record (storage format 5). Durable storage
/// modes flush that record before the call returns; non-durable mode makes no persistence
/// promise. Data pages are <i>not</i> forced to disk at commit — recovery replays committed
/// changes from the journal (no-force), and uncommitted changes that reached disk early are
/// overwritten by the page's full image and the committed changes after it (steal).
/// </para>
/// <para>
/// Pages modified by an active transaction are write-locked to that transaction
/// until it completes; a second transaction touching the same page fails rather
/// than waits. Fine-grained (record-level) concurrency control is the transaction
/// layer's responsibility (<c>Database.Transactions</c>), built above this scope.
/// </para>
/// <para>
/// The transaction holds the pre-image of every page it touches: rollback restores it in
/// memory, and commit encodes each page's changes as the byte runs that differ from it.
/// The storage lends each transaction buffers for page copies until it ends. Short journal
/// images, including new allocations, and pages past the copy allowance use compact byte
/// runs. Past the pre-image budget the transaction keeps only the location of a full page
/// image in the journal and reads it back for commit or rollback.
/// </para>
/// <para>
/// A rollback restores pages in place, and no reader sees a page half restored (#1371). A record
/// read holds only a pin and confirms its private copy against the frame's sequence; both forward
/// writes and rollback advance it. Rollback copies a privately restored image over the live page
/// in one pass. A structure whose readers read its pages without a
/// page write lock (a B-tree) changes them through the overloads that take its
/// <see cref="StoragePageLatch"/>, and the rollback restores those pages, after every other page,
/// while it holds each such latch exclusively, so those readers see the structure whole.
/// </para>
/// <para>
/// Disposing an active transaction rolls it back. The type is sealed and created only by its
/// <see cref="Storage"/> (<see cref="Storage.BeginTransaction()"/>): every record and page
/// operation of a statement calls through it. Serialize operations on a single transaction.
/// </para>
/// </remarks>
[global::System.Diagnostics.DebuggerDisplay("StorageTransaction")]
[global::System.Diagnostics.DebuggerTypeProxy(typeof(global::Assimalign.Cohesion.Database.Storage.StorageTransaction.DebugView))]
public sealed class StorageTransaction : IDisposable
{
    private readonly Storage _owner;
    private Dictionary<long, StoragePreImage>? _preImages;
    private List<StoragePageLatch>? _latches;
    private HashSet<long>? _latchedPages;
    private Dictionary<long, ulong>? _pendingFrees;
    private long _imageBytes;
    private long _budget;
    private int _spilledPreImages;
    private const int active = 0;
    private const int completing = 1;
    private const int completed = 2;
    private int _state;

    internal StorageTransaction(Storage owner, long sequence)
    {
        _owner = owner;
        Sequence = sequence;
    }

    /// <summary>
    /// Gets the storage-level transaction sequence. Sequences are monotonic within
    /// a storage instance and identify the transaction in the journal.
    /// </summary>
    public long Sequence { get; }

    /// <summary>Gets the storage instance that alone may use and complete this bracket.</summary>
    internal Storage Owner => _owner;

    /// <summary>
    /// Gets a value indicating whether the transaction is still active (neither
    /// committed nor rolled back).
    /// </summary>
    public bool IsActive => Volatile.Read(ref _state) != completed;

    /// <summary>
    /// Gets the pages this transaction has touched, each with the pre-image captured before its
    /// first change.
    /// </summary>
    internal IReadOnlyDictionary<long, StoragePreImage> PreImages
        => _preImages is { } images ? images : ReadOnlyDictionary<long, StoragePreImage>.Empty;

    private Dictionary<long, StoragePreImage> WritableImages => _preImages ??= new();

    /// <summary>
    /// Gets the bytes of the retained arrays and the entire pre-image table on 64-bit .NET,
    /// including spilled locations and spare slots.
    /// </summary>
    internal long PreImageBytes => _imageBytes + TableBytes;

    /// <summary>
    /// Gets the number of pre-images this transaction spilled to the journal.
    /// </summary>
    internal int SpilledPreImages => _spilledPreImages;

    /// <summary>
    /// Gets or sets the LSN of the transaction's commit record once it is appended; zero before.
    /// </summary>
    internal long CommitRecordLsn { get; set; }

    /// <summary>
    /// Returns true when the transaction has already captured the page's pre-image.
    /// </summary>
    internal bool HasTouched(long pageId) => _preImages?.ContainsKey(pageId) == true;

    // Measured on 64-bit .NET (#1282). Each slot holds a dictionary entry
    // (56 bytes) and its bucket (4). Two array headers and alignment cost 52
    // bytes for the odd capacities here. Count growth once, including spare slots.
    private long TableBytes
    {
        get
        {
            int capacity = _preImages?.EnsureCapacity(0) ?? 0;
            return capacity == 0 ? 0 : 52L + 60L * capacity;
        }
    }

    private static long ArrayBytes(int length) => (24L + length + 7) & ~7L;

    // Shrinking the pool cannot take away the space reserved for compact images
    // alongside copies this bracket has already borrowed.
    internal long ReserveBudget(long budget) => _budget = Math.Max(_budget, budget);

    internal bool ShouldSpill(int length, long budget)
    {
        // Reserve an eighth for the table so a bracket can keep spilling after
        // the arrays fill their share. Once the table itself outgrows the budget,
        // keep only locations. Spilling a location would still need a location.
        var images = WritableImages;
        if (images.Count == images.EnsureCapacity(0))
        {
            // Grow geometrically as Add would, before deciding if the array fits.
            images.EnsureCapacity(Math.Max(1, images.Count * 2));
        }

        return _imageBytes + ArrayBytes(length) > budget - Math.Max(TableBytes, budget / 8);
    }

    internal void RecordPreImage(
        long pageId, byte[] bytes, long baseLsn, ulong? allocationOwnerId, bool isCopy)
    {
        WritableImages.Add(pageId, new StoragePreImage(bytes, baseLsn, allocationOwnerId, isCopy));
        _imageBytes += ArrayBytes(bytes.Length);
    }

    // Only EndBracket calls this, under the same lock as every loan. Drop all
    // references before the next bracket can take any of these buffers.
    internal void ReleasePreImages(Stack<byte[]> buffers)
    {
        if (_preImages is null) { return; }
        foreach (var pair in _preImages)
        {
            if (buffers.Count >= Storage.PreImageBufferLimit) { break; }
            if (pair.Value.Copy is { } copy) { buffers.Push(copy); }
        }
        _preImages.Clear();
        _imageBytes = 0;
    }

    internal void RecordSpilledPreImage(long pageId, StorageJournalLocation location, ulong? allocationOwnerId)
    {
        WritableImages.Add(pageId, new StoragePreImage(location, allocationOwnerId));
        _spilledPreImages++;
    }

    /// <summary>
    /// Gets the latches of the latched structures whose pages this transaction changed
    /// (<see cref="StoragePageLatch"/>), each once, in the order they were enlisted.
    /// </summary>
    internal IReadOnlyList<StoragePageLatch> Latches => (IReadOnlyList<StoragePageLatch>?)_latches ?? [];

    /// <summary>
    /// Enlists the latch of a structure whose page the transaction is about to change; a latch
    /// already enlisted is kept once. A transaction changes the pages of a few structures (a
    /// statement's indexes), so the lookup is a scan.
    /// </summary>
    internal void EnlistLatch(StoragePageLatch latch)
    {
        var latches = _latches ??= new List<StoragePageLatch>(2);

        foreach (var enlisted in latches)
        {
            if (ReferenceEquals(enlisted, latch))
            {
                return;
            }
        }

        latches.Add(latch);
    }

    /// <summary>
    /// Records that a page belongs to a latched structure: it was changed through an overload that
    /// takes the structure's latch, so the rollback restores it while it holds the enlisted latches,
    /// and every other page before it takes them.
    /// </summary>
    internal void MarkLatchedPage(long pageId) => (_latchedPages ??= new HashSet<long>()).Add(pageId);

    /// <summary>
    /// Returns true when the page was changed through an overload that takes a latch
    /// (<see cref="MarkLatchedPage"/>).
    /// </summary>
    internal bool IsLatchedPage(long pageId) => _latchedPages is { } pages && pages.Contains(pageId);

    /// <summary>
    /// Takes every enlisted latch exclusively for a rollback's restore, in the order the latches
    /// were created (<see cref="StoragePageLatch.Order"/>), so two rollbacks never hold one latch
    /// each while waiting for the other's. A latch the current thread already holds exclusively
    /// is left as it is: that hold already excludes the structure's readers.
    /// </summary>
    /// <returns>The latches this call took, for <see cref="ExitLatches"/>; null when it took none.</returns>
    internal List<StoragePageLatch>? EnterLatchesForRestore()
    {
        if (_latches is not { Count: > 0 } latches)
        {
            return null;
        }

        var ordered = latches.ToArray();
        Array.Sort(ordered, static (left, right) => left.Order.CompareTo(right.Order));
        var entered = new List<StoragePageLatch>(ordered.Length);

        try
        {
            foreach (var latch in ordered)
            {
                if (latch.IsWriteHeld)
                {
                    continue;
                }

                latch.EnterWrite();
                entered.Add(latch);
            }
        }
        catch
        {
            ExitLatches(entered);
            throw;
        }

        return entered;
    }

    /// <summary>
    /// Releases the latches <see cref="EnterLatchesForRestore"/> took, in the reverse order.
    /// </summary>
    internal static void ExitLatches(List<StoragePageLatch>? latches)
    {
        if (latches is null)
        {
            return;
        }

        for (int index = latches.Count - 1; index >= 0; index--)
        {
            latches[index].ExitWrite();
        }
    }

    /// <summary>
    /// Gets the pages this transaction has released, keyed by page id, with the owner
    /// chain each one belonged to. The free-space map and owner directory are updated
    /// from this set at commit — never before — so a rollback restores the chain untouched.
    /// </summary>
    internal IReadOnlyDictionary<long, ulong>? PendingFrees => _pendingFrees;

    /// <summary>
    /// Registers a page release to apply when the transaction commits. A page released
    /// again is registered once: deleting a page's last record and then releasing its
    /// whole chain in the same transaction releases it twice, and a second free at commit
    /// could put it back on the free list after another allocation took it, handing one
    /// page to two owners.
    /// </summary>
    internal void RegisterPendingFree(long pageId, ulong ownerId)
        => (_pendingFrees ??= new Dictionary<long, ulong>()).TryAdd(pageId, ownerId);

    /// <summary>
    /// Retires the transaction with its write locks, before any page can be reused.
    /// A failed rollback record append cannot cause <see cref="Dispose"/> to repeat
    /// the restore over a later allocation.
    /// </summary>
    internal void MarkCompleted() => Volatile.Write(ref _state, completed);

    /// <summary>
    /// Commits the transaction: journals the changed bytes of every modified page and a
    /// commit record, then applies the owning storage's durability policy. Durable
    /// modes return only after the journal is durable up to that commit record.
    /// </summary>
    /// <exception cref="StorageTransactionException">The transaction is not active.</exception>
    public void Commit() => Commit(awaitDurability: true);

    /// <summary>
    /// Appends the transaction's page changes and commit record, optionally waiting
    /// for confirmation before releasing its page write locks.
    /// </summary>
    /// <param name="awaitDurability">True to confirm inline as in <see cref="Commit()"/>, false to defer confirmation.</param>
    /// <remarks>
    /// A deferred commit ends the bracket and releases its locks. Recovery replays it
    /// if its commit record survives. Before acknowledging the write, the caller must
    /// confirm through this record, either with <see cref="ConfirmCommit"/> or as
    /// part of another operation such as an outer logical commit. The write-ahead
    /// rule still protects stolen pages.
    /// Once the commit record is appended, any failure takes the storage offline
    /// and ends the bracket committed. Recovery decides whether the commit survived.
    /// </remarks>
    /// <exception cref="StorageTransactionException">The transaction is not active.</exception>
    /// <exception cref="NotSupportedException">An inline commit requested a durable flush on a journal that cannot provide one.</exception>
    /// <exception cref="StorageOfflineException">
    /// The storage is offline. Any failure after appending the commit record sets
    /// <see cref="StorageOfflineException.CommitRecordWritten"/>.
    /// </exception>
    public void Commit(bool awaitDurability)
    {
        BeginCompletion();
        try { _owner.CommitTransaction(this, awaitDurability); }
        finally
        {
            // A refused commit or a failure before the commit record leaves
            // the bracket and all of its pre-images available for rollback.
            if (IsActive) { Volatile.Write(ref _state, active); }
        }
    }

    /// <summary>
    /// Waits for this transaction's commit record under the storage's durability policy.
    /// </summary>
    /// <remarks>
    /// After <see cref="Commit(bool)"/> returns, any thread may confirm the record
    /// repeatedly, including after this transaction's <see cref="Dispose"/>. Each call reads
    /// <see cref="Storage.CommitDurability"/> once at entry. Under
    /// <see cref="StorageCommitDurability.None"/> it drains the record to the journal
    /// file without a durable flush. An already durable record needs no I/O even if
    /// the storage has since gone offline.
    /// </remarks>
    /// <exception cref="StorageTransactionException">The transaction is still active or was rolled back.</exception>
    /// <exception cref="StorageOfflineException">
    /// Confirmation failed. As with any failure after the commit record was appended,
    /// the storage is offline and <see cref="StorageOfflineException.CommitRecordWritten"/>
    /// is true. Recovery determines whether the commit survived.
    /// </exception>
    public void ConfirmCommit()
    {
        if (IsActive || CommitRecordLsn == 0)
        {
            throw new StorageTransactionException(string.Format(System.Globalization.CultureInfo.CurrentCulture,
                ErrorMessages.CommitRecordMissing, Sequence));
        }
        _owner.ConfirmCommit(this);
    }

    /// <summary>
    /// Rolls the transaction back: restores every modified page to its pre-image
    /// in the buffer pool and journals a rollback record.
    /// </summary>
    /// <remarks>
    /// The pages of latched structures (<see cref="StoragePageLatch"/>) are restored last, while
    /// the rollback holds each of their latches exclusively, so it waits for those structures'
    /// readers; every other page is restored first, with no latch held. A thread that holds one of
    /// those latches shared must release it before it rolls back.
    /// </remarks>
    /// <exception cref="StorageTransactionException">The transaction is not active.</exception>
    /// <exception cref="StorageOfflineException">
    /// The pages could not be restored, or the rollback record could not be appended: the storage is
    /// offline. The transaction has ended.
    /// </exception>
    public void Rollback()
    {
        BeginCompletion();
        try { _owner.RollbackTransaction(this); }
        finally
        {
            if (IsActive) { Volatile.Write(ref _state, active); }
        }
    }

    /// <summary>
    /// Rolls the transaction back if it is still active; otherwise does nothing.
    /// </summary>
    /// <exception cref="StorageOfflineException">The rollback failed, as <see cref="Rollback"/> describes.</exception>
    public void Dispose()
    {
        if (IsActive)
        {
            Rollback();
        }
    }

    // A second completion must never return buffers while the first reads them.
    private void BeginCompletion()
    {
        int state = Interlocked.CompareExchange(ref _state, completing, active);
        if (state == completing)
        {
            throw new StorageTransactionException(string.Format(
                System.Globalization.CultureInfo.CurrentCulture,
                ErrorMessages.StorageTransactionCompleting, Sequence));
        }
        if (state == completed)
        {
            throw new StorageTransactionException(string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.StorageValidateTransactionFailure, Sequence));
        }
    }

    private sealed class DebugView
    {
        private readonly global::Assimalign.Cohesion.Database.Storage.StorageTransaction _target;

        public DebugView(global::Assimalign.Cohesion.Database.Storage.StorageTransaction value)
        {
            _target = value;
        }

        public long Sequence => _target.Sequence;
        public bool IsActive => _target.IsActive;
    }
}

