using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.CompilerServices;

using Assimalign.Cohesion.Database.Sql.Language;
using Assimalign.Cohesion.Database.Language;
using Assimalign.Cohesion.Database.Types;

using Assimalign.Cohesion.Database.Execution.Internal;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal sealed partial class SqlExpressionEvaluator
{
    /// <summary>
    /// Compiles an expression against this scope into the bound tree the evaluator walks for every
    /// row: columns become ordinals, parameters their supplied values, literals parsed values, calls
    /// the functions their signatures resolved to, subqueries the slots their plans fill, and each
    /// comparison carries the collation it uses.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Binding raises nothing the unbound evaluator raised only when it reached a node: such a node
    /// binds as a <see cref="SqlBoundFailure"/> that raises the same failure when evaluated, so a
    /// statement over an empty table, or one whose short-circuit skips the node, still succeeds.
    /// Missing parameters are the exception: the request contract rejects them during planning
    /// and binding, before a data row is read or written (#1102).
    /// CASE/COALESCE common-type checks and unknown literal input conversions also run during
    /// binding, including skipped alternatives (#1788).
    /// The walk checks the stack before it descends (#1151), as every expression walker does, so a
    /// tree the thread cannot walk fails the statement with <c>CS05004</c>.
    /// </para>
    /// <para>
    /// Each node's collation candidate is computed from its operands' as the walk returns, so a
    /// statement binds in one pass however deeply its comparisons nest; the unbound evaluator walked
    /// both operand trees again for every comparison of every row.
    /// </para>
    /// </remarks>
    /// <param name="expression">The expression.</param>
    /// <returns>The bound expression.</returns>
    /// <exception cref="InsufficientExecutionStackException">The thread has too little stack left to walk the expression.</exception>
    internal SqlBoundExpression Bind(SqlExpression expression) => Bind(expression, out SqlCollationCandidate _);

    // Ignored identity values still undergo parse-time input conversion and the engine's
    // existing constant folds. Preserve those failures before the bound value is discarded.
    internal SqlBoundExpression BindIgnoredIdentityInput(SqlExpression expression)
    {
        bool previous = _validatingIgnoredIdentityInput;
        _validatingIgnoredIdentityInput = true;
        try { return Bind(expression); }
        finally { _validatingIgnoredIdentityInput = previous; }
    }

    /// <summary>Binds a Boolean position, coercing only untyped Boolean string literals.</summary>
    internal SqlBoundExpression BindPredicate(SqlExpression expression)
        => Bind(expression, out SqlCollationCandidate _, requireBoolean: true);

    /// <summary>
    /// Binds an expression whose values are compared on their own — an <c>ORDER BY</c> key, a
    /// <c>DISTINCT</c> output, a grouping key or an aggregate's operand — together with the collation
    /// they compare under.
    /// </summary>
    /// <param name="expression">The expression.</param>
    /// <param name="collation">The collation the expression's values compare under.</param>
    /// <returns>The bound expression.</returns>
    internal SqlBoundExpression Bind(SqlExpression expression, out SqlBoundCollation collation)
    {
        var bound = Bind(expression, out SqlCollationCandidate candidate);
        collation = SqlBoundCollation.Of(candidate, default, _defaultCollation);
        return bound;
    }

    // Comparison permission applies to a direct column only. A cast, function or
    // other scalar binds its own operands in the ordinary value context. The type of
    // the other side does not matter, because every pair of types compares by value.
    internal SqlBoundExpression BindKey(SqlExpression expression, out SqlBoundCollation collation)
    {
        var bound = Bind(expression, out SqlCollationCandidate candidate, comparison: true);
        collation = SqlBoundCollation.Of(candidate, default, _defaultCollation);
        return bound;
    }

    // Resolving a column for metadata or key discovery must not promote an
    // earlier comparison to a value read. Its scalar binding decides that.
    internal SqlBoundExpression BindComparisonColumn(SqlColumnReferenceExpression column)
        => Bind(column, out SqlCollationCandidate _, comparison: true);

    /// <summary>Retains collation provenance for projected expressions without resolving deferred terms early.</summary>
    internal SqlBoundExpression Bind(SqlExpression expression, out SqlBoundCollation collation, out SqlCollationCandidate candidate)
    {
        var bound = Bind(expression, out candidate);
        collation = SqlBoundCollation.ForValue(candidate, _defaultCollation);
        return bound;
    }

    /// <summary>
    /// Resolves the collation for DISTINCT aggregate arguments and COUNT(*).
    /// Enum labels retain exact equality even after conversion for a text parameter.
    /// </summary>
    /// <param name="expression">The expression.</param>
    /// <returns>The collation.</returns>
    internal SqlBoundCollation BindCollation(SqlExpression expression)
        => _functions.Types.HasEnums && EnumType(expression) is not null
            ? new SqlBoundCollation(Collation.Binary)
            : SqlBoundCollation.Of(FindCollation(expression, bound: true), default, _defaultCollation);

    /// <remarks>
    /// <para>
    /// A thin dispatcher: each level of a tree costs the walk this frame and one helper's, and the
    /// operand candidates, the collection-expression buffers and any closure live in the helpers
    /// only. With every case inline, this one recursive frame held all of them, and binding ran out
    /// of stack 10 to 23% shallower than the parser had read the same text, so a persisted CHECK
    /// that opened before could fail to open on the same thread. The helpers are kept out of line
    /// (<see cref="MethodImplOptions.NoInlining"/>) for the same reason: an inlined helper's locals
    /// would land back in this frame.
    /// </para>
    /// <para>
    /// No failure closure is created on the success path: each <see cref="SqlBoundFailure"/> is
    /// built by a factory that takes what it captures as an argument, because a lambda over a
    /// method's parameter or switch-scoped local makes the compiler allocate its closure when the
    /// method (or the switch) is entered, on every call.
    /// </para>
    /// </remarks>
    // Statistical arguments retain their overload-specific normalization throughout this
    // walk; ordinary alternatives use the shared per-node common-type conversions.
    private SqlBoundExpression Bind(SqlExpression expression, out SqlCollationCandidate collation, bool requireBoolean = false, bool statisticsInput = false, bool comparison = false)
    {
        RuntimeHelpers.EnsureSufficientExecutionStack();

        if (requireBoolean && TryBooleanLiteral(expression, out bool flag))
        {
            collation = default;
            return new SqlBoundConstant(flag);
        }

        // A grouping plan binds complete key expressions and aggregate calls to result slots, and an
        // ordering binds aliases and ordinals to output slots; scalar expressions compose over them.
        if (_valueOrdinals is not null && _valueOrdinals.TryGetValue(expression, out int ordinal))
        {
            collation = FindCollation(expression, bound: true);
            if (!comparison && expression is SqlColumnReferenceExpression grouped &&
                _typing?.SlotScope is { } input && _projectionSources?.ContainsKey(expression) != true)
            {
                // A key given out through its group slot needs its original value.
                int source = input.ResolveColumn(grouped);
                if (source >= 0)
                {
                    if (grouped.TableAlias is null && grouped.SchemaName is null &&
                        input.MergedColumn(source)?.Value is SqlBoundColumn raw) { source = raw.Ordinal; }
                    input.MarkColumn(source);
                }
            }
            return BindValueSlot(expression, ordinal);
        }

        switch (expression)
        {
            case SqlLogicalExpression logical:
                return BindLogical(logical, out collation, statisticsInput);
            case SqlBinaryExpression binary:
                return BindBinary(binary, out collation, statisticsInput);
            case SqlUnaryExpression unary:
                return BindUnary(unary, out collation, statisticsInput);
            case SqlDistinctExpression distinct:
                return BindDistinct(distinct, out collation, statisticsInput);
            case SqlBooleanTestExpression test:
                return BindBooleanTest(test, out collation, statisticsInput);
            case SqlJsonFunctionExpression jsonFunction:
                return BindJsonFunction(jsonFunction, out collation, statisticsInput);
            case SqlIsJsonExpression json:
                return BindIsJson(json, out collation, statisticsInput);
            case SqlIsNullExpression isNull:
                return BindIsNull(isNull, out collation, statisticsInput);
            case SqlBetweenExpression between:
                return BindBetween(between, out collation, statisticsInput);
            case SqlQuantifiedComparisonExpression quantified:
                return BindQuantifiedComparison(quantified, out collation, statisticsInput);
            case SqlQuantifiedArrayComparisonExpression quantified:
                return BindQuantifiedArrayComparison(quantified, out collation);
            case SqlArraySubscriptExpression subscript:
                return BindArraySubscript(subscript, out collation);
            case SqlInExpression membership:
                return BindIn(membership, out collation, statisticsInput);
            case SqlLikeExpression like:
                return BindLike(like, out collation, statisticsInput);
            case SqlCaseExpression conditional:
                var boundCase = BindCase(conditional, out collation, requireBoolean, statisticsInput);
                return statisticsInput ? ConvertStatisticsAlternative(conditional, boundCase) : boundCase;
            case SqlFunctionCallExpression call:
                var boundCall = BindCall(call, out collation, requireBoolean, statisticsInput);
                return statisticsInput && SqlStandardLibrary.IsCommonTypeForm(call.FunctionName)
                    ? ConvertStatisticsAlternative(call, boundCall) : boundCall;
            case SqlArrayExpression array:
                return BindArray(array, null, out collation);
            case SqlCastExpression cast:
                return BindCast(cast, out collation, statisticsInput);
            case SqlCollateExpression collate:
                return BindCollate(collate, out collation, statisticsInput);
            default:
                return BindLeaf(expression, out collation, comparison);
        }
    }

    /// <summary>Binds a node without operands to bind, or one the executor does not evaluate.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private SqlBoundExpression BindLeaf(SqlExpression expression, out SqlCollationCandidate collation, bool comparison)
    {
        switch (expression)
        {
            case SqlSubqueryExpression or SqlExistsExpression:
                collation = CollationOf(expression, []);
                return _subquerySlots is not null && _subquerySlots.TryGetValue(expression, out var slot)
                    ? SearchInput(slot.SearchValue, new SqlBoundSubquery(slot.Id) { Independent = slot.Independent })
                    : NotMaterialized(expression.Location);
            case SqlNextValueExpression next:
                collation = default;
                return new SqlBoundSequence("NEXT VALUE FOR", [new SqlBoundConstant(SqlSequenceExecution.Name(next.Sequence))]);
            case SqlLiteralExpression literal:
                collation = CollationOf(expression, []);
                return BindLiteral(literal);
            case SqlColumnReferenceExpression column:
                collation = CollationOf(expression, []);
                return BindColumn(column, comparison);
            case SqlParameterExpression parameter:
                collation = CollationOf(expression, []);
                return BindParameter(parameter);
            default:
                collation = FindCollation(expression, bound: true);
                return Unsupported(expression.GetType().Name, expression.Location);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private SqlBoundExpression BindBinary(SqlBinaryExpression binary, out SqlCollationCandidate collation, bool statisticsInput)
    {
        if (SqlBoundRegex.IsOperator(binary.Operator))
        {
            return BindRegex(binary, binary.Left, binary.Right, null, false,
                binary.Operator is SqlBinaryOperator.RegexMatchInsensitive or SqlBinaryOperator.RegexNotMatchInsensitive,
                binary.Operator is SqlBinaryOperator.RegexNotMatch or SqlBinaryOperator.RegexNotMatchInsensitive,
                out collation, statisticsInput);
        }
        if (SqlJsonAccess.IsOperator(binary.Operator))
        {
            var types = new Dictionary<SqlExpression, DatabaseType>();
            var source = ValidateJsonOperand(binary.Left, selector: false, predicate: false, types);
            var selectorType = ValidateJsonOperand(binary.Right, selector: true, predicate: false, types);
            var operand = BindAlternativeOperand(binary.Left, out _, statisticsInput, types, jsonPosition: true);
            var selector = BindJsonInput(binary.Right, out var selectorCollation, statisticsInput, types);
            collation = binary.Operator == SqlBinaryOperator.JsonTextAccess ? selectorCollation : default;
            var step = new SqlBoundJsonStep(selector, selectorType, selectorType is DatabaseType.Int16 or DatabaseType.Int32, binary.Location);
            // Only adjacent AST arrows combine. CAST/COLLATE and all other expressions
            // are evaluation boundaries, even if their bound representation is transparent.
            if (binary.Left is SqlBinaryExpression previous && SqlJsonAccess.IsOperator(previous.Operator)
                && operand is SqlBoundJsonAccess { AsText: false } chain)
            {
                return new SqlBoundJsonAccess(chain.Operand, [.. chain.Steps, step], source, binary.Operator == SqlBinaryOperator.JsonTextAccess);
            }
            return new SqlBoundJsonAccess(operand, [step], source, binary.Operator == SqlBinaryOperator.JsonTextAccess);
        }
        if (SqlBitwise.IsBinary(binary.Operator))
        {
            // The operator validates wrapped operands before alternative binding can
            // refuse an unsupported parameter under the general common-type rule.
            var leftType = ValidateBitwiseOperand(binary.Left, SqlBitwise.Text(binary.Operator));
            var rightType = ValidateBitwiseOperand(binary.Right, SqlBitwise.Text(binary.Operator), SqlBitwise.IsShift(binary.Operator));
            var first = Bind(binary.Left, out _, statisticsInput: statisticsInput);
            var second = Bind(binary.Right, out _, statisticsInput: statisticsInput);
            collation = default;
            return new SqlBoundBitwise(binary.Operator, first, second, SqlBitwise.ResultType(binary.Operator, leftType, rightType), binary.Location);
        }
        bool compare = binary.Operator is SqlBinaryOperator.Equal or SqlBinaryOperator.NotEqual or SqlBinaryOperator.LessThan
            or SqlBinaryOperator.LessOrEqual or SqlBinaryOperator.GreaterThan or SqlBinaryOperator.GreaterOrEqual;
        var left = Bind(binary.Left, out SqlCollationCandidate leftCollation, statisticsInput: statisticsInput,
            comparison: compare);
        var right = Bind(binary.Right, out SqlCollationCandidate rightCollation, statisticsInput: statisticsInput,
            comparison: compare);
        if (binary.Operator is SqlBinaryOperator.QueryPhrase or SqlBinaryOperator.DoubleAmpersand)
        {
            var first = StaticTypeOf(binary.Left);
            var second = StaticTypeOf(binary.Right);
            if (SqlSpatialModifier.IsSpatial(first) || SqlSpatialModifier.IsSpatial(second))
            {
                // An untyped WKT literal takes the family of the other operand.
                if (binary.Left is SqlLiteralExpression { LiteralType: SqlLiteralType.String } && left is SqlBoundConstant { Value: string a })
                {
                    left = new SqlBoundConstant(SqlSpatial.Input(a, second));
                }
                else if (binary.Right is SqlLiteralExpression { LiteralType: SqlLiteralType.String } && right is SqlBoundConstant { Value: string b })
                {
                    right = new SqlBoundConstant(SqlSpatial.Input(b, first));
                }
                else if (first != second && first != DatabaseType.Null && second != DatabaseType.Null)
                {
                    throw new SqlPlanningException("CS02055", ErrorMessages.SpatialPairRequired, binary.Location);
                }
                collation = default;
                return new SqlBoundBinary(binary.Operator, left, right, new SqlBoundCollation(Collation.Binary), binary.Location);
            }
        }
        // A query selects the search signature in either position. Its other
        // operand must be a query or an unknown literal that can become one.
        if (binary.Operator is SqlBinaryOperator.TextMatch or SqlBinaryOperator.QueryPhrase ||
            binary.Operator is SqlBinaryOperator.DoubleAmpersand or SqlBinaryOperator.DoublePipe && (IsQuery(left) || IsQuery(right)) ||
            binary.Operator == SqlBinaryOperator.DoubleAmpersand && (IsVector(left) || IsVector(right)))
        {
            collation = default;
            return BindSearchOperator(binary, left, right);
        }
        if (binary.Operator == SqlBinaryOperator.DoubleAmpersand || IsContainmentOrDoubleAmpersand(binary.Operator) &&
            (StaticTypeOf(binary.Left) == DatabaseType.Array || StaticTypeOf(binary.Right) == DatabaseType.Array))
        {
            collation = default;
            return BindArrayComparison(binary, left, right, leftCollation, rightCollation);
        }
        if (SqlJsonbOperators.IsContainmentOrExistence(binary.Operator))
        {
            var leftType = StaticTypeOf(binary.Left);
            var rightType = StaticTypeOf(binary.Right);
            bool validRight = rightType == DatabaseType.Null || binary.Operator switch
            {
                SqlBinaryOperator.JsonExists => rightType is DatabaseType.String or DatabaseType.Character,
                SqlBinaryOperator.JsonExistsAny or SqlBinaryOperator.JsonExistsAll => rightType == DatabaseType.JsonBinary
                    || ElementOf(binary.Right)?.Type is DatabaseType.String or DatabaseType.Character,
                _ => rightType == DatabaseType.JsonBinary,
            };
            if (leftType is not (DatabaseType.JsonBinary or DatabaseType.Null) || !validRight ||
                leftType == DatabaseType.Null && left is SqlBoundParameter { Value: not null } ||
                rightType == DatabaseType.Null && right is SqlBoundParameter { Value: not null })
            { throw SqlJsonbOperators.InvalidOperands(binary.Operator, binary.Location); }
            if (binary.Operator == SqlBinaryOperator.JsonExists) { right = BindTextArgument(binary.Right, right); }

            collation = default;
            return new SqlBoundBinary(binary.Operator, left, right, new SqlBoundCollation(Collation.Binary), binary.Location);
        }
        if (compare)
        {
            left = BindCharacterComparand(binary.Left, left, binary.Right);
            right = BindCharacterComparand(binary.Right, right, binary.Left);
            collation = default;
            return new SqlBoundBinary(binary.Operator, left, right,
                SqlBoundCollation.Of(leftCollation.Comparand, rightCollation.Comparand, _defaultCollation), binary.Location);
        }
        if (binary.Operator is SqlBinaryOperator.Add or SqlBinaryOperator.Subtract or SqlBinaryOperator.Multiply
            or SqlBinaryOperator.Divide or SqlBinaryOperator.Modulo && _functions.Types.HasEnums &&
            (EnumType(binary.Left) is not null || EnumType(binary.Right) is not null))
        { throw SqlEnumOperations.Mismatch().At(binary.Location); }
        collation = default;
        if (binary.Operator == SqlBinaryOperator.DoublePipe)
        {
            collation = SqlCollationCandidate.Fold(leftCollation, rightCollation);
            if (StaticTypeOf(binary.Left) == DatabaseType.Array || StaticTypeOf(binary.Right) == DatabaseType.Array)
            {
                var (name, element) = ArrayConcatType(binary);
                return BindArrayCall(name, [binary.Left, binary.Right], [left, right], element,
                    new SqlBoundCollation(_defaultCollation), binary, concat: true);
            }
            // Concatenation uses the registered JSONB-to-text cast and its canonical spelling.
            left = BindConcatOperand(binary.Left, left);
            right = BindConcatOperand(binary.Right, right);
        }
        // Concatenation passes its candidate on without comparing the inputs.
        return new SqlBoundBinary(binary.Operator, left, right, new SqlBoundCollation(_defaultCollation), binary.Location);
    }

    // Validate result alternatives, not their selection conditions or explicitly cast inputs.
    // Supplied unsupported CLR parameter values still map to Null in static typing.
    // Unknown SQL literals instead convert at their CASE/COALESCE boundary.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private DatabaseType ValidateBitwiseOperand(SqlExpression expression, string op, bool shiftCount = false)
    {
        RuntimeHelpers.EnsureSufficientExecutionStack();
        switch (expression)
        {
            case SqlParameterExpression parameter when TryGetParameterValue(parameter, out var value) && value is not null:
                SqlBitwise.Validate(SqlBitwise.ValueType(value, op, expression.Location), op, expression.Location, shiftCount);
                break;
            case SqlCollateExpression collate:
                ValidateBitwiseOperand(collate.Operand, op, shiftCount);
                break;
            case SqlUnaryExpression { Operator: SqlUnaryOperator.Plus } plus:
                ValidateBitwiseOperand(plus.Operand, op, shiftCount);
                break;
            case SqlCaseExpression conditional:
                foreach (var clause in conditional.WhenClauses) { ValidateBitwiseAlternative(clause.Result, op, shiftCount); }
                if (conditional.ElseResult is not null) { ValidateBitwiseAlternative(conditional.ElseResult, op, shiftCount); }
                break;
            case SqlFunctionCallExpression call when SqlStandardLibrary.IsCommonTypeForm(call.FunctionName):
                foreach (var argument in call.Arguments) { ValidateBitwiseAlternative(argument, op, shiftCount); }
                break;
            case SqlFunctionCallExpression call when call.FunctionName.Equals("NULLIF", StringComparison.OrdinalIgnoreCase) && call.Arguments.Count > 0:
                ValidateBitwiseOperand(call.Arguments[0], op, shiftCount);
                break;
        }
        var type = StaticTypeOf(expression);
        SqlBitwise.Validate(type, op, expression.Location, shiftCount);
        return type;
    }

    private void ValidateBitwiseAlternative(SqlExpression alternative, string op, bool shiftCount)
    {
        while (alternative is SqlCollateExpression collate) { alternative = collate.Operand; }
        if (alternative is not SqlLiteralExpression { LiteralType: SqlLiteralType.String or SqlLiteralType.Null })
        { ValidateBitwiseOperand(alternative, op, shiftCount); }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private SqlBoundExpression BindCharacterComparand(SqlExpression syntax, SqlBoundExpression bound, SqlExpression other)
    {
        if (_functions.Types.HasEnums && EnumType(other) is { } enumeration)
        {
            return BindEnum(syntax, bound, enumeration);
        }
        var type = StaticTypeOf(other);
        if (type == DatabaseType.Array && bound is SqlBoundConstant { Value: string input } &&
            syntax is SqlLiteralExpression && OutputTypeInfo(other) is { } target)
        {
            return new SqlBoundConstant(SqlArray.ConvertTo(input, target, false));
        }
        return BindCharacterComparand(syntax, bound, type);
    }

    private static SqlBoundExpression BindCharacterComparand(SqlExpression syntax, SqlBoundExpression bound, DatabaseType otherType)
    {
        SqlSpatial.RequireComparable(otherType);
        if (otherType != DatabaseType.Character) { return bound; }
        while (syntax is SqlCollateExpression collate) { syntax = collate.Operand; }
        // Untyped literals/parameters take the CHAR operand's identity without length coercion.
        return (syntax, bound) switch
        {
            (SqlLiteralExpression { LiteralType: SqlLiteralType.String }, SqlBoundConstant { Value: string text })
                => new SqlBoundConstant(new SqlCharacter(text)),
            (SqlParameterExpression, SqlBoundParameter { Value: string text } parameter)
                => new SqlBoundParameter(parameter.Name, new SqlCharacter(text)),
            _ => bound,
        };
    }

    private SqlBoundExpression BindConcatOperand(SqlExpression syntax, SqlBoundExpression value)
        => StaticTypeOf(syntax) == DatabaseType.JsonBinary
            ? new SqlBoundCast(value, "TEXT", SqlType.Text, ResolveExpressionCasts(syntax, null, SqlType.Text, syntax.Location),
                _functions.Database, _defaultCollation, sourceType: DatabaseType.JsonBinary)
            : BindTextArgument(syntax, value);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private SqlBoundExpression BindDistinct(SqlDistinctExpression distinct, out SqlCollationCandidate collation, bool statisticsInput)
    {
        var left = Bind(distinct.Left, out SqlCollationCandidate leftCollation, statisticsInput: statisticsInput, comparison: true);
        var right = Bind(distinct.Right, out SqlCollationCandidate rightCollation, statisticsInput: statisticsInput, comparison: true);
        left = BindCharacterComparand(distinct.Left, left, distinct.Right);
        right = BindCharacterComparand(distinct.Right, right, distinct.Left);
        collation = default;
        return new SqlBoundDistinct(left, right, distinct.IsNegated,
            SqlBoundCollation.Of(leftCollation.Comparand, rightCollation.Comparand, _defaultCollation), distinct.Location);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private SqlBoundExpression BindBooleanTest(SqlBooleanTestExpression test, out SqlCollationCandidate collation, bool statisticsInput)
    {
        var operand = Bind(test.Operand, out SqlCollationCandidate _, requireBoolean: true, statisticsInput: statisticsInput);
        var type = StaticTypeOf(test.Operand);
        if (type is not (DatabaseType.Boolean or DatabaseType.Null) && !TryBooleanLiteral(test.Operand, out _)
            && operand is not (SqlBoundCase { ResultType: DatabaseType.Boolean } or SqlBoundCoalesce { ResultType: DatabaseType.Boolean }))
        {
            throw new SqlPlanningException("CS02003", ErrorMessages.BooleanTestOperand, test.Location);
        }
        collation = default;
        return new SqlBoundBooleanTest(operand, test.TruthValue, test.IsNegated, test.Location);
    }

    private SqlBoundExpression BindIsNull(SqlIsNullExpression isNull, out SqlCollationCandidate collation, bool statisticsInput)
    {
        var operand = Bind(isNull.Operand, out SqlCollationCandidate _, statisticsInput: statisticsInput, comparison: true);
        collation = default;
        return new SqlBoundIsNull(operand, isNull.IsNegated);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private SqlBoundExpression BindBetween(SqlBetweenExpression between, out SqlCollationCandidate collation, bool statisticsInput)
    {
        var operand = Bind(between.Operand, out SqlCollationCandidate operandCollation, statisticsInput: statisticsInput, comparison: true);
        var low = Bind(between.Low, out SqlCollationCandidate lowCollation, statisticsInput: statisticsInput, comparison: true);
        var high = Bind(between.High, out SqlCollationCandidate highCollation, statisticsInput: statisticsInput, comparison: true);
        // PostgreSQL parse_expr.c:1325-1333 binds the two comparisons separately.
        // Neither bound may change the value used to compare against the other.
        var lowOperand = BindCharacterComparand(between.Operand, operand, between.Low);
        var highOperand = BindCharacterComparand(between.Operand, operand, between.High);
        low = BindCharacterComparand(between.Low, low, between.Operand);
        high = BindCharacterComparand(between.High, high, between.Operand);
        collation = default;
        return new SqlBoundBetween(lowOperand, highOperand, low, high, between.IsNegated, between.IsSymmetric,
            SqlBoundCollation.Of(operandCollation.Comparand, lowCollation.Comparand, _defaultCollation),
            SqlBoundCollation.Of(operandCollation.Comparand, highCollation.Comparand, _defaultCollation));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private SqlBoundExpression BindLike(SqlLikeExpression like, out SqlCollationCandidate collation, bool statisticsInput)
    {
        if (like.IsSimilar)
        {
            return BindRegex(like, like.Operand, like.Pattern, like.Escape, true, false, like.IsNegated, out collation, statisticsInput);
        }
        var operand = BindText(like.Operand, out var operandCollation, statisticsInput);
        var pattern = BindText(like.Pattern, out var patternCollation, statisticsInput);
        SqlCollationCandidate escapeCollation = default;
        var escape = like.Escape is null ? new SqlBoundConstant("\\") : BindText(like.Escape, out escapeCollation, statisticsInput);
        collation = default;
        var effective = SqlBoundCollation.Of(SqlCollationCandidate.Fold(operandCollation, patternCollation),
            escapeCollation, _defaultCollation);
        // Immutable constants (including parameters) compile once, and invalid constants fail
        // before rows are read, including an empty table. NULL ESCAPE remains UNKNOWN.
        SqlLikePattern? compiled = null;
        try
        {
            if (TryLikeConstant(escape, out var escapeValue) && escapeValue is not null)
            {
                SqlLikePattern.ValidateEscape(LikeText(escapeValue));
                if (TryLikeConstant(pattern, out var patternValue) && patternValue is not null)
                {
                    compiled = SqlLikePattern.Compile(LikeText(patternValue), LikeText(escapeValue), _cancellationToken);
                    if (effective.IsFixed) { compiled = compiled.Normalize(effective.Resolve(null), like.IsCaseInsensitive); }
                }
            }
        }
        catch (SqlPlanningException exception) when (exception.Diagnostics[0].Start is null && like.Location is not null)
        {
            throw exception.At(like.Location);
        }
        return new SqlBoundLike(operand, pattern, escape, like.IsNegated, effective, compiled, like.Location, like.IsCaseInsensitive);
    }

    private SqlBoundExpression BindText(SqlExpression syntax, out SqlCollationCandidate collation, bool statisticsInput)
        => BindTextArgument(syntax, Bind(syntax, out collation, statisticsInput: statisticsInput));

    private static bool TryLikeConstant(SqlBoundExpression expression, out object? value)
    {
        RuntimeHelpers.EnsureSufficientExecutionStack();
        switch (expression)
        {
            // A typed CAST pattern is validated only when a row reaches LIKE.
            case SqlBoundConstant { FoldedFrom: null } constant: value = constant.Value; return true;
            case SqlBoundParameter parameter: value = parameter.Value; return true;
            case SqlBoundBinary { Operator: SqlBinaryOperator.DoublePipe } concat
                when TryLikeConstant(concat.Left, out var left) && TryLikeConstant(concat.Right, out var right):
                value = left is null || right is null ? null : SqlCastText.Format(left) + SqlCastText.Format(right);
                return true;
            default: value = null; return false;
        }
    }

    private static string LikeText(object? value) => Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty;

    /// <remarks>
    /// The target resolves once, here: a built-in type the parser resolved, or a domain of the engine's
    /// type catalog (phase E3); a name the catalog does not know binds as the failure it raises when
    /// evaluated (the planner reports it while planning first). The casts of the registry the CAST may
    /// apply are chosen here too, by the storage type of the value they convert, so a row looks up
    /// nothing: a cast from the operand's domain, when the plan knows it, before a cast from its storage
    /// type, and for a domain target a cast to its base type when none to the domain is registered.
    /// </remarks>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private SqlBoundExpression BindCast(SqlCastExpression cast, out SqlCollationCandidate collation, bool statisticsInput)
    {
        if (cast.Operand is SqlArrayExpression array && cast.TargetTypeInfo?.ElementType is { } element)
        {
            return BindArray(array, element, out collation);
        }
        var operand = Bind(cast.Operand, out SqlCollationCandidate operandCollation, statisticsInput: statisticsInput);
        if (cast.TargetType.Equals("TSVECTOR", StringComparison.OrdinalIgnoreCase) ||
            cast.TargetType.Equals("TSQUERY", StringComparison.OrdinalIgnoreCase))
        {
            collation = default;
            if (StaticTypeOf(cast.Operand) is not (DatabaseType.Null or DatabaseType.String or DatabaseType.Character))
            { throw new SqlPlanningException("CS01006", ErrorMessages.TextOperandInvalid, cast.Location); }
            return new SqlBoundSpecialForm(cast.TargetType.ToUpperInvariant(), [operand], default);
        }
        if (cast.TargetType.Equals("REGCLASS", StringComparison.OrdinalIgnoreCase))
        { collation = default; return new SqlBoundSequence("REGCLASS", [BindTextArgument(cast.Operand, operand)]); }
        collation = CollationOf(cast, [operandCollation]);
        SqlType target;
        try
        {
            target = SqlPlanner.ResolveCastTarget(cast, _functions.Types);
        }
        catch (Exception exception) when (IsDeferrable(exception))
        {
            return CastTargetFailure(cast, _functions.Types);
        }

        if ((target.Storage.ElementType ?? target.Storage).Type is not (DatabaseType.String or DatabaseType.Character))
        { collation = default; }
        if (_functions.Types.HasEnums)
        {
            var source = EnumType(cast.Operand);
            if (source is not null && (target.Enum is not null && target.Enum != source ||
                target.Storage.Type is not (DatabaseType.String or DatabaseType.Character)) ||
                target.Enum is not null && StaticTypeOf(cast.Operand) is not (DatabaseType.Null or DatabaseType.String))
            {
                throw SqlEnumOperations.Mismatch().At(cast.Location);
            }
            if (target.Enum is { } type && cast.Operand is SqlLiteralExpression { LiteralType: SqlLiteralType.String } text)
            {
                var value = type.Convert(text.Value);
                if (target.IsEnum) { return new SqlBoundConstant(value); }
            }
        }
        var bound = new SqlBoundCast(operand, cast.TargetType, target, ResolveExpressionCasts(cast.Operand, SourceDomain(cast.Operand), target, cast.Location),
            _functions.Database, _defaultCollation, cast.Location, StaticTypeOf(cast.Operand), syntax: cast.Operand, scope: this);
        // PostgreSQL parse_coerce.c:233-249 converts an unknown string constant while
        // analyzing the CAST. Include text the engine already folded to a constant;
        // typed numeric casts remain deferred and can be discarded.
        if (_validatingIgnoredIdentityInput && operand is SqlBoundConstant { Value: string or SqlCharacter })
        {
            object? value = Evaluate(bound, []);
            return operand is SqlBoundParameterConstant ? new SqlBoundParameterConstant(value) : new SqlBoundConstant(value);
        }
        return FoldCast(bound);
    }

    private SqlBoundExpression FoldCast(SqlBoundCast cast)
    {
        if (!_foldConstants || _validatingIgnoredIdentityInput ||
            cast.Operand is not (SqlBoundConstant or SqlBoundParameter)) { return cast; }
        var value = cast.Operand is SqlBoundConstant constant ? constant.Value : ((SqlBoundParameter)cast.Operand).Value;
        return SqlCastConverter.UsesBuiltin(cast, value)
            ? Fold(cast, cast.Operand is SqlBoundParameter or SqlBoundParameterConstant) : cast;
    }

    private SqlCast?[] ResolveExpressionCasts(SqlExpression operand, SqlType? source, SqlType target, Location? location = null)
    {
        var conversions = _functions.Types.ResolveCasts(source, target);
        if (_bindingContext == SqlBindingContext.IndexPredicate || IsVirtualGeneration)
        { SqlPartialIndexPredicate.ValidateConversions(conversions, target, operand, this, location); }
        return conversions;
    }

    /// <summary>
    /// The domain a CAST's operand is known to be of while planning: a column of a domain, or a CAST to
    /// one, under any COLLATE; null for any other operand, whose casts are its storage type's. An
    /// expression over a domain's value (<c>COALESCE</c>, <c>CASE</c>, arithmetic) has the base type,
    /// so a cast from the domain does not apply to it: the dialect documents the shape.
    /// </summary>
    internal SqlType? SourceDomain(SqlExpression operand)
    {
        while (operand is SqlCollateExpression collate)
        {
            operand = collate.Operand;
        }

        switch (operand)
        {
            case SqlColumnReferenceExpression column:
                try
                {
                    return ColumnMetadata(column).DomainName is { } name && _functions.Types.TryGetDomain(name, out var domain)
                        ? domain
                        : null;
                }
                catch (DatabaseException)
                {
                    return null;
                }
            case SqlCastExpression inner:
                return TryResolveCastTarget(inner) is { IsDomain: true } target ? target : null;
            case SqlJsonFunctionExpression json:
                return JsonReturning(json) is { IsDomain: true } jsonTarget ? jsonTarget : null;
            default:
                return null;
        }
    }

    /// <summary>
    /// Resolves a CAST's target for the planner's own questions (a static type, a source domain),
    /// without raising: null when the target does not resolve, which planning reports on its own.
    /// </summary>
    /// <param name="cast">The CAST.</param>
    /// <returns>The target type, or null.</returns>
    internal SqlType? TryResolveCastTarget(SqlCastExpression cast)
    {
        try
        {
            return SqlPlanner.ResolveCastTarget(cast, _functions.Types);
        }
        catch (DatabaseException)
        {
            return null;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private SqlBoundExpression BindCollate(SqlCollateExpression collate, out SqlCollationCandidate collation, bool statisticsInput)
    {
        // COLLATE changes how a value compares, never the value: the operand stands for it.
        var operand = Bind(collate.Operand, out SqlCollationCandidate operandCollation, statisticsInput: statisticsInput);
        collation = CollationOf(collate, [operandCollation]);
        return operand;
    }

    /// <remarks>
    /// The literal is parsed once, here. One its type cannot hold (an integer beyond BIGINT, a
    /// numeric that DECIMAL cannot represent exactly) binds as a failure that parses it again when
    /// evaluated, so the evaluator still raises the literal's own overflow: coded at the evaluation
    /// boundary as <c>CS02002</c>, and reported by an enclosing CAST as a conversion failure.
    /// </remarks>
    private static SqlBoundExpression BindLiteral(SqlLiteralExpression literal)
    {
        if (literal.LiteralType == SqlLiteralType.Null)
        {
            return SqlBoundConstant.Null;
        }

        try
        {
            return new SqlBoundConstant(EvaluateLiteral(literal));
        }
        catch (Exception exception) when (IsDeferrable(exception))
        {
            return LiteralFailure(literal);
        }
    }

    private SqlBoundExpression BindColumn(SqlColumnReferenceExpression column, bool comparison)
    {
        try
        {
            int ordinal = ResolveColumn(column, comparison);
            if (ordinal < 0) { return new SqlBoundOuterColumn(OuterReference(ordinal)); }
            if (column.TableAlias is null && column.SchemaName is null && MergedColumn(ordinal) is { } merged)
            {
                if (!comparison && merged.Value is SqlBoundColumn raw) { MarkColumn(raw.Ordinal); }
                return merged.Value;
            }
            return BindSourceColumn(ordinal, comparison);
        }
        catch (Exception exception) when (IsDeferrable(exception))
        {
            // Planning validates every column first; a scope that did not reports it when evaluated.
            return ColumnFailure(column);
        }
    }

    internal void MarkColumn(int ordinal, bool comparison = false)
    {
        if (SqlStatementBinding.IgnoresOutput) { return; }
        ColumnReads(ordinal, out int local)?.Mark(local, comparison);
    }

    private SqlReadColumns? ColumnReads(int ordinal, out int local)
    {
        local = ordinal;
        if (RelationBindings is not { } bindings) { return Reads; }
        // An ON namespace may contain only a slice of the join. Offsets are absolute.
        for (int i = 0; i < bindings.Count; i++)
        {
            var binding = bindings[i];
            local = ordinal - binding.Offset;
            if ((uint)local < (uint)binding.Source.Columns.Count) { return binding.Source.Reads; }
        }
        return null;
    }

    internal SqlBoundExpression BindSourceColumn(int ordinal, bool comparison = false)
    {
        MarkColumn(ordinal, comparison);
        if (_columns[ordinal].Generation is not { IsVirtual: true } generation)
        {
            var input = new SqlBoundColumn(ordinal + GenerationOffset);
            return SearchInput(_columns[ordinal].SearchValue, input);
        }

        // Rebind the canonical, pinned program in its own namespace, shifting
        // input slots for joins, EXCLUDED and MERGE. A virtual reference is a
        // scalar expression, never a physical key or a pass-through ordinal.
        var bound = SqlPlanExecutor.BindGeneration(generation.Source!, generation.Ordinal, _defaultCollation,
            _functions, _cancellationToken, out _, offset: ordinal - generation.Ordinal, deferBindingFailure: true);
        // The virtual cell is the presence bit for null extension. The generation
        // program's inputs are local to the table, even in a joined frame.
        foreach (int input in bound.Inputs) { MarkColumn(ordinal - generation.Ordinal + input); }
        SqlStatementBinding.Include(bound.StatementUsage);
        return new SqlBoundVirtualColumn(ordinal, _columns[ordinal], bound.Value);
    }

    private SqlBoundExpression BindParameter(SqlParameterExpression parameter)
        => TryGetParameterValue(parameter, out object? value)
            ? new SqlBoundParameter(parameter.ParameterName, value)
            : MissingParameter(parameter.ParameterName, parameter.Location);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private SqlBoundExpression BindLogical(SqlLogicalExpression logical, out SqlCollationCandidate collation, bool statisticsInput)
    {
        // Every term of the chain at one level, however long the chain (#1151).
        var operands = new SqlBoundExpression[logical.Operands.Count];
        for (int index = 0; index < operands.Length; index++)
        {
            operands[index] = Bind(logical.Operands[index], out SqlCollationCandidate _, requireBoolean: true, statisticsInput: statisticsInput);
        }

        collation = default;
        return new SqlBoundLogical(logical.Operator == SqlLogicalOperator.Or, operands, logical.Location);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private SqlBoundExpression BindUnary(SqlUnaryExpression unary, out SqlCollationCandidate collation, bool statisticsInput)
    {
        // The BIGINT minimum's magnitude is one past BIGINT's maximum, so its literal cannot be
        // parsed before the sign applies. A negated integer literal of exactly that magnitude is
        // read as the signed literal it spells.
        if (unary.Operator == SqlUnaryOperator.Negate
            && unary.Operand is SqlLiteralExpression { LiteralType: SqlLiteralType.Integer } magnitude
            && ulong.TryParse(magnitude.Value, NumberStyles.None, CultureInfo.InvariantCulture, out ulong digits)
            && digits == bigIntMinimumMagnitude)
        {
            collation = CollationOf(unary, [FindCollation(magnitude, bound: true)]);
            return new SqlBoundConstant(long.MinValue);
        }

        if (unary.Operator == SqlUnaryOperator.BitwiseNot)
        {
            var type = ValidateBitwiseOperand(unary.Operand, "~");
            var value = Bind(unary.Operand, out SqlCollationCandidate candidate, statisticsInput: statisticsInput);
            collation = CollationOf(unary, [candidate]);
            return new SqlBoundBitwise(default, value, null, type == DatabaseType.Null ? DatabaseType.Int32 : type, unary.Location);
        }
        var operand = Bind(unary.Operand, out SqlCollationCandidate operandCollation, requireBoolean: unary.Operator == SqlUnaryOperator.Not, statisticsInput: statisticsInput);
        collation = unary.Operator == SqlUnaryOperator.Not ? default : CollationOf(unary, [operandCollation]);
        if (unary.Operator == SqlUnaryOperator.QueryNot)
        { return new SqlBoundSpecialForm("!!", [SearchLiteral(unary.Operand, operand, query: true)], default); }
        var bound = new SqlBoundUnary(unary.Operator, operand, unary.Location);

        // A sign over a constant is a constant, as PostgreSQL's grammar reads "-5" as the constant
        // -5 (doNegate, src/backend/parser/gram.y): computed once here, so an immutable call over it
        // folds too (ABS(-5)). One that fails is kept, and fails only when a row reaches it, as before.
        return (_foldConstants || _validatingIgnoredIdentityInput) && (unary.Operator is SqlUnaryOperator.Negate or SqlUnaryOperator.Plus) && operand.Kind == SqlBoundExpressionKind.Constant
            ? FoldSign(bound)
            : bound;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private SqlBoundExpression FoldSign(SqlBoundUnary sign)
    {
        try
        {
            return Folded(Evaluate(sign, []), sign, sign.Operand is SqlBoundParameterConstant);
        }
        catch (Exception exception) when (!_validatingIgnoredIdentityInput && IsDeferrable(exception))
        {
            return sign;
        }
    }

    private SqlBoundExpression BindSubqueryComparand(SqlExpression syntax, SqlBoundExpression value, SqlSubquerySlot slot)
    {
        if (_functions.Types.HasEnums)
        {
            if (slot.DomainName is { } name && _functions.Types.Find(name)?.Enum is { } type)
            {
                return BindEnum(syntax, value, type);
            }
            // A subquery output has already resolved its unknown literals, including a bare NULL, to text.
            if (EnumType(syntax) is not null)
            {
                throw SqlEnumOperations.Mismatch().At(syntax.Location);
            }
        }
        return BindCharacterComparand(syntax, value, slot.Type);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private SqlBoundExpression BindQuantifiedComparison(SqlQuantifiedComparisonExpression expression,
        out SqlCollationCandidate collation, bool statisticsInput)
    {
        var operand = Bind(expression.Operand, out SqlCollationCandidate operandCollation, statisticsInput: statisticsInput, comparison: true);
        collation = default; // The predicate produces BOOLEAN; collation belongs to its comparison.
        if (_subquerySlots is null || !_subquerySlots.TryGetValue(expression, out var slot))
        {
            return NotMaterialized(expression.Location);
        }
        operand = BindSubqueryComparand(expression.Operand, operand, slot);
        return slot.BindComparison(new SqlBoundQuantifiedComparison(operand, slot.Id, expression.Operator,
            expression.Quantifier == SqlComparisonQuantifier.All,
            SqlBoundCollation.Of(operandCollation, slot.Collation(expression.Subquery.Location), _defaultCollation),
            expression.Location));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private SqlBoundExpression BindIn(SqlInExpression membership, out SqlCollationCandidate collation, bool statisticsInput)
    {
        var values = membership.Values;
        var operand = Bind(membership.Operand, out SqlCollationCandidate operandCollation, statisticsInput: statisticsInput, comparison: true);
        collation = default;
        if (membership.Subquery is not null)
        {
            if (_subquerySlots is null || !_subquerySlots.TryGetValue(membership, out var slot))
            {
                return NotMaterialized(membership.Location);
            }

            operand = BindSubqueryComparand(membership.Operand, operand, slot);
            // Membership compares against the child column. When this IN node is
            // itself a term of a text expression its contribution is row-dependent.
            var child = slot.Collation(membership.Subquery.Location);
            collation = SqlCollationCandidate.Deferred(new SqlCollationSubqueryTerm(slot.Id, child, operandCollation));
            return slot.BindComparison(new SqlBoundInSubquery(operand, slot.Id,
                SqlBoundCollation.Of(operandCollation, child, _defaultCollation), membership.IsNegated));
        }

        if (values is null) { return MissingInValues(membership.Location); }

        var candidates = new SqlBoundExpression[values.Count];
        var comparisons = new SqlBoundCollation[values.Count];
        var referencesColumn = new bool[values.Count];
        int nonColumnCount = 0;
        DatabaseType comparisonType = InComparisonType(membership.Operand);
        for (int index = 0; index < candidates.Length; index++)
        {
            candidates[index] = Bind(values[index], out SqlCollationCandidate candidate, statisticsInput: statisticsInput, comparison: true);
            comparisons[index] = SqlBoundCollation.Of(operandCollation.Comparand, candidate.Comparand, _defaultCollation);
            referencesColumn[index] = ReferencesTableColumn(values[index]);
            if (!referencesColumn[index])
            {
                nonColumnCount++;
                // PostgreSQL parse_coerce.c:1397-1456, pg_cast.dat:313-325: the string
                // casts are implicit both ways, so the first non-unknown type wins.
                if (comparisonType == DatabaseType.Null) { comparisonType = InComparisonType(values[index]); }
            }
        }

        if (comparisonType == DatabaseType.Null) { comparisonType = DatabaseType.String; }
        var commonOperand = operand;
        bool grouped = nonColumnCount > 1 && (!_functions.Types.HasEnums ||
            TryBindEnumGroup(membership.Operand, values, referencesColumn, candidates, ref commonOperand));
        if (candidates.Length == 0 || grouped && nonColumnCount == candidates.Length)
        {
            return new SqlBoundIn(commonOperand, candidates, comparisons, comparisonType, membership.IsNegated);
        }

        // PostgreSQL parse_expr.c:1163-1176 groups only non-Var candidates, and only
        // when there are at least two. Each remaining comparison binds independently
        // (:1273-1279), just as the corresponding = OR = / <> AND <> expression does.
        var terms = new List<SqlBoundExpression>();
        if (grouped)
        {
            var commonCandidates = new SqlBoundExpression[nonColumnCount];
            var commonCollations = new SqlBoundCollation[nonColumnCount];
            int commonIndex = 0;
            for (int index = 0; index < candidates.Length; index++)
            {
                if (referencesColumn[index]) { continue; }
                commonCandidates[commonIndex] = candidates[index];
                commonCollations[commonIndex++] = comparisons[index];
            }
            terms.Add(new SqlBoundIn(commonOperand, commonCandidates, commonCollations, comparisonType, membership.IsNegated));
        }
        for (int index = 0; index < candidates.Length; index++)
        {
            if (grouped && !referencesColumn[index]) { continue; }
            var left = BindCharacterComparand(membership.Operand, operand, values[index]);
            var right = BindCharacterComparand(values[index], candidates[index], membership.Operand);
            terms.Add(new SqlBoundBinary(membership.IsNegated ? SqlBinaryOperator.NotEqual : SqlBinaryOperator.Equal,
                left, right, comparisons[index]));
        }
        return terms.Count == 1 ? terms[0] : new SqlBoundLogical(!membership.IsNegated, terms.ToArray());
    }

    private DatabaseType InComparisonType(SqlExpression expression)
    {
        while (expression is SqlCollateExpression collate) { expression = collate.Operand; }
        var type = StaticTypeOf(expression);
        return type == DatabaseType.String && expression is SqlLiteralExpression or SqlParameterExpression
            ? DatabaseType.Null : type;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private SqlBoundExpression BindCase(SqlCaseExpression conditional, out SqlCollationCandidate collation, bool requireBoolean, bool statisticsInput, Dictionary<SqlExpression, DatabaseType>? alternativeTypes = null, bool jsonPosition = false)
    {
        alternativeTypes ??= new();
        SqlBoundExpression? input = null;
        SqlCollationCandidate inputCollation = default;
        if (conditional.Input is not null)
        {
            input = Bind(conditional.Input, out inputCollation, statisticsInput: statisticsInput);
        }

        // CASE conditions select a result; their collation does not describe that result.
        var resultType = AlternativeResultType(conditional, types: alternativeTypes, jsonPosition: jsonPosition);
        var element = resultType == DatabaseType.Array ? RequireArray(conditional) : null;
        var enumType = _functions.Types.HasEnums ? EnumType(conditional) : null;
        var clauses = conditional.WhenClauses;
        var whens = new SqlBoundWhen[clauses.Count];
        var results = new SqlCollationCandidate[clauses.Count + (conditional.ElseResult is null ? 0 : 1)];
        for (int index = 0; index < whens.Length; index++)
        {
            var condition = Bind(clauses[index].Condition, out SqlCollationCandidate conditionCollation, requireBoolean: input is null, statisticsInput: statisticsInput);
            if (conditional.Input is not null)
            {
                // A simple CASE fixes its input type before binding WHEN comparisons.
                // Even a bare string or NULL input is already text at this point.
                if (_functions.Types.HasEnums && EnumType(clauses[index].Condition) is not null && EnumType(conditional.Input) is null)
                { throw SqlEnumOperations.Mismatch().At(clauses[index].Condition.Location); }
                condition = BindCharacterComparand(clauses[index].Condition, condition, conditional.Input);
            }
            var result = BindAlternativeOperand(clauses[index].Result, out results[index], statisticsInput, alternativeTypes, jsonPosition);
            result = enumType is null ? CoerceAlternative(clauses[index].Result, result, resultType, alternativeTypes, jsonPosition, element)
                : BindEnum(clauses[index].Result, result, enumType);
            whens[index] = new SqlBoundWhen(condition, result,
                input is null ? default : SqlBoundCollation.Of(inputCollation.Comparand, conditionCollation.Comparand, _defaultCollation), clauses[index].Condition.Location);
        }

        SqlBoundExpression? elseResult = null;
        if (conditional.ElseResult is not null)
        {
            elseResult = BindAlternativeOperand(conditional.ElseResult, out results[^1], statisticsInput, alternativeTypes, jsonPosition);
            elseResult = enumType is null ? CoerceAlternative(conditional.ElseResult, elseResult, resultType, alternativeTypes, jsonPosition, element)
                : BindEnum(conditional.ElseResult, elseResult, enumType);
        }

        collation = (element?.Type ?? resultType) is DatabaseType.String or DatabaseType.Character
            ? CollationOf(conditional, results) : default;
        var bound = new SqlBoundCase(input, whens, elseResult, requireBoolean ? DatabaseType.Boolean : resultType);
        if (resultType != DatabaseType.String) { return bound; }
        var kind = SearchOutput(elseResult, null);
        foreach (var branch in whens)
        {
            if (kind != SqlSearchValue.None) { break; }
            kind = SearchOutput(branch.Result, null);
        }
        return SearchInput(kind, bound);
    }

    /// <summary>
    /// Binds a call to the overload it resolves to in the engine's function catalog: once, here,
    /// instead of for every row. A call the evaluator does not compute binds as the failure it raises
    /// when it is reached — <c>CS01006</c> for arguments no overload accepts, <c>CS01008</c> for
    /// arguments several accept equally well, "not supported by the executor yet" for a name outside
    /// the catalog or an aggregate outside the grouping plan that binds it to a slot — and its
    /// arguments, which never run, are not bound. <c>COALESCE</c> is a special form, evaluated lazily.
    /// An <see cref="SqlFunctionVolatility.Immutable"/> call whose arguments are all constants or
    /// parameters is folded here into its value using this binding operation's token (PostgreSQL's <c>evaluate_function</c>,
    /// <c>src/backend/optimizer/util/clauses.c</c>); one that fails is left to fail when it is reached.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private SqlBoundExpression BindCall(SqlFunctionCallExpression call, out SqlCollationCandidate collation, bool requireBoolean, bool statisticsInput, Dictionary<SqlExpression, DatabaseType>? alternativeTypes = null, bool jsonPosition = false)
    {
        if (SqlSequenceExecution.IsFunction(call.FunctionName))
        {
            SqlSequenceExecution.CheckCall(call);
            ResolveFunction(call);
            collation = default;
            var inputs = BindArguments(call.Arguments, out _);
            if (inputs.Length > 0) { inputs[0] = BindTextArgument(call.Arguments[0], inputs[0]); }
            return new SqlBoundSequence(call.FunctionName.ToUpperInvariant(), inputs);
        }
        if (SqlStandardLibrary.IsGrouping(call.FunctionName) && OuterGrouping(call) is { } grouping)
        {
            collation = default;
            return grouping;
        }
        bool commonType = SqlStandardLibrary.IsCommonTypeForm(call.FunctionName);
        if (!commonType && SqlStandardLibrary.IsEvaluatorForm(call.FunctionName))
        {
            ValidateEvaluatorForm(call);
            var operands = BindArguments(call.Arguments, out var specialCollation, statisticsInput, alternativeTypes, jsonPosition);
            collation = FindCollation(call, bound: true);
            // NULLIF uses equality's CHAR identity for untyped text, while returning the
            // original first value. PostgreSQL: src/backend/parser/parse_expr.c:1083.
            bool nullIf = call.FunctionName.Equals("NULLIF", StringComparison.OrdinalIgnoreCase);
            if (nullIf && _functions.Types.HasEnums && (EnumType(call.Arguments[0]) ?? EnumType(call.Arguments[1])) is { } enumType)
            {
                operands[0] = BindEnum(call.Arguments[0], operands[0], enumType);
                operands[1] = BindEnum(call.Arguments[1], operands[1], enumType);
                return new SqlBoundSpecialForm("NULLIF", operands, specialCollation, false, false);
            }
            bool firstCharacter = nullIf && !ReferenceEquals(operands[0], BindCharacterComparand(call.Arguments[0], operands[0], call.Arguments[1]));
            bool secondCharacter = nullIf && !ReferenceEquals(operands[1], BindCharacterComparand(call.Arguments[1], operands[1], call.Arguments[0]));
            var special = new SqlBoundSpecialForm(call.FunctionName.ToUpperInvariant(), operands, specialCollation, firstCharacter, secondCharacter);
            return nullIf ? SearchInput(SearchOutput(operands[0], null), special) : special;
        }
        SqlFunction? function = null;
        try
        {
            if (commonType)
            {
                CheckEvaluatorForm(call);
            }
            else
            {
                function = ResolveFunction(call);
            }
        }
        catch (SqlEvaluationException exception)
        {
            SqlStatementBinding.Include(SqlStatementUsage.WholeCatalog);
            collation = FindCollation(call, bound: true);
            return ResolutionFailure(exception);
        }

        if (!commonType && function is not SqlScalarFunction)
        {
            // A name outside the catalog (a declared name that does not execute yet, such as NULLIF,
            // or an unknown name in a tree that was never planned), or an aggregate outside the
            // grouping plan that binds it to a slot.
            collation = FindCollation(call, bound: true);
            SqlStatementBinding.Include(SqlStatementUsage.WholeCatalog);
            return UnsupportedFunction(call.FunctionName, call.Location);
        }

        if (function is SqlJsonScalarFunction json)
        {
            var inputs = BindJsonConstructorArguments(call.Arguments);
            collation = default;
            // Parameter values must reach the constructor at execution, including a cached plan.
            return new SqlBoundCall(json, inputs, null, new SqlBoundCollation(_defaultCollation),
                _functions.Database, _cancellationToken, _functions.TransactionStart);
        }

        if (commonType) { alternativeTypes ??= new(); }
        var arguments = new SqlBoundExpression[call.Arguments.Count];
        var collations = new SqlCollationCandidate[arguments.Length];
        for (int index = 0; index < arguments.Length; index++)
        {
            arguments[index] = alternativeTypes is not null ? BindAlternativeOperand(call.Arguments[index], out collations[index], statisticsInput, alternativeTypes, jsonPosition)
                : Bind(call.Arguments[index], out collations[index], requireBoolean && commonType, statisticsInput: statisticsInput);
            collations[index] = collations[index].Comparand;
        }

        collation = CollationOf(call, collations);
        if (commonType)
        {
            var resultType = AlternativeResultType(call, types: alternativeTypes, jsonPosition: jsonPosition);
            var element = resultType == DatabaseType.Array ? RequireArray(call) : null;
            var target = _functions.Types.HasEnums ? EnumType(call) : null;
            for (int index = 0; index < arguments.Length; index++)
            {
                arguments[index] = target is null ? CoerceAlternative(call.Arguments[index], arguments[index], resultType, alternativeTypes!, jsonPosition, element)
                    : BindEnum(call.Arguments[index], arguments[index], target);
            }
            if ((element?.Type ?? resultType) is not (DatabaseType.String or DatabaseType.Character)) { collation = default; }
            if (SqlStandardLibrary.IsCoalesce(call.FunctionName))
            {
                var choice = new SqlBoundCoalesce(arguments, requireBoolean ? DatabaseType.Boolean : resultType);
                return resultType == DatabaseType.String ? SearchAlternative(choice, arguments) : choice;
            }
            var extremum = new SqlBoundSpecialForm(call.FunctionName.ToUpperInvariant(), arguments,
                SqlBoundCollation.Of(collation, default, _defaultCollation));
            return resultType == DatabaseType.String ? SearchAlternative(extremum, arguments) : extremum;
        }

        if (function is SqlBuiltinScalarFunction { Name: "ENUM_FIRST" or "ENUM_LAST" })
        {
            // PostgreSQL anyenum requires the enum itself, including for a typed NULL.
            if (OutputDomainName(call.Arguments[0]) is not { } name ||
                !_functions.Types.TryGetDomain(name, out var type) || !type.IsEnum)
            {
                throw SqlEvaluationException.FunctionArgumentTypeMismatch(call.FunctionName,
                    SqlType.NameOf(StaticTypeOf(call.Arguments[0])), function.Name + "(enum)");
            }
            // Evaluate the operand even though only its declared type selects the endpoint.
            return new SqlBoundSpecialForm(function.Name, [arguments[0], new SqlBoundConstant(type.Enum)], default);
        }

        if (function is SqlBuiltinScalarFunction builtin && IsSearchFunction(builtin.Name))
        { return BindSearchFunction(call, builtin, arguments); }
        var scalar = (SqlScalarFunction)function!;
        if (scalar is SqlArrayFunction)
        {
            var element = ArrayFunctionElement(call, scalar.Name);
            var arrayCollation = scalar.Name is "ARRAY_POSITION" or "ARRAY_POSITIONS" or "ARRAY_REMOVE" or "ARRAY_REPLACE"
                ? SqlBoundCollation.Of(collation, default, _defaultCollation) : new SqlBoundCollation(_defaultCollation);
            collation = scalar.ReturnType.Storage.Type is DatabaseType.Array or DatabaseType.String ? collation : default;
            return BindArrayCall(scalar.Name, call.Arguments, arguments, element, arrayCollation, call);
        }
        bool fixedArguments = AreFixed(arguments, out bool parameterDependent);
        var callCollation = scalar is SqlBuiltinScalarFunction ? new SqlBoundCollation(_defaultCollation)
            : SqlBoundCollation.Of(collation, default, _defaultCollation);
        if (!scalar.ReturnType.IsPseudo && scalar.ReturnType.Storage.Type is not
            (DatabaseType.Array or DatabaseType.String or DatabaseType.Character)) { collation = default; }
        BindParameterCoercions(scalar, call.Arguments, arguments, callCollation);
        if (scalar is SqlRegexpFunction regexp)
        {
            return BindRegexpFunction(call, regexp, arguments, callCollation, fixedArguments, parameterDependent);
        }
        var bound = new SqlBoundCall(scalar, arguments, SqlFunctionResolver.CoercionTargets(scalar, arguments.Length),
            callCollation, _functions.Database, _cancellationToken, _functions.TransactionStart)
        { ReturnsJsonbElement = ReturnsApplicationJsonbElement(scalar, call) };
        return (_foldConstants || _validatingIgnoredIdentityInput) && scalar.Volatility == SqlFunctionVolatility.Immutable && fixedArguments
            && scalar is not SqlExpressionFunction { MayUseArrayOrJsonbOperators: true }
            ? Fold(bound, parameterDependent) : bound;
    }

    // Ordinary groups, grouping sets and windows share argument binding. Only
    // the value contributes to the collation of a string aggregate.
    internal SqlBoundExpression[] BindAggregateArguments(SqlFunctionCallExpression call, SqlAggregateFunction function,
        out SqlBoundCollation collation)
    {
        SqlBoundExpression[] arguments;
        if (function is SqlStringAggregateFunction)
        {
            if (call.Arguments.Count > 1 && call.Arguments[1] is not
                (SqlLiteralExpression { LiteralType: SqlLiteralType.String or SqlLiteralType.Null } or SqlParameterExpression) &&
                EnumType(call.Arguments[1]) is null)
            { throw new SqlUnsupportedQueryException(ErrorMessages.StringAggregateDelimiter, location: call.Arguments[1].Location); }
            arguments = new SqlBoundExpression[call.Arguments.Count];
            arguments[0] = Bind(call.Arguments[0], out collation, out _);
            if (arguments.Length > 1) { arguments[1] = Bind(call.Arguments[1]); }
        }
        else if (function is SqlJsonAggregateFunction)
        {
            arguments = BindJsonConstructorArguments(call.Arguments);
            collation = default;
        }
        else
        {
            arguments = BindArguments(call.Arguments, out collation, statisticsInput: function is SqlStatisticsFunction,
                requiresCollation: function is SqlExtremumFunction || !SqlStandardLibrary.Contains(function), comparison: function is SqlCountFunction);
        }
        if (function.Name is "MIN" or "MAX" || call.Quantifier == SqlSetQuantifier.Distinct)
        {
            for (int i = 0; i < arguments.Length; i++) { RequireComparable(call.Arguments[i], arguments[i]); }
        }
        BindParameterCoercions(function, call.Arguments, arguments, collation);
        return arguments;
    }

    // Use the binding we already paid for. Resolving a qualified column or a
    // function overload a second time would allocate on ordinary GROUP/ORDER BY.
    internal void RequireComparable(SqlExpression syntax, SqlBoundExpression bound)
    {
        var type = bound switch
        {
            SqlBoundColumn column when _valueOrdinals?.ContainsKey(syntax) != true &&
                (uint)(column.Ordinal - GenerationOffset) < (uint)_columns.Count =>
                _columns[column.Ordinal - GenerationOffset].Type.Type,
            SqlBoundCall call when !call.Function.ReturnType.IsPseudo => call.Function.ReturnType.Storage.Type,
            SqlBoundCast cast => cast.Target.Storage.Type,
            _ => StaticTypeOf(syntax),
        };
        SqlSpatial.RequireComparable(type);
    }

    /// <summary>Resolves named types before CHAR bounds, domain checks and STRICT dispatch.</summary>
    internal void BindParameterCoercions(SqlFunction function, IReadOnlyList<SqlExpression> syntax,
        SqlBoundExpression[] arguments, SqlBoundCollation collation)
    {
        if (function is SqlArrayAggregateFunction) { CheckCollectionElement(arguments[0]); }
        for (int index = 0; index < arguments.Length; index++)
        {
            var parameter = function.ParameterAt(index);
            if (parameter.Enum is { } target)
            {
                arguments[index] = BindEnum(syntax[index], arguments[index], target);
            }
            else if (parameter.Storage.Type is DatabaseType.String or DatabaseType.Character)
            {
                arguments[index] = BindTextArgument(syntax[index], arguments[index]);
            }
            if (parameter.IsDomain || parameter.Storage.Type == DatabaseType.Character)
            {
                if (_bindingContext == SqlBindingContext.IndexPredicate)
                { SqlPartialIndexPredicate.ValidateDomain(parameter, syntax[index].Location, function.Name); }
                arguments[index] = new SqlBoundDomainArgument(arguments[index], parameter, function.Name,
                    collation, _functions.Database, _cancellationToken);
            }
        }
    }

    /// <summary>Whether every argument has a value fixed when the statement was bound: a constant or a parameter.</summary>
    private static bool AreFixed(SqlBoundExpression[] arguments, out bool parameterDependent)
    {
        parameterDependent = false;
        foreach (var argument in arguments)
        {
            if (argument.Kind is not (SqlBoundExpressionKind.Constant or SqlBoundExpressionKind.Parameter))
            {
                return false;
            }
            parameterDependent |= argument is SqlBoundParameter or SqlBoundParameterConstant;
        }

        return true;
    }

    /// <summary>
    /// Counts the rows of a built-in table function from its fixed arguments.
    /// </summary>
    /// <returns>The number of rows, or <see langword="null"/> when only the scan can tell it.</returns>
    internal long? CountRows(SqlTableFunction function, bool isStrict)
    {
        if (function.Count is not { } count) { return null; }
        var values = new object?[function.Arguments.Length];
        try
        {
            for (int i = 0; i < values.Length; i++)
            {
                if (!TryGetFixed(function.Arguments[i], out values[i])) { return null; }
            }
            return isStrict && Array.IndexOf(values, null) >= 0 ? 0 : count(values);
        }
        catch (DatabaseException)
        {
            // The scan reports the failure, and only when it runs.
            return null;
        }
    }

    // A cast around a parameter can still stand here, and a view keeps every expression as it was written.
    private bool TryGetFixed(SqlBoundExpression argument, out object? value)
    {
        switch (argument)
        {
            case SqlBoundConstant constant:
                value = constant.Value;
                return true;
            case SqlBoundParameter parameter:
                value = parameter.Value;
                return true;
            case SqlBoundCast cast when TryGetFixed(cast.Operand, out value) && SqlCastConverter.UsesBuiltin(cast, value):
                value = EvaluateCore(cast, []);
                return true;
            default:
                value = null;
                return false;
        }
    }

    /// <summary>
    /// Computes an immutable expression over fixed inputs once. A failure stays
    /// on the original node and is raised only when evaluation reaches it.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private SqlBoundExpression Fold(SqlBoundExpression expression, bool parameterDependent)
    {
        try
        {
            return Folded(EvaluateCore(expression, []), expression, parameterDependent);
        }
        catch (Exception exception) when (!_validatingIgnoredIdentityInput && IsDeferrable(exception))
        {
            return expression;
        }
    }

    /// <summary>
    /// The constant that replaces an expression over fixed inputs. A call or a sign over literals
    /// becomes a literal. Where a CAST or an array gave an input its type, the constant keeps the
    /// expression.
    /// </summary>
    private static SqlBoundConstant Folded(object? value, SqlBoundExpression expression, bool parameterDependent)
    {
        var source = IsTyped(expression) ? expression : null;
        if (parameterDependent) { return new SqlBoundParameterConstant(value, source); }
        return source is null ? new SqlBoundConstant(value) : new SqlBoundConstant.Folded(value, source);

        static bool IsTyped(SqlBoundExpression input) => input switch
        {
            SqlBoundConstant constant => constant.FoldedFrom is not null,
            SqlBoundParameter => false,
            SqlBoundCall call => Array.Exists(call.Arguments, IsTyped),
            SqlBoundUnary sign => IsTyped(sign.Operand),
            SqlBoundDomainArgument argument => IsTyped(argument.Operand),
            _ => true,
        };
    }

    /// <summary>
    /// The collation candidate a node contributes to a comparison, from its operands' candidates:
    /// <see cref="FindCollation"/>'s rules for a bound expression, with the operands' already
    /// computed rather than walked again.
    /// </summary>
    /// <param name="expression">The node.</param>
    /// <param name="operands">
    /// The candidates of the node's operands in operand order; for a <c>CASE</c>, of its results and
    /// <c>ELSE</c> only.
    /// </param>
    private SqlCollationCandidate CollationOf(SqlExpression expression, ReadOnlySpan<SqlCollationCandidate> operands)
    {
        if (expression is SqlSubqueryExpression or SqlExistsExpression &&
            _subquerySlots is not null && _subquerySlots.TryGetValue(expression, out var slot))
        {
            return SubqueryCollation(slot, expression.Location, default);
        }

        if (_projectionSources is not null && _projectionSources.TryGetValue(expression, out var source))
        {
            return source.ColumnOrdinal is int ordinal ? ColumnCollation(ordinal, expression.Location)
                : source.Value is SqlBoundVirtualColumn generated ? ColumnCollation(generated.Ordinal, expression.Location)
                : FindCollation(source.Expression, bound: true);
        }
        if (expression is SqlCollateExpression collate)
        {
            // A collation cannot replace an enum's declaration order.
            if (_functions.Types.HasEnums && EnumType(collate.Operand) is not null)
            { throw SqlEnumOperations.Mismatch().At(collate.Location); }
            return CollateCollation(operands[0], collate, bound: true);
        }
        if (expression is SqlColumnReferenceExpression column)
        {
            return ColumnReferenceCollation(column, bound: true);
        }

        return SqlCollationCandidate.Fold(operands);
    }

    // The failures below are built only where binding defers one, never on the success path: each
    // closure captures its factory's argument, so it is allocated when the factory runs.

    private static SqlBoundFailure NotMaterialized(Location? location)
        => new(() => throw new SqlPlanningException("CS05013", ErrorMessages.EvaluatorNotMaterializedSqlPlanning, location));

    private static SqlBoundFailure MissingInValues(Location? location)
        => new(() => throw new SqlPlanningException("CS05013", ErrorMessages.EvaluatorMissingInValuesSqlPlanning, location));

    private static SqlBoundFailure Unsupported(string type, Location? location)
        => new(() => throw new SqlPlanningException("CS05013", string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.EvaluatorUnsupportedSqlPlanning, type), location));

    private static SqlBoundFailure LiteralFailure(SqlLiteralExpression literal) => new(() => EvaluateLiteral(literal));

    private SqlBoundFailure ColumnFailure(SqlColumnReferenceExpression column) => new(() => ResolveColumn(column));

    private static SqlBoundExpression MissingParameter(string parameterName, Location? location)
        => throw new SqlPlanningException("CS01020", string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.EvaluatorMissingParameterSqlPlanning, ParameterBindings.BareName(parameterName)), location);

    private static SqlBoundFailure ResolutionFailure(SqlEvaluationException exception) => new(() => throw exception.Duplicate());

    private static SqlBoundFailure UnsupportedFunction(string name, Location? location)
        => new(() => throw new SqlPlanningException("CK00001", string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.UnsupportedFunctionSqlPlanning, name), location));

    private static SqlBoundFailure CastTargetFailure(SqlCastExpression cast, SqlTypeCatalog types)
        => new(() => SqlPlanner.ResolveCastTarget(cast, types));
}
