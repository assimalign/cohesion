using System;

using Assimalign.Cohesion.Database.Execution.Internal;

namespace Assimalign.Cohesion.Database.Sql.Language;

using Assimalign.Cohesion.Database.Language;
using Assimalign.Cohesion.Database.Sql.Language.Internal;

public sealed partial class SqlQueryParser
{
    // ── Expression parsing (recursive descent with precedence) ─────────
    //
    //   ParseExpression         → ParseOr
    //   ParseOr                 → ParseAnd (OR ParseAnd)*      one n-ary node per chain
    //   ParseAnd                → ParseNot (AND ParseNot)*     one n-ary node per chain
    //   ParseNot                 → NOT ParseNot | ParseComparison
    //   ParseComparison          → IS (low), comparison, BETWEEN/IN/LIKE/ILIKE/SIMILAR TO (high), nonassociative
    //   ParseGenericOperators    → ParseAddition (generic operator ParseAddition)*
    //   ParseAddition            → ParseMultiplication ((+|-) ParseMultiplication)*
    //   ParseMultiplication     → ParsePower ((*|/|%) ParsePower)*
    //   ParsePower              → ParseCollate (^ ParseCollate)*
    //   ParseUnary              → (-|+) ParseUnary | ~ ParseAddition | ParsePrimary [subscript] (:: type)*
    //                            (prefix ~ has PostgreSQL's generic-operator precedence;
    //                            a + before an uncast numeric literal stays part of the literal)
    //   ParseCollate            → ParseUnary (COLLATE name)*
    //   ParsePrimary            → literal | column_ref | param | function(...)
    //                            | (expr) | (SELECT ...) | CASE | CAST | EXISTS | *
    //                            (a ~ here, as in LIKE ~'x' or DEFAULT ~1, goes to ParseUnary)
    //
    // An operand a node encloses is parsed through ParseOperand, and a node built over an
    // operand parsed before it is checked with Nest (an AND/OR chain also with TryOpenChain):
    // together they bound the tree at the configured nesting limit (SqlQueryParser.Nesting.cs,
    // #1151).

    private SqlExpression ParseExpression(ref TokenLexer lexer)
    {
        if (!_columnDefault) { return ParseOr(ref lexer); }
        // A full expression inside a DEFAULT's grouping parentheses or call
        // arguments retains expression COLLATE; the outer COLLATE belongs to the column.
        _columnDefault = false;
        try { return ParseOr(ref lexer); }
        finally { _columnDefault = true; }
    }

    private SqlExpression ParseOr(ref TokenLexer lexer)
    {
        var first = ParseAnd(ref lexer);
        return !IsAtEnd(ref lexer) && IsKeyword(ref lexer, "OR")
            ? ParseLogicalChain(ref lexer, first, SqlLogicalOperator.Or)
            : first;
    }

    private SqlExpression ParseAnd(ref TokenLexer lexer)
    {
        var first = ParseNot(ref lexer);
        return !IsAtEnd(ref lexer) && IsKeyword(ref lexer, "AND")
            ? ParseLogicalChain(ref lexer, first, SqlLogicalOperator.And)
            : first;
    }

    /// <summary>
    /// Parses the rest of an <c>AND</c> or <c>OR</c> chain into one n-ary node, PostgreSQL's
    /// shape (#1151): the chain is one level of the tree however many terms it has, so a
    /// 10,000-term predicate parses, and every walker iterates its terms instead of recursing
    /// once per term. Binary nodes made such a chain as deep as it was long.
    /// </summary>
    /// <remarks>
    /// A parenthesized chain of the same operator that opens the chain merges into it, so
    /// <c>(a AND b) AND c</c> is the node <c>a AND b AND c</c> builds, exactly as left
    /// associativity read it before; one in a later position, <c>a AND (b AND c)</c>, stays a
    /// nested node. The tree is therefore the one the binary form had, with each run of links
    /// collapsed, and the canonical text the renderer stores for it is unchanged.
    /// <para>
    /// Parsing a chain costs its own terms only. The chain takes over the operand list of the
    /// chain it absorbs rather than copying it, and tracks the deepest operand as it adds each
    /// one, so <c>((X AND t) AND t) ... AND t</c> is linear in its length however many
    /// parentheses wrap <c>X</c>.
    /// </para>
    /// </remarks>
    /// <param name="lexer">The lexer, at the chain's first operator.</param>
    /// <param name="first">The first operand, parsed before the chain was known.</param>
    /// <param name="op">The chain's operator.</param>
    private SqlExpression ParseLogicalChain(ref TokenLexer lexer, SqlExpression first, SqlLogicalOperator op)
    {
        int position = lexer.Current.Position;
        var opening = first is SqlLogicalExpression group && group.Operator == op ? group : null;

        // The deepest operand so far: the first, or the deepest one of the chain it absorbs.
        int operandDepth = opening is null ? first.Depth : opening.Depth - 1;
        if (!TryOpenChain(ref lexer, operandDepth))
        {
            return first;
        }

        var operands = opening?.ExtendOperands() ?? new SqlSyntaxList<SqlExpression>.Builder();
        if (opening is null) { operands.Add(first); }

        string keyword = op == SqlLogicalOperator.And ? "AND" : "OR";
        var rule = op == SqlLogicalOperator.And ? OperandRule.Not : OperandRule.And;
        while (!IsAtEnd(ref lexer) && IsKeyword(ref lexer, keyword))
        {
            Advance(ref lexer);
            var operand = ParseOperand(ref lexer, rule);
            operands.Add(operand);
            operandDepth = Math.Max(operandDepth, operand.Depth);
        }

        return Nest(ref lexer, new SqlLogicalExpression(op, operands.Build(), operandDepth, Location.Create(1, 1, position, position)));
    }

    private SqlExpression ParseNot(ref TokenLexer lexer)
    {
        if (!IsAtEnd(ref lexer) && IsKeyword(ref lexer, "NOT"))
        {
            var pos = lexer.Current.Position;
            Advance(ref lexer);

            // NOT binds below predicates, including those following EXISTS (gram.y:846-853).
            bool startsExists = IsWord(ref lexer, "EXISTS");
            // The compact NOT EXISTS leaf has the same depth as EXISTS. If a following
            // predicate requires a separate NOT node, Nest charges that level afterwards.
            var operand = startsExists ? ParseComparison(ref lexer) : ParseOperand(ref lexer, OperandRule.Not);
            if (startsExists && operand is SqlExistsExpression { IsNegated: false } exists)
            {
                return new SqlExistsExpression(exists.Subquery, true, Location.Create(1, 1, pos, pos));
            }

            return Nest(ref lexer, new SqlUnaryExpression(operand, SqlUnaryOperator.Not,
                Location.Create(1, 1, pos, pos)));
        }

        return ParseComparison(ref lexer);
    }

    // PostgreSQL gram.y:847-853: IS < comparison < BETWEEN/IN/LIKE < ESCAPE.
    // Postfix IS tests may be followed by higher-precedence operators; binary predicates
    // at the same rung are nonassociative, except completed IN forms. Every recursive
    // operand and loop node is bounded.
    private SqlExpression ParseComparison(ref TokenLexer lexer) => ParsePredicates(ref lexer, 1);

