using System;
using System.Collections.Generic;

namespace Assimalign.Cohesion.Database.Sql.Language;

using Assimalign.Cohesion.Database.Language;
using Assimalign.Cohesion.Database.Sql.Language.Internal;
using Assimalign.Cohesion.Database.Types;

public sealed partial class SqlQueryParser
{
    private SqlSelectExpression ParseSelect(ref TokenLexer lexer, bool copySource)
    {
        var pos = lexer.Current.Position;
        Advance(ref lexer); // consume SELECT

        bool isDistinct = IsKeyword(ref lexer, "DISTINCT");
        bool explicitAll = IsKeyword(ref lexer, "ALL");
        SqlSyntaxList<SqlExpression>? distinctOn = null;
        if (isDistinct || explicitAll)
        {
            Advance(ref lexer);
            if (explicitAll && IsKeyword(ref lexer, "DISTINCT"))
            {
                AddSyntaxDiagnostic(ref lexer, ErrorMessages.ConflictingSelectQuantifiers);
                Advance(ref lexer);
                isDistinct = true;
            }
            if (isDistinct && IsKeyword(ref lexer, "ON") && StartsDistinctOn(lexer))
            {
                distinctOn = ParseDistinctOn(ref lexer);
                if (IsKeyword(ref lexer, "ALL"))
                {
                    AddSyntaxDiagnostic(ref lexer, ErrorMessages.ConflictingSelectQuantifiers);
                    Advance(ref lexer);
                }
            }
        }

        SqlExpression? limit = null;
        SqlLimitSyntaxKind? limitSyntaxKind = null;
        if (IsKeyword(ref lexer, "TOP") && !(TryPeekToken(lexer, out string topNext, out _) && topNext == "."))
        {
            Advance(ref lexer);
            limit = ParseTopCount(ref lexer);
            limitSyntaxKind = SqlLimitSyntaxKind.Top;
            RejectPagingSuffix(ref lexer, "TOP");
        }

        // Parse SELECT column list
        bool missingTarget = (explicitAll || distinctOn is not null) &&
            (IsAtEnd(ref lexer) || IsKeyword(ref lexer, "FROM") || lexer.Current.Type is TokenType.RightParen or TokenType.Semicolon);
        if (missingTarget && _parseDiagnostics.Count == 0)
        {
            AddExpectedDiagnostic(ref lexer, ErrorMessages.SelectTargetExpected);
        }
        // A closing COPY parenthesis ends this query where a standalone SELECT sees EOF.
        // Its empty target list produces one zero-column row before OFFSET/LIMIT.
        var columns = missingTarget || copySource && lexer.Current.Type == TokenType.RightParen ? [] : ParseSelectColumns(ref lexer);

        // FROM
        SqlSyntaxList<SqlFromItem> from = [];
        if (!IsAtEnd(ref lexer) && IsKeyword(ref lexer, "FROM"))
        {
            Advance(ref lexer);
            from = ParseFromItems(ref lexer);
        }

        // WHERE
        SqlExpression? where = null;
        if (!IsAtEnd(ref lexer) && IsKeyword(ref lexer, "WHERE"))
        {
            Advance(ref lexer);
            where = ParseExpression(ref lexer);
        }

        // GROUP BY
        var groupBy = new SqlSyntaxList<SqlExpression>.Builder();
        bool groupByDistinct = false;
        if (!IsAtEnd(ref lexer) && IsKeyword(ref lexer, "GROUP"))
        {
            Advance(ref lexer);
            if (!IsAtEnd(ref lexer) && IsKeyword(ref lexer, "BY"))
            {
                Advance(ref lexer);
            }
            else
            {
                AddSyntaxDiagnostic(ref lexer, ErrorMessages.SqlQueryParserParseSelectVoid);
            }

            if (IsKeyword(ref lexer, "DISTINCT") || IsKeyword(ref lexer, "ALL"))
            {
                groupByDistinct = IsKeyword(ref lexer, "DISTINCT");
                Advance(ref lexer);
            }
            while (true)
            {
                if (IsAtEnd(ref lexer) || lexer.Current.Type is TokenType.Semicolon or TokenType.RightParen or TokenType.Comma ||
                    IsStatementBoundaryKeyword(ref lexer))
                {
                    AddSyntaxDiagnostic(ref lexer, ErrorMessages.SqlQueryParserParseSelectVoid2);
                    break;
                }

                ChargeListEntry(ref lexer, groupBy.Count);
                groupBy.Add(ParseGroupingExpression(ref lexer));
                if (IsAtEnd(ref lexer) || lexer.Current.Type != TokenType.Comma)
                {
                    break;
                }
                Advance(ref lexer);
            }
        }

        // HAVING
        SqlExpression? having = null;
        if (!IsAtEnd(ref lexer) && IsKeyword(ref lexer, "HAVING"))
        {
            Advance(ref lexer);
            if (IsAtEnd(ref lexer) || lexer.Current.Type is TokenType.Semicolon or TokenType.RightParen ||
                IsStatementBoundaryKeyword(ref lexer))
            {
                AddSyntaxDiagnostic(ref lexer, ErrorMessages.SqlQueryParserParseSelectVoid3);
            }
            else
            {
                having = ParseExpression(ref lexer);
            }
        }

        var windows = ParseWindowClause(ref lexer);

        // Consume trailing semicolon (don't advance past it so ParseCore picks it up)
        // The semicolon is tracked by TrackToken when we advance

        return new SqlSelectExpression(
            columns, from, where, groupBy.Build(), having, [],
            limit, null, isDistinct, null,
            Location.Create(1, 1, pos, _lastTokenEnd), limitSyntaxKind, groupByDistinct, windows, distinctOn);
    }

