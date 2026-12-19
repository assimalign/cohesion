using System.Collections.Generic;
using System.Diagnostics;

using Assimalign.Cohesion.Database.Language;
using Assimalign.Cohesion.Database.Sql.Language.Internal;

namespace Assimalign.Cohesion.Database.Sql.Language;

/// <summary>Represents a grouping element in GROUP BY, including an empty or composite set.</summary>
public sealed class SqlGroupingSetExpression : SqlExpression
{
    [DebuggerBrowsable(DebuggerBrowsableState.Never)]
    private readonly SqlSyntaxList<SqlExpression> _items;

    internal SqlGroupingSetExpression(SqlGroupingSetKind kind, SqlSyntaxList<SqlExpression> items, Location? location)
        : base(location)
    {
        Kind = kind;
        _items = items;
        Depth = 1 + DepthOf(items);
    }

    /// <summary>Gets the grouping operation.</summary>
    public SqlGroupingSetKind Kind { get; }

    /// <summary>Gets the ordered child expressions or grouping elements; an empty composite denotes ().</summary>
    /// <remarks>Planning refuses GROUPING SETS nested inside ROLLUP or CUBE; the reverse nesting is supported.</remarks>
    public IReadOnlyList<SqlExpression> Items => _items;
}