    private SqlExpression ParsePredicates(ref TokenLexer lexer, int minimum, bool restricted = false)
    {
        var left = !restricted && IsWord(ref lexer, "NOT") ? ParseNot(ref lexer) : ParseGenericOperators(ref lexer);
        int previous = 0;
        while (!IsAtEnd(ref lexer))
        {
            if (IsLikeOperatorAlias(lexer))
            {
                RejectTildeOperator(ref lexer, afterPredicate: true);
                continue;
            }
            int pos = lexer.Current.Position;
            if (IsWord(ref lexer, "ISNULL") || IsWord(ref lexer, "NOTNULL"))
            {
                RequireSkippedConstruct(pos, CurrentTokenEnd(ref lexer), CurrentText(ref lexer).ToUpperInvariant());
                Advance(ref lexer);
                continue;
            }
            if (IsWord(ref lexer, "IS"))
            {
                if (minimum > 1) { break; }
                if (restricted)
                {
                    var next = lexer;
                    while (next.MoveNext() && next.Current.Type == TokenType.Comment) { }
                    if (IsWord(ref next, "NOT")) { while (next.MoveNext() && next.Current.Type == TokenType.Comment) { } }
                    if (!IsWord(ref next, "DISTINCT")) { break; }
                }
                if (previous == 1) { AddSyntaxDiagnostic(ref lexer, ErrorMessages.SqlQueryParserParsePredicatesVoid); SkipQueryRemainder(ref lexer); break; }
                Advance(ref lexer);
                bool negated = IsWord(ref lexer, "NOT");
                if (negated) { Advance(ref lexer); }
                if (IsWord(ref lexer, "NULL"))
                {
                    Advance(ref lexer);
                    left = Nest(ref lexer, new SqlIsNullExpression(left, negated, Location.Create(1, 1, pos, pos)));
                    previous = 0;
                    continue;
                }
                if (IsWord(ref lexer, "TRUE") || IsWord(ref lexer, "FALSE") || IsWord(ref lexer, "UNKNOWN"))
                {
                    var truth = IsWord(ref lexer, "TRUE") ? SqlTruthValue.True :
                        IsWord(ref lexer, "FALSE") ? SqlTruthValue.False : SqlTruthValue.Unknown;
                    Advance(ref lexer);
                    left = Nest(ref lexer, new SqlBooleanTestExpression(left, truth, negated, Location.Create(1, 1, pos, pos)));
                    previous = 0;
                    continue;
                }
                if (IsWord(ref lexer, "DISTINCT"))
                {
                    Advance(ref lexer);
                    ExpectKeyword(ref lexer, "FROM", "FROM after IS [NOT] DISTINCT");
                    var right = ParseOperand(ref lexer, restricted ? OperandRule.RestrictedComparison : OperandRule.ComparisonOperand);
                    left = Nest(ref lexer, new SqlDistinctExpression(left, right, negated, Location.Create(1, 1, pos, pos)));
                    previous = 1;
                    continue;
                }
                if (IsWord(ref lexer, "JSON"))
                {
                    int jsonEnd = CurrentTokenEnd(ref lexer);
                    Advance(ref lexer);
                    var kind = SqlJsonKind.Value;
                    if (IsWord(ref lexer, "VALUE")) { jsonEnd = CurrentTokenEnd(ref lexer); Advance(ref lexer); }
                    else if (IsWord(ref lexer, "ARRAY")) { kind = SqlJsonKind.Array; jsonEnd = CurrentTokenEnd(ref lexer); Advance(ref lexer); }
                    else if (IsWord(ref lexer, "OBJECT")) { kind = SqlJsonKind.Object; jsonEnd = CurrentTokenEnd(ref lexer); Advance(ref lexer); }
                    else if (IsWord(ref lexer, "SCALAR")) { kind = SqlJsonKind.Scalar; jsonEnd = CurrentTokenEnd(ref lexer); Advance(ref lexer); }
                    bool withUniqueKeys = false;
                    if ((IsWord(ref lexer, "WITH") || IsWord(ref lexer, "WITHOUT")) && NextWord(lexer, "UNIQUE"))
                    {
                        withUniqueKeys = IsWord(ref lexer, "WITH");
                        Advance(ref lexer);
                        Advance(ref lexer); // UNIQUE
                        if (IsWord(ref lexer, "KEYS")) { Advance(ref lexer); }
                        jsonEnd = _lastTokenEnd;
                    }
                    left = Nest(ref lexer, new SqlIsJsonExpression(left, kind, negated, withUniqueKeys, Location.Create(1, 1, pos, jsonEnd)));
                    previous = 1;
                    continue;
                }
                if (IsWord(ref lexer, "OF") || IsWord(ref lexer, "NORMALIZED"))
                {
                    RejectPredicateOperator(ref lexer, pos, "IS " + (negated ? "NOT " : "") + CurrentText(ref lexer).ToUpperInvariant());
                    break;
                }
                AddExpectedDiagnostic(ref lexer, "NULL, TRUE, FALSE, UNKNOWN, JSON or DISTINCT FROM after IS [NOT]");
                break;
            }

            if (lexer.Current.Type == TokenType.ColonColon)
            {
                left = ParsePostfixCasts(ref lexer, left);
                previous = 0;
                continue;
            }

            // A completed postfix form has no right operand to absorb a following
            // tighter operator (NULL IS NULL || 'x', or a IN (1) + 1). Resume that
            // operator over the completed left node, as PostgreSQL's a_expr does.
            if (IsPower(lexer))
            {
                left = ParsePowerOperand(ref lexer, left);
                previous = 0;
                continue;
            }
            int operatorWidth = lexer.Current.Value.Length;
            bool generic = TryGetGenericOperator(lexer, out var genericOperator, out int extraTokens);
            var arithmetic = generic ? ((SqlBinaryOperator?)genericOperator, OperandRule.Addition) : lexer.Current.Type switch
            {
                TokenType.Concat => ((SqlBinaryOperator?)SqlBinaryOperator.DoublePipe, OperandRule.Addition),
                TokenType.Plus => (SqlBinaryOperator.Add, OperandRule.Multiplication),
                TokenType.Minus => (SqlBinaryOperator.Subtract, OperandRule.Multiplication),
                TokenType.Asterisk => (SqlBinaryOperator.Multiply, OperandRule.Power),
                TokenType.Slash => (SqlBinaryOperator.Divide, OperandRule.Power),
                TokenType.Percent => (SqlBinaryOperator.Modulo, OperandRule.Power),
                _ => ((SqlBinaryOperator?)null, OperandRule.Unary),
            };
            if (arithmetic.Item1 is { } arithmeticOperator)
            {
                AdvanceBinaryOperator(ref lexer, arithmeticOperator, extraTokens);
                var right = ParseOperand(ref lexer, arithmetic.Item2);
                int end = generic && (IsRegexOperator(arithmeticOperator) || arithmeticOperator is
                    SqlBinaryOperator.Contains or SqlBinaryOperator.ContainedBy or SqlBinaryOperator.JsonExists
                    or SqlBinaryOperator.JsonExistsAny or SqlBinaryOperator.JsonExistsAll or SqlBinaryOperator.DoubleAmpersand
                    or SqlBinaryOperator.TextMatch or SqlBinaryOperator.QueryPhrase)
                    ? pos + operatorWidth + (arithmeticOperator == SqlBinaryOperator.QueryPhrase ? 2 : extraTokens) : pos;
                left = Nest(ref lexer, new SqlBinaryExpression(left, arithmeticOperator, right, Location.Create(1, 1, pos, end)));
                previous = 0;
                continue;
            }
            if (!_columnDefault && IsWord(ref lexer, "COLLATE"))
            {
                Advance(ref lexer);
                string name = ParseCollationName(ref lexer);
                left = Nest(ref lexer, new SqlCollateExpression(left, name, Location.Create(1, 1, pos, _lastTokenEnd)));
                previous = 0;
                continue;
            }

            var op = GetComparisonOperator(ref lexer);
            if (op.HasValue)
            {
                if (minimum > 2) { break; }
                if (previous == 2) { AddSyntaxDiagnostic(ref lexer, ErrorMessages.SqlQueryParserParsePredicatesVoid2); SkipQueryRemainder(ref lexer); break; }
                Advance(ref lexer);
                if ((IsWord(ref lexer, "ANY") || IsWord(ref lexer, "SOME") || IsWord(ref lexer, "ALL")) &&
                    TryPeekToken(lexer, out string quantifierNext, out _) && quantifierNext == "(")
                {
                    left = ParseQuantifiedComparison(ref lexer, left, op.Value, pos);
                    previous = 0; // A parenthesized quantifier is complete, like IN (query).
                }
                else
                {
                    var right = ParseOperand(ref lexer, restricted ? OperandRule.RestrictedPredicate : OperandRule.PredicateOperand);
                    left = Nest(ref lexer, new SqlBinaryExpression(left, op.Value, right, Location.Create(1, 1, pos, pos)));
                    previous = 2;
                }
                continue;
            }

            bool notBefore = IsWord(ref lexer, "NOT");
            bool predicate = notBefore || IsWord(ref lexer, "BETWEEN") || IsWord(ref lexer, "IN") ||
                IsWord(ref lexer, "LIKE") || IsWord(ref lexer, "ILIKE") || IsWord(ref lexer, "SIMILAR");
            if (restricted || !predicate || minimum > 3) { break; }
            if (previous == 3) { AddSyntaxDiagnostic(ref lexer, ErrorMessages.SqlQueryParserParsePredicatesVoid3); SkipQueryRemainder(ref lexer); break; }
            if (notBefore) { Advance(ref lexer); }
            if (IsWord(ref lexer, "BETWEEN"))
            {
                Advance(ref lexer);
                bool symmetric = IsWord(ref lexer, "SYMMETRIC");
                if (symmetric) { Advance(ref lexer); }
                var low = ParseOperand(ref lexer, OperandRule.Restricted);
                ExpectKeyword(ref lexer, "AND", "AND between the BETWEEN bounds");
                var high = ParseOperand(ref lexer, OperandRule.PatternOperand);
                var location = Location.Create(1, 1, pos, pos);
                var forward = new SqlBetweenExpression(left, low, high, notBefore, location);
                // PostgreSQL combines both orientations with OR. Negation
                // distributes over them as two NOT BETWEEN predicates with AND.
                left = Nest(ref lexer, symmetric
                    ? new SqlLogicalExpression(notBefore ? SqlLogicalOperator.And : SqlLogicalOperator.Or,
                        [forward, new SqlBetweenExpression(left, high, low, notBefore, location)], forward.Depth, location)
                    : forward);
            }
            else if (IsWord(ref lexer, "IN"))
            {
                left = ParseInPredicate(ref lexer, left, notBefore);
                // Both list and subquery rules are complete after the closing parenthesis
                // (gram.y:15632-15668), so their result can feed another predicate.
                previous = left is SqlInExpression ? 0 : 3;
                continue;
            }
            else if (IsWord(ref lexer, "LIKE") || IsWord(ref lexer, "ILIKE") || IsWord(ref lexer, "SIMILAR"))
            {
                bool ignoreCase = IsWord(ref lexer, "ILIKE");
                bool similar = IsWord(ref lexer, "SIMILAR");
                Advance(ref lexer);
                int operatorEnd = pos;
                if (similar)
                {
                    if (!IsWord(ref lexer, "TO")) { AddSyntaxDiagnostic(ref lexer, ErrorMessages.SimilarToExpected); break; }
                    operatorEnd = CurrentTokenEnd(ref lexer);
                    Advance(ref lexer);
                }
                var pattern = ParseOperand(ref lexer, OperandRule.PatternOperand);
                SqlExpression? escape = null;
                if (IsWord(ref lexer, "ESCAPE"))
                {
                    Advance(ref lexer);
                    escape = ParseOperand(ref lexer, OperandRule.PatternOperand);
                }
                left = Nest(ref lexer, new SqlLikeExpression(left, pattern, notBefore, Location.Create(1, 1, pos, operatorEnd), escape, ignoreCase, similar));
            }
            else
            {
                if (notBefore && IsWord(ref lexer, "NULL"))
                {
                    AddSyntaxDiagnostic(ref lexer, ErrorMessages.SqlQueryParserParsePredicatesVoid4);
                    Advance(ref lexer);
                }
                else { AddExpectedDiagnostic(ref lexer, "BETWEEN, IN, LIKE or ILIKE after NOT"); }
                break;
            }
            previous = 3;
        }
        return left;
    }

