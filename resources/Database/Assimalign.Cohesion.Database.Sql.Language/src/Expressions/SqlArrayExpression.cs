using System.Collections.Generic;

using Assimalign.Cohesion.Database.Language;

namespace Assimalign.Cohesion.Database.Sql.Language;

/// <summary>
/// A one-dimensional <c>ARRAY[...]</c> value constructor.
/// </summary>
public sealed class SqlArrayExpression : SqlExpression
{
    internal SqlArrayExpression(IReadOnlyList<SqlExpression> elements, Location location)
        : base(location)
    {
        Elements = elements;
        Depth = 1 + DepthOf(elements);
    }

    /// <summary>
    /// Gets the elements in source order. An empty list requires a cast.
    /// </summary>
    public IReadOnlyList<SqlExpression> Elements { get; }
}
