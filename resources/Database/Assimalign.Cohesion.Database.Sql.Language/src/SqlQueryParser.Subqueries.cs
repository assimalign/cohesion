using System;
using System.Collections.Generic;

namespace Assimalign.Cohesion.Database.Sql.Language;

using Assimalign.Cohesion.Database.Language;

public sealed partial class SqlQueryParser
{
    private const int maximumSubqueryDepth = 32;
    private const string updateValueSubqueryClause = "SUBQUERY in UPDATE";
    private const string insertValueSubqueryClause = "SUBQUERY in INSERT VALUES; use INSERT ... SELECT";
    private int _subqueryDepth;
    private enum SubqueryContext : byte { Any, InsertValue, UpdateValue, Limit, Offset, Fetch, Top }
    private SubqueryContext _subqueryContext;
    private bool _insideRefusedCountSubquery;
    private List<(int Start, int End)>? _acceptedScalarQueries;

    private void SkipQueryRemainder(ref TokenLexer lexer)
    {
        int depth = 0;
        while (!IsAtEnd(ref lexer) && lexer.Current.Type != TokenType.Semicolon)
        {
            if (lexer.Current.Type == TokenType.RightParen && depth == 0) { break; }
            if (lexer.Current.Type == TokenType.LeftParen) { depth++; }
            else if (lexer.Current.Type == TokenType.RightParen) { depth--; }
            Advance(ref lexer);
        }
    }

    private SqlQueryBodyExpression ParseSubquery(ref TokenLexer lexer, bool scalar = false, bool array = false)
    {
        if (_declarationExpression is DeclarationExpressionKind.Check or DeclarationExpressionKind.ColumnDefault or
            DeclarationExpressionKind.DomainDefault or DeclarationExpressionKind.Generation)
        {
            // Like PostgreSQL transformSubLink, reject the use site before analyzing the query.
            int start = lexer.Current.Position;
            SkipQueryRemainder(ref lexer);
            bool check = _declarationExpression == DeclarationExpressionKind.Check;
            int end = IsAtEnd(ref lexer) ? _lastTokenEnd : lexer.Current.Position;
            if (_declarationExpression == DeclarationExpressionKind.Generation)
            {
                AddSyntaxDiagnostic(start, end, ErrorMessages.GenerationSubquery, "CS03087");
                return EmptyWithQuery();
            }
            AddSyntaxDiagnostic(start, end, check ? ErrorMessages.CheckSubquery : ErrorMessages.DefaultSubquery,
                check ? "CS01075" : "CS01076");
            return EmptyWithQuery();
        }

        if (IsKeyword(ref lexer, "WITH"))
        {
            RequireSkippedConstruct(lexer.Current.Position, lexer.Current.Position + lexer.Current.Value.Length,
                "WITH inside a subquery or derived table");
            SkipQueryRemainder(ref lexer);
            return EmptyWithQuery();
        }

        var context = _subqueryContext;
        bool parentCountRefusal = _insideRefusedCountSubquery;
        int queryStart = lexer.Current.Position;
        bool refusedCount = (!scalar || parentCountRefusal) &&
            context is SubqueryContext.Limit or SubqueryContext.Offset or SubqueryContext.Fetch or SubqueryContext.Top;
        if (refusedCount)
        {
            AddUnsupportedSurfaceDiagnostic(queryStart, queryStart + lexer.Current.Value.Length,
                string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.SqlQueryParserParseSubqueryVoid,
                    context.ToString().ToUpperInvariant()));
        }

        if (_subqueryDepth >= maximumSubqueryDepth)
        {
            AddUnsupportedSurfaceDiagnostic(lexer.Current.Position,
                lexer.Current.Position + lexer.Current.Value.Length,
                string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.SqlQueryParserParseSubqueryVoid2, maximumSubqueryDepth));

            // Skip this query iteratively, leaving its closing parenthesis to the
            // caller. Never recurse into input beyond the declared depth limit.
            int parentheses = 0;
            while (!IsAtEnd(ref lexer) && lexer.Current.Type != TokenType.Semicolon)
            {
                if (lexer.Current.Type == TokenType.RightParen && parentheses == 0)
                {
                    break;
                }
                if (lexer.Current.Type == TokenType.LeftParen)
                {
                    parentheses++;
                }
                if (lexer.Current.Type == TokenType.RightParen)
                {
                    parentheses--;
                }
                Advance(ref lexer);
            }

