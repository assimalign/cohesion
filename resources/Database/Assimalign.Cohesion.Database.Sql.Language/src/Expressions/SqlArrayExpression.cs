using System.Collections.Generic;
using System.Diagnostics;

using Assimalign.Cohesion.Database.Language;
using Assimalign.Cohesion.Database.Sql.Language.Internal;

namespace Assimalign.Cohesion.Database.Sql.Language;

/// <summary>
/// A one-dimensional <c>ARRAY[...]</c> value constructor.
/// </summary>
public sealed class SqlArrayExpression : SqlExpression
{
    [DebuggerBrowsable(DebuggerBrowsableState.Never)]
    private readonly SqlSyntaxList<SqlExpression> _elements;

    internal SqlArrayExpression(SqlSyntaxList<SqlExpression> elements, Location location)
        : base(location)
    {
        _elements = elements;
        Depth = 1 + DepthOf(elements);
    }

    /// <summary>
    /// Gets the elements in source order. An empty list requires a cast.
    /// </summary>
    public IReadOnlyList<SqlExpression> Elements => _elements;
}
