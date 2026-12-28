using System.Collections.Generic;

using Assimalign.Cohesion.Database.Sql.Language;

namespace Assimalign.Cohesion.Database.Sql.Internal;

/// <summary>
/// A join step with conditions that the statement has in its WHERE. It runs as a loop when its hash does not fit.
/// </summary>
internal sealed record SqlWhereJoinStep : SqlJoinStep
{
    internal SqlWhereJoinStep(SqlJoinStep written, SqlBoundExpression? condition, SqlJoinIndexPath? access, IReadOnlyList<int> text)
        : base(written.Binding, SqlJoinType.Inner, condition, access)
    {
        Written = written;
        Text = text;
    }

    /// <summary>
    /// Gets the step as the statement writes it.
    /// </summary>
    internal SqlJoinStep Written { get; }

    /// <summary>
    /// Gets the columns of derived text that the conditions of the WHERE compare.
    /// </summary>
    internal IReadOnlyList<int> Text { get; }
}
