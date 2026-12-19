using System;
using System.Collections.Generic;
using System.Text.Encodings.Web;
using System.Text.Json;

using Assimalign.Cohesion.Database.Language;
using Assimalign.Cohesion.Database.Sql.Language.Internal;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Language;

public sealed partial class SqlQueryParser
{
    // COLUMNS distinguishes the special form from a catalog call of the
    // same name, including a call in previously stored canonical SQL.
    private static bool HasJsonTableColumns(TokenLexer lexer)
    {
        int depth = 1;
        bool separator = false;
        var previous = TokenType.LeftParen;
        while (AdvancePastComments(ref lexer))
        {
            if (lexer.Current.Type == TokenType.LeftParen) { depth++; }
            else if (lexer.Current.Type == TokenType.RightParen)
            {
                if (--depth == 0) { break; }
            }
            else if (depth == 1)
            {
                if (lexer.Current.Type == TokenType.Comma) { separator = true; }
                else if (separator && previous is not (TokenType.Comma or TokenType.Dot) && IsWord(ref lexer, "COLUMNS"))
                {
                    var next = lexer;
                    if (AdvancePastComments(ref next) && next.Current.Type == TokenType.LeftParen) { return true; }
                }
            }
            previous = lexer.Current.Type;
        }
        return false;
    }

    private SqlRelationReference ParseJsonTable(ref TokenLexer lexer, int start)
    {
        Advance(ref lexer);
        var context = ParseOperand(ref lexer, OperandRule.Expression);
        if (IsWord(ref lexer, "FORMAT")) { Advance(ref lexer); ExpectWord(ref lexer, "JSON"); }
        Expect(ref lexer, TokenType.Comma, ",");
        var names = new HashSet<string>(StringComparer.Ordinal);
        var root = ParseJsonTablePath(ref lexer, names, context);
        Expect(ref lexer, TokenType.RightParen, ")");
        if (root is null) { return new SqlTableReference("?", null, null); }

        // Keep every SQL operand visible to the ordinary function walks, including
        // column DEFAULTs. The path tree supplies the grouping and ordinalities.
        var expressions = new SqlSyntaxList<SqlExpression>.Builder();
        Append(root);
        var call = new SqlFunctionCallExpression("json_table", expressions.Build(), Location.Create(1, 1, start, _lastTokenEnd));
        Nest(ref lexer, call);
        if (IsWord(ref lexer, "WITH") && FollowsWithOrdinality(lexer))
        { AddSyntaxDiagnostic(ref lexer, ErrorMessages.JsonTableSource); }
        string? alias = ParseSourceAlias(ref lexer, allowAnonymousList: true, out bool anonymousList);
        SqlSyntaxList<string> aliases = [];
        if ((alias is not null || anonymousList) && lexer.Current.Type == TokenType.LeftParen)
        {
            if (anonymousList || StartsResultColumns(lexer))
            { AddSyntaxDiagnostic(lexer.Current.Position, CurrentTokenEnd(ref lexer), ErrorMessages.JsonTableSource, "CS01093"); }
            aliases = ParseSourceColumns(ref lexer);
        }
        return new SqlTableFunctionReference(call, false, alias, aliases, [], root);

        void Append(SqlJsonTablePath level)
        {
            System.Runtime.CompilerServices.RuntimeHelpers.EnsureSufficientExecutionStack();
            expressions.Add(level.Query);
            foreach (var column in level.Columns)
            { if (column.Expression is not null) { expressions.Add(column.Expression); } }
            foreach (var child in level.Nested) { Append(child); }
        }
    }

