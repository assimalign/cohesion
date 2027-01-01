using System;
using System.Buffers;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Transactions;

using Assimalign.Cohesion.Database.Indexing.Internal;

using Separator = Assimalign.Cohesion.Database.Indexing.Internal.BTreeEntryOrder.Separator;

namespace Assimalign.Cohesion.Database.Indexing;

/// <summary>
/// The B+Tree index: sorted-directory nodes on <see cref="PageType.Index"/> pages,
/// MVCC-stamped leaf entries, and page mutations that ride the owning transaction's
/// write-ahead scope (a crash mid-split recovers the tree its committed brackets left:
/// recovery rebuilds every page from its full page image and the committed deltas after
/// it, and never applies an uncommitted bracket's changes).
/// </summary>
/// <remarks>
/// <para>
/// A single index over an object's entries: ordered key → entry-reference mappings. Index
/// mutations ride the owning transaction — they are stamped with the writing transaction's
/// sequence and become visible under the same MVCC rules as the data they reference. Values
/// include a reference supplied by the caller and an optional payload. The reference can
/// name a record location or a row number shared by every version of the row.
/// </para>
/// <para>
/// An entry is identified by its key, entry reference, writer stamp and step, and
/// that identity is unique: inserting an identity that is already present is a defect
/// in the caller and fails with <see cref="IndexException"/>. Any operation fails with
/// <see cref="IndexCorruptionException"/> (<c>CK06102</c>) when it reaches a damaged
/// index page.
/// </para>
/// <para>
/// The type is sealed, and only a <see cref="BTreeIndexManager"/> creates one: it is the one
/// index structure the engine ships, and every call on it is direct.
/// </para>
/// <para>
/// Concurrency model (MVP): a tree-level reader/writer latch serializes structural
/// access — writers are exclusive, cursors copy bounded batches under the read
/// latch and resume by entry identity. The caller locks a row number before changing
/// the row. Inserts and deletes on unique trees also acquire the key lock.
/// Deletes stamp entries. Pruning unlinks empty leaves under the exclusive latch.
/// Readers resume from a copied entry or separator, never a saved leaf page id.
/// </para>
/// <para>
/// The latch is a <see cref="StoragePageLatch"/>, and every page write goes through the storage
/// overloads that take it, so a storage transaction that changed the tree restores its pages
/// under the latch when it rolls back (#1371). No reader can see a partial restore.
/// </para>
/// <para>
/// Entry order (#1194): keys repeat — secondary indexes repeat a value per row, and
/// every MVCC version adds an entry — so entries are ordered by their identity
/// <c>(key, entry reference, writer, step)</c> (<see cref="BTreeEntryOrder"/>), which is
/// unique, and separators carry as much of that identity as they need to separate
/// their neighbours. A full identity locates one leaf. A live or snapshot read starts
/// after the key or reference and walks back until it finds a match or leaves the run.
/// </para>
/// </remarks>
[global::System.Diagnostics.DebuggerDisplay("BTreeIndex")]
[global::System.Diagnostics.DebuggerTypeProxy(typeof(global::Assimalign.Cohesion.Database.Indexing.BTreeIndex.DebugView))]
public sealed partial class BTreeIndex
{
    private const int measureStride = 17;

    // Optional test observer of physical entry-directory reads. The ordinary path neither
    // counts work nor performs a process-wide atomic operation (#1285, #1194).
    internal static Action? EntryAccessed { get; set; }
    internal static Action? DescentStarted { get; set; }

    /// <summary>
    /// The maximum encoded key length accepted by a B+Tree, in bytes (1,024).
    /// </summary>
    /// <remarks>
    /// The limit includes all encoded components, NULL markers and collation transforms.
    /// The reference, writer and step are stored separately and do not count
    /// toward it. Keys exactly this long are accepted. The bound ensures a fresh node
    /// holds several entries, as required for splitting. Models can validate write keys
    /// against this limit before beginning a storage mutation.
    /// </remarks>
    public const int MaxKeyLength = 1024;

