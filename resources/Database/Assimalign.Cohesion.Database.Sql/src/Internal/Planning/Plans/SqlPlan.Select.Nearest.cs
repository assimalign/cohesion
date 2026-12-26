using Assimalign.Cohesion.Database.Sql.Language;

namespace Assimalign.Cohesion.Database.Sql.Internal;

/// <summary>
/// A SELECT that orders by the distance to a spatially indexed column. Other plans keep their size.
/// </summary>
/// <remarks>
/// <see cref="SqlSelectPlan.Access"/> stays the path of the exact sort. It runs when costing sets no
/// <see cref="Path"/> and when the search gives up.
/// </remarks>
internal sealed record SqlNearestSelectPlan : SqlSelectPlan
{
    internal SqlNearestSelectPlan(SqlSelectPlan original, string? reason) : base(original)
    {
        Reason = reason;
    }

    /// <summary>
    /// Gets why the statement sorts, or null when the search is possible.
    /// </summary>
    internal string? Reason { get; init; }

    /// <summary>
    /// Gets the search of one execution.
    /// </summary>
    internal SqlNearestPath? Path { get; init; }

    // An alias or a position names the output that has the expression.
    internal static SqlBoundExpression? Key(SqlSelectPlan plan, int order)
    {
        var key = plan.OrderBy[order].Key;
        if (key is not SqlBoundSlot slot) { return key; }
        int output = slot.Ordinal - plan.Table.Columns.Count;
        return (uint)output < (uint)plan.Projections.Count ? plan.Projections[output].Value : null;
    }

    // ST_Distance with two arguments and <-> measure the same distance.
    internal static bool IsDistance(SqlBoundExpression? key, out SqlBoundColumn column, out SqlBoundExpression origin)
    {
        var (left, right) = key switch
        {
            SqlBoundBinary { Operator: SqlBinaryOperator.QueryPhrase } binary => (binary.Left, binary.Right),
            SqlBoundCall { Function: SqlBuiltinScalarFunction { Name: "ST_DISTANCE" }, Arguments: [var first, var second] } => (first, second),
            _ => default,
        };
        column = (left as SqlBoundColumn ?? right as SqlBoundColumn)!;
        origin = ReferenceEquals(column, left) ? right : left;
        return column is not null;
    }
}
