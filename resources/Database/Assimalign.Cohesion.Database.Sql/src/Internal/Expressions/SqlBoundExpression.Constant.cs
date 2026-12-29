namespace Assimalign.Cohesion.Database.Sql.Internal;

/// <summary>
/// A value fixed when the expression was bound: a literal, parsed and boxed once rather than for
/// every row, the BIGINT minimum a negated literal spells, or a persisted DEFAULT converted to its
/// column's type once per table version.
/// </summary>
[global::System.Diagnostics.DebuggerDisplay("SqlBoundConstant")]
[global::System.Diagnostics.DebuggerTypeProxy(typeof(global::Assimalign.Cohesion.Database.Sql.Internal.SqlBoundConstant.DebugView))]
internal class SqlBoundConstant : SqlBoundExpression
{
    /// <summary>The bound SQL <c>NULL</c>.</summary>
    internal static SqlBoundConstant Null { get; } = new(null);

    /// <summary>Initializes a constant.</summary>
    /// <param name="value">The value, or null for SQL <c>NULL</c>.</param>
    internal SqlBoundConstant(object? value)
        : base(SqlBoundExpressionKind.Constant)
    {
        Value = value;
    }

    /// <summary>Gets the value every evaluation returns.</summary>
    internal object? Value { get; }

    // Structural index proofs and predicate rendering still need the typed expression.
    internal virtual SqlBoundExpression? FoldedFrom => null;

    // Keep the extra reference off ordinary literals.
    internal sealed class Folded : SqlBoundConstant
    {
        internal Folded(object? value, SqlBoundExpression source)
            : base(value)
        {
            FoldedFrom = source;
        }

        internal override SqlBoundExpression FoldedFrom { get; }
    }

    // An immutable DEFAULT can be folded when the table is declared.
    internal SqlStatementUsage DefaultStatementUsage { get; init; }

    private sealed class DebugView
    {
        public DebugView(global::Assimalign.Cohesion.Database.Sql.Internal.SqlBoundConstant value)
        {
            _ = value;
        }
    }
}
