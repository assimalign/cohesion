using System;
using System.Collections.Generic;
using System.Threading;

using Assimalign.Cohesion.Database.Language;

namespace Assimalign.Cohesion.Ide.Database.Internal;

internal readonly record struct ScriptStatement(string Text, TextRange Range);

internal static class ScriptSplitter
{
    // The engines' token boundaries preserve quoted semicolons, nested block comments and
    // all line terminators. Only GQL consumes the start of a "--" comment after "<".
    public static List<ScriptStatement> Split(QueryRequest request, CancellationToken cancellationToken = default)
    {
        int start = request.SelectionStart ?? 0;
        int end = request.SelectionEnd ?? request.Text.Length;
        if (request.SelectionStart.HasValue != request.SelectionEnd.HasValue
            || start < 0 || start > end || end > request.Text.Length)
        {
            throw ToolException.Create(ToolErrorCode.InvalidParams, ErrorMessages.SelectionInvalid);
        }

        // A caret has no selected text. Database queries still run the complete script.
        return start == end
            ? Split(request.Language, request.Text, 0, request.Text.Length, cancellationToken)
            : Split(request.Language, request.Text, start, end, cancellationToken);
    }

    internal static List<ScriptStatement> Split(string language, string text, int start, int end,
        CancellationToken cancellationToken = default)
    {
        var statements = new List<ScriptStatement>();
        var lexer = new TokenLexer(text.AsSpan(start, end - start), new TokenLexerOptions
        {
            Keywords = ReadOnlySpan<string>.Empty,
            RecognizeLeftArrow = language == "gql",
        });
        int segment = start;
        bool hasContent = false;
        while (lexer.MoveNext())
        {
            cancellationToken.ThrowIfCancellationRequested();
            Token token = lexer.Current;
            if (token.Type == TokenType.Semicolon)
            {
                int next = start + token.Position + token.Value.Length;
                if (hasContent)
                {
                    Add(statements, text, segment, next);
                }

                segment = next;
                hasContent = false;
            }
            else if (token.Type != TokenType.Comment)
            {
                hasContent = true;
            }
        }

        if (hasContent)
        {
            Add(statements, text, segment, end);
        }

        return statements;
    }

    private static void Add(List<ScriptStatement> statements, string text, int start, int end)
    {
        ReadOnlySpan<char> segment = text.AsSpan(start, end - start).TrimStart();
        int position = end - segment.Length;
        segment = segment.TrimEnd();
        statements.Add(new ScriptStatement(segment.ToString(), new TextRange(position, position + segment.Length)));
    }
}
