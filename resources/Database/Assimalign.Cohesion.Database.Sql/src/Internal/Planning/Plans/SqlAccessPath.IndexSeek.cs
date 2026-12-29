using System.Collections.Generic;

namespace Assimalign.Cohesion.Database.Sql.Internal;

/// <summary>
/// The keys to visit in one tree. The complete predicate remains on the reader.
/// </summary>
[global::System.Diagnostics.DebuggerDisplay("SqlIndexSeekPath")]
[global::System.Diagnostics.DebuggerTypeProxy(typeof(SqlIndexSeekPath.DebugView))]
internal record SqlIndexSeekPath(SqlCatalogIndex Index, SqlKeySet Keys) : SqlAccessPath
{
    internal SqlIndexSeekPath(SqlCatalogIndex index, IReadOnlyList<object?> point)
        : this(index, SqlKeySet.Single(point)) { }

    internal bool IsUniqueEquality => Keys.Count == 1 && Keys.UniquePoint(Index, 0);

    // Only competing paths allocate a cost description.
    internal SqlAccessCost? Cost { get; set; }

    private sealed class DebugView
    {
        private readonly SqlIndexSeekPath _target;

        public DebugView(SqlIndexSeekPath value) { _target = value; }

        public SqlCatalogIndex Index => _target.Index;
        public SqlKeySet Keys => _target.Keys;
    }
}

internal sealed record SqlEmptyPath : SqlAccessPath
{
    internal static SqlEmptyPath Instance { get; } = new();
}
