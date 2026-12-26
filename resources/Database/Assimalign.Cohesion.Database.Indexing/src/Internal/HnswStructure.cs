using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;

using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Indexing.Internal;

[DebuggerDisplay("HnswStructure")]
[DebuggerTypeProxy(typeof(DebugView))]
internal sealed class HnswStructure : IndexStructure
{
    private readonly Storage.Storage _storage;
    private readonly HnswIndexRegistration _registration;
    private HnswIndex? _index;
    private HnswPages.Definition _definition;

    internal HnswStructure(Storage.Storage storage, HnswIndexRegistration registration, HnswIndex? index = null)
        : base(registration.OwnerId, registration.Name)
    {
        _storage = storage;
        _registration = registration;
        _index = index;
    }

    internal HnswIndex Attach(BTreeIndexManagerOptions options)
        => _index = new HnswIndex(options, new HnswPages(options, _registration, _definition));

    // The place is in the pages of the graph, so the purge pass and the worker share one walk.
    internal override IndexSweepStep Sweep(IndexSweepPlace place, TransactionSequence bound, CancellationToken token)
        => _index!.Prune(bound, token);

    protected override void EnsureFormatCore() => _definition = HnswPages.ReadDefinition(_storage, _registration);
    protected override long PurgeWritersCore(StorageTransaction bracket, IReadOnlySet<TransactionSequence> writers)
        => _index!.Purge(bracket, writers);
    protected override (long Removed, bool Completed) PruneCore(TransactionSequence bound, CancellationToken token)
    {
        var step = _index!.Prune(bound, token);
        return (step.Removed, step.IsCompleted);
    }
    protected override void RetireCore() { }

    private sealed class DebugView
    {
        public DebugView(HnswStructure value) { _ = value; }
    }
}
