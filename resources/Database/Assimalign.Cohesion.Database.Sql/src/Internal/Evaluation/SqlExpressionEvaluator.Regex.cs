using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

using Assimalign.Cohesion.Database.Sql.Language;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal sealed partial class SqlExpressionEvaluator
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    private SqlBoundExpression BindRegex(SqlExpression syntax, SqlExpression operandSyntax, SqlExpression patternSyntax,
        SqlExpression? escapeSyntax, bool similar, bool ignoreCase, bool negated, out SqlCollationCandidate collation, bool statisticsInput)
    {
        var operand = BindText(operandSyntax, out var operandCollation);
        var pattern = BindText(patternSyntax, out var patternCollation);
        SqlCollationCandidate escapeCollation = default;
        var escape = escapeSyntax is not null ? BindText(escapeSyntax, out escapeCollation)
            : similar ? new SqlBoundConstant("\\") : null;
        collation = CollationOf(syntax, [operandCollation, patternCollation, escapeCollation]);
        var effective = SqlBoundCollation.Of(operandCollation,
            SqlCollationCandidate.Fold(patternCollation, escapeCollation), _defaultCollation);

        try
        {
            if (effective.IsFixed) { ValidateRegexCollation(effective.Resolve(null)); }
            object? constantEscape = null;
            bool fixedEscape = escape is null || TryRegexConstant(escape, out constantEscape);
            if (!fixedEscape || escape is null || constantEscape is not null)
            {
                string? escapeText = constantEscape is null ? null : RegexText(constantEscape);
                if (escapeText is not null) { SqlSimilarPattern.ValidateEscape(escapeText); }
                if (TryRegexConstant(pattern, out var constantPattern) && constantPattern is not null)
                {
                    // Deferred collations can execute only when they resolve to binary.
                    string text = RegexText(constantPattern);
                    if (!fixedEscape)
                    {
                        // The raw length is known even when the row's escape determines the syntax.
                        if (text.Length > SqlRegexPattern.MaxLength) { throw SqlRegexPattern.TooComplex(); }
                    }
                    else if (SqlJsonPathExecution.ActiveRegexCache is { } cache) { cache.Get(text, ignoreCase, escapeText, Collation.Binary); }
                    else { SqlRegexPattern.Compile(text, ignoreCase, escapeText); }
                }
            }
        }
        catch (SqlPlanningException exception) { throw exception.At(syntax.Location); }
        catch (SqlExecutionException exception) { throw exception.At(syntax.Location); }
        return new SqlBoundRegex(operand, pattern, escape, ignoreCase, negated, effective, syntax.Location);

        SqlBoundExpression BindText(SqlExpression expression, out SqlCollationCandidate candidate)
        {
            var bound = Bind(expression, out candidate, statisticsInput: statisticsInput);
            if (StaticTypeOf(expression) is not (DatabaseType.String or DatabaseType.Character or DatabaseType.Null)
                || bound is SqlBoundParameter { Value: not (null or string or SqlCharacter) })
            { throw new SqlPlanningException("CS02087", ErrorMessages.RegexTextRequired, syntax.Location); }
            return bound;
        }
    }

    private bool TryRegexConstant(SqlBoundExpression expression, out object? value)
    {
        if (!IsRegexConstant(expression)) { value = null; return false; }
        value = EvaluateCore(expression, []);
        return true;
    }

    // Decide independence from rows before evaluating once. Catalog binding can disable
    // ordinary call folding, and must never execute an application callback to classify a pattern.
    private static bool IsRegexConstant(SqlBoundExpression expression)
    {
        RuntimeHelpers.EnsureSufficientExecutionStack();
        switch (expression)
        {
            case SqlBoundConstant or SqlBoundParameter: return true;
            case SqlBoundBinary binary: return IsRegexConstant(binary.Left) && IsRegexConstant(binary.Right);
            case SqlBoundUnary unary: return IsRegexConstant(unary.Operand);
            case SqlBoundIsNull test: return IsRegexConstant(test.Operand);
            case SqlBoundBooleanTest test: return IsRegexConstant(test.Operand);
            case SqlBoundLogical logical: return All(logical.Operands);
            case SqlBoundCoalesce coalesce: return All(coalesce.Arguments);
            case SqlBoundCall call: return SqlStandardLibrary.Contains(call.Function) &&
                call.Function.Volatility == SqlFunctionVolatility.Immutable && All(call.Arguments);
            case SqlBoundCast cast:
                return !cast.Target.IsDomain &&
                    (cast.Casts[(int)cast.SourceType] is not { } conversion || SqlStandardCasts.Contains(conversion)) &&
                    IsRegexConstant(cast.Operand);
            case SqlBoundCase conditional:
                if (conditional.Input is not null && !IsRegexConstant(conditional.Input)) { return false; }
                foreach (var when in conditional.Whens)
                { if (!IsRegexConstant(when.Condition) || !IsRegexConstant(when.Result)) { return false; } }
                return conditional.ElseResult is null || IsRegexConstant(conditional.ElseResult);
            default: return false;
        }

        static bool All(IReadOnlyList<SqlBoundExpression> values)
        {
            for (int index = 0; index < values.Count; index++)
            { if (!IsRegexConstant(values[index])) { return false; } }
            return true;
        }
    }

    private static void ValidateRegexCollation(Collation collation)
    {
        if (!ReferenceEquals(collation, Collation.Binary))
        { throw new SqlPlanningException("CS02088", ErrorMessages.RegexCollationUnsupported); }
    }

    private static string RegexText(object value) => value switch
    {
        string text => text,
        SqlCharacter character => character.Text,
        _ => throw new SqlPlanningException("CS02087", ErrorMessages.RegexTextRequired),
    };

    private object? EvaluateRegex(SqlBoundRegex expression, object?[] row)
    {
        _cancellationToken.ThrowIfCancellationRequested();
        object? value = EvaluateCore(expression.Operand, row);
        object? pattern = EvaluateCore(expression.Pattern, row);
        object? escape = expression.Escape is null ? null : EvaluateCore(expression.Escape, row);
        if (value is null || pattern is null || expression.Escape is not null && escape is null) { return null; }
        try
        {
            var collation = expression.Collation.Resolve(_subqueryValues);
            ValidateRegexCollation(collation);
            var activeCache = SqlJsonPathExecution.ActiveRegexCache;
            // Standalone evaluation, including catalog validation outside a statement, retains no matcher.
            using var standalone = activeCache is null ? new SqlRegexCache(null, 64L * 1024 * 1024, _cancellationToken) : null;
            var cache = activeCache ?? standalone!;
            var compiled = cache.Get(RegexText(pattern), expression.IgnoreCase, escape is null ? null : RegexText(escape), collation);
            // bpchar regex matching includes subject padding. A CHAR pattern coerces to TEXT.
            bool matched = cache.Match(compiled, value is SqlCharacter character ? character.Value : RegexText(value));
            return Box(matched != expression.Negated);
        }
        catch (SqlPlanningException exception) { throw exception.At(expression.Location); }
        catch (SqlExecutionException exception) { throw exception.At(expression.Location); }
    }
}
