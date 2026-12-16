using System.Collections;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

using Assimalign.Cohesion.Database.Storage;

namespace Assimalign.Cohesion.Database.Indexing.Internal;

/// <summary>
/// Returns a split's unpublished allocations, while their original write handles
/// and the tree's exclusive latch are still held. A normal physical rollback
/// restores the empty, already owner-tagged image and would retain the page.
/// </summary>
internal static class BTreeSplitPages
{
    internal static void ReturnUnpublished(Storage.Storage storage, StorageTransaction transaction,
        StoragePageHandle page, ulong owner)
    {
        // Match Storage.RegisterTouch's failure path. Detach the first touch
        // before releasing the lock: a later rollback must never copy the empty
        // image over a different transaction's reuse of the same id. Leave the
        // pre-image charge in the bracket's budget until normal completion.
        long id = (long)page.Id;
        lock (TransactionLock(storage))
        {
            var images = (IDictionary)PreImages(transaction);
            var locks = PageWriteLocks(storage);
            if (!locks.TryGetValue(id, out var writer) || !ReferenceEquals(writer, transaction) || !images.Contains(id))
            {
                return;
            }
            ForgetShadow(storage, id);
            images.Remove(id);
            LatchedPages(transaction)?.Remove(id);
            locks.Remove(id);
            ReleaseFailedAllocation(storage, page, owner);
        }
    }

    // Storage exposes only whole-owner retirement. Bind the existing first-touch
    // cleanup statically here so the owner directory, reclaimed header and free
    // generation are updated by the allocator under its own lock order.
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_transactionLock")]
    private static extern ref object TransactionLock(Storage.Storage storage);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_pageWriteLocks")]
    private static extern ref Dictionary<long, StorageTransaction> PageWriteLocks(Storage.Storage storage);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_latchedPages")]
    private static extern ref HashSet<long>? LatchedPages(StorageTransaction transaction);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "get_PreImages")]
    [return: UnsafeAccessorType("System.Collections.Generic.IReadOnlyDictionary`2[[System.Int64, System.Private.CoreLib],[Assimalign.Cohesion.Database.Storage.Internal.StoragePreImage, Assimalign.Cohesion.Database.Storage]], System.Private.CoreLib")]
    private static extern object PreImages(StorageTransaction transaction);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "ForgetShadow")]
    private static extern void ForgetShadow(Storage.Storage storage, long pageId);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "ReleaseFailedAllocation")]
    private static extern void ReleaseFailedAllocation(Storage.Storage storage, StoragePageHandle handle, ulong ownerId);
}
