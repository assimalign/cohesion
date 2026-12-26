namespace Assimalign.Cohesion.Database.Sql.Internal;

/// <summary>
/// <c>[NOT] BETWEEN</c> over bound operands, with the collation of the operand and each bound
/// resolved when the expression was bound.
/// </summary>
[global::System.Diagnostics.DebuggerDisplay("SqlBoundBetween")]
[global::System.Diagnostics.DebuggerTypeProxy(typeof(global::Assimalign.Cohesion.Database.Sql.Internal.SqlBoundBetween.DebugView))]
internal sealed class SqlBoundBetween : SqlBoundExpression
{
    /// <summary>Initializes a bound range test.</summary>
    /// <param name="lowOperand">The tested value coerced for the lower comparison.</param>
    /// <param name="highOperand">The tested value coerced independently for the upper comparison.</param>
    /// <param name="low">The bound lower end.</param>
    /// <param name="high">The bound upper end.</param>
    /// <param name="isNegated"><see langword="true"/> for <c>NOT BETWEEN</c>.</param>
    /// <param name="isSymmetric"><see langword="true"/> when either bound may be the lower one.</param>
    /// <param name="lowCollation">The collation of the operand and the lower end.</param>
    /// <param name="highCollation">The collation of the operand and the upper end.</param>
    internal SqlBoundBetween(SqlBoundExpression lowOperand, SqlBoundExpression highOperand,
        SqlBoundExpression low, SqlBoundExpression high, bool isNegated, bool isSymmetric,
        SqlBoundCollation lowCollation, SqlBoundCollation highCollation)
        : base(SqlBoundExpressionKind.Between)
    {
        LowOperand = lowOperand;
        HighOperand = highOperand;
        Low = low;
        High = high;
        IsNegated = isNegated;
        IsSymmetric = isSymmetric;
        LowCollation = lowCollation;
        HighCollation = highCollation;
    }

    /// <summary>Gets the tested value for the lower comparison.</summary>
    internal SqlBoundExpression LowOperand { get; }

    /// <summary>Gets the tested value for the upper comparison.</summary>
    internal SqlBoundExpression HighOperand { get; }

    /// <summary>Gets the bound lower end.</summary>
    internal SqlBoundExpression Low { get; }

    /// <summary>Gets the bound upper end.</summary>
    internal SqlBoundExpression High { get; }

    /// <summary>Gets whether the test is <c>NOT BETWEEN</c>.</summary>
    internal bool IsNegated { get; }

    /// <summary>
    /// Gets whether either bound may be the lower one (<c>BETWEEN SYMMETRIC</c>).
    /// </summary>
    internal bool IsSymmetric { get; }

    /// <summary>Gets the collation of the operand and the lower end.</summary>
    internal SqlBoundCollation LowCollation { get; }

    /// <summary>Gets the collation of the operand and the upper end.</summary>
    internal SqlBoundCollation HighCollation { get; }

    private sealed class DebugView
    {
        public DebugView(global::Assimalign.Cohesion.Database.Sql.Internal.SqlBoundBetween value)
        {
            _ = value;
        }
    }
}
