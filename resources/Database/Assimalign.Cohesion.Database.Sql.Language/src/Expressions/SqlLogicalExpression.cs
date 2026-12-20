using System.Collections.Generic;

namespace Assimalign.Cohesion.Database.Sql.Language;

using Assimalign.Cohesion.Database.Language;
using Assimalign.Cohesion.Database.Sql.Language.Internal;

/// <summary>
/// Represents a chain of operands joined by one logical operator, such as
/// <c>a = 1 AND b = 2 AND c = 3</c> or <c>x = 1 OR x = 2 OR x = 3</c>: one node over all of its
/// terms, however many there are (#1151).
/// </summary>
/// <remarks>
/// <para>
/// The parser builds one node for each run of <c>AND</c> (or of <c>OR</c>) terms at one level
/// of the precedence ladder, as PostgreSQL does, so a chain of any length is one level of the
/// expression tree and costs one level of the nesting limit. A parenthesized chain of the same
/// operator that opens a chain merges into it, the way left associativity read it before
/// chains were n-ary: <c>(a AND b) AND c</c> is the same node as <c>a AND b AND c</c>. A
/// parenthesized chain in any later position stays a nested node: <c>a AND (b AND c)</c> has
/// two. <c>NOT</c> is a <see cref="SqlUnaryExpression"/>.
/// </para>
/// <para>
/// The engine evaluates the operands from first to last and stops at the first that decides
/// the result (a <see langword="false"/> operand of <c>AND</c>, a <see langword="true"/> operand
/// of <c>OR</c>), under three-valued logic: the same order, the same result and the same faults
/// as the nested binary operators it replaces.
/// </para>
/// </remarks>
[global::System.Diagnostics.DebuggerDisplay("SqlLogicalExpression")]
[global::System.Diagnostics.DebuggerTypeProxy(typeof(global::Assimalign.Cohesion.Database.Sql.Language.SqlLogicalExpression.DebugView))]
public sealed class SqlLogicalExpression : SqlExpression
{
    private readonly SqlSyntaxList<SqlExpression> _operands;

    /// <summary>
    /// Initializes a new <see cref="SqlLogicalExpression"/> that takes ownership of
    /// <paramref name="operands"/>.
    /// </summary>
    /// <param name="op">The operator joining the operands.</param>
    /// <param name="operands">The operands in source order; at least two.</param>
    /// <param name="operandDepth">
    /// The greatest <see cref="SqlExpression.Depth"/> among <paramref name="operands"/>. The
    /// parser tracks it as it adds each operand, so building a node never rescans its list.
    /// </param>
    /// <param name="location">The source location: the first operator of the chain.</param>
    internal SqlLogicalExpression(SqlLogicalOperator op, SqlSyntaxList<SqlExpression> operands, int operandDepth, Location? location)
        : base(location)
    {
        Operator = op;
        _operands = operands;
        Depth = 1 + operandDepth;
    }

    /// <summary>
    /// Gets the operator that joins the operands.
    /// </summary>
    public SqlLogicalOperator Operator { get; }

    /// <summary>
    /// Gets the operands in source order. A parsed chain has at least two.
    /// </summary>
    public IReadOnlyList<SqlExpression> Operands => _operands;

    // The parser only extends a chain when it is the first term of a larger
    // chain with the same operator. Appending preserves this node's prefix.
    internal SqlSyntaxList<SqlExpression>.Builder ExtendOperands() => new(_operands);

    private sealed class DebugView
    {
        private readonly global::Assimalign.Cohesion.Database.Sql.Language.SqlLogicalExpression _target;

        public DebugView(global::Assimalign.Cohesion.Database.Sql.Language.SqlLogicalExpression value)
        {
            _target = value;
        }

        public global::Assimalign.Cohesion.Database.Sql.Language.SqlLogicalOperator Operator => _target.Operator;
        public global::System.Collections.Generic.IReadOnlyList<global::Assimalign.Cohesion.Database.Sql.Language.SqlExpression> Operands => _target.Operands;
    }
}
