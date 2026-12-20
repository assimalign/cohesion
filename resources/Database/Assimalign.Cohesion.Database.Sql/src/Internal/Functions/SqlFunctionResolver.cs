using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

using Assimalign.Cohesion.Database.Sql.Language;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Internal;

/// <summary>
/// Chooses the overload a function call executes, once per statement, the way PostgreSQL's
/// <c>func_get_detail</c> and <c>func_select_candidate</c> do (<c>src/backend/parser/parse_func.c</c>),
/// over a deliberately narrow implicit lattice.
/// </summary>
/// <remarks>
/// <para>
/// <b>By count first.</b> The candidates are the overloads whose parameter count the call's
/// argument count matches, a variadic overload taking any number from its fixed parameters up. A
/// call <c>name(*)</c> matches only an aggregate without parameters, which nothing else calls:
/// <c>COUNT()</c> is not <c>COUNT(*)</c>, as in PostgreSQL. A call no candidate accepts by count is
/// <c>CS01006</c>, the message naming the counts the function accepts and its call forms, as
/// before typed signatures.
/// </para>
/// <para>
/// <b>Then by type.</b> Each candidate costs the sum of its arguments' costs: nothing for an exact
/// type, the number of steps for an implicit widening along INT8 → INT16 → INT32 → INT64 → DECIMAL →
/// FLOAT64, or one step for FLOAT32 → FLOAT64 and CHAR ↔ TEXT (nothing widens to FLOAT32),
/// and more than any widening for a pseudo-type, so a concrete
/// overload is preferred to a polymorphic one. An argument whose type the plan cannot tell — a NULL
/// literal, a NULL parameter — matches any parameter. For built-in numeric signatures DOUBLE
/// is preferred for such inputs. A grouping key or aggregate result retains its source type. Every
/// <see cref="SqlType.AnyElement"/> argument of one candidate must have one type. The unique
/// cheapest candidate wins; none is <c>CS01006</c>, several are <c>CS01008</c> (SQLSTATE
/// 42725). When the candidates by count are a single overload over <see cref="SqlType.Any"/> and at
/// most one <see cref="SqlType.AnyElement"/>, no type is needed
/// and none is computed, so resolving a deep nest of built-in calls stays linear.
/// </para>
/// </remarks>
internal static class SqlFunctionResolver
{
    /// <summary>The cost of a pseudo-type parameter: more than the longest widening.</summary>
    private const int polymorphicCost = 10;

    /// <summary>The implicit widening chain; an argument converts to any type after its own.</summary>
    private static readonly DatabaseType[] _lattice =
        [DatabaseType.Int8, DatabaseType.Int16, DatabaseType.Int32, DatabaseType.Int64, DatabaseType.Decimal, DatabaseType.Float64];

    /// <summary>
    /// Checks that some overload accepts the call's number of arguments, and its <c>*</c>.
    /// </summary>
    /// <param name="name">The function name as written.</param>
    /// <param name="overloads">The name's overloads.</param>
    /// <param name="arguments">The call's arguments.</param>
    /// <exception cref="SqlEvaluationException">No overload accepts them (<c>CS01006</c>).</exception>
    internal static void CheckArity(string name, SqlFunction[] overloads, IReadOnlyList<SqlExpression> arguments)
    {
        foreach (var overload in overloads)
        {
            if (AcceptsShape(overload, arguments))
            {
                return;
            }
        }

        throw SqlEvaluationException.FunctionSignatureMismatch(name, DescribeArity(overloads), DescribeArguments(arguments), Usage(overloads));
    }

