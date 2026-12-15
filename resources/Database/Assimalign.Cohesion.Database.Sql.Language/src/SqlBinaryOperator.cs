namespace Assimalign.Cohesion.Database.Sql.Language;

/// <summary>
/// Classifies the operator used in a binary expression.
/// </summary>
public enum SqlBinaryOperator
{
    /// <summary>Addition (<c>+</c>).</summary>
    Add,

    /// <summary>Subtraction (<c>-</c>).</summary>
    Subtract,

    /// <summary>Multiplication (<c>*</c>).</summary>
    Multiply,

    /// <summary>Division (<c>/</c>).</summary>
    Divide,

    /// <summary>Modulo (<c>%</c>).</summary>
    Modulo,

    /// <summary>Equality (<c>=</c>).</summary>
    Equal,

    /// <summary>Inequality (<c>&lt;&gt;</c> or <c>!=</c>).</summary>
    NotEqual,

    /// <summary>Less than (<c>&lt;</c>).</summary>
    LessThan,

    /// <summary>Greater than (<c>&gt;</c>).</summary>
    GreaterThan,

    /// <summary>Less than or equal (<c>&lt;=</c>).</summary>
    LessOrEqual,

    /// <summary>Greater than or equal (<c>&gt;=</c>).</summary>
    GreaterOrEqual,

    /// <summary>
    /// Logical AND. The parser no longer builds a binary node with this operator: every
    /// <c>AND</c> chain is a <see cref="SqlLogicalExpression"/> (#1151).
    /// </summary>
    And,

    /// <summary>
    /// Logical OR. The parser no longer builds a binary node with this operator: every
    /// <c>OR</c> chain is a <see cref="SqlLogicalExpression"/> (#1151).
    /// </summary>
    Or,

    /// <summary>
    /// Concatenation or full-text query disjunction (<c>||</c>), according to the operand types.
    /// </summary>
    Concat,

    /// <summary>Integer bitwise AND (<c>&amp;</c>).</summary>
    BitwiseAnd,

    /// <summary>Integer bitwise OR (<c>|</c>).</summary>
    BitwiseOr,

    /// <summary>Integer bitwise XOR (<c>#</c>).</summary>
    BitwiseXor,

    /// <summary>Integer left shift (<c>&lt;&lt;</c>).</summary>
    ShiftLeft,

    /// <summary>Integer arithmetic right shift (<c>&gt;&gt;</c>).</summary>
    ShiftRight,

    /// <summary>JSON member or array element extraction (<c>-&gt;</c>).</summary>
    JsonAccess,

    /// <summary>JSON member or array element extraction as text (<c>-&gt;&gt;</c>).</summary>
    JsonTextAccess,

    /// <summary>Regular-expression match (<c>~</c>).</summary>
    RegexMatch,

    /// <summary>Case-insensitive regular-expression match (<c>~*</c>).</summary>
    RegexMatchInsensitive,

    /// <summary>Negated regular-expression match (<c>!~</c>).</summary>
    RegexNotMatch,

    /// <summary>Negated case-insensitive regular-expression match (<c>!~*</c>).</summary>
    RegexNotMatchInsensitive,

    /// <summary>
    /// For JSONB values or arrays, <c>@&gt;</c> tests whether the left operand contains the right operand.
    /// </summary>
    Contains,

    /// <summary>
    /// For JSONB values or arrays, <c>&lt;@</c> tests whether the left operand is contained in the right operand.
    /// </summary>
    ContainedBy,

    /// <summary>
    /// JSONB top-level string or key existence (<c>?</c>).
    /// </summary>
    JsonExists,

    /// <summary>
    /// JSONB existence of any supplied string or key (<c>?|</c>).
    /// </summary>
    JsonExistsAny,

    /// <summary>
    /// JSONB existence of all supplied strings or keys (<c>?&amp;</c>).
    /// </summary>
    JsonExistsAll,

    /// <summary>
    /// <c>&amp;&amp;</c> tests two arrays for overlap or forms the conjunction of two full-text queries.
    /// </summary>
    DoubleAmpersand,

    /// <summary>
    /// Full-text match (@@).
    /// </summary>
    TextMatch,

    /// <summary>
    /// Query phrase (&lt;-&gt;).
    /// </summary>
    QueryPhrase,
}
