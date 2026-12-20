using System;

using Assimalign.Cohesion.Database.Language;
using Assimalign.Cohesion.Database.Sql.Language.Internal;

namespace Assimalign.Cohesion.Database.Sql.Language;

public sealed partial class SqlQueryParser
{
    private bool StartsQuery(TokenLexer lexer, bool queryExpected = false, bool expression = false)
    {
        int depth = _parenthesisDepth;
        int wrappers = 0;
        while (lexer.Current.Type == TokenType.LeftParen)
        {
            // Bound lookahead without changing the enclosing grammar's parenthesis count.
            // Its guarded parser owns the depth diagnostic once classification stops.
            if (++depth > _nestingLimit) { return queryExpected; }
            wrappers++;
            if (!AdvancePastComments(ref lexer)) { return false; }
        }
        // In scalar and IN expressions, let the query grammar diagnose a disallowed
        // VALUES operand. Falling back to the expression grammar would parse it as a call.
        bool values = (_allowValuesQuery || expression) && IsKeyword(ref lexer, "VALUES");
        if (!values && !IsKeyword(ref lexer, "SELECT") && !IsKeyword(ref lexer, "WITH")) { return false; }
        if (queryExpected || wrappers == 0) { return true; }

        // PostgreSQL gram.y:15645,15899,15916: grouped subqueries also serve as
        // value operands. Check each leading wrapper at its matching close.
        int nesting = wrappers;
        int remaining = wrappers;
        while (AdvancePastComments(ref lexer))
        {
            if (lexer.Current.Type == TokenType.LeftParen) { nesting++; }
            else if (lexer.Current.Type == TokenType.RightParen && --nesting < remaining)
            {
                remaining--;
                var next = lexer;
                if (!AdvancePastComments(ref next)) { return true; }
                bool continuation = next.Current.Type is TokenType.RightParen or TokenType.Semicolon ||
                    IsKeyword(ref next, "UNION") || IsKeyword(ref next, "INTERSECT") || IsKeyword(ref next, "EXCEPT") ||
                    IsKeyword(ref next, "ORDER") || IsKeyword(ref next, "LIMIT") || IsKeyword(ref next, "OFFSET") || IsKeyword(ref next, "FETCH") ||
                    TryReadSelectLockingStrength(next, out _);
                if (!continuation) { return false; }
                if (remaining == 0) { return true; }
            }
        }
        return true;
    }

    private SqlQueryBodyExpression ParseQueryExpression(ref TokenLexer lexer, bool topLevel = false, bool copySource = false)
    {
        var query = ParseSetLevel(ref lexer, intersect: false, topLevel, copySource);
        ParseQueryTail(ref lexer, query, topLevel);
        return query;
    }

    // PostgreSQL src/backend/parser/gram.y:845-846: INTERSECT binds tighter;
    // UNION and EXCEPT share a left-associative rung.
    private SqlQueryBodyExpression ParseSetLevel(ref TokenLexer lexer, bool intersect, bool topLevel, bool copySource)
    {
        var left = intersect ? ParseQueryOperand(ref lexer, topLevel, copySource) : ParseSetLevel(ref lexer, intersect: true, topLevel, copySource);
        while (intersect ? IsKeyword(ref lexer, "INTERSECT") : IsKeyword(ref lexer, "UNION") || IsKeyword(ref lexer, "EXCEPT"))
        {
            var operation = IsKeyword(ref lexer, "UNION") ? SqlSetOperator.Union
                : IsKeyword(ref lexer, "EXCEPT") ? SqlSetOperator.Except : SqlSetOperator.Intersect;
            int start = left.Location?.Start ?? lexer.Current.Position;
            int operatorStart = lexer.Current.Position;
            int operatorEnd = CurrentTokenEnd(ref lexer);
            Advance(ref lexer);
            bool isAll = IsKeyword(ref lexer, "ALL");
            if (isAll || IsKeyword(ref lexer, "DISTINCT")) { Advance(ref lexer); }
            if (IsWord(ref lexer, "CORRESPONDING"))
            {
                RequireSkippedConstruct(lexer.Current.Position, CurrentTokenEnd(ref lexer), "CORRESPONDING");
                SkipQueryRemainder(ref lexer);
                return left;
            }
            if (!TryOpenChain(ref lexer, left.ExpressionDepth) || !TryEnterOperand(ref lexer)) { return left; }
            SqlQueryBodyExpression right;
            try { right = intersect ? ParseQueryOperand(ref lexer, topLevel, copySource) : ParseSetLevel(ref lexer, intersect: true, topLevel, copySource); }
            finally { _expressionDepth--; }
            // Parentheses can enclose the top-level query or a set operand. The
            // operation becomes known only after the left operand's tail.
            if (left is SqlSelectExpression { Locking: not null } || right is SqlSelectExpression { Locking: not null })
            {
                AddSyntaxDiagnostic(operatorStart, operatorEnd, ErrorMessages.SetOperationLock, "CS01081");
            }
            left = new SqlSetOperationExpression(left, right, operation, isAll, Location.Create(1, 1, start, _lastTokenEnd));
            if (_expressionDepth + left.ExpressionDepth > _nestingLimit)
            {
                RejectNesting(ref lexer, start, _lastTokenEnd, ExpressionTooDeepMessage);
                return left;
            }
            Deepen(_expressionDepth + left.ExpressionDepth);
        }
        return left;
    }

