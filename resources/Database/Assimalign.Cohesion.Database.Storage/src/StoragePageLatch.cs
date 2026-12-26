using System.Threading;

namespace Assimalign.Cohesion.Database.Storage;

/// <summary>
/// A reader/writer latch over the pages of one structure whose readers take no page write lock,
/// such as a B-tree: readers hold it shared while they read the structure's pages, writers hold it
/// exclusively while they change them, and a storage transaction that changed any of them restores
/// their pre-images under it when it rolls back.
/// </summary>
/// <remarks>
/// <para>
/// A rollback rewrites each page it restores in place. A record read confirms itself against that
/// rewrite page by page, but a structure's reader follows references from one page to the next,
/// and without excluding the rollback it can see a parent restored while its child is not yet. So
/// a structure passes its latch to <see cref="Storage.OpenPageForWrite(StorageTransaction, PageId, StoragePageLatch)"/>
/// and <see cref="Storage.AllocatePageForWrite(StorageTransaction, PageType, StoragePageLatch)"/>,
/// which require the latch held exclusively and enlist it with the transaction, and
/// <see cref="StorageTransaction.Rollback"/> restores those pages while it holds every latch its
/// transaction enlisted, after it has restored the transaction's other pages (#1371).
/// </para>
/// <para>
/// A rollback takes the latches it enlisted in the order they were created, so two rollbacks never
/// wait for each other's latches. A reader holds one latch at a time, and a writer waits for no
/// other latch while it holds one (a page another transaction has write-locked fails the write
/// instead of waiting), so a rollback that waits for a latch waits only for readers and writers
/// that finish without it. The latch does not recurse: a thread that holds it shared may not roll
/// back a transaction that enlisted it.
/// </para>
/// <para>
/// A rollback that cannot restore the pages takes the storage offline and leaves the structure
/// with a part of the change. From then on the latch refuses every hold, so that no reader takes
/// too few or wrong entries from it for a result.
/// </para>
/// </remarks>
[global::System.Diagnostics.DebuggerDisplay("StoragePageLatch")]
[global::System.Diagnostics.DebuggerTypeProxy(typeof(global::Assimalign.Cohesion.Database.Storage.StoragePageLatch.DebugView))]
public sealed class StoragePageLatch
{
    private static long _created;

    private readonly ReaderWriterLockSlim _latch = new(LockRecursionPolicy.NoRecursion);

    // Set by a rollback that could not restore the pages, read under every hold.
    private StorageOfflineException? _refusal;

    /// <summary>Initializes a page latch with a unique rollback acquisition order.</summary>
    public StoragePageLatch()
    {
        Order = Interlocked.Increment(ref _created);
    }

    /// <summary>
    /// Gets the order a rollback takes this latch in among the others its transaction enlisted:
    /// creation order, unique in the process.
    /// </summary>
    internal long Order { get; }

    /// <summary>
    /// Gets a value indicating whether the current thread holds the latch exclusively.
    /// </summary>
    internal bool IsWriteHeld => _latch.IsWriteLockHeld;

    /// <summary>
    /// Gets the number of threads waiting to hold the latch exclusively (diagnostics and tests).
    /// </summary>
    internal int WaitingWriters => _latch.WaitingWriteCount;

    /// <summary>Gets the current shared-acquisition waiters (diagnostics and tests).</summary>
    internal int WaitingReaders => _latch.WaitingReadCount;

    /// <summary>
    /// Holds the latch shared, waiting while a writer or a rollback holds it.
    /// </summary>
    /// <exception cref="StorageOfflineException">
    /// A rollback could not restore the structure's pages; no hold is taken.
    /// </exception>
    public void EnterRead()
    {
        _latch.EnterReadLock();
        ThrowIfRefusedShared();
    }

    /// <summary>Holds the latch shared, observing cancellation while waiting for a writer.</summary>
    /// <param name="cancellationToken">Cancellation token for acquiring the shared hold.</param>
    /// <remarks>
    /// A cancelable token is checked between waits of approximately 10 milliseconds.
    /// A non-cancelable token blocks indefinitely until the shared hold is available.
    /// </remarks>
    /// <exception cref="System.OperationCanceledException">Acquisition is canceled; no hold is taken.</exception>
    /// <exception cref="StorageOfflineException">
    /// A rollback could not restore the structure's pages; no hold is taken.
    /// </exception>
    /// <exception cref="LockRecursionException">The current thread already holds this non-recursive latch.</exception>
    public void EnterRead(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!cancellationToken.CanBeCanceled) { EnterRead(); return; }
        while (!_latch.TryEnterReadLock(10)) { cancellationToken.ThrowIfCancellationRequested(); }
        if (cancellationToken.IsCancellationRequested)
        {
            _latch.ExitReadLock();
            cancellationToken.ThrowIfCancellationRequested();
        }
        ThrowIfRefusedShared();
    }

    /// <summary>
    /// Releases a shared hold.
    /// </summary>
    /// <exception cref="SynchronizationLockException">The current thread does not hold the latch shared.</exception>
    public void ExitRead() => _latch.ExitReadLock();

    /// <summary>
    /// Holds the latch exclusively, waiting for its readers and its writer to leave.
    /// </summary>
    /// <exception cref="StorageOfflineException">
    /// A rollback could not restore the structure's pages; no hold is taken.
    /// </exception>
    public void EnterWrite()
    {
        _latch.EnterWriteLock();
        if (_refusal is { } refusal)
        {
            _latch.ExitWriteLock();
            throw StorageOfflineException.Refusal(refusal);
        }
    }

    /// <summary>
    /// Makes every later hold fail: the pages under this latch may hold a part of a change that
    /// could not be taken back. A rollback calls it before it releases the latch.
    /// </summary>
    /// <param name="offline">The failure that took the storage offline.</param>
    internal void Refuse(StorageOfflineException offline) => _refusal ??= offline;

    /// <summary>
    /// Releases an exclusive hold.
    /// </summary>
    /// <exception cref="SynchronizationLockException">The current thread does not hold the latch exclusively.</exception>
    public void ExitWrite() => _latch.ExitWriteLock();

    private void ThrowIfRefusedShared()
    {
        if (_refusal is { } refusal)
        {
            _latch.ExitReadLock();
            throw StorageOfflineException.Refusal(refusal);
        }
    }

    private sealed class DebugView
    {
        public DebugView(global::Assimalign.Cohesion.Database.Storage.StoragePageLatch value)
        {
            _ = value;
        }
    }
}
