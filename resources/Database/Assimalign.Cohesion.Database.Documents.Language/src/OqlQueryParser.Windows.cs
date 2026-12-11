using System;
using System.Collections.Generic;
using System.Globalization;

using Assimalign.Cohesion.Database.Documents.Language.Internal;
using Assimalign.Cohesion.Database.Language;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Documents.Language;

public sealed partial class OqlQueryParser
{
    private IReadOnlyList<OqlWindowDefinition> ParseWindowDefinitions()
    {
        List<OqlWindowDefinition> definitions = [];
        do
        {
            var start = Current;
            string name = Identifier();
            Expect("AS");
            Expect(TokenType.LeftParen, "'('");
            var specification = ParseWindowSpecification(Previous);
            definitions.Add(new OqlWindowDefinition(name, specification, Span(start, Previous)));
        } while (!Failed && Take(TokenType.Comma));
        return definitions.AsReadOnly();
    }

    private OqlWindowSpecification ParseWindowSpecification(Lexeme start)
    {
        string? reference = null;
        List<OqlExpression> partitions = [];
        List<OqlOrdering> ordering = [];
        if (!Is("PARTITION") && !Is("ORDER") && !IsWindowFrame() && Current.Type != TokenType.RightParen)
        { reference = Identifier(); }
        if (Take("PARTITION"))
        {
            Expect("BY");
            do { partitions.Add(ParseExpression()); } while (!Failed && Take(TokenType.Comma));
        }
        if (Take("ORDER"))
        {
            Expect("BY");
            do
            {
                var expression = ParseExpression();
                bool descending = Take("DESC");
                if (!descending) { Take("ASC"); }
                var placement = OqlNullPlacement.Default;
                if (Take("NULLS"))
                {
                    if (Take("FIRST")) { placement = OqlNullPlacement.First; }
                    else if (Take("LAST")) { placement = OqlNullPlacement.Last; }
                    else { Error("CD00013", ErrorMessages.NullPlacementExpected, Current); }
                }
                ordering.Add(new OqlOrdering(expression, descending, placement));
            } while (!Failed && Take(TokenType.Comma));
        }
        OqlWindowFrame? frame = null;
        if (!Failed && (Is("ROWS") || Is("RANGE") || Is("GROUPS")))
        {
            frame = ParseWindowFrame();
            if (!Failed && frame is not null && ordering.Count == 0 && reference is null)
            { WindowError("CD01048", ErrorMessages.WindowFrameOrderRequired, frame); }
            else if (!Failed && frame is { Unit: OqlWindowFrameUnit.Range, HasOffset: true } && ordering.Count > 1)
            { WindowError("CD01054", ErrorMessages.WindowRangeOrderRequired, frame); }
        }
        if (!Failed && frame is null && Is("EXCLUDE"))
        { Error("CD01057", ErrorMessages.WindowExclusionFrameRequired, Current); }
        if (!Failed) { Expect(TokenType.RightParen, "')'"); }
        return new OqlWindowSpecification(partitions, ordering, reference, Span(start, Previous), frame);
    }

    private OqlWindowFrame? ParseWindowFrame()
    {
        var unitToken = Current;
        var unit = Is("ROWS") ? OqlWindowFrameUnit.Rows :
            Is("RANGE") ? OqlWindowFrameUnit.Range : OqlWindowFrameUnit.Groups;
        Advance();
        bool between = Take("BETWEEN");
        var start = ParseWindowBound(unit);
        if (start is null || Failed) { return null; }
        if (between) { Expect("AND"); }
        if (Failed) { return null; }
        var end = between ? ParseWindowBound(unit) : new OqlWindowBound(OqlWindowBoundKind.CurrentRow);
        if (end is null || Failed) { return null; }
        if (!OqlWindowFrame.IsValid(start, end))
        {
            Error("CD01047", ErrorMessages.WindowBoundsInvalid, unitToken);
            return null;
        }
        OqlWindowExclusion? exclusion = null;
        if (Take("EXCLUDE"))
        {
            if (Take("CURRENT")) { Expect("ROW"); exclusion = OqlWindowExclusion.CurrentRow; }
            else if (Take("TIES")) { exclusion = OqlWindowExclusion.Ties; }
            else if (Take("GROUP")) { exclusion = OqlWindowExclusion.Group; }
            else if (Take("NO")) { Expect("OTHERS"); exclusion = OqlWindowExclusion.NoOthers; }
            else { Error("CD00002", ErrorMessages.WindowExclusionExpected, Current); }
        }
        return Failed ? null : new OqlWindowFrame(unit, start, end, between, Span(unitToken, Previous), exclusion);
    }

