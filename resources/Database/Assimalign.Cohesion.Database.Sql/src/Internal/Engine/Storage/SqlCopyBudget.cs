using Assimalign.Cohesion.Database.Storage.Units;

namespace Assimalign.Cohesion.Database.Sql.Internal;

// Conservative journal and B-tree bounds for checkpointed data movement.
internal static class SqlCopyBudget
{
    internal const long CopyCheckpointBytes = 16L * 1024 * 1024;

    internal static long BracketBytes(long touches, long allocations)
        => checked(allocations * Page.Size + touches * 2 * (Page.Size + 46) + 152);
}
