using System;
using System.Collections.Generic;
using System.Globalization;

namespace Assimalign.Cohesion.Database.Sql.Language;

using Assimalign.Cohesion.Database.Language;
using Assimalign.Cohesion.Database.Language.Internal;
using Assimalign.Cohesion.Database.Sql.Language.Internal;
using Assimalign.Cohesion.Database.Types;

/// <summary>
/// Parses SQL statements into a rich AST with full clause-level structure.
/// </summary>
/// <remarks>
/// Uses recursive-descent parsing dispatched by the leading keyword.
/// The parser is split into partial class files for maintainability.
/// </remarks>
[global::System.Diagnostics.DebuggerDisplay("SqlQueryParser")]
[global::System.Diagnostics.DebuggerTypeProxy(typeof(global::Assimalign.Cohesion.Database.Sql.Language.SqlQueryParser.DebugView))]
public sealed partial class SqlQueryParser : QueryParser
{
    /// <summary>
    /// Initializes a new <see cref="SqlQueryParser"/>.
    /// </summary>
    /// <param name="options">
    /// SQL parser options, or <see langword="null"/> to use the defaults.
    /// </param>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <see cref="SqlQueryParserOptions.ExpressionNestingLimit"/> is outside
    /// <see cref="SqlQueryParserOptions.MinimumExpressionNestingLimit"/>..<see cref="SqlQueryParserOptions.MaximumExpressionNestingLimit"/>,
    /// or <see cref="QueryParserOptions.ParseMemoryLimit"/> is not positive.
    /// </exception>
    public SqlQueryParser(SqlQueryParserOptions? options = null)
        : base(options ??= new SqlQueryParserOptions())
    {
        _nestingLimit = SqlQueryParserOptions.Validate(options.ExpressionNestingLimit, nameof(options));
        _parseMemoryLimit = options.ParseMemoryLimit;
    }

    /// <inheritdoc />
    protected override QueryLanguageProfile Profile => SqlLanguageProfile.Instance;