    // A bare ON remains a column. When on(args) is a complete select item, or has
    // an explicit alias, preserve its existing function-call interpretation.
    private static bool StartsDistinctOn(TokenLexer lexer)
    {
        if (!AdvancePastComments(ref lexer) || lexer.Current.Type != TokenType.LeftParen) { return false; }
        bool empty = true;
        int depth = 1;
        while (AdvancePastComments(ref lexer))
        {
            if (lexer.Current.Type == TokenType.LeftParen) { depth++; }
            else if (lexer.Current.Type == TokenType.RightParen && --depth == 0) { break; }
            empty = false;
        }
        if (depth != 0) { return true; } // the key-list parser locates an unclosed list
        if (!AdvancePastComments(ref lexer) || lexer.Current.Type == TokenType.Semicolon) { return empty; }

        var next = lexer;
        if (lexer.Current.Type == TokenType.Asterisk)
        {
            // on(a) * 2 is multiplication, whereas ON (a) * FROM t projects the wildcard.
            return !AdvancePastComments(ref next) || IsKeyword(ref next, "AS") || !CanStartOperand(ref next);
        }
        if (IsKeyword(ref lexer, "NOT") && AdvancePastComments(ref next) &&
            (IsKeyword(ref next, "IN") || IsKeyword(ref next, "LIKE") || IsWord(ref next, "ILIKE") || IsKeyword(ref next, "BETWEEN")))
        {
            return false;
        }
        if (IsKeyword(ref lexer, "FILTER") && AdvancePastComments(ref next) && next.Current.Type == TokenType.LeftParen &&
            AdvancePastComments(ref next) && IsKeyword(ref next, "WHERE"))
        {
            return false;
        }
        if (IsKeyword(ref lexer, "AS") || IsKeyword(ref lexer, "COLLATE") || IsKeyword(ref lexer, "IS") ||
            IsKeyword(ref lexer, "IN") || IsKeyword(ref lexer, "LIKE") || IsWord(ref lexer, "ILIKE") ||
            IsKeyword(ref lexer, "BETWEEN") || IsKeyword(ref lexer, "AND") || IsKeyword(ref lexer, "OR"))
        {
            return false;
        }
        return lexer.Current.Type is TokenType.Integer or TokenType.Float or TokenType.String or TokenType.Parameter or
            TokenType.Plus or TokenType.Minus or TokenType.Tilde or TokenType.LeftParen ||
            IsIdentifierOrKeyword(ref lexer) && (!IsStatementBoundaryKeyword(ref lexer) || IsKeyword(ref lexer, "ON"));
    }

    private SqlSyntaxList<SqlExpression> ParseDistinctOn(ref TokenLexer lexer)
    {
        Advance(ref lexer); // ON
        int start = lexer.Current.Position;
        Advance(ref lexer); // (
        if (!TryEnterParenthesis(ref lexer, start)) { return []; }
        try
        {
            var keys = new SqlSyntaxList<SqlExpression>.Builder();
            do
            {
                ChargeListEntry(ref lexer, keys.Count);
                keys.Add(ParseExpression(ref lexer));
                if (lexer.Current.Type != TokenType.Comma) { break; }
                Advance(ref lexer);
            } while (true);
            Expect(ref lexer, TokenType.RightParen, ErrorMessages.DistinctOnClosingParenthesis);
            return keys.Build();
        }
        finally { _parenthesisDepth--; }
    }