    private SqlQueryBodyExpression ParseQueryOperand(ref TokenLexer lexer, bool topLevel, bool copySource)
    {
        if (IsKeyword(ref lexer, "SELECT")) { return ParseSelect(ref lexer, copySource); }
        if (_allowValuesQuery && IsKeyword(ref lexer, "VALUES"))
        {
            // Use the same column resolution and row scan as SELECT * FROM (VALUES ...).
            int start = lexer.Current.Position;
            // A star with no source span marks an aliased join group for LATERAL binding and rendering.
            var star = new SqlStarExpression(Location.Create(1, 1, start, CurrentTokenEnd(ref lexer)));
            var values = new SqlValuesReference(ParseValuesRows(ref lexer), false, null, []);
            return new SqlSelectExpression([new SqlSelectColumn(star, null)],
                [new SqlFromItem(values, [])], null, [], null, [], null, null, false, null,
                Location.Create(1, 1, start, _lastTokenEnd));
        }
        if (IsKeyword(ref lexer, "WITH"))
        {
            RequireSkippedConstruct(lexer.Current.Position, CurrentTokenEnd(ref lexer), "WITH inside a subquery or derived table");
            SkipQueryRemainder(ref lexer);
            return EmptyWithQuery();
        }
        if (lexer.Current.Type == TokenType.LeftParen)
        {
            int start = lexer.Current.Position;
            Advance(ref lexer);
            if (!TryEnterParenthesis(ref lexer, start)) { return EmptyWithQuery(); }
            try
            {
                var query = ParseQueryExpression(ref lexer, topLevel);
                Expect(ref lexer, TokenType.RightParen, _errorQueryOperandClosingExpected);
                return query;
            }
            finally { _parenthesisDepth--; }
        }
        AddSyntaxDiagnostic(ref lexer, ErrorMessages.SqlQueryParserParseQueryOperandVoid);
        return EmptyWithQuery();
    }

