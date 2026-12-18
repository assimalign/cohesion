using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

using Assimalign.Cohesion.Database.Language;

namespace Assimalign.Cohesion.Ide.Database.Internal;

// Lex once, then resolve names per statement. A projection can precede its FROM alias.
// Keep the buffers across semicolons and never build a parse tree or visit the wire.
internal static class QueryClassifier
{
    // TokenLexer normally compares each identifier to every keyword and function.
    // For whole-file scans, index the same vocabulary once and keep the dialect's lexer options.
    private sealed record Vocabulary(FrozenSet<string> Keywords, FrozenSet<string> Functions)
    {
        internal TokenType Resolve(string name) => Keywords.Contains(name) ? TokenType.Keyword
            : Functions.Contains(name) ? TokenType.Function : TokenType.Identifier;
    }

    private static readonly FrozenDictionary<string, Vocabulary> _vocabulary =
        new[] { "sql", "oql", "gql" }.ToFrozenDictionary(id => id, id =>
        {
            var profile = StatementTokens.ProfileFor(id);
            var comparer = profile.IsCaseSensitive ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;
            return new Vocabulary(StatementTokens.KeywordsFor(profile).ToArray().ToFrozenSet(comparer),
                profile.Functions.ToArray().ToFrozenSet(comparer));
        });