    private SqlSyntaxList<SqlFromItem> ParseFromItems(ref TokenLexer lexer, bool dmlSource = false)
    {
        var items = new SqlSyntaxList<SqlFromItem>.Builder();
        do
        {
            var relation = ParseRelationReference(ref lexer, dmlSource);
            items.Add(new SqlFromItem(relation, ParseJoinClauses(ref lexer, dmlSource)));
            if (IsAtEnd(ref lexer) || lexer.Current.Type != TokenType.Comma) { break; }
            Advance(ref lexer);
        } while (true);
        var sources = items.Build();
        if (dmlSource) { RejectNaturalDmlSources(sources); }
        return sources;
    }

    private void RejectNaturalDmlSources(SqlSyntaxList<SqlFromItem> sources)
    {
        foreach (var item in sources)
        {
            CheckGroup(item.Table);
            foreach (var join in item.Joins)
            {
                Check(join);
                CheckGroup(join.Table);
            }
        }

        void CheckGroup(SqlRelationReference table)
        {
            if (table is not SqlJoinedTableReference group) { return; }
            foreach (var member in group.Members()) { Check(member.Join); }
        }

        void Check(SqlJoinClause? join)
        {
            if (join is { IsNatural: true })
            {
                AddUnsupportedSurfaceDiagnostic(join.KeywordLocation!.Start, join.KeywordLocation.End,
                    ErrorMessages.NaturalDmlSource);
            }
        }
    }

    private SqlExpression ParseFetchCount(ref TokenLexer lexer)
    {
        // PostgreSQL src/backend/parser/gram.y:13674-13696: c_expr or a signed numeric
        // constant. A compound expression needs parentheses; a sign cannot prefix a name.
        var next = lexer;
        if (lexer.Current.Type == TokenType.Minus && AdvancePastComments(ref next) &&
            next.Current.Type is TokenType.Integer or TokenType.Float)
        {
            int position = lexer.Current.Position;
            Advance(ref lexer);
            var operand = ParseOperand(ref lexer, OperandRule.Primary);
            return new SqlUnaryExpression(operand, SqlUnaryOperator.Negate,
                Location.Create(1, 1, position, _lastTokenEnd));
        }
        return ParsePaginationExpression(ref lexer, SubqueryContext.Fetch, primaryOnly: true);
    }

    private SqlExpression ParseTopCount(ref TokenLexer lexer)
    {
        // Exactly one token without parentheses: TOP 5 * must leave the projection's star.
        if (lexer.Current.Type is TokenType.LeftParen or TokenType.Integer or TokenType.Parameter)
        {
            return ParsePaginationExpression(ref lexer, SubqueryContext.Top, primaryOnly: true);
        }
        AddSyntaxDiagnostic(ref lexer, ErrorMessages.SqlQueryParserParseTopCountVoid);
        return new SqlLiteralExpression("NULL", SqlLiteralType.Null,
            Location.Create(1, 1, lexer.Current.Position, lexer.Current.Position));
    }

    private bool RejectPagingSuffix(ref TokenLexer lexer, string clause)
    {
        if (IsWord(ref lexer, "PERCENT"))
        {
            RequireSkippedConstruct(lexer.Current.Position, lexer.Current.Position + lexer.Current.Value.Length,
                $"{clause} PERCENT");
            Advance(ref lexer);
            return true;
        }
        if (IsKeyword(ref lexer, "WITH") && TryPeekToken(lexer, out string next, out int end) &&
            next.Equals("TIES", StringComparison.OrdinalIgnoreCase))
        {
            RequireSkippedConstruct(lexer.Current.Position, end, $"{clause} WITH TIES");
            Advance(ref lexer);
            Advance(ref lexer);
            return true;
        }
        return false;
    }

    private void RejectDmlTop(ref TokenLexer lexer)
    {
        if (!IsKeyword(ref lexer, "TOP")) { return; }
        RequireSkippedConstruct(lexer.Current.Position, lexer.Current.Position + lexer.Current.Value.Length, "DML TOP");
        Advance(ref lexer);
        ParseTopCount(ref lexer);
        RejectPagingSuffix(ref lexer, "TOP");
    }