    private SqlJsonTablePath? ParseJsonTablePath(ref TokenLexer lexer, HashSet<string> names, SqlExpression? context)
    {
        if (!TryEnterOperand(ref lexer)) { return null; }
        var path = JsonTableLiteral(ref lexer);
        string? name = null;
        if (IsWord(ref lexer, "AS"))
        {
            Advance(ref lexer);
            name = JsonTableName(ref lexer, names);
        }
        else if (context is not null)
        {
            // transformJsonTable names the root before checking explicit names.
            names.Add("json_table_path_0");
        }
        var passing = context is null ? [] : ParseJsonPassing(ref lexer);
        ExpectWord(ref lexer, "COLUMNS");
        Expect(ref lexer, TokenType.LeftParen, "(");
        var columns = new SqlSyntaxList<(string, SqlJsonFunctionExpression?)>.Builder();
        var nested = new SqlSyntaxList<SqlJsonTablePath>.Builder();
        bool numbered = false;
        do
        {
            int position = lexer.Current.Position;
            if (IsWord(ref lexer, "NESTED") && StartsNestedPath(lexer))
            {
                Advance(ref lexer);
                if (IsWord(ref lexer, "PATH")) { Advance(ref lexer); }
                if (ParseJsonTablePath(ref lexer, names, null) is { } child) { nested.Add(child); }
            }
            else
            {
                string column = JsonTableName(ref lexer, names);
                if (IsWord(ref lexer, "FOR"))
                {
                    if (numbered) { AddSyntaxDiagnostic(ref lexer, ErrorMessages.JsonTableOrdinality); }
                    numbered = true;
                    Advance(ref lexer);
                    ExpectWord(ref lexer, "ORDINALITY");
                    columns.Add((column, null));
                }
                else { columns.Add((column, ParseJsonTableColumn(ref lexer, column, position))); }
            }
            if (lexer.Current.Type != TokenType.Comma) { break; }
            Advance(ref lexer);
        } while (!NestingExceeded);
        Expect(ref lexer, TokenType.RightParen, ")");
        var error = SqlJsonBehavior.EmptyArray;
        if (context is not null)
        {
            if (IsWord(ref lexer, "PLAN"))
            {
                AddUnsupportedSurfaceDiagnostic(lexer.Current.Position, CurrentTokenEnd(ref lexer), ErrorMessages.JsonTablePlan);
                SkipQueryRemainder(ref lexer);
            }
            if (IsJsonBehavior(ref lexer))
            {
                error = ParseJsonBehavior(ref lexer, out _);
                if (error is not (SqlJsonBehavior.EmptyArray or SqlJsonBehavior.Error))
                { AddSyntaxDiagnostic(ref lexer, ErrorMessages.JsonBehaviorInvalid); }
                ExpectWord(ref lexer, "ON");
                ExpectWord(ref lexer, "ERROR");
            }
        }
        var query = new SqlJsonFunctionExpression(SqlJsonFunctionKind.Query, context ?? JsonRowItem(), path, passing,
            null, null, SqlJsonWrapper.Unconditional, false, SqlJsonBehavior.EmptyArray, null, error, null, path.Location);
        Nest(ref lexer, query);
        _expressionDepth--;
        return new SqlJsonTablePath(name, query, columns.Build(), nested.Build());
    }

    private static bool StartsNestedPath(TokenLexer lexer)
        => AdvancePastComments(ref lexer) && (lexer.Current.Type == TokenType.String || IsWord(ref lexer, "PATH"));

    private string JsonTableName(ref TokenLexer lexer, HashSet<string> names)
    {
        if (!IsNameToken(ref lexer))
        {
            AddExpectedDiagnostic(ref lexer, "a JSON_TABLE column or path name");
            return "?";
        }
        int position = lexer.Current.Position;
        string name = ParseSourceName(ref lexer);
        if (!names.Add(name))
        { AddSyntaxDiagnostic(position, _lastTokenEnd, ErrorMessages.JsonTableDuplicateName, "CS01097"); }
        return name;
    }

    private SqlLiteralExpression JsonTableLiteral(ref TokenLexer lexer)
    {
        int start = lexer.Current.Position;
        if (lexer.Current.Type != TokenType.String)
        {
            AddSyntaxDiagnostic(start, CurrentTokenEnd(ref lexer), ErrorMessages.JsonTablePathLiteral, "CS01068");
            return new SqlLiteralExpression("$", SqlLiteralType.String, null);
        }
        string text = UnquoteStringLiteral(CurrentText(ref lexer));
        Advance(ref lexer);
        return new SqlLiteralExpression(text, SqlLiteralType.String, Location.Create(1, 1, start, _lastTokenEnd));
    }

    private static SqlLiteralExpression JsonRowItem() => new("NULL", SqlLiteralType.Null, null);

    private SqlJsonFunctionExpression ParseJsonTableColumn(ref TokenLexer lexer, string name, int start)
    {
        string type = ParseDefinitionType(ref lexer, name, out var resolved);
        bool exists = IsWord(ref lexer, "EXISTS");
        bool formatted = IsWord(ref lexer, "FORMAT");
        if (exists) { Advance(ref lexer); }
        if (formatted) { Advance(ref lexer); ExpectWord(ref lexer, "JSON"); }
        SqlLiteralExpression path;
        if (IsWord(ref lexer, "PATH"))
        {
            Advance(ref lexer);
            path = JsonTableLiteral(ref lexer);
        }
        else
        {
            // One quoted member, even when the identifier contains path metacharacters.
            string key = JsonEncodedText.Encode(name, JavaScriptEncoder.UnsafeRelaxedJsonEscaping).ToString();
            path = new SqlLiteralExpression("$.\"" + key + "\"", SqlLiteralType.String, Location.Create(1, 1, start, _lastTokenEnd));
        }
        bool query = formatted || resolved?.Type is DatabaseType.Json or DatabaseType.JsonBinary ||
            IsWord(ref lexer, "WITH") || IsWord(ref lexer, "WITHOUT") || IsWord(ref lexer, "KEEP") || IsWord(ref lexer, "OMIT");
        var kind = exists ? SqlJsonFunctionKind.Exists : query ? SqlJsonFunctionKind.Query : SqlJsonFunctionKind.Value;
        var expression = ParseJsonOptions(ref lexer, kind, JsonRowItem(), path, [], type, resolved, start, column: true);
        Nest(ref lexer, expression);
        return expression;
    }
}
