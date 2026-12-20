using System.Globalization;

using Assimalign.Cohesion.Database.Language;
using Assimalign.Cohesion.Database.Sql.Language.Internal;

namespace Assimalign.Cohesion.Database.Sql.Language;

public sealed partial class SqlQueryParser
{
    private static bool FollowsWithOrdinality(TokenLexer lexer) =>
        AdvancePastComments(ref lexer) && IsWord(ref lexer, "ORDINALITY");

    // Peek on a copy. A table name with no following '(' keeps the ordinary table path.
    private static bool StartsTableFunction(TokenLexer lexer, out bool rowsFrom)
    {
        rowsFrom = false;
        if (!IsIdentifierOrKeyword(ref lexer)) { return false; }
        var name = lexer;
        if (!AdvancePastComments(ref lexer)) { return false; }
        if (lexer.Current.Type == TokenType.LeftParen) { return IsNameToken(ref name); }
        rowsFrom = IsKeyword(ref name, "ROWS") && IsKeyword(ref lexer, "FROM");
        return rowsFrom;
    }

    private SqlRelationReference ParseTableFunction(ref TokenLexer lexer, bool rowsFrom)
    {
        if (rowsFrom)
        {
            Advance(ref lexer); // ROWS
            Advance(ref lexer); // FROM
            if (!Expect(ref lexer, TokenType.LeftParen, _errorRowsFromOpeningExpected) ||
                !StartsTableFunction(lexer, out bool nested) || nested)
            {
                AddSyntaxDiagnostic(ref lexer, ErrorMessages.TableFunctionExpected);
                return new SqlTableReference("?", null, null);
            }
        }

        int start = lexer.Current.Position;
        int end = CurrentTokenEnd(ref lexer);
        // A function in FROM retains a table reference around the call.
        Charge(64, start, end);
        bool quoted = lexer.Current.Type == TokenType.QuotedIdentifier;
        string name = ParseSourceName(ref lexer);
        if (rowsFrom && name.ToUpperInvariant() is "UNNEST" or "REGEXP_MATCHES" or "REGEXP_SPLIT_TO_TABLE")
        { AddUnsupportedSurfaceDiagnostic(start, end, "ROWS FROM"); }
        EnterLeaf();
        if (!quoted && name == "json_table" && HasJsonTableColumns(lexer))
        {
            if (rowsFrom) { AddSyntaxDiagnostic(start, end, ErrorMessages.TableFunctionExpected); }
            return ParseJsonTable(ref lexer, start);
        }
        int previousErrors = _parseDiagnostics.Count;
        if (ParseFunctionCallArgs(ref lexer, name, start, quoted) is not SqlFunctionCallExpression
            { Quantifier: SqlSetQuantifier.Default, Filter: null, OrderBy.Count: 0 } call ||
            call.Arguments is [SqlStarExpression])
        {
            if (_parseDiagnostics.Count == previousErrors)
            {
                AddUnsupportedSurfaceDiagnostic(start, end, ErrorMessages.TableFunctionExpected);
            }
            return new SqlTableReference("?", null, null);
        }

        SqlSyntaxList<SqlFunctionParameter> definitions = [];
        if (rowsFrom)
        {
            if (IsKeyword(ref lexer, "AS"))
            {
                Advance(ref lexer);
                definitions = ParseResultColumns(ref lexer);
            }
            if (lexer.Current.Type == TokenType.Comma)
            {
                AddUnsupportedSurfaceDiagnostic(lexer.Current.Position, CurrentTokenEnd(ref lexer), ErrorMessages.MultipleTableFunctions);
                SkipQueryRemainder(ref lexer);
            }
            SkipToClosingParenthesis(ref lexer);
        }

        bool ordinality = IsKeyword(ref lexer, "WITH");
        if (ordinality)
        {
            Advance(ref lexer);
            ExpectWord(ref lexer, "ORDINALITY");
        }

        string? alias = ParseSourceAlias(ref lexer, allowAnonymousList: true, out bool anonymousList);
        SqlSyntaxList<string> columns = [];
        if ((alias is not null || anonymousList) && lexer.Current.Type == TokenType.LeftParen)
        {
            if (anonymousList || StartsResultColumns(lexer))
            {
                // PostgreSQL transformRangeFunction requires definitions *inside* ROWS FROM
                // when numbering the rows, and allows only one definition per function.
                if (ordinality || definitions.Count > 0)
                {
                    AddSyntaxDiagnostic(lexer.Current.Position, CurrentTokenEnd(ref lexer),
                        ordinality ? ErrorMessages.OrdinalityDefinitionList : ErrorMessages.DuplicateDefinitionList, "CS01093");
                }
                definitions = ParseResultColumns(ref lexer);
            }
            else { columns = ParseSourceColumns(ref lexer); }
        }
        return new SqlTableFunctionReference(call, ordinality, alias, columns, definitions);
    }