    /// <summary>
    /// Gets the largest payload that can accompany a key of the supplied length.
    /// </summary>
    /// <param name="keyLength">The encoded key length in bytes.</param>
    /// <returns>The maximum payload length in bytes.</returns>
    /// <exception cref="ArgumentOutOfRangeException">The length is negative or exceeds <see cref="MaxKeyLength"/>.</exception>
    public static int MaxPayloadLength(int keyLength)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(keyLength);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(keyLength, MaxKeyLength);
        return BTreeNode.MaxPayloadLength(keyLength);
    }

    private readonly Storage.Storage _storage;
    private readonly Func<TransactionContext, StorageTransaction> _transactionSource;
    private readonly LockManager? _lockManager;
    private readonly ulong _objectId;
    private readonly StoragePageLatch _latch;
    private readonly long _rootPageId;
    private readonly Func<TransactionSequence>? _pruneBound;
    private readonly BTreePruneQueue? _pruneQueue;
    private readonly TransactionSequence? _creator; // Null for an index of an earlier run: every snapshot is younger.
    private Separator? _nextPruneBoundary;

    internal BTreeIndex(
        Storage.Storage storage,
        Func<TransactionContext, StorageTransaction> transactionSource,
        LockManager? lockManager,
        ulong objectId,
        IndexDefinition definition,
        long rootPageId,
        Func<TransactionSequence>? pruneBound = null,
        StoragePageLatch? structureLatch = null,
        BTreePruneQueue? pruneQueue = null,
        TransactionSequence? creator = null)
    {
        _storage = storage;
        _transactionSource = transactionSource;
        _lockManager = lockManager;
        _objectId = objectId;
        Name = definition.Name;
        IsUnique = definition.IsUnique;
        _rootPageId = rootPageId;
        _latch = structureLatch ?? BTreeLatches.Get(storage, rootPageId);
        _pruneBound = pruneBound;
        _pruneQueue = pruneQueue;
        _creator = creator;
    }

    /// <summary>
    /// Gets the name of the index, unique within its owning object.
    /// </summary>
    public string Name { get; }

    /// <summary>
    /// Gets the physical structure backing the index.
    /// </summary>
    public IndexKind Kind => IndexKind.BTree;

    /// <summary>
    /// Gets a value indicating whether the index enforces key uniqueness.
    /// </summary>
    public bool IsUnique { get; }

    /// <summary>
    /// Gets the root page. It never moves: a root split relocates the root's contents
    /// to a new child and rewrites the root page in place, so the id a catalog
    /// registered when the tree was created stays valid — through a rollback of the
    /// split (the root page reverts to the bracket's in-memory pre-image) and through a crash
    /// between the split and the catalog's next persistence point.
    /// </summary>
    internal long RootPageId => _rootPageId;

    /// <summary>
    /// Gets the tree latch: the storage page latch every reader holds shared and every writer, and
    /// a rolling-back storage transaction that changed the tree, hold exclusively.
    /// </summary>
    internal StoragePageLatch Latch => _latch;

    /// <summary>
    /// Allocates the root leaf of a new tree inside the given storage transaction.
    /// </summary>
    internal static long CreateRoot(Storage.Storage storage, StorageTransaction transaction, ulong objectId)
    {
        using var handle = storage.AllocatePageForWrite(transaction, PageType.Index, objectId);
        BTreeNode.Initialize(handle.Page.AsBodySpan(), BTreeNode.LeafKind);
        handle.MarkDirty();
        return (long)handle.Id;
    }

    /// <summary>
    /// Verifies that the registered root page of an existing tree is a node of this
    /// engine's page format — the attach-time check, PostgreSQL's metapage
    /// <c>btm_magic</c>/<c>btm_version</c> test (<c>nbtpage.c</c> <c>_bt_getmeta</c>)
    /// moved onto the root page, which never moves. A tree is written by one engine
    /// from its root down, so the root's format is the tree's.
    /// </summary>
    /// <exception cref="IndexFormatException">The root page is not a node of this format.</exception>
    internal static void EnsureFormat(Storage.Storage storage, BTreeIndexRegistration registration)
    {
        var latch = BTreeLatches.Get(storage, registration.RootPageId);
        latch.EnterRead();
        try
        {
            int found;

            using (var handle = storage.PageManager.GetPage((PageId)registration.RootPageId))
            {
                found = handle.Page.Type == PageType.Index
                    ? BTreeNode.ReadFormatVersion(handle.Page.AsBodySpan())
                    : 0;

                if (found == BTreeNode.FormatVersion)
                {
                    if (BTreeNode.IsCurrentFormat(handle.Page.AsBodySpan()))
                    {
                        return;
                    }

                    // The current stamp over a body that is no node of this format (its
                    // kind byte is neither leaf nor internal) is damage, not a format.
                    found = 0;
                }
            }

            IndexEventSource.Log.IndexFormatRefused(storage, registration, found);
            throw new IndexFormatException(registration.Definition.Name, registration.ObjectId, registration.RootPageId, found);
        }
        finally { latch.ExitRead(); }
    }

    /// <summary>
    /// Inserts a key → entry-reference mapping.
    /// </summary>
    /// <param name="transaction">The transaction the mutation belongs to.</param>
    /// <param name="key">The key to insert.</param>
    /// <param name="entryReference">The opaque entry reference the key maps to.</param>
    /// <param name="cancellationToken">Cancellation token for the operation.</param>
    /// <returns>A task representing the insert.</returns>
    /// <exception cref="IndexUniqueViolationException">
    /// The index is unique and the key already maps to a live entry in the latest
    /// state (not only in the transaction's snapshot).
    /// </exception>
    /// <exception cref="IndexException">
    /// The key exceeds the maximum key length, or an entry with the same key, entry
    /// reference, writer and step already exists (a defect: entry identities are unique).
    /// </exception>
    public ValueTask InsertAsync(TransactionContext transaction, IndexKey key, ulong entryReference, CancellationToken cancellationToken = default)
        => InsertAsync(transaction, key, entryReference, ReadOnlyMemory<byte>.Empty, cancellationToken);

    /// <summary>Inserts a mapping with an opaque leaf payload, excluded from entry identity and uniqueness.</summary>
    /// <param name="transaction">The transaction the mutation belongs to.</param>
    /// <param name="key">The key to insert.</param>
    /// <param name="entryReference">The opaque entry reference.</param>
    /// <param name="payload">Payload bytes copied during this call; at most <see cref="MaxPayloadLength"/>.</param>
    /// <param name="cancellationToken">Cancellation token for the operation.</param>
    /// <returns>A task representing the insert.</returns>
    /// <exception cref="ArgumentNullException">The transaction is null.</exception>
    /// <exception cref="IndexException">The key or payload is too large, or the identity already exists.</exception>
    /// <exception cref="IndexUniqueViolationException">The unique key already has a live entry.</exception>
    /// <exception cref="OperationCanceledException">The operation is canceled.</exception>
    public ValueTask InsertAsync(TransactionContext transaction, IndexKey key, ulong entryReference, ReadOnlyMemory<byte> payload,
        CancellationToken cancellationToken = default)
        => InsertAsync(transaction, key, entryReference, payload, heldSnapshot: null, cancellationToken);

    /// <summary>
    /// Inserts a step-zero mapping for a transaction that keeps a fixed snapshot.
    /// </summary>
    /// <param name="transaction">The transaction the mutation belongs to.</param>
    /// <param name="key">The key to insert.</param>
    /// <param name="entryReference">The opaque entry reference.</param>
    /// <param name="payload">Payload bytes copied during this call; at most <see cref="MaxPayloadLength"/>.</param>
    /// <param name="heldSnapshot">The snapshot that later reads of the transaction use too, or null if they take a newer one or there are none.</param>
    /// <param name="cancellationToken">Cancellation token for the operation.</param>
    /// <returns>A task representing the insert.</returns>
    /// <exception cref="ArgumentNullException">The transaction is null.</exception>
    /// <exception cref="IndexException">The key or payload is too large, or the identity already exists.</exception>
    /// <exception cref="IndexUniqueViolationException">
    /// The unique key already has a live entry, or <paramref name="heldSnapshot"/> shows an entry that another
    /// transaction has deleted (<see cref="IndexUniqueViolationException.Deleter"/> names it).
    /// </exception>
    /// <exception cref="OperationCanceledException">The operation is canceled.</exception>
    public ValueTask InsertAsync(TransactionContext transaction, IndexKey key, ulong entryReference, ReadOnlyMemory<byte> payload,
        TransactionSnapshot? heldSnapshot, CancellationToken cancellationToken = default)
        => InsertAsync(transaction, key, entryReference, 0, payload, heldSnapshot, cancellationToken);

    /// <summary>
    /// Inserts a row version, optionally protecting a fixed snapshot.
    /// </summary>
    /// <remarks>
    /// Another transaction may have deleted the key's entry and committed after
    /// <paramref name="heldSnapshot"/> was taken. The key is then free in the latest state, but the
    /// snapshot still shows the old entry, and the inserting transaction would read two entries of
    /// one unique key. The insert is a write conflict instead.
    /// </remarks>
    /// <param name="transaction">The transaction the mutation belongs to.</param>
    /// <param name="key">The key to insert.</param>
    /// <param name="entryReference">The opaque entry reference.</param>
    /// <param name="step">The step of the row version creating this entry.</param>
    /// <param name="payload">Payload bytes copied during this call; at most <see cref="MaxPayloadLength"/>.</param>
    /// <param name="heldSnapshot">The snapshot that later reads of the transaction use too, or null if they take a newer one or there are none.</param>
    /// <param name="cancellationToken">Cancellation token for the operation.</param>
    /// <returns>A task representing the insert.</returns>
    /// <exception cref="ArgumentNullException">The transaction is null.</exception>
    /// <exception cref="IndexException">The key or payload is too large, or the identity already exists.</exception>
    /// <exception cref="IndexUniqueViolationException">
    /// The unique key already has a live entry, or <paramref name="heldSnapshot"/> shows an entry that another
    /// transaction has deleted (<see cref="IndexUniqueViolationException.Deleter"/> names it).
    /// </exception>
    /// <exception cref="OperationCanceledException">The operation is canceled.</exception>
    public async ValueTask InsertAsync(TransactionContext transaction, IndexKey key, ulong entryReference, uint step,
        ReadOnlyMemory<byte> payload,
        TransactionSnapshot? heldSnapshot = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(transaction);
        ValidateEntry(key.Length, payload.Length);

        // Unique keys arbitrate concurrent writers through the lock manager before
        // touching the tree: the winner proceeds, others block or deadlock-abort.
        // (IndexKey.Hash is the published lock identity, so writers that must not
        // wait here — statements inside an apply gate — pre-acquire the same
        // resource in their lock phase and re-enter for free.)
        if (IsUnique && _lockManager is not null)
        {
            await _lockManager.AcquireAsync(
                transaction.Sequence,
                LockResource.Entry(_objectId, key.Hash()),
                LockMode.Exclusive,
                cancellationToken).ConfigureAwait(false);
        }

        cancellationToken.ThrowIfCancellationRequested();
        var storageTransaction = _transactionSource(transaction);
        var pruneBound = IsUnique ? _pruneBound?.Invoke() ?? TransactionSequence.None : TransactionSequence.None;

        _latch.EnterWrite();
        try
        {
            // The key lock serializes changes in ownership. A concurrent replacement may
            // change the version under its row lock, but the key stays occupied either way.
            InsertCore(storageTransaction, key.Encoded.Span, entryReference, transaction.Sequence.Value, step, 0, payload.Span,
                IsUnique, pruneBound, cancellationToken, prune: true, heldSnapshot);
        }
        finally
        {
            _latch.ExitWrite();
        }
    }

    /// <summary>
    /// Deletes a key → entry-reference mapping: tombstones the reference's live entry under the
    /// key with the transaction's sequence. A reference with no live entry under the key is a
    /// no-op.
    /// </summary>
    /// <remarks>
    /// For a row number the caller holds the row lock and has checked the live version.
    /// For a record location the caller's locks decide the version it names, and the caller
    /// has checked that version's stamps under them, so the version's writer is decided,
    /// committed or the caller itself, and the reference's live entry is that version's.
    /// KeyValuePair's key lock and the Documents and Graph database writer lock exclude every
    /// other writer of the version outright. Sql takes no row lock on a version it creates, so
    /// its row lock does not exclude a version's creator: a Sql statement deletes rows it found
    /// through its snapshot, whose writers are committed or itself, and rows a cascade found
    /// below them, whose writers the parent-row lock of its referential protocol decides. The
    /// one case that lock misses, a parent version a committed transaction has since replaced,
    /// fails the statement before any row found below that version is deleted (the cascade's
    /// snapshot check, or the phase-two latest-version check on the stale version). The match
    /// therefore reads the entry's stamps, not the transaction's snapshot: a write may delete a
    /// version its snapshot does not see, and a match through that snapshot finds nothing and
    /// leaves the deleted version's entry live, which a unique index then reports as a duplicate
    /// of every later insert of the key. A Sql cascade at <c>Snapshot</c> isolation did exactly
    /// that until #1370 (it now fails first-updater-wins before it deletes such a version).
    /// </remarks>
    /// <param name="transaction">The transaction the mutation belongs to.</param>
    /// <param name="key">The key to delete.</param>
    /// <param name="entryReference">The entry reference to remove for the key.</param>
    /// <param name="cancellationToken">Cancellation token for the operation.</param>
    /// <returns>The version tombstoned, or null when there was no live entry.</returns>
    public async ValueTask<BTreeEntryVersion?> DeleteAsync(TransactionContext transaction, IndexKey key, ulong entryReference, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(transaction);
        cancellationToken.ThrowIfCancellationRequested();

        // Deletes on unique indexes take the key lock too: an uncommitted delete
        // must not let a concurrent insert treat the key as free (the deleter's
        // rollback would revive the entry and break uniqueness).
        if (IsUnique && _lockManager is not null)
        {
            await _lockManager.AcquireAsync(
                transaction.Sequence,
                LockResource.Entry(_objectId, key.Hash()),
                LockMode.Exclusive,
                cancellationToken).ConfigureAwait(false);
        }

        var storageTransaction = _transactionSource(transaction);

        _latch.EnterWrite();
        try
        {
            return DeleteCore(storageTransaction, key.Encoded.Span, entryReference,
                transaction.Sequence.Value);
        }
        finally
        {
            _latch.ExitWrite();
        }
    }

    private BTreeEntryVersion? DeleteCore(StorageTransaction transaction, ReadOnlySpan<byte> key,
        ulong reference, ulong writer, bool batch = false)
    {
        if (!TryFindVersion(key, reference, deleter: 0, out long leafId, out int index))
        { return null; }
        using var writable = _storage.OpenPageForWrite(transaction, (PageId)leafId, _latch);
        var node = OpenNode(writable.Page.AsBodySpan(), leafId);
        var version = node.GetVersion(index);
        node.SetDeleter(index, writer);
        writable.MarkDirty();
        ReportDelete(node, leafId, index, batch);
        return version;
    }

    private void ReportDelete(in BTreeNode node, long leafId, int index, bool batch = false)
    {
        if (_pruneQueue is not null && (batch || IsWorthMeasuring(node, index))
            && !_pruneQueue.Contains(leafId) && node.IsMostlyDead(out ulong newest))
        {
            _pruneQueue.Add(_objectId, Name, leafId, CopyPosition(node, index), newest);
        }
    }

    // Measuring a leaf reads all of its entries. A delete that ends a run of dead entries is
    // the one that can complete a dead leaf; the odd stride also meets leaves whose dead
    // entries lie apart, every second one included.
    private static bool IsWorthMeasuring(in BTreeNode leaf, int deleted)
        => deleted % measureStride == 0
            || leaf.LeafEntryFootprint(deleted) >= BTreeNode.LeafCapacity / 4
            || (deleted == 0 || leaf.GetDeleter(deleted - 1) != 0)
                && (deleted == leaf.EntryCount - 1 || leaf.GetDeleter(deleted + 1) != 0);

    private static Separator CopyPosition(in BTreeNode leaf, int index)
        => new(leaf.GetKey(index).ToArray(), BTreeTiebreaker.Entry, leaf.GetEntryReference(index), leaf.GetWriter(index), leaf.GetStep(index));

    /// <summary>
    /// Opens a cursor over the specified key range, positioned before the first match.
    /// </summary>
    /// <remarks>
    /// Entries with equal keys are returned in entry-reference order (reversed when
    /// <paramref name="reverse"/> is true), with writer and step breaking reference ties.
    /// Opening reads no pages. Keep the transaction alive throughout enumeration and
    /// collect mutation targets before applying writes; see <see cref="BTreeCursor"/>.
    /// </remarks>
    /// <param name="transaction">The transaction whose snapshot reads resolve through.</param>
    /// <param name="range">The key range to scan.</param>
    /// <param name="reverse">Whether to scan in descending key order.</param>
    /// <param name="versions">Whether to retain each result's version for <see cref="BTreeCursor.CurrentVersion"/>.</param>
    /// <param name="cancellationToken">Cancellation token for opening and reading the cursor.</param>
    /// <returns>A cursor over the visible entries in the range.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="transaction"/> is null.</exception>
    /// <exception cref="OperationCanceledException">The operation is canceled.</exception>
    public BTreeCursor OpenCursor(TransactionContext transaction, IndexKeyRange range, bool reverse = false,
        bool versions = false, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(transaction);
        cancellationToken.ThrowIfCancellationRequested();
        return OpenCursor(transaction.Snapshot, range, reverse, versions, cancellationToken);
    }

    /// <summary>
    /// Opens a cursor over the specified key range through an explicit visibility
    /// snapshot. This is the seam statement-scoped readers use: a statement's
    /// snapshot is captured once (per-statement under ReadCommitted), and reading
    /// through the same snapshot the row scan uses is what keeps an index seek
    /// exactly equivalent to the scan it replaces.
    /// </summary>
    /// <remarks>
    /// Entries with equal keys are returned in entry-reference order (reversed when
    /// <paramref name="reverse"/> is true), with writer and step breaking reference ties.
    /// Opening reads no pages. The caller retains the snapshot pin throughout enumeration;
    /// see <see cref="BTreeCursor"/> for mutation and lifetime requirements.
    /// </remarks>
    /// <param name="snapshot">The visibility snapshot entries filter through.</param>
    /// <param name="range">The key range to scan.</param>
    /// <param name="reverse">Whether to scan in descending key order.</param>
    /// <param name="versions">Whether to retain each result's version for <see cref="BTreeCursor.CurrentVersion"/>.</param>
    /// <param name="cancellationToken">Cancellation token for opening and reading the cursor.</param>
    /// <returns>A cursor over the visible entries in the range.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="snapshot"/> is null.</exception>
    /// <exception cref="OperationCanceledException">The operation is canceled.</exception>
    public BTreeCursor OpenCursor(TransactionSnapshot snapshot, IndexKeyRange range, bool reverse = false,
        bool versions = false, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        cancellationToken.ThrowIfCancellationRequested();
        return new BTreeCursor(this, snapshot, range, reverse, versions, cancellationToken);
    }

    /// <summary>
    /// Opens a cursor over every stored version in the range, ordered by key, reference,
    /// writer and step. Opening reads no pages.
    /// </summary>
    /// <remarks>
    /// For index builds and commit checks, the caller must hold the lock that excludes
    /// writers throughout the scan. There is no snapshot filter. The cursor includes writes
    /// and deletions by running transactions and entries awaiting undo. Cleanup may already
    /// have removed versions that no snapshot can see. Both <see cref="BTreeCursor.CurrentVersion"/>
    /// and <see cref="BTreeCursor.CurrentDeleter"/> are available on every result.
    /// </remarks>
    /// <param name="range">The key range to scan.</param>
    /// <param name="reverse">Whether to reverse the entire entry order.</param>
    /// <param name="cancellationToken">Cancellation token for opening and reading the cursor.</param>
    /// <returns>A cursor positioned before the first stored version in the range.</returns>
    /// <exception cref="OperationCanceledException">The operation is canceled.</exception>
    public BTreeCursor OpenVersionCursor(IndexKeyRange range, bool reverse = false,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return new BTreeCursor(this, null, range, reverse, versions: true, cancellationToken);
    }

    /// <summary>Locks a unique key and finds its live entry in the latest index state.</summary>
    /// <remarks>
    /// Acquires the key's Exclusive entry lock before taking the tree's read latch. The lock
    /// belongs to the transaction until commit or rollback, keeping ownership stable for its
    /// decision. Call before entering a physical apply bracket; pre-held locks are re-granted.
    /// No snapshot filter is applied. A row-number caller must lock the row and recheck
    /// the version before relying on mutable payload bytes. A replacement takes only the row lock.
    /// </remarks>
    /// <param name="transaction">The transaction that owns the key lock.</param>
    /// <param name="key">The complete unique index key.</param>
    /// <param name="cancellationToken">Cancellation token for lock acquisition.</param>
    /// <returns>The live entry with its payload, or null if no live entry exists.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="transaction"/> is null.</exception>
    /// <exception cref="InvalidOperationException">The index is not unique.</exception>
    /// <exception cref="OperationCanceledException">Lock acquisition is canceled.</exception>
    /// <exception cref="TransactionDeadlockException">The key lock closes a wait cycle.</exception>
    /// <exception cref="IndexCorruptionException">A tree page is damaged.</exception>
    public ValueTask<BTreeEntry?> FindLiveEntryAsync(TransactionContext transaction, IndexKey key, CancellationToken cancellationToken = default)
        => FindLiveEntryCoreAsync(transaction, key, copy: true, cancellationToken);

    /// <summary>
    /// Locks a unique key and finds its live reference without copying the payload.
    /// </summary>
    /// <remarks>
    /// As with <see cref="FindLiveEntryAsync"/>, the transaction keeps the exclusive key lock.
    /// This stabilizes ownership. A replacement can still change the version under the row lock.
    /// </remarks>
    /// <param name="transaction">The transaction that owns the key lock.</param>
    /// <param name="key">The complete unique index key.</param>
    /// <param name="cancellationToken">Cancellation token for lock acquisition.</param>
    /// <returns>The live entry reference, or null if no live entry exists.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="transaction"/> is null.</exception>
    /// <exception cref="InvalidOperationException">The index is not unique.</exception>
    /// <exception cref="OperationCanceledException">Lock acquisition is canceled.</exception>
    /// <exception cref="TransactionDeadlockException">The key lock closes a wait cycle.</exception>
    /// <exception cref="IndexCorruptionException">A tree page is damaged.</exception>
    public async ValueTask<ulong?> FindLiveReferenceAsync(TransactionContext transaction, IndexKey key,
        CancellationToken cancellationToken = default)
        => (await FindLiveEntryCoreAsync(transaction, key, copy: false, cancellationToken).ConfigureAwait(false))?.EntryReference;

    private async ValueTask<BTreeEntry?> FindLiveEntryCoreAsync(TransactionContext transaction, IndexKey key, bool copy,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(transaction);
        cancellationToken.ThrowIfCancellationRequested();
        if (!IsUnique) { throw new InvalidOperationException(ErrorMessages.LiveLookupRequiresUnique); }
        if (_lockManager is not null)
        {
            await _lockManager.AcquireAsync(transaction.Sequence, LockResource.Entry(_objectId, key.Hash()),
                LockMode.Exclusive, cancellationToken).ConfigureAwait(false);
        }
        return TryReadEntry(null, key.Encoded.Span, null, copy, out var entry) ? entry : null;
    }

    /// <summary>
    /// Inserts an entry carrying explicit version stamps inside the given physical
    /// write-ahead bracket — the offline (DDL-blocking) build path: an index built
    /// over existing rows preserves each stored version's writer and deleter, so
    /// snapshots older than the index read exactly what the equivalent row scan
    /// shows them. No uniqueness check is performed; the builder owns duplicate
    /// detection over the live versions it feeds in (it holds the object's
    /// exclusive lock, so no concurrent writer can race the build).
    /// </summary>
    /// <param name="transaction">The physical storage bracket the build rides.</param>
    /// <param name="key">The key to insert.</param>
    /// <param name="entryReference">The opaque entry reference the key maps to.</param>
    /// <param name="writer">The version's writer stamp, preserved from the source row.</param>
    /// <param name="deleter">The version's deleter stamp, preserved from the source row (<see cref="TransactionSequence.None"/> for live versions).</param>
    /// <param name="cancellationToken">Cancellation token for the operation.</param>
    /// <returns>A task representing the insert.</returns>
    /// <exception cref="IndexException">
    /// The key exceeds the maximum key length, or an entry with the same key, entry
    /// reference, writer and step already exists (a defect: entry identities are unique).
    /// </exception>
    public ValueTask InsertVersionAsync(StorageTransaction transaction, IndexKey key, ulong entryReference, TransactionSequence writer, TransactionSequence deleter, CancellationToken cancellationToken = default)
        => InsertVersionAsync(transaction, key, entryReference, writer, deleter, ReadOnlyMemory<byte>.Empty, cancellationToken);

    /// <summary>
    /// Inserts a step-zero version with explicit stamps inside a physical bracket.
    /// </summary>
    /// <remarks>The builder owns uniqueness checks. Payload bytes never participate in the entry identity.</remarks>
    /// <param name="transaction">The physical write bracket.</param>
    /// <param name="key">The key to insert.</param>
    /// <param name="entryReference">The opaque entry reference.</param>
    /// <param name="writer">The source writer stamp.</param>
    /// <param name="deleter">The source deleter stamp.</param>
    /// <param name="payload">Payload bytes copied during this call; at most <see cref="MaxPayloadLength"/>.</param>
    /// <param name="cancellationToken">Cancellation token for the operation.</param>
    /// <returns>A task representing the insert.</returns>
    /// <exception cref="ArgumentNullException">The transaction is null.</exception>
    /// <exception cref="IndexException">The key or payload is too large, or the identity already exists.</exception>
    /// <exception cref="OperationCanceledException">The operation is canceled.</exception>
    public ValueTask InsertVersionAsync(StorageTransaction transaction, IndexKey key, ulong entryReference, TransactionSequence writer,
        TransactionSequence deleter, ReadOnlyMemory<byte> payload, CancellationToken cancellationToken = default)
        => InsertVersionAsync(transaction, key, entryReference, writer, deleter, 0, payload, cancellationToken);

    /// <summary>
    /// Inserts a payload-bearing version with explicit stamps inside a physical bracket.
    /// </summary>
    /// <remarks>The builder owns uniqueness checks. Payload bytes never participate in the entry identity.</remarks>
    /// <param name="transaction">The physical write bracket.</param>
    /// <param name="key">The key to insert.</param>
    /// <param name="entryReference">The opaque entry reference.</param>
    /// <param name="writer">The source writer stamp.</param>
    /// <param name="deleter">The source deleter stamp.</param>
    /// <param name="step">The step of the source row version.</param>
    /// <param name="payload">Payload bytes copied during this call; at most <see cref="MaxPayloadLength"/>.</param>
    /// <param name="cancellationToken">Cancellation token for the operation.</param>
    /// <returns>A task representing the insert.</returns>
    /// <exception cref="ArgumentNullException">The transaction is null.</exception>
    /// <exception cref="IndexException">The key or payload is too large, or the identity already exists.</exception>
    /// <exception cref="OperationCanceledException">The operation is canceled.</exception>
    public ValueTask InsertVersionAsync(StorageTransaction transaction, IndexKey key, ulong entryReference, TransactionSequence writer,
        TransactionSequence deleter, uint step, ReadOnlyMemory<byte> payload, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(transaction);
        ValidateEntry(key.Length, payload.Length);
        cancellationToken.ThrowIfCancellationRequested();

        _latch.EnterWrite();
        try
        {
            InsertCore(transaction, key.Encoded.Span, entryReference, writer.Value, step, deleter.Value, payload.Span, cancellationToken: cancellationToken);
        }
        finally
        {
            _latch.ExitWrite();
        }

        return default;
    }

    /// <summary>Replaces the payload of a live physical (writer-zero) mapping.</summary>
    /// <remarks>
    /// A physical (writer-zero) entry is unversioned: replacement is visible at latch release,
    /// rollback reverts it, and a snapshot does not pin its payload. Equal-length payloads are overwritten in place.
    /// Identical bytes still take the page write lock without changing the entry body.
    /// Growth stages the replacement in the split before publishing either half.
    /// Cancellation is honored before changing the live page.
    /// The caller owns the physical bracket and must roll it back on failure.
    /// </remarks>
    /// <param name="transaction">The physical write bracket.</param>
    /// <param name="key">The entry key.</param>
    /// <param name="entryReference">The entry reference.</param>
    /// <param name="payload">The replacement bytes, copied during this call.</param>
    /// <param name="cancellationToken">Cancellation token for the operation.</param>
    /// <returns>True if a live physical mapping accepts the payload, including identical bytes; false if no mapping exists.</returns>
    /// <exception cref="ArgumentNullException">The transaction is null.</exception>
    /// <exception cref="IndexException">The payload is too large or the last mapping has a nonzero writer, step or deleter.</exception>
    /// <exception cref="StorageTransactionException">Another physical bracket holds a page write lock, including for an identical payload.</exception>
    /// <exception cref="OperationCanceledException">The operation is canceled.</exception>
    public ValueTask<bool> ReplacePayloadAsync(StorageTransaction transaction, IndexKey key, ulong entryReference,
        ReadOnlyMemory<byte> payload, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(transaction);
        ValidateEntry(key.Length, payload.Length);
        cancellationToken.ThrowIfCancellationRequested();
        _latch.EnterWrite();
        try { return new(ReplacePhysicalPayload(transaction, key, entryReference, payload, cancellationToken)); }
        finally { _latch.ExitWrite(); }
    }

    private bool ReplacePhysicalPayload(StorageTransaction transaction, IndexKey key, ulong entryReference,
        ReadOnlyMemory<byte> payload, CancellationToken cancellationToken)
    {
        if (!TryFindVersion(key.Encoded.Span, entryReference, deleter: null, out long leafId, out int at))
        { return false; }
        using (var handle = _storage.PageManager.GetPage((PageId)leafId))
        {
            var leaf = OpenNode(handle.Page.AsBodySpan(), leafId);
            if (leaf.GetWriter(at) != 0 || leaf.GetStep(at) != 0 || leaf.GetDeleter(at) != 0)
            { throw new IndexException(ErrorMessages.PayloadReplacementRequiresPhysical); }
        }
        cancellationToken.ThrowIfCancellationRequested();
        using var writable = _storage.OpenPageForWrite(transaction, (PageId)leafId, _latch);
        var node = OpenNode(writable.Page.AsBodySpan(), leafId);
        var oldPayload = node.GetPayload(at);
        if (oldPayload.SequenceEqual(payload.Span)) { return true; }
        if (oldPayload.Length == payload.Length)
        {
            cancellationToken.ThrowIfCancellationRequested();
            payload.Span.CopyTo(oldPayload);
            writable.MarkDirty();
            return true;
        }

        int needed = BTreeNode.LeafEntrySize(key.Length, 0, payload.Length);
        int old = BTreeNode.LeafEntrySize(key.Length, 0, oldPayload.Length);
        if (needed <= node.FreeSpace + node.OrphanedLeafBytes + old + BTreeNode.DirectorySlotSize)
        {
            ReplaceLeafPayload(node, at, key.Encoded.Span, entryReference, payload.Span, cancellationToken);
            writable.MarkDirty();
            return true;
        }

        cancellationToken.ThrowIfCancellationRequested();
        var position = BTreeSearchKey.AtEntry(key.Encoded.Span, entryReference, 0, 0);
        var path = new List<PathEntry>();
        Descend(position, path);
        SplitLeaf(transaction, path, writable, at, position, 0, payload.Span, cancellationToken, replacing: true);
        return true;
    }

    private static void ReplaceLeafPayload(BTreeNode leaf, int at, ReadOnlySpan<byte> key,
        ulong entryReference, ReadOnlySpan<byte> payload, CancellationToken cancellationToken)
    {
        int needed = BTreeNode.LeafEntrySize(key.Length, 0, payload.Length);
        bool compact = needed > leaf.FreeSpace + BTreeNode.DirectorySlotSize;
        if (compact) { CompactLeaf(leaf, at, cancellationToken); }
        else
        {
            cancellationToken.ThrowIfCancellationRequested();
            leaf.RemoveLeafEntry(at);
        }
        leaf.InsertLeafEntry(at, key, entryReference, 0, 0, 0, payload);
    }

    internal static void ValidateEntry(int keyLength, int payloadLength)
    {
        if (keyLength > MaxKeyLength)
        {
            throw new IndexException(string.Format(System.Globalization.CultureInfo.CurrentCulture,
                ErrorMessages.BTreeIndexInsertAsyncIndex, keyLength, MaxKeyLength));
        }
        int limit = MaxPayloadLength(keyLength);
        if (payloadLength > limit)
        {
            throw new IndexException(string.Format(System.Globalization.CultureInfo.CurrentCulture,
                ErrorMessages.PayloadTooLarge, payloadLength, limit));
        }
    }

    /// <summary>
    /// Physically removes exactly the named version. A repeated undo has no effect.
    /// </summary>
    /// <param name="transaction">The physical storage bracket the undo rides.</param>
    /// <param name="key">The key of the entry to remove.</param>
    /// <param name="entryReference">The entry reference the key maps to.</param>
    /// <param name="version">The writer and step to remove.</param>
    /// <param name="cancellationToken">Cancellation token for the operation.</param>
    /// <returns>A task representing the undo.</returns>
    public ValueTask EraseAsync(StorageTransaction transaction, IndexKey key, ulong entryReference,
        BTreeEntryVersion version, CancellationToken cancellationToken = default)
        => UndoEntryAsync(transaction, key, entryReference, version, null, cancellationToken);

    /// <summary>
    /// Clears the given deleter on a record location whose creator the caller does not know.
    /// Use the versioned overload for a row number.
    /// </summary>
    /// <param name="transaction">The physical storage bracket the undo rides.</param>
    /// <param name="key">The key of the tombstoned entry.</param>
    /// <param name="entryReference">The entry reference the key maps to.</param>
    /// <param name="deleter">The deleter stamp the entry must carry to be cleared.</param>
    /// <param name="cancellationToken">Cancellation token for the operation.</param>
    /// <returns>A task representing the undo.</returns>
    public ValueTask ClearDeleterAsync(StorageTransaction transaction, IndexKey key, ulong entryReference,
        TransactionSequence deleter, CancellationToken cancellationToken = default)
        => UndoEntryAsync(transaction, key, entryReference, null, deleter, cancellationToken);

    /// <summary>
    /// Clears the given deleter only on the named version. A stale or repeated undo has no effect.
    /// </summary>
    /// <param name="transaction">The physical storage bracket the undo rides.</param>
    /// <param name="key">The key of the tombstoned entry.</param>
    /// <param name="entryReference">The entry reference the key maps to.</param>
    /// <param name="version">The writer and step to restore.</param>
    /// <param name="deleter">The deleter stamp the entry must carry to be cleared.</param>
    /// <param name="cancellationToken">Cancellation token for the operation.</param>
    /// <returns>A task representing the undo.</returns>
    public ValueTask ClearDeleterAsync(StorageTransaction transaction, IndexKey key, ulong entryReference,
        BTreeEntryVersion version, TransactionSequence deleter, CancellationToken cancellationToken = default)
        => UndoEntryAsync(transaction, key, entryReference, version, deleter, cancellationToken);

    private ValueTask UndoEntryAsync(StorageTransaction transaction, IndexKey key, ulong entryReference,
        BTreeEntryVersion? version, TransactionSequence? deleter, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(transaction);
        cancellationToken.ThrowIfCancellationRequested();
        _latch.EnterWrite();
        try
        {
            long leafId;
            int index;
            if (version is { } exact)
            {
                var position = BTreeSearchKey.AtEntry(key.Encoded.Span, entryReference, exact.Writer.Value, exact.Step);
                using var handle = DescendToLeaf(position, null);
                leafId = (long)handle.Id;
                var leaf = OpenNode(handle.Page.AsBodySpan(), leafId);
                index = leaf.FindLowerBound(position);
                if (index == leaf.EntryCount || leaf.CompareToEntry(position, index) != 0
                    || deleter.HasValue && leaf.GetDeleter(index) != deleter.Value.Value)
                { return default; }
            }
            else if (!TryFindVersion(key.Encoded.Span, entryReference, deleter!.Value.Value, out leafId, out index))
            { return default; }

            using var writable = _storage.OpenPageForWrite(transaction, (PageId)leafId, _latch);
            var node = OpenNode(writable.Page.AsBodySpan(), leafId);
            if (deleter.HasValue) { node.SetDeleter(index, 0); }
            else
            {
                node.RemoveLeafEntry(index);
                if (node.EntryCount == 0)
                {
                    _pruneQueue?.Add(_objectId, Name, leafId, new Separator(key.Encoded.Span.ToArray(),
                        BTreeTiebreaker.Entry, entryReference, version!.Value.Writer.Value, version.Value.Step), 0);
                }
            }
            writable.MarkDirty();
            return default;
        }
        finally { _latch.ExitWrite(); }
    }

    internal (long Removed, bool Completed) PruneLeaf(TransactionSequence bound, CancellationToken cancellationToken)
    {
        // Advance only after commit. Failure retries the previous range.
        var (removed, _, next) = VisitLeaf(_nextPruneBoundary, bound, cancellationToken, queued: false);
        _nextPruneBoundary = next;
        return (removed, next is null);
    }

    internal (long Removed, int Freed) PruneQueued(Separator position, TransactionSequence bound, CancellationToken cancellationToken)
    {
        var (removed, freed, _) = VisitLeaf(position, bound, cancellationToken, queued: true);
        return (removed, freed);
    }

    // Prunes the leaf that holds the position in the current tree (null: the leftmost one),
    // gives the leaf back when that empties it, and looks at the leaf to its right.
    private (long Removed, int Freed, Separator? Next) VisitLeaf(Separator? position, TransactionSequence bound,
        CancellationToken cancellationToken, bool queued)
    {
        StorageTransaction? transaction = null;
        long removed = 0;
        int freed = 0;
        Separator? next;
        Separator? retained = null;
        ulong retainedDeleter = 0;
        ulong? rightDeleter = null;
        long leafId;
        long nextLeaf;
        try
        {
            _latch.EnterWrite();
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                var path = new List<PathEntry>();
                leafId = position is null ? DescendToLeftmostLeaf(path) : Descend(position.AsSearchKey(), path);
                next = CopyUpperFence(path);
                long previousLeaf;
                bool empty;
                using (var handle = _storage.PageManager.GetPage((PageId)leafId))
                {
                    var node = OpenNode(handle.Page.AsBodySpan(), leafId);
                    StoragePageHandle? writable = null;
                    try
                    {
                        for (int index = 0; index < node.EntryCount;)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            ulong deleter = node.GetDeleter(index);
                            if (deleter == 0 || deleter >= bound.Value) { index++; continue; }
                            if (writable is null)
                            {
                                transaction = _storage.BeginTransaction();
                                writable = _storage.OpenPageForWrite(transaction, (PageId)leafId, _latch);
                                node = OpenNode(writable.Page.AsBodySpan(), leafId);
                            }
                            node.RemoveLeafEntry(index);
                            removed++;
                        }
                        writable?.MarkDirty();
                    }
                    finally { writable?.Dispose(); }

                    node = OpenNode(handle.Page.AsBodySpan(), leafId);
                    previousLeaf = node.PrevLeaf;
                    nextLeaf = node.NextLeaf;
                    empty = node.EntryCount == 0;
                    if (!empty && _pruneQueue is not null && node.IsMostlyDead(out retainedDeleter))
                    {
                        retained = CopyPosition(node, 0);
                    }
                }

                int depth = empty ? FindBranch(path) : -1;
                if (depth >= 0)
                {
                    transaction ??= _storage.BeginTransaction();
                    freed = UnlinkLeaf(transaction, path, depth, leafId, previousLeaf, nextLeaf);
                }

                if (next is not null && nextLeaf >= 0 && _pruneQueue is not null)
                {
                    using var handle = _storage.PageManager.GetPage((PageId)nextLeaf);
                    if (OpenNode(handle.Page.AsBodySpan(), nextLeaf).IsMostlyDead(out ulong newest))
                    {
                        rightDeleter = newest;
                    }
                }
            }
            catch
            {
                // A neighbor or parent can fail after the first link changed.
                // Restore the links before a reader can acquire the latch.
                transaction?.Dispose();
                transaction = null;
                throw;
            }
            finally { _latch.ExitWrite(); }

            transaction?.Commit(awaitDurability: false);
            // Only publish hints for a successful visit. Keeping the same leaf
            // waiting must not wake the worker that just visited it.
            if (retained is not null)
            {
                _pruneQueue!.Add(_objectId, Name, leafId, retained, retainedDeleter, notify: !queued);
            }
            if (rightDeleter.HasValue)
            {
                _pruneQueue!.Add(_objectId, Name, nextLeaf, next!, rightDeleter.Value);
            }
            return (removed, freed, next);
        }
        finally { transaction?.Dispose(); }
    }

    // The deepest ancestor that keeps another child; -1 when the leaf is the tree's last.
    private int FindBranch(List<PathEntry> path)
    {
        int depth = path.Count - 1;
        for (; depth >= 0; depth--)
        {
            using var handle = _storage.PageManager.GetPage((PageId)path[depth].PageId);
            if (OpenNode(handle.Page.AsBodySpan(), path[depth].PageId).EntryCount > 0) { break; }
        }
        return depth;
    }

    private Separator? CopyUpperFence(List<PathEntry> path)
    {
        for (int i = path.Count - 1; i >= 0; i--)
        {
            using var handle = _storage.PageManager.GetPage((PageId)path[i].PageId);
            var node = OpenNode(handle.Page.AsBodySpan(), path[i].PageId);
            if (path[i].Slot + 1 < node.EntryCount) { return Separator.FromNode(node, path[i].Slot + 1); }
        }
        return null;
    }

    // The surviving branch gives the range to the preceding child, or to the
    // next child for slot -1. The root and the path to the last leaf stay.
    private int UnlinkLeaf(StorageTransaction transaction, List<PathEntry> path, int depth, long leafId, long previousLeaf, long nextLeaf)
    {
        if (previousLeaf >= 0)
        {
            using var handle = _storage.OpenPageForWrite(transaction, (PageId)previousLeaf, _latch);
            var node = OpenNode(handle.Page.AsBodySpan(), previousLeaf);
            node.NextLeaf = nextLeaf;
            handle.MarkDirty();
        }

        if (nextLeaf >= 0)
        {
            using var handle = _storage.OpenPageForWrite(transaction, (PageId)nextLeaf, _latch);
            var node = OpenNode(handle.Page.AsBodySpan(), nextLeaf);
            node.PrevLeaf = previousLeaf;
            handle.MarkDirty();
        }

        var (branchId, slot) = path[depth];
        using (var handle = _storage.OpenPageForWrite(transaction, (PageId)branchId, _latch))
        {
            OpenNode(handle.Page.AsBodySpan(), branchId).RemoveChildAt(slot);
            handle.MarkDirty();
        }

        for (int i = depth + 1; i < path.Count; i++)
        {
            _storage.FreePage(transaction, (PageId)path[i].PageId, _latch);
        }
        _storage.FreePage(transaction, (PageId)leafId, _latch);
        return path.Count - depth;
    }

    /// <summary>
    /// Walks every leaf once, physically removing entries written by any of the
    /// given writers and clearing tombstones they stamped — the open-time
    /// aborted-writer purge (see <see cref="BTreeIndexManager.PurgeWritersAsync"/>).
    /// Removing entries and clearing deleter stamps never reorders a leaf, and every
    /// separator stays a valid bound for the entries that remain.
    /// </summary>
    internal long PurgeWriters(StorageTransaction transaction, IReadOnlySet<TransactionSequence> writers)
    {
        long purged = 0;

        _latch.EnterWrite();
        try
        {
            long leafId = DescendToLeftmostLeaf();

            while (leafId >= 0)
            {
                long nextLeaf;

                using (var handle = _storage.PageManager.GetPage((PageId)leafId))
                {
                    var node = OpenNode(handle.Page.AsBodySpan(), leafId);
                    nextLeaf = node.NextLeaf;

                    // The first entry names the leaf's place even when the purge removes it.
                    var position = _pruneQueue is null || node.EntryCount == 0 ? null : CopyPosition(node, 0);
                    StoragePageHandle? writable = null;
                    try
                    {
                        for (int index = 0; index < node.EntryCount;)
                        {
                            bool remove = writers.Contains(new TransactionSequence(node.GetWriter(index)));
                            ulong deleter = node.GetDeleter(index);
                            bool restore = !remove && deleter != 0 && writers.Contains(new TransactionSequence(deleter));

                            if (!remove && !restore)
                            {
                                index++;
                                continue;
                            }

                            if (writable is null)
                            {
                                writable = _storage.OpenPageForWrite(transaction, (PageId)leafId, _latch);
                                node = OpenNode(writable.Page.AsBodySpan(), leafId);
                            }

                            if (remove)
                            {
                                node.RemoveLeafEntry(index); // do not advance: entries shifted left
                            }
                            else
                            {
                                node.SetDeleter(index, 0);
                                index++;
                            }

                            purged++;
                        }

                        writable?.MarkDirty();
                    }
                    finally
                    {
                        writable?.Dispose();
                    }

                    if (position is not null && OpenNode(handle.Page.AsBodySpan(), leafId).IsMostlyDead(out ulong newest))
                    {
                        _pruneQueue!.Add(_objectId, Name, leafId, position, newest);
                    }
                }

                leafId = nextLeaf;
            }
        }
        finally
        {
            _latch.ExitWrite();
        }

        return purged;
    }

    /// <summary>Counts a range without retaining keys, subject to physical work limits.</summary>
    /// <param name="snapshot">Visibility of the caller's pinned statement.</param>
    /// <param name="range">Key bounds.</param>
    /// <param name="entryLimit">Maximum physical entries to examine, including invisible entries.</param>
    /// <param name="pageLimit">Maximum page visits, including the descent and empty leaves.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>An exact count or an explicitly incomplete lower bound.</returns>
    public BTreeRangeCount CountRange(TransactionSnapshot snapshot, IndexKeyRange range,
        int entryLimit = 512, int pageLimit = 32, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(entryLimit, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(pageLimit, 1);
        _latch.EnterRead(cancellationToken);
        try
        {
            long count = 0;
            int entries = 0, pages = 0;
            long current = RootPageId;
            var lower = range.Start;
            var position = lower is { } start
                ? range.IsStartInclusive ? BTreeSearchKey.AtKey(start.Encoded.Span) : BTreeSearchKey.AfterKey(start.Encoded.Span)
                : BTreeSearchKey.AtKey(default);
            bool descending = true, firstLeaf = true;
            while (current >= 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (pages == pageLimit) { return new(count, false, entries, pages); }
                using var handle = _storage.PageManager.GetPage((PageId)current);
                pages++;
                var node = OpenNode(handle.Page.AsBodySpan(), current);
                if (descending && !node.IsLeaf)
                {
                    current = node.GetChildAt(lower.HasValue ? node.FindChildSlot(position) : -1);
                    continue;
                }
                descending = false;
                int at = firstLeaf && lower.HasValue ? node.FindLowerBound(position) : 0;
                firstLeaf = false;
                for (; at < node.EntryCount; at++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (entries == entryLimit) { return new(count, false, entries, pages); }
                    entries++;
                    if (range.End is { } end)
                    {
                        int comparison = node.GetKey(at).SequenceCompareTo(end.Encoded.Span);
                        if (comparison > 0 || comparison == 0 && !range.IsEndInclusive)
                        { return new(count, true, entries, pages); }
                    }
                    if (IsEntryVisible(node, at, snapshot)) { count++; }
                }
                current = node.NextLeaf;
            }
            return new(count, true, entries, pages);
        }
        finally { _latch.ExitRead(); }
    }

    private int CheckUniqueAndPrune(StorageTransaction transaction, in BTreeSearchKey position, long leafId,
        TransactionSequence bound, TransactionSnapshot? heldSnapshot, CancellationToken cancellationToken)
    {
        var hiddenDeleter = TransactionSequence.None;
        var first = CheckUniqueLeaf(transaction, position, leafId, bound, heldSnapshot, ref hiddenDeleter, cancellationToken, insertionLeaf: true);
        long previous = first.Previous;
        bool more = first.Left;
        while (more && previous >= 0)
        {
            var current = CheckUniqueLeaf(transaction, position, previous, bound, heldSnapshot, ref hiddenDeleter, cancellationToken, insertionLeaf: false);
            previous = current.Previous;
            more = current.Left;
        }
        long next = first.Next;
        more = first.Right;
        while (more && next >= 0)
        {
            var current = CheckUniqueLeaf(transaction, position, next, bound, heldSnapshot, ref hiddenDeleter, cancellationToken, insertionLeaf: false);
            next = current.Next;
            more = current.Right;
        }
        // A live entry anywhere in the run is the plain violation, so the conflict waits for the whole run.
        if (hiddenDeleter != TransactionSequence.None)
        {
            throw new IndexUniqueViolationException(Name, new IndexKey(position.Key.ToArray()), hiddenDeleter);
        }
        return first.InsertAt;
    }

    private (int InsertAt, long Previous, long Next, bool Left, bool Right) CheckUniqueLeaf(StorageTransaction transaction,
        in BTreeSearchKey position, long leafId, TransactionSequence bound, TransactionSnapshot? heldSnapshot,
        ref TransactionSequence hiddenDeleter, CancellationToken cancellationToken, bool insertionLeaf)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var handle = _storage.PageManager.GetPage((PageId)leafId);
        var node = OpenNode(handle.Page.AsBodySpan(), leafId);
        long previous = node.PrevLeaf;
        long next = node.NextLeaf;
        // Decide continuation from the original bounds, before pruning can empty a leaf.
        bool left = node.EntryCount == 0 || node.GetKey(0).SequenceCompareTo(position.Key) >= 0;
        bool right = node.EntryCount == 0 || node.GetKey(node.EntryCount - 1).SequenceCompareTo(position.Key) <= 0;
        int at = insertionLeaf ? node.FindLowerBound(position) : node.FindLowerBound(BTreeSearchKey.AtKey(position.Key));
        StoragePageHandle? writable = null;
        try
        {
            at = CheckUniqueEntries(transaction, position, leafId, ref node, at, insertionLeaf,
                bound, heldSnapshot, ref hiddenDeleter, cancellationToken, ref writable);
        }
        finally
        {
            writable?.MarkDirty();
            writable?.Dispose();
        }
        return (at, previous, next, left, right);
    }

    private void EnsureWritableLeaf(StorageTransaction transaction, long leafId,
        ref StoragePageHandle? writable, ref BTreeNode node)
    {
        if (writable is not null) { return; }
        writable = _storage.OpenPageForWrite(transaction, (PageId)leafId, _latch);
        node = OpenNode(writable.Page.AsBodySpan(), leafId);
    }

    // The caller holds the leaf pin and keeps any write handle for further changes.
    private int CheckUniqueEntries(StorageTransaction transaction, in BTreeSearchKey position,
        long leafId, ref BTreeNode node, int at, bool insertionLeaf, TransactionSequence bound,
        TransactionSnapshot? heldSnapshot, ref TransactionSequence hiddenDeleter,
        CancellationToken cancellationToken, ref StoragePageHandle? writable)
    {
        int first = at;
        if (insertionLeaf)
        {
            while (first > 0 && node.GetKey(first - 1).SequenceEqual(position.Key))
            {
                cancellationToken.ThrowIfCancellationRequested();
                first--;
            }
        }
        for (int index = first;
            index < node.EntryCount && node.GetKey(index).SequenceEqual(position.Key);)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ulong deleter = node.GetDeleter(index);
            if (deleter == 0)
            {
                throw new IndexUniqueViolationException(Name, new IndexKey(position.Key.ToArray()));
            }
            // The snapshot hides its owner's deletes. A visible entry with a deleter
            // was deleted by another transaction.
            if (heldSnapshot is not null && IsEntryVisible(node, index, heldSnapshot))
            {
                hiddenDeleter = new TransactionSequence(deleter);
            }
            if (deleter >= bound.Value) { index++; continue; }
            EnsureWritableLeaf(transaction, leafId, ref writable, ref node);
            node.RemoveLeafEntry(index);
            if (index < at) { at--; }
        }
        return at;
    }

    // Writer sequence orders entries, not commits. A reference has at most one live
    // entry and at most one visible to a given snapshot. Either may precede dead versions.
    // A null deleter selects the last physical mapping for ReplacePayloadAsync.
    private bool TryFindVersion(ReadOnlySpan<byte> key, ulong reference, ulong? deleter, out long leafId, out int index)
    {
        var end = BTreeSearchKey.AfterReference(key, reference);
        leafId = Descend(end, null);
        return FindVersionBackward(key, reference, deleter, ref leafId, out index);
    }

    private bool FindVersionBackward(ReadOnlySpan<byte> key, ulong reference, ulong? deleter,
        ref long leafId, out int index)
    {
        var end = BTreeSearchKey.AfterReference(key, reference);
        bool first = true;
        while (leafId >= 0)
        {
            using var handle = _storage.PageManager.GetPage((PageId)leafId);
            var node = OpenNode(handle.Page.AsBodySpan(), leafId);
            int limit = first ? node.FindLowerBound(end) : node.EntryCount;
            index = FindVersion(node, limit, key, reference, deleter);
            if (index >= 0) { return true; }
            if (index == pastReference) { break; }
            first = false;
            leafId = node.PrevLeaf;
        }
        index = -1;
        return false;
    }

    private const int pastReference = -2;

    // -1 means the run may continue on the preceding leaf.
    private static int FindVersion(in BTreeNode node, int limit, ReadOnlySpan<byte> key, ulong reference, ulong? deleter)
    {
        for (int index = limit - 1; index >= 0; index--)
        {
            if (node.GetEntryReference(index) != reference || !node.GetKey(index).SequenceEqual(key))
            { return pastReference; }
            if (!deleter.HasValue || node.GetDeleter(index) == deleter.Value) { return index; }
        }
        return -1;
    }

    private static bool IsEntryVisible(in BTreeNode node, int index, TransactionSnapshot snapshot)
    {
        if (!snapshot.IsVisible(new TransactionSequence(node.GetWriter(index))))
        {
            return false;
        }

        ulong deleter = node.GetDeleter(index);
        return deleter == 0 || !snapshot.IsVisible(new TransactionSequence(deleter));
    }

    // Writers never share the path. The non-recursive write latch protects it
    // from the first descent through publication, even when the root splits.
    private List<PathEntry>? _writePath;

    private List<PathEntry> BeginWritePath()
    {
        var path = _writePath ??= new List<PathEntry>();
        path.Clear();
        return path;
    }

    private void InsertCore(StorageTransaction transaction, ReadOnlySpan<byte> key, ulong entryReference, ulong writer, uint step, ulong deleter,
        ReadOnlySpan<byte> payload,
        bool unique = false, TransactionSequence pruneBound = default, CancellationToken cancellationToken = default, bool prune = false,
        TransactionSnapshot? heldSnapshot = null)
    {
        var position = BTreeSearchKey.AtEntry(key, entryReference, writer, step);
        var path = BeginWritePath();
        long leafId = Descend(position, path);
        int? cachedAt = unique ? CheckUniqueAndPrune(transaction, position, leafId, pruneBound, heldSnapshot, cancellationToken) : null;

        cancellationToken.ThrowIfCancellationRequested();
        bool fits;
        bool fitsAfterCompaction;
        int at;

        using (var handle = _storage.PageManager.GetPage((PageId)leafId))
        {
            var node = OpenNode(handle.Page.AsBodySpan(), leafId);

            at = cachedAt ?? node.FindLowerBound(position);
            CheckIdentity(node, at, position);
            int needed = BTreeNode.LeafEntrySize(key.Length, step, payload.Length);
            fits = needed <= node.FreeSpace;

            // Undo removals (erase, purge) orphan entry bytes. A leaf they fill is
            // compacted rather than split: a split there would divide too few
            // entries — none at all, when an undo emptied the leaf.
            fitsAfterCompaction = !fits && needed <= node.FreeSpace + node.OrphanedLeafBytes;
        }

        using var writable = _storage.OpenPageForWrite(transaction, (PageId)leafId, _latch);
        if (!fits && !fitsAfterCompaction && prune && _pruneBound is not null)
        {
            // A full leaf gives up its dead entries before it splits.
            int ignored = -1;
            fitsAfterCompaction = PruneFullLeaf(OpenNode(writable.Page.AsBodySpan(), leafId),
                BTreeNode.LeafEntrySize(key.Length, step, payload.Length), (unique ? pruneBound : _pruneBound()).Value, ref at, ref ignored);
        }
        if (!fits && !fitsAfterCompaction)
        {
            SplitLeaf(transaction, path, writable, at, position, deleter, payload, cancellationToken);
            return;
        }

        // The write latch preserves the insertion slot through compaction.
        var writableNode = OpenNode(writable.Page.AsBodySpan(), leafId);
        if (fitsAfterCompaction)
        {
            CompactLeaf(writableNode);
        }

        writableNode.InsertLeafEntry(at, key, entryReference, writer, step, deleter, payload);
        writable.MarkDirty();
    }

    private void CheckIdentity(in BTreeNode node, int at, in BTreeSearchKey position)
    {
        if (at < node.EntryCount && node.CompareToEntry(position, at) == 0)
        {
            throw new IndexException(string.Format(System.Globalization.CultureInfo.CurrentCulture,
                ErrorMessages.BTreeIndexInsertCoreIndex, Name, position.EntryReference, position.Writer, position.Step));
        }
    }

    private static bool PruneFullLeaf(BTreeNode leaf, int needed, ulong bound, ref int at, ref int old)
    {
        int prunable = leaf.GetPrunableBytes(bound);
        if (prunable < leaf.Body.Length / 8 || needed > leaf.FreeSpace + leaf.OrphanedLeafBytes + prunable)
        {
            return false;
        }
        for (int index = leaf.EntryCount - 1; index >= 0; index--)
        {
            ulong dead = leaf.GetDeleter(index);
            if (dead == 0 || dead >= bound) { continue; }
            leaf.RemoveLeafEntry(index);
            if (index < at) { at--; }
            if (index < old) { old--; }
        }
        return true;
    }

    private long DescendToLeftmostLeaf(List<PathEntry>? path = null)
    {
        long current = RootPageId;

        while (true)
        {
            using var handle = _storage.PageManager.GetPage((PageId)current);
            var node = OpenNode(handle.Page.AsBodySpan(), current);

            if (node.IsLeaf)
            {
                return current;
            }

            path?.Add(new PathEntry(current, -1));
            current = node.LeftmostChild;
        }
    }

    /// <summary>
    /// Descends to the leaf whose range holds <paramref name="key"/>: at every level,
    /// the child of the last separator not greater than the key. An entry equal to a
    /// full identity is in that leaf; entries after a partial position start in it or
    /// on the next leaf. When <paramref name="path"/> is supplied, it receives each
    /// internal node visited and the child slot taken, which is where a split
    /// attaches its new node.
    /// </summary>
    private long Descend(in BTreeSearchKey key, List<PathEntry>? path)
    {
        using var handle = DescendToLeaf(key, path);
        return (long)handle.Id;
    }

    private StoragePageHandle DescendToLeaf(in BTreeSearchKey key, List<PathEntry>? path)
    {
        DescentStarted?.Invoke();
        long current = RootPageId;
        while (true)
        {
            var handle = _storage.PageManager.GetPage((PageId)current);
            try
            {
                var node = OpenNode(handle.Page.AsBodySpan(), current);
                if (node.IsLeaf) { return handle; }
                int slot = node.FindChildSlot(key);
                path?.Add(new PathEntry(current, slot));
                current = node.GetChildAt(slot);
            }
            catch
            {
                handle.Dispose();
                throw;
            }
            handle.Dispose();
        }
    }

    private void SplitLeaf(StorageTransaction transaction, List<PathEntry> parentPath, StoragePageHandle leafHandle,
        int at, in BTreeSearchKey position, ulong deleter, ReadOnlySpan<byte> payload,
        CancellationToken cancellationToken, bool replacing = false, int tombstone = -1)
    {
        long leafId = (long)leafHandle.Id;
        var leaf = OpenNode(leafHandle.Page.AsBodySpan(), leafId);
        int count = leaf.EntryCount;
        if (count < 2)
        {
            // A compacted leaf with fewer than two entries always has room for one more.
            throw InvariantViolated(leafId, string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.BTreeIndexSplitLeafIndex, Name, leafId, count));
        }

        var entries = new SplitEntries(leaf, at, new BTreeNode.LeafEntry(position, deleter, payload), replacing, tombstone);
        bool append = at == count && (leaf.NextLeaf < 0
            || leaf.GetKey(0).SequenceEqual(position.Key) && IsEndOfRun(parentPath, position.Key));
        int mid = append ? at : ChooseLeafSplit(entries);
        var lastLeft = entries[mid - 1].Position;
        var firstRight = entries[mid].Position;
        var separator = BTreeEntryOrder.BuildSeparator(lastLeft, firstRight);
        EnsureLeafSeparator(lastLeft, firstRight, leafId, mid, separator);

        // Under the existing tree write latch, take only fail-fast page locks. Keep
        // the pins too: re-pinning after publication could fail under pool pressure.
        long oldNext = leaf.NextLeaf;
        using var nextHandle = oldNext < 0 ? null : _storage.OpenPageForWrite(transaction, (PageId)oldNext, _latch);
        var next = nextHandle is null ? default : OpenNode(nextHandle.Page.AsBodySpan(), oldNext);
        var parents = new BTreeSplitParent[parentPath.Count];
        StoragePageHandle[] pages = [];
        try
        {
            int needed = ClaimParents(transaction, parentPath, parents, separator, cancellationToken);
            pages = new StoragePageHandle[needed];
            for (int i = 0; i < needed; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                pages[i] = _storage.AllocatePageForWrite(transaction, PageType.Index, _latch, _objectId);
            }
            cancellationToken.ThrowIfCancellationRequested();

            var siblingHandle = pages[0];
            long siblingId = (long)siblingHandle.Id;
            var sibling = BTreeNode.Initialize(siblingHandle.Page.AsBodySpan(), BTreeNode.LeafKind);
            sibling.NextLeaf = oldNext;
            sibling.PrevLeaf = leafId;
            Span<byte> staged = stackalloc byte[leaf.Body.Length];
            var left = BTreeNode.Initialize(staged, BTreeNode.LeafKind);
            left.PrevLeaf = leaf.PrevLeaf;
            left.NextLeaf = siblingId;
            for (int i = 0; i < entries.Count; i++)
            {
                var entry = entries[i];
                var half = i < mid ? left : sibling;
                if (entry.Footprint - BTreeNode.DirectorySlotSize > half.FreeSpace)
                {
                    throw InvariantViolated(leafId, string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.BTreeIndexSplitLeafIndex, Name, leafId, count));
                }
                entry.AppendTo(half);
            }

            // Locate the tombstone by identity in the final order. The root's
            // lower half moves to a newly allocated page when the root grows.
            bool report = tombstone >= 0 && _pruneQueue is not null;
            bool movedRight = false;
            int deleted = -1;
            if (report)
            {
                var old = leaf.GetLeafEntry(tombstone).Position;
                movedRight = !IsBeforeSeparator(old, separator.AsSearchKey());
                deleted = (movedRight ? sibling : left).FindLowerBound(old);
            }

            InsertIntoParent(parents, pages.AsSpan(1), left, separator, siblingId, sibling, cancellationToken);
            staged.CopyTo(leaf.Body);
            if (nextHandle is not null)
            {
                next.PrevLeaf = siblingId;
                nextHandle.MarkDirty();
            }
            leafHandle.MarkDirty();
            siblingHandle.MarkDirty();
            if (report)
            {
                var page = movedRight ? siblingHandle : parents.Length == 0 ? pages[1] : leafHandle;
                ReportDelete(new BTreeNode(page.Page.AsBodySpan()), (long)page.Id, deleted);
            }
            IndexEventSource.Log.PageSplit(_storage, Name, leafId, leaf: true, count);

            for (int i = parents.Length - 1; i >= 0 && parents[i].Promoted is not null; i--)
            {
                IndexEventSource.Log.PageSplit(_storage, Name, (long)parents[i].Handle.Id, leaf: false, parents[i].EntryCount);
            }
            if (pages.Length == parents.Length + 2) { IndexEventSource.Log.RootGrown(_storage, Name, RootPageId); }
        }
        finally
        {
            for (int i = pages.Length - 1; i >= 0; i--) { pages[i]?.Dispose(); }
            foreach (var parent in parents) { parent.Handle?.Dispose(); }
        }
    }

    // Return one page per split, plus the relocated lower half if the root grows.
    private int ClaimParents(StorageTransaction transaction, List<PathEntry> path,
        Span<BTreeSplitParent> parents, Separator separator, CancellationToken cancellationToken)
    {
        for (int depth = path.Count - 1; depth >= 0; depth--)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (id, slot) = path[depth];
            ref var step = ref parents[depth];
            step.Handle = _storage.OpenPageForWrite(transaction, (PageId)id, _latch);
            var parent = OpenNode(step.Handle.Page.AsBodySpan(), id);
            step.Position = slot + 1;
            step.EntryCount = parent.EntryCount;
            EnsureSeparatorOrder(parent, id, step.Position, separator);
            int needed = BTreeNode.InternalEntrySize(separator.Key.Length, separator.Tiebreaker);
            // Repack only after the sibling allocations and last cancellation check.
            if (needed <= parent.FreeSpace || needed <= parent.FreeSpace + parent.OrphanedInternalBytes)
            {
                return path.Count - depth;
            }

            if (parent.EntryCount < 2)
            {
                throw InvariantViolated(id, string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.BTreeIndexSplitIndex, Name, id, parent.EntryCount));
            }
            step.Mid = ChooseInternalSplit(parent);
            separator = Separator.FromNode(parent, step.Mid);
            step.Promoted = separator;
        }

        return path.Count + 2;
    }

    // Read the final order without moving the original leaf or materializing its entries.
    private readonly ref struct SplitEntries
    {
        private readonly BTreeNode _leaf;
        private readonly int _at;
        private readonly BTreeNode.LeafEntry _incoming;
        private readonly int _added;
        private readonly int _tombstone;

        internal SplitEntries(BTreeNode leaf, int at, BTreeNode.LeafEntry incoming, bool replacing, int tombstone)
        {
            _leaf = leaf;
            _at = at;
            _incoming = incoming;
            _added = replacing ? 0 : 1;
            _tombstone = tombstone;
        }

        internal int Count => _leaf.EntryCount + _added;
        internal int IncomingIndex => _at;

        internal BTreeNode.LeafEntry this[int index]
        {
            get
            {
                if (index == _at) { return _incoming; }
                int slot = index < _at ? index : index - _added;
                var entry = _leaf.GetLeafEntry(slot);
                return slot == _tombstone
                    ? new BTreeNode.LeafEntry(entry.Position, _incoming.Position.Writer, entry.Payload)
                    : entry;
            }
        }
    }

    // Grow the lighter half from its end. Each step commits a cut boundary
    // on that side of the midpoint or crosses it. The last entry goes to
    // the lighter side, giving the nearer of the two cuts around the middle.
    private static int ChooseLeafSplit(SplitEntries entries)
    {
        int low = 0, high = entries.Count;
        int left = 0, right = 0;
        while (low < high)
        {
            // On an exact tie give the extra entry to the side of the insertion.
            if (left < right || left == right && entries.IncomingIndex <= low) { left += entries[low++].Footprint; }
            else { right += entries[--high].Footprint; }
        }
        return low;
    }

    private static bool IsBeforeSeparator(in BTreeSearchKey position, in BTreeSearchKey separator)
    {
        int comparison = position.Key.SequenceCompareTo(separator.Key);
        return comparison < 0 || comparison == 0 && BTreeEntryOrder.CompareTiebreakers(
            position, separator.Tiebreaker, separator.EntryReference, separator.Writer, separator.Step) < 0;
    }

    /// <summary>
    /// Uses the nearest upper separator as the leaf's high key. A strictly greater
    /// key proves this is the last leaf of the incoming key's run; an equal key with
    /// a reference, writer or step means the run can continue to the right.
    /// Retained separators remain valid fences after erase/purge, including when
    /// every entry in a neighbouring leaf has gone. No sibling-chain scan is needed.
    /// </summary>
    private bool IsEndOfRun(List<PathEntry> path, ReadOnlySpan<byte> key)
    {
        for (int i = path.Count - 1; i >= 0; i--)
        {
            var step = path[i];
            using var handle = _storage.PageManager.GetPage((PageId)step.PageId);
            var node = OpenNode(handle.Page.AsBodySpan(), step.PageId);
            int next = step.Slot + 1;
            if (next < node.EntryCount)
            {
                return key.SequenceCompareTo(node.GetKey(next)) < 0;
            }
        }

        return true; // No upper fence: the tree's rightmost leaf.
    }

    // Stage every directory read before changing the live body. A replacement leaves
    // out its old slot and inserts the new entry immediately after the copy.
    private static void CompactLeaf(BTreeNode leaf, int omit = -1, CancellationToken cancellationToken = default)
    {
        Span<byte> packed = stackalloc byte[leaf.Body.Length];
        var staging = BTreeNode.Initialize(packed, BTreeNode.LeafKind);
        staging.PrevLeaf = leaf.PrevLeaf;
        staging.NextLeaf = leaf.NextLeaf;
        for (int i = 0; i < leaf.EntryCount; i++)
        {
            if (i == omit) { continue; }
            leaf.GetLeafEntry(i).AppendTo(staging);
        }
        cancellationToken.ThrowIfCancellationRequested();
        packed.CopyTo(leaf.Body);
    }

    // Repacks an internal node whose removed children left bytes behind. Its content stays.
    private static void CompactInternal(BTreeNode node)
    {
        Span<byte> packed = stackalloc byte[node.Body.Length];
        var staging = BTreeNode.Initialize(packed, BTreeNode.InternalKind);
        staging.LeftmostChild = node.LeftmostChild;
        for (int i = 0; i < node.EntryCount; i++)
        {
            staging.InsertInternalEntry(i, node.GetSeparator(i), node.GetChild(i));
        }
        packed.CopyTo(node.Body);
    }

    /// <summary>
    /// Stages a split parent before promoting its separator. The first parent with room
    /// (or the fixed root) publishes first. As the recursion unwinds each caller installs
    /// its staged body without opening another page or checking cancellation again.
    /// </summary>
    private void InsertIntoParent(ReadOnlySpan<BTreeSplitParent> parents, ReadOnlySpan<StoragePageHandle> pages,
        BTreeNode left, Separator separator, long siblingId, BTreeNode sibling, CancellationToken cancellationToken)
    {
        if (parents.IsEmpty)
        {
            GrowRoot(pages[0], left, separator, siblingId, sibling, cancellationToken);
            return;
        }

        ref readonly var step = ref parents[^1];
        long parentId = (long)step.Handle.Id;
        var parent = OpenNode(step.Handle.Page.AsBodySpan(), parentId);
        if (step.Promoted is null)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (BTreeNode.InternalEntrySize(separator.Key.Length, separator.Tiebreaker) > parent.FreeSpace)
            { CompactInternal(parent); }
            parent.InsertInternalEntry(step.Position, separator.AsSearchKey(), siblingId);
            step.Handle.MarkDirty();
            return;
        }

        // The promoted separator's child becomes the right half's leftmost child.
        // Both byte-balanced halves have room for the incoming separator.
        cancellationToken.ThrowIfCancellationRequested();
        var rightHandle = pages[0];
        long rightId = (long)rightHandle.Id;
        int mid = step.Mid;
        int position = step.Position;
        byte[] buffer = ArrayPool<byte>.Shared.Rent(parent.Body.Length);
        try
        {
            var lower = BTreeNode.Initialize(buffer.AsSpan(0, parent.Body.Length), BTreeNode.InternalKind);
            var upper = BTreeNode.Initialize(rightHandle.Page.AsBodySpan(), BTreeNode.InternalKind);
            lower.LeftmostChild = parent.LeftmostChild;
            upper.LeftmostChild = parent.GetChild(mid);
            for (int i = 0; i < step.EntryCount; i++)
            {
                if (i == mid) { continue; }
                var half = i < mid ? lower : upper;
                half.InsertInternalEntry(half.EntryCount, parent.GetSeparator(i), parent.GetChild(i));
            }

            bool goesLeft = position <= mid;
            int targetPosition = goesLeft ? position : position - mid - 1;
            var target = goesLeft ? lower : upper;
            EnsureSeparatorOrder(target, goesLeft ? parentId : rightId, targetPosition, separator);
            target.InsertInternalEntry(targetPosition, separator.AsSearchKey(), siblingId);

            InsertIntoParent(parents[..^1], pages[1..], lower, step.Promoted, rightId, upper, cancellationToken);
            lower.Body.CopyTo(parent.Body);
            step.Handle.MarkDirty();
            rightHandle.MarkDirty();
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>
    /// The caller already owns the fixed root. Relocate its staged lower half to a
    /// new child, then reuse the scratch body for the new root over the two children.
    /// </summary>
    private static void GrowRoot(StoragePageHandle leftHandle, BTreeNode left, Separator separator,
        long siblingId, BTreeNode sibling, CancellationToken cancellationToken)
    {
        long leftId = (long)leftHandle.Id;
        left.Body.CopyTo(leftHandle.Page.AsBodySpan());
        if (left.IsLeaf) { sibling.PrevLeaf = leftId; }
        var root = BTreeNode.Initialize(left.Body, BTreeNode.InternalKind);
        root.LeftmostChild = leftId;
        root.InsertInternalEntry(0, separator.AsSearchKey(), siblingId);
        cancellationToken.ThrowIfCancellationRequested();
        leftHandle.MarkDirty();
    }

    /// <summary>
    /// Chooses the separator to promote: the first one at which the entries before it
    /// would exceed half the node's bytes. The left half then holds at most half the
    /// bytes, and the right half — everything after the promoted separator — less
    /// than half.
    /// </summary>
    private static int ChooseInternalSplit(in BTreeNode node)
    {
        int count = node.EntryCount;
        int total = 0;

        for (int i = 0; i < count; i++)
        {
            total += node.InternalEntryFootprint(i);
        }

        int half = total / 2;
        int kept = 0;
        int mid = 0;

        while (mid < count - 1)
        {
            int size = node.InternalEntryFootprint(mid);
            if (kept + size > half)
            {
                break;
            }

            kept += size;
            mid++;
        }

        return mid;
    }

    /// <summary>
    /// Fails a leaf split, in every build, unless its separator falls strictly after
    /// the last entry kept on the left and at or before the first entry moved right —
    /// the bound every descent relies on. Adjacent leaf entries always differ, so
    /// this holds for any sorted leaf; a failure means the leaf is out of order, and
    /// the caller's storage bracket rolls the split back.
    /// </summary>
    /// <exception cref="IndexException">The separator would not separate the two halves.</exception>
    private void EnsureLeafSeparator(in BTreeSearchKey lastLeft, in BTreeSearchKey firstRight,
        long leafId, int mid, Separator separator)
    {
        var bound = separator.AsSearchKey();

        if (!IsBeforeSeparator(lastLeft, bound) || IsBeforeSeparator(firstRight, bound))
        {
            throw InvariantViolated(
                leafId, string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.BTreeIndexEnsureLeafSeparatorIndex, Name, leafId, mid - 1, mid));
        }
    }

    /// <summary>
    /// Fails the split, in every build, when a separator inserted at
    /// <paramref name="position"/> would leave the directory unordered: separators
    /// are unique under the entry order, so each must be strictly greater than its
    /// left neighbour and strictly less than its right one. A misordered separator
    /// would be committed with the split and misroute lookups from then on, and there
    /// is no repair path for a persisted tree (#1152). The check runs on the original
    /// parent and, when that parent splits, again on its staged destination half.
    /// </summary>
    /// <exception cref="IndexException">The separator or its position would break the directory's order.</exception>
    private void EnsureSeparatorOrder(in BTreeNode node, long pageId, int position, Separator separator)
    {
        if (position < 0 || position > node.EntryCount)
        {
            throw InvariantViolated(
                pageId, string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.BTreeIndexEnsureSeparatorOrderIndex, Name, position, node.EntryCount, pageId));
        }

        var bound = separator.AsSearchKey();

        if ((position > 0 && node.CompareToSeparator(bound, position - 1) <= 0)
            || (position < node.EntryCount && node.CompareToSeparator(bound, position) >= 0))
        {
            throw InvariantViolated(pageId, string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.BTreeIndexEnsureSeparatorOrderIndex2, Name, pageId));
        }
    }

    /// <summary>
    /// Reports a split invariant the tree failed and returns the <see cref="IndexException"/> the
    /// insert fails with, for the caller to throw. The message names pages and positions, never a
    /// key, so the event carries it as is.
    /// </summary>
    private IndexException InvariantViolated(long pageId, string message)
    {
        IndexEventSource.Log.IndexInvariantViolated(_storage, Name, pageId, message);
        return new IndexException(message);
    }

    /// <summary>
    /// Overlays a node on a page body, checking the page is a node of this format
    /// first — PostgreSQL checks every B-tree page it reads the same way and reports a
    /// failure as index corruption (<c>nbtpage.c</c> <c>_bt_checkpage</c>,
    /// <c>ERRCODE_INDEX_CORRUPTED</c>). A tree is attached only after its root passed
    /// <see cref="EnsureFormat"/>, so a failure here means a damaged page or a pointer
    /// to one.
    /// </summary>
    /// <exception cref="IndexCorruptionException">The page is not a node of this format.</exception>
    private BTreeNode OpenNode(Span<byte> body, long pageId)
    {
        if (!BTreeNode.IsCurrentFormat(body))
        {
            int found = BTreeNode.ReadFormatVersion(body);
            IndexEventSource.Log.IndexCorruptionDetected(_storage, Name, pageId, found);
            throw new IndexCorruptionException(Name, pageId, found);
        }

        return new BTreeNode(body);
    }

    /// <summary>
    /// One step of an insert's descent: the internal node visited and the child slot
    /// taken (<c>-1</c> for the leftmost child).
    /// </summary>
    private readonly record struct PathEntry(long PageId, int Slot);

    private sealed class DebugView
    {
        private readonly global::Assimalign.Cohesion.Database.Indexing.BTreeIndex _target;

        public DebugView(global::Assimalign.Cohesion.Database.Indexing.BTreeIndex value)
        {
            _target = value;
        }

        public string Name => _target.Name;
        public global::Assimalign.Cohesion.Database.Indexing.IndexKind Kind => _target.Kind;
        public bool IsUnique => _target.IsUnique;
    }
}
