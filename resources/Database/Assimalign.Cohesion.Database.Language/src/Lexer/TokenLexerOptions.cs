using System;

namespace Assimalign.Cohesion.Database.Language;

/// <summary>
/// Configuration that tells <see cref="TokenLexer"/> which words are keywords or
/// built-in functions for a particular query language (SQL, OQL, GQL).
/// </summary>
/// <remarks>
/// Take the options of a language from <see cref="QueryLanguageProfile.ToLexerOptions"/>. The lexer
/// then finds a name by one lookup. It compares a name with each word of the lists set here.
/// </remarks>
public ref struct TokenLexerOptions
{
    /// <summary>
    /// Reserved keywords for the target language (e.g. SELECT, MATCH, DEFINE).
    /// </summary>
    public required ReadOnlySpan<string> Keywords
    {
        get;
        set
        {
            field = value;
            Profile = null;
        }
    }

    /// <summary>
    /// Built-in function names for the target language (e.g. COUNT, SUM, size).
    /// </summary>
    public ReadOnlySpan<string> Functions
    {
        get;
        set
        {
            field = value;
            Profile = null;
        }
    }

    /// <summary>
    /// When <c>true</c>, keyword and function matching is case-sensitive.
    /// Defaults to <c>false</c> (case-insensitive), which suits SQL and GQL.
    /// </summary>
    public bool IsCaseSensitive
    {
        get;
        set
        {
            field = value;
            Profile = null;
        }
    }

    /// <summary>
    /// Whether to recognize <c>&lt;-</c> as a left arrow. Defaults to <c>false</c>, so
    /// SQL and OQL read it as a less-than operator followed by a minus or line comment.
    /// GQL enables this option for incoming relationship patterns.
    /// </summary>
    public bool RecognizeLeftArrow { get; set; }

    // The profile that holds these words and this case policy. The lexer then finds a name by one
    // lookup in the profile. Changing the words or the policy drops it, and the lexer compares the
    // name with each word.
    internal QueryLanguageProfile? Profile { get; set; }
}