    private SqlSyntaxList<SqlSelectColumn> ParseSelectColumns(ref TokenLexer lexer, bool qualifiedStar = true)
    {
        var columns = new SqlSyntaxList<SqlSelectColumn>.Builder();

        if (IsAtEnd(ref lexer))
        {
            return columns.Build();
        }

        columns.Add(ParseSingleSelectColumn(ref lexer, qualifiedStar));

        while (!IsAtEnd(ref lexer) && lexer.Current.Type == TokenType.Comma)
        {
            Advance(ref lexer);
            if (columns.Count == SqlTargetListLimits.MaximumTargets)
            {
                _targetListDiagnostic = _parseDiagnostics.Count;
                _parseDiagnostics.Add(new Diagnostic
                {
                    Code = SqlTargetListLimits.Code,
                    Message = string.Format(System.Globalization.CultureInfo.CurrentCulture,
                        ErrorMessages.TargetListLimit, SqlTargetListLimits.MaximumTargets, columns.Count + 1),
                    Start = lexer.Current.Position,
                    End = CurrentTokenEnd(ref lexer),
                    Severity = DiagnosticSeverity.Error,
                    Location = DiagnosticLocation.Absolute,
                });
                // The statement is refused. Drop the borrowed lexer input and put it at EOF
                // without tokenizing, building expressions or diagnosing the abandoned tail.
                lexer = default;
                lexer.MoveNext();
                _lastTokenEnd = _sourceText.Length;
                break;
            }
            columns.Add(ParseSingleSelectColumn(ref lexer, qualifiedStar), SqlTargetListLimits.MaximumTargets);
        }

        return columns.Build();
    }

    private SqlSelectColumn ParseSingleSelectColumn(ref TokenLexer lexer, bool qualifiedStar)
    {
        var expr = qualifiedStar && StartsQualifiedStar(lexer)
            ? ParseColumnRefOrFunction(ref lexer, qualifiedStar: true) : ParseExpression(ref lexer);
        string? alias = null;

        // Check for AS alias or just alias
        if (!IsAtEnd(ref lexer) && IsKeyword(ref lexer, "AS"))
        {
            Advance(ref lexer);
            if (!IsAtEnd(ref lexer) && IsIdentifierOrKeyword(ref lexer))
            {
                alias = CurrentIdentifierText(ref lexer);
                Advance(ref lexer);
            }
        }
        else if (!IsAtEnd(ref lexer) && IsIdentifierOrKeyword(ref lexer) &&
                 !TryReadSelectLockingStrength(lexer, out _) &&
                 !IsStatementBoundaryKeyword(ref lexer))
        {
            // Check it's not a keyword that starts the next clause
            alias = CurrentIdentifierText(ref lexer);
            Advance(ref lexer);
        }

        // PostgreSQL parse_target.c:148-152 discards decoration on either star form.
        return new SqlSelectColumn(expr, expr is SqlStarExpression or SqlQualifiedStarExpression ? null : alias);
    }

    private SqlSyntaxList<SqlJoinClause> ParseJoinClauses(ref TokenLexer lexer, bool dmlSource, bool mergeSource = false)
    {
        var joins = new SqlSyntaxList<SqlJoinClause>.Builder();

        while (TryParseJoinHeader(ref lexer, out var header))
        {
            var table = ParseRelationReference(ref lexer, dmlSource);
            joins.Add(ParseJoinCondition(ref lexer, header, table, mergeSource));
        }
        return joins.Build();
    }

    private readonly record struct JoinHeader(int Start, int End, SqlJoinType Kind, bool Natural);

    private bool TryParseJoinHeader(ref TokenLexer lexer, out JoinHeader header)
    {
        header = default;
        if (IsAtEnd(ref lexer)) { return false; }
        if (!IsKeyword(ref lexer, "JOIN") && !IsKeyword(ref lexer, "INNER") &&
            !IsKeyword(ref lexer, "LEFT") && !IsKeyword(ref lexer, "RIGHT") &&
            !IsKeyword(ref lexer, "FULL") && !IsKeyword(ref lexer, "CROSS") &&
            !IsKeyword(ref lexer, "NATURAL"))
        {
            return false;
        }

        int joinStart = lexer.Current.Position;
        var joinLexer = lexer;
        int joinEnd = joinStart + lexer.Current.Value.Length;
        while (!IsAtEnd(ref joinLexer) && !IsKeyword(ref joinLexer, "JOIN"))
        {
            if (!joinLexer.MoveNext())
            {
                break;
            }
        }
        if (IsKeyword(ref joinLexer, "JOIN"))
        {
            joinEnd = joinLexer.Current.Position + joinLexer.Current.Value.Length;
        }

        bool natural = IsKeyword(ref lexer, "NATURAL");
        if (natural) { Advance(ref lexer); }
        SqlJoinType? joinType = TryParseJoinType(ref lexer);
        if (!joinType.HasValue)
        {
            if (natural) { AddExpectedDiagnostic(ref lexer, "a join type after NATURAL"); }
            return false;
        }
        if (natural && joinType == SqlJoinType.Cross)
        {
            AddSyntaxDiagnostic(joinStart, joinEnd, ErrorMessages.NaturalCrossJoin);
        }

        header = new(joinStart, joinEnd, joinType.Value, natural);
        return true;
    }

