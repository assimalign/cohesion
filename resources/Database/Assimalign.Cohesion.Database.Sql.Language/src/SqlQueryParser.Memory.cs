using System;
using System.Globalization;

using Assimalign.Cohesion.Database.Language;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Language;

public sealed partial class SqlQueryParser
{
    private readonly long _parseMemoryLimit;
    private long _remainingMemory;

    // Estimate retained x64 storage. The input belongs to the caller, but the parser
    // keeps its own UTF-16 copy. A string has a length and terminator and rounds up
    // to an eight-byte boundary. Use long even for a single token.
    private static long StringBytes(int length) => (22L + 2L * length + 7) & ~7L;

    // Charge on the grammar's forward pass, before materializing text or descending.
    // Lookahead and the deferred lexical/capability checks borrow the same tokens.
    private void ChargeToken(ref TokenLexer lexer)
    {
        var token = lexer.Current;
        int length = token.Value.Length;
        long bytes;
        switch (token.Type)
        {
            case TokenType.LeftParen:
            case TokenType.RightParen:
            case TokenType.Semicolon:
            case TokenType.Comma:
            case TokenType.Dot:
            case TokenType.Eof:
                return;
            case TokenType.Integer:
            case TokenType.Float:
            case TokenType.String:
                // Literal (48), Location (32), and the unquoted value.
                bytes = 80 + StringBytes(token.Type == TokenType.String ? Math.Max(0, length - 2) : length);
                break;
            case TokenType.Identifier:
            case TokenType.QuotedIdentifier:
            case TokenType.Function:
            case TokenType.Parameter:
                bytes = 96 + StringBytes(length);
                break;
            case TokenType.Keyword:
                // A logical chain retains one slot per link, not a binary node.
                bytes = IsKeyword(ref lexer, "AND") || IsKeyword(ref lexer, "OR") ? 8 : 80;
                break;
            default:
                // Operator node and source location.
                bytes = 88;
                break;
        }
        Charge(bytes, token.Position, token.Position + length);
    }

    // SqlSyntaxList.Builder stores up to four entries in an exact array on
    // publication, then doubles. Count only the new capacity, never old arrays.
    // Include a per-entry wrapper when the expression tokens only cover its contents.
    private void ChargeListEntry(ref TokenLexer lexer, int count, int itemBytes = 0)
    {
        long bytes = count switch
        {
            0 => 32 + 24 + 8, // list, array header, first reference
            < 4 => 8,
            _ when (count & (count - 1)) == 0 => 8L * count,
            _ => 0,
        };
        Charge(bytes + itemBytes, lexer.Current.Position, CurrentTokenEnd(ref lexer));
    }

    private void Charge(long bytes, int start, int end)
    {
        if (bytes > _remainingMemory) { throw new ParseMemoryExceededException(start, end); }
        _remainingMemory -= bytes;
    }

    // A refusal unwinds every active builder immediately. Recovery at a synthetic
    // EOF could otherwise publish a partial list or allocate further diagnostics.
    private sealed class ParseMemoryExceededException : Exception
    {
        internal ParseMemoryExceededException(int start, int end)
        {
            Start = start;
            End = end;
        }

        internal int Start { get; }
        internal int End { get; }
    }

    /// <inheritdoc />
    protected override QueryStatement ParseCore(TokenLexer lexer, ReadOnlySpan<char> query)
    {
        _remainingMemory = _parseMemoryLimit;
        _sourceText = string.Empty;
        try
        {
            // Fixed statement/root state and the source copy precede the first node.
            long initial = 256 + StringBytes(query.Length);
            if (initial > _remainingMemory)
            {
                AdvancePastComments(ref lexer);
                throw new ParseMemoryExceededException(lexer.Current.Position, CurrentTokenEnd(ref lexer));
            }
            _remainingMemory -= initial;
            return ParseStatement(lexer, query);
        }
        catch (ParseMemoryExceededException failure)
        {
            _parseDiagnostics.Clear();
            _acceptedScalarQueries = null;
            _windowFunctionDiagnostics = null;
            _jsonExistenceOperatorPositions = null;
            var statement = new SqlQueryStatement(new SqlQueryExpression(SqlQueryCommandType.Unknown, _sourceText, null));
            statement.AddDiagnostic(new Diagnostic
            {
                Code = "CS05114",
                Message = string.Format(CultureInfo.CurrentCulture, ErrorMessages.ParseMemoryLimit, _parseMemoryLimit),
                Start = failure.Start,
                End = failure.End,
                Severity = DiagnosticSeverity.Error,
                Location = DiagnosticLocation.Absolute,
            });
            return statement;
        }
    }
}