    private void RejectPredicateOperator(ref TokenLexer lexer, int start, string form)
    {
        RequireSkippedConstruct(start, CurrentTokenEnd(ref lexer), form);
        bool of = IsWord(ref lexer, "OF");
        Advance(ref lexer);
        if (of && lexer.Current.Type == TokenType.LeftParen) { SkipParenthesized(ref lexer); }
    }

    private SqlExpression ParseInPredicate(ref TokenLexer lexer, SqlExpression left, bool notBefore)
    {
        var pos = lexer.Current.Position;
        Advance(ref lexer);
        if (!IsAtEnd(ref lexer) && lexer.Current.Type == TokenType.LeftParen)
        {
            Advance(ref lexer);

            // Check if it's a subquery: IN (SELECT ...)
            if (!IsAtEnd(ref lexer) && StartsQuery(lexer, expression: true))
            {
                var subquery = ParseSubquery(ref lexer);
                Expect(ref lexer, TokenType.RightParen, _errorInSubqueryClosingParenthesisExpected);

                return Nest(ref lexer, new SqlInExpression(left, null, subquery, notBefore, Location.Create(1, 1, pos, pos)));
            }

            // Value list
            var values = new SqlSyntaxList<SqlExpression>.Builder();
            if (!IsAtEnd(ref lexer) && lexer.Current.Type != TokenType.RightParen)
            {
                while (true)
                {
                    ChargeListEntry(ref lexer, values.Count);
                    values.Add(ParseOperand(ref lexer, OperandRule.Expression));
                    if (lexer.Current.Type != TokenType.Comma) { break; }
                    Advance(ref lexer);
                }
            }
            Expect(ref lexer, TokenType.RightParen, _errorInListClosingParenthesisExpected);

            return Nest(ref lexer, new SqlInExpression(left, values.Build(), null, notBefore, Location.Create(1, 1, pos, pos)));
        }

        AddExpectedDiagnostic(ref lexer, "'(' after IN");
        return Nest(ref lexer, new SqlInExpression(left, [], null, notBefore, Location.Create(1, 1, pos, pos)));
    }

    private SqlExpression ParseQuantifiedComparison(ref TokenLexer lexer, SqlExpression operand,
        SqlBinaryOperator comparison, int position)
    {
        var quantifier = IsWord(ref lexer, "ALL") ? SqlComparisonQuantifier.All :
            IsWord(ref lexer, "SOME") ? SqlComparisonQuantifier.Some : SqlComparisonQuantifier.Any;
        Advance(ref lexer);
        Expect(ref lexer, TokenType.LeftParen, "'(' after comparison quantifier");
        if (IsAtEnd(ref lexer) || !StartsQuery(lexer))
        {
            var array = ParseOperand(ref lexer, OperandRule.Expression);
            Expect(ref lexer, TokenType.RightParen, ErrorMessages.ArrayComparisonClosingExpected);
            return Nest(ref lexer, new SqlQuantifiedArrayComparisonExpression(operand, comparison, quantifier, array,
                Location.Create(1, 1, position, _lastTokenEnd)));
        }
        var query = ParseSubquery(ref lexer);
        Expect(ref lexer, TokenType.RightParen, _errorSubqueryClosingParenthesisExpected);
        return Nest(ref lexer, new SqlQuantifiedComparisonExpression(operand, comparison, quantifier, query,
            Location.Create(1, 1, position, _lastTokenEnd)));
    }

    private static SqlBinaryOperator? GetComparisonOperator(ref TokenLexer lexer)
    {
        return lexer.Current.Type switch
        {
            TokenType.Equals => SqlBinaryOperator.Equal,
            TokenType.NotEquals => SqlBinaryOperator.NotEqual,
            TokenType.LessThan => SqlBinaryOperator.LessThan,
            TokenType.GreaterThan => SqlBinaryOperator.GreaterThan,
            TokenType.LessEqual => SqlBinaryOperator.LessOrEqual,
            TokenType.GreaterEqual => SqlBinaryOperator.GreaterOrEqual,
            _ => null,
        };
    }

    private SqlExpression ParseGenericOperators(ref TokenLexer lexer)
    {
        var left = ParseAddition(ref lexer);
        while (!IsAtEnd(ref lexer) && TryGetGenericOperator(lexer, out var op, out int extraTokens))
        {
            int pos = lexer.Current.Position;
            int end = op == SqlBinaryOperator.DoublePipe ? pos : CurrentTokenEnd(ref lexer) + (op == SqlBinaryOperator.QueryPhrase ? 2 : extraTokens);
            AdvanceBinaryOperator(ref lexer, op, extraTokens);
            var right = ParseOperand(ref lexer, OperandRule.Addition);
            left = Nest(ref lexer, new SqlBinaryExpression(left, op, right, Location.Create(1, 1, pos, end)));
        }
        return left;
    }

    private void AdvanceBinaryOperator(ref TokenLexer lexer, SqlBinaryOperator op, int extraTokens)
    {
        if (op is SqlBinaryOperator.JsonExists or SqlBinaryOperator.JsonExistsAny or SqlBinaryOperator.JsonExistsAll)
        {
            // Hash buckets and entries for positions checked by the lexical scan.
            Charge(_jsonExistenceOperatorPositions is null ? 176 : 32, lexer.Current.Position, CurrentTokenEnd(ref lexer));
            (_jsonExistenceOperatorPositions ??= []).Add(lexer.Current.Position);
        }
        Advance(ref lexer);
        for (int i = 0; i < extraTokens; i++) { Advance(ref lexer); }
    }