    private SqlJoinClause ParseJoinCondition(ref TokenLexer lexer, JoinHeader header,
        SqlRelationReference table, bool mergeSource)
    {
        var (joinStart, joinEnd, joinType, natural) = header;
        // ON condition
        SqlExpression? condition = null;
        // A top-level source CROSS JOIN has no condition; the next ON belongs to MERGE.
        bool hasOn = !natural && !(mergeSource && joinType == SqlJoinType.Cross) &&
            !IsAtEnd(ref lexer) && IsKeyword(ref lexer, "ON");
        if (hasOn)
        {
            Advance(ref lexer);
            if (IsAtEnd(ref lexer) || lexer.Current.Type == TokenType.Semicolon ||
                IsStatementBoundaryKeyword(ref lexer))
            {
                AddSyntaxDiagnostic(ref lexer, ErrorMessages.SqlQueryParserParseJoinClausesVoid);
            }
            else
            {
                condition = ParseExpression(ref lexer);
            }
        }

        var usingColumns = new SqlSyntaxList<string>.Builder();
        bool hasUsing = IsKeyword(ref lexer, "USING");
        if (hasUsing)
        {
            Advance(ref lexer);
            if (lexer.Current.Type != TokenType.LeftParen)
            {
                AddSyntaxDiagnostic(ref lexer, ErrorMessages.SqlQueryParserParseJoinClausesVoid2);
            }
            else
            {
                Advance(ref lexer);
                while (true)
                {
                    if (!IsIdentifierOrKeyword(ref lexer) || IsStatementBoundaryKeyword(ref lexer))
                    {
                        AddSyntaxDiagnostic(ref lexer, ErrorMessages.SqlQueryParserParseJoinClausesVoid3);
                        break;
                    }
                    usingColumns.Add(CurrentIdentifierText(ref lexer));
                    Advance(ref lexer);
                    if (lexer.Current.Type != TokenType.Comma) { break; }
                    Advance(ref lexer);
                }
                if (lexer.Current.Type == TokenType.RightParen) { Advance(ref lexer); }
                else { AddSyntaxDiagnostic(ref lexer, ErrorMessages.SqlQueryParserParseJoinClausesVoid4); }
            }
        }
        if (!SqlLanguageProfile.SupportsJoin(joinType))
        {
            AddUnsupportedSurfaceDiagnostic(joinStart, joinEnd,
                ErrorMessages.SqlQueryParserParseJoinClausesVoid5);
        }
        else if (joinType == SqlJoinType.Cross && (hasOn || hasUsing))
        {
            AddSyntaxDiagnostic(joinStart, joinEnd, ErrorMessages.SqlQueryParserParseJoinClausesVoid6);
        }
        else if (joinType != SqlJoinType.Cross && !natural && !hasOn && !hasUsing)
        {
            AddUnsupportedSurfaceDiagnostic(joinStart, joinEnd, ErrorMessages.SqlQueryParserParseJoinClausesVoid7);
        }
        if (natural && hasUsing)
        {
            AddSyntaxDiagnostic(joinStart, joinEnd, ErrorMessages.NaturalJoinCondition);
        }
        if (hasOn && hasUsing)
        {
            AddSyntaxDiagnostic(joinStart, joinEnd, ErrorMessages.SqlQueryParserParseJoinClausesVoid8);
        }

        int end = IsAtEnd(ref lexer) ? _sourceText.Length : lexer.Current.Position;
        while (end > joinEnd && char.IsWhiteSpace(_sourceText[end - 1])) { end--; }
        return new SqlJoinClause(joinType, table, condition, usingColumns.Build(), natural,
            Location.Create(1, 1, joinStart, end), Location.Create(1, 1, joinStart, joinEnd));
    }