    private OqlWindowBound? ParseWindowBound(OqlWindowFrameUnit unit)
    {
        var start = Current;
        if (Take("CURRENT"))
        {
            Expect("ROW");
            return new OqlWindowBound(OqlWindowBoundKind.CurrentRow, location: Span(start, Previous));
        }
        bool unbounded = Take("UNBOUNDED");
        decimal offset = 0;
        if (!unbounded)
        {
            Take(TokenType.Plus);
            bool hasDirection = _position + 1 < _tokens.Count &&
                (IsWord(_tokens[_position + 1], "PRECEDING") || IsWord(_tokens[_position + 1], "FOLLOWING"));
            if (unit == OqlWindowFrameUnit.Range)
            {
                if (!hasDirection || Current.Type is not (TokenType.Float or TokenType.Integer) ||
                    !TryParseRangeOffset(Current.Text, out offset))
                {
                    Error("CD01055", ErrorMessages.WindowRangeOffset, start);
                    return null;
                }
            }
            else if (!hasDirection || Current.Type != TokenType.Integer ||
                !long.TryParse(Current.Text, NumberStyles.None, CultureInfo.InvariantCulture, out long integer))
            {
                if (unit == OqlWindowFrameUnit.Groups) { Error("CD01056", ErrorMessages.WindowGroupsOffset, start); }
                else { _diagnostics.Add(QueryDiagnostics.UnsupportedClause("window ROWS offset", Profile.Language, Span(start, start))); }
                return null;
            }
            else { offset = integer; }
            Advance();
        }
        bool preceding = Take("PRECEDING");
        if (!preceding) { Expect("FOLLOWING"); }
        var kind = (unbounded, preceding) switch
        {
            (true, true) => OqlWindowBoundKind.UnboundedPreceding,
            (true, false) => OqlWindowBoundKind.UnboundedFollowing,
            (false, true) => OqlWindowBoundKind.Preceding,
            (false, false) => OqlWindowBoundKind.Following,
        };
        return new OqlWindowBound(kind, offset, Span(start, Previous));
    }

    // Decimal.TryParse can round a literal across a key. Form the exact coefficient and
    // scale from the already-tokenized number, dropping only insignificant zeroes.
    private static bool TryParseRangeOffset(string literal, out decimal offset)
    {
        offset = 0;
        int exponentStart = literal.AsSpan().IndexOfAny('e', 'E');
        string mantissa = exponentStart < 0 ? literal : literal[..exponentStart];
        int point = mantissa.IndexOf('.');
        int fractionalDigits = point < 0 ? 0 : mantissa.Length - point - 1;
        var digits = (point < 0 ? mantissa : mantissa.Remove(point, 1)).AsSpan().TrimStart('0');
        // The lexer can include an exponent marker and sign without any following digit.
        if (digits.IsEmpty) { return char.IsAsciiDigit(literal[^1]); }

        int exponent = 0;
        if (exponentStart >= 0 && !int.TryParse(literal.AsSpan(exponentStart + 1), NumberStyles.AllowLeadingSign,
            CultureInfo.InvariantCulture, out exponent)) { return false; }
        var significant = digits.TrimEnd('0');
        long scale = (long)fractionalDigits - exponent - (digits.Length - significant.Length);
        if (scale > 28 || significant.Length > 29 || significant.Length - scale > 29 ||
            !UInt128.TryParse(significant, NumberStyles.None, CultureInfo.InvariantCulture, out var coefficient)) { return false; }
        while (scale < 0) { coefficient *= 10; scale++; }
        if ((coefficient >> 96) != 0) { return false; }
        offset = new decimal(unchecked((int)coefficient), unchecked((int)(coefficient >> 32)),
            unchecked((int)(coefficient >> 64)), false, (byte)scale);
        return true;
    }

