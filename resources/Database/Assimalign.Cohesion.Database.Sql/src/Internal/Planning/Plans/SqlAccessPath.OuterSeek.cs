using System.Collections.Generic;
using System.Diagnostics;

using Assimalign.Cohesion.Database.Indexing;

namespace Assimalign.Cohesion.Database.Sql.Internal;

/// <summary>
/// An index seek whose equality prefix reads a row of an enclosing query. Every run of the subquery
/// computes the prefix from that row. To everything that ranks paths before the run it is a scan,
/// with an assumed count: one row for a complete unique key, a few for any other key.
/// </summary>
[DebuggerDisplay("SqlOuterSeekPath")]
[DebuggerTypeProxy(typeof(SqlOuterSeekPath.DebugView))]
internal sealed record SqlOuterSeekPath : SqlScanPath
{
    internal const int AssumedRows = 16;

    internal SqlOuterSeekPath(SqlCatalogIndex index, IReadOnlyList<SqlBoundExpression> keys, SqlAccessPath fallback)
    {
        Index = index;
        Keys = keys;
        Fallback = fallback;
        Cost = new SqlAccessCost([]) { Estimate = new BTreeRangeCount(IsUniqueKey ? 1 : AssumedRows, true, 0, 0) };
    }

    internal SqlCatalogIndex Index { get; }

    // One expression per leading key column. None of them reads a column of the subquery itself.
    internal IReadOnlyList<SqlBoundExpression> Keys { get; }

    // The path that the constants of the subquery give. A run uses it when its key fails, and when it
    // is a seek that finds fewer entries than the key.
    internal SqlAccessPath Fallback { get; init; }

    internal bool IsUniqueKey => Index.IsUnique && Keys.Count == Index.ColumnNames.Count;

    private sealed class DebugView
    {
        private readonly SqlOuterSeekPath _target;

        public DebugView(SqlOuterSeekPath value)
        {
            _target = value;
        }

        public SqlCatalogIndex Index => _target.Index;
        public IReadOnlyList<SqlBoundExpression> Keys => _target.Keys;
        public SqlAccessPath Fallback => _target.Fallback;
    }
}
