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
/// are opaque entry references (typically a page address or entry identity) supplied by the
/// model's storage layer.
/// </para>
/// <para>
/// An entry is identified by its key, its entry reference and its writer stamp, and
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
/// latch and resume by entry identity. Entry-level write conflicts are the lock manager's
/// job (unique keys) and the storage page write locks' job (everything else).
/// Deletes stamp entries. Pruning unlinks empty leaves under the exclusive latch.
/// Readers resume from a copied entry or separator, never a saved leaf page id.
/// </para>
/// <para>
/// The latch is a <see cref="StoragePageLatch"/>, and every page write goes through the storage
/// overloads that take it, so a storage transaction that changed the tree restores its pages
/// under the latch when it rolls back (#1371): a failed statement's bracket rollback rewrites
/// each page in place, and a cursor that read during it saw cleared leaves (an entry reference
/// of zero, an empty seek) and a root that was no node.
/// </para>
/// <para>
/// Entry order (#1194): keys repeat — secondary indexes repeat a value per row, and
/// every MVCC version adds an entry — so entries are ordered by their identity
/// <c>(key, entry reference, writer)</c> (<see cref="BTreeEntryOrder"/>), which is
/// unique, and separators carry as much of that identity as they need to separate
/// their neighbours. Every operation that targets one entry descends straight to
/// it; seeks start before the first entry of their key, at <c>(key, -inf)</c>.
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
    /// Entry-reference and writer-stamp tiebreakers are stored separately and do not count
    /// toward it. Keys exactly this long are accepted. The bound ensures a fresh node
    /// holds several entries, as required for splitting. Models can validate write keys
    /// against this limit before beginning a storage mutation.
    /// </remarks>
    public const int MaxKeyLength = 1024;

    /// <summary>The maximum leaf payload length, in bytes (1,024).</summary>
    public const int MaxPayloadLength = 1024;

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
    /// reference and writer already exists (a defect: entry identities are unique).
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
    /// Inserts a mapping for a transaction that goes on reading through a fixed snapshot.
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
    public async ValueTask InsertAsync(TransactionContext transaction, IndexKey key, ulong entryReference, ReadOnlyMemory<byte> payload,
        TransactionSnapshot? heldSnapshot, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(transaction);
        ValidatePayload(payload);

        if (key.Length > MaxKeyLength)
        {
            throw new IndexException(string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.BTreeIndexInsertAsyncIndex, key.Length, MaxKeyLength));
        }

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
            // Uniqueness is enforced against the LATEST state, not the begin
            // snapshot — snapshot-based checks would let two transactions that
            // began before each other's commit both insert (write skew). With the
            // key lock held, any live entry (deleter stamp zero) is either
            // committed or our own: uncommitted others are excluded by the lock,
            // and aborted writers' entries were physically reverted by rollback.
            InsertCore(storageTransaction, key.Encoded.Span, entryReference, transaction.Sequence.Value, 0, payload.Span,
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
    /// The caller's write locks decide the record version the reference names, and the caller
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
    /// <returns>A task representing the delete.</returns>
    public async ValueTask DeleteAsync(TransactionContext transaction, IndexKey key, ulong entryReference, CancellationToken cancellationToken = default)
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
            // The reference's live mapping — tombstone it under the transaction's
            // write scope. No match: nothing to delete. The caller knows the key and
            // the reference but not the writer; the live version is the reference's
            // newest (TryFindNewestEntry), so the lookup starts after the reference's
            // last version and reads backward.
            if (TryFindNewestEntry(
                key.Encoded.Span,
                entryReference,
                EntryMatch.LiveOf(entryReference),
                out long leafId,
                out int index))
            {
                using var writable = _storage.OpenPageForWrite(storageTransaction, (PageId)leafId, _latch);
                var writableNode = OpenNode(writable.Page.AsBodySpan(), leafId);
                writableNode.SetDeleter(index, transaction.Sequence.Value);
                writable.MarkDirty();
                if (_pruneQueue is not null && IsWorthMeasuring(writableNode, index)
                    && !_pruneQueue.Contains(leafId) && writableNode.IsMostlyDead(out ulong newest))
                {
                    _pruneQueue.Add(_objectId, Name, leafId, CopyPosition(writableNode, index), newest);
                }
            }
        }
        finally
        {
            _latch.ExitWrite();
        }
    }

    // Measuring a leaf reads all of its entries. A delete that ends a run of dead entries is
    // the one that can complete a dead leaf; the odd stride also meets leaves whose dead
    // entries lie apart, every second one included.
    private static bool IsWorthMeasuring(in BTreeNode leaf, int deleted)
        => deleted % measureStride == 0
            || (deleted == 0 || leaf.GetDeleter(deleted - 1) != 0)
                && (deleted == leaf.EntryCount - 1 || leaf.GetDeleter(deleted + 1) != 0);

    private static Separator CopyPosition(in BTreeNode leaf, int index)
        => new(leaf.GetKey(index).ToArray(), BTreeTiebreaker.Entry, leaf.GetEntryReference(index), leaf.GetWriter(index));

    /// <summary>
    /// Opens a cursor over the specified key range, positioned before the first match.
    /// </summary>
    /// <remarks>
    /// Entries with equal keys are returned in entry-reference order (reversed when
    /// <paramref name="reverse"/> is true), with writer stamps breaking reference ties.
    /// Opening reads no pages. Keep the transaction alive throughout enumeration and
    /// collect mutation targets before applying writes; see <see cref="BTreeCursor"/>.
    /// </remarks>
    /// <param name="transaction">The transaction whose snapshot reads resolve through.</param>
    /// <param name="range">The key range to scan.</param>
    /// <param name="reverse">Whether to scan in descending key order.</param>
    /// <param name="cancellationToken">Cancellation token for opening and reading the cursor.</param>
    /// <returns>A cursor over the visible entries in the range.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="transaction"/> is null.</exception>
    /// <exception cref="OperationCanceledException">The operation is canceled.</exception>
    public BTreeCursor OpenCursor(TransactionContext transaction, IndexKeyRange range, bool reverse = false, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(transaction);
        cancellationToken.ThrowIfCancellationRequested();
        return OpenCursor(transaction.Snapshot, range, reverse, cancellationToken);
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
    /// <paramref name="reverse"/> is true), with writer stamps breaking reference ties.
    /// Opening reads no pages. The caller retains the snapshot pin throughout enumeration;
    /// see <see cref="BTreeCursor"/> for mutation and lifetime requirements.
    /// </remarks>
    /// <param name="snapshot">The visibility snapshot entries filter through.</param>
    /// <param name="range">The key range to scan.</param>
    /// <param name="reverse">Whether to scan in descending key order.</param>
    /// <param name="cancellationToken">Cancellation token for opening and reading the cursor.</param>
    /// <returns>A cursor over the visible entries in the range.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="snapshot"/> is null.</exception>
    /// <exception cref="OperationCanceledException">The operation is canceled.</exception>
    public BTreeCursor OpenCursor(TransactionSnapshot snapshot, IndexKeyRange range, bool reverse = false, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        cancellationToken.ThrowIfCancellationRequested();
        return new BTreeCursor(this, snapshot, range, reverse, cancellationToken);
    }

    /// <summary>Locks a unique key and finds its live entry in the latest index state.</summary>
    /// <remarks>
    /// Acquires the key's Exclusive entry lock before taking the tree's read latch. The lock
    /// belongs to the transaction until commit or rollback, keeping the result stable for its
    /// decision. Call before entering a physical apply bracket; pre-held locks are re-granted.
    /// No snapshot filter is applied: a live entry is committed or belongs to this transaction.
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
    public async ValueTask<ulong?> FindLiveEntryAsync(TransactionContext transaction, IndexKey key, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(transaction);
        cancellationToken.ThrowIfCancellationRequested();
        if (!IsUnique) { throw new InvalidOperationException(ErrorMessages.LiveLookupRequiresUnique); }
        if (_lockManager is not null)
        {
            await _lockManager.AcquireAsync(transaction.Sequence, LockResource.Entry(_objectId, key.Hash()),
                LockMode.Exclusive, cancellationToken).ConfigureAwait(false);
        }
        _latch.EnterRead();
        try
        {
            if (!TryFindEntry(BTreeSearchKey.AtKey(key.Encoded.Span), EntryMatch.Live, out long leafId, out int index)) { return null; }
            using var handle = _storage.PageManager.GetPage((PageId)leafId);
            return OpenNode(handle.Page.AsBodySpan(), leafId).GetEntryReference(index);
        }
        finally { _latch.ExitRead(); }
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
    /// reference and writer already exists (a defect: entry identities are unique).
    /// </exception>
    public ValueTask InsertVersionAsync(StorageTransaction transaction, IndexKey key, ulong entryReference, TransactionSequence writer, TransactionSequence deleter, CancellationToken cancellationToken = default)
        => InsertVersionAsync(transaction, key, entryReference, writer, deleter, ReadOnlyMemory<byte>.Empty, cancellationToken);

    /// <summary>Inserts a payload-bearing version with explicit stamps inside a physical bracket.</summary>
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
    {
        ArgumentNullException.ThrowIfNull(transaction);
        ValidatePayload(payload);
        cancellationToken.ThrowIfCancellationRequested();

        if (key.Length > MaxKeyLength)
        {
            throw new IndexException(string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.BTreeIndexInsertAsyncIndex, key.Length, MaxKeyLength));
        }

        _latch.EnterWrite();
        try
        {
            InsertCore(transaction, key.Encoded.Span, entryReference, writer.Value, deleter.Value, payload.Span, cancellationToken: cancellationToken);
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
    /// <exception cref="IndexException">The payload is too large, or the newest mapping has a writer or deleter stamp.</exception>
    /// <exception cref="StorageTransactionException">Another physical bracket holds a page write lock, including for an identical payload.</exception>
    /// <exception cref="OperationCanceledException">The operation is canceled.</exception>
    public ValueTask<bool> ReplacePayloadAsync(StorageTransaction transaction, IndexKey key, ulong entryReference,
        ReadOnlyMemory<byte> payload, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(transaction);
        ValidatePayload(payload);
        cancellationToken.ThrowIfCancellationRequested();
        _latch.EnterWrite();
        try { return new(ReplacePhysicalPayload(transaction, key, entryReference, payload, cancellationToken)); }
        finally { _latch.ExitWrite(); }
    }

    private bool ReplacePhysicalPayload(StorageTransaction transaction, IndexKey key, ulong entryReference,
        ReadOnlyMemory<byte> payload, CancellationToken cancellationToken)
    {
        if (!TryFindNewestEntry(key.Encoded.Span, entryReference, EntryMatch.AnyOf(entryReference), out long leafId, out int at))
        { return false; }
        using (var handle = _storage.PageManager.GetPage((PageId)leafId))
        {
            var leaf = OpenNode(handle.Page.AsBodySpan(), leafId);
            if (leaf.GetWriter(at) != 0 || leaf.GetDeleter(at) != 0)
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

        int needed = BTreeNode.LeafEntrySize(key.Length, payload.Length);
        int old = BTreeNode.LeafEntrySize(key.Length, oldPayload.Length) + BTreeNode.DirectorySlotSize;
        if (needed <= node.FreeSpace + node.OrphanedLeafBytes + old)
        {
            ReplaceLeafPayload(node, at, key.Encoded.Span, entryReference, payload.Span, cancellationToken);
            writable.MarkDirty();
            return true;
        }

        cancellationToken.ThrowIfCancellationRequested();
        var position = BTreeSearchKey.AtEntry(key.Encoded.Span, entryReference, 0);
        var path = new List<PathEntry>();
        Descend(position, path);
        SplitLeaf(transaction, path, writable, at, position, 0, payload.Span, cancellationToken, replacing: true);
        return true;
    }

    private static void ReplaceLeafPayload(BTreeNode leaf, int at, ReadOnlySpan<byte> key,
        ulong entryReference, ReadOnlySpan<byte> payload, CancellationToken cancellationToken)
    {
        int needed = BTreeNode.LeafEntrySize(key.Length, payload.Length);
        bool compact = needed > leaf.FreeSpace + BTreeNode.DirectorySlotSize;
        // Stage compaction before removal: allocation, entry-access probes and validation
        // must all finish while the old entry is still readable. Only bounded span writes
        // follow the final cancellation check, under the caller's single write handle.
        Span<byte> packed = compact ? stackalloc byte[leaf.Body.Length] : default;
        if (compact)
        {
            var staging = BTreeNode.Initialize(packed, BTreeNode.LeafKind);
            staging.PrevLeaf = leaf.PrevLeaf;
            staging.NextLeaf = leaf.NextLeaf;
            for (int i = 0; i < leaf.EntryCount; i++)
            {
                if (i == at) { continue; }
                staging.InsertLeafEntry(staging.EntryCount, leaf.GetKey(i), leaf.GetEntryReference(i),
                    leaf.GetWriter(i), leaf.GetDeleter(i), leaf.GetPayload(i));
            }
        }
        cancellationToken.ThrowIfCancellationRequested();
        leaf.RemoveLeafEntry(at);
        if (compact) { packed.CopyTo(leaf.Body); }
        leaf.InsertLeafEntry(at, key, entryReference, 0, 0, payload);
    }

    private static void ValidatePayload(ReadOnlyMemory<byte> payload)
    {
        if (payload.Length > MaxPayloadLength)
        { throw new IndexException(string.Format(System.Globalization.CultureInfo.CurrentCulture,
            ErrorMessages.PayloadTooLarge, payload.Length, MaxPayloadLength)); }
    }

    /// <summary>
    /// Physically removes the entry mapping <paramref name="key"/> to
    /// <paramref name="entryReference"/> when its writer stamp equals
    /// <paramref name="writer"/> — the logical undo of an aborted writer's insert.
    /// Runs inside the given physical bracket (an undo executes while the aborting
    /// transaction still holds its locks, outside any statement bracket). A no-op
    /// when no matching entry exists (undo is idempotent by construction).
    /// </summary>
    /// <param name="transaction">The physical storage bracket the undo rides.</param>
    /// <param name="key">The key of the entry to remove.</param>
    /// <param name="entryReference">The entry reference the key maps to.</param>
    /// <param name="writer">The writer stamp the entry must carry to be removed.</param>
    /// <param name="cancellationToken">Cancellation token for the operation.</param>
    /// <returns>A task representing the undo.</returns>
    public ValueTask EraseAsync(StorageTransaction transaction, IndexKey key, ulong entryReference, TransactionSequence writer, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(transaction);
        cancellationToken.ThrowIfCancellationRequested();

        _latch.EnterWrite();
        try
        {
            // The full identity is known: the descent lands on the entry's leaf.
            if (TryFindEntry(
                BTreeSearchKey.AtEntry(key.Encoded.Span, entryReference, writer.Value),
                EntryMatch.WrittenBy(entryReference, writer.Value),
                out long leafId,
                out int index))
            {
                using var writable = _storage.OpenPageForWrite(transaction, (PageId)leafId, _latch);
                var writableNode = OpenNode(writable.Page.AsBodySpan(), leafId);
                writableNode.RemoveLeafEntry(index);
                writable.MarkDirty();
                if (writableNode.EntryCount == 0)
                {
                    _pruneQueue?.Add(_objectId, Name, leafId,
                        new Separator(key.Encoded.Span.ToArray(), BTreeTiebreaker.Entry, entryReference, writer.Value), 0);
                }
            }
        }
        finally
        {
            _latch.ExitWrite();
        }

        return default;
    }

    /// <summary>
    /// Clears the deleter stamp of the entry mapping <paramref name="key"/> to
    /// <paramref name="entryReference"/> when it equals <paramref name="deleter"/> —
    /// the logical undo of an aborted writer's tombstone. Runs inside the given
    /// physical bracket; a no-op when no matching entry exists.
    /// </summary>
    /// <param name="transaction">The physical storage bracket the undo rides.</param>
    /// <param name="key">The key of the tombstoned entry.</param>
    /// <param name="entryReference">The entry reference the key maps to.</param>
    /// <param name="deleter">The deleter stamp the entry must carry to be cleared.</param>
    /// <param name="cancellationToken">Cancellation token for the operation.</param>
    /// <returns>A task representing the undo.</returns>
    public ValueTask ClearDeleterAsync(StorageTransaction transaction, IndexKey key, ulong entryReference, TransactionSequence deleter, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(transaction);
        cancellationToken.ThrowIfCancellationRequested();

        _latch.EnterWrite();
        try
        {
            // The deleter is not part of the order: look among the reference's
            // versions, newest first — the only one an aborted deleter can have
            // stamped is the reference's newest (TryFindNewestEntry).
            if (TryFindNewestEntry(
                key.Encoded.Span,
                entryReference,
                EntryMatch.DeletedBy(entryReference, deleter.Value),
                out long leafId,
                out int index))
            {
                using var writable = _storage.OpenPageForWrite(transaction, (PageId)leafId, _latch);
                var writableNode = OpenNode(writable.Page.AsBodySpan(), leafId);
                writableNode.SetDeleter(index, 0);
                writable.MarkDirty();
            }
        }
        finally
        {
            _latch.ExitWrite();
        }

        return default;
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

    /// <summary>
    /// Copies a bounded batch, re-descending strictly past the last examined identity.
    /// Invisible entries consume the examination limit; no physical position survives a call.
    /// </summary>
    internal void ReadCursorBatch(BTreeCursor cursor, CancellationToken cancellationToken)
    {
        // Order: transaction/key locks (if any) -> tree latch -> page pin/pool monitor.
        // Never acquire a transaction lock or await under the tree latch. Rollback takes
        // the same latch exclusively; all page handles leave before the shared hold does.
        _latch.EnterRead(cancellationToken);
        try
        {
            bool reverse = cursor.Reverse;
            var range = cursor.Range;
            var continuation = cursor.Continuation;
            var boundary = cursor.Boundary;
            var bound = reverse ? range.End : range.Start;
            ReadOnlySpan<byte> boundKey = bound.HasValue ? bound.Value.Encoded.Span : default;
            var position = boundary is not null ? boundary.AsSearchKey() : continuation is { } last
                ? BTreeSearchKey.AtEntry(last.Key, last.EntryReference, last.Writer)
                : (reverse ? range.IsEndInclusive : !range.IsStartInclusive)
                    ? BTreeSearchKey.AfterKey(boundKey) : BTreeSearchKey.AtKey(boundKey);
            long leafId = DescendWithFence(position, bound.HasValue || continuation.HasValue || boundary is not null,
                reverse, cursor, cancellationToken, out var leafBoundary);
            int examined = 0;
            bool firstLeaf = true;

            while (leafId >= 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                using var handle = _storage.PageManager.GetPage((PageId)leafId);
                cursor.PagesVisited++;
                var node = OpenNode(handle.Page.AsBodySpan(), leafId);
                int index = reverse ? node.EntryCount - 1 : 0;
                if (firstLeaf && (bound.HasValue || continuation.HasValue || boundary is not null))
                {
                    index = node.FindLowerBound(position);
                    if (reverse) { index--; }
                    else if (boundary is null && continuation.HasValue && index < node.EntryCount && node.CompareToEntry(position, index) == 0) { index++; }
                }
                if (index < 0 || index >= node.EntryCount)
                {
                    // Undo can leave arbitrarily long chains of empty leaves. Yield after
                    // one empty leaf. A separator is a logical fence even after its source
                    // entry is erased: resume at it, never at a retained physical page id.
                    // On a later leaf we have made identity progress; the next descent can
                    // move past that exhausted leaf's fence before visiting the empty chain.
                    if (firstLeaf)
                    {
                        cursor.Continuation = null;
                        if (leafBoundary is { } fence)
                        {
                            cursor.Boundary = CopyFence(fence);
                            cursor.PagesVisited++;
                        }
                        else { cursor.Boundary = null; }
                        cursor.Completed = leafBoundary is null;
                    }
                    return;
                }
                firstLeaf = false;
                int lastExamined = -1;
                bool lastVisible = false;
                for (; index >= 0 && index < node.EntryCount; index += reverse ? -1 : 1)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var key = node.GetKey(index);
                    if (IsPastEnd(key, range, reverse))
                    {
                        cursor.Completed = true;
                        return;
                    }
                    cursor.EntriesExamined++;
                    examined++;
                    bool visible = IsEntryVisible(node, index, cursor.Snapshot);
                    lastExamined = index;
                    lastVisible = visible;
                    if (visible || examined == BTreeCursor.ExaminationLimit)
                    {
                        // Own the key before releasing the pin. Keep an invisible identity
                        // only at the work boundary, so long dead runs allocate per batch.
                        var entry = new BTreeCursor.Entry(key.ToArray(), node.GetEntryReference(index), node.GetWriter(index));
                        cursor.Continuation = entry;
                        cursor.Boundary = null;
                        if (visible) { cursor.Add(entry, node.GetPayload(index)); }
                    }
                    if (cursor.Count == (cursor.BatchSizeOverride > 0 ? cursor.BatchSizeOverride : cursor.ReadLimit) ||
                        examined == BTreeCursor.ExaminationLimit)
                    {
                        // The next entry can already show that this one was the last. A lookup with
                        // one result then needs no second descent.
                        int next = index + (reverse ? -1 : 1);
                        cursor.Completed = next >= 0 && next < node.EntryCount
                            ? IsPastEnd(node.GetKey(next), range, reverse) : (reverse ? node.PrevLeaf : node.NextLeaf) < 0;
                        return;
                    }
                }
                if (lastExamined >= 0 && !lastVisible)
                {
                    cursor.Continuation = new BTreeCursor.Entry(node.GetKey(lastExamined).ToArray(),
                        node.GetEntryReference(lastExamined), node.GetWriter(lastExamined));
                    cursor.Boundary = null;
                }
                leafId = reverse ? node.PrevLeaf : node.NextLeaf;
            }
            cursor.Completed = true;
        }
        finally { _latch.ExitRead(); }
    }

    private static bool IsPastEnd(ReadOnlySpan<byte> key, in IndexKeyRange range, bool reverse)
    {
        if ((reverse ? range.Start : range.End) is not { } end) { return false; }
        int comparison = key.SequenceCompareTo(end.Encoded.Span);
        return (reverse ? comparison < 0 : comparison > 0) ||
            comparison == 0 && !(reverse ? range.IsStartInclusive : range.IsEndInclusive);
    }

    private Separator CopyFence((long PageId, int Slot) fence)
    {
        using var page = _storage.PageManager.GetPage((PageId)fence.PageId);
        return Separator.FromNode(OpenNode(page.Page.AsBodySpan(), fence.PageId), fence.Slot);
    }

    private long DescendWithFence(in BTreeSearchKey position, bool bounded, bool reverse, BTreeCursor? cursor,
        CancellationToken cancellationToken, out (long PageId, int Slot)? leafBoundary)
    {
        long current = RootPageId;
        leafBoundary = null;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var handle = _storage.PageManager.GetPage((PageId)current);
            if (cursor is not null) { cursor.PagesVisited++; }
            var node = OpenNode(handle.Page.AsBodySpan(), current);
            if (node.IsLeaf) { return current; }
            int slot = bounded ? node.FindChildSlot(position) : reverse ? node.EntryCount - 1 : -1;
            // Reverse positions are exclusive (an inclusive upper key uses +inf).
            // Equality with a separator therefore belongs in its left child.
            if (bounded && reverse && slot >= 0 && node.CompareToSeparator(position, slot) == 0) { slot--; }
            int fence = reverse ? slot : slot + 1;
            if (fence >= 0 && fence < node.EntryCount) { leafBoundary = (current, fence); }
            current = node.GetChildAt(slot);
        }
    }

    /// <summary>
    /// Whether the key has a live entry (deleter stamp zero) in the LATEST state —
    /// the unique check, which runs under the key's exclusive lock. A key's live
    /// version can sit anywhere among its dead ones, so the check reads the key's
    /// entries from <c>(key, -inf)</c> until it finds a live one or passes the key:
    /// one descent, then a walk over the run on consecutive leaves. Bounding that
    /// walk needs dead versions pruned (#1195).
    /// </summary>
    private bool HasLiveEntry(ReadOnlySpan<byte> key) => TryFindEntry(BTreeSearchKey.AtKey(key), EntryMatch.Live, out _, out _);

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
        int first = at;
        if (insertionLeaf)
        {
            while (first > 0 && node.GetKey(first - 1).SequenceEqual(position.Key))
            {
                cancellationToken.ThrowIfCancellationRequested();
                first--;
            }
        }
        StoragePageHandle? writable = null;
        try
        {
            for (int index = first; index < node.EntryCount && node.GetKey(index).SequenceEqual(position.Key);)
            {
                cancellationToken.ThrowIfCancellationRequested();
                ulong deleter = node.GetDeleter(index);
                if (deleter == 0) { throw new IndexUniqueViolationException(Name, new IndexKey(position.Key.ToArray())); }
                // The snapshot shows its owner's own deletes, so an entry that it still shows was deleted by another.
                if (heldSnapshot is not null && IsEntryVisible(node, index, heldSnapshot)) { hiddenDeleter = new TransactionSequence(deleter); }
                if (deleter >= bound.Value) { index++; continue; }
                if (writable is null)
                {
                    writable = _storage.OpenPageForWrite(transaction, (PageId)leafId, _latch);
                    node = OpenNode(writable.Page.AsBodySpan(), leafId);
                }
                node.RemoveLeafEntry(index);
                if (index < at) { at--; }
            }
        }
        finally
        {
            writable?.MarkDirty();
            writable?.Dispose();
        }
        return (at, previous, next, left, right);
    }

    /// <summary>
    /// Finds the first entry at or after <paramref name="start"/> that still shares
    /// its prefix — the key, plus the entry reference and writer when
    /// <paramref name="start"/> names them — and that <paramref name="match"/>
    /// accepts. The descent lands on the leaf whose range holds
    /// <paramref name="start"/>; the walk follows the leaf chain until an entry leaves
    /// the prefix. For a full identity that is at most one entry (identities are
    /// unique); for a key, its whole run (a reference's versions are read newest
    /// first instead, <see cref="TryFindNewestEntry"/>). The caller holds the tree
    /// latch, so the returned position stays valid while it acts on it.
    /// </summary>
    private bool TryFindEntry(in BTreeSearchKey start, in EntryMatch match, out long leafId, out int index)
    {
        leafId = Descend(start, null);
        bool firstLeaf = true;

        while (leafId >= 0)
        {
            long nextLeaf;

            using (var handle = _storage.PageManager.GetPage((PageId)leafId))
            {
                var node = OpenNode(handle.Page.AsBodySpan(), leafId);
                nextLeaf = node.NextLeaf;
                index = firstLeaf ? node.FindLowerBound(start) : 0;
                firstLeaf = false;

                for (; index < node.EntryCount; index++)
                {
                    if (!SharesPrefix(node, index, start))
                    {
                        leafId = -1;
                        index = -1;
                        return false; // walked past the prefix
                    }

                    if (match.Accepts(node, index))
                    {
                        return true;
                    }
                }
            }

            leafId = nextLeaf; // the prefix may continue on the next leaf
        }

        index = -1;
        return false;
    }

    /// <summary>
    /// Finds the newest version of <paramref name="entryReference"/> under
    /// <paramref name="key"/> that <paramref name="match"/> accepts, reading the
    /// reference's versions from the last one backward: the descent goes to the
    /// position after the reference's last version
    /// (<see cref="BTreeSearchKey.AfterReference"/>), and the walk follows the leaf
    /// chain leftward until an entry leaves the reference.
    /// </summary>
    /// <remarks>
    /// The newest version is the one delete and clear-deleter want. A record slot holds
    /// one version at a time, and an engine reuses a slot under the same key only after
    /// the version purge reclaimed the slot's previous version, which needs that
    /// version's deleter committed below every active transaction. Every version of a
    /// reference but the newest therefore carries a committed deleter: the newest is
    /// the only one that can be live, and the only one an in-flight or aborting deleter
    /// can have stamped. The lookup is then one descent, however many dead versions a
    /// reused slot has left under the key until they are pruned (#1195). When the
    /// newest does not match — a replayed or stale undo, which is a no-op — the walk
    /// reads the older versions too, so the result never depends on that invariant;
    /// only the cost does.
    /// </remarks>
    private bool TryFindNewestEntry(ReadOnlySpan<byte> key, ulong entryReference, in EntryMatch match, out long leafId, out int index)
    {
        var end = BTreeSearchKey.AfterReference(key, entryReference);
        var prefix = BTreeSearchKey.AtReference(key, entryReference);
        leafId = Descend(end, null);
        bool firstLeaf = true;

        while (leafId >= 0)
        {
            long previousLeaf;

            using (var handle = _storage.PageManager.GetPage((PageId)leafId))
            {
                var node = OpenNode(handle.Page.AsBodySpan(), leafId);
                previousLeaf = node.PrevLeaf;

                // On the first leaf, the entries before the end position; on every
                // earlier leaf, all of them. An undo can leave a leaf empty, and the
                // walk then simply moves on to the leaf before it.
                index = (firstLeaf ? node.FindLowerBound(end) : node.EntryCount) - 1;
                firstLeaf = false;

                for (; index >= 0; index--)
                {
                    if (!SharesPrefix(node, index, prefix))
                    {
                        leafId = -1;
                        index = -1;
                        return false; // walked past the reference's first version
                    }

                    if (match.Accepts(node, index))
                    {
                        return true;
                    }
                }
            }

            leafId = previousLeaf; // the reference's versions may continue on the leaf before
        }

        index = -1;
        return false;
    }

    /// <summary>
    /// Whether leaf entry <paramref name="index"/> lies inside the prefix
    /// <paramref name="start"/> names: the same key, and the same entry reference and
    /// writer as far as <paramref name="start"/> carries them.
    /// </summary>
    private static bool SharesPrefix(in BTreeNode node, int index, in BTreeSearchKey start)
    {
        if (!node.GetKey(index).SequenceEqual(start.Key))
        {
            return false;
        }

        return start.Tiebreaker switch
        {
            BTreeTiebreaker.Reference => node.GetEntryReference(index) == start.EntryReference,
            BTreeTiebreaker.Entry => node.GetEntryReference(index) == start.EntryReference && node.GetWriter(index) == start.Writer,
            _ => true,
        };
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

    private void InsertCore(StorageTransaction transaction, ReadOnlySpan<byte> key, ulong entryReference, ulong writer, ulong deleter,
        ReadOnlySpan<byte> payload,
        bool unique = false, TransactionSequence pruneBound = default, CancellationToken cancellationToken = default, bool prune = false,
        TransactionSnapshot? heldSnapshot = null)
    {
        var position = BTreeSearchKey.AtEntry(key, entryReference, writer);
        var path = new List<PathEntry>();
        long leafId = Descend(position, path);
        int? cachedAt = unique ? CheckUniqueAndPrune(transaction, position, leafId, pruneBound, heldSnapshot, cancellationToken) : null;

        cancellationToken.ThrowIfCancellationRequested();
        bool fits;
        bool fitsAfterCompaction;
        int at;

        using (var handle = _storage.PageManager.GetPage((PageId)leafId))
        {
            var node = OpenNode(handle.Page.AsBodySpan(), leafId);

            // An entry's identity is unique — the order is total only because it
            // is, and a separator can only fall between two different entries.
            // An equal entry would be in this leaf, at the insert position.
            // PostgreSQL treats a duplicate heap TID the same way, as corruption
            // (nbtsearch.c, _bt_binsrch_insert).
            at = cachedAt ?? node.FindLowerBound(position);
            if (at < node.EntryCount && node.CompareToEntry(position, at) == 0)
            {
                throw new IndexException(
                    string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.BTreeIndexInsertCoreIndex, Name, entryReference, writer));
            }

            int needed = BTreeNode.LeafEntrySize(key.Length, payload.Length);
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
            fitsAfterCompaction = PruneFullLeaf(OpenNode(writable.Page.AsBodySpan(), leafId),
                BTreeNode.LeafEntrySize(key.Length, payload.Length), (unique ? pruneBound : _pruneBound()).Value, ref at);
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
            RebuildLeaf(ref writableNode, writableNode.EntryCount, writableNode.PrevLeaf, writableNode.NextLeaf);
        }

        writableNode.InsertLeafEntry(at, key, entryReference, writer, deleter, payload);
        writable.MarkDirty();
    }

    private static bool PruneFullLeaf(BTreeNode leaf, int needed, ulong bound, ref int at)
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
        DescentStarted?.Invoke();
        long current = RootPageId;

        while (true)
        {
            using var handle = _storage.PageManager.GetPage((PageId)current);
            var node = OpenNode(handle.Page.AsBodySpan(), current);

            if (node.IsLeaf)
            {
                return current;
            }

            int slot = node.FindChildSlot(key);
            path?.Add(new PathEntry(current, slot));
            current = node.GetChildAt(slot);
        }
    }

    private void SplitLeaf(StorageTransaction transaction, List<PathEntry> parentPath, StoragePageHandle leafHandle,
        int at, in BTreeSearchKey position, ulong deleter, ReadOnlySpan<byte> payload,
        CancellationToken cancellationToken, bool replacing = false)
    {
        long leafId = (long)leafHandle.Id;
        int incomingSize = BTreeNode.LeafEntrySize(position.Key.Length, payload.Length);
        var leaf = OpenNode(leafHandle.Page.AsBodySpan(), leafId);
        int count = leaf.EntryCount;
        if (count < 2)
        {
            // A compacted leaf with fewer than two entries always has room for one more.
            throw InvariantViolated(leafId, string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.BTreeIndexSplitLeafIndex, Name, leafId, count));
        }

        bool endOfRun = at == count && leaf.GetKey(0).SequenceEqual(position.Key)
            && (leaf.NextLeaf < 0 || IsEndOfRun(parentPath, position.Key));
        int mid = ChooseLeafSplit(leaf, at, endOfRun, position, incomingSize, replacing);
        var separator = BTreeEntryOrder.BuildSeparator(leaf, mid - 1, mid);
        EnsureLeafSeparator(leaf, leafId, mid, separator);
        bool goesLeft = IsBeforeSeparator(position, separator.AsSearchKey());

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
            for (int i = 0; i < count; i++)
            {
                if (replacing && i == at) { continue; }
                var half = i < mid ? left : sibling;
                half.InsertLeafEntry(half.EntryCount, leaf.GetKey(i), leaf.GetEntryReference(i),
                    leaf.GetWriter(i), leaf.GetDeleter(i), leaf.GetPayload(i));
            }

            // Include the incoming entry before publication. A retry on the live
            // tree would introduce another fallible pin and cancellation point.
            var target = goesLeft ? left : sibling;
            if (incomingSize > target.FreeSpace)
            {
                throw InvariantViolated(leafId, string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.BTreeIndexSplitLeafIndex, Name, leafId, count));
            }
            target.InsertLeafEntry(goesLeft ? at : at - mid, position.Key, position.EntryReference, position.Writer, deleter, payload);

            InsertIntoParent(parents, pages.AsSpan(1), left, separator, siblingId, sibling, cancellationToken);
            staged.CopyTo(leaf.Body);
            if (nextHandle is not null)
            {
                next.PrevLeaf = siblingId;
                nextHandle.MarkDirty();
            }
            leafHandle.MarkDirty();
            siblingHandle.MarkDirty();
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
            if (needed > parent.FreeSpace && needed <= parent.FreeSpace + parent.OrphanedInternalBytes)
            {
                CompactInternal(parent);
                step.Handle.MarkDirty();
            }
            if (needed <= parent.FreeSpace)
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

    /// <summary>
    /// Chooses where a full leaf splits: the number of entries that stay on the left.
    /// Appends to the tree, or to a leaf containing only the incoming key whose
    /// upper fence proves its duplicate run ends here, keep the last existing entry
    /// on the right to supply that side of the separator. Since the insertion slot
    /// is after every entry, equality with the first key proves the whole page,
    /// including the new item, has one value. These choices are retained when the
    /// incoming entry fits its half; otherwise the nearest midpoint admitting it
    /// is chosen by entry footprints, since orphaned bytes do not survive a split.
    /// This adapts PostgreSQL's rightmost and
    /// single-value strategies (<c>nbtsplitloc.c:287-292,971,987-1033</c>): its
    /// single-value strategy also requires the whole page, including the new item,
    /// to contain duplicates. Both existing halves must be nonempty; the incoming
    /// entry is staged on the selected side.
    /// </summary>
    private static int ChooseLeafSplit(in BTreeNode leaf, int at, bool endOfRun,
        in BTreeSearchKey position, int incomingSize, bool replacing)
    {
        int count = leaf.EntryCount;
        int preferred = endOfRun || at == count && leaf.NextLeaf < 0 ? count - 1 : count / 2;
        int total = 0;
        int preferredLeft = 0;
        for (int i = 0; i < count; i++)
        {
            int size = BTreeNode.LeafEntrySize(leaf.GetKey(i).Length, leaf.GetPayload(i).Length) + BTreeNode.DirectorySlotSize;
            // A replacement discounts the old entry on whichever half it lands in.
            if (replacing && i == at) { size = 0; }
            total += size;
            if (i < preferred) { preferredLeft += size; }
        }
        int incoming = incomingSize + BTreeNode.DirectorySlotSize;
        int capacity = leaf.Body.Length - 32;
        if (FitsLeafHalf(leaf, preferred, at, position, preferredLeft, total, incoming, capacity)) { return preferred; }

        int best = preferred;
        int distance = int.MaxValue;
        int left = 0;
        for (int mid = 1; mid < count; mid++)
        {
            int i = mid - 1;
            if (!replacing || i != at)
            { left += BTreeNode.LeafEntrySize(leaf.GetKey(i).Length, leaf.GetPayload(i).Length) + BTreeNode.DirectorySlotSize; }
            int candidateDistance = Math.Abs(mid - count / 2);
            if (candidateDistance < distance && FitsLeafHalf(leaf, mid, at, position, left, total, incoming, capacity))
            {
                best = mid;
                distance = candidateDistance;
            }
        }
        // A fitting cut exists. If the cut at the incoming slot sends it
        // to an overfull side, move one entry to the other side and send it
        // there instead. That side held less than one incoming footprint and
        // now needs at most three maximum footprints (3 * 2,078 < 8,064).
        return best;
    }

    private static bool FitsLeafHalf(in BTreeNode leaf, int mid, int at, in BTreeSearchKey position,
        int left, int total, int incoming, int capacity)
    {
        bool landsLeft = at < mid || at == mid && IsBeforeSeparator(position, BTreeEntryOrder.GetLeafSeparator(leaf, mid - 1, mid));
        return incoming + (landsLeft ? left : total - left) <= capacity;
    }

    private static bool IsBeforeSeparator(in BTreeSearchKey position, in BTreeSearchKey separator)
    {
        int comparison = position.Key.SequenceCompareTo(separator.Key);
        return comparison < 0 || comparison == 0 && BTreeEntryOrder.CompareTiebreakers(
            position, separator.Tiebreaker, separator.EntryReference, separator.Writer) < 0;
    }

    /// <summary>
    /// Uses the nearest upper separator as the leaf's high key. A strictly greater
    /// key proves this is the last leaf of the incoming key's run; an equal key with
    /// a reference or writer tiebreaker means the run can continue to the right.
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

    private static void RebuildLeaf(ref BTreeNode leaf, int keepCount, long prevLeaf, long nextLeaf)
    {
        int count = keepCount;
        var keys = new byte[count][];
        var references = new ulong[count];
        var writers = new ulong[count];
        var deleters = new ulong[count];
        byte[][]? payloads = null;

        for (int i = 0; i < count; i++)
        {
            keys[i] = leaf.GetKey(i).ToArray();
            references[i] = leaf.GetEntryReference(i);
            writers[i] = leaf.GetWriter(i);
            deleters[i] = leaf.GetDeleter(i);
            var payload = leaf.GetPayload(i);
            if (!payload.IsEmpty)
            {
                payloads ??= new byte[count][];
                payloads[i] = payload.ToArray();
            }
        }

        leaf = BTreeNode.Initialize(leaf.Body, BTreeNode.LeafKind);
        leaf.PrevLeaf = prevLeaf;
        leaf.NextLeaf = nextLeaf;

        for (int i = 0; i < count; i++)
        {
            leaf.InsertLeafEntry(i, keys[i], references[i], writers[i], deleters[i], payloads?[i]);
        }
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
    private void EnsureLeafSeparator(in BTreeNode leaf, long leafId, int mid, Separator separator)
    {
        var bound = separator.AsSearchKey();

        if (leaf.CompareToEntry(bound, mid - 1) <= 0 || leaf.CompareToEntry(bound, mid) > 0)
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

    private enum EntryMatchKind : byte
    {
        AnyOf,
        Live,
        LiveOf,
        WrittenBy,
        DeletedBy,
    }

    /// <summary>
    /// Which of the entries a lookup walks it wants: an allocation-free predicate for
    /// <see cref="TryFindEntry"/>.
    /// </summary>
    [global::System.Diagnostics.DebuggerDisplay("EntryMatch")]
    [global::System.Diagnostics.DebuggerTypeProxy(typeof(global::Assimalign.Cohesion.Database.Indexing.BTreeIndex.EntryMatch.DebugView))]
    private readonly struct EntryMatch
    {
        private readonly EntryMatchKind _kind;
        private readonly ulong _entryReference;
        private readonly ulong _stamp;

        private EntryMatch(EntryMatchKind kind, ulong entryReference, ulong stamp)
        {
            _kind = kind;
            _entryReference = entryReference;
            _stamp = stamp;
        }

        /// <summary>
        /// Any live entry (deleter stamp zero) — the unique check's latest-state test.
        /// </summary>
        internal static EntryMatch Live => new(EntryMatchKind.Live, 0, 0);

        /// <summary>Any mapping to <paramref name="entryReference"/>, regardless of its stamps.</summary>
        internal static EntryMatch AnyOf(ulong entryReference) => new(EntryMatchKind.AnyOf, entryReference, 0);

        /// <summary>
        /// The live mapping to <paramref name="entryReference"/> (deleter stamp zero), whoever
        /// wrote it — the entry a delete tombstones.
        /// </summary>
        internal static EntryMatch LiveOf(ulong entryReference)
            => new(EntryMatchKind.LiveOf, entryReference, 0);

        /// <summary>
        /// The mapping to <paramref name="entryReference"/> stamped by
        /// <paramref name="writer"/> — the entry an erase removes.
        /// </summary>
        internal static EntryMatch WrittenBy(ulong entryReference, ulong writer)
            => new(EntryMatchKind.WrittenBy, entryReference, writer);

        /// <summary>
        /// The mapping to <paramref name="entryReference"/> tombstoned by
        /// <paramref name="deleter"/> — the entry a clear-deleter restores.
        /// </summary>
        internal static EntryMatch DeletedBy(ulong entryReference, ulong deleter)
            => new(EntryMatchKind.DeletedBy, entryReference, deleter);

        internal bool Accepts(in BTreeNode node, int index) => _kind switch
        {
            EntryMatchKind.AnyOf => node.GetEntryReference(index) == _entryReference,
            EntryMatchKind.Live => node.GetDeleter(index) == 0,
            EntryMatchKind.LiveOf => node.GetEntryReference(index) == _entryReference
                && node.GetDeleter(index) == 0,
            EntryMatchKind.WrittenBy => node.GetEntryReference(index) == _entryReference
                && node.GetWriter(index) == _stamp,
            EntryMatchKind.DeletedBy => node.GetEntryReference(index) == _entryReference
                && node.GetDeleter(index) == _stamp,
            _ => false,
        };

        private sealed class DebugView
        {
            public DebugView(global::Assimalign.Cohesion.Database.Indexing.BTreeIndex.EntryMatch value)
            {
                _ = value;
            }
        }
    }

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
