using System;
using System.Diagnostics;
using System.Runtime.CompilerServices;

using Assimalign.Cohesion.Database.Storage;

namespace Assimalign.Cohesion.Database.Indexing.Internal;

// Two handles for one physical structure already share its latch. A failed mutation can leave
// an old parent bound above a narrowed child until the caller rolls back the physical bracket.
[DebuggerDisplay("Posting query guard")]
[DebuggerTypeProxy(typeof(DebugView))]
internal sealed class PostingQueryGuard
{
    private static readonly ConditionalWeakTable<StoragePageLatch, PostingQueryGuard> _guards = new();
    private readonly WeakReference<StorageTransaction> _failedWrite = new(null!);
    private bool _hadFailure;

    internal static PostingQueryGuard For(StoragePageLatch latch) => _guards.GetValue(latch, static _ => new());

    // Read under the shared structure latch. Storage roots an active bracket and marks it
    // inactive only after rollback restored all latched pages; a rollback that cannot makes the
    // latch refuse this reader's next hold. An idle index retains no preimages.
    internal bool RequiresRollback => _hadFailure && _failedWrite.TryGetTarget(out var writer) && writer.IsActive;

    // Called before releasing the write latch, only by the bracket that claimed the metadata
    // page. No competing writer can replace this identity before the failed bracket resolves.
    internal void MarkFailed(StorageTransaction bracket)
    {
        _failedWrite.SetTarget(bracket);
        _hadFailure = true;
    }

    private sealed class DebugView
    {
        public DebugView(PostingQueryGuard value) { _ = value; }
    }
}
