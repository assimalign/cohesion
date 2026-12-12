using Assimalign.Cohesion.Database.Indexing;

namespace Assimalign.Cohesion.Database.Sql.Internal;

/// <summary>A statement-local, resolved tree whose leaf supplies every input to this SELECT.</summary>
internal sealed record SqlCoveredIndexPath(SqlIndexSeekPath Seek, BTreeIndex Tree, int[] KeyOrdinals, int[] IncludedOrdinals)
    : SqlAccessPath
{
    // Test oracle. Traversing the same range preserves physical order even for SQL ties.
    internal bool FetchHeap { get; init; }
}