    /// <summary>
    /// Whether choosing among the call's candidates needs its arguments' types: anything but one
    /// candidate over <see cref="SqlType.Any"/> and at most one <see cref="SqlType.AnyElement"/>.
    /// </summary>
    /// <param name="overloads">The name's overloads.</param>
    /// <param name="arguments">The call's arguments.</param>
    /// <returns><see langword="true"/> when <see cref="Choose"/> needs the argument types.</returns>
    internal static bool NeedsArgumentTypes(SqlFunction[] overloads, IReadOnlyList<SqlExpression> arguments)
    {
        if (IsStarCall(arguments))
        {
            return false; // name(*) has one candidate, the parameterless aggregate, and no value to type
        }

        SqlFunction? candidate = null;
        foreach (var overload in overloads)
        {
            if (!AcceptsShape(overload, arguments))
            {
                continue;
            }
            if (candidate is not null)
            {
                return true;
            }

            candidate = overload;
        }

        if (candidate is null)
        {
            return false;
        }

        if (candidate is SqlBuiltinScalarFunction) { return true; }

        int elements = 0;
        for (int index = 0; index < arguments.Count; index++)
        {
            var parameter = candidate.ParameterAt(index);
            if (ReferenceEquals(parameter, SqlType.AnyElement))
            {
                elements++;
            }
            else if (!ReferenceEquals(parameter, SqlType.Any))
            {
                return true;
            }
        }

        return elements > 1;
    }

    // A FROM call retains unknown literals until its known argument types have
    // eliminated incompatible and more expensive alternatives. Only then can
    // a surviving string-category candidate win an unknown position.
    internal static void PreferStringInputs(SqlFunction[] overloads, IReadOnlyList<SqlExpression> arguments,
        DatabaseType[] types, SqlExpressionEvaluator scope)
    {
        int best = int.MaxValue;
        var preferred = new bool[types.Length];
        foreach (var overload in overloads)
        {
            if (!AcceptsShape(overload, arguments)) { continue; }
            int cost = Cost(overload, types, arguments, scope);
            if (cost < 0 || cost > best) { continue; }
            if (cost < best) { Array.Clear(preferred); best = cost; }
            for (int i = 0; i < types.Length; i++)
            {
                if (types[i] == DatabaseType.Null && HasParameterAt(overload, i) &&
                    overload.ParameterAt(i).Storage.Type is DatabaseType.String or DatabaseType.Character)
                { preferred[i] = true; }
            }
        }
        for (int i = 0; i < types.Length; i++)
        { if (preferred[i]) { types[i] = DatabaseType.String; } }
    }

    /// <summary>Chooses the overload a call executes; <see cref="CheckArity"/> passed.</summary>
    /// <param name="name">The function name as written.</param>
    /// <param name="overloads">The name's overloads.</param>
    /// <param name="arguments">The call's arguments.</param>
    /// <param name="types">
    /// The arguments' static types (<see cref="DatabaseType.Null"/> when the plan cannot tell), or
    /// empty when <see cref="NeedsArgumentTypes"/> said none are needed.
    /// </param>
    /// <param name="scope">Resolves element types for array parameters.</param>
    /// <returns>The overload.</returns>
    /// <exception cref="SqlEvaluationException">
    /// No overload accepts the argument types (<c>CS01006</c>), or several accept them equally well (<c>CS01008</c>).
    /// </exception>
    internal static SqlFunction Choose(string name, SqlFunction[] overloads, IReadOnlyList<SqlExpression> arguments, ReadOnlySpan<DatabaseType> types, SqlExpressionEvaluator scope)
    {
        SqlFunction? best = null;
        SqlFunction? tie = null;
        int bestCost = int.MaxValue;
        foreach (var overload in overloads)
        {
            if (!AcceptsShape(overload, arguments))
            {
                continue;
            }

            int cost = Cost(overload, types, arguments, scope);
            if (cost < 0)
            {
                continue;
            }
            if (cost < bestCost)
            {
                best = overload;
                tie = null;
                bestCost = cost;
            }
            else if (cost == bestCost)
            {
                tie ??= overload;
            }
        }

        if (best is null)
        {
            throw SqlEvaluationException.FunctionArgumentTypeMismatch(name, DescribeTypes(types), Usage(overloads));
        }
        if (tie is not null)
        {
            throw SqlEvaluationException.AmbiguousFunctionCall(name, DescribeTypes(types), string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.AmbiguousOverloadPair, best, tie));
        }

