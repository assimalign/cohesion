using System;
using System.Globalization;

using Assimalign.Cohesion.Database.Sql.Language;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal sealed partial class SqlExpressionEvaluator
{
    private void RejectEnumElement(SqlExpression expression)
    {
        if (_functions.Types.HasEnums && EnumType(expression) is not null)
        { throw SqlArray.Invalid().At(expression.Location); }
    }

    private SqlArrayAggregateFunction ResolveArrayAggregate(SqlFunctionCallExpression call)
    {
        var input = call.Arguments[0];
        RejectEnumElement(input);
        var type = StaticTypeOf(input);
        if (type == DatabaseType.Null || UntypedArrayArgument(input))
        { throw SqlEvaluationException.FunctionArgumentTypeMismatch(call.FunctionName, ErrorMessages.ArrayAggregateUnknown, "ARRAY_AGG(value)"); }
        if (type == DatabaseType.Array || SqlSpatialModifier.IsSpatial(type) || SourceDomain(input) is not null) { throw SqlArray.Invalid(); }
        if (type == DatabaseType.Json && call.Quantifier == SqlSetQuantifier.Distinct)
        { throw new SqlPlanningException("CS05032", ErrorMessages.JsonAggregateDistinctType, input.Location); }
        return new SqlArrayAggregateFunction(OutputTypeInfo(input) ?? new DatabaseTypeInfo(type));
    }

    private DatabaseTypeInfo ArrayElement(SqlArrayExpression array)
    {
        if (array.Elements.Count == 0) { throw new SqlPlanningException(SqlArray.InvalidCode, ErrorMessages.EmptyArray, array.Location); }
        DatabaseType type = DatabaseType.Null;
        foreach (var element in array.Elements)
        {
            RejectEnumElement(element);
            type = CombineRowType(type, element);
            if (type == DatabaseType.Array || SqlSpatialModifier.IsSpatial(type) || SourceDomain(element) is not null) { throw SqlArray.Invalid(); }
        }
        return new DatabaseTypeInfo(type == DatabaseType.Null ? DatabaseType.String : type);
    }

    private SqlBoundExpression BindArray(SqlArrayExpression array, DatabaseTypeInfo? target, out SqlCollationCandidate collation)
    {
        SqlArray.CheckCount(array.Elements.Count);
        var element = target ?? ArrayElement(array);
        var items = new SqlBoundExpression[array.Elements.Count];
        SqlCast?[]? conversions = null;
        collation = default;
        for (int i = 0; i < items.Length; i++)
        {
            var syntax = array.Elements[i];
            if (target is not null) { RejectEnumElement(syntax); }
            var source = StaticTypeOf(syntax);
            if (source == DatabaseType.Array) { throw SqlArray.Invalid(); }
            items[i] = Bind(syntax, out SqlCollationCandidate candidate);
            CheckCollectionElement(items[i]);
            // An explicit array target supplies the input type for unknown literals.
            // Already typed elements require the same casts as a stored array.
            if (target is not null && source != target.Type && source != DatabaseType.Null && !UntypedArrayArgument(syntax))
            {
                var scalar = SqlType.ForStorage(target);
                conversions ??= _functions.Types.ResolveCasts(null, SqlType.ForStorage(ArrayType(target)));
                if (conversions[(int)source] is null)
                { throw SqlEvaluationException.CannotCast(SqlType.NameOf(source), scalar); }
                if (_bindingContext == SqlBindingContext.IndexPredicate || IsVirtualGeneration)
                { SqlPartialIndexPredicate.ValidateConversions(conversions, scalar, syntax, this, syntax.Location); }
                items[i] = FoldCast(new SqlBoundCast(items[i], scalar.Name, scalar, conversions, _functions.Database,
                    _defaultCollation, syntax.Location, source, syntax: syntax, scope: this));
            }
            if (IsArrayText(element.Type)) { collation = SqlCollationCandidate.Fold(collation, candidate); }
        }
        var bound = new SqlBoundArray(element, items, target is not null);
        return _foldConstants && !_validatingIgnoredIdentityInput && AreFixed(items, out bool parameterDependent)
            ? Fold(bound, parameterDependent) : bound;
    }

    private SqlArray EvaluateArray(SqlBoundArray array, object?[] row)
    {
        long size = 96 + 16L * array.Items.Length;
        SqlJsonPathExecution.CheckArraySize(size);
        var values = new object?[array.Items.Length];
        for (int i = 0; i < values.Length; i++)
        {
            _cancellationToken.ThrowIfCancellationRequested();
            values[i] = EvaluateCore(array.Items[i], row);
            size += SqlHashJoinTable.ValueBytes(values[i]);
            SqlJsonPathExecution.CheckArraySize(size);
        }
        return SqlArray.Create(array.Element, values, array.ExplicitCast);
    }
    private static DatabaseTypeInfo ArrayType(DatabaseTypeInfo element)
        => new(DatabaseType.Array, elementType: element);

    private static bool UntypedArrayArgument(SqlExpression syntax)
        => syntax is SqlLiteralExpression { LiteralType: SqlLiteralType.Null or SqlLiteralType.String };

    internal DatabaseTypeInfo? ElementOf(SqlExpression syntax)
    {
        if (_projectionSources is not null && _projectionSources.TryGetValue(syntax, out var output) && output.ElementType is { } element)
        { return new DatabaseTypeInfo(element); }
        if (syntax is SqlWindowExpression window) { return WindowArrayElement(window); }
        if (syntax is SqlFunctionCallExpression call && _functions.Catalog.IsAggregate(call.FunctionName) &&
            ResolveFunction(call) is SqlAggregateFunction aggregate)
        {
            // Match the ANYELEMENT argument that supplied the aggregate's result type.
            // ARRAY_AGG already declares its resolved array descriptor.
            if (!aggregate.ReturnType.IsPseudo) { return aggregate.ReturnType.Storage.ElementType; }
            for (int i = 0; i < aggregate.ParameterTypes.Length; i++)
            {
                if (aggregate.ParameterTypes[i] == SqlType.AnyElement && ElementOf(call.Arguments[i]) is { } item)
                { return item; }
            }
            return null;
        }
        return OutputTypeInfo(syntax)?.ElementType ?? AlternativeArrayElement(syntax);
    }

    // Dropping a type modifier must preserve the common array element type.
    // Unknown literals adopt the resolved array type.
    private DatabaseTypeInfo? AlternativeArrayElement(SqlExpression syntax)
    {
        // NULLIF returns its first argument or NULL. Its equality gives an untyped NULL there the type of the second.
        if (syntax is SqlFunctionCallExpression { Arguments: [var first, var second] } nullIf
            && nullIf.FunctionName.Equals("NULLIF", StringComparison.OrdinalIgnoreCase))
        { return ElementOf(first) ?? ElementOf(second); }

        DatabaseTypeInfo? common = null;
        if (syntax is SqlCaseExpression conditional)
        {
            if (conditional.ElseResult is not null && !Include(conditional.ElseResult)) { return null; }
            foreach (var arm in conditional.WhenClauses) { if (!Include(arm.Result)) { return null; } }
        }
        else if (syntax is SqlFunctionCallExpression call && SqlStandardLibrary.IsCommonTypeForm(call.FunctionName))
        {
            foreach (var argument in call.Arguments) { if (!Include(argument)) { return null; } }
        }
        return common;

        bool Include(SqlExpression arm)
        {
            if (UntypedArrayArgument(arm)) { return true; }
            var type = StaticTypeOf(arm);
            if (type == DatabaseType.Null) { return true; }
            if (type != DatabaseType.Array || ElementOf(arm) is not { } next) { return false; }
            common = new DatabaseTypeInfo(Common(common?.Type ?? DatabaseType.Null, next.Type, arm));
            return true;
        }
    }

    private static SqlExecutionException ArrayOperandError(SqlExpression syntax)
        => new SqlExecutionException(SqlExecutionException.DatatypeMismatchCode, ErrorMessages.ArrayOperandTypes).At(syntax.Location);

    private DatabaseTypeInfo RequireArray(SqlExpression syntax, DatabaseTypeInfo? context = null)
    {
        if (ElementOf(syntax) is { } element) { return element; }
        if (context is not null && (UntypedArrayArgument(syntax) || StaticTypeOf(syntax) == DatabaseType.Null)) { return context; }
        throw ArrayOperandError(syntax);
    }

    private SqlBoundExpression ApplyArrayType(SqlExpression syntax, SqlBoundExpression value, DatabaseTypeInfo element)
        => StaticTypeOf(syntax) == DatabaseType.String && UntypedArrayArgument(syntax)
            ? CastArrayArgument(value, syntax, ArrayType(element), DatabaseType.String) : value;

    private SqlBoundExpression CastArrayArgument(SqlBoundExpression value, SqlExpression syntax, DatabaseTypeInfo storage, DatabaseType source)
    {
        var type = SqlType.ForStorage(storage);
        return FoldCast(new SqlBoundCast(value, type.Name, type, ResolveExpressionCasts(syntax, null, type, syntax.Location),
            _functions.Database, _defaultCollation, syntax.Location, source));
    }

    private SqlBoundArraySubscript BindArraySubscript(SqlArraySubscriptExpression syntax, out SqlCollationCandidate collation)
    {
        RequireArray(syntax.Operand);
        var operand = Bind(syntax.Operand, out collation);
        return new SqlBoundArraySubscript(operand, BindIndex(syntax.LowerBound), BindIndex(syntax.UpperBound), syntax.IsSlice, syntax.Location);
    }

    private SqlBoundExpression? BindIndex(SqlExpression? syntax, SqlBoundExpression? value = null)
    {
        if (syntax is null) { return null; }
        var type = StaticTypeOf(syntax);
        bool compatible = value is null ? SqlFunctionResolver.IsNumeric(type)
            : type is DatabaseType.Int8 or DatabaseType.Int16 or DatabaseType.Int32 ||
                type == DatabaseType.Int64 && TableArgumentType(syntax) == DatabaseType.Int32;
        if (type != DatabaseType.Null && !compatible && !UntypedArrayArgument(syntax))
        { throw new SqlExecutionException(SqlExecutionException.DatatypeMismatchCode, ErrorMessages.ArrayIndexType).At(syntax.Location); }
        value ??= Bind(syntax);
        return type == DatabaseType.String
            ? CastArrayArgument(value, syntax, SqlArrayFunction.IntegerElement, type) : value;
    }

    private SqlBoundExpression BindQuantifiedArrayComparison(SqlQuantifiedArrayComparisonExpression syntax, out SqlCollationCandidate collation)
    {
        collation = default;
        var type = StaticTypeOf(syntax.Operand);
        if (type == DatabaseType.Array) { throw ArrayOperandError(syntax.Operand); }
        // A string literal takes its array element type from the comparison operand.
        if (syntax.Array is SqlLiteralExpression { LiteralType: SqlLiteralType.String }) { SqlSpatial.RequireComparable(type); }
        var element = RequireArray(syntax.Array, new DatabaseTypeInfo(type == DatabaseType.Null ? DatabaseType.String : type));
        var operand = Bind(syntax.Operand, out SqlCollationCandidate leftCollation, comparison: true);
        var array = ApplyArrayType(syntax.Array, Bind(syntax.Array, out SqlCollationCandidate rightCollation), element);
        if (_functions.Types.HasEnums && EnumType(syntax.Operand) is not null)
        { throw SqlEnumOperations.Mismatch().At(syntax.Operand.Location); }
        if (UntypedArrayArgument(syntax.Operand))
        {
            operand = BindArrayScalar(syntax.Operand, operand, new DatabaseTypeInfo(element.Type), type);
        }
        else if (type != DatabaseType.Null && type != element.Type &&
            !(SqlFunctionResolver.IsNumeric(type) && SqlFunctionResolver.IsNumeric(element.Type)) &&
            !(IsArrayText(type) && IsArrayText(element.Type)) &&
            !(SqlTemporalArithmetic.IsCalendar(type) && SqlTemporalArithmetic.IsCalendar(element.Type)))
        { throw ArrayOperandError(syntax); }
        return new SqlBoundQuantifiedArrayComparison(operand, array, syntax.Operator, syntax.Quantifier,
            SqlBoundCollation.Of(leftCollation, rightCollation, _defaultCollation), syntax.Location);
    }

    private static bool IsArrayText(DatabaseType type) => type is DatabaseType.Character or DatabaseType.String;

    private SqlBoundExpression BindArrayScalar(SqlExpression syntax, SqlBoundExpression value, DatabaseTypeInfo element, DatabaseType source)
        => source == DatabaseType.Null || source == element.Type ? value : CastArrayArgument(value, syntax, element, source);

    private static bool IsContainmentOrDoubleAmpersand(SqlBinaryOperator op) => op is
        SqlBinaryOperator.Contains or SqlBinaryOperator.ContainedBy or SqlBinaryOperator.DoubleAmpersand;

    private SqlBoundExpression BindArrayComparison(SqlBinaryExpression syntax, SqlBoundExpression left, SqlBoundExpression right,
        SqlCollationCandidate leftCollation, SqlCollationCandidate rightCollation)
    {
        var known = ElementOf(syntax.Left) ?? ElementOf(syntax.Right);
        var first = RequireArray(syntax.Left, known);
        var second = RequireArray(syntax.Right, known);
        if (first.Type != second.Type) { throw ArrayOperandError(syntax); }
        return new SqlBoundBinary(syntax.Operator, ApplyArrayType(syntax.Left, left, first), ApplyArrayType(syntax.Right, right, second),
            SqlBoundCollation.Of(leftCollation, rightCollation, _defaultCollation), syntax.Location);
    }

    private (string Name, DatabaseTypeInfo Element) ArrayConcatType(SqlBinaryExpression syntax)
    {
        var first = ElementOf(syntax.Left);
        var second = ElementOf(syntax.Right);
        if (first is not null && second is not null || Unknown(syntax.Left) || Unknown(syntax.Right))
        {
            var known = first ?? second!;
            return ("ARRAY_CAT", CommonArrayElement(first ?? known, second ?? known, syntax));
        }
        if (first is not null)
        {
            return ("ARRAY_APPEND", CommonArrayElement(first, ScalarElement(syntax.Right), syntax));
        }
        if (second is not null)
        {
            return ("ARRAY_PREPEND", CommonArrayElement(ScalarElement(syntax.Left), second, syntax));
        }
        throw ArrayOperandError(syntax);

        bool Unknown(SqlExpression operand) => UntypedArrayArgument(operand) ||
            operand is SqlParameterExpression && StaticTypeOf(operand) == DatabaseType.Null;
    }

    private DatabaseTypeInfo? ScalarElement(SqlExpression syntax)
    {
        if (UntypedArrayArgument(syntax)) { return null; }
        RejectEnumElement(syntax);
        var type = StaticTypeOf(syntax);
        if (type == DatabaseType.Int64) { type = TableArgumentType(syntax); }
        if (type == DatabaseType.Array || SqlSpatialModifier.IsSpatial(type)) { throw SqlArray.Invalid().At(syntax.Location); }
        return type == DatabaseType.Null ? null : new DatabaseTypeInfo(type);
    }

    private static DatabaseTypeInfo CommonArrayElement(DatabaseTypeInfo? first, DatabaseTypeInfo? second, SqlExpression syntax)
    {
        if (first is null || second is null || first.Type == second.Type)
        {
            return new DatabaseTypeInfo((first ?? second ?? SqlArrayFunction.TextElement).Type);
        }
        if (SqlFunctionResolver.IsNumeric(first.Type) && SqlFunctionResolver.IsNumeric(second.Type))
        { return new DatabaseTypeInfo(ScalarNumericAlternative(first.Type, second.Type)); }
        if (IsArrayText(first.Type) && IsArrayText(second.Type)) { return SqlArrayFunction.TextElement; }
        if (SqlTemporalArithmetic.IsCalendar(first.Type) && SqlTemporalArithmetic.IsCalendar(second.Type))
        { return new DatabaseTypeInfo(AlternativeType(first.Type, second.Type)); }
        throw ArrayOperandError(syntax);
    }

    private DatabaseTypeInfo ArrayFunctionElement(SqlFunctionCallExpression call, string name)
    {
        var args = call.Arguments;
        if (name == "STRING_TO_ARRAY") { return SqlArrayFunction.TextElement; }
        if (name == "ARRAY_CAT")
        {
            RejectEnumElement(args[0]);
            RejectEnumElement(args[1]);
            var known = ElementOf(args[0]) ?? ElementOf(args[1]) ?? SqlArrayFunction.TextElement;
            return CommonArrayElement(RequireArray(args[0], known), RequireArray(args[1], known), call);
        }
        if (name is "ARRAY_APPEND" or "ARRAY_PREPEND")
        {
            int index = name == "ARRAY_APPEND" ? 0 : 1;
            var scalar = ScalarElement(args[1 - index]);
            var array = RequireArray(args[index], scalar ?? SqlArrayFunction.TextElement);
            return CommonArrayElement(array, scalar, call);
        }
        if (name is "CARDINALITY" or "ARRAY_LENGTH" or "ARRAY_TO_STRING") { return RequireArray(args[0]); }
        var searched = ScalarElement(args[1]);
        var replacement = name == "ARRAY_REPLACE" ? ScalarElement(args[2]) : null;
        var inferred = CommonArrayElement(searched, replacement, call);
        var element = CommonArrayElement(RequireArray(args[0], inferred), searched, call);
        return CommonArrayElement(element, replacement, call);
    }

    private SqlBoundArrayCall BindArrayCall(string name, System.Collections.Generic.IReadOnlyList<SqlExpression> syntax,
        SqlBoundExpression[] args, DatabaseTypeInfo element, SqlBoundCollation collation, SqlExpression source, bool concat = false)
    {
        for (int i = 0; i < args.Length; i++)
        {
            if (name == "STRING_TO_ARRAY" || name == "ARRAY_TO_STRING" && i > 0)
            {
                var type = StaticTypeOf(syntax[i]);
                if (type != DatabaseType.Null && !IsArrayText(type)) { throw ArrayOperandError(syntax[i]); }
                args[i] = BindArrayScalar(syntax[i], BindTextArgument(syntax[i], args[i]), SqlArrayFunction.TextElement, type);
            }
            else if (name == "ARRAY_LENGTH" && i == 1 || name == "ARRAY_POSITION" && i == 2)
            {
                args[i] = BindIndex(syntax[i], args[i])!;
            }
            else if (name == "ARRAY_CAT" || i == (name == "ARRAY_PREPEND" ? 1 : 0))
            {
                args[i] = ApplyArrayType(syntax[i], args[i], element);
            }
            else
            {
                CheckCollectionElement(args[i]);
                args[i] = BindArrayScalar(syntax[i], args[i], element, StaticTypeOf(syntax[i]));
            }
        }
        return new SqlBoundArrayCall(name, args, element, collation, source.Location, concat);
    }

    private object? EvaluateArraySubscript(SqlBoundArraySubscript subscript, object?[] row, bool copySharedBinary)
    {
        if (EvaluateCore(subscript.Operand, row) is not SqlArray array) { return null; }
        var work = SqlJsonPathExecution.ForExpression(_cancellationToken);
        work.CheckCancellation();
        long mark = work.Reserved;
        try
        {
            int? upper = subscript.UpperBound is null ? array.Values.Length : SqlArrayOperations.Index(EvaluateCore(subscript.UpperBound, row));
            if (!subscript.IsSlice) { return upper >= 1 && upper <= array.Values.Length ? Deliver(array.Values[upper.Value - 1], copySharedBinary) : null; }
            int? lower = subscript.LowerBound is null ? 1 : SqlArrayOperations.Index(EvaluateCore(subscript.LowerBound, row));
            if (lower is not int low || upper is not int high) { return null; }
            if (BuildsArray(subscript.Operand)) { work.ReserveArray(array.Size); }
            return SqlArrayOperations.Slice(array, low, high, work);
        }
        catch (OverflowException failure) { throw SqlEvaluationException.FromArithmetic(failure).At(subscript.Location); }
        finally { work.ReleaseTo(mark); }
    }

    private object? EvaluateArrayCall(SqlBoundArrayCall call, object?[] row)
    {
        var work = SqlJsonPathExecution.ForExpression(_cancellationToken);
        long mark = work.Reserved;
        try
        {
            if (call.Name == "ARRAY_CAT")
            {
                var first = EvaluateCore(call.Arguments[0], row) as SqlArray;
                if (first is not null && BuildsArray(call.Arguments[0])) { work.ReserveArray(first.Size); }
                var second = EvaluateCore(call.Arguments[1], row) as SqlArray;
                if (second is not null && BuildsArray(call.Arguments[1])) { work.ReserveArray(second.Size); }
                return SqlArrayOperations.Concatenate(first, second, call.Element, work);
            }
            work.ReserveArray(24 + 8L * call.Arguments.Length);
            var args = new object?[call.Arguments.Length];
            for (int i = 0; i < args.Length; i++)
            {
                var argument = call.Arguments[i];
                args[i] = EvaluateCore(argument, row);
                if (args[i] is SqlArray array && BuildsArray(argument)) { work.ReserveArray(array.Size); }
            }
            return SqlArrayOperations.Evaluate(call.Name, args, call.Element, call.Collation.Resolve(_subqueryValues), work);
        }
        catch (OverflowException failure) { throw SqlEvaluationException.FromArithmetic(failure).At(call.Location); }
        catch (SqlExecutionException failure) when (failure.Diagnostics[0].Start is null) { throw failure.At(call.Location); }
        finally { work.ReleaseTo(mark); }
    }

    private static bool BuildsArray(SqlBoundExpression expression) => expression is SqlBoundArray or SqlBoundArrayCall
        or SqlBoundRegexpCall { Function.ReturnType.Storage.Type: DatabaseType.Array }
        or SqlBoundArraySubscript { IsSlice: true } or SqlBoundCast { Target.Storage.Type: DatabaseType.Array };

    private object? EvaluateQuantifiedArrayComparison(SqlBoundQuantifiedArrayComparison expression, object?[] row)
    {
        var value = EvaluateCore(expression.Operand, row);
        if (EvaluateCore(expression.Array, row) is not SqlArray array) { return null; }
        bool all = expression.Quantifier == SqlComparisonQuantifier.All;
        if (array.Values.Length == 0) { return Box(all); }
        if (value is null) { return null; }
        var collation = expression.Collation.Resolve(_subqueryValues);
        var token = SqlJsonPathExecution.ExpressionToken(_cancellationToken);
        // Scalar operators with one exact and one approximate numeric input
        // select double-precision comparison in PostgreSQL's operator lattice.
        bool approximate = value is float or double || array.Element.Type is DatabaseType.Float32 or DatabaseType.Float64;
        if (expression.Lookup(array, all, approximate, token) is { } set)
        {
            var result = set.Probe(value, expression.Operator, all, token);
            return result is bool hit ? Box(hit) : null;
        }
        double number = approximate ? Convert.ToDouble(value, CultureInfo.InvariantCulture) : 0;
        bool unknown = false;
        foreach (var candidate in array.Values)
        {
            token.ThrowIfCancellationRequested();
            if (candidate is null) { unknown = true; continue; }
            int order = approximate ? CompareApproximate(number, Convert.ToDouble(candidate, CultureInfo.InvariantCulture))
                : SqlArray.CompareElements(value, candidate, collation);
            bool matches = ComparisonMatches(expression.Operator, order, expression.Location);
            if (matches != all) { return Box(matches); }
        }
        return unknown ? null : Box(all);
    }

    internal static int CompareApproximate(double left, double right)
        => double.IsNaN(left) ? double.IsNaN(right) ? 0 : 1 : double.IsNaN(right) ? -1 : left.CompareTo(right);
}