    // WINDOW stays usable as an implicit source/group alias outside declaration heads.
    private bool IsWindowDeclaration() => Is("WINDOW") && _position + 2 < _tokens.Count &&
        _tokens[_position + 1].Type is TokenType.Identifier or TokenType.QuotedIdentifier or TokenType.Function &&
        IsWord(_tokens[_position + 2], "AS");

    private bool IsFromModifier(int index) => index + 3 < _tokens.Count && IsWord(_tokens[index], "FROM") &&
        (IsWord(_tokens[index + 1], "FIRST") || IsWord(_tokens[index + 1], "LAST")) &&
        (IsWord(_tokens[index + 2], "OVER") && IsWindowTarget(index + 3) ||
         (IsWord(_tokens[index + 2], "RESPECT") || IsWord(_tokens[index + 2], "IGNORE")) && IsWord(_tokens[index + 3], "NULLS"));

    // Return the token immediately after the call even when modifiers separate it from OVER.
    private int WindowSuffixStart(int index)
    {
        if (index >= 2 && IsWord(_tokens[index - 1], "NULLS") &&
            (IsWord(_tokens[index - 2], "RESPECT") || IsWord(_tokens[index - 2], "IGNORE"))) { index -= 2; }
        if (index >= 2 && IsFromModifier(index - 2)) { index -= 2; }
        return index;
    }

    private bool HasWindowSuffix()
    {
        if (_callPairs.Length == 0) { return false; }
        for (int index = 1; index + 1 < _tokens.Count; index++)
        {
            if (IsWord(_tokens[index], "OVER") && IsWindowTarget(index + 1) && FollowsCall(WindowSuffixStart(index)))
            { return true; }
        }
        return false;
    }

    private bool FollowsCall(int index) => index > 0 && index <= _callPairs.Length &&
        _tokens[index - 1].Type == TokenType.RightParen && _callPairs[index - 1] > 0;

    private bool IsWindowOnlyCall(int index)
    {
        index = WindowSuffixStart(index);
        if (!FollowsCall(index)) { return false; }
        var token = _tokens[_callPairs[index - 1] - 2];
        string name = token.Type == TokenType.QuotedIdentifier ? token.Text[1..^1].Replace("\"\"", "\"", StringComparison.Ordinal) : token.Text;
        return OqlFunctions.Find(name)?.WindowKind is not (null or OqlWindowFunctionKind.None);
    }

    private bool IsWindowTarget(int index) => _tokens[index].Type == TokenType.LeftParen ||
        _tokens[index].Type == TokenType.QuotedIdentifier ||
        _tokens[index].Type is TokenType.Identifier or TokenType.Function && !IsWindowClauseWord(_tokens[index]);

    // Derived from base's SELECT source-binding and GROUP BY alias continuations,
    // query set operators, and INSERT/UPSERT RETURNING. WINDOW adds its declaration head.
    private static bool IsWindowClauseWord(Lexeme token) => token.Text.ToUpperInvariant() is
        "UNNEST" or "NEST" or "JOIN" or "LEFT" or "INNER" or "UNION" or "INTERSECT" or "EXCEPT" or
        "RETURNING" or "LETTING" or "WINDOW";

    private void FindCallPairs()
    {
        // Classify parentheses in one linear pass, including malformed inputs much
        // deeper than the parser's limit. Both directions serve constant-time lookups.
        _callPairs = new int[_tokens.Count];
        var openings = new Stack<int>();
        for (int index = 0; index < _tokens.Count; index++)
        {
            if (_tokens[index].Type == TokenType.LeftParen) { openings.Push(index); }
            else if (_tokens[index].Type == TokenType.RightParen && openings.TryPop(out int opening) && opening > 0 &&
                _tokens[opening - 1].Type is TokenType.Identifier or TokenType.QuotedIdentifier or TokenType.Function)
            {
                _callPairs[index] = opening + 1;
                _callPairs[opening] = index + 1;
            }
        }
    }

    private bool IsWindowFrame() => Is("ROWS") || Is("RANGE") || Is("GROUPS") || Is("EXCLUDE");

    private void WindowError(string code, string message, OqlExpression expression)
    {
        var location = expression.Location ?? Span(Current, Current);
        _diagnostics.Add(new Diagnostic(code, message, location.Start, location.End, DiagnosticSeverity.Error)
        { Line = location.StartLine, Location = DiagnosticLocation.Absolute });
    }

