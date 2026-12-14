using System;
using System.Collections.Generic;
using System.Globalization;

using Assimalign.Cohesion.Database.Language;

namespace Assimalign.Cohesion.Ide.Database.Internal;

internal sealed class OqlContext
{
    internal OqlContext(StatementTokens words)
    {
        Qualified = words[words.Cursor - 1].Type == TokenType.Dot;
        bool expression = false;
        bool foundSource = false;
        int depth = 0;
        string? collection = null;
        string? alias = null;
        for (int index = 0; index < words.Count; index++)
        {
            var word = words[index];
            if (word.Type is TokenType.LeftParen or TokenType.LeftBrace or TokenType.LeftBracket)
            {
                depth++;
                continue;
            }
            if (word.Type is TokenType.RightParen or TokenType.RightBrace or TokenType.RightBracket)
            {
                depth--;
                continue;
            }
            var previous = words[index - 1];
            // At an unfinished dot in the select list, a FROM to the right still introduces the source.
            if (depth != 0 || previous.Type == TokenType.Dot && (index != words.Cursor || previous.End == word.Start))
            {
                continue;
            }

            string symbol = word.Symbol;
            if (symbol == "FROM" && !words.IsDistinctFrom(index))
            {
                if (!foundSource)
                {
                    foundSource = true;
                    var source = words[index + 1];
                    var next = words[index + 2];
                    if (source.IsName && next.Type is not (TokenType.LeftParen or TokenType.LeftBracket or TokenType.Dot))
                    {
                        collection = source.Name;
                        alias = next.Symbol == "AS" ? words[index + 3].Name
                            : next.IsName && next.Symbol is not ("LEFT" or "JOIN" or "NEST" or "UNNEST" or "LET" or "WINDOW"
                                or "UNION" or "INTERSECT" or "EXCEPT" or "RETURNING") ? next.Name : collection;
                    }
                }
                // A FROM after the caret can supply the source without changing the completion position.
                if (index >= words.Cursor)
                {
                    break;
                }
                expression = false;
            }
            else if (index < words.Cursor)
            {
                expression = symbol switch
                {
                    "SELECT" or "WHERE" or "BY" or "HAVING" or "ON" or "UNNEST" or "LET" or "LETTING" or "RETURNING" => true,
                    "JOIN" or "NEST" or "INTO" or "USING" or "LIMIT" or "OFFSET" or "UNION" or "INTERSECT" or "EXCEPT" => false,
                    _ => expression,
                };
            }
        }

        if (!expression || collection is null)
        {
            return;
        }
        Alias = alias;
        if (!Qualified)
        {
            Collection = collection;
        }
        else if (ReadPath(words) is { } steps)
        {
            Collection = collection;
            Path = steps[0] == Alias ? steps[1..] : steps;
        }
    }

    internal string? Collection { get; }
    internal string? Alias { get; }
    internal bool Qualified { get; }
    internal string?[] Path { get; } = [];

    private static string?[]? ReadPath(StatementTokens words)
    {
        var steps = new List<string?>();
        int index = words.Cursor - 2;
        while (index >= 0)
        {
            var word = words[index];
            if (word.Type == TokenType.RightBracket && words[index - 2].Type == TokenType.LeftBracket)
            {
                var subscript = words[index - 1];
                if (subscript.Type == TokenType.String)
                {
                    steps.Add(subscript.Text[1..^1].Replace("''", "'", StringComparison.Ordinal));
                }
                else if (subscript.Type == TokenType.Integer && int.TryParse(subscript.Text, NumberStyles.None, CultureInfo.InvariantCulture, out _))
                {
                    // A concrete numeric subscript maps to the sample's shared element step.
                    steps.Add(null);
                }
                else
                {
                    return null;
                }
                index -= 3;
                continue;
            }

            bool member = words[index - 1].Type == TokenType.Dot;
            if (!word.IsName && !(member && word.Type == TokenType.Keyword))
            {
                return null;
            }
            steps.Add(word.Name);
            if (!member)
            {
                steps.Reverse();
                return [.. steps];
            }
            index -= 2;
        }
        return null;
    }
}
