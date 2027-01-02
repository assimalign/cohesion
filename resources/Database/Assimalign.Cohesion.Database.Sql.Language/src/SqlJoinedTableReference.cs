using System.Collections.Generic;

namespace Assimalign.Cohesion.Database.Sql.Language;

/// <summary>A parenthesized join item whose constituent relation namespaces remain visible.</summary>
public sealed class SqlJoinedTableReference : SqlRelationReference
{
    internal SqlJoinedTableReference(SqlFromItem item) : base(null)
    {
        Item = item;
    }

    /// <summary>Gets the grouped join item, preserving its association and ON scopes.</summary>
    public SqlFromItem Item { get; }

    // Visit a JOIN before the members of its right input, in written order.
    // Each suspended item holds only its next member, regardless of its width.
    internal IEnumerable<(SqlRelationReference Table, SqlJoinClause? Join, int Depth)> Members()
    {
        var pending = new Stack<(SqlFromItem Item, int Index, int Depth)>();
        pending.Push((Item, -1, 1));
        while (pending.TryPop(out var frame))
        {
            var (item, index, depth) = frame;
            var join = index < 0 ? null : item.Joins[index];
            var table = join?.Table ?? item.Table;
            yield return (table, join, depth);
            if (index + 1 < item.Joins.Count) { pending.Push((item, index + 1, depth)); }
            if (table is SqlJoinedTableReference group) { pending.Push((group.Item, -1, depth + 1)); }
        }
    }
}