    private void ValidateWindowPositions(OqlExpression expression, bool allowed = false, bool insideWindow = false)
    {
        if (Failed) { return; }
        if (!System.Runtime.CompilerServices.RuntimeHelpers.TryEnsureSufficientExecutionStack())
        { WindowError("CD00005", ErrorMessages.OqlQueryParserParseExpressionVoid, expression); return; }
        if (expression is OqlExplainExpression explain) { ValidateWindowPositions(explain.Statement); return; }
        if (expression is OqlSubqueryExpression subquery) { ValidateWindowPositions(subquery.Query); return; }
        if (expression is OqlUpdateExpression update)
        {
            foreach (var assignment in update.Assignments) { ValidateWindowPositions(assignment.Value); }
            if (update.Predicate is not null) { ValidateWindowPositions(update.Predicate); }
            if (update.Returning is not null) { ValidateWindowPositions(update.Returning); }
            return;
        }
        if (expression is OqlDeleteExpression delete)
        {
            if (delete.Predicate is not null) { ValidateWindowPositions(delete.Predicate); }
            if (delete.Returning is not null) { ValidateWindowPositions(delete.Returning); }
            return;
        }
        if (expression is OqlInsertExpression insert)
        {
            if (insert.Select is not null) { ValidateWindowPositions(insert.Select); }
            foreach (var pair in insert.Values) { ValidateWindowPositions(pair.Key); ValidateWindowPositions(pair.Value); }
            if (insert.Returning is not null) { ValidateWindowPositions(insert.Returning); }
            return;
        }
        if (expression is OqlUpsertExpression upsert)
        {
            if (upsert.Select is not null) { ValidateWindowPositions(upsert.Select); }
            foreach (var pair in upsert.Values) { ValidateWindowPositions(pair.Key); ValidateWindowPositions(pair.Value); }
            if (upsert.Returning is not null) { ValidateWindowPositions(upsert.Returning); }
            return;
        }
        if (expression is OqlSelectExpression query)
        {
            foreach (var projection in query.Projections) { ValidateWindowPositions(projection.Expression, true); }
            foreach (var order in query.OrderBy) { ValidateWindowPositions(order.Expression, true); }
            if (query.Source is not null) { ValidateWindowPositions(query.Source); }
            if (query.Predicate is not null) { ValidateWindowPositions(query.Predicate); }
            foreach (var key in query.GroupBy) { ValidateWindowPositions(key); }
            if (query.Having is not null) { ValidateWindowPositions(query.Having); }
            foreach (var binding in query.Bindings) { ValidateWindowPositions(binding.Expression); }
            foreach (var definition in query.Windows) { ValidateWindowPositions(definition.Specification, insideWindow: true); }
            return;
        }
        if (expression is OqlWindowExpression window)
        {
            if (insideWindow || !allowed)
            {
                WindowError(insideWindow ? "CD01045" : "CD01044",
                    insideWindow ? ErrorMessages.WindowNestingInvalid : ErrorMessages.WindowPlacementInvalid, window);
                return;
            }
            var function = OqlFunctions.Find(window.Call.Name);
            if (function is { IsAggregate: false, WindowKind: OqlWindowFunctionKind.None })
            { WindowError("CD01052", ErrorMessages.WindowFunctionInvalid, window); return; }
            if (window.Specification?.Frame is { } frame &&
                function?.WindowKind is >= OqlWindowFunctionKind.RowNumber and <= OqlWindowFunctionKind.Lead)
            { WindowError("CD01049", ErrorMessages.WindowFrameInvalid, frame); return; }
            foreach (var argument in window.Call.Arguments) { ValidateWindowPositions(argument, insideWindow: true); }
            if (window.Specification is not null) { ValidateWindowPositions(window.Specification, insideWindow: true); }
            return;
        }
        bool childrenAllowed = allowed && !(expression is OqlCallExpression call && OqlFunctions.Find(call.Name)?.IsAggregate == true) &&
            expression is not (OqlQuantifiedExpression or OqlComprehensionExpression);
        foreach (var child in OqlMergeRenderer.Children(expression)) { ValidateWindowPositions(child, childrenAllowed, insideWindow); }
    }
}
