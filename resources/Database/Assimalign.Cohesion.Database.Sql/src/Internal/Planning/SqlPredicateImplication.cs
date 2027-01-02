using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;

using Assimalign.Cohesion.Database.Sql.Language;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Internal;

/// <summary>Strong implication: only TRUE restrictions may prove a TRUE index predicate.</summary>
internal static class SqlPredicateImplication
{
    // PostgreSQL optimizer/util/predtest.c:118-181 distinguishes this from CHECK's
    // non-false implication. No contradiction, parameter, OR or NOT reasoning occurs here.
    internal static IReadOnlyList<SqlBoundExpression>? Prove(SqlBoundExpression predicate,
        IReadOnlyList<SqlBoundExpression> restrictions, int offset = 0, CancellationToken cancellationToken = default)
    {
        var proof = new List<SqlBoundExpression>();
        foreach (var required in Conjuncts(predicate))
        {
            cancellationToken.ThrowIfCancellationRequested();
            SqlBoundExpression? witness = null;
            foreach (var restriction in restrictions)
            {
                foreach (var term in Conjuncts(restriction))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (Implies(term, required, offset)) { witness = term; break; }
                }
                if (witness is not null) { break; }
            }
            if (witness is null) { return null; }
            if (!proof.Contains(witness)) { proof.Add(witness); }
        }
        return proof;
    }

    internal static List<SqlBoundExpression> Conjuncts(SqlBoundExpression? expression, bool throughTrue = false)
    {
        var terms = new List<SqlBoundExpression>();
        if (expression is not null) { Add(expression); }
        return terms;

        void Add(SqlBoundExpression current)
        {
            RuntimeHelpers.EnsureSufficientExecutionStack();
            // For access proofs, TRUE of a guard proves TRUE of its operand.
            // Executable predicates keep the guard to short-circuit on UNKNOWN.
            if (throughTrue && current is SqlBoundBooleanTest { TruthValue: SqlTruthValue.True, IsNegated: false } guard)
            { Add(guard.Operand); return; }
            if (current is not SqlBoundLogical { IsOr: false } logical) { terms.Add(current); return; }
            foreach (var operand in logical.Operands) { Add(operand); }
        }
    }

    private static bool Implies(SqlBoundExpression query, SqlBoundExpression predicate, int offset)
    {
        if (Same(query, predicate, offset)) { return true; }
        if (predicate is SqlBoundIsNull { IsNegated: true, Operand: SqlBoundColumn notNull } &&
            Comparison(query, out _, out _, out _, out _) && RejectsNull(query, notNull.Ordinal + offset)) { return true; }
        if (BooleanColumn(query) is int flag && BooleanColumn(predicate) is int required && flag == required + offset) { return true; }
        if (!Comparison(query, out var q, out var qop, out var qvalue, out var qc) ||
            !Comparison(predicate, out var p, out var pop, out var pvalue, out var pc) ||
            q.Ordinal != p.Ordinal + offset || !SameCollation(qc, pc) || qvalue.GetType() != pvalue.GetType()) { return false; }
        // IEEE NaN and signed-zero ordering are deliberately outside range inference.
        if (qvalue is float or double || pvalue is float or double) { return false; }
        int order;
        try { order = SqlExpressionEvaluator.Compare(qvalue, pvalue, qc.Resolve(null)); }
        catch (DatabaseException) { return false; }
        return qop switch
        {
            SqlBinaryOperator.Equal => pop switch
            {
                SqlBinaryOperator.Equal => order == 0,
                SqlBinaryOperator.GreaterThan => order > 0,
                SqlBinaryOperator.GreaterOrEqual => order >= 0,
                SqlBinaryOperator.LessThan => order < 0,
                SqlBinaryOperator.LessOrEqual => order <= 0,
                _ => false,
            },
            SqlBinaryOperator.GreaterThan => pop == SqlBinaryOperator.GreaterThan && order >= 0 || pop == SqlBinaryOperator.GreaterOrEqual && order >= 0,
            SqlBinaryOperator.GreaterOrEqual => pop == SqlBinaryOperator.GreaterThan && order > 0 || pop == SqlBinaryOperator.GreaterOrEqual && order >= 0,
            SqlBinaryOperator.LessThan => pop == SqlBinaryOperator.LessThan && order <= 0 || pop == SqlBinaryOperator.LessOrEqual && order <= 0,
            SqlBinaryOperator.LessOrEqual => pop == SqlBinaryOperator.LessThan && order < 0 || pop == SqlBinaryOperator.LessOrEqual && order <= 0,
            _ => false,
        };
    }

    // Shared by partial-index implication and ordering: a mandatory strict comparison
    // rejects a NULL key regardless of its other operand (including parameters).
    // Descend only through AND; neither OR nor NOT supplies a mandatory witness.
    internal static bool RejectsNull(SqlBoundExpression? expression, int ordinal)
    {
        RuntimeHelpers.EnsureSufficientExecutionStack();
        if (expression is SqlBoundLogical { IsOr: false } logical)
        {
            foreach (var term in logical.Operands) { if (RejectsNull(term, ordinal)) { return true; } }
            return false;
        }
        return expression switch
        {
            SqlBoundBinary binary when IsStrictComparison(binary.Operator) ||
                SqlJsonbOperators.IsContainmentOrExistence(binary.Operator) || binary.Operator == SqlBinaryOperator.DoubleAmpersand
                => IsNull(binary.Left) || IsNull(binary.Right),
            SqlBoundQuantifiedArrayComparison quantified => IsNull(quantified.Array) ||
                quantified.Quantifier != SqlComparisonQuantifier.All && IsNull(quantified.Operand),
            SqlBoundIsNull { IsNegated: true } test => IsNull(test.Operand),
            SqlBoundIn { IsNegated: false } member => IsColumn(member.Operand),
            SqlBoundBetween { IsNegated: false } range => IsColumn(range.LowOperand) && IsColumn(range.HighOperand),
            SqlBoundLike { IsNegated: false } like => IsColumn(like.Operand),
            SqlBoundColumn column => column.Ordinal == ordinal,
            _ => false,
        };

        bool IsColumn(SqlBoundExpression operand) => operand is SqlBoundColumn column && column.Ordinal == ordinal;
        bool IsNull(SqlBoundExpression? operand)
        {
            RuntimeHelpers.EnsureSufficientExecutionStack();
            return operand switch
            {
                SqlBoundArraySubscript slice => IsNull(slice.Operand) || IsNull(slice.LowerBound) || IsNull(slice.UpperBound),
                SqlBoundArrayCall { IsConcat: true, Name: "ARRAY_CAT" } cat => IsNull(cat.Arguments[0]) && IsNull(cat.Arguments[1]),
                SqlBoundBinary binary when SqlJsonbOperators.IsContainmentOrExistence(binary.Operator) ||
                    binary.Operator == SqlBinaryOperator.DoubleAmpersand
                    => IsNull(binary.Left) || IsNull(binary.Right),
                SqlBoundQuantifiedArrayComparison quantified => IsNull(quantified.Array),
                _ => operand is not null && IsColumn(operand),
            };
        }
    }

    internal static bool IsStrictComparison(SqlBinaryOperator op) => op is SqlBinaryOperator.Equal or SqlBinaryOperator.NotEqual or
        SqlBinaryOperator.GreaterThan or SqlBinaryOperator.GreaterOrEqual or SqlBinaryOperator.LessThan or SqlBinaryOperator.LessOrEqual;

    private static int? BooleanColumn(SqlBoundExpression expression)
        => expression is SqlBoundColumn column ? column.Ordinal :
            Comparison(expression, out var key, out var op, out var value, out _) && op == SqlBinaryOperator.Equal && value is true ? key.Ordinal : null;

    internal static bool Comparison(SqlBoundExpression expression, out SqlBoundColumn column,
        out SqlBinaryOperator op, out object value, out SqlBoundCollation collation)
    {
        column = null!; value = null!; op = default; collation = default;
        if (expression is not SqlBoundBinary binary || !IsStrictComparison(binary.Operator) ||
            !binary.Collation.IsFixed) { return false; }
        if (binary.Left is SqlBoundColumn left && Constant(binary.Right, out var rightValue) && rightValue is not null)
        { column = left; value = rightValue; op = binary.Operator; }
        else if (binary.Right is SqlBoundColumn right && Constant(binary.Left, out var leftValue) && leftValue is not null)
        { column = right; value = leftValue; op = Flip(binary.Operator); }
        else { return false; }
        collation = binary.Collation;
        return true;
    }

    internal static SqlBinaryOperator Flip(SqlBinaryOperator op) => op switch
    {
        SqlBinaryOperator.GreaterThan => SqlBinaryOperator.LessThan,
        SqlBinaryOperator.GreaterOrEqual => SqlBinaryOperator.LessOrEqual,
        SqlBinaryOperator.LessThan => SqlBinaryOperator.GreaterThan,
        SqlBinaryOperator.LessOrEqual => SqlBinaryOperator.GreaterOrEqual,
        _ => op,
    };

    private static bool SameCollation(SqlBoundCollation left, SqlBoundCollation right)
        => left.IsFixed && right.IsFixed && left.Resolve(null) == right.Resolve(null);

    // Bound column ordinals canonicalize aliases, qualification and parentheses. Constants
    // retain runtime type and representation; calls retain overload identity and conversions.
    private static bool Same(SqlBoundExpression query, SqlBoundExpression predicate, int offset)
    {
        RuntimeHelpers.EnsureSufficientExecutionStack();
        if (query is SqlBoundParameterConstant || predicate is SqlBoundParameterConstant) { return false; }
        if (query is SqlBoundConstant { FoldedFrom: { } originalQuery }) { query = originalQuery; }
        if (predicate is SqlBoundConstant { FoldedFrom: { } originalPredicate }) { predicate = originalPredicate; }
        if (query is not SqlBoundCast { Target.Storage.Type: DatabaseType.Array } &&
            predicate is not SqlBoundCast { Target.Storage.Type: DatabaseType.Array } &&
            Constant(query, out var qvalue) && Constant(predicate, out var pvalue))
        { return SameConstant(qvalue, pvalue); }
        return (query, predicate) switch
        {
            (SqlBoundColumn q, SqlBoundColumn p) => q.Ordinal == p.Ordinal + offset,
            (SqlBoundDomainArgument q, SqlBoundDomainArgument p) => q.HasSameCoercion(p) && Same(q.Operand, p.Operand, offset),
            (SqlBoundLogical q, SqlBoundLogical p) => !q.IsOr && !p.IsOr && SameList(q.Operands, p.Operands, offset),
            (SqlBoundBinary q, SqlBoundBinary p) => q.Operator == p.Operator && SameCollation(q.Collation, p.Collation) &&
                Same(q.Left, p.Left, offset) && Same(q.Right, p.Right, offset),
            (SqlBoundArray q, SqlBoundArray p) => SqlExpressionEvaluator.SameOutputTypeInfo(q.Element, p.Element) && q.ExplicitCast == p.ExplicitCast &&
                SameList(q.Items, p.Items, offset),
            (SqlBoundArraySubscript q, SqlBoundArraySubscript p) => q.IsSlice == p.IsSlice && Same(q.Operand, p.Operand, offset) &&
                SameOptional(q.LowerBound, p.LowerBound, offset) && SameOptional(q.UpperBound, p.UpperBound, offset),
            (SqlBoundQuantifiedArrayComparison q, SqlBoundQuantifiedArrayComparison p) => q.Operator == p.Operator && q.Quantifier == p.Quantifier &&
                SameCollation(q.Collation, p.Collation) && Same(q.Operand, p.Operand, offset) && Same(q.Array, p.Array, offset),
            (SqlBoundArrayCall q, SqlBoundArrayCall p) => q.Name == p.Name && q.IsConcat == p.IsConcat &&
                SqlExpressionEvaluator.SameOutputTypeInfo(q.Element, p.Element) &&
                SameCollation(q.Collation, p.Collation) && SameList(q.Arguments, p.Arguments, offset),
            (SqlBoundJsonAccess q, SqlBoundJsonAccess p) => q.Source == p.Source && q.AsText == p.AsText &&
                Same(q.Operand, p.Operand, offset) && AllPairs(q.Steps, p.Steps, (first, second) =>
                    first.SelectorType == second.SelectorType && first.IsIndex == second.IsIndex && Same(first.Selector, second.Selector, offset)),
            (SqlBoundJsonFunction q, SqlBoundJsonFunction p) => SqlPersistedExpression.SameJsonFunction(q.Syntax, p.Syntax) &&
                q.Syntax.Path is SqlLiteralExpression && p.Syntax.Path is SqlLiteralExpression &&
                SqlPersistedExpression.AreEquivalent(q.Syntax.Path, p.Syntax.Path) && Same(q.Context, p.Context, offset) &&
                AllPairs(q.Passing, p.Passing, (first, second) => first.Type == second.Type && first.DecimalScale == second.DecimalScale &&
                    Same(first.Value, second.Value, offset)) &&
                Same(q.Conversion, p.Conversion, offset) && SameOptional(q.EmptyDefault, p.EmptyDefault, offset) && SameOptional(q.ErrorDefault, p.ErrorDefault, offset),
            (SqlBoundIsJson q, SqlBoundIsJson p) => q.Source == p.Source && q.JsonKind == p.JsonKind && q.IsNegated == p.IsNegated && q.WithUniqueKeys == p.WithUniqueKeys &&
                Same(q.Operand, p.Operand, offset),
            (SqlBoundIsNull q, SqlBoundIsNull p) => q.IsNegated == p.IsNegated && Same(q.Operand, p.Operand, offset),
            (SqlBoundBooleanTest q, SqlBoundBooleanTest p) => q.IsNegated == p.IsNegated && q.TruthValue == p.TruthValue && Same(q.Operand, p.Operand, offset),
            (SqlBoundUnary q, SqlBoundUnary p) => q.Operator == p.Operator && q.Operator != SqlUnaryOperator.Not && Same(q.Operand, p.Operand, offset),
            (SqlBoundRegexpCall { Function.Name: "REGEXP_MATCH" or "REGEXP_SPLIT_TO_ARRAY" }, _) => false,
            (SqlBoundCall q, SqlBoundCall p) => ReferenceEquals(q.Function, p.Function) && q.Function.Volatility == SqlFunctionVolatility.Immutable &&
                SameCollation(q.Collation, p.Collation) && AllPairs(q.Targets ?? [], p.Targets ?? [], (first, second) => first == second) && SameList(q.Arguments, p.Arguments, offset),
            (SqlBoundCast q, SqlBoundCast p) => (q.Target.Storage.Type == DatabaseType.Array
                ? SqlExpressionEvaluator.SameOutputTypeInfo(q.Target.Storage, p.Target.Storage) : q.Target.Storage.Equals(p.Target.Storage)) &&
                q.Target.IsDomain == p.Target.IsDomain &&
                q.Target.Name.Equals(p.Target.Name, StringComparison.OrdinalIgnoreCase) && ReferenceEquals(q.Target.Check, p.Target.Check) && q.SourceType == p.SourceType && q.Assignment == p.Assignment &&
                q.Collation == p.Collation && AllPairs(q.Casts, p.Casts, ReferenceEquals) && Same(q.Operand, p.Operand, offset),
            (SqlBoundCoalesce q, SqlBoundCoalesce p) => q.ResultType == p.ResultType && SameList(q.Arguments, p.Arguments, offset),
            (SqlBoundDistinct q, SqlBoundDistinct p) => q.IsNegated == p.IsNegated && SameCollation(q.Collation, p.Collation) &&
                Same(q.Left, p.Left, offset) && Same(q.Right, p.Right, offset),
            (SqlBoundBetween q, SqlBoundBetween p) => q.IsNegated == p.IsNegated && q.IsSymmetric == p.IsSymmetric && SameCollation(q.LowCollation, p.LowCollation) &&
                SameCollation(q.HighCollation, p.HighCollation) && Same(q.LowOperand, p.LowOperand, offset) && Same(q.HighOperand, p.HighOperand, offset) &&
                Same(q.Low, p.Low, offset) && Same(q.High, p.High, offset),
            (SqlBoundRegex q, SqlBoundRegex p) => q.Negated == p.Negated && q.IgnoreCase == p.IgnoreCase &&
                SameCollation(q.Collation, p.Collation) && Same(q.Operand, p.Operand, offset) &&
                Same(q.Pattern, p.Pattern, offset) && SameOptional(q.Escape, p.Escape, offset),
            (SqlBoundLike q, SqlBoundLike p) => q.IsNegated == p.IsNegated && q.IsCaseInsensitive == p.IsCaseInsensitive &&
                SameCollation(q.Collation, p.Collation) && Same(q.Operand, p.Operand, offset) && Same(q.Pattern, p.Pattern, offset) && Same(q.Escape, p.Escape, offset),
            (SqlBoundIn q, SqlBoundIn p) => q.IsNegated == p.IsNegated && q.ComparisonType == p.ComparisonType &&
                SameCollations(q.Collations, p.Collations) && Same(q.Operand, p.Operand, offset) && SameList(q.Candidates, p.Candidates, offset),
            (SqlBoundSpecialForm q, SqlBoundSpecialForm p) => q.Name == p.Name && q.FirstCharacterComparand == p.FirstCharacterComparand &&
                q.SecondCharacterComparand == p.SecondCharacterComparand && SameCollation(q.Collation, p.Collation) && SameList(q.Arguments, p.Arguments, offset),
            (SqlBoundCase q, SqlBoundCase p) => q.ResultType == p.ResultType && SameOptional(q.Input, p.Input, offset) &&
                SameOptional(q.ElseResult, p.ElseResult, offset) && AllPairs(q.Whens, p.Whens, (first, second) => SameCollation(first.Collation, second.Collation) &&
                    Same(first.Condition, second.Condition, offset) && Same(first.Result, second.Result, offset)),
            _ => false,
        };
    }

    // PostgreSQL nodes/equalfuncs.c:95-113 delegates Const identity to datumIsEqual;
    // utils/adt/datum.c:205-264 compares representations, not SQL value equality.
    private static bool SameConstant(object? query, object? predicate)
    {
        if (query is null) { return predicate is null; }
        if (predicate is null || query.GetType() != predicate.GetType()) { return false; }
        switch (query)
        {
            case decimal number:
                Span<int> left = stackalloc int[4];
                Span<int> right = stackalloc int[4];
                decimal.GetBits(number, left);
                decimal.GetBits((decimal)predicate, right);
                return left.SequenceEqual(right);
            case double number:
                return BitConverter.DoubleToInt64Bits(number) == BitConverter.DoubleToInt64Bits((double)predicate);
            case float number:
                return BitConverter.SingleToInt32Bits(number) == BitConverter.SingleToInt32Bits((float)predicate);
            case DateTimeOffset timestamp:
                var other = (DateTimeOffset)predicate;
                return timestamp.Ticks == other.Ticks && timestamp.Offset == other.Offset;
            case SqlJsonbValue jsonb:
                return jsonb.Text.AsSpan().SequenceEqual(((SqlJsonbValue)predicate).Text);
            case byte[] bytes:
                return bytes.AsSpan().SequenceEqual((byte[])predicate);
            default:
                return query.Equals(predicate);
        }
    }

    private static bool SameOptional(SqlBoundExpression? query, SqlBoundExpression? predicate, int offset)
        => query is null ? predicate is null : predicate is not null && Same(query, predicate, offset);

    private static bool SameCollations(SqlBoundCollation[] query, SqlBoundCollation[] predicate)
        => AllPairs(query, predicate, SameCollation);

    private static bool AllPairs<T>(IReadOnlyList<T> query, IReadOnlyList<T> predicate, Func<T, T, bool> same)
    {
        if (query.Count != predicate.Count) { return false; }
        for (int i = 0; i < query.Count; i++)
        {
            if (!same(query[i], predicate[i])) { return false; }
        }
        return true;
    }

    private static bool Constant(SqlBoundExpression expression, out object? value)
    {
        RuntimeHelpers.EnsureSufficientExecutionStack();
        if (expression is SqlBoundParameterConstant) { value = null; return false; }
        if (expression is SqlBoundConstant constant) { value = constant.Value; return true; }
        value = null;
        bool literal = expression switch
        {
            SqlBoundUnary unary => unary.Operator is SqlUnaryOperator.Plus or SqlUnaryOperator.Negate && Constant(unary.Operand, out _),
            SqlBoundCast cast => !cast.Target.IsDomain && cast.Casts.TrueForAll(conversion => conversion is null || SqlStandardCasts.Contains(conversion)) && Constant(cast.Operand, out _),
            _ => false,
        };
        if (!literal) { return false; }
        try { value = new SqlExpressionEvaluator([], null).Evaluate(expression, []); return true; }
        catch (DatabaseException) { return false; }
    }

    private static bool SameList(IReadOnlyList<SqlBoundExpression> query, IReadOnlyList<SqlBoundExpression> predicate, int offset)
    {
        if (query.Count != predicate.Count) { return false; }
        for (int i = 0; i < query.Count; i++) { if (!Same(query[i], predicate[i], offset)) { return false; } }
        return true;
    }

    internal static bool ReferencesOnly(SqlBoundExpression expression, int start, int count)
        => ReferencesOnly(expression, start, count, out _);

    internal static bool ReferencesOnly(SqlBoundExpression expression, int start, int count, out bool referencesColumn)
    {
        RuntimeHelpers.EnsureSufficientExecutionStack();
        bool containsColumn = expression is SqlBoundColumn;
        bool Local(SqlBoundExpression child)
        {
            bool valid = ReferencesOnly(child, start, count, out bool found);
            containsColumn |= found;
            return valid;
        }
        bool result = expression switch
        {
            SqlBoundColumn column => column.Ordinal >= start && column.Ordinal < start + count,
            SqlBoundDomainArgument domain => Local(domain.Operand),
            SqlBoundConstant => expression is not SqlBoundParameterConstant,
            SqlBoundLogical { IsOr: false } logical => logical.Operands.TrueForAll(Local),
            SqlBoundBinary binary => Local(binary.Left) && Local(binary.Right),
            SqlBoundArray array => array.Items.TrueForAll(Local),
            SqlBoundArrayCall call => call.Arguments.TrueForAll(Local),
            SqlBoundArraySubscript subscript => Local(subscript.Operand) &&
                (subscript.LowerBound is null || Local(subscript.LowerBound)) && (subscript.UpperBound is null || Local(subscript.UpperBound)),
            SqlBoundQuantifiedArrayComparison quantified => Local(quantified.Operand) && Local(quantified.Array),
            SqlBoundJsonAccess json => Local(json.Operand) && json.Steps.TrueForAll(step => Local(step.Selector)),
            SqlBoundJsonFunction json => json.Syntax.Path is SqlLiteralExpression && Local(json.Context) && Local(json.Conversion) &&
                json.Passing.TrueForAll(argument => Local(argument.Value)) &&
                (json.EmptyDefault is null || Local(json.EmptyDefault)) && (json.ErrorDefault is null || Local(json.ErrorDefault)),
            SqlBoundIsJson json => Local(json.Operand),
            SqlBoundIsNull test => Local(test.Operand),
            SqlBoundBooleanTest test => Local(test.Operand),
            SqlBoundUnary unary => unary.Operator != SqlUnaryOperator.Not && Local(unary.Operand),
            SqlBoundCall call => call.Function.Volatility == SqlFunctionVolatility.Immutable && call.Arguments.TrueForAll(Local),
            SqlBoundCast cast => Local(cast.Operand),
            SqlBoundCoalesce coalesce => coalesce.Arguments.TrueForAll(Local),
            SqlBoundDistinct distinct => Local(distinct.Left) && Local(distinct.Right),
            SqlBoundBetween between => Local(between.LowOperand) && Local(between.HighOperand) && Local(between.Low) && Local(between.High),
            SqlBoundRegex regex => Local(regex.Operand) && Local(regex.Pattern) && (regex.Escape is null || Local(regex.Escape)),
            SqlBoundLike like => Local(like.Operand) && Local(like.Pattern) && Local(like.Escape),
            SqlBoundIn member => Local(member.Operand) && member.Candidates.TrueForAll(Local),
            SqlBoundSpecialForm special => special.Arguments.TrueForAll(Local),
            SqlBoundCase conditional => (conditional.Input is null || Local(conditional.Input)) &&
                (conditional.ElseResult is null || Local(conditional.ElseResult)) && conditional.Whens.TrueForAll(when => Local(when.Condition) && Local(when.Result)),
            _ => false,
        };
        referencesColumn = containsColumn;
        return result;
    }

    internal static string Describe(IReadOnlyList<SqlBoundExpression> proof, IReadOnlyList<SqlCatalogColumn> columns, int offset = 0)
        => string.Join(" AND ", proof.MapToArray(term => Term(term, columns, offset)));

    private static string Term(SqlBoundExpression expression, IReadOnlyList<SqlCatalogColumn> columns, int offset)
    {
        RuntimeHelpers.EnsureSufficientExecutionStack();
        string Render(SqlBoundExpression child) => Term(child, columns, offset);
        return expression switch
        {
            SqlBoundColumn column => columns[column.Ordinal - offset].Name,
            SqlBoundDomainArgument domain => Render(domain.Operand),
            SqlBoundLogical logical => "(" + string.Join(logical.IsOr ? " OR " : " AND ", logical.Operands.MapToArray(Render)) + ")",
            SqlBoundConstant { FoldedFrom: { } original } => Render(original),
            SqlBoundConstant constant => constant.Value switch
            {
                null => "NULL", true => "TRUE", false => "FALSE",
                string text => "'" + text.Replace("'", "''", StringComparison.Ordinal) + "'",
                SqlCharacter character => "'" + character.Value.Replace("'", "''", StringComparison.Ordinal) + "'",
                byte[] bytes => "X'" + Convert.ToHexString(bytes) + "'",
                _ => Convert.ToString(constant.Value, CultureInfo.InvariantCulture)!,
            },
            SqlBoundBinary binary => "(" + Render(binary.Left) + " " + Operator(binary.Operator) + " " + Render(binary.Right) + ")",
            SqlBoundArray array => "ARRAY[" + string.Join(", ", array.Items.MapToArray(Render)) + "]",
            SqlBoundArraySubscript subscript => "(" + Render(subscript.Operand) + ")[" +
                (subscript.LowerBound is null ? "" : Render(subscript.LowerBound)) + (subscript.IsSlice ? ":" : "") +
                (subscript.UpperBound is null ? "" : Render(subscript.UpperBound)) + "]",
            SqlBoundQuantifiedArrayComparison quantified => Render(quantified.Operand) + " " + Operator(quantified.Operator) + " " +
                quantified.Quantifier.ToString().ToUpperInvariant() + " (" + Render(quantified.Array) + ")",
            SqlBoundArrayCall { IsConcat: true } call => "(" + Render(call.Arguments[0]) + " || " + Render(call.Arguments[1]) + ")",
            SqlBoundArrayCall call => call.Name + "(" + string.Join(", ", call.Arguments.MapToArray(Render)) + ")",
            SqlBoundJsonAccess json => "(" + Render(json.Operand) + string.Concat(json.Steps.MapToArray((step, index) =>
                (json.AsText && index == json.Steps.Length - 1 ? " ->> " : " -> ") + Render(step.Selector))) + ")",
            SqlBoundIsJson json => Render(json.Operand) + (json.IsNegated ? " IS NOT JSON " : " IS JSON ") + json.JsonKind.ToString().ToUpperInvariant()
                + (json.WithUniqueKeys ? " WITH UNIQUE KEYS" : string.Empty),
            SqlBoundJsonFunction json => SqlExpressionRenderer.Render(json.Syntax),
            SqlBoundIsNull test => Render(test.Operand) + (test.IsNegated ? " IS NOT NULL" : " IS NULL"),
            SqlBoundCall call => call.Function.Name + "(" + string.Join(", ", call.Arguments.MapToArray(Render)) + ")",
            SqlBoundUnary unary => unary.Operator + "(" + Render(unary.Operand) + ")",
            SqlBoundCast cast => "CAST(" + Render(cast.Operand) + " AS " + cast.TargetText + ")",
            SqlBoundBooleanTest test => Render(test.Operand) + " IS " + (test.IsNegated ? "NOT " : "") + test.TruthValue,
            SqlBoundCoalesce coalesce => "COALESCE(" + string.Join(", ", coalesce.Arguments.MapToArray(Render)) + ")",
            SqlBoundDistinct distinct => Render(distinct.Left) + (distinct.IsNegated ? " IS NOT DISTINCT FROM " : " IS DISTINCT FROM ") + Render(distinct.Right),
            SqlBoundBetween between => Render(between.LowOperand) + (between.IsNegated ? " NOT BETWEEN " : " BETWEEN ") +
                (between.IsSymmetric ? "SYMMETRIC " : "") + Render(between.Low) + " AND " + Render(between.High),
            SqlBoundRegex regex => Render(regex.Operand) + " " + regex.Operator + " " + Render(regex.Pattern) +
                (regex.Escape is null ? "" : " ESCAPE " + Render(regex.Escape)),
            SqlBoundLike like => Render(like.Operand) + (like.IsNegated ? " NOT" : "") + (like.IsCaseInsensitive ? " ILIKE " : " LIKE ") + Render(like.Pattern) + " ESCAPE " + Render(like.Escape),
            SqlBoundIn member => Render(member.Operand) + (member.IsNegated ? " NOT IN (" : " IN (") + string.Join(", ", member.Candidates.MapToArray(Render)) + ")",
            SqlBoundSpecialForm { Name: "@@" or "&&" or "||" or "<->" } search =>
                "(" + Render(search.Arguments[0]) + " " + search.Name + " " + Render(search.Arguments[1]) + ")",
            SqlBoundSpecialForm { Name: "!!" } negation => "!!(" + Render(negation.Arguments[0]) + ")",
            SqlBoundSpecialForm special => special.Name + "(" + string.Join(", ", special.Arguments.MapToArray(Render)) + ")",
            SqlBoundCase conditional => "CASE " + (conditional.Input is null ? "" : Render(conditional.Input)) +
                string.Join(" ", conditional.Whens.MapToArray(when => "WHEN " + Render(when.Condition) + " THEN " + Render(when.Result))) +
                (conditional.ElseResult is null ? "" : " ELSE " + Render(conditional.ElseResult)) + " END",
            _ => expression.Kind.ToString(),
        };
    }

    private static string Operator(SqlBinaryOperator op) => op switch
    {
        SqlBinaryOperator.Equal => "=", SqlBinaryOperator.NotEqual => "<>",
        SqlBinaryOperator.GreaterThan => ">", SqlBinaryOperator.GreaterOrEqual => ">=",
        SqlBinaryOperator.LessThan => "<", SqlBinaryOperator.LessOrEqual => "<=",
        // Only string concatenation binds || as a binary expression.
        SqlBinaryOperator.DoublePipe => "Concat",
        SqlBinaryOperator.DoubleAmpersand => "&&",
        _ when SqlJsonbOperators.IsContainmentOrExistence(op) => SqlJsonbOperators.Text(op),
        _ => op.ToString(),
    };
}