    private SqlRelationReference ParseRelationReference(ref TokenLexer lexer, bool dmlSource)
    {
        var table = ParseRelationStart(ref lexer, dmlSource, out int open);
        if (table is not null) { return table; }

        // An open group waits for its first table or the right input of a JOIN.
        // Complete each ON in its own group before resuming the enclosing clause.
        int depth = _parenthesisDepth;
        var groups = new Stack<(int Open, SqlRelationReference? First,
            SqlSyntaxList<SqlJoinClause>.Builder Joins, JoinHeader Pending)>();
        try
        {
            while (true)
            {
                if (table is null)
                {
                    if (!TryEnterParenthesis(ref lexer, open))
                    {
                        return new SqlTableReference("?", null, null);
                    }
                    groups.Push((open, null, default, default));
                }
                else
                {
                    if (!groups.TryPop(out var group)) { return table; }
                    if (group.First is null) { group.First = table; }
                    else
                    {
                        group.Joins.Add(ParseJoinCondition(ref lexer, group.Pending, table,
                            mergeSource: false));
                    }
                    if (!TryParseJoinHeader(ref lexer, out group.Pending))
                    {
                        _parenthesisDepth--;
                        var item = new SqlFromItem(group.First, group.Joins.Build());
                        table = CloseJoinGroup(ref lexer, group.Open, item);
                        continue;
                    }
                    groups.Push(group);
                }
                table = ParseRelationStart(ref lexer, dmlSource, out open);
            }
        }
        finally { _parenthesisDepth = depth; }
    }

    // A null result leaves the cursor just inside a parenthesized join.
    private SqlRelationReference? ParseRelationStart(ref TokenLexer lexer, bool dmlSource,
        out int groupStart)
    {
        groupStart = 0;
        bool lateral = StartsLateralReference(lexer);
        if (lateral)
        {
            int start = lexer.Current.Position;
            int end = CurrentTokenEnd(ref lexer);
            Advance(ref lexer);
            if (!dmlSource && StartsTableFunction(lexer, out bool rowsFrom)) { return ParseTableFunction(ref lexer, rowsFrom); }
            var body = lexer;
            if (dmlSource || body.Current.Type != TokenType.LeftParen || !AdvancePastComments(ref body) ||
                !IsKeyword(ref body, "VALUES") && !StartsQuery(body))
            {
                if (dmlSource) { RequireSkippedConstruct(start, end, "LATERAL subquery"); }
                else
                {
                    _parseDiagnostics.Add(new Diagnostic
                    {
                        Code = "CS00013", Message = ErrorMessages.LateralQueryRequired,
                        Severity = DiagnosticSeverity.Error, Location = DiagnosticLocation.Absolute,
                        Start = start, End = end,
                    });
                }
                SkipLateralInput(ref lexer);
                return new SqlTableReference("?", null, null);
            }
        }

        if (lexer.Current.Type != TokenType.LeftParen)
        {
            if (!dmlSource && StartsTableFunction(lexer, out bool rowsFrom)) { return ParseTableFunction(ref lexer, rowsFrom); }
            return ParseRequiredTableReference(ref lexer);
        }

        groupStart = lexer.Current.Position;
        Advance(ref lexer);
        if (!dmlSource && IsKeyword(ref lexer, "VALUES")) { return ParseValuesReference(ref lexer, lateral); }
        // A leading parenthesized SELECT can be the first relation of a joined group.
        // Check its closing continuation, including the derived alias (PostgreSQL gram.y:13938-14022).
        if (!StartsQuery(lexer)) { return null; }
        var query = ParseSubquery(ref lexer);
        if (lexer.Current.Type == TokenType.RightParen) { Advance(ref lexer); }
        else { AddSyntaxDiagnostic(ref lexer, ErrorMessages.QueryParserParseRelationReferenceVoid2); }
        return ParseDerivedAlias(ref lexer, query, lateral);
    }

    private SqlRelationReference CloseJoinGroup(ref TokenLexer lexer, int groupStart, SqlFromItem item)
    {
        if (lexer.Current.Type == TokenType.RightParen) { Advance(ref lexer); }
        else { AddSyntaxDiagnostic(ref lexer, ErrorMessages.QueryParserParseRelationReferenceVoid2); }
        if (!IsKeyword(ref lexer, "AS") && (!IsIdentifierOrKeyword(ref lexer) ||
            IsStatementBoundaryKeyword(ref lexer) || TryReadSelectLockingStrength(lexer, out _)))
        {
            return new SqlJoinedTableReference(item);
        }
        // The implicit SELECT * hides member aliases. Only marked members can
        // read relations preceding the group, even when the group itself has an alias.
        bool lateral = HasLateralMember(item);
        var query = new SqlSelectExpression([new SqlSelectColumn(new SqlStarExpression(null), null)], [item],
            null, [], null, [], null, null, false, null, Location.Create(1, 1, groupStart, _lastTokenEnd));
        return ParseDerivedAlias(ref lexer, query, lateral);
    }

