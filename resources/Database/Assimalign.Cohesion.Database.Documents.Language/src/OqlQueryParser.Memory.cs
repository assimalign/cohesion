using System;
using System.Globalization;

using Assimalign.Cohesion.Database.Language;
using Assimalign.Cohesion.Database.Language.Internal;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Documents.Language;

public sealed partial class OqlQueryParser
{
    // All tokens remain live while the grammar builds the tree. Reserve both before
    // copying a token, including the nodes that the token can introduce.
    internal static long TokenBytes(Token token, bool first)
    {
        long text = ParseMemory.StringBytes(token.Value.Length);
        // Two 24-byte lexeme slots at list growth, plus the comprehension and call tables.
        const int slot = 48 + 8;
        // The first stored token also opens the root lists, initial arrays, diagnostic
        // queue and parser side tables. These fixed costs dominate short token streams.
        long root = first && token.Type != TokenType.Comment ? 3072 : 0;
        return root + (token.Type switch
        {
            TokenType.Comment => 0,
            TokenType.LeftParen or TokenType.LeftBracket or TokenType.LeftBrace => slot + 8 + text, // nesting stack
            TokenType.RightParen or TokenType.RightBracket or TokenType.RightBrace or
                TokenType.Comma or TokenType.Semicolon or TokenType.Dot or TokenType.Colon =>
                slot + 96 + text, // collection or projection wrapper, location and two list slots
            TokenType.Integer or TokenType.Float => slot + 192 + 2 * text, // literal, cloned JSON and its digits
            TokenType.String => slot + 88 + 2 * text, // literal, location, list slots and decoded value
            TokenType.Identifier or TokenType.Function => slot + 120 + text, // path, step and location
            TokenType.QuotedIdentifier => slot + 120 + 2 * text, // also the decoded name
            TokenType.Keyword => slot + 144 + text, // clause, location and child lists
            TokenType.Parameter => slot + 80 + 2 * text, // reference, location and name
            _ => slot + 200 + text, // operator, operands, locations and list growth
        });
    }

    private OqlQueryStatement RefuseMemory(Token token, int line)
    {
        _source = string.Empty;
        _tokens.Clear();
        _tokens.Capacity = 0;
        _diagnostics.Clear();
        var at = new Lexeme(token.Type, string.Empty, token.Position, token.Position + token.Value.Length, line);
        var statement = new OqlQueryStatement(EmptyExpression(at));
        statement.AddDiagnostic(new Diagnostic
        {
            Code = "CD05025",
            Message = string.Format(CultureInfo.CurrentCulture, ErrorMessages.ParseMemoryLimit, _parseMemoryLimit),
            Start = at.Start, End = at.End, Line = line,
            Severity = DiagnosticSeverity.Error, Location = DiagnosticLocation.Absolute,
        });
        return statement;
    }
}