    private QueryStatement ParseStatement(TokenLexer lexer, ReadOnlySpan<char> query)
    {
        _sourceText = query.ToString();
        _userStatement = false;
        _sawSemicolon = false;
        _sawUnrecognizedCharacter = false;
        _lastTokenEnd = 0;
        _subqueryDepth = 0;
        _acceptedScalarQueries = null;
        _expressionDepth = 0;
        _parenthesisDepth = 0;
        _deepestNesting = 0;
        _nestingDiagnostic = -1;
        _targetListDiagnostic = -1;
        _mergeSourceRecovery = null;
        _windowFunctionDiagnostics?.Clear();
        _jsonExistenceOperatorPositions?.Clear();
        _implicitAlias = null;
        _parseDiagnostics.Clear();
        _checkedDiagnostics = 0;
        _furthestDiagnosticEnd = 0;

        // Defer whole-text diagnostics until the bounded parse completes. A refused target
        // list must not allocate preflight strings, locations or errors for its abandoned tail.
        var preflightLexer = lexer;

        // Advance to the first non-comment token
        if (!AdvancePastComments(ref lexer))
        {
            RejectLexicalErrors(preflightLexer);
            var emptyExpr = new SqlQueryExpression(SqlQueryCommandType.Unknown, null, null);
            var emptyStmt = new SqlQueryStatement(emptyExpr);
            foreach (var diagnostic in _parseDiagnostics)
            {
                emptyStmt.AddDiagnostic(diagnostic);
            }
            emptyStmt.AddDiagnostic(new Diagnostic
            {
                Code = "CS00001",
                Message = ErrorMessages.SqlQueryParserParseCoreDiagnostic,
                Start = 0,
                End = 0,
                Severity = DiagnosticSeverity.Error,
                Location = DiagnosticLocation.Absolute,
            });
            emptyExpr.SetStatementText(_sourceText);
            return emptyStmt;
        }

        // A stray character before the statement, such as a byte order mark that was not
        // stripped, is already reported by RejectLexicalErrors. Dispatching on it reported an
        // unknown command and a bogus "SUBQUERY in ?" clause as well (#1101).
        TrackToken(ref lexer);
        bool skippedStrayCharacter = false;
        while (lexer.Current.Type == TokenType.Unrecognized)
        {
            // # and ^ are operators only inside expressions. Lexical preflight deliberately
            // leaves it to SQL syntax, so recovery must still refuse it at the command head.
            if (lexer.Current.Value.SequenceEqual("#") || lexer.Current.Value.SequenceEqual("^"))
            {
                AddExpectedDiagnostic(ref lexer, ErrorMessages.SqlStatementSubject);
                _sawUnrecognizedCharacter = true;
            }
            skippedStrayCharacter = true;
            Advance(ref lexer);
        }

        bool onlyStrayCharacters = skippedStrayCharacter &&
            (IsAtEnd(ref lexer) || lexer.Current.Type == TokenType.Semicolon);
        int firstTokenPosition = lexer.Current.Position;
        int firstTokenEnd = CurrentTokenEnd(ref lexer);
        // Only standalone queries admit VALUES as a query operand. Other statements
        // have their own source grammar, including INSERT VALUES and FROM (VALUES ...).
        _allowValuesQuery = lexer.Current.Type == TokenType.LeftParen || IsKeyword(ref lexer, "SELECT") || IsKeyword(ref lexer, "VALUES");
        bool cursorLock = IsWord(ref lexer, "DECLARE") && RejectLockingCursor(lexer);
        SqlQueryExpression expression;

        if (_allowValuesQuery) { expression = ParseQueryExpression(ref lexer, topLevel: true); }
        else if (IsWord(ref lexer, "COPY")) { expression = ParseCopy(ref lexer); }
        else if (IsWord(ref lexer, "SET") && NextWord(lexer, "CONSTRAINTS"))
        {
            expression = ParseSetConstraints(ref lexer);
        }
        else if (IsWord(ref lexer, "SAVEPOINT") || IsWord(ref lexer, "RELEASE") || IsWord(ref lexer, "SET") && NextWord(lexer, "TRANSACTION"))
        {
            expression = ParseTransaction(ref lexer);
        }
        else if (IsWord(ref lexer, "DISCARD"))
        {
            RequireSchemaClause(ref lexer, SqlClauses.DiscardAll);
            Advance(ref lexer);
            if (!IsWord(ref lexer, "ALL")) { AddExpectedDiagnostic(ref lexer, "ALL"); }
            else { Advance(ref lexer); }
            expression = new SqlTransactionExpression(SqlQueryCommandType.Discard,
                Location.Create(1, 1, firstTokenPosition, _lastTokenEnd));
        }
        else if (lexer.Current.Type == TokenType.Keyword)
        {
            var keyword = lexer.Current.Value;

            if (keyword.Equals("WITH", StringComparison.OrdinalIgnoreCase))
            {
                expression = ParseWith(ref lexer, topLevel: true);
            }
            else if (keyword.Equals("EXPLAIN", StringComparison.OrdinalIgnoreCase))
            {
                expression = ParseExplain(ref lexer);
            }
            else if (keyword.Equals("INSERT", StringComparison.OrdinalIgnoreCase))
            {
                expression = ParseInsert(ref lexer);
            }
            else if (keyword.Equals("MERGE", StringComparison.OrdinalIgnoreCase))
            {
                expression = ParseMerge(ref lexer);
            }
            else if (keyword.Equals("UPDATE", StringComparison.OrdinalIgnoreCase))
            {
                expression = ParseUpdate(ref lexer);
            }
            else if (keyword.Equals("DELETE", StringComparison.OrdinalIgnoreCase))
            {
                expression = ParseDelete(ref lexer);
            }
            else if (keyword.Equals("CREATE", StringComparison.OrdinalIgnoreCase))
            {
                expression = ParseCreate(ref lexer);
            }
            else if (keyword.Equals("ALTER", StringComparison.OrdinalIgnoreCase))
            {
                expression = ParseAlterTable(ref lexer);
            }
            else if (keyword.Equals("TRUNCATE", StringComparison.OrdinalIgnoreCase))
            {
                expression = ParseTruncate(ref lexer);
            }
            else if (keyword.Equals("DROP", StringComparison.OrdinalIgnoreCase))
            {
                expression = ParseDrop(ref lexer);
            }
            else if (keyword.Equals("BEGIN", StringComparison.OrdinalIgnoreCase) ||
                     keyword.Equals("COMMIT", StringComparison.OrdinalIgnoreCase) ||
                     keyword.Equals("ROLLBACK", StringComparison.OrdinalIgnoreCase) ||
                     keyword.Equals("END", StringComparison.OrdinalIgnoreCase))
            {
                expression = ParseTransaction(ref lexer);
            }
            else
            {
                expression = new SqlQueryExpression(SqlQueryCommandType.Unknown, null,
                    Location.Create(1, 1, firstTokenPosition, firstTokenPosition));
                // consume remaining tokens so we track semicolons
                ConsumeRemaining(ref lexer);
            }
        }
        else if (IsWord(ref lexer, "START"))
        {
            // START is contextual so an ordinary column named start remains an identifier.
            expression = ParseTransaction(ref lexer);
        }
        else
        {
            expression = new SqlQueryExpression(SqlQueryCommandType.Unknown, null,
                Location.Create(1, 1, firstTokenPosition, firstTokenPosition));
            ConsumeRemaining(ref lexer);
        }

        // The grammar can leave a suffix (for example the fourth part of a
        // column name). Account for it before the deferred checks, preserving
        // the original cursor for the usual trailing-token diagnostic.
        if (!IsAtEnd(ref lexer))
        {
            var remainder = lexer;
            ConsumeRemaining(ref remainder);
        }

        bool hasUnsupportedClause = false;
        string unsupportedClause = string.Empty;
        Location unsupportedLocation = null!;
        if (_targetListDiagnostic < 0)
        {
            // Keep lexical diagnostics first, as before. During parsing the skipped-construct
            // guard cannot see the deferred scan, so remove its duplicate at that scan's span.
            if (NestingExceeded)
            {
                // The abandoned suffix must never grow the capability scan's scope stack.
                int stop = _parseDiagnostics[_nestingDiagnostic].Start!.Value;
                preflightLexer = new TokenLexer(query[..stop], Profile.ToLexerOptions());
            }
            var syntaxDiagnostics = _parseDiagnostics.ToArray();
            Diagnostic? nestingDiagnostic = _nestingDiagnostic < 0 ? null : syntaxDiagnostics[_nestingDiagnostic];
            _parseDiagnostics.Clear();
            _checkedDiagnostics = 0;
            int omittedErrors = RejectLexicalErrors(preflightLexer);
            int lexicalCount = _parseDiagnostics.Count;
            bool copyQuery = expression is SqlCopyToExpression && PositionCopyQueryScan(ref preflightLexer);
            hasUnsupportedClause = !_userStatement && !cursorLock && TryFindUnsupportedClause(preflightLexer,
                expression is SqlCreateFunctionExpression { Body: SqlSubqueryExpression }, copyQuery,
                out unsupportedClause, out unsupportedLocation);
            int preflightClauseStart = hasUnsupportedClause ? unsupportedLocation.Start : -1;
            int syntaxCount = _mergeSourceRecovery is { } recovery && recovery.Position == preflightClauseStart
                ? recovery.DiagnosticCount : syntaxDiagnostics.Length;
            int windowDiagnostic = 0;
            for (int index = 0; index < syntaxCount; index++)
            {
                var diagnostic = syntaxDiagnostics[index];
                // The declaration grammar owns the entire refused child. A lexical capability
                // hit inside it would report the same subquery a second time as CK00001.
                if (hasUnsupportedClause && diagnostic.Code is "CS01075" or "CS01076" or "CS03087" &&
                    diagnostic.Start <= preflightClauseStart && preflightClauseStart < diagnostic.End)
                {
                    hasUnsupportedClause = false;
                }
                bool window = _windowFunctionDiagnostics is not null && windowDiagnostic < _windowFunctionDiagnostics.Count &&
                    _windowFunctionDiagnostics[windowDiagnostic] == index;
                if (window) { windowDiagnostic++; }
                if (hasUnsupportedClause && window || diagnostic.Code == "CK00001" && diagnostic.Start == preflightClauseStart) { continue; }
                // A lexical error at this position suppresses syntax recovery there, and the
                // diagnostic that counts the omitted lexical errors suppresses it in their text.
                bool lexicalError = omittedErrors >= 0 &&
                    diagnostic.Start >= _parseDiagnostics[omittedErrors].Start &&
                    diagnostic.Start < _parseDiagnostics[omittedErrors].End;
                for (int i = 0; i < lexicalCount && !lexicalError; i++)
                {
                    if (_parseDiagnostics[i].Severity == DiagnosticSeverity.Error && _parseDiagnostics[i].Start == diagnostic.Start)
                    {
                        // An operand '?' refines its generic lexical error to the supported
                        // parameter spellings (ParsePrimary), as it did before deferral.
                        if (diagnostic.Code == "CS00003" && diagnostic.Start is int position &&
                            position < _sourceText.Length && _sourceText[position] == '?')
                        { _parseDiagnostics[i] = diagnostic; }
                        lexicalError = true;
                    }
                }
                if (!lexicalError) { _parseDiagnostics.Add(diagnostic); }
            }
            _nestingDiagnostic = nestingDiagnostic is null ? -1 : _parseDiagnostics.IndexOf(nestingDiagnostic);
        }

        // A supported expression parser may deliberately stop at a clause outside
        // this profile, which already carries CK00001, so the text from that clause
        // on adds no second diagnostic. Otherwise every statement kind must have
        // consumed its whole text: a leftover token means the parse dropped part of
        // what was written (#1068). That includes text the parser stopped at before
        // it reached the clause, as in DELETE FROM t WHRE id = 1 WINDOW w AS ().
        if (!hasUnsupportedClause || lexer.Current.Position < unsupportedLocation.Start)
        {
            RejectTrailingTokens(ref lexer, expression);
        }

        // A character outside the dialect has no meaning, so the statement keeps only its
        // command type. Recovery may have parsed around the character, for example into a
        // NULL placeholder for WHERE b = ?, and none of that is returned (#1101).
        if (_sawUnrecognizedCharacter)
        {
            expression = new SqlQueryExpression(expression.CommandType, null, expression.Location);
        }

        // A statement that crossed a nesting limit was abandoned at that point (#1151): only
        // its CS00006 and what was reported before it describe the text, and only its command
        // type is kept, so no consumer ever receives the partial tree.
        if (NestingExceeded)
        {
            DropDiagnosticsAfterNestingLimit();
            expression = new SqlQueryExpression(expression.CommandType, null, expression.Location);
        }

        if (_targetListDiagnostic >= 0)
        {
            // Enclosing rules met EOF after the list was abandoned. Their recovery errors
            // describe a partial tree, so retain only diagnostics through the refusal.
            _parseDiagnostics.RemoveRange(_targetListDiagnostic + 1,
                _parseDiagnostics.Count - _targetListDiagnostic - 1);
            expression = new SqlQueryExpression(expression.CommandType, null, expression.Location);
        }

        // An engine whose limit is lower than this parser's reads the measure back instead of
        // parsing the statement again (SqlQueryStatement.ExpressionNestingDepth).
        expression.SetNestingDepth(_deepestNesting);
        var statement = new SqlQueryStatement(expression);

        foreach (var diagnostic in _parseDiagnostics)
        {
            statement.AddDiagnostic(diagnostic);
        }

        if (hasUnsupportedClause)
        {
            RequireClause(statement, unsupportedClause, unsupportedLocation);
        }

        // Check for unknown command. Text made only of stray characters has none to name.
        if (expression.CommandType == SqlQueryCommandType.Unknown && !onlyStrayCharacters && !cursorLock &&
            (!hasUnsupportedClause || !IsUnsupportedClauseStart(query[firstTokenPosition..firstTokenEnd])))
        {
            statement.AddDiagnostic(new Diagnostic
            {
                Code = "CS00002",
                Message = ErrorMessages.SqlQueryParserParseCoreDiagnostic2,
                Start = firstTokenPosition,
                End = firstTokenPosition,
                Severity = DiagnosticSeverity.Error,
                Location = DiagnosticLocation.Absolute,
            });
        }

        // Check for semicolon terminator
        if (!_sawSemicolon && _targetListDiagnostic < 0 && !NestingExceeded)
        {
            statement.AddDiagnostic(new Diagnostic
            {
                Code = "CS00009",
                Message = _errorStatementTerminatorMissing,
                Start = _lastTokenEnd,
                End = _lastTokenEnd,
                Severity = DiagnosticSeverity.Information,
                Location = DiagnosticLocation.RelativeEnd,
            });
        }

        // USER syntax can contain a password even in a recovery tree or under EXPLAIN.
        if (!_userStatement) { expression.SetStatementText(_sourceText); }
        else { _sourceText = string.Empty; }
        return statement;
    }

    // One bad paste can hold a lexical error at every character.
    private const int maximumLexicalErrors = 256;

    // ── Parser state tracked across parse methods ──────────────────────

    private bool _sawSemicolon;
    private bool _sawUnrecognizedCharacter;
    private HashSet<int>? _jsonExistenceOperatorPositions;
    private bool _allowValuesQuery;
    private int _lastTokenEnd;
    private int _targetListDiagnostic = -1;
    private (int Position, int DiagnosticCount)? _mergeSourceRecovery;
    private List<int>? _windowFunctionDiagnostics;

    private string _sourceText = string.Empty;
    private readonly List<Diagnostic> _parseDiagnostics = [];
    private int _checkedDiagnostics;
    private int _furthestDiagnosticEnd;

