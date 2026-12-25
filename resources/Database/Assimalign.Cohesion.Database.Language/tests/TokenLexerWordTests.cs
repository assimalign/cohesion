using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Database.Language.Tests;

/// <summary>
/// An unquoted name is a keyword, a function name or an identifier. A profile finds it by one
/// lookup and options without a profile compare it with each word; both give the same token.
/// </summary>
public sealed class TokenLexerWordTests
{
    private static readonly string[] _keywords = ["SELECT", "KEY", "MIN"];
    private static readonly string[] _functions = ["COUNT", "MIN", "toLower"];

    /// <summary>
    /// A name is found as a whole word, by the case policy of its language.
    /// </summary>
    /// <param name="name">The name as written.</param>
    /// <param name="ignoresCase">The token in a language that ignores case.</param>
    /// <param name="matchesCase">The token in a language that matches case.</param>
    [Theory(DisplayName = "Cohesion Test [Database.Language] - Lexer: an unquoted name is found in the words of its language")]
    [InlineData("SELECT", TokenType.Keyword, TokenType.Keyword)]
    [InlineData("select", TokenType.Keyword, TokenType.Identifier)]
    [InlineData("COUNT", TokenType.Function, TokenType.Function)]
    [InlineData("Count", TokenType.Function, TokenType.Identifier)]
    [InlineData("toLower", TokenType.Function, TokenType.Function)]
    [InlineData("TOLOWER", TokenType.Function, TokenType.Identifier)]
    [InlineData("MIN", TokenType.Keyword, TokenType.Keyword)] // in both lists
    [InlineData("min", TokenType.Keyword, TokenType.Identifier)]
    [InlineData("SELEC", TokenType.Identifier, TokenType.Identifier)]
    [InlineData("SELECTS", TokenType.Identifier, TokenType.Identifier)]
    [InlineData("_SELECT", TokenType.Identifier, TokenType.Identifier)]
    [InlineData("total", TokenType.Identifier, TokenType.Identifier)]
    [InlineData("\u017FELECT", TokenType.Identifier, TokenType.Identifier)] // LATIN SMALL LETTER LONG S
    [InlineData("\u212AEY", TokenType.Identifier, TokenType.Identifier)] // KELVIN SIGN
    [InlineData("M\u0131N", TokenType.Identifier, TokenType.Identifier)] // LATIN SMALL LETTER DOTLESS I
    public void MoveNext_UnquotedName_ShouldFindTheWordsOfItsLanguage(
        string name, TokenType ignoresCase, TokenType matchesCase)
    {
        // Arrange
        var ignores = new QueryLanguageProfile("TEST", _keywords, _functions, []);
        var matches = new QueryLanguageProfile("TEST", _keywords, _functions, [], isCaseSensitive: true);

        // Act / Assert
        Classify(name, ignores.ToLexerOptions()).ShouldBe(ignoresCase);
        Classify(name, matches.ToLexerOptions()).ShouldBe(matchesCase);
        Classify(name, new TokenLexerOptions { Keywords = _keywords, Functions = _functions }).ShouldBe(ignoresCase);
        Classify(name, new TokenLexerOptions
        {
            Keywords = _keywords,
            Functions = _functions,
            IsCaseSensitive = true,
        }).ShouldBe(matchesCase);
    }

    /// <summary>
    /// The options of a profile carry its lookup, which spares the walk over the lists.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [Database.Language] - Lexer: the options of a profile carry its lookup")]
    public void ToLexerOptions_OfAProfile_ShouldCarryItsLookup()
    {
        // Arrange
        var profile = new QueryLanguageProfile("TEST", _keywords, _functions, [], recognizeLeftArrow: true);

        // Act
        var options = profile.ToLexerOptions();

        // Assert
        options.Profile.ShouldBeSameAs(profile);
    }

    /// <summary>
    /// A tool may take the options of a language and replace a list or the case policy.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [Database.Language] - Lexer: changed options use their own words and case policy")]
    public void MoveNext_ChangedOptions_ShouldUseTheirOwnWords()
    {
        // Arrange
        string[] otherKeywords = ["OTHER"];
        var profile = new QueryLanguageProfile("TEST", _keywords, _functions, []);
        var keywords = profile.ToLexerOptions();
        var functions = profile.ToLexerOptions();
        var casePolicy = profile.ToLexerOptions();

        // Act
        keywords.Keywords = otherKeywords;
        functions.Functions = [];
        casePolicy.IsCaseSensitive = true;

        // Assert
        Classify("SELECT", keywords).ShouldBe(TokenType.Identifier);
        Classify("OTHER", keywords).ShouldBe(TokenType.Keyword);
        Classify("MIN", keywords).ShouldBe(TokenType.Function);
        Classify("COUNT", functions).ShouldBe(TokenType.Identifier);
        Classify("SELECT", functions).ShouldBe(TokenType.Keyword);
        Classify("select", casePolicy).ShouldBe(TokenType.Identifier);
        Classify("SELECT", casePolicy).ShouldBe(TokenType.Keyword);
    }

    private static TokenType Classify(string name, TokenLexerOptions options)
    {
        var lexer = new TokenLexer(name, options);
        lexer.MoveNext().ShouldBeTrue();
        lexer.Current.Value.ToString().ShouldBe(name);
        return lexer.Current.Type;
    }
}
