using Assimalign.Cohesion.Database.Storage;

namespace Assimalign.Cohesion.Database.Indexing.Internal;

/// <summary>
/// A pinned parent on the split path. A null promotion stops propagation.
/// </summary>
internal struct BTreeSplitParent
{
    internal StoragePageHandle Handle;
    internal int Position;
    internal int EntryCount;
    internal int Mid;
    internal BTreeEntryOrder.Separator? Promoted;
}