    private SqlDerivedTableReference ParseDerivedAlias(ref TokenLexer lexer,
        SqlQueryBodyExpression query, bool lateral)
    {
        if (IsKeyword(ref lexer, "AS")) { Advance(ref lexer); }
        string alias = "?";
        if (IsIdentifierOrKeyword(ref lexer) && !IsStatementBoundaryKeyword(ref lexer))
        {
            alias = CurrentIdentifierText(ref lexer);
            Advance(ref lexer);
        }
        else { AddSyntaxDiagnostic(ref lexer, ErrorMessages.QueryParserParseRelationReferenceVoid3); }

        var columns = new SqlSyntaxList<string>.Builder();
        if (lexer.Current.Type == TokenType.LeftParen)
        {
            Advance(ref lexer);
            while (true)
            {
                if (!IsIdentifierOrKeyword(ref lexer) || IsStatementBoundaryKeyword(ref lexer))
                {
                    AddSyntaxDiagnostic(ref lexer, ErrorMessages.QueryParserParseRelationReferenceVoid4);
                    break;
                }
                columns.Add(CurrentIdentifierText(ref lexer));
                Advance(ref lexer);
                if (lexer.Current.Type != TokenType.Comma) { break; }
                Advance(ref lexer);
            }
            if (lexer.Current.Type == TokenType.RightParen) { Advance(ref lexer); }
            else { AddSyntaxDiagnostic(ref lexer, ErrorMessages.QueryParserParseRelationReferenceVoid5); }
        }
        return new SqlDerivedTableReference(query, alias, columns.Build(), lateral);
    }

    private void SkipLateralInput(ref TokenLexer lexer)
    {
        if (IsKeyword(ref lexer, "SELECT")) { ParseSubquery(ref lexer); }
        else
        {
            // A non-query operand may be a qualified function followed by arguments.
            if (lexer.Current.Type != TokenType.LeftParen)
            {
                Advance(ref lexer);
                if (lexer.Current.Type == TokenType.Dot)
                {
                    Advance(ref lexer);
                    if (IsNameToken(ref lexer)) { Advance(ref lexer); }
                }
            }
            if (lexer.Current.Type == TokenType.LeftParen) { SkipParenthesized(ref lexer); }
        }
        SkipTableAlias(ref lexer);
        if (lexer.Current.Type == TokenType.LeftParen) { SkipParenthesized(ref lexer); }
    }

    private static bool StartsLateralReference(TokenLexer lexer)
    {
        if (!IsWord(ref lexer, SqlClauses.Lateral) || !AdvancePastComments(ref lexer)) { return false; }
        // Bare and schema-qualified table names and explicit aliases are unambiguous.
        // In "LATERAL name", the second name begins the operand.
        if (lexer.Current.Type is TokenType.Eof or TokenType.Dot or TokenType.Semicolon or TokenType.RightParen or TokenType.Comma ||
            IsKeyword(ref lexer, "AS") || TryReadSelectLockingStrength(lexer, out _)) { return false; }
        return !IsStatementBoundaryKeyword(ref lexer) || IsKeyword(ref lexer, "SELECT") ||
            IsKeyword(ref lexer, "WITH") || IsKeyword(ref lexer, "VALUES");
    }

    private static bool HasLateralMember(SqlFromItem item)
    {
        if (IsLateralMember(item.Table)) { return true; }
        foreach (var join in item.Joins)
        {
            if (IsLateralMember(join.Table)) { return true; }
        }
        return false;

        static bool IsLateralMember(SqlRelationReference reference)
        {
            if (reference is not SqlJoinedTableReference group) { return IsLateral(reference); }
            foreach (var member in group.Members())
            {
                if (IsLateral(member.Table)) { return true; }
            }
            return false;
        }

        static bool IsLateral(SqlRelationReference table) => table is SqlTableFunctionReference
            or SqlValuesReference { IsLateral: true } or SqlDerivedTableReference { IsLateral: true };
    }

    private void AddUnsupportedSurfaceDiagnostic(int start, int end, string message)
        => AddSyntaxDiagnostic(start, end, message, "CK00001");