    // Combine adjacent punctuation in the SQL parser. Each extra token is
    // one character except for the two-character arrow in <->.
    private bool TryGetGenericOperator(TokenLexer lexer, out SqlBinaryOperator op, out int extraTokens)
    {
        extraTokens = 0;
        switch (lexer.Current.Type)
        {
            case TokenType.RightArrow:
                int arrowEnd = lexer.Current.Position + 2;
                bool textAccess = lexer.MoveNext() && lexer.Current.Type == TokenType.GreaterThan && lexer.Current.Position == arrowEnd;
                extraTokens = textAccess ? 1 : 0;
                op = textAccess ? SqlBinaryOperator.JsonTextAccess : SqlBinaryOperator.JsonAccess;
                return true;
            case TokenType.Bang or TokenType.Tilde:
                int length = TildeOperatorLength(lexer, out bool like, out bool negated, out bool insensitive);
                if (length == 0 || like) { break; }
                extraTokens = length - 1;
                op = (negated, insensitive) switch
                {
                    (true, true) => SqlBinaryOperator.RegexNotMatchInsensitive,
                    (true, false) => SqlBinaryOperator.RegexNotMatch,
                    (false, true) => SqlBinaryOperator.RegexMatchInsensitive,
                    _ => SqlBinaryOperator.RegexMatch,
                };
                return true;
            case TokenType.Concat: op = SqlBinaryOperator.DoublePipe; return true;
            case TokenType.Parameter when lexer.Current.Value.SequenceEqual("@@"):
                op = SqlBinaryOperator.TextMatch;
                return true;
            case TokenType.Ampersand:
                int ampersandEnd = lexer.Current.Position + 1;
                bool doubleAmpersand = lexer.MoveNext() && lexer.Current.Type == TokenType.Ampersand
                    && lexer.Current.Position == ampersandEnd;
                extraTokens = doubleAmpersand ? 1 : 0;
                op = doubleAmpersand ? SqlBinaryOperator.DoubleAmpersand : SqlBinaryOperator.BitwiseAnd;
                return true;
            case TokenType.Pipe: op = SqlBinaryOperator.BitwiseOr; return true;
            case TokenType.Unrecognized when lexer.Current.Value.SequenceEqual("#"):
                op = SqlBinaryOperator.BitwiseXor; return true;
            case TokenType.Unrecognized when lexer.Current.Value.SequenceEqual("?"):
                op = SqlBinaryOperator.JsonExists;
                int questionEnd = lexer.Current.Position + 1;
                if (!lexer.MoveNext()) { return false; }
                if (lexer.Current.Position == questionEnd)
                {
                    // Preserve the refusal of numbered question-mark placeholders.
                    if (lexer.Current.Type is TokenType.Integer or TokenType.Float && char.IsAsciiDigit(lexer.Current.Value[0]))
                    { return false; }
                    if (lexer.Current.Type is TokenType.Pipe or TokenType.Ampersand)
                    {
                        op = lexer.Current.Type == TokenType.Pipe ? SqlBinaryOperator.JsonExistsAny : SqlBinaryOperator.JsonExistsAll;
                        extraTokens = 1;
                        return AdvancePastComments(ref lexer) && CanStartOperand(ref lexer);
                    }
                }
                if (lexer.Current.Type == TokenType.Comment && !AdvancePastComments(ref lexer)) { return false; }
                // A stray question mark immediately before a clause or terminator retains its lexical diagnostic.
                return CanStartOperand(ref lexer);
            case TokenType.Parameter when lexer.Current.Value.SequenceEqual("@"):
                int atEnd = lexer.Current.Position + 1;
                if (lexer.MoveNext() && lexer.Current.Position == atEnd && lexer.Current.Type == TokenType.GreaterThan)
                {
                    op = SqlBinaryOperator.Contains;
                    extraTokens = 1;
                    return true;
                }
                break;
            case TokenType.LessThan or TokenType.GreaterThan:
                var type = lexer.Current.Type;
                int end = lexer.Current.Position + 1;
                if (lexer.MoveNext() && lexer.Current.Position == end)
                {
                    if (type == TokenType.LessThan && lexer.Current.Type == TokenType.RightArrow)
                    {
                        op = SqlBinaryOperator.QueryPhrase;
                        extraTokens = 1;
                        return true;
                    }
                    if (lexer.Current.Type == type)
                    {
                        op = type == TokenType.LessThan ? SqlBinaryOperator.ShiftLeft : SqlBinaryOperator.ShiftRight;
                        extraTokens = 1;
                        return true;
                    }
                    // A named parameter remains a whole token, so a<@p still compares a to @p.
                    if (type == TokenType.LessThan && lexer.Current.Type == TokenType.Parameter && lexer.Current.Value.SequenceEqual("@"))
                    {
                        op = SqlBinaryOperator.ContainedBy;
                        extraTokens = 1;
                        return true;
                    }
                }
                break;
        }
        op = default;
        return false;
    }

    private SqlExpression ParseAddition(ref TokenLexer lexer)
    {
        var left = ParseMultiplication(ref lexer);

        while (!IsAtEnd(ref lexer))
        {
            SqlBinaryOperator op;
            if (lexer.Current.Type == TokenType.Plus)
            {
                op = SqlBinaryOperator.Add;
            }
            else if (lexer.Current.Type == TokenType.Minus)
            {
                op = SqlBinaryOperator.Subtract;
            }
            else if (IsLikeOperatorAlias(lexer))
            {
                RejectTildeOperator(ref lexer, afterPredicate: false);
                continue;
            }
            else
            {
                break;
            }

            var pos = lexer.Current.Position;
            Advance(ref lexer);
            var right = ParseOperand(ref lexer, OperandRule.Multiplication);
            left = Nest(ref lexer, new SqlBinaryExpression(left, op, right, Location.Create(1, 1, pos, pos)));
        }

        return left;
    }

    private SqlExpression ParseMultiplication(ref TokenLexer lexer)
    {
        var left = ParsePower(ref lexer);

        while (!IsAtEnd(ref lexer))
        {
            SqlBinaryOperator op;
            if (lexer.Current.Type == TokenType.Asterisk)
            {
                op = SqlBinaryOperator.Multiply;
            }
            else if (lexer.Current.Type == TokenType.Slash)
            {
                op = SqlBinaryOperator.Divide;
            }
            else if (lexer.Current.Type == TokenType.Percent)
            {
                op = SqlBinaryOperator.Modulo;
            }
            else
            {
                break;
            }

            var pos = lexer.Current.Position;
            Advance(ref lexer);
            var right = ParseOperand(ref lexer, OperandRule.Power);
            left = Nest(ref lexer, new SqlBinaryExpression(left, op, right, Location.Create(1, 1, pos, pos)));
        }

        return left;
    }

    private static bool IsPower(TokenLexer lexer) =>
        lexer.Current.Type == TokenType.Unrecognized && lexer.Current.Value.SequenceEqual("^");

    private SqlExpression ParsePower(ref TokenLexer lexer)
    {
        var left = ParseCollate(ref lexer);
        while (IsPower(lexer)) { left = ParsePowerOperand(ref lexer, left); }
        return left;
    }

    private SqlExpression ParsePowerOperand(ref TokenLexer lexer, SqlExpression left)
    {
        int position = lexer.Current.Position;
        Advance(ref lexer);
        var right = ParseOperand(ref lexer, OperandRule.Collate);
        return Nest(ref lexer, new SqlFunctionCallExpression("POWER", [left, right],
            Location.Create(1, 1, position, position + 1)));
    }

    // The operand of a sign is itself a unary expression, so - -1 is 1 and + -a is -a, as in
    // ISO SQL.
    private SqlExpression ParseUnary(ref TokenLexer lexer)
    {
        if (lexer.Current.Type == TokenType.Bang)
        {
            var lookahead = lexer;
            int start = lexer.Current.Position;
            if (lookahead.MoveNext() && lookahead.Current.Type == TokenType.Bang && lookahead.Current.Position == start + 1)
            {
                Advance(ref lexer);
                Advance(ref lexer);
                var operand = ParseOperand(ref lexer, OperandRule.Addition);
                return Nest(ref lexer, new SqlUnaryExpression(operand, SqlUnaryOperator.QueryNot, Location.Create(1, 1, start, start + 2)));
            }
        }

        // Only the single ~ is a prefix operator. Compound spellings retain one
        // diagnostic over the entire operator. Adjacent ~~ never becomes two NOTs.
        if (TildeOperatorLength(lexer, out _, out _, out _) > 1)
        {
            int pos = lexer.Current.Position;
            RejectTildeOperator(ref lexer, afterPredicate: false, prefix: true);
            return new SqlLiteralExpression("NULL", SqlLiteralType.Null, Location.Create(1, 1, pos, pos));
        }

        if (!IsAtEnd(ref lexer) && lexer.Current.Type == TokenType.Minus)
        {
            var pos = lexer.Current.Position;
            Advance(ref lexer);
            var operand = ParseOperand(ref lexer, OperandRule.Unary);
            return new SqlUnaryExpression(operand, SqlUnaryOperator.Negate,
                Location.Create(1, 1, pos, pos));
        }

        // ISO unary plus. Directly before a numeric literal the sign stays part of the
        // literal (ParsePrimary folds it), so ORDER BY +1 remains the ordinal 1; on any
        // other operand it is an operator. +a and +(1 + 2) used to be parse errors because
        // the AST had no unary plus (#1068).
        if (!IsAtEnd(ref lexer) && lexer.Current.Type == TokenType.Plus && !IsSignedNumericLiteral(lexer))
        {
            var pos = lexer.Current.Position;
            Advance(ref lexer);
            var operand = ParseOperand(ref lexer, OperandRule.Unary);
            return new SqlUnaryExpression(operand, SqlUnaryOperator.Plus,
                Location.Create(1, 1, pos, pos));
        }

        // PostgreSQL gram.y:904,15368-15371: prefix ~ has the same precedence as
        // generic binary operators, below addition; ~1 + 2 means ~(1 + 2).
        if (!IsAtEnd(ref lexer) && lexer.Current.Type == TokenType.Tilde)
        {
            var pos = lexer.Current.Position;
            Advance(ref lexer);
            var operand = ParseOperand(ref lexer, OperandRule.Addition);
            return Nest(ref lexer, new SqlUnaryExpression(operand, SqlUnaryOperator.BitwiseNot,
                Location.Create(1, 1, pos, pos + 1)));
        }

        bool grouped = lexer.Current.Type == TokenType.LeftParen;
        var primary = ParsePrimary(ref lexer);
        if (grouped || primary is SqlColumnReferenceExpression or SqlParameterExpression)
        { primary = ParseArraySubscripts(ref lexer, primary); }
        return ParsePostfixCasts(ref lexer, primary);
    }