    // The last implicit (AS-less) table alias and the offset of the token after it. A
    // leftover token at that offset usually means a misspelled keyword was read as the
    // alias, as in DELETE FROM t WHRE id = 1, and the diagnostic says so.
    private (string Alias, string Table, int NextPosition)? _implicitAlias;

    private SqlTransactionExpression ParseTransaction(ref TokenLexer lexer)
    {
        int start = lexer.Current.Position;
        if (IsWord(ref lexer, "SAVEPOINT") || IsWord(ref lexer, "RELEASE"))
        {
            bool release = IsWord(ref lexer, "RELEASE");
            RequireSchemaClause(ref lexer, release ? SqlClauses.ReleaseSavepoint : SqlClauses.Savepoint);
            Advance(ref lexer);
            if (release && IsWord(ref lexer, "SAVEPOINT")) { Advance(ref lexer); }
            string name = ParseSavepointName(ref lexer);
            return new SqlTransactionExpression(release ? SqlQueryCommandType.ReleaseSavepoint : SqlQueryCommandType.Savepoint,
                Location.Create(1, 1, start, _lastTokenEnd), savepointName: name);
        }
        bool isStart = IsWord(ref lexer, "START");
        bool isSet = IsWord(ref lexer, "SET");
        bool isEnd = IsKeyword(ref lexer, "END");
        var command = isSet ? SqlQueryCommandType.SetTransaction : isStart || IsKeyword(ref lexer, "BEGIN")
            ? SqlQueryCommandType.Begin
            : isEnd || IsKeyword(ref lexer, "COMMIT")
                ? SqlQueryCommandType.Commit
                : SqlQueryCommandType.Rollback;
        Advance(ref lexer);
        if (isStart || isSet)
        {
            ExpectKeyword(ref lexer, "TRANSACTION", isSet ? "TRANSACTION after SET" : "TRANSACTION after START");
        }
        else if (!isEnd && (IsKeyword(ref lexer, "TRANSACTION") || IsWord(ref lexer, "WORK")))
        {
            Advance(ref lexer);
        }
        if (command == SqlQueryCommandType.Rollback && IsWord(ref lexer, "TO"))
        {
            RequireSchemaClause(ref lexer, SqlClauses.RollbackToSavepoint);
            Advance(ref lexer);
            if (IsWord(ref lexer, "SAVEPOINT")) { Advance(ref lexer); }
            string name = ParseSavepointName(ref lexer);
            return new SqlTransactionExpression(SqlQueryCommandType.RollbackToSavepoint,
                Location.Create(1, 1, start, _lastTokenEnd), savepointName: name);
        }
        var levels = new SqlSyntaxList<SqlTransactionIsolationLevel>.Builder();
        if (command is SqlQueryCommandType.Begin or SqlQueryCommandType.SetTransaction)
        {
            if (isSet) { RequireSchemaClause(ref lexer, SqlClauses.SetTransaction); }
            ParseTransactionModes(ref lexer, ref levels, isSet);
        }
        if (!IsAtEnd(ref lexer) && lexer.Current.Type != TokenType.Semicolon)
        {
            AddSyntaxDiagnostic(ref lexer, ErrorMessages.SqlQueryParserParseTransactionVoid);
            ConsumeRemaining(ref lexer);
        }
        return new SqlTransactionExpression(command, Location.Create(1, 1, start, _lastTokenEnd), levels.Build());
    }

    /// <summary>
    /// Reports <c>CS00003</c> at the current token unless an error already starts there.
    /// Recovery leaves the offending token in place, so the enclosing parsers that next
    /// expect something at it would otherwise report the same mistake again.
    /// </summary>
    private void AddSyntaxDiagnostic(ref TokenLexer lexer, string message)
    {
        if (!HasErrorAt(lexer.Current.Position))
        {
            AddSyntaxDiagnostic(lexer.Current.Position, lexer.Current.Position + lexer.Current.Value.Length, message);
        }
    }

