namespace Assimalign.Cohesion.Database.Sql.Language;

public static partial class SqlExpressionRenderer
{
    private static string JsonFunction(SqlJsonFunctionExpression json)
    {
        string text = "JSON_" + json.Kind.ToString().ToUpperInvariant() + "(" + Expression(json.Context) + ", " + Expression(json.Path);
        for (int index = 0; index < json.Passing.Count; index++)
        {
            var argument = json.Passing[index];
            text += (index == 0 ? " PASSING " : ", ") + Expression(argument.Value) + " AS " + SourceIdentifier(argument.Name);
        }
        if (json.Returning is not null)
        { text += " RETURNING " + (json.ReturningType is { } type ? CastTarget(json.Returning) : Identifier(json.Returning)); }
        if (json.Kind == SqlJsonFunctionKind.Query)
        {
            text += json.Wrapper switch
            {
                SqlJsonWrapper.Conditional => " WITH CONDITIONAL ARRAY WRAPPER",
                SqlJsonWrapper.Unconditional => " WITH UNCONDITIONAL ARRAY WRAPPER",
                _ => " WITHOUT ARRAY WRAPPER",
            };
            text += json.OmitQuotes ? " OMIT QUOTES" : " KEEP QUOTES";
        }
        if (json.Kind != SqlJsonFunctionKind.Exists) { text += " " + Behavior(json.OnEmpty, json.EmptyDefault) + " ON EMPTY"; }
        return text + " " + Behavior(json.OnError, json.ErrorDefault) + " ON ERROR)";

        static string Behavior(SqlJsonBehavior behavior, SqlExpression? expression) => behavior switch
        {
            SqlJsonBehavior.Default => "DEFAULT " + Expression(expression!),
            SqlJsonBehavior.EmptyArray => "EMPTY ARRAY",
            SqlJsonBehavior.EmptyObject => "EMPTY OBJECT",
            _ => behavior.ToString().ToUpperInvariant(),
        };
    }
    private static string JsonConstructor(SqlFunctionCallExpression call, SqlJsonConstructorOptions options, string ordering)
    {
        var text = new System.Text.StringBuilder(call.FunctionName).Append('(');
        bool isObject = call.FunctionName is "JSON_OBJECT" or "JSON_OBJECTAGG";
        for (int index = 0; index < call.Arguments.Count; index++)
        {
            if (index != 0) { text.Append(", "); }
            text.Append(Expression(call.Arguments[index]));
            if (isObject) { text.Append(" : ").Append(Expression(call.Arguments[++index])); }
        }
        if (ordering.Length > 0) { text.Append(' ').Append(ordering); }
        if (options.AbsentOnNull is bool absent) { text.Append(absent ? " ABSENT ON NULL" : " NULL ON NULL"); }
        if (options.WithUniqueKeys is bool unique) { text.Append(unique ? " WITH UNIQUE KEYS" : " WITHOUT UNIQUE KEYS"); }
        if (options.Returning is { } returning)
        {
            if (call.Arguments.Count > 0) { text.Append(' '); }
            text.Append("RETURNING ").Append(options.ReturningType is null ? Identifier(returning) : CastTarget(returning));
        }
        text.Append(')');
        if (call.Filter is { } filter) { text.Append(" FILTER (WHERE ").Append(Expression(filter)).Append(')'); }
        return text.ToString();
    }
}