    private void ParseQueryTail(ref TokenLexer lexer, SqlQueryBodyExpression query, bool topLevel)
    {
        SqlExpression? limit = query.Limit;
        SqlLimitSyntaxKind? limitSyntaxKind = query.LimitSyntaxKind;

        // ORDER BY
        var orderBy = new SqlSyntaxList<SqlOrderByColumn>.Builder();
        if (query.OrderBy.Count > 0 && IsKeyword(ref lexer, "ORDER"))
        {
            AddSyntaxDiagnostic(ref lexer, ErrorMessages.SqlQueryParserParseQueryTailVoid);
        }
        if (!IsAtEnd(ref lexer) && IsKeyword(ref lexer, "ORDER"))
        {
            Advance(ref lexer);
            ExpectKeyword(ref lexer, "BY", "BY after ORDER");

            bool locateDistinctOnKey = query is SqlSelectExpression { DistinctOn.Count: > 0 };
            orderBy.Add(ParseOrderByColumn(ref lexer, orderBy.Count, locateDistinctOnKey: locateDistinctOnKey));
            while (!IsAtEnd(ref lexer) && lexer.Current.Type == TokenType.Comma)
            {
                Advance(ref lexer);
                orderBy.Add(ParseOrderByColumn(ref lexer, orderBy.Count, locateDistinctOnKey: locateDistinctOnKey));
            }
        }

        // PostgreSQL permits either limit/offset order; rendering uses ISO OFFSET ... FETCH.
        SqlExpression? offset = query.Offset;
        while (IsKeyword(ref lexer, "LIMIT") || IsKeyword(ref lexer, "OFFSET") || IsKeyword(ref lexer, "FETCH"))
        {
            string clause = CurrentText(ref lexer).ToUpperInvariant();
            int start = lexer.Current.Position;
            int end = start + lexer.Current.Value.Length;
            if (clause == "OFFSET" ? offset is not null || limitSyntaxKind == SqlLimitSyntaxKind.Top : limit is not null)
            {
                AddSyntaxDiagnostic(start, end, ErrorMessages.SqlQueryParserParseQueryTailVoid2);
            }
            Advance(ref lexer);
            if (clause == "OFFSET")
            {
                offset = ParsePaginationExpression(ref lexer, SubqueryContext.Offset);
                if (IsKeyword(ref lexer, "ROW") || IsKeyword(ref lexer, "ROWS")) { Advance(ref lexer); }
            }
            else if (clause == "LIMIT")
            {
                limit = ParsePaginationExpression(ref lexer, SubqueryContext.Limit);
                limitSyntaxKind = SqlLimitSyntaxKind.Limit;
            }
            else
            {
                if (IsWord(ref lexer, "FIRST") || IsKeyword(ref lexer, "NEXT")) { Advance(ref lexer); }
                else { AddSyntaxDiagnostic(ref lexer, ErrorMessages.SqlQueryParserParseQueryTailVoid3); }
                limit = IsKeyword(ref lexer, "ROW") || IsKeyword(ref lexer, "ROWS")
                    ? new SqlLiteralExpression("1", SqlLiteralType.Integer, Location.Create(1, 1, start, end))
                    : ParseFetchCount(ref lexer);
                limitSyntaxKind = SqlLimitSyntaxKind.Fetch;
                RejectPagingSuffix(ref lexer, "FETCH");
                if (IsKeyword(ref lexer, "ROW") || IsKeyword(ref lexer, "ROWS")) { Advance(ref lexer); }
                else { AddSyntaxDiagnostic(ref lexer, ErrorMessages.SqlQueryParserParseQueryTailVoid4); }
                if (!RejectPagingSuffix(ref lexer, "FETCH"))
                {
                    ExpectKeyword(ref lexer, "ONLY", "ONLY after FETCH ... ROW or ROWS");
                }
            }
        }

        if (orderBy.Count > 0) { query.SetOrderBy(orderBy.Build()); }
        query.Limit = limit;
        query.LimitSyntaxKind = limitSyntaxKind;
        if (offset is not null) { query.Offset = offset; }
        query.IncludeTailDepth();

        // PostgreSQL gram.y:13119-13176,13803-13840: row locking is a SELECT
        // tail, not a token pair anywhere in an expression or qualified name.
        if (TryReadSelectLockingStrength(lexer, out int lockingEnd))
        {
            ParseLockingClause(ref lexer, query, topLevel, lockingEnd);
        }
    }

    private static bool TryReadSelectLockingStrength(TokenLexer lexer, out int end)
    {
        end = 0;
        if (!IsWord(ref lexer, "FOR") || !AdvancePastComments(ref lexer)) { return false; }
        if (IsWord(ref lexer, "NO"))
        {
            if (!AdvancePastComments(ref lexer) || !IsWord(ref lexer, "KEY") ||
                !AdvancePastComments(ref lexer) || !IsKeyword(ref lexer, "UPDATE")) { return false; }
        }
        else if (IsWord(ref lexer, "KEY"))
        {
            if (!AdvancePastComments(ref lexer) || !IsWord(ref lexer, "SHARE")) { return false; }
        }
        else if (!IsKeyword(ref lexer, "UPDATE") && !IsWord(ref lexer, "SHARE")) { return false; }
        end = CurrentTokenEnd(ref lexer);
        return true;
    }
}