    private SqlJoinType? TryParseJoinType(ref TokenLexer lexer)
    {
        if (IsAtEnd(ref lexer))
        {
            return null;
        }

        if (IsKeyword(ref lexer, "JOIN") || IsKeyword(ref lexer, "INNER"))
        {
            if (IsKeyword(ref lexer, "INNER"))
            {
                Advance(ref lexer);
                ConsumeRequiredJoinKeyword(ref lexer);
            }
            else
            {
                Advance(ref lexer); // consume JOIN
            }
            return SqlJoinType.Inner;
        }

        if (IsKeyword(ref lexer, "LEFT"))
        {
            Advance(ref lexer);
            if (!IsAtEnd(ref lexer) && IsKeyword(ref lexer, "OUTER"))
            {
                Advance(ref lexer);
            }

            ConsumeRequiredJoinKeyword(ref lexer);

            return SqlJoinType.LeftOuter;
        }

        if (IsKeyword(ref lexer, "RIGHT"))
        {
            Advance(ref lexer);
            if (!IsAtEnd(ref lexer) && IsKeyword(ref lexer, "OUTER"))
            {
                Advance(ref lexer);
            }

            ConsumeRequiredJoinKeyword(ref lexer);

            return SqlJoinType.RightOuter;
        }

        if (IsKeyword(ref lexer, "FULL"))
        {
            Advance(ref lexer);
            if (!IsAtEnd(ref lexer) && IsKeyword(ref lexer, "OUTER"))
            {
                Advance(ref lexer);
            }

            ConsumeRequiredJoinKeyword(ref lexer);

            return SqlJoinType.FullOuter;
        }

        if (IsKeyword(ref lexer, "CROSS"))
        {
            Advance(ref lexer);
            ConsumeRequiredJoinKeyword(ref lexer);

            return SqlJoinType.Cross;
        }

        return null;
    }

    private void ConsumeRequiredJoinKeyword(ref TokenLexer lexer)
    {
        if (IsKeyword(ref lexer, "JOIN"))
        {
            Advance(ref lexer);
        }
        else
        {
            AddSyntaxDiagnostic(ref lexer, ErrorMessages.ParserConsumeRequiredJoinKeywordVoid);
        }
    }

    private SqlOrderByColumn ParseOrderByColumn(ref TokenLexer lexer, int count, bool aggregateInput = false, bool locateDistinctOnKey = false)
    {
        // SqlOrderByColumn wraps the expression in query, aggregate and window ordering.
        ChargeListEntry(ref lexer, count, itemBytes: 32);
        var first = lexer;
        var expr = aggregateInput ? ParseOperand(ref lexer, OperandRule.Expression) : ParseExpression(ref lexer);
        if (locateDistinctOnKey && expr is SqlCollateExpression collate)
        {
            // The ordinary COLLATE node locates its suffix through the lookahead token.
            // A prefix mismatch names the whole key, including any quoted collation name.
            int start = first.Current.Position;
            int end = start;
            while (!IsAtEnd(ref first) && (IsAtEnd(ref lexer) || first.Current.Position < lexer.Current.Position))
            {
                end = CurrentTokenEnd(ref first);
                if (!AdvancePastComments(ref first)) { break; }
            }
            expr = new SqlCollateExpression(collate.Operand, collate.CollationName, Location.Create(1, 1, start, end));
        }
        bool isDescending = false;

        if (!IsAtEnd(ref lexer) && IsKeyword(ref lexer, "DESC"))
        {
            isDescending = true;
            Advance(ref lexer);
        }
        else if (!IsAtEnd(ref lexer) && IsKeyword(ref lexer, "ASC"))
        {
            Advance(ref lexer);
        }

        var nullPlacement = SqlNullPlacement.Default;
        if (!IsAtEnd(ref lexer) && lexer.Current.Type is TokenType.Identifier or TokenType.Keyword &&
            CurrentText(ref lexer).Equals("NULLS", StringComparison.OrdinalIgnoreCase) &&
            TryPeekToken(lexer, out string placement, out _) &&
            (placement.Equals("FIRST", StringComparison.OrdinalIgnoreCase) ||
             placement.Equals("LAST", StringComparison.OrdinalIgnoreCase)))
        {
            nullPlacement = placement.Equals("FIRST", StringComparison.OrdinalIgnoreCase) ? SqlNullPlacement.First : SqlNullPlacement.Last;
            Advance(ref lexer);
            Advance(ref lexer);
        }

        return new SqlOrderByColumn(expr, isDescending, nullPlacement);
    }
}