    /// <summary>
    /// Whether the current <c>+</c> precedes a numeric literal without a postfix cast, comments aside. Such a
    /// sign is part of the literal rather than a unary plus, which keeps <c>ORDER BY +1</c> an
    /// ordinal and gives <c>+1</c> the same tree as <c>1</c>.
    /// </summary>
    private static bool IsSignedNumericLiteral(TokenLexer lexer)
    {
        if (lexer.Current.Type != TokenType.Plus || !AdvancePastComments(ref lexer) ||
            lexer.Current.Type is not (TokenType.Integer or TokenType.Float)) { return false; }
        if (!AdvancePastComments(ref lexer)) { return true; }
        // TYPECAST binds above either sign (PostgreSQL gram.y:904-914). Preserve
        // the old literal alias everywhere else, particularly ORDER BY +1.
        if (lexer.Current.Type == TokenType.ColonColon) { return false; }
        return lexer.Current.Type != TokenType.Colon || !AdvancePastComments(ref lexer) ||
            lexer.Current.Type != TokenType.Colon || !AdvancePastComments(ref lexer) || !IsWord(ref lexer, "REGCLASS");
    }

    private static bool IsRegexOperator(SqlBinaryOperator op) =>
        op is SqlBinaryOperator.RegexMatch or SqlBinaryOperator.RegexMatchInsensitive
            or SqlBinaryOperator.RegexNotMatch or SqlBinaryOperator.RegexNotMatchInsensitive;

    private bool IsLikeOperatorAlias(TokenLexer lexer) =>
        TildeOperatorLength(lexer, out bool like, out _, out _) > 0 && like;

    // The shared lexer already returns each character of [!]~[~][*] separately.
    // Inspect the original span so whitespace and comments cannot join operators.
    private int TildeOperatorLength(TokenLexer lexer, out bool like, out bool negated, out bool insensitive)
    {
        negated = lexer.Current.Type == TokenType.Bang;
        like = false;
        insensitive = false;
        if (!negated && lexer.Current.Type != TokenType.Tilde) { return 0; }

        var text = _sourceText.AsSpan(lexer.Current.Position);
        int index = negated ? 1 : 0;
        if (index == text.Length || text[index] != '~') { return 0; }
        index++;
        like = index < text.Length && text[index] == '~';
        if (like) { index++; }
        insensitive = index < text.Length && text[index] == '*';
        return insensitive ? index + 1 : index;
    }

