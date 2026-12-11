using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;

using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Indexing.Internal;

[DebuggerDisplay("PostingStructure")]
[DebuggerTypeProxy(typeof(DebugView))]
internal sealed class PostingStructure : IndexStructure
{
    private readonly Storage.Storage _storage;
    private readonly PostingIndexRegistration _registration;
    private PostingIndex? _index;
    private long _dictionaryRoot;

    internal PostingStructure(Storage.Storage storage, PostingIndexRegistration registration, PostingIndex? index = null)
        : base(registration.OwnerId, registration.Name)
    {
        _storage = storage;
        _registration = registration;
        _index = index;
    }

    internal PostingIndex Attach(BTreeIndexManagerOptions options)
        => _index = new PostingIndex(options, _registration, _dictionaryRoot);

    protected override void EnsureFormatCore() => _dictionaryRoot = PostingIndex.ReadDictionaryRoot(_storage, _registration);
    protected override long PurgeWritersCore(StorageTransaction bracket, IReadOnlySet<TransactionSequence> writers)
        => _index!.Purge(bracket, writers);
    protected override (long Removed, bool Completed) PruneCore(TransactionSequence bound, CancellationToken token)
        => _index!.PruneLeaf(bound, token);
    protected override void RetireCore() { }

    private sealed class DebugView
    {
        public DebugView(PostingStructure value) { _ = value; }
    }
}
