using System;
using System.Diagnostics;
using System.Threading;

using Assimalign.Cohesion.Database.Indexing.Internal;
using Assimalign.Cohesion.Database.Storage;

namespace Assimalign.Cohesion.Database.Documents.Internal;

// The sort of a full-text index build takes a quarter of the memory that the lists leave when they
// are gone. The rest is for reading one document at a time.
[DebuggerDisplay("Documents posting build input")]
[DebuggerTypeProxy(typeof(DebugView))]
internal sealed class DocumentPostingBuildInput : PostingBuildInput
{
    private readonly IndexBuildBudget _memory;
    private readonly StorageTempSpace? _space;

    internal DocumentPostingBuildInput(IndexBuildBudget memory, StorageTempSpace? space, CancellationToken token)
        : base(token)
    {
        _memory = memory;
        _space = space;
    }

    protected override long GetFreeMemory(long wanted) => _memory.Free;

    protected override void ReserveMemory(long bytes) => _memory.Charge(bytes);

    protected override void ReleaseMemory(long bytes) => _memory.Release(bytes);

    // The engine's temporary space has a limit of its own. A build has no other.
    protected override StorageTempStatement? OpenFiles() => _space?.CreateStatement(long.MaxValue);

    protected override Exception Translate(StorageTempException failure)
    {
        // A failed temporary file is no failure of the database's storage. The cause stays outside
        // InnerException, which decides whether the database goes offline.
        var error = new DocumentCatalogException("CD05018", failure.Message);
        error.Data[nameof(StorageTempException)] = failure;
        return error;
    }

    protected override long GetSortMemory(long free) => Math.Max(Math.Min(free, MinimumSortMemory), free / 4);

    private sealed class DebugView
    {
        private readonly DocumentPostingBuildInput _target;

        public DebugView(DocumentPostingBuildInput target)
        {
            _target = target;
        }

        public long Count => _target.Count;
        public long FreeMemory => _target._memory.Free;
    }
}