    private void RejectTildeOperator(ref TokenLexer lexer, bool afterPredicate, bool prefix = false)
    {
        int start = lexer.Current.Position;
        int length = TildeOperatorLength(lexer, out _, out _, out _);
        int end = start + length;
        for (int i = 0; i < length; i++) { Advance(ref lexer); }

        string spelling = _sourceText.Substring(start, end - start);
        string meaning = spelling.Contains("~~", StringComparison.Ordinal) ? "LIKE match" : "regular-expression match";
        AddUnsupportedSurfaceDiagnostic(start, end, prefix
            ? string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.DeferredOperator, spelling + " (" + meaning + ")")
            : string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.SqlQueryParserRejectInfixTildeVoid, spelling, meaning));
        if (CanStartOperand(ref lexer))
        {
            ParseOperand(ref lexer, afterPredicate ? OperandRule.Addition : OperandRule.Multiplication);
        }
    }

    private SqlExpression ParseArray(ref TokenLexer lexer, int start)
    {
        Advance(ref lexer);
        Advance(ref lexer);
        var elements = new SqlSyntaxList<SqlExpression>.Builder();
        if (lexer.Current.Type != TokenType.RightBracket)
        {
            while (!NestingExceeded)
            {
                ChargeListEntry(ref lexer, elements.Count);
                elements.Add(ParseOperand(ref lexer, OperandRule.Expression));
                if (lexer.Current.Type != TokenType.Comma) { break; }
                Advance(ref lexer);
            }
        }
        Expect(ref lexer, TokenType.RightBracket, ErrorMessages.ArrayClosingExpected);
        return new SqlArrayExpression(elements.Build(), Location.Create(1, 1, start, _lastTokenEnd));
    }

    private SqlExpression ParsePrimary(ref TokenLexer lexer)
    {
        var pos = lexer.Current.Position;

        // Whatever the primary is, it sits one level below the nodes that enclose it; the nodes
        // inside it (a call's arguments, a CASE's branches) record themselves as they are entered.
        EnterLeaf();

        if (IsAtEnd(ref lexer))
        {
            return MissingExpression(ref lexer, pos);
        }

        if (IsWord(ref lexer, "ARRAY"))
        {
            var lookahead = lexer;
            AdvancePastComments(ref lookahead);
            if (lookahead.Current.Type == TokenType.LeftBracket) { return ParseArray(ref lexer, pos); }
            if (lookahead.Current.Type == TokenType.LeftParen && AdvancePastComments(ref lookahead) &&
                (StartsQuery(lookahead, queryExpected: true) || IsKeyword(ref lookahead, "VALUES")))
            {
                Advance(ref lexer);
                Advance(ref lexer);
                var query = ParseSubquery(ref lexer, scalar: true, array: true);
                Expect(ref lexer, TokenType.RightParen, _errorSubqueryClosingParenthesisExpected);
                var location = Location.Create(1, 1, pos, _lastTokenEnd);
                if (_subqueryDepth == 0 && _declarationExpression is DeclarationExpressionKind.IndexPredicate or DeclarationExpressionKind.Function)
                {
                    // A single row-local projection is exactly a singleton
                    // constructor. Its operands still undergo all the usual
                    // column, volatility and dependency checks on persisted SQL.
                    if (query is SqlSelectExpression
                        {
                            Columns: [{ Expression: var item }], From.Count: 0, Where: null, GroupBy.Count: 0,
                            Having: null, OrderBy.Count: 0, Limit: null, Offset: null, IsDistinct: false,
                            Windows.Count: 0, Locking: null,
                        })
                    { return new SqlArrayExpression([item], location); }
                    if (_declarationExpression == DeclarationExpressionKind.Function)
                    { _declarationExpression = DeclarationExpressionKind.FunctionQuery; }
                }
                return new SqlSubqueryExpression(query, location, isArray: true);
            }
        }

        if (IsWord(ref lexer, "NEXT") && StartsNextValue(lexer)) { return ParseNextValue(ref lexer, pos); }

        // Whole VALUES items and SET values are handled by ParseDefaultableValue. A bare
        // DEFAULT is never a scalar, including when a column has that quoted name
        // (PostgreSQL src/backend/parser/parse_expr.c:310-316). Dotted field names are
        // consumed inside ParseColumnRefOrFunction, where keywords remain valid labels.
        if (IsKeyword(ref lexer, "DEFAULT"))
        {
            int end = pos + lexer.Current.Value.Length;
            AddSyntaxDiagnostic(ref lexer, ErrorMessages.SqlQueryParserParsePrimaryVoid);
            Advance(ref lexer);
            return new SqlLiteralExpression("NULL", SqlLiteralType.Null, Location.Create(1, 1, pos, end));
        }

        // Preserve a signed numeric token as a literal. ORDER BY binding must
        // distinguish +1 from a larger constant expression such as +1 + 1.
        if (lexer.Current.Type == TokenType.Plus)
        {
            if (IsSignedNumericLiteral(lexer))
            {
                Advance(ref lexer);
                bool integer = lexer.Current.Type == TokenType.Integer;
                string value = integer ? CurrentIntegerText(ref lexer) : CurrentText(ref lexer);
                var type = integer ? SqlLiteralType.Integer : SqlLiteralType.Float;
                int end = lexer.Current.Position + lexer.Current.Value.Length;
                Advance(ref lexer);
                return new SqlLiteralExpression(value, type, Location.Create(1, 1, pos, end));
            }
        }

        // Star (wildcard)
        if (lexer.Current.Type == TokenType.Asterisk)
        {
            Advance(ref lexer);
            return new SqlStarExpression(Location.Create(1, 1, pos, pos + 1));
        }

        // String literal: the AST carries the VALUE (quotes stripped, doubled
        // quotes unescaped), not the raw lexeme — executors and planners consume
        // it directly.
        if (lexer.Current.Type == TokenType.String)
        {
            string value = CurrentStringValue(ref lexer);
            int end = CurrentTokenEnd(ref lexer);
            Advance(ref lexer);
            return new SqlLiteralExpression(value, SqlLiteralType.String, Location.Create(1, 1, pos, end));
        }

        if (TryParseTypedLiteral(ref lexer, out var typedLiteral)) { return typedLiteral!; }

        // Integer literal
        if (lexer.Current.Type == TokenType.Integer)
        {
            string text = CurrentIntegerText(ref lexer);
            Advance(ref lexer);
            return new SqlLiteralExpression(text, SqlLiteralType.Integer,
                Location.Create(1, 1, pos, pos + text.Length));
        }

        // Float literal
        if (lexer.Current.Type == TokenType.Float)
        {
            var text = CurrentText(ref lexer);
            Advance(ref lexer);
            return new SqlLiteralExpression(text, SqlLiteralType.Float,
                Location.Create(1, 1, pos, pos + text.Length));
        }

        if (lexer.Current.Type == TokenType.Unrecognized && lexer.Current.Value.SequenceEqual("?"))
        {
            // Lexical preflight owns stray '?'; an operand replaces that generic diagnostic.
            if (HasErrorAt(pos))
            {
                // Avoid a captured predicate on every primary expression.
                for (int i = _parseDiagnostics.Count - 1; i >= 0; i--)
                {
                    if (_parseDiagnostics[i].Start == pos && _parseDiagnostics[i].Code == "CS00003")
                    { _parseDiagnostics.RemoveAt(i); }
                }
                _checkedDiagnostics = 0;
            }
            Charge(128, pos, pos + 1);
            _parseDiagnostics.Add(QueryDiagnostics.UnsupportedParameterForm("CS00003", Location.Create(1, 1, pos, pos + 1)));
            Advance(ref lexer);
            return new SqlLiteralExpression("NULL", SqlLiteralType.Null, Location.Create(1, 1, pos, pos + 1));
        }
        if (lexer.Current.Type == TokenType.Colon)
        {
            int end = pos + 1;
            Advance(ref lexer);
            if (lexer.Current.Position == end && lexer.Current.Type is TokenType.Identifier or TokenType.Keyword or TokenType.Function)
            {
                end += lexer.Current.Value.Length;
                Advance(ref lexer);
            }
            Charge(128, pos, end);
            _parseDiagnostics.Add(QueryDiagnostics.UnsupportedParameterForm("CS00003", Location.Create(1, 1, pos, end)));
            return new SqlLiteralExpression("NULL", SqlLiteralType.Null, Location.Create(1, 1, pos, end));
        }

        // Parameter
        if (lexer.Current.Type == TokenType.Parameter)
        {
            var name = CurrentText(ref lexer);
            if (!ParameterBindings.IsValidReference(name))
            {
                AddSyntaxDiagnostic(ref lexer, ErrorMessages.SqlQueryParserParsePrimaryVoid2);
            }
            Advance(ref lexer);
            return new SqlParameterExpression(name, Location.Create(1, 1, pos, pos + name.Length));
        }

        // NULL literal
        if (IsKeyword(ref lexer, "NULL"))
        {
            Advance(ref lexer);
            return new SqlLiteralExpression("NULL", SqlLiteralType.Null,
                Location.Create(1, 1, pos, pos + 4));
        }

        // Boolean literals
        if (IsKeyword(ref lexer, "TRUE"))
        {
            Advance(ref lexer);
            return new SqlLiteralExpression("TRUE", SqlLiteralType.Boolean,
                Location.Create(1, 1, pos, pos + 4));
        }

        if (IsKeyword(ref lexer, "FALSE"))
        {
            Advance(ref lexer);
            return new SqlLiteralExpression("FALSE", SqlLiteralType.Boolean,
                Location.Create(1, 1, pos, pos + 5));
        }

        // EXISTS (subquery)
        if (IsKeyword(ref lexer, "EXISTS"))
        {
            return ParseExists(ref lexer, isNegated: false, pos);
        }

        // CASE expression
        if (IsKeyword(ref lexer, "CASE"))
        {
            return ParseCase(ref lexer);
        }

        // CAST expression
        if (IsKeywordOrFunction(ref lexer, "CAST"))
        {
            return ParseCast(ref lexer);
        }

        // Parenthesized expression or subquery
        if (lexer.Current.Type == TokenType.LeftParen)
        {
            Advance(ref lexer);

            // Subquery: (SELECT ...). Its parentheses are its syntax, not grouping: the
            // subquery is a node, which ParseSubquery counts as a level of the tree.
            if (!IsAtEnd(ref lexer) && StartsQuery(lexer, expression: true))
            {
                var subSelect = ParseSubquery(ref lexer, scalar: true);
                Expect(ref lexer, TokenType.RightParen, _errorSubqueryClosingParenthesisExpected);

                return new SqlSubqueryExpression(subSelect, Location.Create(1, 1, pos, pos));
            }

            // Parenthesized expression: a level of recursion, though not of the tree.
            if (!TryEnterParenthesis(ref lexer, pos))
            {
                return NestingPlaceholder(pos);
            }

            var inner = ParseExpression(ref lexer);
            _parenthesisDepth--;
            Expect(ref lexer, TokenType.RightParen, "')'");

            return inner;
        }

        // Function call or column reference
        if (lexer.Current.Type == TokenType.Function)
        {
            return ParseColumnRefOrFunction(ref lexer);
        }

        // Identifier: could be column_ref (possibly dotted) or function call
        if (lexer.Current.Type == TokenType.Identifier ||
            lexer.Current.Type == TokenType.Keyword ||
            lexer.Current.Type == TokenType.QuotedIdentifier)
        {
            return ParseColumnRefOrFunction(ref lexer);
        }

        // Rules that take a primary directly, such as the LIKE pattern or a column DEFAULT,
        // reported ~ as a missing expression instead of naming the operator (#1101).
        if (lexer.Current.Type == TokenType.Tilde)
        {
            return ParseUnary(ref lexer);
        }

        return MissingExpression(ref lexer, pos);
    }

    /// <summary>
    /// Reports a token that cannot start an expression — a ';', ')', the end of the
    /// text, or ':' in an unsupported <c>:name</c> parameter — and returns a NULL
    /// placeholder so parsing stays total. The token is left in place: callers resume at
    /// it and the statement-level leftover check (#1068) finds it already reported.
    /// Silently consuming it here once turned <c>WHERE id = :id</c> into
    /// <c>WHERE id = NULL</c> and <c>SET a = :a</c> into an unconditional NULL write.
    /// </summary>
    private SqlLiteralExpression MissingExpression(ref TokenLexer lexer, int position)
    {
        if (!HasErrorAt(position))
        {
            AddSyntaxDiagnostic(ref lexer, IsAtEnd(ref lexer)
                ? ErrorMessages.SqlQueryParserMissingExpressionVoid
                : string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.SqlQueryParserMissingExpressionVoid2, DescribeToken(ref lexer)));
        }

        return new SqlLiteralExpression("NULL", SqlLiteralType.Null,
            Location.Create(1, 1, position, position));
    }

    private SqlExpression ParseColumnRefOrFunction(ref TokenLexer lexer, bool qualifiedStar = false)
    {
        var pos = lexer.Current.Position;
        bool quoted = lexer.Current.Type == TokenType.QuotedIdentifier;
        int firstEnd = CurrentTokenEnd(ref lexer);
        string first = CurrentIdentifierText(ref lexer);
        Advance(ref lexer);

        // Niladic datetime names are value functions, never unquoted column references.
        if (!quoted && SqlUnsupportedVocabulary.IsNiladicFunction(first))
        {
            return ParseNiladic(ref lexer, first, pos);
        }

        // Check for function call: identifier(
        if (!IsAtEnd(ref lexer) && lexer.Current.Type == TokenType.LeftParen)
        {
            return ParseFunctionCallArgs(ref lexer, first, pos, quoted);
        }

        // Check for dotted reference: a.b or a.b.c
        if (!IsAtEnd(ref lexer) && lexer.Current.Type == TokenType.Dot)
        {
            Advance(ref lexer); // consume dot
            if (lexer.Current.Type == TokenType.Asterisk)
            {
                return ParseQualifiedStar(ref lexer, pos, first, null, qualifiedStar);
            }
            if (!IsAtEnd(ref lexer) && IsIdentifierOrKeyword(ref lexer))
            {
                string second = CurrentIdentifierText(ref lexer);
                int end = CurrentTokenEnd(ref lexer);
                Advance(ref lexer);

                // Check for a.b.c
                if (!IsAtEnd(ref lexer) && lexer.Current.Type == TokenType.Dot)
                {
                    Advance(ref lexer);
                    if (lexer.Current.Type == TokenType.Asterisk)
                    {
                        return ParseQualifiedStar(ref lexer, pos, second, first, qualifiedStar);
                    }
                    if (!IsAtEnd(ref lexer) && IsIdentifierOrKeyword(ref lexer))
                    {
                        string third = CurrentIdentifierText(ref lexer);
                        end = CurrentTokenEnd(ref lexer);
                        Advance(ref lexer);
                        return new SqlColumnReferenceExpression(third, second, first,
                            Location.Create(1, 1, pos, end));
                    }
                }

                // a.b — could be table.column or schema.table (interpret as table.column)
                return new SqlColumnReferenceExpression(second, first, null,
                    Location.Create(1, 1, pos, end));
            }
        }

        // Simple identifier
        return new SqlColumnReferenceExpression(first, null, null,
            Location.Create(1, 1, pos, firstEnd));
    }

    private SqlQualifiedStarExpression ParseQualifiedStar(ref TokenLexer lexer, int start,
        string table, string? schema, bool projection)
    {
        int end = lexer.Current.Position + 1;
        if (!projection)
        {
            AddUnsupportedSurfaceDiagnostic(start, end, ErrorMessages.QualifiedStarContext);
        }
        else { EnterLeaf(); }
        Advance(ref lexer);
        if (projection && !IsAtEnd(ref lexer) && !IsStatementBoundaryKeyword(ref lexer) &&
            lexer.Current.Type is not (TokenType.Comma or TokenType.RightParen or TokenType.Semicolon) &&
            (!IsIdentifierOrKeyword(ref lexer) || IsKeyword(ref lexer, "IS") || IsKeyword(ref lexer, "IN") ||
                IsKeyword(ref lexer, "NOT") || IsKeyword(ref lexer, "BETWEEN") || IsKeyword(ref lexer, "LIKE") ||
                IsKeyword(ref lexer, "ILIKE") || IsKeyword(ref lexer, "COLLATE") || IsKeyword(ref lexer, "AND") ||
                IsKeyword(ref lexer, "OR") || IsKeyword(ref lexer, "ISNULL") || IsKeyword(ref lexer, "NOTNULL") ||
                IsKeyword(ref lexer, "SIMILAR")))
        {
            AddUnsupportedSurfaceDiagnostic(start, end, ErrorMessages.QualifiedStarContext);
        }
        return new SqlQualifiedStarExpression(table, schema, Location.Create(1, 1, start, end));
    }

    private static bool StartsQualifiedStar(TokenLexer lexer)
    {
        if (!IsIdentifierOrKeyword(ref lexer)) { return false; }
        for (int part = 0; part < 2; part++)
        {
            if (!AdvancePastComments(ref lexer) || lexer.Current.Type != TokenType.Dot ||
                !AdvancePastComments(ref lexer)) { return false; }
            if (lexer.Current.Type == TokenType.Asterisk) { return true; }
            if (!IsIdentifierOrKeyword(ref lexer)) { return false; }
        }
        return false;
    }

    private SqlExpression ParseFunctionCall(ref TokenLexer lexer)
    {
        var pos = lexer.Current.Position;
        string name = CurrentText(ref lexer);
        Advance(ref lexer);

        if (!IsAtEnd(ref lexer) && lexer.Current.Type == TokenType.LeftParen)
        {
            return ParseFunctionCallArgs(ref lexer, name, pos);
        }

        if (SqlUnsupportedVocabulary.IsNiladicFunction(name)) { return ParseNiladic(ref lexer, name, pos); }

        // If no parens, treat as column reference
        return new SqlColumnReferenceExpression(name, null, null,
            Location.Create(1, 1, pos, pos + name.Length));
    }

    private SqlExpression ParseFunctionCallArgs(ref TokenLexer lexer, string name, int pos, bool quoted = false)
    {
        bool canBeBuiltIn = !quoted || name == name.ToLowerInvariant();
        if (canBeBuiltIn)
        {
            string upper = name.ToUpperInvariant();
            if (!quoted && upper == "JSON_TABLE" && HasJsonTableColumns(lexer))
            {
                AddSyntaxDiagnostic(pos, pos + name.Length, ErrorMessages.JsonTableSource, "CS01094");
                SkipParenthesized(ref lexer);
                return new SqlLiteralExpression("NULL", SqlLiteralType.Null, Location.Create(1, 1, pos, _lastTokenEnd));
            }
            if (!quoted && upper is "JSON_VALUE" or "JSON_QUERY" or "JSON_EXISTS")
            { return ParseJsonFunction(ref lexer, upper, pos); }
            if (!quoted && upper is "JSON_OBJECT" or "JSON_ARRAY" or "JSON_OBJECTAGG" or "JSON_ARRAYAGG")
            { return ParseJsonConstructor(ref lexer, upper, pos); }
            if (SqlUnsupportedVocabulary.IsNiladicFunction(name)) { return ParseNiladic(ref lexer, name, pos); }
            if (upper is "SUBSTRING" or "TRIM" or "POSITION" or "EXTRACT")
            {
                return ParseCallFilter(ref lexer, (SqlFunctionCallExpression)ParseStandardForm(ref lexer, upper, pos));
            }
        }
        // PostgreSQL scan.l:773-783 preserves quoted case; namespace.c:1237 looks up that spelling.
        // The vocabulary stores uppercase display names; quoted built-ins use lowercase lookup names.
        if (canBeBuiltIn && SqlUnsupportedVocabulary.IsFunction(name))
        {
            // A deferred capability diagnostic takes precedence over an unsupported window
            // function's generic refusal, as the earlier preflight scan did.
            if (SqlUnsupportedVocabulary.IsWindowFunction(name))
            {
                Charge(_windowFunctionDiagnostics is null ? 72 : 8, pos, pos + name.Length);
                (_windowFunctionDiagnostics ??= []).Add(_parseDiagnostics.Count);
            }
            AddUnsupportedSurfaceDiagnostic(pos, pos + name.Length + (quoted ? 2 : 0),
                string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.QueryParserParseFunctionCallArgsVoid, name.ToUpperInvariant()));
            SkipParenthesized(ref lexer);
            SkipCallExtensions(ref lexer);
            return new SqlLiteralExpression("NULL", SqlLiteralType.Null, Location.Create(1, 1, pos, pos + name.Length));
        }
        // The identifier charge covers a column reference. A call retains
        // another 24 bytes even with empty argument and ordering lists.
        Charge(24, lexer.Current.Position, CurrentTokenEnd(ref lexer));
        Advance(ref lexer); // consume (

        var args = new SqlSyntaxList<SqlExpression>.Builder();

        // PostgreSQL gram.y func_application: the catalog, not syntax, decides whether
        // a name is an aggregate. ALL/DISTINCT require arguments and never accept *.
        var quantifier = SqlSetQuantifier.Default;
        if (IsKeyword(ref lexer, "DISTINCT") || IsKeyword(ref lexer, "ALL"))
        {
            quantifier = IsKeyword(ref lexer, "DISTINCT") ? SqlSetQuantifier.Distinct : SqlSetQuantifier.All;
            Advance(ref lexer);
            if (lexer.Current.Type is TokenType.Asterisk or TokenType.RightParen || IsKeyword(ref lexer, "ORDER"))
            {
                AddExpectedDiagnostic(ref lexer, "an argument after the set quantifier (not *)");
            }
        }

        if (!IsAtEnd(ref lexer) && lexer.Current.Type != TokenType.RightParen)
        {
            if (lexer.Current.Type == TokenType.Asterisk)
            {
                args.Add(ParseStarArgument(ref lexer));
            }
            else
            {
                while (true)
                {
                    ChargeListEntry(ref lexer, args.Count);
                    args.Add(ParseOperand(ref lexer, OperandRule.Expression));
                    if (lexer.Current.Type != TokenType.Comma) { break; }
                    Advance(ref lexer);
                }
            }
        }

        var ordering = new SqlSyntaxList<SqlOrderByColumn>.Builder();
        if (IsKeyword(ref lexer, "ORDER"))
        {
            if (args.Count == 1 && args[0] is SqlStarExpression) { AddExpectedDiagnostic(ref lexer, "')' after *"); }
            ParseAggregateOrdering(ref lexer, ref ordering);
        }
        bool listagg = (!quoted || name == "listagg") && name.Equals("LISTAGG", StringComparison.OrdinalIgnoreCase);
        if (listagg && IsKeyword(ref lexer, "ON") && TryPeekToken(lexer, out string overflow, out int overflowEnd) &&
            overflow.Equals("OVERFLOW", StringComparison.OrdinalIgnoreCase))
        {
            RequireSkippedConstruct(lexer.Current.Position, overflowEnd, "ON OVERFLOW");
            SkipQueryRemainder(ref lexer);
        }
        int callEnd = CurrentTokenEnd(ref lexer);
        if (lexer.Current.Type == TokenType.RightParen) { Advance(ref lexer); }
        else { AddExpectedDiagnostic(ref lexer, string.Format(System.Globalization.CultureInfo.CurrentCulture, _errorFunctionArgumentsClosingExpected, name)); }
        if (listagg)
        {
            if (IsWord(ref lexer, "WITHIN")) { Advance(ref lexer); }
            else { AddExpectedDiagnostic(ref lexer, "WITHIN GROUP after LISTAGG"); }
            ExpectKeyword(ref lexer, "GROUP", "GROUP after WITHIN");
            Expect(ref lexer, TokenType.LeftParen, _errorWithinGroupOpeningExpected);
            if (ordering.Count > 0) { AddExpectedDiagnostic(ref lexer, "only WITHIN GROUP ordering for LISTAGG"); }
            ParseAggregateOrdering(ref lexer, ref ordering);
            callEnd = CurrentTokenEnd(ref lexer);
            Expect(ref lexer, TokenType.RightParen, _errorWithinGroupClosingExpected);
        }
        var call = ParseCallFilter(ref lexer, new SqlFunctionCallExpression(name, args.Build(), Location.Create(1, 1, pos, callEnd), quantifier, ordering.Build(), listagg));
        var nullTreatment = SqlWindowNullTreatment.Default;
        while (IsWindowValueModifier(lexer, name))
        {
            int modifierStart = lexer.Current.Position;
            string form = CurrentText(ref lexer).ToUpperInvariant();
            Advance(ref lexer);
            form += " " + CurrentText(ref lexer).ToUpperInvariant();
            int modifierEnd = CurrentTokenEnd(ref lexer);
            Advance(ref lexer);
            if (form is "IGNORE NULLS" or "RESPECT NULLS")
            {
                RequireSkippedConstruct(modifierStart, modifierEnd, SqlClauses.WindowNullTreatment);
                if (nullTreatment != SqlWindowNullTreatment.Default) { AddExpectedDiagnostic(ref lexer, "one NULL treatment clause"); }
                nullTreatment = form == "IGNORE NULLS" ? SqlWindowNullTreatment.Ignore : SqlWindowNullTreatment.Respect;
            }
            else { RequireSkippedConstruct(modifierStart, modifierEnd, form); }
        }
        if (IsKeyword(ref lexer, "OVER")) { return ParseOver(ref lexer, call, nullTreatment); }
        SkipCallExtensions(ref lexer);
        return call;
    }

    private SqlFunctionCallExpression ParseCallFilter(ref TokenLexer lexer, SqlFunctionCallExpression call)
    {
        if (!IsWord(ref lexer, "FILTER") || !TryPeekToken(lexer, out string next, out _) || next != "(") { return call; }
        Advance(ref lexer);
        Expect(ref lexer, TokenType.LeftParen, "'(' after FILTER");
        ExpectKeyword(ref lexer, "WHERE", "WHERE in FILTER");
        var filter = ParseOperand(ref lexer, OperandRule.Expression);
        int end = CurrentTokenEnd(ref lexer);
        Expect(ref lexer, TokenType.RightParen, "')' after FILTER condition");
        return call.WithFilter(filter, Location.Create(1, 1, call.Location?.Start ?? 0, end));
    }

    private void ParseAggregateOrdering(ref TokenLexer lexer, ref SqlSyntaxList<SqlOrderByColumn>.Builder ordering)
    {
        ExpectKeyword(ref lexer, "ORDER", "ORDER BY for the aggregate input");
        ExpectKeyword(ref lexer, "BY", "BY after ORDER");
        do
        {
            // A key is an operand of the call, just as an argument is (#1151).
            ordering.Add(ParseOrderByColumn(ref lexer, ordering.Count, aggregateInput: true));
            if (lexer.Current.Type != TokenType.Comma) { break; }
            Advance(ref lexer);
        } while (!IsAtEnd(ref lexer));
    }

    /// <summary>
    /// Parses the <c>*</c> of <c>COUNT(*)</c>. It is the call's operand, a level below the call
    /// like any other argument, so it enters that level the same way: a call at the deepest level
    /// the limit allows has no room for it (#1151). The star used to be added without the check,
    /// so <c>COUNT(*)</c> at that level built a tree one level deeper than the limit.
    /// </summary>
    private SqlExpression ParseStarArgument(ref TokenLexer lexer)
    {
        int position = lexer.Current.Position;
        if (!TryEnterOperand(ref lexer))
        {
            return NestingPlaceholder(position);
        }

        EnterLeaf();
        var star = new SqlStarExpression(Location.Create(1, 1, position, position + 1));
        Advance(ref lexer);
        _expressionDepth--;
        return star;
    }

    /// <summary>
    /// Skips unsupported <c>WITHIN GROUP (...)</c> after a call, reporting it once.
    /// <c>WITHIN</c> used to become the column alias and <c>GROUP (ORDER BY ...)</c> a malformed
    /// GROUP BY, so the construct also reported two CS00003 diagnostics (#1101).
    /// </summary>
    private void SkipCallExtensions(ref TokenLexer lexer)
    {
        while (true)
        {
            int start = lexer.Current.Position;
            if (IsWord(ref lexer, "WITHIN") && TryPeekToken(lexer, out string group, out int groupEnd) &&
                group.Equals("GROUP", StringComparison.OrdinalIgnoreCase))
            {
                RequireSkippedConstruct(start, groupEnd, "WITHIN GROUP");
                Advance(ref lexer);
                Advance(ref lexer);
            }
            else
            {
                return;
            }

            if (lexer.Current.Type == TokenType.LeftParen)
            {
                SkipParenthesized(ref lexer);
            }
        }
    }

    private SqlExpression ParseCase(ref TokenLexer lexer)
    {
        var pos = lexer.Current.Position;
        Advance(ref lexer); // consume CASE

        // Simple CASE: CASE expr WHEN ... or Searched CASE: CASE WHEN ...
        SqlExpression? input = null;
        if (!IsAtEnd(ref lexer) && !IsKeyword(ref lexer, "WHEN"))
        {
            input = ParseOperand(ref lexer, OperandRule.Expression);
        }

        var whenClauses = new SqlSyntaxList<SqlWhenClause>.Builder();
        if (!IsKeyword(ref lexer, "WHEN"))
        {
            AddExpectedDiagnostic(ref lexer, "WHEN in the CASE expression");
        }

        while (!IsAtEnd(ref lexer) && IsKeyword(ref lexer, "WHEN"))
        {
            Advance(ref lexer); // consume WHEN
            var condition = ParseOperand(ref lexer, OperandRule.Expression);
            ExpectKeyword(ref lexer, "THEN", "THEN after the WHEN condition");

            var result = ParseOperand(ref lexer, OperandRule.Expression);
            whenClauses.Add(new SqlWhenClause(condition, result));
        }

        SqlExpression? elseResult = null;
        if (!IsAtEnd(ref lexer) && IsKeyword(ref lexer, "ELSE"))
        {
            Advance(ref lexer);
            elseResult = ParseOperand(ref lexer, OperandRule.Expression);
        }

        ExpectKeyword(ref lexer, "END", "END to close the CASE expression");

        return new SqlCaseExpression(input, whenClauses.Build(), elseResult,
            Location.Create(1, 1, pos, pos));
    }

    private SqlExpression ParseExists(ref TokenLexer lexer, bool isNegated, int pos)
    {
        Advance(ref lexer); // consume EXISTS

        SqlQueryBodyExpression? subquery = null;
        if (Expect(ref lexer, TokenType.LeftParen, _errorExistsOpeningExpected))
        {
            if (StartsQuery(lexer, queryExpected: true))
            {
                subquery = ParseSubquery(ref lexer);
            }
            else
            {
                AddExpectedDiagnostic(ref lexer, "a SELECT subquery after EXISTS (");
            }

            Expect(ref lexer, TokenType.RightParen, _errorExistsClosingExpected);
        }

        subquery ??= new SqlSelectExpression(
            [], [],
            null, [], null, [],
            null, null, false, null, null);

        return new SqlExistsExpression(subquery, isNegated, Location.Create(1, 1, pos, pos));
    }
}
