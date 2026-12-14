using Assimalign.Cohesion.Database.Sql.Language;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Internal;

[System.Diagnostics.DebuggerDisplay("SQL/JSON function")]
[System.Diagnostics.DebuggerTypeProxy(typeof(DebugView))]
internal sealed class SqlBoundJsonFunction : SqlBoundExpression
{
    internal SqlBoundJsonFunction(SqlJsonFunctionExpression syntax, SqlBoundExpression context, SqlJsonPath? path,
        (SqlBoundExpression Value, DatabaseType Type, int? DecimalScale)[] passing,
        SqlBoundCast conversion, SqlBoundExpression? emptyDefault, SqlBoundExpression? errorDefault)
        : base(SqlBoundExpressionKind.JsonFunction)
    { Syntax = syntax; Context = context; Path = path; Passing = passing; Conversion = conversion; EmptyDefault = emptyDefault; ErrorDefault = errorDefault; }
    internal SqlJsonFunctionExpression Syntax { get; }
    internal SqlBoundExpression Context { get; }
    internal SqlJsonPath? Path { get; }
    internal (SqlBoundExpression Value, DatabaseType Type, int? DecimalScale)[] Passing { get; }
    internal SqlBoundCast Conversion { get; }
    internal SqlBoundExpression? EmptyDefault { get; }
    internal SqlBoundExpression? ErrorDefault { get; }
    private sealed class DebugView { public DebugView(SqlBoundJsonFunction value) { _ = value; } }
}
