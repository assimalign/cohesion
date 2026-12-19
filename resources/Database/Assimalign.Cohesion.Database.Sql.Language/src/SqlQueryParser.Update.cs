using System;

namespace Assimalign.Cohesion.Database.Sql.Language;

using Assimalign.Cohesion.Database.Language;
using Assimalign.Cohesion.Database.Sql.Language.Internal;

public sealed partial class SqlQueryParser
{
    private SqlUpdateExpression ParseUpdate(ref TokenLexer lexer)
    {
        var pos = lexer.Current.Position;
        Advance(ref lexer); // consume UPDATE
        RejectDmlTop(ref lexer);

        var table = ParseRequiredTableReference(ref lexer);

        // SET is required: UPDATE t; used to execute with no assignments.
        var assignments = new SqlSyntaxList<SqlAssignment>.Builder();
        if (ExpectKeyword(ref lexer, "SET", "SET after the UPDATE table"))
        {
            assignments.Add(ParseAssignment(ref lexer, SubqueryContext.UpdateValue));

            while (!IsAtEnd(ref lexer) && lexer.Current.Type == TokenType.Comma)
            {
                Advance(ref lexer);
                assignments.Add(ParseAssignment(ref lexer, SubqueryContext.UpdateValue));
            }
        }

        SqlSyntaxList<SqlFromItem> sources = [];
        if (IsKeyword(ref lexer, "FROM"))
        {
            Advance(ref lexer);
            sources = ParseFromItems(ref lexer, dmlSource: true);
        }

        // WHERE
        SqlExpression? where = null;
        if (!IsAtEnd(ref lexer) && IsKeyword(ref lexer, "WHERE"))
        {
            Advance(ref lexer);
            where = ParseExpression(ref lexer);
        }

        var returning = ParseReturning(ref lexer, table, sources: sources);

        return new SqlUpdateExpression(table, assignments.Build(), where, null,
            Location.Create(1, 1, pos, _lastTokenEnd), returning, sources);
    }

    /// <summary>
    /// Parses <c>column = value</c>. The column and the <c>=</c> are required. A clause
    /// keyword in the column position means the column is missing, so
    /// <c>SET a = 1, WHERE id = 1</c> reports the trailing comma instead of assigning
    /// <c>(id = 1)</c> to a column named WHERE on every row (#1068).
    /// </summary>
    private SqlAssignment ParseAssignment(ref TokenLexer lexer, SubqueryContext context = SubqueryContext.Any)
    {
        int position = lexer.Current.Position;
        string columnName = string.Empty;
        if (IsNameToken(ref lexer))
        {
            columnName = CurrentIdentifierText(ref lexer);
            Advance(ref lexer);
            if (lexer.Current.Type == TokenType.LeftBracket)
            {
                ParseArraySubscripts(ref lexer, new SqlColumnReferenceExpression(columnName, null, null,
                    Location.Create(1, 1, position, _lastTokenEnd)), assignment: true);
            }
        }
        else
        {
            context = SubqueryContext.Any;
            AddExpectedDiagnostic(ref lexer, "a column name after SET or ','");
            if (lexer.Current.Type != TokenType.Equals)
            {
                // Leave the clause keyword or terminator to the UPDATE parser.
                return new SqlAssignment(columnName, new SqlLiteralExpression("NULL", SqlLiteralType.Null,
                    Location.Create(1, 1, position, position)));
            }
        }

        if (lexer.Current.Type == TokenType.Equals)
        {
            Advance(ref lexer);
        }
        else
        {
            context = SubqueryContext.Any;
            AddExpectedDiagnostic(ref lexer, "'=' after the SET column");
            if (!CanStartOperand(ref lexer))
            {
                return new SqlAssignment(columnName, new SqlLiteralExpression("NULL", SqlLiteralType.Null,
                    Location.Create(1, 1, position, position)));
            }
        }

        var value = ParseDefaultableValue(ref lexer, context);

        return new SqlAssignment(columnName, value);
    }
}