        return best;
    }

    /// <summary>The static type of a call's result: its declared type, or the rule its function types it by.</summary>
    /// <param name="function">The function the call resolved to.</param>
    /// <param name="types">The arguments' static types; empty when they were not computed.</param>
    /// <returns>The result type; <see cref="DatabaseType.Null"/> when the plan cannot tell.</returns>
    internal static DatabaseType ResultType(SqlFunction function, ReadOnlySpan<DatabaseType> types)
    {
        if (function is SqlBuiltinScalarFunction builtin) { return builtin.ResultType(types); }
        var returnType = function.ReturnType;
        if (!returnType.IsPseudo)
        {
            return returnType.Storage.Type;
        }

        // AnyElement: the type of the AnyElement arguments, which Cost unified.
        var element = DatabaseType.Null;
        for (int index = 0; index < types.Length && element == DatabaseType.Null; index++)
        {
            if (HasParameterAt(function, index) && ReferenceEquals(function.ParameterAt(index), SqlType.AnyElement))
            {
                element = types[index];
            }
        }

        return element;
    }

    /// <summary>The storage type each argument converts to before the call, or null when none converts.</summary>
    /// <param name="function">The function the call resolved to.</param>
    /// <param name="count">The number of arguments.</param>
    /// <returns>
    /// The target per argument, <see cref="DatabaseType.Null"/> for a pseudo-type parameter, which
    /// takes the value as it is. Null when the function takes all values as supplied.
    /// </returns>
    internal static DatabaseType[]? CoercionTargets(SqlFunction function, int count)
    {
        if (function.VariadicParameter is null)
        {
            // Fixed by the signature, so computed once with the function and shared by every call;
            // the array is never written after that.
            return function.FixedCoercionTargets;
        }

        return ComputeCoercionTargets(function, count);
    }

    /// <summary>The storage type each of a number of arguments converts to; see <see cref="CoercionTargets"/>.</summary>
    /// <param name="function">The function.</param>
    /// <param name="count">The number of arguments.</param>
    /// <returns>The targets, or null when the function takes all values as supplied.</returns>
    internal static DatabaseType[]? ComputeCoercionTargets(SqlFunction function, int count)
    {
        // Exact SUM and AVG widen integers inside the accumulator. Preserve their
        // original widths in DISTINCT keys, ordered inputs and spill records.
        if (function is SqlSumFunction { IsFloating: false }) { return null; }
        DatabaseType[]? targets = null;
        for (int index = 0; index < count; index++)
        {
            var parameter = function.ParameterAt(index);
            if (!parameter.IsPseudo)
            {
                targets ??= new DatabaseType[count];
                targets[index] = parameter.Storage.Type;
            }
        }

        return targets;
    }

    /// <summary>
    /// Converts an argument to its parameter's storage type before the call: a widening along the
    /// lattice, or an integer narrowing that keeps the value (an integer literal the planner typed
    /// by its magnitude, <c>5</c> for an INTEGER parameter).
    /// </summary>
    /// <param name="value">The argument.</param>
    /// <param name="target">The parameter's storage type.</param>
    /// <param name="function">The function, for the message.</param>
    /// <param name="index">The argument's position, for the message.</param>
    /// <returns>The converted argument; CHAR always applies its declared width, even when the storage type already matches.</returns>
    /// <exception cref="OverflowException">An integer does not fit the parameter's type; the evaluator codes it <c>CS02002</c>.</exception>
    /// <exception cref="DatabaseException">The value's type does not convert to the parameter's.</exception>
    internal static SqlValue Coerce(in SqlValue value, DatabaseType target, SqlFunction function, int index)
    {
        if (SqlSpatialModifier.IsSpatial(target) && value.Type == DatabaseType.String)
        {
            return SqlValue.FromObject(SqlSpatial.Input(value.AsString(), target));
        }
        if (target == DatabaseType.Array && !value.IsNull)
        {
            var type = function.ParameterAt(index).Storage;
            object input = value.ToObject()!;
            if (input is SqlArray array && SqlExpressionEvaluator.SameOutputTypeInfo(array.Element, type.ElementType))
            { return value; }
            return SqlValue.FromObject(SqlArray.ConvertTo(input, type, explicitCast: false));
        }
        if (target == DatabaseType.Character && value.Type is DatabaseType.String or DatabaseType.Character)
        {
            return SqlValue.FromObject(SqlCastConverter.ApplyModifiers(value.AsString(), function.ParameterAt(index).Storage));
        }

        if (target == DatabaseType.JsonBinary && value.Type == DatabaseType.Binary)
        {
            return SqlValue.FromObject(SqlJsonbValue.Normalize(value.ToObject()!));
        }
        if (target == DatabaseType.Binary && value.Type == DatabaseType.JsonBinary)
        {
            return SqlValue.FromBinary((byte[])((SqlJsonbValue)value.ToObject()!).Text.Clone());
        }
        if (value.IsNull || value.Type == target
            || target == DatabaseType.Json && value.Type == DatabaseType.String)
        {
            return value;
        }

        if (target == DatabaseType.String && value.Type == DatabaseType.Character)
        {
            return SqlValue.FromString(value.AsString().TrimEnd(' '));
        }
        if (IsExactInteger(value.Type))
        {
            long number = value.Type switch
            {
                DatabaseType.Int8 => value.AsSByte(),
                DatabaseType.Int16 => value.AsInt16(),
                DatabaseType.Int32 => value.AsInt32(),
                _ => value.AsInt64(),
            };
            try
            {
                switch (target)
                {
                    case DatabaseType.Int8: return SqlValue.FromSByte(checked((sbyte)number));
                    case DatabaseType.Int16: return SqlValue.FromInt16(checked((short)number));
                    case DatabaseType.Int32: return SqlValue.FromInt32(checked((int)number));
                    case DatabaseType.Int64: return SqlValue.FromInt64(number);
                    case DatabaseType.Decimal: return SqlValue.FromDecimal(number);
                    case DatabaseType.Float64: return SqlValue.FromDouble(number);
                }
            }
            catch (OverflowException exception)
            {
                throw new OverflowException(
                    string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.SqlFunctionResolverCoerceOverflow, SqlType.NameOf(value.Type), number.ToString(CultureInfo.InvariantCulture), index + 1, function.Name, SqlType.NameOf(target)), exception);
            }
        }
        else if (value.Type == DatabaseType.Decimal && target == DatabaseType.Float64)
        {
            return SqlValue.FromDouble((double)value.AsDecimal());
        }
        else if (value.Type == DatabaseType.Float32 && target == DatabaseType.Float64)
        {
            return SqlValue.FromDouble(value.AsSingle());
        }

        throw DatabaseException.CreateEngineFailure(SqlExecutionException.DatatypeMismatchCode,
            string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.SqlFunctionResolverCoerceDatabase, function.Name, function.ParameterAt(index).Name, index + 1, SqlType.NameOf(value.Type)));
    }

    /// <summary>
    /// Converts a function's result of another type to its declared type along an implicit
    /// widening (INTEGER to BIGINT, REAL to DOUBLE, ...), which loses nothing.
    /// </summary>
    /// <param name="value">The result, not NULL.</param>
    /// <param name="target">The declared storage type.</param>
    /// <param name="function">The function.</param>
    /// <param name="widened">The converted result.</param>
    /// <returns><see langword="false"/> when the result's type does not widen to the declared one.</returns>
    internal static bool TryWiden(in SqlValue value, DatabaseType target, SqlFunction function, out SqlValue widened)
    {
        if (Distance(value.Type, target) <= 0)
        {
            widened = default;
            return false;
        }

        widened = target == DatabaseType.Character
            ? SqlValue.FromObject(SqlCastConverter.ApplyModifiers(value.AsString(), function.ReturnType.Storage))
            : Coerce(value, target, function, 0); // numeric widenings never overflow
        return true;
    }

    /// <summary>Whether an argument position has a parameter: always for a variadic function; the <c>*</c> of <c>name(*)</c> has none.</summary>
    private static bool HasParameterAt(SqlFunction function, int index)
        => index < function.ParameterTypes.Length || function.VariadicParameter is not null;

    /// <summary>Whether a call is <c>name(*)</c>.</summary>
    /// <param name="arguments">The call's arguments.</param>
    /// <returns><see langword="true"/> when <c>*</c> is the only argument.</returns>
    internal static bool IsStarCall(IReadOnlyList<SqlExpression> arguments)
        => arguments.Count == 1 && arguments[0] is SqlStarExpression;

    /// <summary>Whether an overload accepts the call's number of arguments and its <c>*</c>.</summary>
    /// <param name="overload">The overload.</param>
    /// <param name="arguments">The call's arguments.</param>
    /// <returns><see langword="true"/> when the overload is a candidate for the call by its shape.</returns>
    internal static bool AcceptsShape(SqlFunction overload, IReadOnlyList<SqlExpression> arguments)
    {
        bool parameterless = overload.ParameterTypes.Length == 0 && overload.VariadicParameter is null;
        if (IsStarCall(arguments))
        {
            return parameterless && overload.Kind == SqlFunctionKind.Aggregate;
        }
        for (int index = 0; index < arguments.Count; index++)
        {
            if (arguments[index] is SqlStarExpression)
            {
                return false;
            }
        }

        // A parameterless aggregate is called as name(*), never name().
        return !(arguments.Count == 0 && parameterless && overload.Kind == SqlFunctionKind.Aggregate)
            && overload.AcceptsCount(arguments.Count);
    }

    /// <summary>
    /// A candidate's cost for the argument types, or -1 when it does not accept them. A variadic
    /// candidate costs one more, so an overload of exactly the call's count is preferred to it.
    /// </summary>
    private static int Cost(SqlFunction overload, ReadOnlySpan<DatabaseType> types, IReadOnlyList<SqlExpression> arguments, SqlExpressionEvaluator scope)
    {
        // SUM and AVG use the floating overloads only for their own input type.
        // Integers widen to NUMERIC and an untyped NULL retains the NUMERIC result.
        if (overload is SqlSumFunction { IsFloating: true } && types[0] != overload.ParameterAt(0).Storage.Type) { return -1; }
        // PostgreSQL has separate exact and floating statistical overloads. Exact
        // integers stay numeric; an untyped NULL chooses the preferred double overload.
        if (overload is SqlStatisticsFunction statistics && types.Length == 1 && !statistics.AcceptsInput(types[0])) { return -1; }
        if (overload is SqlBuiltinScalarFunction builtin && !builtin.AcceptsTypes(types)) { return -1; }
        // PostgreSQL selects the flags overload for an unknown fourth argument.
        if (overload is SqlRegexpFunction { Name: "REGEXP_REPLACE", FlagsIndex: -1 } &&
            types.Length == 4 && types[3] == DatabaseType.Null) { return -1; }
        int cost = overload.VariadicParameter is null ? 0 : 1;
        var element = DatabaseType.Null;
        for (int index = 0; index < types.Length && HasParameterAt(overload, index); index++)
        {
            var parameter = overload.ParameterAt(index);
            var argument = types[index];
            if (parameter.IsPseudo)
            {
                if (ReferenceEquals(parameter, SqlType.AnyElement) && argument != DatabaseType.Null)
                {
                    if (element != DatabaseType.Null && element != argument)
                    {
                        return -1;
                    }

                    element = argument;
                }
                else if (ReferenceEquals(parameter, SqlType.AnyNumeric) && argument != DatabaseType.Null && !IsNumeric(argument))
                {
                    return -1;
                }

                cost += polymorphicCost;
                continue;
            }
            if (argument == DatabaseType.Null)
            {
                // Both spatial overloads return NULL for all-NULL inputs.
                if (overload is SqlBuiltinScalarFunction && parameter == SqlType.Geography) { cost++; }
                // DOUBLE is the preferred numeric input for an untyped built-in argument.
                if (overload is SqlBuiltinScalarFunction && IsNumeric(parameter.Storage.Type) && parameter != SqlType.Double) { cost++; }
                continue;
            }

            // Fold the sign into an integer literal before matching built-in signatures.
            if (overload is SqlRegexpFunction or SqlBuiltinScalarFunction && argument == DatabaseType.Int64 &&
                SqlExpressionEvaluator.TrySignedIntegerLiteral(arguments[index], out _)) { argument = DatabaseType.Int32; }

            if (SqlSpatialModifier.IsSpatial(parameter.Storage.Type) && arguments[index] is SqlLiteralExpression { LiteralType: SqlLiteralType.String })
            {
                cost += parameter == SqlType.Geometry ? 1 : 2;
                continue;
            }
            if (parameter == SqlType.RankWeights && arguments[index] is SqlLiteralExpression { LiteralType: SqlLiteralType.String }) { continue; }
            if (parameter.Storage.ElementType is { } target)
            {
                if (arguments[index] is SqlLiteralExpression { LiteralType: SqlLiteralType.String })
                { cost++; continue; }
                if (argument != DatabaseType.Array || scope.ElementOf(arguments[index]) is not { } source)
                { return -1; }
                // Rank reads numeric weights as REAL. Keep this conversion local
                // to the rank signatures so ordinary array overloads still use Distance.
                if (parameter == SqlType.RankWeights && IsNumeric(source.Type)) { continue; }
                int widening = Distance(source.Type, target.Type);
                if (widening < 0) { return -1; }
                cost += widening;
                continue;
            }
            int distance = Distance(argument, parameter.Storage.Type);
            if (distance < 0)
            {
                return -1;
            }

            cost += distance;
        }

        return cost;
    }

    /// <summary>
    /// Whether a parameter takes an argument of a storage type: a pseudo-type that admits it, the
    /// same storage type, or one it widens to implicitly. A domain's check is held to it.
    /// </summary>
    /// <param name="parameter">The parameter's type.</param>
    /// <param name="argument">The argument's storage type.</param>
    /// <returns><see langword="true"/> when a call with the argument would resolve to the parameter.</returns>
    internal static bool AcceptsType(SqlType parameter, DatabaseType argument)
        => parameter.IsPseudo
            ? !ReferenceEquals(parameter, SqlType.AnyNumeric) || IsNumeric(argument)
            : Distance(argument, parameter.Storage.Type) >= 0;

    /// <summary>The steps of an implicit widening, 0 for the same type, -1 when there is none.</summary>
    private static int Distance(DatabaseType from, DatabaseType to)
    {
        if (from == to)
        {
            return 0;
        }
        if (from is DatabaseType.String or DatabaseType.Character && to is DatabaseType.String or DatabaseType.Character) { return 1; }
        if (from == DatabaseType.Float32)
        {
            // REAL widens to DOUBLE, losslessly, and to nothing else (PostgreSQL's implicit
            // float4 → float8). Nothing widens to REAL: every other conversion to it loses digits.
            return to == DatabaseType.Float64 ? 1 : -1;
        }

        int source = Array.IndexOf(_lattice, from);
        int target = Array.IndexOf(_lattice, to);
        return source >= 0 && target > source ? target - source : -1;
    }

    private static bool IsExactInteger(DatabaseType type)
        => type is DatabaseType.Int8 or DatabaseType.Int16 or DatabaseType.Int32 or DatabaseType.Int64;

    internal static bool IsNumeric(DatabaseType type)
        => IsExactInteger(type) || type is DatabaseType.Float32 or DatabaseType.Float64 or DatabaseType.Decimal;

    /// <summary>The call forms of every overload, as a diagnostic lists them: <c>COUNT(*) or COUNT(value)</c>.</summary>
    private static string Usage(SqlFunction[] overloads) => string.Join(" or ", overloads.Select(overload => overload.Usage).Distinct());

    /// <summary>
    /// Describes the argument counts the overloads accept, as a diagnostic words them: for example
    /// <c>exactly 1 argument</c>, <c>1 or more arguments</c>, <c>1 to 3 arguments</c> or
    /// <c>exactly 1 argument or '*'</c>.
    /// </summary>
    internal static string DescribeArity(SqlFunction[] overloads)
    {
        var counts = new SortedSet<int>();
        int? variadic = null;
        bool star = false;
        foreach (var overload in overloads)
        {
            int fixedCount = overload.ParameterTypes.Length;
            if (overload.VariadicParameter is not null)
            {
                variadic = Math.Min(variadic ?? int.MaxValue, fixedCount);
            }
            else if (fixedCount == 0 && overload.Kind == SqlFunctionKind.Aggregate)
            {
                star = true;
            }
            else
            {
                counts.Add(fixedCount);
            }
        }
        if (variadic is int fewest)
        {
            counts.RemoveWhere(count => count >= fewest);
        }

        string text;
        if (counts.Count == 0)
        {
            text = variadic switch
            {
                null => string.Empty,
                0 => ErrorMessages.AnyArgumentCount,
                int minimum => string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.MinimumArgumentCount, Count(minimum)),
            };
        }
        else if (counts.Count == 1 && variadic is null)
        {
            int only = counts.Min;
            text = only == 0 ? ErrorMessages.NoArgumentsExpected : string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.ExactArgumentCount, Count(only), (only == 1 ? ErrorMessages.ExpectedArgumentSingular : ErrorMessages.ExpectedArgumentPlural));
        }
        else
        {
            var listed = counts.Select(Count).ToList();
            if (variadic is null && counts.Max - counts.Min + 1 == counts.Count)
            {
                text = string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.ArgumentCountRange, listed[0], listed[^1]);
            }
            else
            {
                if (variadic is int minimum)
                {
                    listed.Add(string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.MinimumArgumentCountFragment, Count(minimum)));
                }

                text = string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.ListedArgumentCounts, string.Join(", ", listed.Take(listed.Count - 1)), listed[^1]);
            }
        }

        if (!star)
        {
            return text;
        }

        return text.Length == 0 ? ErrorMessages.StarOnlyExpected : string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.AlternativeStarExpected, text);

        static string Count(int count) => count.ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>Describes what a call passed, as a diagnostic words it.</summary>
    /// <param name="arguments">The call's arguments.</param>
    /// <returns>
    /// <c>'*'</c> when <c>*</c> is the only argument, <c>none</c>, the number of arguments, or for
    /// example <c>2 arguments including '*'</c> when a <c>*</c> is one of several.
    /// </returns>
    internal static string DescribeArguments(IReadOnlyList<SqlExpression> arguments)
    {
        string count = arguments.Count.ToString(CultureInfo.InvariantCulture);
        bool star = false;
        for (int index = 0; index < arguments.Count; index++)
        {
            star |= arguments[index] is SqlStarExpression;
        }

        return arguments.Count switch
        {
            0 => ErrorMessages.NoArgumentsReceived,
            1 when star => "'*'",
            _ when star => string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.StarArgumentCountReceived, count),
            _ => count,
        };
    }

    private static string DescribeTypes(ReadOnlySpan<DatabaseType> types)
    {
        var text = new StringBuilder();
        for (int index = 0; index < types.Length; index++)
        {
            text.Append(index == 0 ? string.Empty : ", ").Append(SqlType.NameOf(types[index]));
        }

        return text.ToString();
    }
}