            return new SqlSelectExpression([], [], null, [], null, [],
                null, null, false, null, null);
        }

        // The subquery node (scalar, IN, EXISTS or quantified) encloses the query's clauses, so they parse
        // one level deeper; the expression limit spans the whole statement (#1151).
        if (!TryEnterOperand(ref lexer))
        {
            return new SqlSelectExpression([], [], null, [], null, [],
                null, null, false, null, null);
        }

        // Each nested query has its own query root, projection and enclosing expression.
        Charge(256, queryStart, CurrentTokenEnd(ref lexer));
        _subqueryDepth++;
        // A refused count reports each enclosed subquery at its original span.
        _subqueryContext = refusedCount ? context : SubqueryContext.Any;
        _insideRefusedCountSubquery = refusedCount;
        try
        {
            SqlQueryBodyExpression query;
            if (array && IsKeyword(ref lexer, "VALUES"))
            {
                var values = new SqlValuesReference(ParseValuesRows(ref lexer), false, "array_values", []);
                query = new SqlSelectExpression([new(new SqlStarExpression(null), null)], [new(values, [])],
                    null, [], null, [], null, null, false, null, Location.Create(1, 1, queryStart, _lastTokenEnd));
                ParseQueryTail(ref lexer, query, topLevel: false);
            }
            else { query = ParseQueryExpression(ref lexer); }
            bool definition = array && _subqueryDepth == 1 && _declarationExpression is
                DeclarationExpressionKind.IndexPredicate or DeclarationExpressionKind.Function or DeclarationExpressionKind.FunctionQuery;
            if ((definition || scalar && context is (SubqueryContext.UpdateValue or SubqueryContext.InsertValue))
                && lexer.Current.Type == TokenType.RightParen)
            {
                // The capability scan can pass every SELECT in this particular scalar body.
                // It still sees SELECTs in earlier or later predicate subqueries and syntax recovery.
                Charge(_acceptedScalarQueries is null ? 88 : 16, lexer.Current.Position, CurrentTokenEnd(ref lexer));
                (_acceptedScalarQueries ??= []).Add((queryStart, lexer.Current.Position));
            }
            return query;
        }
        finally
        {
            _subqueryContext = context;
            _insideRefusedCountSubquery = parentCountRefusal;
            _subqueryDepth--;
            _expressionDepth--;
        }
    }

    private SqlExpression ParsePaginationExpression(ref TokenLexer lexer, SubqueryContext context, bool primaryOnly = false)
    {
        var previous = _subqueryContext;
        _subqueryContext = context;
        try
        {
            return primaryOnly ? ParsePrimary(ref lexer) : ParseExpression(ref lexer);
        }
        finally
        {
            _subqueryContext = previous;
        }
    }

    private bool WithinAcceptedScalarQuery(int position, ref int index)
    {
        if (_acceptedScalarQueries is not { } queries) { return false; }
        // Disjoint bodies are recorded in source order. Advance once across any multi-row VALUES list.
        while (index < queries.Count && queries[index].End <= position) { index++; }
        return index < queries.Count && queries[index].Start <= position;
    }

    private static bool TryFindUnsupportedSubqueryForm(
        TokenLexer lexer,
        string firstToken,
        bool hasPreviousToken,
        bool insertValues,
        bool dmlWhere,
        bool returning,
        bool onConflictUpdate,
        out string clause)
    {
        clause = string.Empty;
        if (IsKeyword(ref lexer, "SELECT") && hasPreviousToken)
        {
            if (onConflictUpdate)
            {
                clause = "SUBQUERY in ON CONFLICT DO UPDATE";
            }
            else if (returning)
            {
                clause = "SUBQUERY in RETURNING";
            }
            else if (!firstToken.Equals("SELECT", StringComparison.OrdinalIgnoreCase) &&
                !firstToken.Equals("INSERT", StringComparison.OrdinalIgnoreCase) && !dmlWhere)
            {
                clause = $"SUBQUERY in {firstToken.ToUpperInvariant()}";
            }
            else if (insertValues)
            {
                clause = insertValueSubqueryClause;
            }
        }

        return clause.Length > 0;
    }

}
