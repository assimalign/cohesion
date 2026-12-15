using System.Runtime.CompilerServices;
using System.Text;

namespace Assimalign.Cohesion.Database.Sql.Language;

public static partial class SqlExpressionRenderer
{
    private static string JsonFunction(SqlJsonFunctionExpression json)
    {
        string text = "JSON_" + json.Kind.ToString().ToUpperInvariant() + "(" + Expression(json.Context) + ", " + Expression(json.Path);
        text += JsonPassing(json);
        if (json.Returning is not null) { text += " RETURNING " + JsonType(json); }
        return text + JsonOptions(json) + ")";
    }

    private static string JsonPassing(SqlJsonFunctionExpression json)
    {
        string text = "";
        for (int index = 0; index < json.Passing.Count; index++)
        {
            var argument = json.Passing[index];
            text += (index == 0 ? " PASSING " : ", ") + Expression(argument.Value) + " AS " + SourceIdentifier(argument.Name);
        }
        return text;
    }

    private static string JsonType(SqlJsonFunctionExpression json)
        => json.ReturningType is not null ? CastTarget(json.Returning!) : Identifier(json.Returning!);

    private static string JsonOptions(SqlJsonFunctionExpression json)
    {
        string text = "";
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
        return text + " " + Behavior(json.OnError, json.ErrorDefault) + " ON ERROR";

        static string Behavior(SqlJsonBehavior behavior, SqlExpression? expression) => behavior switch
        {
            SqlJsonBehavior.Default => "DEFAULT " + Expression(expression!),
            SqlJsonBehavior.EmptyArray => "EMPTY ARRAY",
            SqlJsonBehavior.EmptyObject => "EMPTY OBJECT",
            _ => behavior.ToString().ToUpperInvariant(),
        };
    }

    private static string JsonTable(SqlJsonTablePath root)
    {
        var builder = new StringBuilder("JSON_TABLE(").Append(Expression(root.Query.Context)).Append(", ");
        AppendPath(root);
        return builder.Append(root.Query.OnError == SqlJsonBehavior.Error ? " ERROR ON ERROR)" : " EMPTY ON ERROR)").ToString();

        void AppendPath(SqlJsonTablePath level)
        {
            RuntimeHelpers.EnsureSufficientExecutionStack();
            builder.Append(Expression(level.Query.Path));
            if (level.Name is not null) { builder.Append(" AS ").Append(SourceIdentifier(level.Name)); }
            builder.Append(JsonPassing(level.Query)).Append(" COLUMNS (");
            bool comma = false;
            foreach (var (name, column) in level.Columns)
            {
                if (comma) { builder.Append(", "); }
                comma = true;
                builder.Append(SourceIdentifier(name));
                if (column is null) { builder.Append(" FOR ORDINALITY"); continue; }
                builder.Append(' ').Append(JsonType(column));
                if (column.Kind == SqlJsonFunctionKind.Query) { builder.Append(" FORMAT JSON"); }
                if (column.Kind == SqlJsonFunctionKind.Exists) { builder.Append(" EXISTS"); }
                builder.Append(" PATH ").Append(Expression(column.Path)).Append(JsonOptions(column));
            }
            foreach (var nested in level.Nested)
            {
                if (comma) { builder.Append(", "); }
                comma = true;
                builder.Append("NESTED PATH ");
                AppendPath(nested);
            }
            builder.Append(')');
        }
    }
}