    /// <summary>
    /// Reports that <paramref name="what"/> was expected at the current token, naming the
    /// token found instead.
    /// </summary>
    private void AddExpectedDiagnostic(ref TokenLexer lexer, string what)
        => AddSyntaxDiagnostic(ref lexer, IsAtEnd(ref lexer)
            ? string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.QueryParserAddExpectedDiagnosticVoid, what)
            : string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.QueryParserAddExpectedDiagnosticVoid2, what, DescribeToken(ref lexer)));

    /// <summary>
    /// Consumes <paramref name="token"/> when it is current; otherwise reports it as
    /// expected and leaves the current token in place. Closing tokens and keywords used
    /// to be skipped when absent, so text such as <c>WHERE (id = 1</c> executed as written
    /// minus its error (#1068).
    /// </summary>
    private bool Expect(ref TokenLexer lexer, TokenType token, string description)
    {
        if (lexer.Current.Type == token)
        {
            Advance(ref lexer);
            return true;
        }

        AddExpectedDiagnostic(ref lexer, description);
        return false;
    }

    /// <summary>
    /// Requires the <c>)</c> that closes a list. When another token is current, reports it
    /// and skips to the matching <c>)</c>, so one malformed element yields one diagnostic.
    /// The skip never crosses <c>;</c> or a clause keyword, which it leaves for the caller.
    /// </summary>
    private void SkipToClosingParenthesis(ref TokenLexer lexer)
    {
        if (lexer.Current.Type == TokenType.RightParen)
        {
            Advance(ref lexer);
            return;
        }

        AddExpectedDiagnostic(ref lexer, "')'");
        int depth = 0;
        while (!IsAtEnd(ref lexer) && lexer.Current.Type != TokenType.Semicolon &&
               !(depth == 0 && IsStatementBoundaryKeyword(ref lexer)))
        {
            if (lexer.Current.Type == TokenType.LeftParen)
            {
                depth++;
            }
            else if (lexer.Current.Type == TokenType.RightParen)
            {
                Advance(ref lexer);
                if (depth == 0)
                {
                    return;
                }
                depth--;
                continue;
            }

            Advance(ref lexer);
        }
    }

    /// <summary>Consumes <paramref name="keyword"/> when it is current; otherwise reports it as expected.</summary>
    private bool ExpectKeyword(ref TokenLexer lexer, string keyword, string description)
    {
        if (IsKeyword(ref lexer, keyword))
        {
            Advance(ref lexer);
            return true;
        }

        AddExpectedDiagnostic(ref lexer, description);
        return false;
    }

    /// <summary>
    /// Whether the current token can name a table, index or SET column: an identifier,
    /// a quoted identifier, or a keyword that does not start a clause. A clause keyword
    /// in a name position means the name is missing: <c>SET a = 1, WHERE id = 1</c> once
    /// assigned to a column named WHERE and updated every row.
    /// </summary>
    private static bool IsNameToken(ref TokenLexer lexer)
        => IsIdentifierOrKeyword(ref lexer) && !IsStatementBoundaryKeyword(ref lexer);

    /// <summary>
    /// Whether the current token can start an operand, used to decide whether recovery
    /// parses past an operand or leaves the current token for the enclosing parser.
    /// </summary>
    private static bool CanStartOperand(ref TokenLexer lexer)
        => !IsAtEnd(ref lexer) &&
           lexer.Current.Type is not (TokenType.Semicolon or TokenType.RightParen or TokenType.Comma) &&
           !IsStatementBoundaryKeyword(ref lexer);

    /// <summary>
    /// Reports lexical errors the shared lexer passes through as ordinary tokens. A string
    /// literal, quoted identifier or block comment without its closing delimiter runs to
    /// the end of the text as one token, so the clause it swallowed vanished without a
    /// diagnostic: <c>DELETE FROM t /* WHERE id = 1;</c> deleted every row (#1068). A
    /// character outside the dialect, such as <c>?</c> or a zero-width space,
    /// lexes as <see cref="TokenType.Unrecognized"/>. It used to lex as a one-character
    /// identifier that the parser bound as an alias or a column (#1101). SQL consumes
    /// the raw # and ^ tokens as expression operators. The first
    /// <see cref="maximumLexicalErrors"/> errors are reported one by one, and one last diagnostic
    /// counts the others and covers their text.
    /// </summary>
    /// <returns>The index of the diagnostic that counts the others, or -1 without one.</returns>
    private int RejectLexicalErrors(TokenLexer lexer)
    {
        int errors = 0;
        int omittedStart = 0;
        int omittedEnd = 0;
        while (lexer.MoveNext())
        {
            int position = lexer.Current.Position;
            var value = lexer.Current.Value;
            if (!IsLexicalError(lexer.Current.Type, position, value))
            {
                continue;
            }
            if (++errors > maximumLexicalErrors)
            {
                omittedStart = errors == maximumLexicalErrors + 1 ? position : omittedStart;
                omittedEnd = position + value.Length;
                _sawUnrecognizedCharacter |= lexer.Current.Type == TokenType.Unrecognized;
                continue;
            }

            if (_userStatement)
            {
                AddSyntaxDiagnostic(position, position + value.Length, ErrorMessages.UserTokenInvalid);
                continue;
            }
            switch (lexer.Current.Type)
            {
                case TokenType.String:
                    AddSyntaxDiagnostic(position, position + 1,
                        ErrorMessages.SqlQueryParserRejectLexicalErrorsVoid);
                    break;
                case TokenType.QuotedIdentifier:
                    AddSyntaxDiagnostic(position, position + 1,
                        ErrorMessages.SqlQueryParserRejectLexicalErrorsVoid2);
                    break;
                case TokenType.Comment:
                    AddSyntaxDiagnostic(position, position + 2,
                        ErrorMessages.SqlQueryParserRejectLexicalErrorsVoid3);
                    break;
                case TokenType.Unrecognized:
                    _sawUnrecognizedCharacter = true;
                    AddSyntaxDiagnostic(position, position + value.Length,
                        string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.SqlQueryParserRejectLexicalErrorsVoid4, DescribeCharacter(value)));
                    break;
                case TokenType.Float:
                    // The lexer takes an exponent marker without digits into the literal, so
                    // SELECT 1e FROM t parsed and then failed at execution with a raw
                    // FormatException naming no code or span (#1101).
                    AddSyntaxDiagnostic(position, position + value.Length,
                        string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.SqlQueryParserRejectLexicalErrorsVoid5, value.ToString()));
                    break;
            }
        }

        if (errors <= maximumLexicalErrors)
        {
            return -1;
        }

        AddSyntaxDiagnostic(omittedStart, omittedEnd,
            string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.LexicalErrorsOmitted, errors - maximumLexicalErrors));
        return _parseDiagnostics.Count - 1;
    }

    private bool IsLexicalError(TokenType type, int position, ReadOnlySpan<char> value)
        => type switch
        {
            TokenType.String or TokenType.QuotedIdentifier => !IsTerminatedQuoted(value),
            TokenType.Comment => value.StartsWith("/*", StringComparison.Ordinal) && !IsTerminatedBlockComment(value),
            // SQL parses # and ^ at their operator precedence levels.
            TokenType.Unrecognized => !value.SequenceEqual("#") && !value.SequenceEqual("^") &&
                _jsonExistenceOperatorPositions?.Contains(position) != true,
            TokenType.Float => value[^1] is 'e' or 'E' or '+' or '-',
            _ => false,
        };

    /// <summary>
    /// Names a character as written, or by code point when it is invisible or is a
    /// supplementary character (the lexer keeps a surrogate pair together as one token).
    /// </summary>
    private static string DescribeCharacter(ReadOnlySpan<char> value)
    {
        if (value.Length == 2 && char.IsSurrogatePair(value[0], value[1]))
        {
            return $"U+{char.ConvertToUtf32(value[0], value[1]):X4}";
        }

        return char.IsControl(value[0]) || char.IsSurrogate(value[0]) ||
               char.GetUnicodeCategory(value[0]) is System.Globalization.UnicodeCategory.Format
            ? $"U+{(int)value[0]:X4}"
            : $"'{value.ToString()}'";
    }

    // Mirrors both lexer scans: doubled delimiters escape themselves; a lone one closes.
    private static bool IsTerminatedQuoted(ReadOnlySpan<char> value)
    {
        if (value.Length < 2) { return false; }
        char quote = value[0];
        int index = 1;
        while (index < value.Length)
        {
            if (value[index] != quote)
            {
                index++;
            }
            else if (index + 1 < value.Length && value[index + 1] == quote)
            {
                index += 2;
            }
            else
            {
                return index == value.Length - 1;
            }
        }

        return false;
    }

    // Mirrors TokenLexer.ScanBlockComment, which nests /* */ pairs.
    private static bool IsTerminatedBlockComment(ReadOnlySpan<char> value)
    {
        int depth = 1;
        int index = 2;
        while (index < value.Length && depth > 0)
        {
            if (value[index] == '/' && index + 1 < value.Length && value[index + 1] == '*')
            {
                depth++;
                index += 2;
            }
            else if (value[index] == '*' && index + 1 < value.Length && value[index + 1] == '/')
            {
                depth--;
                index += 2;
            }
            else
            {
                index++;
            }
        }

        return depth == 0;
    }

    private void AddSyntaxDiagnostic(int start, int end, string message, string code = "CS00003")
    {
        if (!NestingExceeded && _targetListDiagnostic < 0) { Charge(128 + ParseMemory.StringBytes(message.Length), start, end); }
        _parseDiagnostics.Add(new Diagnostic
        {
            Code = code,
            Message = message,
            Start = start,
            End = end,
            Severity = DiagnosticSeverity.Error,
            Location = DiagnosticLocation.Absolute,
        });
    }

    /// <summary>
    /// Whether an error already covers <paramref name="position"/>: it starts there, or
    /// its span includes it. Error recovery leaves the offending token in place, so the
    /// statement-level checks use this to report one problem once rather than again at
    /// the same token, or at the second half of a character the lexer split in two.
    /// </summary>
    private bool HasErrorAt(int position)
    {
        // Recovery appends diagnostics as it advances. Empty rows, missing items
        // and duplicate options must not rescan every earlier error at each comma.
        while (_checkedDiagnostics < _parseDiagnostics.Count)
        {
            var next = _parseDiagnostics[_checkedDiagnostics++];
            if (next.Start is int start)
            {
                _furthestDiagnosticEnd = Math.Max(_furthestDiagnosticEnd, Math.Max(next.End ?? start, start + 1));
            }
        }
        if (position >= _furthestDiagnosticEnd) { return false; }

        foreach (var diagnostic in _parseDiagnostics)
        {
            if (diagnostic.Severity == DiagnosticSeverity.Error && diagnostic.Start is int start &&
                start <= position && position < Math.Max(diagnostic.End ?? start, start + 1))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Requires the statement to end at the end of the text or at one terminating
    /// <c>;</c>. Recursive descent returns at the first token a branch does not
    /// understand, so anything left here was never parsed: executing what was parsed
    /// would run a different statement from the one written, such as a DELETE whose
    /// misspelled WHERE was dropped (#1068). Text after the terminator is a second
    /// statement, and a request carries exactly one.
    /// </summary>
    private void RejectTrailingTokens(ref TokenLexer lexer, SqlQueryExpression expression)
    {
        if (IsAtEnd(ref lexer))
        {
            return;
        }

        if (lexer.Current.Type != TokenType.Semicolon)
        {
            if (!HasErrorAt(lexer.Current.Position))
            {
                AddSyntaxDiagnostic(ref lexer,
                    string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.QueryParserRejectTrailingTokensVoid, DescribeToken(ref lexer), StatementName(expression), ImplicitAliasHint(ref lexer)));
            }

            return;
        }

        if (AdvancePastComments(ref lexer) && !HasErrorAt(lexer.Current.Position))
        {
            AddSyntaxDiagnostic(ref lexer,
                string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.QueryParserRejectTrailingTokensVoid2, DescribeToken(ref lexer)));
        }
    }

    private string ImplicitAliasHint(ref TokenLexer lexer)
        => _implicitAlias is { } alias && alias.NextPosition == lexer.Current.Position
            ? string.Format(System.Globalization.CultureInfo.CurrentCulture, _errorImplicitTableAliasHint, alias.Alias, alias.Table)
            : string.Empty;

    private string DescribeToken(ref TokenLexer lexer)
    {
        if (_userStatement) { return ErrorMessages.UserTokenHidden; }
        if (IsAtEnd(ref lexer))
        {
            return _errorEndOfStatement;
        }

        string text = CurrentText(ref lexer);
        if (text.Length > 40)
        {
            text = string.Concat(text.AsSpan(0, 40), "...");
        }

        return lexer.Current.Type == TokenType.String ? string.Format(System.Globalization.CultureInfo.CurrentCulture, _errorStringLiteralTokenDescription, text) : $"'{text}'";
    }

    private static string StatementName(SqlQueryExpression expression) => expression switch
    {
        SqlCreateTableExpression => "CREATE TABLE",
        SqlCreateTableAsExpression => "CREATE TABLE AS",
        SqlCreateSchemaExpression => "CREATE SCHEMA",
        SqlCreateSequenceExpression => SqlClauses.CreateSequence,
        SqlAlterSequenceExpression => SqlClauses.AlterSequence,
        SqlDropSequenceExpression => SqlClauses.DropSequence,
        SqlCreateViewExpression => "CREATE VIEW",
        SqlCreateIndexExpression => "CREATE INDEX",
        SqlDropTableExpression => "DROP TABLE",
        SqlTruncateExpression => "TRUNCATE",
        SqlCopyToExpression => "COPY TO STDOUT",
        SqlDropSchemaExpression => "DROP SCHEMA",
        SqlDropViewExpression => "DROP VIEW",
        SqlDropIndexExpression => "DROP INDEX",
        _ => expression.CommandType switch
        {
            SqlQueryCommandType.Select => "SELECT",
            SqlQueryCommandType.Insert => "INSERT",
            SqlQueryCommandType.Update => "UPDATE",
            SqlQueryCommandType.Delete => "DELETE",
            SqlQueryCommandType.Alter => "ALTER TABLE",
            SqlQueryCommandType.Create => "CREATE",
            SqlQueryCommandType.Drop => "DROP",
            SqlQueryCommandType.Begin => "BEGIN",
            SqlQueryCommandType.SetTransaction => "SET TRANSACTION",
            SqlQueryCommandType.SetConstraints => "SET CONSTRAINTS",
            SqlQueryCommandType.Commit => "COMMIT",
            SqlQueryCommandType.Rollback => "ROLLBACK",
            SqlQueryCommandType.Savepoint => "SAVEPOINT",
            SqlQueryCommandType.ReleaseSavepoint => "RELEASE SAVEPOINT",
            SqlQueryCommandType.RollbackToSavepoint => "ROLLBACK TO SAVEPOINT",
            _ => "SQL",
        },
    };

    // ── Token navigation helpers ───────────────────────────────────────

    private static bool AdvancePastComments(ref TokenLexer lexer)
    {
        while (lexer.MoveNext())
        {
            if (lexer.Current.Type != TokenType.Comment)
            {
                return true;
            }
        }
        return false;
    }

    private bool Advance(ref TokenLexer lexer)
    {
        while (lexer.MoveNext())
        {
            if (lexer.Current.Type != TokenType.Comment)
            {
                TrackToken(ref lexer);
                return true;
            }
        }
        return false;
    }

    private static string CurrentText(ref TokenLexer lexer)
    {
        return lexer.Current.Type == TokenType.Eof ? string.Empty : lexer.Current.Value.ToString();
    }

    /// <summary>
    /// The value of the current string literal: without its quotes, and with each doubled quote
    /// once.
    /// </summary>
    private static string CurrentStringValue(ref TokenLexer lexer)
    {
        return lexer.Current.Type == TokenType.Eof ? string.Empty : UnquoteStringLiteral(lexer.Current.Value);
    }

    /// <summary>
    /// The digits of the current integer literal. The runtime keeps one string for each number
    /// below 300, so a list of small keys holds no text of its own.
    /// </summary>
    private static string CurrentIntegerText(ref TokenLexer lexer)
    {
        var digits = lexer.Current.Value;
        return digits.Length <= 3 && (digits.Length == 1 || digits[0] != '0') &&
            uint.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out uint value)
                ? value.ToString(CultureInfo.InvariantCulture)
                : digits.ToString();
    }

    // Quoting is lexical syntax, not part of an identifier's catalog identity. Keep
    // CurrentText unchanged for command dispatch, literals and diagnostics: a quoted
    // reserved word remains an identifier token and must never become a keyword.
    private static string CurrentIdentifierText(ref TokenLexer lexer)
    {
        var value = lexer.Current.Value;
        return lexer.Current.Type == TokenType.QuotedIdentifier && value.Length >= 2 && value[^1] == '"'
            ? value[1..^1].ToString().Replace("\"\"", "\"", StringComparison.Ordinal)
            : CurrentText(ref lexer);
    }

    private static bool IsKeyword(ref TokenLexer lexer, string keyword)
    {
        return lexer.Current.Type == TokenType.Keyword &&
               lexer.Current.Value.Equals(keyword, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Matches an unquoted word whether or not the profile lexes it as a keyword, for
    /// positional words such as ESCAPE and UNKNOWN. A quoted identifier never matches.
    /// </summary>
    private static bool IsWord(ref TokenLexer lexer, string word)
    {
        return lexer.Current.Type is TokenType.Identifier or TokenType.Keyword &&
               lexer.Current.Value.Equals(word, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsKeywordOrFunction(ref TokenLexer lexer, string keyword)
    {
        return (lexer.Current.Type == TokenType.Keyword || lexer.Current.Type == TokenType.Function) &&
               lexer.Current.Value.Equals(keyword, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsIdentifierOrKeyword(ref TokenLexer lexer)
    {
        return lexer.Current.Type == TokenType.Identifier ||
               lexer.Current.Type == TokenType.Keyword ||
               lexer.Current.Type == TokenType.Function ||
               lexer.Current.Type == TokenType.QuotedIdentifier;
    }

    private static bool IsAtEnd(ref TokenLexer lexer)
    {
        return lexer.Current.Type == TokenType.Eof;
    }

    /// <summary>
    /// Parses the table a DML statement or JOIN names. A missing name is reported and
    /// yields the <c>?</c> placeholder, which never executes because of that error:
    /// <c>DELETE;</c> once deleted every row of a table quoted as <c>"?"</c>.
    /// </summary>
    private SqlTableReference ParseRequiredTableReference(ref TokenLexer lexer, bool insertTarget = false, bool dmlTarget = false)
    {
        // An INSERT column list can immediately follow the table named lateral.
        // A parenthesized query in the same position remains a refused mutation target.
        if (IsWord(ref lexer, SqlClauses.Lateral))
        {
            var operand = lexer;
            if (AdvancePastComments(ref operand) && operand.Current.Type == TokenType.LeftParen &&
                (!insertTarget || !AdvancePastComments(ref operand) || !IsNameToken(ref operand)))
            {
                int start = lexer.Current.Position;
                RequireSkippedConstruct(start, CurrentTokenEnd(ref lexer), "LATERAL subquery");
                Advance(ref lexer);
                SkipParenthesized(ref lexer);
                SkipTableAlias(ref lexer);
                return new SqlTableReference("?", null, null);
            }
        }

        if (IsNameToken(ref lexer) || !insertTarget && !dmlTarget && IsContextualCommonTableKeyword(ref lexer))
        {
            return ParseTableReference(ref lexer, insertTarget, dmlTarget || insertTarget);
        }

        if (!SkipDerivedTable(ref lexer))
        {
            AddExpectedDiagnostic(ref lexer, "a table name");
        }

        return new SqlTableReference("?", null, null);
    }

    /// <summary>
    /// Refuses a derived mutation target, then skips it for recovery. FROM/JOIN use
    /// ParseRelationReference instead. A preflight refusal at the same span is reused.
    /// </summary>
    private bool SkipDerivedTable(ref TokenLexer lexer)
    {
        var next = lexer;
        if (lexer.Current.Type != TokenType.LeftParen || !AdvancePastComments(ref next) || !IsKeyword(ref next, "SELECT"))
        {
            return false;
        }

        RequireSkippedConstruct(next.Current.Position, next.Current.Position + next.Current.Value.Length,
            "derived-table mutation target; use derived queries only in FROM or JOIN");
        SkipParenthesized(ref lexer);
        SkipTableAlias(ref lexer);
        return true;
    }

    /// <summary>
    /// Skips a parenthesized operand from its <c>(</c> through the matching <c>)</c>, for
    /// recovery past a construct already reported. An unbalanced operand is skipped to the
    /// <c>;</c> or the end of the text.
    /// </summary>
    private void SkipParenthesized(ref TokenLexer lexer)
    {
        int depth = 0;
        do
        {
            if (lexer.Current.Type == TokenType.LeftParen)
            {
                depth++;
            }
            else if (lexer.Current.Type == TokenType.RightParen)
            {
                depth--;
            }
        }
        while (Advance(ref lexer) && depth > 0 && lexer.Current.Type != TokenType.Semicolon);
    }

    /// <summary>Skips a <c>[AS] alias</c> after a skipped table expression.</summary>
    private void SkipTableAlias(ref TokenLexer lexer)
    {
        if (IsKeyword(ref lexer, "AS"))
        {
            Advance(ref lexer);
        }
        if (IsNameToken(ref lexer))
        {
            Advance(ref lexer);
        }
    }

    /// <summary>Parses one description prefix over an executable data statement.</summary>
    private SqlQueryExpression ParseExplain(ref TokenLexer lexer)
    {
        int start = lexer.Current.Position;
        Advance(ref lexer);
        bool analyze = IsWord(ref lexer, "ANALYZE");
        if (analyze) { Advance(ref lexer); }
        SqlQueryExpression statement;
        if (IsWord(ref lexer, "WITH")) { statement = ParseWith(ref lexer, topLevel: true); }
        else if (StartsQuery(lexer, queryExpected: true)) { statement = ParseQueryExpression(ref lexer, topLevel: true); }
        else if (IsWord(ref lexer, "INSERT")) { statement = ParseInsert(ref lexer); }
        else if (IsWord(ref lexer, "MERGE")) { statement = ParseMerge(ref lexer); }
        else if (IsWord(ref lexer, "UPDATE")) { statement = ParseUpdate(ref lexer); }
        else if (IsWord(ref lexer, "DELETE")) { statement = ParseDelete(ref lexer); }
        else if (IsSequenceDdlHeader(lexer) ||
            (IsWord(ref lexer, "CREATE") || IsWord(ref lexer, "ALTER") || IsWord(ref lexer, "DROP")) && NextWord(lexer, "USER"))
        { statement = IsWord(ref lexer, "CREATE") ? ParseCreate(ref lexer) : IsWord(ref lexer, "ALTER") ? ParseAlterTable(ref lexer) : ParseDrop(ref lexer); }
        else
        {
            RequireSkippedConstruct(start, lexer.Current.Position + lexer.Current.Value.Length,
                $"EXPLAIN {CurrentText(ref lexer)}");
            ConsumeRemaining(ref lexer);
            statement = new SqlQueryExpression(SqlQueryCommandType.Unknown, null, null);
        }
        return new SqlExplainExpression(statement, Location.Create(1, 1, start, _lastTokenEnd), analyze);
    }

    /// <summary>
    /// Reports a construct the parser recognizes and skips for recovery. ParseCore coalesces
    /// a deferred capability diagnostic at the same start position after parsing completes.
    /// </summary>
    private void RequireSkippedConstruct(int start, int end, string construct)
    {
        if (!Supports(construct))
        {
            _parseDiagnostics.Add(QueryDiagnostics.UnsupportedClause(construct, Profile.Language,
                Location.Create(1, 1, start, end)));
        }
    }

    private SqlTableReference ParseTableReference(ref TokenLexer lexer, bool insertTarget = false, bool dmlTarget = false)
    {
        string firstPart = CurrentIdentifierText(ref lexer);
        string? schemaName = null;
        string? alias = null;

        if (Advance(ref lexer) && lexer.Current.Type == TokenType.Dot)
        {
            if (Advance(ref lexer) && IsIdentifierOrKeyword(ref lexer))
            {
                schemaName = firstPart;
                firstPart = CurrentIdentifierText(ref lexer);
                Advance(ref lexer);
            }
            else
            {
                AddExpectedDiagnostic(ref lexer, "a table name after '.'");
            }
        }

        // Check for alias
        if (!IsAtEnd(ref lexer) && IsKeyword(ref lexer, "AS"))
        {
            if (Advance(ref lexer) && IsNameToken(ref lexer))
            {
                alias = CurrentIdentifierText(ref lexer);
                Advance(ref lexer);
            }
            else
            {
                AddExpectedDiagnostic(ref lexer, "an alias after AS");
            }
        }
        else if (!IsAtEnd(ref lexer) && IsIdentifierOrKeyword(ref lexer) &&
                 !(insertTarget && IsWord(ref lexer, "OVERRIDING")) &&
                 !(dmlTarget && IsWord(ref lexer, "OUTPUT")) &&
                 !TryReadSelectLockingStrength(lexer, out _) &&
                 !IsStatementBoundaryKeyword(ref lexer))
        {
            alias = CurrentIdentifierText(ref lexer);
            Advance(ref lexer);
            _implicitAlias = (alias, firstPart, lexer.Current.Position);
        }

        return new SqlTableReference(firstPart, schemaName, alias);
    }

    private static bool IsStatementBoundaryKeyword(ref TokenLexer lexer)
    {
        if (IsJsonConstructorFormat(ref lexer)) { return true; }
        if (lexer.Current.Type != TokenType.Keyword)
        {
            return false;
        }

        var value = lexer.Current.Value;
        if (IsContextualCommonTableKeyword(ref lexer) && TryPeekToken(lexer, out string qualifier, out _) && qualifier == ".") { return false; }
        if (value.Equals("LEFT", StringComparison.OrdinalIgnoreCase) || value.Equals("RIGHT", StringComparison.OrdinalIgnoreCase))
        {
            if (TryPeekToken(lexer, out string next, out _) && next == "(") { return false; }
        }
        return value.Equals("WHEN", StringComparison.OrdinalIgnoreCase) ||
               value.Equals("THEN", StringComparison.OrdinalIgnoreCase) ||
               value.Equals("WHERE", StringComparison.OrdinalIgnoreCase) ||
               value.Equals("SET", StringComparison.OrdinalIgnoreCase) ||
               value.Equals("VALUES", StringComparison.OrdinalIgnoreCase) ||
               value.Equals("DEFAULT", StringComparison.OrdinalIgnoreCase) ||
               value.Equals("SELECT", StringComparison.OrdinalIgnoreCase) ||
               value.Equals("WITH", StringComparison.OrdinalIgnoreCase) ||
               value.Equals("FROM", StringComparison.OrdinalIgnoreCase) ||
               value.Equals("JOIN", StringComparison.OrdinalIgnoreCase) ||
               value.Equals("INNER", StringComparison.OrdinalIgnoreCase) ||
               value.Equals("LEFT", StringComparison.OrdinalIgnoreCase) ||
               value.Equals("RIGHT", StringComparison.OrdinalIgnoreCase) ||
               value.Equals("FULL", StringComparison.OrdinalIgnoreCase) ||
               value.Equals("CROSS", StringComparison.OrdinalIgnoreCase) ||
               value.Equals("NATURAL", StringComparison.OrdinalIgnoreCase) ||
               value.Equals("ON", StringComparison.OrdinalIgnoreCase) ||
               value.Equals("GROUP", StringComparison.OrdinalIgnoreCase) ||
               value.Equals("HAVING", StringComparison.OrdinalIgnoreCase) ||
               value.Equals("ORDER", StringComparison.OrdinalIgnoreCase) ||
               value.Equals("LIMIT", StringComparison.OrdinalIgnoreCase) ||
               value.Equals("OFFSET", StringComparison.OrdinalIgnoreCase) ||
               value.Equals("FETCH", StringComparison.OrdinalIgnoreCase) ||
               value.Equals("UNION", StringComparison.OrdinalIgnoreCase) ||
               value.Equals("INTERSECT", StringComparison.OrdinalIgnoreCase) ||
               value.Equals("EXCEPT", StringComparison.OrdinalIgnoreCase) ||
               value.Equals("WINDOW", StringComparison.OrdinalIgnoreCase) ||
               value.Equals("OVER", StringComparison.OrdinalIgnoreCase) ||
               value.Equals("PARTITION", StringComparison.OrdinalIgnoreCase) ||
               value.Equals("INTO", StringComparison.OrdinalIgnoreCase) ||
               value.Equals("USING", StringComparison.OrdinalIgnoreCase) ||
               value.Equals("RETURNING", StringComparison.OrdinalIgnoreCase);
    }

    private bool TryFindUnsupportedClause(
        TokenLexer lexer,
        bool queryFunctionBody,
        bool copyQuery,
        out string clause,
        out Location location)
    {
        bool withStatement = false;
        bool createTable = false;
        bool explainPrefix = false;
        bool inWithDefinitions = false;
        HashSet<string>? cteNames = null;
        string? pendingExecutionClause = null;
        Location? pendingExecutionLocation = null;
        // Keep token slices into the source. Even an invalid suffix can contain
        // millions of name parts. Only materialize text and locations on a hit.
        ReadOnlySpan<char> previousToken = default;
        string? firstToken = null;
        bool insertValues = false;
        int dmlScalarIndex = 0;
        bool dmlWhere = false;
        bool createIndex = false;
        bool dmlStatement = false;
        bool returning = false;
        bool onConflictUpdate = false;
        bool inFrom = false;
        var scopes = new Stack<(bool InFrom, bool Listagg)>();
        bool closedListagg = false;
        int previousPosition = 0;

        while (lexer.MoveNext())
        {
            // A stray character is reported as a lexical error. As the first token it became
            // the statement's command, as in "SUBQUERY in ?" for ? SELECT * FROM t (#1101).
            if (lexer.Current.Type is TokenType.Comment or TokenType.Unrecognized)
            {
                continue;
            }

            if (lexer.Current.Type == TokenType.Semicolon ||
                copyQuery && lexer.Current.Type == TokenType.RightParen && scopes.Count == 0)
            {
                break;
            }

            // WITH in a temporal type or identity option is not a CTE. Declaration parsing
            // validates the syntax; this scan only locates complete lexical suffixes.
            if (TrySkipIdentityOptions(ref lexer, firstToken, previousToken) || TrySkipTimeZoneType(ref lexer))
            {
                previousToken = CurrentText(ref lexer).ToUpperInvariant();
                previousPosition = lexer.Current.Position;
                continue;
            }

            var token = lexer.Current.Value;
            if (firstToken is null && token.Equals("EXPLAIN", StringComparison.OrdinalIgnoreCase))
            {
                explainPrefix = true;
                continue; // Capability checks classify the statement being described.
            }
            if (firstToken is null && explainPrefix && token.Equals("ANALYZE", StringComparison.OrdinalIgnoreCase))
            {
                explainPrefix = false;
                continue;
            }
            firstToken ??= token is "(" ? "SELECT" : token.ToString();
            if (queryFunctionBody && (IsKeyword(ref lexer, "RETURN") ||
                IsWord(ref lexer, "ATOMIC") && previousToken.Equals("BEGIN", StringComparison.OrdinalIgnoreCase)))
            {
                // A parsed query body owns its SELECT, including nested SELECTs.
                firstToken = "SELECT";
            }
            // Namespace words stay contextual. Their dedicated grammar owns the complete
            // clause gate and named exclusions, including CASCADE/RESTRICT independently
            // of the referential-action capabilities.
            if (IsWord(ref lexer, "SCHEMA") && previousToken.SequenceEqual(firstToken) &&
                (firstToken.Equals("CREATE", StringComparison.OrdinalIgnoreCase) || firstToken.Equals("DROP", StringComparison.OrdinalIgnoreCase)))
            {
                clause = string.Empty;
                location = null!;
                return false;
            }
            if (IsWord(ref lexer, "SEQUENCE") && previousToken.SequenceEqual(firstToken) &&
                (firstToken.ToUpperInvariant() is "CREATE" or "ALTER" or "DROP"))
            { clause = string.Empty; location = null!; return false; }
            createTable |= firstToken.Equals("CREATE", StringComparison.OrdinalIgnoreCase) && IsKeyword(ref lexer, "TABLE");
            createIndex |= firstToken.Equals("CREATE", StringComparison.OrdinalIgnoreCase) &&
                previousToken is "CREATE" or "UNIQUE" && IsKeyword(ref lexer, "INDEX");
            if (firstToken.Equals("CREATE", StringComparison.OrdinalIgnoreCase) &&
                (IsKeyword(ref lexer, "VIEW") || (createTable && IsKeyword(ref lexer, "AS") && scopes.Count == 0)))
            {
                // Dedicated DDL parsing checks the header; AS starts the query's scan.
                while (!IsKeyword(ref lexer, "AS") && lexer.MoveNext())
                {
                    if (IsKeyword(ref lexer, "AS")) { break; }
                }
                firstToken = "SELECT";
                previousToken = default;
                continue;
            }
            // A WITH-prefixed INSERT's SELECT source can change firstToken below. Retain
            // the outer write identity so its RETURNING subqueries still get their own gate.
            dmlStatement |= scopes.Count == 0 &&
                (IsKeyword(ref lexer, "INSERT") || IsKeyword(ref lexer, "UPDATE") || IsKeyword(ref lexer, "DELETE") || IsKeyword(ref lexer, "MERGE"));
            if (scopes.Count == 0 && IsWord(ref lexer, "CONFLICT") &&
                previousToken.Equals("ON", StringComparison.OrdinalIgnoreCase))
            {
                insertValues = false;
                inFrom = false;
            }
            if (scopes.Count == 0 && IsKeyword(ref lexer, "UPDATE") &&
                previousToken.Equals("DO", StringComparison.OrdinalIgnoreCase))
            {
                onConflictUpdate = true;
                insertValues = false;
                dmlWhere = false;
                inFrom = false;
            }
            if (scopes.Count == 0 && IsKeyword(ref lexer, "RETURNING") && dmlStatement)
            {
                returning = true;
                onConflictUpdate = false;
                insertValues = false;
                dmlWhere = false;
                inFrom = false;
            }
            if (!returning && IsKeyword(ref lexer, "WITH") &&
                !(previousToken is ")" && inFrom && FollowsWithOrdinality(lexer)))
            {
                withStatement = true;
                inWithDefinitions = true;
            }
            if (withStatement && !onConflictUpdate && scopes.Count == 0 &&
                (IsKeyword(ref lexer, "SELECT") || IsKeyword(ref lexer, "INSERT") ||
                 IsKeyword(ref lexer, "UPDATE") || IsKeyword(ref lexer, "DELETE") || IsKeyword(ref lexer, "MERGE")))
            {
                firstToken = token.ToString();
                inWithDefinitions = false;
            }
            if (inWithDefinitions && scopes.Count == 0 && IsCommonTableNameToken(ref lexer) &&
                (previousToken.Equals("WITH", StringComparison.OrdinalIgnoreCase) ||
                 previousToken.Equals("RECURSIVE", StringComparison.OrdinalIgnoreCase) || previousToken is ","))
            {
                Charge(48 + ParseMemory.StringBytes(lexer.Current.Value.Length), lexer.Current.Position, CurrentTokenEnd(ref lexer));
                (cteNames ??= new(StringComparer.OrdinalIgnoreCase)).Add(CurrentIdentifierText(ref lexer));
            }
            // An adjacent :name in an operand is one rejected parameter form. Its name
            // belongs to syntax parsing even when it spells a clause or function keyword.
            if (previousToken is ":" && lexer.Current.Position == previousPosition + 1 &&
                lexer.Current.Type is TokenType.Identifier or TokenType.Keyword or TokenType.Function)
            {
                continue;
            }

            if (IsKeyword(ref lexer, "TOP") &&
                (previousToken.Equals("DELETE", StringComparison.OrdinalIgnoreCase) ||
                 previousToken.Equals("UPDATE", StringComparison.OrdinalIgnoreCase) ||
                 previousToken.Equals("INSERT", StringComparison.OrdinalIgnoreCase)))
            {
                clause = "DML TOP";
                location = TokenLocation(ref lexer);
                return true;
            }

            if (TryFindUnsupportedSubqueryForm(lexer, firstToken.Equals("WITH", StringComparison.OrdinalIgnoreCase) ? "SELECT" : firstToken, !previousToken.IsEmpty,
                insertValues, dmlWhere, returning, onConflictUpdate, out clause) &&
                !(clause is (updateValueSubqueryClause or insertValueSubqueryClause or "SUBQUERY in CREATE") &&
                    WithinAcceptedScalarQuery(lexer.Current.Position, ref dmlScalarIndex)))
            {
                location = TokenLocation(ref lexer);
                return true;
            }

            // A VALUES relation inside INSERT ... SELECT has its own expressions and scope.
            insertValues |= scopes.Count == 0 && lexer.Current.Type == TokenType.Keyword &&
                firstToken.Equals("INSERT", StringComparison.OrdinalIgnoreCase) &&
                token.Equals("VALUES", StringComparison.OrdinalIgnoreCase);

            // FROM/USING and WHERE admit read subqueries. SET and VALUES admit their parsed scalar bodies.
            dmlWhere |= scopes.Count == 0 &&
                (IsKeyword(ref lexer, "FROM") && firstToken.Equals("UPDATE", StringComparison.OrdinalIgnoreCase) ||
                 IsKeyword(ref lexer, "USING") && (firstToken.Equals("DELETE", StringComparison.OrdinalIgnoreCase) || firstToken.Equals("MERGE", StringComparison.OrdinalIgnoreCase)));

            dmlWhere |= scopes.Count == 0 && IsKeyword(ref lexer, "WHERE") &&
                (firstToken.Equals("UPDATE", StringComparison.OrdinalIgnoreCase) || firstToken.Equals("DELETE", StringComparison.OrdinalIgnoreCase) || createIndex);

            if (token.Equals("COLLATION", StringComparison.OrdinalIgnoreCase) &&
                previousToken.Equals("CREATE", StringComparison.OrdinalIgnoreCase))
            {
                clause = "user-defined collations (CREATE COLLATION)";
                location = TokenLocation(ref lexer);
                return true;
            }
            if (firstToken.Equals("SET", StringComparison.OrdinalIgnoreCase) &&
                (token.Equals("COLLATION", StringComparison.OrdinalIgnoreCase) ||
                 token.Equals("COLLATE", StringComparison.OrdinalIgnoreCase)))
            {
                clause = "per-session collation overrides";
                location = TokenLocation(ref lexer);
                return true;
            }
            if (token.Equals("FULLTEXT", StringComparison.OrdinalIgnoreCase) &&
                previousToken.Equals("CREATE", StringComparison.OrdinalIgnoreCase))
            {
                clause = "collation-aware full-text indexes";
                location = TokenLocation(ref lexer);
                return true;
            }

            bool listaggWithin = closedListagg && IsWord(ref lexer, "WITHIN");
            closedListagg = false;
            if (!listaggWithin && TryGetUnsupportedAggregateClause(lexer, out clause, out int aggregateEnd))
            {
                location = Location.Create(1, 1, lexer.Current.Position, aggregateEnd);
                return true;
            }

            // Preserve the more specific OVER/PARTITION diagnostic when one follows
            // a window function, while rejecting bare window-function calls too.
            if (pendingExecutionClause is null && IsWindowFunctionCall(lexer))
            {
                pendingExecutionClause = $"window function {token.ToString().ToUpperInvariant()}";
                pendingExecutionLocation = TokenLocation(ref lexer);
            }

            if (IsKeyword(ref lexer, "WITH") && TryPeekToken(lexer, out string withNext, out _) &&
                withNext.Equals("TIES", StringComparison.OrdinalIgnoreCase) && !WithStartsNamedDefinition(lexer))
            {
                clause = "WITH TIES";
                location = TokenLocation(ref lexer);
                return true;
            }
            if (withStatement && previousToken is "(" &&
                (IsKeyword(ref lexer, "INSERT") || IsKeyword(ref lexer, "UPDATE") || IsKeyword(ref lexer, "DELETE") || IsKeyword(ref lexer, "MERGE")))
            {
                clause = $"data-modifying CTE body ({token.ToString().ToUpperInvariant()})";
                location = TokenLocation(ref lexer);
                return true;
            }
            if (inWithDefinitions && scopes.Count == 0 && (IsWord(ref lexer, "MATERIALIZED") && previousToken.Equals("AS", StringComparison.OrdinalIgnoreCase) ||
                IsWord(ref lexer, "NOT") && previousToken.Equals("AS", StringComparison.OrdinalIgnoreCase) &&
                TryPeekToken(lexer, out string materialized, out _) && materialized.Equals("MATERIALIZED", StringComparison.OrdinalIgnoreCase)))
            {
                clause = "[NOT] MATERIALIZED";
                location = TokenLocation(ref lexer);
                return true;
            }
            if (inWithDefinitions && scopes.Count == 0 && previousToken is ")" && (IsWord(ref lexer, "SEARCH") || IsWord(ref lexer, "CYCLE")))
            {
                clause = "SEARCH/CYCLE";
                location = TokenLocation(ref lexer);
                return true;
            }
            if (IsKeyword(ref lexer, "WITH") && previousToken is "(")
            {
                clause = "WITH inside a subquery or derived table";
                location = TokenLocation(ref lexer);
                return true;
            }

            if (lexer.Current.Type == TokenType.Keyword)
            {
                bool cteIdentifier = cteNames?.Contains(CurrentIdentifierText(ref lexer)) == true && IsCommonTableNameToken(ref lexer) &&
                    !(IsKeyword(ref lexer, "RECURSIVE") && previousToken.Equals("WITH", StringComparison.OrdinalIgnoreCase)) &&
                    (inWithDefinitions && scopes.Count == 0 &&
                        (previousToken.Equals("WITH", StringComparison.OrdinalIgnoreCase) ||
                         previousToken.Equals("RECURSIVE", StringComparison.OrdinalIgnoreCase) || previousToken is ",") ||
                     previousToken.Equals("FROM", StringComparison.OrdinalIgnoreCase) ||
                     previousToken.Equals("USING", StringComparison.OrdinalIgnoreCase) &&
                        scopes.Count == 0 && (firstToken.Equals("DELETE", StringComparison.OrdinalIgnoreCase) || firstToken.Equals("MERGE", StringComparison.OrdinalIgnoreCase)) ||
                     previousToken.Equals("JOIN", StringComparison.OrdinalIgnoreCase) ||
                     previousToken.Equals("AS", StringComparison.OrdinalIgnoreCase) ||
                     inFrom && previousToken is "," || previousToken is "." ||
                     TryPeekToken(lexer, out string qualifierDot, out _) && qualifierDot == ".");
                if (TryGetUnsupportedClause(token, out clause) && !Supports(clause) && !cteIdentifier)
                {
                    location = TokenLocation(ref lexer);
                    return true;
                }

            }

            // A comma is a relation separator only in a FROM scope. Parentheses
            // suspend that scope, so a select-list comma before a scalar subquery
            // cannot be mistaken for a derived relation (#1109).
            if (lexer.Current.Type == TokenType.LeftParen)
            {
                // Only LISTAGG needs the call name after the matching close. Retain a
                // flag and charge each increase in stack capacity once, including for
                // tokens the grammar skipped during recovery.
                if (scopes.Count == scopes.Capacity)
                {
                    long growth = scopes.Count == 0 ? 24 + 4 * 2 : 2L * scopes.Count;
                    Charge(growth, lexer.Current.Position, CurrentTokenEnd(ref lexer));
                }
                scopes.Push((inFrom, previousToken.Equals("LISTAGG", StringComparison.OrdinalIgnoreCase) ||
                    previousToken is "\"listagg\""));
                inFrom = false;
            }
            else if (lexer.Current.Type == TokenType.RightParen && scopes.Count > 0)
            {
                (inFrom, closedListagg) = scopes.Pop();
            }
            else if (lexer.Current.Type == TokenType.Keyword)
            {
                if (token.Equals("FROM", StringComparison.OrdinalIgnoreCase) ||
                    token.Equals("USING", StringComparison.OrdinalIgnoreCase) && scopes.Count == 0 && (firstToken.Equals("DELETE", StringComparison.OrdinalIgnoreCase) || firstToken.Equals("MERGE", StringComparison.OrdinalIgnoreCase))) { inFrom = true; }
                else if (token.Equals("WHEN", StringComparison.OrdinalIgnoreCase) ||
                    token.Equals("ON", StringComparison.OrdinalIgnoreCase) && firstToken.Equals("MERGE", StringComparison.OrdinalIgnoreCase) ||
                    token.Equals("WHERE", StringComparison.OrdinalIgnoreCase) ||
                    token.Equals("GROUP", StringComparison.OrdinalIgnoreCase) ||
                    token.Equals("HAVING", StringComparison.OrdinalIgnoreCase) ||
                    token.Equals("ORDER", StringComparison.OrdinalIgnoreCase) ||
                    token.Equals("LIMIT", StringComparison.OrdinalIgnoreCase) ||
                    token.Equals("OFFSET", StringComparison.OrdinalIgnoreCase) ||
                    token.Equals("UNION", StringComparison.OrdinalIgnoreCase) ||
                    token.Equals("INTERSECT", StringComparison.OrdinalIgnoreCase) ||
                    token.Equals("EXCEPT", StringComparison.OrdinalIgnoreCase)) { inFrom = false; }
            }
            previousToken = token;
            previousPosition = lexer.Current.Position;
        }

        if (pendingExecutionClause is not null)
        {
            clause = pendingExecutionClause;
            location = pendingExecutionLocation!;
            return true;
        }

        clause = string.Empty;
        location = null!;
        return false;
    }

    private static Location TokenLocation(ref TokenLexer lexer)
        => Location.Create(1, 1, lexer.Current.Position, CurrentTokenEnd(ref lexer));

    private static bool TryGetUnsupportedClause(ReadOnlySpan<char> token, out string clause)
        => SqlUnsupportedVocabulary.TryGetClause(token, out clause);

    private static bool IsUnsupportedClauseStart(ReadOnlySpan<char> token) =>
        token.Equals(SqlClauses.Cte, StringComparison.OrdinalIgnoreCase) ||
        token.Equals(SqlClauses.All, StringComparison.OrdinalIgnoreCase) ||
        token.Equals(SqlClauses.UniqueConstraint, StringComparison.OrdinalIgnoreCase) ||
        TryGetUnsupportedClause(token, out _);

    private static bool TryPeekToken(TokenLexer lexer, out string token, out int tokenEnd)
    {
        while (lexer.MoveNext())
        {
            if (lexer.Current.Type == TokenType.Comment)
            {
                continue;
            }

            if (lexer.Current.Type == TokenType.Semicolon)
            {
                break;
            }

            token = CurrentText(ref lexer);
            tokenEnd = lexer.Current.Position + lexer.Current.Value.Length;
            return true;
        }

        token = string.Empty;
        tokenEnd = 0;
        return false;
    }

    private void TrackToken(ref TokenLexer lexer)
    {
        ChargeToken(ref lexer);
        if (lexer.Current.Type != TokenType.Eof)
        {
            _lastTokenEnd = lexer.Current.Position + lexer.Current.Value.Length;
        }
        if (lexer.Current.Type == TokenType.Semicolon)
        {
            _sawSemicolon = true;
        }
    }

    private void ConsumeRemaining(ref TokenLexer lexer)
    {
        while (Advance(ref lexer))
        {
            // just consuming tokens to track semicolon and position
        }
    }

    /// <summary>
    /// Strips the surrounding quotes from a string-literal lexeme and unescapes
    /// doubled quotes, yielding the literal's value.
    /// </summary>
    private static string UnquoteStringLiteral(ReadOnlySpan<char> lexeme)
    {
        if (lexeme.Length >= 2 && lexeme[0] == '\'' && lexeme[^1] == '\'')
        {
            return lexeme[1..^1].ToString().Replace("''", "'");
        }

        return lexeme.ToString();
    }

    private sealed class DebugView
    {
        public DebugView(global::Assimalign.Cohesion.Database.Sql.Language.SqlQueryParser value)
        {
            _ = value;
        }
    }
}
