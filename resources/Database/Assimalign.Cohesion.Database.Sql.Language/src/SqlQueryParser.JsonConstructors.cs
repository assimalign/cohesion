using Assimalign.Cohesion.Database.Language;
using Assimalign.Cohesion.Database.Sql.Language.Internal;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Language;

public sealed partial class SqlQueryParser
{
    private SqlExpression ParseJsonConstructor(ref TokenLexer lexer, string name, int start)
    {
        // The call and its JSON options are retained even by an empty constructor.
        Charge(24 + 40, lexer.Current.Position, CurrentTokenEnd(ref lexer));
        Advance(ref lexer);
        bool isObject = name is "JSON_OBJECT" or "JSON_OBJECTAGG";
        bool aggregate = name is "JSON_OBJECTAGG" or "JSON_ARRAYAGG";
        var arguments = new SqlSyntaxList<SqlExpression>.Builder();
        var ordering = new SqlSyntaxList<SqlOrderByColumn>.Builder();
        SqlQueryBodyExpression? query = null;
        if (name == "JSON_ARRAY" && (IsKeyword(ref lexer, "SELECT") || IsKeyword(ref lexer, "WITH") || IsKeyword(ref lexer, "VALUES")))
        {
            // The rewrite below adds an outer SELECT with its projection and
            // source lists, a derived table and a one-argument aggregate.
            Charge(576, lexer.Current.Position, CurrentTokenEnd(ref lexer));
            if (IsKeyword(ref lexer, "VALUES"))
            {
                // VALUES also synthesizes the inner SELECT in place of ParseSubquery.
                Charge(256, lexer.Current.Position, CurrentTokenEnd(ref lexer));
                var rows = ParseValuesRows(ref lexer);
                var relation = new SqlValuesReference(rows, false, "json_array_values", []);
                query = new SqlSelectExpression([new(new SqlStarExpression(null), null)], [new(relation, [])],
                    null, [], null, [], null, null, false, null, Location.Create(1, 1, start, _lastTokenEnd));
            }
            else { query = ParseSubquery(ref lexer, scalar: true); }
            RefuseJsonConstructorFormat(ref lexer);
        }
        else if (aggregate || lexer.Current.Type != TokenType.RightParen && !IsWord(ref lexer, "RETURNING"))
        {
            do
            {
                if (isObject)
                {
                    ChargeListEntry(ref lexer, arguments.Count);
                    arguments.Add(ParseOperand(ref lexer, OperandRule.Expression));
                    if (lexer.Current.Type == TokenType.Colon || IsWord(ref lexer, "VALUE")) { Advance(ref lexer); }
                    else { AddExpectedDiagnostic(ref lexer, "VALUE or ':' after the JSON object key"); }
                }
                ChargeListEntry(ref lexer, arguments.Count);
                arguments.Add(ParseOperand(ref lexer, OperandRule.Expression));
                RefuseJsonConstructorFormat(ref lexer);
                if (aggregate || lexer.Current.Type != TokenType.Comma) { break; }
                Advance(ref lexer);
            } while (!IsAtEnd(ref lexer));
            if (name == "JSON_ARRAYAGG" && IsKeyword(ref lexer, "ORDER"))
            { ParseAggregateOrdering(ref lexer, ref ordering); }
        }

        bool? absent = null;
        bool? unique = null;
        if (arguments.Count != 0)
        {
            if (IsWord(ref lexer, "NULL") || IsWord(ref lexer, "ABSENT"))
            {
                absent = IsWord(ref lexer, "ABSENT");
                Advance(ref lexer);
                ExpectWord(ref lexer, "ON");
                ExpectWord(ref lexer, "NULL");
            }
            if (isObject && (IsWord(ref lexer, "WITH") || IsWord(ref lexer, "WITHOUT")))
            {
                unique = IsWord(ref lexer, "WITH");
                Advance(ref lexer);
                ExpectWord(ref lexer, "UNIQUE");
                if (IsWord(ref lexer, "KEYS")) { Advance(ref lexer); }
            }
        }

        string? returning = null;
        DatabaseTypeInfo? type = null;
        if (IsWord(ref lexer, "RETURNING"))
        {
            Advance(ref lexer);
            returning = ParseDefinitionType(ref lexer, "RETURNING", out type);
            RefuseJsonConstructorFormat(ref lexer);
        }
        Expect(ref lexer, TokenType.RightParen, "')' after the JSON constructor");
        var location = Location.Create(1, 1, start, _lastTokenEnd);
        var options = new SqlJsonConstructorOptions(absent, unique, returning, type);

        if (query is not null)
        {
            // JSON_ARRAY(query) is a scalar subquery over an array aggregate. The
            // derived column list also enforces the one-column requirement after * expands.
            const string relationName = "json_array_input";
            const string columnName = "value";
            var derived = new SqlDerivedTableReference(query, relationName, [columnName]);
            var argument = new SqlColumnReferenceExpression(columnName, relationName, null, location);
            var aggregation = new SqlFunctionCallExpression("JSON_ARRAYAGG", [argument], location, jsonConstructor: options);
            var select = new SqlSelectExpression([new(aggregation, null)], [new(derived, [])], null, [], null, [],
                null, null, false, null, location);
            return Nest(ref lexer, new SqlSubqueryExpression(select, location));
        }

        var call = new SqlFunctionCallExpression(name, arguments.Build(), location, orderBy: ordering.Build(),
            jsonConstructor: options);
        if (aggregate)
        {
            call = ParseCallFilter(ref lexer, call);
            if (IsKeyword(ref lexer, "OVER")) { return ParseOver(ref lexer, call); }
        }
        return Nest(ref lexer, call);
    }

    private static bool IsJsonConstructorFormat(ref TokenLexer lexer)
        => IsWord(ref lexer, "FORMAT") && TryPeekToken(lexer, out string next, out _) &&
            next.Equals("JSON", System.StringComparison.OrdinalIgnoreCase);

    private void RefuseJsonConstructorFormat(ref TokenLexer lexer)
    {
        if (!IsWord(ref lexer, "FORMAT")) { return; }
        int start = lexer.Current.Position;
        Advance(ref lexer);
        ExpectWord(ref lexer, "JSON");
        if (IsWord(ref lexer, "ENCODING"))
        {
            Advance(ref lexer);
            if (IsIdentifierOrKeyword(ref lexer)) { Advance(ref lexer); }
            else { AddExpectedDiagnostic(ref lexer, "a JSON encoding name"); }
        }
        AddSyntaxDiagnostic(start, _lastTokenEnd, ErrorMessages.JsonConstructorFormatUnsupported, "CS01096");
    }
}
