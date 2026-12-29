using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.CompilerServices;

using Assimalign.Cohesion.Database.Sql.Language;
using Assimalign.Cohesion.Database.Sql.Language.Internal;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal sealed partial class SqlExpressionEvaluator
{
    /// <summary>
    /// Resolves a call against the engine's function catalog, once per statement: the overload whose
    /// parameters the call's argument count and static types match best (<see cref="SqlFunctionResolver"/>).
    /// </summary>
    /// <param name="call">The call.</param>
    /// <returns>The overload; null when the catalog has no function of the call's name.</returns>
    /// <exception cref="SqlEvaluationException">
    /// No overload accepts the call (<c>CS01006</c>), or several accept it equally well (<c>CS01008</c>).
    /// </exception>
    internal SqlFunction? ResolveFunction(SqlFunctionCallExpression call)
    {
        if (SqlSequenceExecution.IsFunction(call.FunctionName))
        {
            SqlSequenceExecution.CheckCall(call);
            if (call.Arguments.Count > 0 && StaticTypeOf(call.Arguments[0]) is not
                (DatabaseType.Null or DatabaseType.String or DatabaseType.Character or DatabaseType.Int8 or DatabaseType.Int16 or DatabaseType.Int32 or DatabaseType.Int64))
            { throw SqlEvaluationException.FunctionArgumentTypeMismatch(call.FunctionName, StaticTypeOf(call.Arguments[0]).ToString(), "sequence name or integer object id"); }
        }
        if (SqlStandardLibrary.IsGrouping(call.FunctionName)) { return null; }
        // A MERGE action slot has its own type; an application function with the same
        // spelling must not supply its arity, length or domain metadata.
        if (_projectionSources?.ContainsKey(call) == true &&
            call.FunctionName.Equals("MERGE_ACTION", StringComparison.OrdinalIgnoreCase)) { return null; }
        if (!TryGetCallOverloads(call, out var overloads))
        {
            return null;
        }

        // A call typed earlier as another call's argument resolved the same way; one that failed
        // there resolves again, so the failure is raised here.
        var resolved = TryGetTypedCall(call, out var typed) && typed.Function is { } function ? function : Resolve(call, overloads);
        if (resolved is SqlBuiltinScalarFunction { Name: "DATE_TRUNC" })
        {
            var field = Bind(call.Arguments[0]);
            if (field is SqlBoundConstant { FoldedFrom: null } or SqlBoundParameter &&
                Evaluate(field, []) is string text &&
                !SqlTemporalFunctions.AcceptsTruncation(text, StaticTypeOf(call.Arguments[1])))
            {
                throw SqlEvaluationException.FunctionArgumentTypeMismatch(call.FunctionName, text, "DATE_TRUNC(compatible field, temporal)");
            }
        }
        RecordViewCall(call, resolved);
        return resolved;
    }

    private void RecordViewCall(SqlFunctionCallExpression call, SqlFunction function, bool from = false)
    {
        if (!from && function is SqlExpressionFunction { ResultSet: not null })
        { throw new SqlPlanningException("CS01094", ErrorMessages.TableFunctionScalar, call.Location); }
        SqlStatementBinding.Function(function);
        if (function is SqlExpressionFunction sql) { sql.Nesting.ValidateCall(call); }
        if (_functions.ViewCalls is SqlViewCallCapture capture) { capture[call] = SqlDefinitionBinder.Key(function); }
    }

    internal void PinFunction(SqlFunctionCallExpression call, string identity)
    {
        var functions = new List<SqlFunction>();
        foreach (var candidate in _functions.Catalog.GetOverloads(call.FunctionName))
        {
            if (SqlDefinitionBinder.Key(candidate).Equals(identity, StringComparison.OrdinalIgnoreCase))
            {
                functions.Add(candidate);
            }
        }
        var typing = _typing ??= new SqlTypingMemory(null);
        (typing.RecordedCalls ??= new(ReferenceEqualityComparer.Instance)).Add(call, (identity, functions.ToArray()));
    }

    internal string? RecordedIdentity(SqlFunctionCallExpression call)
        => _typing?.RecordedCalls is { } calls && calls.TryGetValue(call, out var recorded) ? recorded.Identity : null;

    private bool TryGetCallOverloads(SqlFunctionCallExpression call, out SqlFunction[] overloads)
    {
        if (_typing?.RecordedCalls is { } calls && calls.TryGetValue(call, out var recorded))
        {
            overloads = recorded.Functions;
            return overloads.Length != 0;
        }
        if (_functions.ViewCalls is { } pins && pins is not SqlViewCallCapture && pins.TryGetValue(call, out var identity))
        {
            overloads = [.. _functions.Catalog.GetOverloads(call.FunctionName).FindAll(function =>
                SqlDefinitionBinder.Key(function).Equals(identity, StringComparison.OrdinalIgnoreCase))];
            if (overloads.Length == 0) { throw new SqlPlanningException("CS01009", ErrorMessages.ViewFunctionMissing, call.Location); }
            return true;
        }
        return _functions.Catalog.TryGetOverloads(call.FunctionName, out overloads!);
    }

    /// <summary>
    /// Checks the argument count of a special form and rejects star arguments.
    /// </summary>
    /// <param name="call">The call to check.</param>
    /// <exception cref="SqlEvaluationException">The call has an invalid signature (<c>CS01006</c>).</exception>
    internal static void CheckEvaluatorForm(SqlFunctionCallExpression call)
    {
        var arguments = call.Arguments;
        bool star = false;
        for (int index = 0; index < arguments.Count; index++)
        {
            star |= arguments[index] is SqlStarExpression;
        }
        bool variadic = SqlStandardLibrary.IsCommonTypeForm(call.FunctionName);
        if (arguments.Count == 0 || star || !variadic && arguments.Count != 2)
        {
            string usage = variadic ? call.FunctionName.ToUpperInvariant() + "(value [, value ...])" :
                call.FunctionName.Equals("EXTRACT", StringComparison.OrdinalIgnoreCase) ? "EXTRACT(field FROM temporal)" : "NULLIF(value, value)";
            throw SqlEvaluationException.FunctionSignatureMismatch(call.FunctionName,
                variadic ? ErrorMessages.OneOrMoreArgumentsExpected : ErrorMessages.TwoArgumentsExpected,
                SqlFunctionResolver.DescribeArguments(arguments), usage);
        }
    }

    /// <summary>
    /// Binds an aggregate call's arguments over the input row, with the collation the call's input
    /// compares under: no argument for <c>name(*)</c>, whose collation is still resolved, as
    /// <c>COUNT(*)</c>'s always was.
    /// </summary>
    /// <param name="arguments">The call's arguments.</param>
    /// <param name="collation">The collation the arguments' values compare under.</param>
    /// <param name="statisticsInput">Whether to normalize every numeric CASE/COALESCE boundary.</param>
    /// <param name="alternativeTypes">Resolved alternative types for NULLIF's first operand, when applicable.</param>
    /// <param name="jsonPosition">Whether to report JSON operand signature errors.</param>
    /// <param name="requiresCollation">Whether the operation compares its inputs.</param>
    /// <param name="comparison">Whether a bare input needs only its comparison identity.</param>
    /// <returns>The bound arguments.</returns>
    internal SqlBoundExpression[] BindArguments(IReadOnlyList<SqlExpression> arguments, out SqlBoundCollation collation, bool statisticsInput = false,
        Dictionary<SqlExpression, DatabaseType>? alternativeTypes = null, bool jsonPosition = false, bool requiresCollation = true, bool comparison = false)
    {
        if (arguments.Count == 1 && arguments[0] is SqlStarExpression star)
        {
            collation = BindCollation(star);
            return [];
        }
        if (arguments.Count == 1)
        {
            var value = alternativeTypes is null ? Bind(arguments[0], out SqlCollationCandidate candidate, statisticsInput: statisticsInput, comparison: comparison)
                : BindAlternativeOperand(arguments[0], out candidate, statisticsInput, alternativeTypes, jsonPosition);
            collation = requiresCollation ? SqlBoundCollation.Of(candidate.Comparand, default, _defaultCollation)
                : new SqlBoundCollation(_defaultCollation);
            return [value];
        }

        var bound = new SqlBoundExpression[arguments.Count];
        var candidates = new SqlCollationCandidate[arguments.Count];
        for (int index = 0; index < bound.Length; index++)
        {
            // NULLIF returns its first operand; the second remains an ordinary comparand.
            bound[index] = index == 0 && alternativeTypes is not null ? BindAlternativeOperand(arguments[index], out candidates[index], statisticsInput, alternativeTypes, jsonPosition)
                : Bind(arguments[index], out candidates[index], statisticsInput: statisticsInput);
            candidates[index] = candidates[index].Comparand;
        }

        collation = requiresCollation ? SqlBoundCollation.Of(SqlCollationCandidate.Fold(candidates), default, _defaultCollation)
            : new SqlBoundCollation(_defaultCollation);
        return bound;
    }

    /// <summary>
    /// The declared character/binary length of a projected expression, if fixed.
    /// </summary>
    /// <param name="expression">The projected expression.</param>
    /// <param name="type">The resolved projection type.</param>
    /// <param name="element">The scalar element type when the expression returns an array.</param>
    /// <returns>The declared length, or null when no single modifier describes the result.</returns>
    internal int? MaximumLengthOf(SqlExpression expression, DatabaseType type, out DatabaseType? element)
    {
        if (type == DatabaseType.Array)
        {
            var item = ElementOf(expression);
            element = item?.Type;
            return item?.MaxLength;
        }
        element = null;
        return OutputTypeInfo(expression)?.MaxLength;
    }

    /// <summary>Retains declared type facets through scalar slots, casts and function outputs.</summary>
    internal DatabaseTypeInfo? OutputTypeInfo(SqlExpression expression)
    {
        RuntimeHelpers.EnsureSufficientExecutionStack();
        return expression switch
        {
            SqlWindowExpression window when window.Function.FunctionName.Equals("ARRAY_AGG", StringComparison.OrdinalIgnoreCase)
                => OutputTypeInfo(window.Function),
            SqlWindowExpression window when window.Function.Arguments.Count > 0 &&
                window.Function.FunctionName.ToUpperInvariant() is "FIRST_VALUE" or "LAST_VALUE" or "NTH_VALUE"
                => OutputTypeInfo(window.Function.Arguments[0]),
            SqlArrayExpression array => new DatabaseTypeInfo(DatabaseType.Array, elementType: ArrayElement(array)),
            SqlArraySubscriptExpression subscript => ElementOf(subscript.Operand) is { } element
                ? subscript.IsSlice ? ArrayType(element) : element : null,
            SqlBinaryExpression { Operator: SqlBinaryOperator.DoublePipe } doublePipe when
                StaticTypeOf(doublePipe.Left) == DatabaseType.Array || StaticTypeOf(doublePipe.Right) == DatabaseType.Array
                => ArrayType(ArrayConcatType(doublePipe).Element),
            SqlParameterExpression parameter when TryGetParameterValue(parameter, out var value) && value is SqlArray supplied
                => new DatabaseTypeInfo(DatabaseType.Array, elementType: supplied.Element),
            SqlColumnReferenceExpression column => ColumnMetadata(column).Type,
            SqlCastExpression cast => TryResolveCastTarget(cast)?.Storage,
            SqlJsonFunctionExpression json => JsonReturning(json).Storage,
            SqlCollateExpression collate => OutputTypeInfo(collate.Operand),
            SqlSubqueryExpression => _subquerySlots is not null && _subquerySlots.TryGetValue(expression, out var slot) ? slot.TypeInfo : null,
            SqlCaseExpression conditional => CaseOutputTypeInfo(conditional),
            SqlFunctionCallExpression call when SqlStandardLibrary.IsCommonTypeForm(call.FunctionName) => CommonOutputTypeInfo(call.Arguments),
            // PostgreSQL nodeFuncs.c:327-336: NULLIF returns its first argument or NULL.
            SqlFunctionCallExpression call when call.FunctionName.Equals("NULLIF", StringComparison.OrdinalIgnoreCase)
                => call.Arguments.Count == 0 ? null : OutputTypeInfo(call.Arguments[0]),
            SqlFunctionCallExpression call when !SqlStandardLibrary.IsEvaluatorForm(call.FunctionName)
                && ResolveFunction(call) is { ReturnType.IsPseudo: false } function
                => function is SqlArrayFunction && function.ReturnType.Storage.Type == DatabaseType.Array &&
                    function.Name is not ("ARRAY_POSITIONS" or "STRING_TO_ARRAY")
                    ? ArrayType(ArrayFunctionElement(call, function.Name)) : function.ReturnType.Storage,
            _ => null,
        };
    }

    private DatabaseTypeInfo? CaseOutputTypeInfo(SqlCaseExpression conditional)
    {
        // PostgreSQL nodeFuncs.c:389-419: the implicit NULL ELSE has no typmod.
        if (conditional.ElseResult is null || OutputTypeInfo(conditional.ElseResult) is not { } common) { return null; }
        string? domain = OutputDomainName(conditional.ElseResult);
        foreach (var clause in conditional.WhenClauses)
        {
            if (!SameOutputTypeInfo(common, OutputTypeInfo(clause.Result)) ||
                !string.Equals(domain, OutputDomainName(clause.Result), StringComparison.OrdinalIgnoreCase)) { return null; }
        }
        return common;
    }

    private DatabaseTypeInfo? CommonOutputTypeInfo(IReadOnlyList<SqlExpression> arguments)
    {
        // PostgreSQL nodeFuncs.c:452-480: every argument must have the same type/typmod.
        if (arguments.Count == 0 || OutputTypeInfo(arguments[0]) is not { } common) { return null; }
        string? domain = OutputDomainName(arguments[0]);
        for (int index = 1; index < arguments.Count; index++)
        {
            if (!SameOutputTypeInfo(common, OutputTypeInfo(arguments[index])) ||
                !string.Equals(domain, OutputDomainName(arguments[index]), StringComparison.OrdinalIgnoreCase)) { return null; }
        }
        return common;
    }

    internal static bool SameOutputTypeInfo(DatabaseTypeInfo? first, DatabaseTypeInfo? next)
        => first is null ? next is null : next is not null && first.Type == next.Type && first.ElementType?.Type == next.ElementType?.Type && first.MaxLength == next.MaxLength
            && first.Precision == next.Precision && first.Scale == next.Scale;

    /// <summary>Preserves a domain only when every result branch has that same type identity.</summary>
    internal string? OutputDomainName(SqlExpression expression)
    {
        RuntimeHelpers.EnsureSufficientExecutionStack();
        // PostgreSQL parse_coerce.c:1360-1363,1658-1660: domain identity is part
        // of type agreement, even when two domains share their base type/facets.
        switch (expression)
        {
            case SqlWindowExpression window when window.Function.Arguments.Count > 0 &&
                window.Function.FunctionName.ToUpperInvariant() is "FIRST_VALUE" or "LAST_VALUE" or "NTH_VALUE":
                return OutputDomainName(window.Function.Arguments[0]);
            case SqlWindowExpression window when _functions.Types.HasEnums && window.Function.Arguments.Count > 0 &&
                window.Function.FunctionName.ToUpperInvariant() is "LAG" or "LEAD":
                var args = window.Function.Arguments;
                return (EnumType(args[0]) ?? (args.Count == 3 ? EnumType(args[2]) : null))?.Name;
            case SqlColumnReferenceExpression column: return ColumnMetadata(column).DomainName;
            case SqlCastExpression cast: return TryResolveCastTarget(cast) is { IsDomain: true } domain ? domain.Name : null;
            case SqlJsonFunctionExpression json: return JsonReturning(json) is { IsDomain: true } jsonDomain ? jsonDomain.Name : null;
            case SqlCollateExpression collate: return OutputDomainName(collate.Operand);
            case SqlSubqueryExpression: return _subquerySlots is not null && _subquerySlots.TryGetValue(expression, out var slot) ? slot.DomainName : null;
            case SqlCaseExpression conditional:
                var name = conditional.ElseResult is null ? null : OutputDomainName(conditional.ElseResult);
                foreach (var clause in conditional.WhenClauses) { name = MergeAlternativeDomain(name, clause.Result); }
                return name;
            case SqlFunctionCallExpression call when SqlStandardLibrary.IsCommonTypeForm(call.FunctionName):
                if (call.Arguments.Count == 0) { return null; }
                var common = OutputDomainName(call.Arguments[0]);
                for (int index = 1; index < call.Arguments.Count; index++)
                { common = MergeAlternativeDomain(common, call.Arguments[index]); }
                return common;
            case SqlFunctionCallExpression call when _functions.Types.HasEnums && call.Arguments.Count == 2 &&
                call.FunctionName.Equals("NULLIF", StringComparison.OrdinalIgnoreCase):
                return (EnumType(call.Arguments[0]) ?? EnumType(call.Arguments[1]))?.Name;
            case SqlFunctionCallExpression call when _functions.Types.HasEnums && IsExtremum(call):
                return EnumType(call.Arguments[0])?.Name;
            case SqlWindowExpression window when _functions.Types.HasEnums && IsExtremum(window.Function):
                return EnumType(window.Function.Arguments[0])?.Name;
            case SqlFunctionCallExpression call when !SqlStandardLibrary.IsEvaluatorForm(call.FunctionName):
                return ResolveFunction(call) switch
                {
                    SqlBuiltinScalarFunction { Name: "ENUM_FIRST" or "ENUM_LAST" } => OutputDomainName(call.Arguments[0]),
                    { ReturnType.IsDomain: true } function => function.ReturnType.Name,
                    _ => null,
                };
            default: return null;
        }
    }

    // Standalone integer literals are delivered as Int64. Preserve that representation
    // through value-preserving operators and polymorphic outputs. Overload selection
    // and every common-type expression use the ordinary scalar rules.
    internal DatabaseType ProjectionType(SqlExpression expression)
    {
        RuntimeHelpers.EnsureSufficientExecutionStack();
        if (IsBoundValue(expression)) { return StaticTypeOf(expression); }
        switch (expression)
        {
            case SqlLiteralExpression { LiteralType: SqlLiteralType.Integer }:
                return DatabaseType.Int64;
            case SqlCollateExpression collate:
                return ProjectionType(collate.Operand);
            case SqlUnaryExpression { Operator: SqlUnaryOperator.Plus } plus:
                return ProjectionType(plus.Operand);
            case SqlFunctionCallExpression call when call.FunctionName.Equals("NULLIF", StringComparison.OrdinalIgnoreCase):
                return ProjectionType(call.Arguments[0]);
            case SqlFunctionCallExpression call when !SqlStandardLibrary.IsEvaluatorForm(call.FunctionName)
                && !SqlStandardLibrary.IsGrouping(call.FunctionName) && !SqlSequenceExecution.IsFunction(call.FunctionName):
                return ProjectedCallType(call);
            default:
                return StaticTypeOf(expression);
        }
    }

    private DatabaseType ProjectedCallType(SqlFunctionCallExpression call)
    {
        var types = new DatabaseType[call.Arguments.Count];
        for (int index = 0; index < types.Length; index++) { types[index] = ProjectionType(call.Arguments[index]); }
        SqlFunction? function;
        try { function = ResolveFunction(call); }
        catch (SqlEvaluationException) { function = null; }
        return function is not null ? SqlFunctionResolver.ResultType(function, types)
            : types.Length > 0 ? types[0] : DatabaseType.Null;
    }

    private static DatabaseType AlternativeType(DatabaseType first, DatabaseType next)
        => SqlTemporalArithmetic.IsCalendar(first) && SqlTemporalArithmetic.IsCalendar(next) ? SqlTemporalArithmetic.CommonCalendarType(first, next)
            : first is DatabaseType.Character or DatabaseType.String && next is DatabaseType.Character or DatabaseType.String && first != next
            ? DatabaseType.String : first == DatabaseType.Null ? next : first;

    /// <summary>
    /// The type an expression's values have whatever row it is evaluated over, when the plan can
    /// tell: what overload resolution compares a call's arguments by. <see cref="DatabaseType.Null"/>
    /// when the plan cannot tell — a NULL literal or parameter, an operand that does not resolve —
    /// which matches any parameter. A grouping key or aggregate result has the type the grouping
    /// plan computed for its slot over the input row. An integer literal is typed by its magnitude
    /// (INTEGER when it fits, else BIGINT), as PostgreSQL types an integer constant, so <c>f(5)</c>
    /// calls an overload over INTEGER.
    /// </summary>
    /// <param name="expression">The expression.</param>
    /// <returns>The static type. Alternatives enforce their common-type check during binding.</returns>
    /// <exception cref="SqlPlanningException">Alternatives have incompatible declared types.</exception>
    /// <exception cref="InsufficientExecutionStackException">The thread has too little stack left to walk the expression.</exception>
    internal DatabaseType StaticTypeOf(SqlExpression expression)
    {
        RuntimeHelpers.EnsureSufficientExecutionStack();
        if (expression is SqlWindowExpression window) { return WindowType(window); }
        if (_valueOrdinals is not null && _valueOrdinals.ContainsKey(expression))
        {
            return SlotType(expression);
        }

        switch (expression)
        {
            case SqlLiteralExpression literal:
                return literal.LiteralType switch
                {
                    SqlLiteralType.Integer => int.TryParse(literal.Value, NumberStyles.None, CultureInfo.InvariantCulture, out _)
                        ? DatabaseType.Int32 : DatabaseType.Int64,
                    SqlLiteralType.Float => DatabaseType.Decimal,
                    SqlLiteralType.String => DatabaseType.String,
                    SqlLiteralType.Boolean => DatabaseType.Boolean,
                    _ => SqlTypedLiteral.StorageType(literal.LiteralType) ?? DatabaseType.Null,
                };
            case SqlColumnReferenceExpression column:
                try
                {
                    return ResolveColumnType(column) ?? DatabaseType.Null;
                }
                catch (DatabaseException)
                {
                    return DatabaseType.Null;
                }
            case SqlParameterExpression parameter:
                return TryGetParameterValue(parameter, out object? value) ? ValueTypeOf(value) : DatabaseType.Null;
            case SqlCollateExpression collate:
                return StaticTypeOf(collate.Operand);
            case SqlArrayExpression: return DatabaseType.Array;
            case SqlArraySubscriptExpression subscript:
                return subscript.IsSlice ? DatabaseType.Array : ElementOf(subscript.Operand)?.Type ?? DatabaseType.Null;
            case SqlCastExpression cast:
                return cast.TargetTypeInfo?.Type ?? TryResolveCastTarget(cast)?.Storage.Type ?? DatabaseType.Null;
            case SqlUnaryExpression { Operator: SqlUnaryOperator.Not }:
                return DatabaseType.Boolean;
            case SqlUnaryExpression { Operator: SqlUnaryOperator.Plus or SqlUnaryOperator.BitwiseNot } plus:
                return StaticTypeOf(plus.Operand);
            case SqlUnaryExpression { Operator: SqlUnaryOperator.QueryNot }:
                return DatabaseType.String;
            case SqlUnaryExpression negation:
                return StaticTypeOf(negation.Operand) switch
                {
                    DatabaseType.Int8 or DatabaseType.Int16 or DatabaseType.Int32 or DatabaseType.Int64 => DatabaseType.Int64,
                    DatabaseType.Float32 => DatabaseType.Float64,
                    var type => type,
                };
            case SqlBinaryExpression { Operator: SqlBinaryOperator.QueryPhrase } distance:
                return SqlSpatialModifier.IsSpatial(StaticTypeOf(distance.Left)) || SqlSpatialModifier.IsSpatial(StaticTypeOf(distance.Right))
                    ? DatabaseType.Float64 : DatabaseType.String;
            case SqlBinaryExpression { Operator: SqlBinaryOperator.DoubleAmpersand } doubleAmpersand:
                return StaticTypeOf(doubleAmpersand.Left) is DatabaseType.Array or DatabaseType.Geometry or DatabaseType.Geography ||
                    StaticTypeOf(doubleAmpersand.Right) is DatabaseType.Array or DatabaseType.Geometry or DatabaseType.Geography
                    ? DatabaseType.Boolean : DatabaseType.String;
            case SqlBinaryExpression { Operator: SqlBinaryOperator.DoublePipe } doublePipe:
                return StaticTypeOf(doublePipe.Left) == DatabaseType.Array || StaticTypeOf(doublePipe.Right) == DatabaseType.Array
                    ? DatabaseType.Array : DatabaseType.String;
            case SqlBinaryExpression { Operator: SqlBinaryOperator.Add or SqlBinaryOperator.Subtract or SqlBinaryOperator.Multiply
                or SqlBinaryOperator.Divide or SqlBinaryOperator.Modulo } arithmetic:
                return ArithmeticType(arithmetic.Operator, StaticTypeOf(arithmetic.Left), StaticTypeOf(arithmetic.Right));
            case SqlJsonFunctionExpression jsonFunction: return JsonReturning(jsonFunction).Storage.Type;
            case SqlBinaryExpression json when SqlJsonAccess.IsOperator(json.Operator):
                return SqlJsonAccess.ResultType(json.Operator, JsonOperandType(json.Left));
            case SqlBinaryExpression bitwise when SqlBitwise.IsBinary(bitwise.Operator):
                return SqlBitwise.ResultType(bitwise.Operator, StaticTypeOf(bitwise.Left), StaticTypeOf(bitwise.Right));
            case SqlBinaryExpression or SqlLogicalExpression or SqlDistinctExpression or SqlBooleanTestExpression or SqlIsJsonExpression or SqlIsNullExpression or SqlBetweenExpression
                or SqlInExpression or SqlQuantifiedComparisonExpression or SqlQuantifiedArrayComparisonExpression or SqlLikeExpression or SqlExistsExpression:
                return DatabaseType.Boolean;
            case SqlSubqueryExpression:
                return _subquerySlots is not null && _subquerySlots.TryGetValue(expression, out var slot) ? slot.Type : DatabaseType.Null;
            case SqlCaseExpression conditional:
                return AlternativeResultType(conditional);
            case SqlNextValueExpression:
                return DatabaseType.Int64;
            case SqlFunctionCallExpression call:
                return StaticCallType(call);
            default:
                return DatabaseType.Null;
        }
    }

    /// <summary>
    /// The type a call's result has whatever row it is evaluated over: its overload's declared
    /// result type, or for a polymorphic result the type its arguments give it. A call that does not
    /// resolve, and an aggregate's when <paramref name="scalarOnly"/> is set, has none.
    /// </summary>
    /// <param name="call">The call.</param>
    /// <param name="scalarOnly">Whether an aggregate call is untyped, as a sign's operand check wants it.</param>
    /// <returns>The static type, or <see cref="DatabaseType.Null"/>.</returns>
    internal DatabaseType StaticCallType(SqlFunctionCallExpression call, bool scalarOnly = false)
    {
        if (SqlSequenceExecution.IsFunction(call.FunctionName)) { return DatabaseType.Int64; }
        if (SqlStandardLibrary.IsGrouping(call.FunctionName)) { return DatabaseType.Int32; }
        if (call.FunctionName.Equals("EXTRACT", StringComparison.OrdinalIgnoreCase)) { return DatabaseType.Decimal; }
        if (call.FunctionName.Equals("NULLIF", StringComparison.OrdinalIgnoreCase)) { return call.Arguments.Count > 0 ? StaticTypeOf(call.Arguments[0]) : DatabaseType.Null; }
        if (SqlStandardLibrary.IsCommonTypeForm(call.FunctionName))
        {
            return AlternativeResultType(call);
        }

        return ResolvedCallType(call, scalarOnly);
    }

    // Only application functions can supply untagged JSONB bytes. Native MIN/MAX
    // retain the original input and the scalar built-ins produce their own typed values.
    internal bool ReturnsApplicationJsonbElement(SqlFunction function, SqlFunctionCallExpression call)
        => function.ReturnType == SqlType.AnyElement && function is not (SqlExtremumFunction or SqlBuiltinScalarFunction)
            && StaticCallType(call) == DatabaseType.JsonBinary;

    /// <summary>Whether a call's result type depends on its arguments, using non-throwing binder resolution.</summary>
    internal bool CallResultDependsOnArguments(SqlFunctionCallExpression call)
        => SqlStandardLibrary.IsEvaluatorForm(call.FunctionName) || TypeCall(call).Function?.ReturnType.IsPseudo is true;

    /// <summary>
    /// The type of a slot's value: an ordering output's projection type, or a grouping key's or
    /// aggregate result's type over the input row. Out of <see cref="StaticTypeOf"/>'s frame, which
    /// every level of a nest repeats.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private DatabaseType SlotType(SqlExpression expression)
    {
        if (_projectionSources is not null && _projectionSources.TryGetValue(expression, out var output))
        {
            return output.Type;
        }

        return _typing?.SlotScope is { } slotScope ? slotScope.StaticTypeOf(expression) : DatabaseType.Null;
    }

    /// <summary>A call's static type through <see cref="TypeCall"/>; out of <see cref="StaticCallType"/>'s frame, which a nest of COALESCE repeats.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private DatabaseType ResolvedCallType(SqlFunctionCallExpression call, bool scalarOnly)
    {
        var typed = TypeCall(call);
        return typed.Function is null || (scalarOnly && typed.Function.Kind != SqlFunctionKind.Scalar) ? DatabaseType.Null : typed.Type;
    }

    // Result rules such as ROUND can produce a concrete type even when an inner
    // application call has no element type. Cache both facts in the same scope.
    private readonly record struct TypedCall(SqlFunction? Function, DatabaseType Type, bool HasUnresolvedResult);

    /// <summary>
    /// Resolves a call and types its result in one pass over its arguments: each argument is typed
    /// at most once, whether the overload's choice, its polymorphic result, or both need the types.
    /// (Typing them once to choose and again to type the result doubled the work at every level of
    /// a nest, so planning time grew exponentially with depth.) A call typed as another call's
    /// argument is remembered for this scope, so a nest of calls that need their arguments' types
    /// plans in time linear in its size, however often the planner asks about each level.
    /// </summary>
    /// <param name="call">The call; not <c>COALESCE</c>.</param>
    /// <returns>The overload and its result type; a null overload and <see cref="DatabaseType.Null"/> when the call does not resolve.</returns>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private TypedCall TypeCall(SqlFunctionCallExpression call)
    {
        if (TryGetTypedCall(call, out var typed))
        {
            return typed;
        }

        typed = default;
        if (TryGetCallOverloads(call, out var overloads))
        {
            var arguments = call.Arguments;
            Span<DatabaseType> types = arguments.Count <= 16 ? stackalloc DatabaseType[arguments.Count] : new DatabaseType[arguments.Count];
            try
            {
                SqlFunctionResolver.CheckArity(call.FunctionName, overloads, arguments);
                bool needed = SqlFunctionResolver.NeedsArgumentTypes(overloads, arguments);
                if (needed)
                {
                    TypeArguments(arguments, types, overloads);
                }

                var function = ResolveConstructorOverload(call, SqlFunctionResolver.Choose(call.FunctionName, overloads, arguments, needed ? types : default, this));
                if (function.ReturnType.IsPseudo && !needed)
                {
                    TypeArguments(arguments, types, overloads);
                }
                var type = SqlFunctionResolver.ResultType(function, types);
                bool unresolved = type == DatabaseType.Null && function.HasPolymorphicResult;
                if (_functions.Catalog.HasPolymorphicResults)
                {
                    for (int index = 0; !unresolved && index < arguments.Count; index++)
                    {
                        unresolved = HasUnresolvedResult(arguments[index]);
                    }
                }
                typed = new TypedCall(function, type, unresolved);
            }
            catch (SqlEvaluationException)
            {
                typed = default;
            }
        }

        if (typed.Function is { } resolved) { RecordViewCall(call, resolved); }
        RememberTypedCall(call, typed);
        return typed;
    }

    /// <summary>Resolves a call against its name's overloads: by count, then, when they matter, by static type.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private SqlFunction Resolve(SqlFunctionCallExpression call, SqlFunction[] overloads)
    {
        var arguments = call.Arguments;
        SqlFunctionResolver.CheckArity(call.FunctionName, overloads, arguments);
        if (!SqlFunctionResolver.NeedsArgumentTypes(overloads, arguments))
        {
            return ResolveConstructorOverload(call, SqlFunctionResolver.Choose(call.FunctionName, overloads, arguments, default, this));
        }

        Span<DatabaseType> types = arguments.Count <= 16 ? stackalloc DatabaseType[arguments.Count] : new DatabaseType[arguments.Count];
        TypeArguments(arguments, types, overloads);
        return ResolveConstructorOverload(call, SqlFunctionResolver.Choose(call.FunctionName, overloads, arguments, types, this));
    }

    /// <summary>Types a call's arguments, each once.</summary>
    private void TypeArguments(IReadOnlyList<SqlExpression> arguments, Span<DatabaseType> types, SqlFunction[] overloads)
    {
        for (int index = 0; index < types.Length; index++)
        {
            types[index] = overloads[0] is SqlStatisticsFunction ? StatisticsInputType(arguments[index]) : StaticTypeOf(arguments[index]);
            if (types[index] != DatabaseType.Null || overloads[0] is not SqlBuiltinScalarFunction) { continue; }

            // The equality in NULLIF gives an untyped NULL the other operand's
            // type before the enclosing built-in chooses a signature.
            if (arguments[index] is SqlFunctionCallExpression { Arguments: [SqlLiteralExpression { LiteralType: SqlLiteralType.Null }, var other] } call
                && call.FunctionName.Equals("NULLIF", StringComparison.OrdinalIgnoreCase))
            {
                types[index] = (IsBoundValue(call) ? _typing?.SlotScope ?? this : this).StaticTypeOf(other);
                continue;
            }

            // A preferred numeric input can type a NULL. It cannot supply a missing
            // type for an application result or an unsupported parameter value.
            foreach (var overload in overloads)
            {
                if (overload.AcceptsCount(arguments.Count) && overload.ParameterAt(index) == SqlType.Double)
                {
                    if (HasUnresolvedResult(arguments[index])) { throw UnresolvedAlternative(arguments[index]); }
                    ValidateAlternativeSource(arguments[index], DatabaseType.Null, jsonPosition: false, this);
                    break;
                }
            }
        }
    }

    // Keep statistical overload selection and null-only inputs unchanged. Numeric
    // widening is shared with ordinary alternatives; transition contracts stay local.
    private DatabaseType StatisticsInputType(SqlExpression expression)
    {
        RuntimeHelpers.EnsureSufficientExecutionStack();
        if (expression is SqlCaseExpression conditional)
        {
            var type = conditional.ElseResult is null ? DatabaseType.Null : StatisticsInputType(conditional.ElseResult);
            foreach (var clause in conditional.WhenClauses) { type = StatisticsAlternative(type, StatisticsInputType(clause.Result)); }
            return type;
        }
        if (expression is SqlFunctionCallExpression call && SqlStandardLibrary.IsCommonTypeForm(call.FunctionName))
        {
            var type = DatabaseType.Null;
            foreach (var argument in call.Arguments) { type = StatisticsAlternative(type, StatisticsInputType(argument)); }
            return type;
        }
        if (expression is SqlFunctionCallExpression nullIf && nullIf.FunctionName.Equals("NULLIF", StringComparison.OrdinalIgnoreCase)
            && nullIf.Arguments.Count > 0)
        {
            return StatisticsInputType(nullIf.Arguments[0]);
        }
        return StaticTypeOf(expression);
    }

    private static DatabaseType StatisticsAlternative(DatabaseType first, DatabaseType next)
    {
        if (first == DatabaseType.Null) { return next; }
        if (next == DatabaseType.Null || first == next) { return first; }
        if (!SqlFunctionResolver.IsNumeric(first) || !SqlFunctionResolver.IsNumeric(next)) { return first; }
        if (first == DatabaseType.Float64 || next == DatabaseType.Float64) { return DatabaseType.Float64; }
        if (first == DatabaseType.Float32 || next == DatabaseType.Float32) { return DatabaseType.Float32; }
        if (first == DatabaseType.Decimal || next == DatabaseType.Decimal) { return DatabaseType.Decimal; }
        if (first == DatabaseType.Int64 || next == DatabaseType.Int64) { return DatabaseType.Int64; }
        if (first == DatabaseType.Int32 || next == DatabaseType.Int32) { return DatabaseType.Int32; }
        return first == DatabaseType.Int16 || next == DatabaseType.Int16 ? DatabaseType.Int16 : DatabaseType.Int8;
    }

    // Children have already bound and converted their own alternatives. PostgreSQL
    // parse_expr.c:1742-1768,2244-2257 likewise converts each CASE/COALESCE boundary.
    private SqlBoundExpression ConvertStatisticsAlternative(SqlExpression syntax, SqlBoundExpression value)
    {
        var type = StatisticsInputType(syntax);
        if (!SqlFunctionResolver.IsNumeric(type)) { return value; }
        var target = SqlType.ForStorage(new DatabaseTypeInfo(type));
        return new SqlBoundCast(value, target.Name, target, ResolveExpressionCasts(syntax, null, target, syntax.Location),
            _functions.Database, _defaultCollation, syntax.Location);
    }

    /// <summary>
    /// Reads what this scope remembered about a call. The memory is cleared when the planner adds a
    /// subquery slot, the one input of a static type that changes while a scope plans.
    /// </summary>
    private bool TryGetTypedCall(SqlFunctionCallExpression call, out TypedCall typed)
    {
        if (_typing?.Calls is { } calls && _typing.IsCurrent(_subquerySlots?.Count ?? 0))
        {
            return calls.TryGetValue(call, out typed);
        }

        typed = default;
        return false;
    }

    /// <summary>
    /// Remembers a typed call. Only a call's static type is asked for (another call's argument, a
    /// sign's operand), never a call the planner merely resolves, so a statement whose calls take
    /// only columns, constants and parameters allocates nothing for it; the shared execution scope
    /// remembers nothing.
    /// </summary>
    private void RememberTypedCall(SqlFunctionCallExpression call, TypedCall typed)
    {
        if (ReferenceEquals(this, _rowEvaluator))
        {
            return;
        }

        var typing = _typing ??= new SqlTypingMemory(null);
        typing.Remember(call, typed, _subquerySlots?.Count ?? 0);
    }

    /// <summary>
    /// What a scope's static typing keeps: the scope a grouping's slots are typed in, and the calls
    /// it typed with what each resolved to and its result type. The calls are forgotten when the
    /// planner adds a subquery slot, the one input of a static type that changes while a scope plans.
    /// </summary>
    [global::System.Diagnostics.DebuggerDisplay("SqlTypingMemory")]
    [global::System.Diagnostics.DebuggerTypeProxy(typeof(global::Assimalign.Cohesion.Database.Sql.Internal.SqlExpressionEvaluator.SqlTypingMemory.DebugView))]
    private sealed class SqlTypingMemory
    {
        private int _subquerySlots;

        // The output scope points to its input. Only the input scope owns
        // bound keys. Share one reference so ordinary calls and groupings
        // keep their allocation size.
        private object? _slots;

        internal SqlBoundKey[]? SearchKeys
        {
            get => _slots as SqlBoundKey[];
            set
            {
                System.Diagnostics.Debug.Assert(SlotScope is null);
                _slots = value;
            }
        }

        internal Dictionary<SqlFunctionCallExpression, (string Identity, SqlFunction[] Functions)>? RecordedCalls { get; set; }

        internal SqlTypingMemory(SqlExpressionEvaluator? slotScope) => _slots = slotScope;

        internal SqlCorrelationScope? OuterScope { get; set; }
        internal HashSet<int>? OuterDependencies { get; set; }
        internal List<SqlOuterReference>? OuterReferences { get; set; }

        /// <summary>Gets the source scope of grouping or window slots; null when this scope has none.</summary>
        internal SqlExpressionEvaluator? SlotScope => _slots as SqlExpressionEvaluator;

        /// <summary>
        /// Gets the call types cached in this scope, or null before the first call is remembered.
        /// </summary>
        internal Dictionary<SqlFunctionCallExpression, TypedCall>? Calls { get; private set; }

        /// <summary>Whether the remembered calls were typed with the scope's current subquery slots; forgets them otherwise.</summary>
        /// <param name="subquerySlots">The scope's number of subquery slots now.</param>
        /// <returns><see langword="true"/> when the remembered calls still hold.</returns>
        internal bool IsCurrent(int subquerySlots)
        {
            if (subquerySlots == _subquerySlots)
            {
                return true;
            }

            Calls?.Clear();
            _subquerySlots = subquerySlots;
            return false;
        }

        /// <summary>Remembers one typed call.</summary>
        internal void Remember(SqlFunctionCallExpression call, TypedCall typed, int subquerySlots)
        {
            if (Calls is null)
            {
                Calls = new Dictionary<SqlFunctionCallExpression, TypedCall>(ReferenceEqualityComparer.Instance);
                _subquerySlots = subquerySlots;
            }
            else
            {
                IsCurrent(subquerySlots);
            }

            Calls[call] = typed;
        }

        private sealed class DebugView
        {
            public DebugView(global::Assimalign.Cohesion.Database.Sql.Internal.SqlExpressionEvaluator.SqlTypingMemory value)
            {
                _ = value;
            }
        }
    }

    /// <summary>The arithmetic result type the evaluator computes: DECIMAL over any decimal or approximate operand, BIGINT over integers.</summary>
    internal static DatabaseType ArithmeticType(SqlBinaryOperator op, DatabaseType left, DatabaseType right)
    {
        if (SqlTemporalArithmetic.IsTemporal(left) || SqlTemporalArithmetic.IsTemporal(right))
        { return SqlTemporalArithmetic.ResultType(op, left, right); }
        static bool Inexact(DatabaseType type) => type is DatabaseType.Decimal or DatabaseType.Float32 or DatabaseType.Float64;
        static bool Integer(DatabaseType type) => type is DatabaseType.Int8 or DatabaseType.Int16 or DatabaseType.Int32 or DatabaseType.Int64;

        if (Inexact(left) || Inexact(right))
        {
            return DatabaseType.Decimal;
        }

        return (Integer(left) || left == DatabaseType.Null) && (Integer(right) || right == DatabaseType.Null) ? DatabaseType.Int64 : DatabaseType.Null;
    }

    /// <summary>The storage type of a supplied value, or <see cref="DatabaseType.Null"/> for NULL or a CLR type without one.</summary>
    private static DatabaseType ValueTypeOf(object? value)
    {
        try
        {
            return SqlValue.FromObject(value).Type;
        }
        catch (DatabaseException)
        {
            return DatabaseType.Null;
        }
    }
}
