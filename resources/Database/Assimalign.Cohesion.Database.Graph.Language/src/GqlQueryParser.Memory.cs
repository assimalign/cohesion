using System;
using System.Globalization;

using Assimalign.Cohesion.Database.Language;
using Assimalign.Cohesion.Database.Language.Internal;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Graph.Language;

public sealed partial class GqlQueryParser
{
    // All tokens remain live while the grammar builds the tree. Reserve both before
    // copying a token, including the nodes that the token can introduce.
    internal static long TokenBytes(Token token, bool first)
    {
        long text = ParseMemory.StringBytes(token.Value.Length);
        // List growth can leave half the 24-byte lexeme slots empty. Each child reference
        // in a growing list likewise needs two slots. Locations cost 32 bytes each.
        const int slot = 48;
        // The first stored token also opens the root lists, initial arrays, diagnostic
        // queue and parser side tables. These fixed costs dominate short token streams.
        long root = first && token.Type != TokenType.Comment ? 3072 : 0;
        // RETURN keeps the spelling of its projection, including names and literals.
        // A leading word can only introduce a statement, never a projection.
        long projection = first ? 0 : 2L * token.Value.Length;
        return root + (token.Type switch
        {
            TokenType.Comment => token.Value.StartsWith("--", StringComparison.Ordinal) ? 112 : 0, // dictionary entry and bucket at growth
            TokenType.LeftParen or TokenType.LeftBracket or TokenType.LeftBrace =>
                slot + 480 + text, // pattern, element, properties, child lists and locations
            TokenType.RightParen or TokenType.RightBracket or TokenType.RightBrace or
                TokenType.Comma or TokenType.Semicolon or TokenType.Dot or TokenType.Colon => slot + 8 + text, // nesting stack
            TokenType.Integer or TokenType.Float => slot + 120 + 2 * text, // literal, box, location and numeric text
            TokenType.String => slot + 216 + 2 * text + projection, // map entry, literal, locations and decoded value
            TokenType.Identifier or TokenType.Function => slot + 120 + text + projection, // reference, projection and location
            TokenType.QuotedIdentifier => slot + 120 + 2 * text + projection, // also the decoded name
            TokenType.Keyword => slot + 320 + text, // stage, projections, child lists and locations
            TokenType.Parameter => slot + 120 + 2 * text + projection, // reference, projection, location and name
            _ => slot + 96 + text, // operator, location and two operand slots
        });
    }

    private GqlQueryStatement RefuseMemory(Token token, int line)
    {
        _source = string.Empty;
        _tokens.Clear();
        _tokens.Capacity = 0;
        _lineComments.Clear();
        _lineComments.TrimExcess();
        _diagnostics.Clear();
        var at = new Lexeme(token.Type, string.Empty, token.Position, token.Position + token.Value.Length, line);
        var statement = new GqlQueryStatement(EmptyExpression(at));
        statement.AddDiagnostic(new Diagnostic
        {
            Code = "CG05034",
            Message = string.Format(CultureInfo.CurrentCulture, ErrorMessages.ParseMemoryLimit, _parseMemoryLimit),
            Start = at.Start, End = at.End, Line = line,
            Severity = DiagnosticSeverity.Error, Location = DiagnosticLocation.Absolute,
        });
        return statement;
    }
}
