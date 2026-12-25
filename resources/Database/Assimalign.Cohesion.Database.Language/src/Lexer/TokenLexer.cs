using System;
using System.Buffers;
using System.Collections;
using System.Collections.Generic;

namespace Assimalign.Cohesion.Database.Language;

/// <summary>
/// A zero-allocation lexer that tokenizes query statements for SQL, OQL, and GQL.
/// Supports iteration via the <c>foreach</c> pattern.
/// <code>
/// var lexer = new TokenLexer(sql, options);
/// foreach (var token in lexer) { /* ... */ }
/// </code>
/// </summary>
[global::System.Diagnostics.DebuggerDisplay("TokenLexer")]
[global::System.Diagnostics.DebuggerTypeProxy(typeof(global::Assimalign.Cohesion.Database.Language.TokenLexer.DebugView))]
public ref struct TokenLexer
{
    // The line terminators every language shares: LF, CR, NEL, LINE SEPARATOR and PARAGRAPH
    // SEPARATOR. A line comment ends before the first of them (#1150).
    private static readonly SearchValues<char> _lineTerminators = SearchValues.Create("\n\r\u0085\u2028\u2029");

    private readonly ReadOnlySpan<char> _source;
    private readonly ReadOnlySpan<string> _keywords;
    private readonly ReadOnlySpan<string> _functions;
    private readonly QueryLanguageProfile? _profile;
    private readonly bool _caseSensitive;
    private readonly bool _recognizeLeftArrow;

    private int _pos;
    private Token _current;

    /// <summary>Initializes a lexer at the beginning of the supplied query source.</summary>
    /// <param name="statement">The source text, borrowed for the lexer's lifetime.</param>
    /// <param name="options">The model's vocabulary and case policy, borrowed for the lexer's lifetime.</param>
    public TokenLexer(ReadOnlySpan<char> statement, TokenLexerOptions options)
    {
        _source = statement;
        _keywords = options.Keywords;
        _functions = options.Functions;
        _profile = options.Profile;
        _caseSensitive = options.IsCaseSensitive;
        _recognizeLeftArrow = options.RecognizeLeftArrow;
        _pos = 0;
        _current = default;
    }

    /// <summary>
    /// Gets the most recently scanned token.
    /// </summary>
    public readonly Token Current => _current;

    /// <summary>
    /// Returns this instance as the enumerator, enabling <c>foreach</c> usage.
    /// </summary>
    /// <returns>A copy of this lexer at its current position.</returns>
    public TokenLexer GetEnumerator() => this;

    /// <summary>
    /// Advances the lexer to the next token.
    /// </summary>
    /// <returns><c>true</c> if a token was scanned; <c>false</c> if the end of input was reached.</returns>
    public bool MoveNext()
    {
        SkipWhitespace();

        if (_pos >= _source.Length)
        {
            _current = new Token(TokenType.Eof, ReadOnlySpan<char>.Empty, _pos);
            return false;
        }

        int start = _pos;
        char ch = _source[_pos];

        // Line comment: --
        if (ch == '-' && Peek(1) == '-')
        {
            _current = ScanLineComment(start);
            return true;
        }

        // Block comment: /* */
        if (ch == '/' && Peek(1) == '*')
        {
            _current = ScanBlockComment(start);
            return true;
        }

        // String literal: 'text'
        if (ch == '\'')
        {
            _current = ScanString(start);
            return true;
        }

        // Quoted identifier: "identifier"
        if (ch == '"')
        {
            _current = ScanQuotedIdentifier(start);
            return true;
        }

        // Numeric literal (including .5 style floats). Only ASCII digits: char.IsDigit also
        // accepts every Unicode decimal digit, such as Arabic-Indic or fullwidth digits, which
        // no language's literal grammar takes and the engines cannot parse. Such a digit
        // standing alone now lexes as Unrecognized (#1101); inside a name it stays part of
        // the identifier.
        if (char.IsAsciiDigit(ch) || (ch == '.' && char.IsAsciiDigit(Peek(1))))
        {
            _current = ScanNumber(start);
            return true;
        }

        // Identifier, keyword, or function name
        if (char.IsLetter(ch) || ch == '_')
        {
            _current = ScanIdentifier(start);
            return true;
        }

        // Parameter: $1, $name
        if (ch == '$')
        {
            _current = ScanParameter(start);
            return true;
        }

        // Operators and punctuation
        _current = ScanOperatorOrPunctuation(start);
        return true;
    }

    /// <summary>
    /// Resets the lexer to the beginning of the source input.
    /// </summary>
    public void Reset()
    {
        _pos = 0;
        _current = default;
    }

    /// <summary>
    /// Determines whether a character ends a line in every query language: line feed (U+000A),
    /// carriage return (U+000D), next line (U+0085), line separator (U+2028) or paragraph
    /// separator (U+2029). A <c>--</c> line comment ends before the first of them.
    /// </summary>
    /// <remarks>
    /// Vertical tab (U+000B) and form feed (U+000C) are whitespace but do not end a line, as in
    /// PostgreSQL and C#. Every line terminator is also whitespace, so outside a comment one
    /// separates tokens and is never an unrecognized character.
    /// </remarks>
    /// <param name="value">The character to test.</param>
    /// <returns><see langword="true"/> when <paramref name="value"/> is a line terminator; otherwise <see langword="false"/>.</returns>
    public static bool IsLineTerminator(char value) => _lineTerminators.Contains(value);

    /// <summary>
    /// Counts the line breaks in a span of query text. Each line terminator (see
    /// <see cref="IsLineTerminator(char)"/>) is one break, except that a carriage return
    /// immediately followed by a line feed is one break together. Parsers that report
    /// one-based line numbers count with this, so a diagnostic's line agrees with where the
    /// lexer ends a line comment.
    /// </summary>
    /// <param name="text">The text to scan.</param>
    /// <returns>The number of line breaks in <paramref name="text"/>.</returns>
    public static int CountLineBreaks(ReadOnlySpan<char> text)
    {
        int count = 0;
        int index;
        while ((index = text.IndexOfAny(_lineTerminators)) >= 0)
        {
            count++;
            int next = index + 1;
            if (text[index] == '\r' && next < text.Length && text[next] == '\n')
            {
                next++;
            }
            text = text[next..];
        }
        return count;
    }

    // ── Private helpers ────────────────────────────────────────────────

    private void SkipWhitespace()
    {
        while (_pos < _source.Length && char.IsWhiteSpace(_source[_pos]))
        {
            _pos++;
        }
    }

    private char Peek(int offset)
    {
        int index = _pos + offset;
        return (uint)index < (uint)_source.Length ? _source[index] : '\0';
    }

    // ── Comments ───────────────────────────────────────────────────────

    // A line comment runs to the first line terminator, which stays outside the token and is
    // skipped as whitespace; CR LF therefore needs no special case here. It used to end only
    // at LF, so in DELETE FROM t -- note<CR>WHERE id = 1 the WHERE was comment text and every
    // row was deleted (#1150).
    private Token ScanLineComment(int start)
    {
        _pos += 2; // skip --
        int length = _source[_pos..].IndexOfAny(_lineTerminators);
        _pos = length < 0 ? _source.Length : _pos + length;
        return new Token(TokenType.Comment, _source[start.._pos], start);
    }

    private Token ScanBlockComment(int start)
    {
        _pos += 2; // skip /*
        int depth = 1;
        while (_pos < _source.Length && depth > 0)
        {
            if (_source[_pos] == '/' && Peek(1) == '*')
            {
                depth++;
                _pos += 2;
            }
            else if (_source[_pos] == '*' && Peek(1) == '/')
            {
                depth--;
                _pos += 2;
            }
            else
            {
                _pos++;
            }
        }
        return new Token(TokenType.Comment, _source[start.._pos], start);
    }

    // ── Literals ───────────────────────────────────────────────────────

    private Token ScanString(int start)
    {
        _pos++; // skip opening '
        while (_pos < _source.Length)
        {
            if (_source[_pos] == '\'')
            {
                if (Peek(1) == '\'')
                {
                    _pos += 2; // escaped quote ''
                }
                else
                {
                    _pos++; // closing '
                    break;
                }
            }
            else
            {
                _pos++;
            }
        }
        return new Token(TokenType.String, _source[start.._pos], start);
    }

    private Token ScanQuotedIdentifier(int start)
    {
        _pos++; // skip opening "
        while (_pos < _source.Length)
        {
            if (_source[_pos] == '"')
            {
                if (Peek(1) == '"') { _pos += 2; }
                else { _pos++; break; }
            }
            else { _pos++; }
        }
        return new Token(TokenType.QuotedIdentifier, _source[start.._pos], start);
    }

    private Token ScanNumber(int start)
    {
        var type = TokenType.Integer;

        // Handle leading dot (.5 style)
        if (_source[_pos] == '.')
        {
            type = TokenType.Float;
            _pos++;
        }

        // Consume integer digits
        while (_pos < _source.Length && char.IsAsciiDigit(_source[_pos]))
        {
            _pos++;
        }

        // Decimal point (only when we haven't already consumed a leading dot
        // and the next char after the dot is a digit – avoids eating the .. operator)
        if (type == TokenType.Integer &&
            _pos < _source.Length &&
            _source[_pos] == '.' &&
            Peek(1) != '.' &&
            char.IsAsciiDigit(Peek(1)))
        {
            type = TokenType.Float;
            _pos++; // consume .
            while (_pos < _source.Length && char.IsAsciiDigit(_source[_pos]))
            {
                _pos++;
            }
        }

        // Scientific notation: 1e10, 2.5E-3
        if (_pos < _source.Length && (_source[_pos] is 'e' or 'E'))
        {
            type = TokenType.Float;
            _pos++;
            if (_pos < _source.Length && (_source[_pos] is '+' or '-'))
            {
                _pos++;
            }
            while (_pos < _source.Length && char.IsAsciiDigit(_source[_pos]))
            {
                _pos++;
            }
        }

        return new Token(type, _source[start.._pos], start);
    }

    // ── Identifiers / Keywords / Functions ─────────────────────────────

    private Token ScanIdentifier(int start)
    {
        while (_pos < _source.Length && (char.IsLetterOrDigit(_source[_pos]) || _source[_pos] == '_'))
        {
            _pos++;
        }

        var value = _source[start.._pos];
        return new Token(_profile is null ? FindWord(value) : _profile.Classify(value), value, start);
    }

    // Options that do not come from a profile have no lookup, only their lists.
    private readonly TokenType FindWord(ReadOnlySpan<char> name)
    {
        var comparison = _caseSensitive
            ? StringComparison.Ordinal
            : StringComparison.OrdinalIgnoreCase;

        foreach (string keyword in _keywords)
        {
            if (name.Equals(keyword, comparison))
            {
                return TokenType.Keyword;
            }
        }

        foreach (string function in _functions)
        {
            if (name.Equals(function, comparison))
            {
                return TokenType.Function;
            }
        }

        return TokenType.Identifier;
    }

    // ── Parameters ─────────────────────────────────────────────────────

    private Token ScanParameter(int start)
    {
        _pos++; // skip $
        while (_pos < _source.Length && (char.IsLetterOrDigit(_source[_pos]) || _source[_pos] == '_'))
        {
            _pos++;
        }
        return new Token(TokenType.Parameter, _source[start.._pos], start);
    }

    // ── Operators & Punctuation ────────────────────────────────────────

    private Token ScanOperatorOrPunctuation(int start)
    {
        char ch = _source[_pos];
        char next = Peek(1);

        switch (ch)
        {
            case '(':
                _pos++;
                return new Token(TokenType.LeftParen, _source[start.._pos], start);

            case ')':
                _pos++;
                return new Token(TokenType.RightParen, _source[start.._pos], start);

            case '[':
                _pos++;
                return new Token(TokenType.LeftBracket, _source[start.._pos], start);

            case ']':
                _pos++;
                return new Token(TokenType.RightBracket, _source[start.._pos], start);

            case '{':
                _pos++;
                return new Token(TokenType.LeftBrace, _source[start.._pos], start);

            case '}':
                _pos++;
                return new Token(TokenType.RightBrace, _source[start.._pos], start);

            case ',':
                _pos++;
                return new Token(TokenType.Comma, _source[start.._pos], start);

            case ';':
                _pos++;
                return new Token(TokenType.Semicolon, _source[start.._pos], start);

            case '~':
                _pos++;
                return new Token(TokenType.Tilde, _source[start.._pos], start);

            case '+':
                _pos++;
                return new Token(TokenType.Plus, _source[start.._pos], start);

            case '*':
                _pos++;
                return new Token(TokenType.Asterisk, _source[start.._pos], start);

            case '%':
                _pos++;
                return new Token(TokenType.Percent, _source[start.._pos], start);

            case '/':
                _pos++;
                return new Token(TokenType.Slash, _source[start.._pos], start);

            case '.':
                if (next == '.')
                {
                    _pos += 2;
                    return new Token(TokenType.DotDot, _source[start.._pos], start);
                }
                _pos++;
                return new Token(TokenType.Dot, _source[start.._pos], start);

            case ':':
                if (next == ':')
                {
                    _pos += 2;
                    return new Token(TokenType.ColonColon, _source[start.._pos], start);
                }
                _pos++;
                return new Token(TokenType.Colon, _source[start.._pos], start);

            case '=':
                _pos++;
                return new Token(TokenType.Equals, _source[start.._pos], start);

            case '!':
                if (next == '=')
                {
                    _pos += 2;
                    return new Token(TokenType.NotEquals, _source[start.._pos], start);
                }
                _pos++;
                return new Token(TokenType.Bang, _source[start.._pos], start);

            case '<':
                if (next == '=')
                {
                    _pos += 2;
                    return new Token(TokenType.LessEqual, _source[start.._pos], start);
                }
                if (next == '>')
                {
                    _pos += 2;
                    return new Token(TokenType.NotEquals, _source[start.._pos], start);
                }
                if (next == '-' && _recognizeLeftArrow)
                {
                    _pos += 2;
                    return new Token(TokenType.LeftArrow, _source[start.._pos], start);
                }
                _pos++;
                return new Token(TokenType.LessThan, _source[start.._pos], start);

            case '>':
                if (next == '=')
                {
                    _pos += 2;
                    return new Token(TokenType.GreaterEqual, _source[start.._pos], start);
                }
                _pos++;
                return new Token(TokenType.GreaterThan, _source[start.._pos], start);

            case '-':
                if (next == '>')
                {
                    _pos += 2;
                    return new Token(TokenType.RightArrow, _source[start.._pos], start);
                }
                _pos++;
                return new Token(TokenType.Minus, _source[start.._pos], start);

            case '|':
                if (next == '|')
                {
                    _pos += 2;
                    return new Token(TokenType.Concat, _source[start.._pos], start);
                }
                _pos++;
                return new Token(TokenType.Pipe, _source[start.._pos], start);

            case '&':
                _pos++;
                return new Token(TokenType.Ampersand, _source[start.._pos], start);

            case '@':
                // Preserve the parameter in <@@name (SQL <@ followed by @name).
                // Elsewhere @@ ends before the following identifier, as in v@@q.
                if (next == '@' && (start == 0 || _source[start - 1] != '<'))
                {
                    _pos += 2;
                    return new Token(TokenType.Parameter, _source[start.._pos], start);
                }
                _pos++;
                while (_pos < _source.Length && (char.IsLetterOrDigit(_source[_pos]) || _source[_pos] == '_'))
                {
                    _pos++;
                }
                return new Token(TokenType.Parameter, _source[start.._pos], start);

            default:
                // A character no language uses. It is never an identifier, so no parser can
                // bind it as a name; each reports it with its own syntax diagnostic. A
                // surrogate pair is one character and therefore one token.
                _pos++;
                if (char.IsHighSurrogate(ch) && char.IsLowSurrogate(next))
                {
                    _pos++;
                }
                return new Token(TokenType.Unrecognized, _source[start.._pos], start);
        }
    }

    private sealed class DebugView
    {
        public DebugView(global::Assimalign.Cohesion.Database.Language.TokenLexer value)
        {
            _ = value;
        }
    }
}
