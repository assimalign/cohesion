using System.Linq;

using Assimalign.Cohesion.Database.Types;

// Deviates from the repo RootNamespace rule per shared-source design: the stateless SQL
// expression reader keeps its owning language namespace in the schema validator and script renderer.
namespace Assimalign.Cohesion.Database.Sql.Language.Internal;

internal static class SqlScalarExpressionReader
{
    private const string carrierTable = "__persisted";

    internal static SqlExpression? ParseDeclaration(string text, out Diagnostic? error)
    {
        var expression = Parse(text, SqlQueryParserOptions.DefaultExpressionNestingLimit, out error);
        // Grouping exposes a terminator or trailing comment that escapes the expression.
        // Use the ceiling so the extra parentheses do not reduce the declaration limit.
        if (expression is null || ParseAtCeiling($"({text})", out error) is null)
        {
            return null;
        }
        return expression;
    }

    internal static SqlExpression? ParseAtCeiling(string text, out Diagnostic? error)
        => Parse(text, SqlQueryParserOptions.MaximumExpressionNestingLimit, out error);

    private static SqlExpression? Parse(string text, int nestingLimit, out Diagnostic? error)
    {
        var parser = new SqlQueryParser(new SqlQueryParserOptions { ExpressionNestingLimit = nestingLimit });
        var statement = parser.Parse($"SELECT * FROM {carrierTable} WHERE {text}");
        error = statement.Diagnostics.FirstOrDefault(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        if (error is not null ||
            statement is not SqlQueryStatement { SqlExpression: SqlSelectExpression select } ||
            select.IsDistinct || select.Columns.Count != 1 ||
            select.Columns[0] is not { Expression: SqlStarExpression, Alias: null } ||
            select.From is not [{ Table: SqlTableReference { TableName: carrierTable, SchemaName: null, Alias: null }, Joins.Count: 0 }] ||
            select.GroupBy.Count > 0 || select.Having is not null ||
            select.OrderBy.Count > 0 || select.Limit is not null || select.Offset is not null)
        {
            return null;
        }
        return select.Where;
    }
}
