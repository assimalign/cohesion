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
            if (effective.IsFixed) { SqlRegexCache.ValidateCollation(effective.Resolve(null)); }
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

    [MethodImpl(MethodImplOptions.NoInlining)]
    private SqlBoundExpression BindRegexpFunction(SqlFunctionCallExpression syntax, SqlRegexpFunction function,
        SqlBoundExpression[] arguments, SqlBoundCollation collation, bool fixedArguments, bool parameterDependent)
    {
        var bound = new SqlBoundRegexpCall(function, arguments, collation, _functions.Database, _cancellationToken,
            _functions.TransactionStart, syntax.Location);
        try
        {
            // Fully fixed calls also check the work and output bounds before opening the scan.
            // Persisted definitions retain the call so execution uses the next statement's grant.
            if (function.ReturnType.Storage.Type != DatabaseType.Array &&
                collation.IsFixed && Array.TrueForAll(arguments, static value => IsRegexConstant(value, scalar: true)))
            {
                object? result = EvaluateCall(bound, []);
                if (fixedArguments && (_foldConstants || _validatingIgnoredIdentityInput))
                { return parameterDependent ? new SqlBoundParameterConstant(result) : new SqlBoundConstant(result); }
                return bound;
            }

            ValidateRegexArguments(function.Name, arguments, collation, function.FlagsIndex, function.Positions, function);
            return bound;
        }
        catch (SqlPlanningException exception) { throw exception.At(syntax.Location); }
        catch (SqlExecutionException exception) { throw exception.At(syntax.Location); }
    }

    internal void ValidateRegexScan(SqlFunctionCallExpression call, string name, SqlBoundExpression[] arguments,
        SqlBoundCollation collation)
    {
        try { ValidateRegexArguments(name, arguments, collation, arguments.Length == 3 ? 2 : -1, true, null); }
        catch (SqlPlanningException exception) { throw exception.At(call.Location); }
        catch (SqlExecutionException exception) { throw exception.At(call.Location); }
    }

    private void ValidateRegexArguments(string name, SqlBoundExpression[] arguments, SqlBoundCollation collation,
        int flagsIndex, bool positions, SqlRegexpFunction? function)
    {
        // Array and set functions construct their outputs using the executing statement's
        // grant. Check literal patterns here without reading any parameter values.
        bool deferParameters = function is null || function.ReturnType.Storage.Type == DatabaseType.Array;
        var fixedValues = new object?[arguments.Length];
        for (int index = 0; index < arguments.Length; index++)
        {
            if (deferParameters && HasRegexParameter(arguments[index])) { continue; }
            if (!TryRegexConstant(arguments[index], out var value, scalar: true)) { continue; }
            if (value is null) { return; }
            fixedValues[index] = deferParameters && value is SqlEnumValue label ? label.Label.Text : value;
        }
        if (collation.IsFixed) { SqlRegexCache.ValidateCollation(collation.Resolve(null)); }
        for (int index = 2; index < arguments.Length; index++)
        {
            if (fixedValues[index] is { } value && function?.ParameterAt(index) == SqlType.Integer)
            { function.ValidateNumber(index, Convert.ToInt32(value, System.Globalization.CultureInfo.InvariantCulture)); }
        }
        object? flags = flagsIndex < 0 ? null : fixedValues[flagsIndex];
        var options = flags is null ? default : SqlRegexOptions.Parse(RegexText(flags), name);
        if (fixedValues[1] is { } patternValue)
        {
            string pattern = RegexText(patternValue);
            // A row-dependent flag string may select quoted or expanded syntax. Only
            // the raw limit is independent of that choice.
            if (pattern.Length > SqlRegexPattern.MaxLength) { throw SqlRegexPattern.TooComplex(); }
            if (flagsIndex < 0 || flags is not null)
            {
                if (SqlJsonPathExecution.ActiveRegexCache is { } cache) { cache.GetScalar(pattern, options, positions); }
                else { SqlRegexPattern.Compile(pattern, options.IgnoreCase, null, scalarOptions: options, positions: positions); }
            }
        }
    }

    private static bool HasRegexParameter(SqlBoundExpression expression)
    {
        RuntimeHelpers.EnsureSufficientExecutionStack();
        if (expression is SqlBoundParameter or SqlBoundParameterConstant) { return true; }
        foreach (var child in SqlPlanExecutor.BoundChildren(expression))
        { if (HasRegexParameter(child)) { return true; } }
        return false;
    }

    private object? EvaluateRegexpCall(SqlBoundRegexpCall call, object?[] row)
    {
        try { return EvaluateCall(call, row); }
        catch (SqlPlanningException exception) { throw exception.At(call.Location); }
        catch (SqlExecutionException exception) { throw exception.At(call.Location); }
    }

    private bool TryRegexConstant(SqlBoundExpression expression, out object? value, bool scalar = false)
    {
        if (!IsRegexConstant(expression, scalar)) { value = null; return false; }
        value = EvaluateCore(expression, []);
        return true;
    }

    // Decide independence from rows before evaluating once. Catalog binding can disable
    // ordinary call folding, and must never execute an application callback to classify a pattern.
    private static bool IsRegexConstant(SqlBoundExpression expression, bool scalar)
    {
        RuntimeHelpers.EnsureSufficientExecutionStack();
        switch (expression)
        {
            case SqlBoundConstant or SqlBoundParameter: return true;
            case SqlBoundBinary binary: return IsRegexConstant(binary.Left, scalar) && IsRegexConstant(binary.Right, scalar);
            case SqlBoundUnary unary: return IsRegexConstant(unary.Operand, scalar);
            case SqlBoundIsNull test: return IsRegexConstant(test.Operand, scalar);
            case SqlBoundBooleanTest test: return IsRegexConstant(test.Operand, scalar);
            case SqlBoundLogical logical: return All(logical.Operands, scalar);
            case SqlBoundCoalesce coalesce: return All(coalesce.Arguments, scalar);
            case SqlBoundCall call: return SqlStandardLibrary.Contains(call.Function) &&
                call.Function.Volatility == SqlFunctionVolatility.Immutable && All(call.Arguments, scalar);
            case SqlBoundCast cast:
                return !cast.Target.IsDomain && cast.SourceType != DatabaseType.Array &&
                    (cast.Casts[(int)cast.SourceType] is not { } conversion || SqlStandardCasts.Contains(conversion)) &&
                    IsRegexConstant(cast.Operand, scalar);
            case SqlBoundCase conditional:
                if (conditional.Input is not null && !IsRegexConstant(conditional.Input, scalar)) { return false; }
                foreach (var when in conditional.Whens)
                { if (!IsRegexConstant(when.Condition, scalar) || !IsRegexConstant(when.Result, scalar)) { return false; } }
                return conditional.ElseResult is null || IsRegexConstant(conditional.ElseResult, scalar);
            case SqlBoundSpecialForm or SqlBoundJsonAccess or SqlBoundIsJson or SqlBoundRegex or SqlBoundLike or
                SqlBoundBitwise or SqlBoundDistinct or SqlBoundBetween or SqlBoundIn when scalar:
            case SqlBoundJsonFunction json when scalar && !json.Conversion.Target.IsDomain &&
                Array.TrueForAll(json.Conversion.Casts, static cast => cast is null || SqlStandardCasts.Contains(cast)):
                // These forms compute solely from their children. SQL/JSON RETURNING
                // additionally dispatches a conversion that must belong to the standard library.
                foreach (var child in SqlPlanExecutor.BoundChildren(expression))
                { if (!IsRegexConstant(child, scalar)) { return false; } }
                return true;
            default: return false;
        }

        static bool All(IReadOnlyList<SqlBoundExpression> values, bool scalar)
        {
            for (int index = 0; index < values.Count; index++)
            { if (!IsRegexConstant(values[index], scalar)) { return false; } }
            return true;
        }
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
            SqlRegexCache.ValidateCollation(collation);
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
