using Assimalign.Cohesion.Database.Language;
using Assimalign.Cohesion.Database.Sql.Language;

namespace Assimalign.Cohesion.Database.Sql.Internal;

/// <summary>Bound Boolean regular-expression match. Only the statement retains compiled patterns.</summary>
[System.Diagnostics.DebuggerDisplay("SqlBoundRegex")]
[System.Diagnostics.DebuggerTypeProxy(typeof(DebugView))]
internal sealed class SqlBoundRegex : SqlBoundExpression
{
    internal SqlBoundRegex(SqlBoundExpression operand, SqlBoundExpression pattern, SqlBoundExpression? escape,
        bool ignoreCase, bool negated, SqlBoundCollation collation, Location? location)
        : base(SqlBoundExpressionKind.Regex)
    {
        Operand = operand;
        Pattern = pattern;
        Escape = escape;
        IgnoreCase = ignoreCase;
        Negated = negated;
        Collation = collation;
        Location = location;
    }

    internal SqlBoundExpression Operand { get; }
    internal SqlBoundExpression Pattern { get; }
    // A missing bound escape denotes ARE. SIMILAR's omitted ESCAPE binds to a backslash.
    internal SqlBoundExpression? Escape { get; }
    internal bool IgnoreCase { get; }
    internal bool Negated { get; }
    internal SqlBoundCollation Collation { get; }
    internal Location? Location { get; }

    internal string Operator => Escape is not null ? (Negated ? "NOT SIMILAR TO" : "SIMILAR TO")
        : IgnoreCase ? (Negated ? "!~*" : "~*") : (Negated ? "!~" : "~");

    internal static bool IsOperator(SqlBinaryOperator op)
        => op is SqlBinaryOperator.RegexMatch or SqlBinaryOperator.RegexNotMatch or
            SqlBinaryOperator.RegexMatchInsensitive or SqlBinaryOperator.RegexNotMatchInsensitive;

    private sealed class DebugView
    {
        public DebugView(SqlBoundRegex value) { _ = value; }
    }
}
