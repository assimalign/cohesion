using System;
using System.Collections.Generic;
using System.Threading;

using Assimalign.Cohesion.Database.Documents.Language;
using Assimalign.Cohesion.Database.Graph.Language;
using Assimalign.Cohesion.Database.Language;
using Assimalign.Cohesion.Database.Sql.Language;

namespace Assimalign.Cohesion.Ide.Database.Internal;

// Preserve source spelling and positions, including for names declared after the caret.
internal readonly record struct Word(TokenType Type, string Text, int Start)
{
    internal int End => Start + Text.Length;
    internal bool IsName => Type is TokenType.Identifier or TokenType.QuotedIdentifier or TokenType.Function;
    internal string Symbol => Type is TokenType.Keyword or TokenType.Identifier or TokenType.Function
        ? Text.ToUpperInvariant() : Text;
    internal string Name => Type == TokenType.QuotedIdentifier
        ? Text[1..(Text.Length > 1 && Text[^1] == '"' ? ^1 : ^0)].Replace("\"\"", "\"", StringComparison.Ordinal)
        : Text;
    internal string SqlName => Type == TokenType.QuotedIdentifier ? Name : Text.ToLowerInvariant();
}

internal sealed class StatementTokens
{
    private static readonly HashSet<string> _sqlReserved = new(SqlLanguageProfile.RecognizedUnsupportedVocabulary,
        StringComparer.OrdinalIgnoreCase);
    // SQL treats SCHEMA, the user DDL vocabulary and the words on clustering as contextual words.
    private static readonly string[] _sqlKeywords =
    [
        .. SqlLanguageProfile.Instance.Keywords, "SCHEMA", "USER", "ROLE", "PASSWORD", "ISSUER",
        "SUBJECT", "EXTERNAL", "PROVIDER", "READER", "WRITER", "OWNER", "CLUSTERED", "NONCLUSTERED",
        "DROP_EXISTING", "OFF"
    ];
    // The OQL parser recognizes DML and join verbs contextually, outside Profile.Keywords.
    private static readonly string[] _oqlKeywords =
    [
        .. OqlLanguageProfile.Instance.Keywords,
        OqlClauses.Insert, OqlClauses.Upsert, OqlClauses.Update, OqlClauses.Delete, OqlClauses.Merge,
        OqlClauses.Returning, OqlClauses.Values, OqlClauses.Explain, OqlClauses.Join, OqlClauses.Nest,
        OqlClauses.Unnest, OqlClauses.Union, OqlClauses.Intersect, OqlClauses.Except, "INTO"
    ];
    private static readonly string[] _gqlKeywords = [.. GqlLanguageProfile.Instance.Keywords, GqlClauses.Explain];

    internal ReadOnlySpan<string> Keywords => KeywordsFor(Profile);

    internal static ReadOnlySpan<string> KeywordsFor(QueryLanguageProfile profile) =>
        profile == SqlLanguageProfile.Instance ? _sqlKeywords
        : profile == OqlLanguageProfile.Instance ? _oqlKeywords
        : profile == GqlLanguageProfile.Instance ? _gqlKeywords : profile.Keywords;

    internal static QueryLanguageProfile ProfileFor(string language) => language switch
    {
        "sql" => SqlLanguageProfile.Instance,
        "oql" => OqlLanguageProfile.Instance,
        "gql" => GqlLanguageProfile.Instance,
        _ => throw ToolException.Create(ToolErrorCode.InvalidParams, ErrorMessages.QueryTargetInvalid),
    };

    private readonly List<Word> _words = [];
    internal QueryLanguageProfile Profile { get; }
    internal int Count => _words.Count;
    internal int Cursor { get; }
    internal int Hover { get; } = -1;
    internal bool Suppressed { get; }
    internal Word this[int index] => (uint)index < (uint)Count ? _words[index] : new Word(TokenType.Eof, "", -1);

    internal StatementTokens(LanguageDocument document, int offset, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(offset, document.Text.Length);
        Profile = ProfileFor(document.Language);

        // A trailing space lets the lexer distinguish a closed literal/comment from one
        // that consumes the caret at EOF (including escaped quotes and nested comments).
        string text = offset == document.Text.Length ? document.Text + " " : document.Text;
        var lexer = new TokenLexer(text, Profile.ToLexerOptions());
        while (lexer.MoveNext())
        {
            cancellationToken.ThrowIfCancellationRequested();
            var token = lexer.Current;
            int end = token.Position + token.Value.Length;
            if (token.Type == TokenType.Semicolon)
            {
                if (token.Position >= offset)
                {
                    break;
                }
                _words.Clear();
                Cursor = 0;
                continue;
            }

            if (token.Type is TokenType.String or TokenType.Comment && token.Position < offset
                && (offset < end || offset == end && token.Value.StartsWith("--")))
            {
                Suppressed = true;
                return;
            }
            if (token.Type == TokenType.Comment)
            {
                continue;
            }

            var word = new Word(token.Type, token.Value.ToString(), token.Position);
            if (token.Position <= offset && offset < end)
            {
                Hover = Count;
            }
            // For a partially typed word complete in the context immediately before it.
            if (end < offset || end == offset && !word.IsName && token.Type != TokenType.Keyword)
            {
                Cursor = Count + 1;
            }
            _words.Add(word);
        }
    }

    internal string Quote(string name)
    {
        var lexer = new TokenLexer(name, Profile.ToLexerOptions());
        if (lexer.MoveNext() && lexer.Current.Type == TokenType.Identifier && lexer.Current.Value.Length == name.Length
            && (Profile != SqlLanguageProfile.Instance || name == name.ToLowerInvariant() && !_sqlReserved.Contains(name)))
        {
            return name;
        }
        return "\"" + name.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";
    }

    internal bool ExpectsCollection(out string? schema)
    {
        int index = Cursor - 1;
        schema = null;
        if (this[index].Type == TokenType.Dot && this[index - 1].IsName)
        {
            schema = this[index - 1].Name;
            index -= 2;
        }
        string previous = this[index].Symbol;
        return this[index - 1].Type != TokenType.Dot && (previous is "JOIN" or "NEST" or "INTO" or "UPDATE" or "USING" or "COLLECTION"
            || previous == "FROM" && !IsDistinctFrom(index)
            || previous == "EXISTS" && (this[index - 2].Symbol == "COLLECTION" || this[index - 3].Symbol == "COLLECTION")
            || previous == "ON" && _words.Exists(word => word.Symbol == "INDEX"));
    }

    internal bool IsDistinctFrom(int index) => this[index - 1].Symbol == "DISTINCT"
        && (this[index - 2].Symbol == "IS" || this[index - 2].Symbol == "NOT" && this[index - 3].Symbol == "IS");
}