    // The GQL parser treats catalog subjects as contextual words. LABELS is also a function.
    private static readonly FrozenSet<string> _gqlShowKeywords = new[]
    {
        "LABELS", "RELATIONSHIP", "TYPES", "PROPERTY", "KEYS", "INDEXES", "CONSTRAINTS",
        "CURRENT", "GRAPH", "TYPE", "OBJECT", "OWNERSHIP",
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private readonly record struct Part(TokenType Type, int Start, int Length, string? Name)
    {
        internal bool FromComma { get; init; }
        internal string? Keyword => Type == TokenType.Keyword ? Name : null;
        internal bool StartsSource => FromComma || Is("FROM") || Is("JOIN") || Is("NEST") || Is("UPDATE") || Is("INTO");
        internal bool IsName => Type is TokenType.Identifier or TokenType.QuotedIdentifier or TokenType.Function;
        internal bool Is(string word) => Type != TokenType.QuotedIdentifier
            && string.Equals(Name, word, StringComparison.OrdinalIgnoreCase);
    }

    internal static IReadOnlyList<LanguageToken> Classify(LanguageDocument document, CatalogNames? names,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var profile = StatementTokens.ProfileFor(document.Language);
        var options = profile.ToLexerOptions();
        options.Keywords = [];
        options.Functions = [];
        var vocabulary = _vocabulary[document.Language];
        var lexer = new TokenLexer(document.Text, options);
        var result = new List<LanguageToken>();
        var parts = new List<Part>();
        var scopes = new Stack<(bool InFrom, bool InCast)>();
        var variables = new HashSet<string>(document.Language == "sql" ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        while (lexer.MoveNext())
        {
            cancellationToken.ThrowIfCancellationRequested();
            var token = lexer.Current;
            if (token.Type == TokenType.Semicolon)
            {
                FinishStatement();
                continue;
            }
            string? name = token.Type switch
            {
                TokenType.Identifier => token.Value.ToString(),
                TokenType.QuotedIdentifier => new Word(token.Type, token.Value.ToString(), token.Position).Name,
                _ => null
            };
            var type = token.Type == TokenType.Identifier ? vocabulary.Resolve(name!) : token.Type;
            parts.Add(new(type, token.Position, token.Value.Length, name));
        }
        FinishStatement();
        return result;

        void FinishStatement()
        {
            bool inFrom = false;
            bool inCast = false;
            bool graphShow = document.Language == "gql" && Neighbor(parts, -1, 1).Is("SHOW");
            for (int i = 0; i < parts.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var part = parts[i];
                if (document.Language == "sql")
                {
                    // A comma in a function call cannot start a new FROM source.
                    // AS inside CAST introduces a data type, never an alias.
                    switch (part.Type)
                    {
                        case TokenType.LeftParen:
                            scopes.Push((inFrom, inCast));
                            inFrom = false;
                            inCast = Neighbor(parts, i, -1).Is("CAST");
                            break;
                        case TokenType.RightParen:
                            (inFrom, inCast) = scopes.Count > 0 ? scopes.Pop() : default;
                            break;
                        case TokenType.Comma when inFrom:
                            parts[i] = part with { FromComma = true };
                            break;
                        case TokenType.Keyword:
                            inFrom = part.Is("FROM") || part.Is("JOIN") || inFrom && !SqlContext.EndsFrom(part.Name!.ToUpperInvariant());
                            break;
                    }
                }
                if (part.IsName && !inCast && DeclaresVariable(parts, i, document.Language))
                {
                    variables.Add(part.Name!);
                }
            }

            for (int i = 0; i < parts.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var part = parts[i];
                LanguageTokenKind? kind = part.Type switch
                {
                    TokenType.String => LanguageTokenKind.String,
                    TokenType.Integer or TokenType.Float => LanguageTokenKind.Number,
                    TokenType.Comment => LanguageTokenKind.Comment,
                    TokenType.Parameter => LanguageTokenKind.Parameter,
                    >= TokenType.Plus and <= TokenType.Tilde or TokenType.DotDot or TokenType.ColonColon
                        or TokenType.RightArrow or TokenType.LeftArrow => LanguageTokenKind.Operator,
                    _ when graphShow && part.Type != TokenType.QuotedIdentifier && part.Name is { } name
                        && _gqlShowKeywords.Contains(name) => LanguageTokenKind.Keyword,
                    _ when part.Name is not null => ClassifyName(parts, i, names, variables, document.Language),
                    _ => null
                };
                if (kind.HasValue)
                {
                    result.Add(new(part.Start, part.Length, kind.Value));
                }
            }
            scopes.Clear();
            parts.Clear();
            variables.Clear();
        }
    }

    private static LanguageTokenKind? ClassifyName(List<Part> parts, int index, CatalogNames? names,
        HashSet<string> variables, string language)
    {
        var word = parts[index];
        string name = word.Name!;
        var previous = Neighbor(parts, index, -1);
        var next = Neighbor(parts, index, 1);
        bool member = previous.Type == TokenType.Dot;
        bool source = previous.StartsSource || previous.Is("COLLECTION") || previous.Is("TABLE") || previous.Is("VIEW")
            || member && Neighbor(parts, index, -3).StartsSource;
        if (language == "gql" && previous.Type == TokenType.Colon)
        {
            int openerOffset = Neighbor(parts, index, -2).IsName ? -3 : -2;
            source = GraphContext.OpensPattern(Neighbor(parts, index, openerOffset).Type,
                Neighbor(parts, index, openerOffset - 1).Keyword);
        }
        if (source && (names?.Types.Contains(name) == true
            || language == "oql" && word.Type == TokenType.QuotedIdentifier && names?.IsQualifiedSystemType(name) == true))
        {
            return LanguageTokenKind.Type;
        }
        if (member && (source || next.Type == TokenType.Dot) && Neighbor(parts, index, -2).Name is { } qualifier
            && names?.IsSystemType(qualifier, name) == true)
        {
            return LanguageTokenKind.Type;
        }
        if (next.Type == TokenType.LeftParen && (word.Type == TokenType.Function || names?.Functions.Contains(name) == true
            || word.Type == TokenType.Keyword && _vocabulary[language].Functions.Contains(name)))
        {
            return LanguageTokenKind.Function;
        }
        if (!member && variables.Contains(name) && !source)
        {
            return LanguageTokenKind.Variable;
        }
        if (names?.Properties.Contains(name) == true && !source && (member || word.IsName || next.Type == TokenType.Colon))
        {
            return LanguageTokenKind.Property;
        }
        if (word.Type == TokenType.Keyword && !member)
        {
            return LanguageTokenKind.Keyword;
        }
        if (word.Type == TokenType.Function && !member)
        {
            return LanguageTokenKind.Function;
        }
        return names?.Types.Contains(name) == true && !member ? LanguageTokenKind.Type : null;
    }

    private static bool DeclaresVariable(List<Part> parts, int index, string language)
    {
        var previous = Neighbor(parts, index, -1);
        if (previous.Is("AS") || previous.Is("LET") || previous.Is("FOR"))
        {
            return true;
        }
        var next = Neighbor(parts, index, 1);
        if (language != "sql" && next.Is("IN") && (previous.Is("ANY") || previous.Is("SOME") || previous.Is("EVERY")
            || previous.Type is TokenType.LeftBracket or TokenType.LeftParen))
        {
            return true;
        }
        var before = Neighbor(parts, index, -2);
        if (language == "gql")
        {
            return GraphContext.OpensPattern(previous.Type, before.Keyword)
                    && (next.Type == TokenType.Colon || next.Type is TokenType.RightParen or TokenType.RightBracket or TokenType.LeftBrace
                        && (before.Is("MATCH") || before.Is("INSERT") || before.Is("MERGE")
                            || before.Type is TokenType.Minus or TokenType.LeftArrow or TokenType.RightArrow))
                || next.Type == TokenType.Equals && previous.Is("MATCH");
        }
        if (!previous.IsName)
        {
            return false;
        }
        var source = before.Type == TokenType.Dot ? Neighbor(parts, index, -4) : before;
        return source.StartsSource;
    }

    // Comments occupy their own spans but do not separate an alias from its declaration.
    private static Part Neighbor(List<Part> parts, int index, int distance)
    {
        int step = Math.Sign(distance);
        while (distance != 0)
        {
            index += step;
            if ((uint)index >= (uint)parts.Count)
            {
                return new(TokenType.Eof, 0, 0, null);
            }
            if (parts[index].Type != TokenType.Comment)
            {
                distance -= step;
            }
        }
        return parts[index];
    }
}
