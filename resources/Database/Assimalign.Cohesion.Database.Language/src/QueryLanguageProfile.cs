using System;
using System.Collections.Generic;

namespace Assimalign.Cohesion.Database.Language;

/// <summary>
/// The grammar surface one model's query language exposes: its lexical vocabulary and the set of
/// clauses its parser accepts. A clause outside the profile is reported as unsupported by that
/// model rather than failing as a generic syntax error.
/// </summary>
[global::System.Diagnostics.DebuggerDisplay("QueryLanguageProfile {Language,nq}")]
[global::System.Diagnostics.DebuggerTypeProxy(typeof(global::Assimalign.Cohesion.Database.Language.QueryLanguageProfile.DebugView))]
public sealed class QueryLanguageProfile
{
    private readonly string[] _keywords;
    private readonly string[] _functions;
    private readonly Dictionary<string, TokenType>.AlternateLookup<ReadOnlySpan<char>> _words;
    private readonly IReadOnlyCollection<string> _clauses;
    private readonly HashSet<string> _supportedClauses;

    /// <summary>
    /// Initializes a query language profile.
    /// </summary>
    /// <param name="language">The name of the query language.</param>
    /// <param name="keywords">The reserved keywords recognized by the lexer.</param>
    /// <param name="functions">The builtin function names recognized by the lexer.</param>
    /// <param name="clauses">The clauses accepted by the model's parser.</param>
    /// <param name="isCaseSensitive">
    /// Whether keyword, function, and clause matching is case-sensitive.
    /// </param>
    /// <param name="recognizeLeftArrow">Whether the lexer recognizes the GQL left arrow; defaults to false.</param>
    /// <exception cref="ArgumentNullException">A required argument, a keyword or a function name is null.</exception>
    public QueryLanguageProfile(
        string language,
        string[] keywords,
        string[] functions,
        string[] clauses,
        bool isCaseSensitive = false,
        bool recognizeLeftArrow = false)
    {
        ArgumentNullException.ThrowIfNull(language);
        ArgumentNullException.ThrowIfNull(keywords);
        ArgumentNullException.ThrowIfNull(functions);
        ArgumentNullException.ThrowIfNull(clauses);

        Language = language;
        IsCaseSensitive = isCaseSensitive;
        RecognizeLeftArrow = recognizeLeftArrow;

        var comparer = isCaseSensitive ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;
        _keywords = (string[])keywords.Clone();
        _functions = (string[])functions.Clone();
        _words = CreateWords(_keywords, _functions, comparer);

        var clauseValues = (string[])clauses.Clone();
        _clauses = Array.AsReadOnly(clauseValues);
        _supportedClauses = new HashSet<string>(clauseValues, comparer);
    }

    /// <summary>The language this profile describes — "SQL", "OQL", or "GQL".</summary>
    public string Language { get; }

    /// <summary>Reserved keywords the lexer recognizes.</summary>
    public ReadOnlySpan<string> Keywords => _keywords;

    /// <summary>Builtin function names the lexer recognizes.</summary>
    public ReadOnlySpan<string> Functions => _functions;

    /// <summary>The clauses this model's parser accepts.</summary>
    public IReadOnlyCollection<string> Clauses => _clauses;

    /// <summary>Whether keyword, function, and clause matching is case-sensitive.</summary>
    public bool IsCaseSensitive { get; }

    /// <summary>Whether the lexer recognizes <c>&lt;-</c> as a GQL left arrow.</summary>
    public bool RecognizeLeftArrow { get; }

    /// <summary>Whether <paramref name="clause"/> is accepted by this model.</summary>
    /// <param name="clause">The language-specific clause name to inspect.</param>
    /// <returns><see langword="true"/> when the profile accepts the clause.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="clause"/> is null.</exception>
    public bool Supports(string clause)
    {
        ArgumentNullException.ThrowIfNull(clause);
        return _supportedClauses.Contains(clause);
    }

    /// <summary>Projects this profile onto the lexer's options.</summary>
    /// <returns>Lexer options backed by this profile's immutable lexical tables.</returns>
    public TokenLexerOptions ToLexerOptions() => new()
    {
        Keywords = _keywords,
        Functions = _functions,
        IsCaseSensitive = IsCaseSensitive,
        RecognizeLeftArrow = RecognizeLeftArrow,
        // Last, because setting the words or the case policy drops the profile.
        Profile = this,
    };

    // Returns the token type of a name that is not quoted.
    internal TokenType Classify(ReadOnlySpan<char> name)
    {
        return _words.TryGetValue(name, out TokenType type) ? type : TokenType.Identifier;
    }

    private static Dictionary<string, TokenType>.AlternateLookup<ReadOnlySpan<char>> CreateWords(
        string[] keywords, string[] functions, StringComparer comparer)
    {
        var words = new Dictionary<string, TokenType>(comparer);

        foreach (string function in functions)
        {
            words[function] = TokenType.Function;
        }

        // A name in both lists is a keyword.
        foreach (string keyword in keywords)
        {
            words[keyword] = TokenType.Keyword;
        }

        return words.GetAlternateLookup<ReadOnlySpan<char>>();
    }

    private sealed class DebugView
    {
        private readonly global::Assimalign.Cohesion.Database.Language.QueryLanguageProfile _target;

        public DebugView(global::Assimalign.Cohesion.Database.Language.QueryLanguageProfile value)
        {
            _target = value;
        }

        public string Language => _target.Language;
        public global::System.Collections.Generic.IReadOnlyCollection<string> Clauses => _target.Clauses;
        public bool IsCaseSensitive => _target.IsCaseSensitive;
        public bool RecognizeLeftArrow => _target.RecognizeLeftArrow;
    }
}