    private SqlValuesReference ParseValuesReference(ref TokenLexer lexer, bool lateral)
    {
        var rows = ParseValuesRows(ref lexer);
        SkipToClosingParenthesis(ref lexer);
        string? alias = ParseSourceAlias(ref lexer, allowAnonymousList: false, out _);
        return new SqlValuesReference(rows, lateral, alias,
            alias is not null && lexer.Current.Type == TokenType.LeftParen ? ParseSourceColumns(ref lexer) : []);
    }

    private SqlSyntaxList<SqlSyntaxList<SqlExpression>> ParseValuesRows(ref TokenLexer lexer)
    {
        var rows = new SqlSyntaxList<SqlSyntaxList<SqlExpression>>.Builder();
        do
        {
            Advance(ref lexer); // VALUES or comma
            int start = lexer.Current.Position;
            ChargeListEntry(ref lexer, rows.Count);
            var row = ParseSingleValueRow(ref lexer);
            if (rows.Count > 0 && row.Count != rows[0].Count)
            {
                AddSyntaxDiagnostic(start, lexer.Current.Position, ErrorMessages.ValuesWidthMismatch);
            }
            foreach (var expression in row)
            {
                if (expression is SqlDefaultExpression { Location: { } position })
                {
                    AddSyntaxDiagnostic(position.Start, position.End, ErrorMessages.SqlQueryParserParsePrimaryVoid);
                }
            }
            rows.Add(row);
        } while (lexer.Current.Type == TokenType.Comma);
        return rows.Build();
    }

    private string? ParseSourceAlias(ref TokenLexer lexer, bool allowAnonymousList, out bool anonymousList)
    {
        bool hasAs = IsKeyword(ref lexer, "AS");
        if (hasAs) { Advance(ref lexer); }
        anonymousList = hasAs && allowAnonymousList && lexer.Current.Type == TokenType.LeftParen;
        if (anonymousList) { return null; }
        if (IsNameToken(ref lexer) && (hasAs || !IsJsonConstructorFormat(ref lexer) && !TryReadSelectLockingStrength(lexer, out _)))
        {
            return ParseSourceName(ref lexer);
        }
        if (hasAs) { AddExpectedDiagnostic(ref lexer, ErrorMessages.SourceAliasExpected); }
        return null;
    }

    private string ParseSourceName(ref TokenLexer lexer)
    {
        bool quoted = lexer.Current.Type == TokenType.QuotedIdentifier;
        string name = CurrentIdentifierText(ref lexer);
        Advance(ref lexer);
        return quoted ? name : name.ToLowerInvariant();
    }

    private SqlSyntaxList<string> ParseSourceColumns(ref TokenLexer lexer)
    {
        var names = new SqlSyntaxList<string>.Builder();
        do
        {
            Advance(ref lexer);
            if (!IsNameToken(ref lexer))
            {
                AddSyntaxDiagnostic(ref lexer, ErrorMessages.QueryParserParseRelationReferenceVoid4);
                break;
            }
            names.Add(ParseSourceName(ref lexer));
        } while (lexer.Current.Type == TokenType.Comma);
        SkipToClosingParenthesis(ref lexer);
        return names.Build();
    }

    private static bool StartsResultColumns(TokenLexer lexer) =>
        AdvancePastComments(ref lexer) && IsNameToken(ref lexer) &&
        AdvancePastComments(ref lexer) && IsIdentifierOrKeyword(ref lexer);

    private SqlSyntaxList<SqlFunctionParameter> ParseResultColumns(ref TokenLexer lexer)
    {
        if (!Expect(ref lexer, TokenType.LeftParen, _errorResultColumnsOpeningExpected)) { return []; }
        var columns = new SqlSyntaxList<SqlFunctionParameter>.Builder();
        while (true)
        {
            if (!IsNameToken(ref lexer))
            {
                AddSyntaxDiagnostic(ref lexer, ErrorMessages.QueryParserParseRelationReferenceVoid4);
                break;
            }
            string name = ParseSourceName(ref lexer);
            string type = ParseDefinitionType(ref lexer, string.Format(CultureInfo.CurrentCulture, _errorColumnSubject, name));
            columns.Add(new SqlFunctionParameter(name, type));
            if (lexer.Current.Type != TokenType.Comma) { break; }
            Advance(ref lexer);
        }
        SkipToClosingParenthesis(ref lexer);
        return columns.Build();
    }
}
