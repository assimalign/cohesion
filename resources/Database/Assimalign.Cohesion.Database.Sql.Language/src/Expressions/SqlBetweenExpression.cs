namespace Assimalign.Cohesion.Database.Sql.Language;

using Assimalign.Cohesion.Database.Language;

/// <summary>
/// Represents a <c>BETWEEN</c> predicate such as <c>x BETWEEN 1 AND 10</c> or
/// <c>x BETWEEN SYMMETRIC 10 AND 1</c>.
/// </summary>
[global::System.Diagnostics.DebuggerDisplay("SqlBetweenExpression")]
[global::System.Diagnostics.DebuggerTypeProxy(typeof(global::Assimalign.Cohesion.Database.Sql.Language.SqlBetweenExpression.DebugView))]
public sealed class SqlBetweenExpression : SqlExpression
{
    /// <summary>
    /// Initializes a new <see cref="SqlBetweenExpression"/>.
    /// </summary>
    /// <param name="operand">The expression being tested.</param>
    /// <param name="low">The low bound.</param>
    /// <param name="high">The high bound.</param>
    /// <param name="isNegated">Whether the predicate is negated (<c>NOT BETWEEN</c>).</param>
    /// <param name="isSymmetric">Whether either bound may be the lower one (<c>BETWEEN SYMMETRIC</c>).</param>
    /// <param name="location">The source location.</param>
    internal SqlBetweenExpression(SqlExpression operand, SqlExpression low, SqlExpression high, bool isNegated, bool isSymmetric, Location? location)
        : base(location)
    {
        Operand = operand;
        Low = low;
        High = high;
        IsNegated = isNegated;
        IsSymmetric = isSymmetric;
        Depth = 1 + System.Math.Max(operand.Depth, System.Math.Max(low.Depth, high.Depth));
    }

    /// <summary>
    /// Gets the expression being tested.
    /// </summary>
    public SqlExpression Operand { get; }

    /// <summary>
    /// Gets the low bound of the range. It is the first bound as written when the predicate is symmetric.
    /// </summary>
    public SqlExpression Low { get; }

    /// <summary>
    /// Gets the high bound of the range. It is the second bound as written when the predicate is symmetric.
    /// </summary>
    public SqlExpression High { get; }

    /// <summary>
    /// Gets whether the predicate is negated (<c>NOT BETWEEN</c>).
    /// </summary>
    public bool IsNegated { get; }

    /// <summary>
    /// Gets whether either bound may be the lower one (<c>BETWEEN SYMMETRIC</c>).
    /// </summary>
    public bool IsSymmetric { get; }

    private sealed class DebugView
    {
        private readonly global::Assimalign.Cohesion.Database.Sql.Language.SqlBetweenExpression _target;

        public DebugView(global::Assimalign.Cohesion.Database.Sql.Language.SqlBetweenExpression value)
        {
            _target = value;
        }

        public global::Assimalign.Cohesion.Database.Sql.Language.SqlExpression Operand => _target.Operand;
        public global::Assimalign.Cohesion.Database.Sql.Language.SqlExpression Low => _target.Low;
        public global::Assimalign.Cohesion.Database.Sql.Language.SqlExpression High => _target.High;
        public bool IsNegated => _target.IsNegated;
        public bool IsSymmetric => _target.IsSymmetric;
    }
}
