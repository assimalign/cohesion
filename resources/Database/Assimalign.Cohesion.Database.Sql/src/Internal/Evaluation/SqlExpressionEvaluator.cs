using System;
using System.Buffers;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Threading;

using Assimalign.Cohesion.Database.Language;
using Assimalign.Cohesion.Database.Sql.Language;
using Assimalign.Cohesion.Database.Types;
using Assimalign.Cohesion.Database.Types.Internal;

using Assimalign.Cohesion.Database.Execution.Internal;

namespace Assimalign.Cohesion.Database.Sql.Internal;

/// <summary>
/// Binds SQL scalar expressions to a row shape and evaluates the bound form against rows. Null
/// propagates SQL-style: any null operand makes a comparison or arithmetic result null, and a null
/// predicate result filters the row out.
/// </summary>
/// <remarks>
/// <para>
/// An instance is a binding scope: the columns of the row an expression is evaluated over (with
/// the join bindings that qualify them), the statement's parameter values, the slots a grouping or
/// an ordering bound whole expressions to, the subquery slots of the statement and the database
/// default collation. <see cref="Bind(SqlExpression)"/> compiles an expression against the scope
/// once (<c>SqlExpressionEvaluator.Binding.cs</c>); <see cref="Evaluate(SqlBoundExpression, object?[])"/>
/// walks the bound tree for each row and resolves nothing by name. The planner binds every
/// expression a plan evaluates, and the executor evaluates them with the statement's materialized
/// subquery values (<see cref="ForExecution"/>).
/// </para>
/// <para>
/// The scope also answers the planner's own questions, which it asks once per statement, never per
/// row: a column's ordinal, type and collation, the collation two expressions compare under, and a
/// parameter's supplied value.
/// </para>
/// </remarks>
[global::System.Diagnostics.DebuggerDisplay("SqlExpressionEvaluator")]
[global::System.Diagnostics.DebuggerTypeProxy(typeof(global::Assimalign.Cohesion.Database.Sql.Internal.SqlExpressionEvaluator.DebugView))]
internal sealed partial class SqlExpressionEvaluator
{
    /// <summary>The boxed Boolean results every predicate returns, shared rather than boxed per row.</summary>
    private static readonly object _true = true;

    /// <summary>The boxed Boolean results every predicate returns, shared rather than boxed per row.</summary>
    private static readonly object _false = false;

    /// <summary>Backs <see cref="ForExecution"/> for a statement without subquery values.</summary>
    private static readonly SqlExpressionEvaluator _rowEvaluator = new(Array.Empty<SqlCatalogColumn>(), null);

    private readonly IReadOnlyList<SqlCatalogColumn> _columns;
    private readonly SqlBindingContext _bindingContext;
    private readonly IReadOnlyDictionary<string, object?>? _parameters;
    // A single source carries its reference in the read set. A join has one set per binding.
    private readonly object? _relations;
    internal SqlRelationReference? Relation => Reads?.Reference ?? _relations as SqlRelationReference;
    internal SqlReadColumns? Reads => _relations as SqlReadColumns;
    internal IReadOnlyList<SqlRelationBinding>? RelationBindings => _relations as IReadOnlyList<SqlRelationBinding>;
    internal IReadOnlyList<SqlCatalogColumn> Columns => _columns;
    private readonly IReadOnlyDictionary<SqlExpression, int>? _valueOrdinals;
    private readonly Collation _defaultCollation;
    private readonly IReadOnlyDictionary<SqlExpression, SqlProjection>? _projectionSources;

    /// <summary>
    /// The subquery slots the planner lowered this statement's subqueries to, keyed by the node that
    /// spells each one; binding turns such a node into a slot read.
    /// </summary>
    private readonly IReadOnlyDictionary<SqlExpression, SqlSubquerySlot>? _subquerySlots;

    /// <summary>
    /// Values the enclosing subquery plans materialized, by slot. Read by bound subquery nodes
    /// instead of substituting values into a rebuilt tree, so the executor never reconstructs the
    /// language package's AST nodes.
    /// </summary>
    private readonly SqlSubqueryValues? _subqueryValues;

    /// <summary>Columns retained by a join loop, populated before projection begins; null for owned input rows.</summary>
    private readonly bool[]? _sharedColumns;

    /// <summary>The engine's function catalog and the database, which calls bind against.</summary>
    private readonly SqlFunctionEnvironment _functions;

    /// <summary>The executing statement's cancellation token, which a called function's context carries.</summary>
    private readonly CancellationToken _cancellationToken;

    // Test-only seam, captured once per evaluator rather than kept
    // on an immutable cached pattern. No application function registration is needed.
    internal static Action? BeforeLikeMatch;
    private readonly Action? _beforeLikeMatch;

    // Catalog DEFAULT binding resolves calls without executing application code.
    private readonly bool _foldConstants;
    private bool _validatingIgnoredIdentityInput;
    internal int GenerationOffset { get; init; }
    internal bool IsVirtualGeneration { get; init; }

    /// <summary>
    /// What this scope's static typing keeps beyond its binding inputs, created only when a scope
    /// needs it: a grouping's slot scope, and the calls it typed. One field, so a scope that needs
    /// neither, as most do, is no larger for them.
    /// </summary>
    private SqlTypingMemory? _typing;

    internal SqlExpressionEvaluator(IReadOnlyList<SqlCatalogColumn> columns, IReadOnlyDictionary<string, object?>? parameters,
        IReadOnlyList<SqlRelationBinding>? bindings = null,
        IReadOnlyDictionary<SqlExpression, int>? valueOrdinals = null,
        Collation? defaultCollation = null,
        IReadOnlyDictionary<SqlExpression, SqlProjection>? projectionSources = null,
        IReadOnlyDictionary<SqlExpression, SqlSubquerySlot>? subquerySlots = null,
        SqlSubqueryValues? subqueryValues = null,
        SqlFunctionEnvironment? functions = null,
        CancellationToken cancellationToken = default,
        SqlExpressionEvaluator? slotScope = null,
        SqlBindingContext bindingContext = SqlBindingContext.Table,
        bool[]? sharedColumns = null,
        SqlRelationReference? relation = null,
        SqlCorrelationScope? outerScope = null,
        HashSet<int>? outerDependencies = null,
        bool foldConstants = true, SqlReadColumns? reads = null)
    {
        _columns = columns;
        _bindingContext = bindingContext;
        _parameters = parameters;
        _relations = (object?)bindings ?? (object?)reads ?? relation;
        _valueOrdinals = valueOrdinals;
        _defaultCollation = defaultCollation ?? Collation.Binary;
        _projectionSources = projectionSources;
        _subquerySlots = subquerySlots;
        _subqueryValues = subqueryValues;
        _sharedColumns = sharedColumns;
        _functions = functions ?? SqlFunctionEnvironment.Standard;
        _cancellationToken = cancellationToken;
        _beforeLikeMatch = Volatile.Read(ref BeforeLikeMatch);
        _foldConstants = foldConstants && !_functions.IsView;
        _typing = slotScope is null && outerScope is null ? null : new SqlTypingMemory(slotScope)
        {
            OuterScope = outerScope, OuterDependencies = outerDependencies,
        };
    }

    /// <summary>
    /// Gets the evaluator an executing plan evaluates its bound expressions with. Bound nodes carry
    /// their ordinals, values, collations and functions, so it needs no binding scope: only the
    /// statement's subquery values, cancellation token and any retained input columns a join marks.
    /// </summary>
    /// <param name="subqueryValues">The statement's materialized subquery values, or null when it has none.</param>
    /// <param name="cancellationToken">The statement's cancellation token.</param>
    /// <param name="sharedColumns">The input columns a producer retains, or null when all columns transfer ownership.</param>
    /// <returns>
    /// The evaluator; a shared instance when there are no subquery values or retained columns and
    /// the token cannot be canceled, so such a statement allocates none.
    /// </returns>
    internal static SqlExpressionEvaluator ForExecution(SqlSubqueryValues? subqueryValues, CancellationToken cancellationToken = default,
        bool[]? sharedColumns = null, DateTimeOffset? transactionStart = null)
        => subqueryValues is null && !cancellationToken.CanBeCanceled && sharedColumns is null && transactionStart is null && Volatile.Read(ref BeforeLikeMatch) is null
            ? _rowEvaluator
            : new SqlExpressionEvaluator(Array.Empty<SqlCatalogColumn>(), null, subqueryValues: subqueryValues,
                cancellationToken: cancellationToken, sharedColumns: sharedColumns,
                functions: transactionStart is { } instant ? SqlFunctionEnvironment.Standard.At(instant) : null);

    /// <summary>
    /// Transfers an owned column, or detaches a binary value retained by a join loop or remembered
    /// by a row that is stored apart from it.
    /// </summary>
    internal object? DeliverColumn(object?[] row, int ordinal)
    {
        object? value = row[ordinal];
        return value is SqlLargeValue || _sharedColumns is not null && _sharedColumns[ordinal] ? SqlBinaryValue.CopyShared(value) : value;
    }

    /// <summary>Gets the statement's materialized subquery values, which a deferred collation reads.</summary>
    internal SqlSubqueryValues? SubqueryValues => _subqueryValues;

    /// <summary>Gets the engine's function catalog and the database that calls in this scope bind against.</summary>
    internal SqlFunctionEnvironment Functions => _functions;

    // Grouping and ordering already resolved these nodes to completed value slots.
    internal bool IsBoundValue(SqlExpression expression) => _valueOrdinals?.ContainsKey(expression) == true;
    internal SqlBoundGrouping? OuterGrouping(SqlFunctionCallExpression call)
    {
        for (var scope = _typing?.OuterScope; scope is not null; scope = scope.Parent)
        {
            if (scope.GroupingCalls is null) { continue; }
            foreach (var grouping in scope.GroupingCalls)
            { if (ReferenceEquals(grouping.Call, call)) { return grouping; } }
        }
        return null;
    }
    internal bool HasOutputValues => _projectionSources is not null;
    internal bool IsOutputValue(SqlExpression expression) => _projectionSources?.ContainsKey(expression) == true;

    /// <summary>
    /// Creates the scope ordering keys bind in: references to ordering aliases and ordinals resolve
    /// to the completed output slots that follow the source row, while other keys keep the source
    /// scope, and each output slot takes its projection's collation.
    /// </summary>
    /// <param name="projections">The plan's projections, in output order.</param>
    /// <param name="outputSlots">The ORDER BY nodes bound to output ordinals, or null when none are.</param>
    /// <param name="projectionStart">The ordinal of the first output slot: the source row's width.</param>
    /// <returns>The ordering scope; this scope when no ordering node names an output.</returns>
    internal SqlExpressionEvaluator ForOrdering(IReadOnlyList<SqlProjection> projections,
        IReadOnlyDictionary<SqlExpression, int>? outputSlots, int projectionStart)
    {
        if (outputSlots is null || outputSlots.Count == 0)
        {
            return this;
        }
        var ordinals = _valueOrdinals is null ? new Dictionary<SqlExpression, int>()
            : new Dictionary<SqlExpression, int>(_valueOrdinals);
        var sources = new Dictionary<SqlExpression, SqlProjection>();
        foreach (var (expression, index) in outputSlots)
        {
            ordinals[expression] = projectionStart + index;
            sources[expression] = projections[index];
        }
        return new SqlExpressionEvaluator(_columns, _parameters, _relations as IReadOnlyList<SqlRelationBinding>, ordinals,
            _defaultCollation, sources, _subquerySlots, _subqueryValues, _functions, _cancellationToken, _typing?.SlotScope, _bindingContext,
            relation: Relation, reads: Reads, outerScope: _typing?.OuterScope,
            outerDependencies: _typing?.OuterDependencies, foldConstants: _foldConstants);
    }

    /// <summary>
    /// Evaluates a bound predicate: true only when the expression evaluates to true
    /// (false and null both reject the row).
    /// </summary>
    internal bool Matches(SqlBoundExpression? predicate, object?[] row)
    {
        if (predicate is null)
        {
            return true;
        }

        return BooleanValue(Evaluate(predicate, row), "predicate") is true;
    }

    internal static bool? BooleanValue(object? value, string clause, Location? location = null) => value switch
    {
        null => null,
        bool flag => flag,
        _ => throw SqlEvaluationException.BooleanRequired(clause, OperandTypeName(value)).At(location),
    };

    // PostgreSQL src/backend/utils/adt/bool.c:37-109. These inputs apply to literals
    // in Boolean positions only; text columns and supplied text parameters keep their types.
    internal static bool TryBooleanLiteral(SqlExpression expression, out bool value)
    {
        value = false;
        if (expression is not SqlLiteralExpression { LiteralType: SqlLiteralType.String } literal) { return false; }
        switch (literal.Value.ToUpperInvariant())
        {
            case "T": case "TRUE": case "YES": case "ON": case "1": case "Y":
                value = true;
                return true;
            case "F": case "FALSE": case "NO": case "OFF": case "0": case "N":
                return true;
            default: return false;
        }
    }

    /// <summary>
    /// Binds an expression in this scope and evaluates it once: the planner's way to compute a value
    /// before any row exists (a <c>LIMIT</c> count, a seek bound, a parameter's type). An expression
    /// a plan evaluates for every row is bound once instead (<see cref="Bind(SqlExpression)"/>).
    /// </summary>
    /// <exception cref="SqlEvaluationException">Division by zero or a numeric value out of range.</exception>
    /// <exception cref="DatabaseException">Any other evaluation error.</exception>
    internal object? Evaluate(SqlExpression expression, object?[] row) => Evaluate(Bind(expression), row);

    /// <summary>
    /// Evaluates a bound expression against a row. An arithmetic fault anywhere in the tree fails
    /// the statement with a coded <see cref="SqlEvaluationException"/>; a raw runtime
    /// <see cref="ArithmeticException"/> never escapes evaluation.
    /// </summary>
    /// <remarks>
    /// Row producers request binary delivery copies. Only sources that can retain a value copy;
    /// columns transfer decoded values, and predicates and call arguments keep read-only sharing.
    /// </remarks>
    /// <exception cref="SqlEvaluationException">Division by zero or a numeric value out of range.</exception>
    /// <exception cref="DatabaseException">Any other evaluation error.</exception>
    internal object? Evaluate(SqlBoundExpression expression, object?[] row, bool copySharedBinary = false)
    {
        try
        {
            return EvaluateCore(expression, row, copySharedBinary);
        }
        catch (ArithmeticException exception)
        {
            // Operators, functions and negation code their faults at the source; this
            // boundary codes the remainder (an oversized numeric literal, for example)
            // so no evaluation fault can surface as a non-database exception.
            throw SqlEvaluationException.FromArithmetic(exception);
        }
    }

    private object? EvaluateCore(SqlBoundExpression expression, object?[] row, bool copySharedBinary = false)
    {
        if (_subqueryValues?.Evaluated is { } evaluated && evaluated.TryGetValue(expression, out var prepared))
        {
            return Deliver(prepared, copySharedBinary);
        }
        // Every operator recurses through here, once per level of the tree, never once per term
        // of an AND/OR chain. A tree the thread has too little stack left for fails the statement
        // instead of overflowing the stack (#1151).
        RuntimeHelpers.EnsureSufficientExecutionStack();

        switch (expression.Kind)
        {
            case SqlBoundExpressionKind.OuterColumn:
                return EvaluateOuter((SqlBoundOuterColumn)expression, copySharedBinary);
            case SqlBoundExpressionKind.Grouping:
                var grouping = (SqlBoundGrouping)expression;
                return SqlLargeValue.Read(_subqueryValues!.FindScope(grouping.Scope).Row![grouping.Ordinal]);
            case SqlBoundExpressionKind.Column:
                int columnOrdinal = ((SqlBoundColumn)expression).Ordinal;
                return copySharedBinary ? DeliverColumn(row, columnOrdinal) : SqlLargeValue.Read(row[columnOrdinal]);
            case SqlBoundExpressionKind.VirtualColumn:
                var generated = (SqlBoundVirtualColumn)expression;
                // Null-extension suppresses even a constant or non-strict expression.
                if (row[generated.Ordinal] is null) { return null; }
                var virtualValue = EvaluateCore(generated.Value, row, copySharedBinary);
                return virtualValue is null ? null : SqlPlanExecutor.CoerceForColumn(virtualValue, generated.Column);
            case SqlBoundExpressionKind.Default:
                var defaultValue = (SqlBoundDefault)expression;
                try { return SqlPlanExecutor.CoerceForColumn(EvaluateCore(defaultValue.Value, row, copySharedBinary), defaultValue.Column); }
                catch (DatabaseException failure) { throw SqlExecutionException.FromPersisted(failure); }
            case SqlBoundExpressionKind.Constant:
                return Deliver(((SqlBoundConstant)expression).Value, copySharedBinary);
            case SqlBoundExpressionKind.Binary:
                return EvaluateBinary((SqlBoundBinary)expression, row);
            case SqlBoundExpressionKind.Bitwise:
                return EvaluateBitwise((SqlBoundBitwise)expression, row);
            case SqlBoundExpressionKind.JsonFunction:
                return EvaluateJsonFunction((SqlBoundJsonFunction)expression, row);
            case SqlBoundExpressionKind.JsonAccess:
                return EvaluateJsonAccess((SqlBoundJsonAccess)expression, row);
            case SqlBoundExpressionKind.IsJson:
                return EvaluateIsJson((SqlBoundIsJson)expression, row);
            case SqlBoundExpressionKind.Logical:
                return EvaluateLogical((SqlBoundLogical)expression, row);
            case SqlBoundExpressionKind.Call:
                // Native functions can retain their result; SQL bodies can return cached constants.
                // Arguments and bodies compute without delivery copies; only the returned value emits.
                if (expression is SqlBoundRegexpCall regexp) { return EvaluateRegexpCall(regexp, row); }
                var call = (SqlBoundCall)expression;
                var result = EvaluateCall(call, row);
                return Deliver(call.ReturnsJsonbElement ? call.Function.JsonbElementResult(result) : result, copySharedBinary);
            case SqlBoundExpressionKind.Slot:
                object? slot = row[((SqlBoundSlot)expression).Ordinal];
                return copySharedBinary ? SqlBinaryValue.CopyShared(slot) : SqlLargeValue.Read(slot);
            case SqlBoundExpressionKind.Parameter:
                return Deliver(((SqlBoundParameter)expression).Value, copySharedBinary);
            case SqlBoundExpressionKind.Unary:
                return EvaluateUnary((SqlBoundUnary)expression, row);
            case SqlBoundExpressionKind.Distinct:
                return EvaluateDistinct((SqlBoundDistinct)expression, row);
            case SqlBoundExpressionKind.BooleanTest:
                return EvaluateBooleanTest((SqlBoundBooleanTest)expression, row);
            case SqlBoundExpressionKind.IsNull:
                var isNull = (SqlBoundIsNull)expression;
                // The row itself tells whether a stored column is null, whatever the value's size.
                object? tested = isNull.Operand.Kind == SqlBoundExpressionKind.Column ? row[((SqlBoundColumn)isNull.Operand).Ordinal]
                    : EvaluateCore(isNull.Operand, row);
                return Box(tested is null != isNull.IsNegated);
            case SqlBoundExpressionKind.Sequence:
                var sequence = (SqlBoundSequence)expression;
                object? name = sequence.Arguments.Length == 0 ? null : EvaluateCore(sequence.Arguments[0], row);
                object? value = sequence.Arguments.Length < 2 ? null : EvaluateCore(sequence.Arguments[1], row);
                object? called = sequence.Arguments.Length < 3 ? _true : EvaluateCore(sequence.Arguments[2], row);
                return (SqlSequenceExecution.Current ?? throw new SqlPlanningException("CS03076", ErrorMessages.SequencePlanningUnsupported))
                    .Evaluate(sequence.Operation, name, value, called, row);
            case SqlBoundExpressionKind.SpecialForm:
                return EvaluateSpecialForm((SqlBoundSpecialForm)expression, row, copySharedBinary);
            case SqlBoundExpressionKind.Coalesce:
                return Coalesce((SqlBoundCoalesce)expression, row, copySharedBinary);
            case SqlBoundExpressionKind.Between:
                return EvaluateBetween((SqlBoundBetween)expression, row);
            case SqlBoundExpressionKind.In:
                return EvaluateIn((SqlBoundIn)expression, row);
            case SqlBoundExpressionKind.QuantifiedComparison:
                return EvaluateQuantifiedComparison((SqlBoundQuantifiedComparison)expression, row);
            case SqlBoundExpressionKind.InSubquery:
                return EvaluateInSubquery((SqlBoundInSubquery)expression, row);
            case SqlBoundExpressionKind.Regex:
                return EvaluateRegex((SqlBoundRegex)expression, row);
            case SqlBoundExpressionKind.Like:
                return EvaluateLike((SqlBoundLike)expression, row);
            case SqlBoundExpressionKind.Case:
                return EvaluateCase((SqlBoundCase)expression, row, copySharedBinary);
            case SqlBoundExpressionKind.Array:
                return EvaluateArray((SqlBoundArray)expression, row);
            case SqlBoundExpressionKind.ArraySubscript:
                return EvaluateArraySubscript((SqlBoundArraySubscript)expression, row, copySharedBinary);
            case SqlBoundExpressionKind.ArrayCall:
                return EvaluateArrayCall((SqlBoundArrayCall)expression, row);
            case SqlBoundExpressionKind.QuantifiedArrayComparison:
                return EvaluateQuantifiedArrayComparison((SqlBoundQuantifiedArrayComparison)expression, row);
            case SqlBoundExpressionKind.Cast:
                return EvaluateCast((SqlBoundCast)expression, row, copySharedBinary);
            case SqlBoundExpressionKind.DomainArgument:
                return EvaluateDomainArgument((SqlBoundDomainArgument)expression, row, copySharedBinary);
            case SqlBoundExpressionKind.Subquery:
                return Deliver(SqlSubqueryValues.Get(_subqueryValues, ((SqlBoundSubquery)expression).Slot)[0], copySharedBinary);
            case SqlBoundExpressionKind.Failure:
                return ((SqlBoundFailure)expression).Raise();
            default:
                throw new SqlPlanningException("CS05013", string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.EvaluatorEvaluateCoreSqlPlanning, expression.Kind));
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private object? EvaluateOuter(SqlBoundOuterColumn expression, bool copySharedBinary)
    {
        var outer = expression.Reference;
        var frame = _subqueryValues!.FindScope(outer.Scope);
        // Enclosing rows are retained while children run; output delivery detaches BYTEA.
        return Deliver(ForExecution(frame, _cancellationToken).Evaluate(outer.Value, frame.Row!), copySharedBinary);
    }

    /// <summary>Returns the shared box of a Boolean result.</summary>
    private static object Box(bool value) => value ? _true : _false;

    private static object? Deliver(object? value, bool copySharedBinary)
        => copySharedBinary ? SqlBinaryValue.CopyShared(value) : value;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private object? EvaluateDomainArgument(SqlBoundDomainArgument argument, object?[] row, bool copySharedBinary)
        => argument.Coerce(EvaluateCore(argument.Operand, row, copySharedBinary), _subqueryValues, _cancellationToken);

    /// <summary>
    /// Whether an expression reads a table column in this binding context. SQL function parameters
    /// and domain VALUE share the named-slot representation, but are not table references.
    /// </summary>
    internal bool ReferencesTableColumn(SqlExpression expression)
    {
        RuntimeHelpers.EnsureSufficientExecutionStack();
        // PostgreSQL functions.c:491 and typecmds.c:3609 use Param and CoerceToDomainValue,
        // neither of which is a Var for parse_expr.c:1163. The binding site supplies that distinction.
        if (_bindingContext is not (SqlBindingContext.Table or SqlBindingContext.IndexPredicate)) { return false; }
        return expression is SqlColumnReferenceExpression || SqlPlanner.AnyChild(expression, ReferencesTableColumn);
    }

    internal int ResolveColumn(SqlColumnReferenceExpression column, bool comparison = false)
    {
        try { return ResolveLocalColumn(column); }
        catch (SqlPlanningException exception) when (exception.UnresolvedColumn is not null &&
            !exception.HasLocalQualifier && _typing?.OuterScope is not null)
        {
            var reference = _typing.OuterScope.Resolve(column, comparison);
            _typing.OuterDependencies?.Add(reference.Scope);
            var references = _typing.OuterReferences ??= [];
            references.Add(reference);
            return -references.Count;
        }
    }

    internal int ResolveLocalColumn(SqlColumnReferenceExpression column)
    {
        if (_relations is IReadOnlyList<SqlRelationBinding> bindings)
        {
            int resolved = -1;
            bool localQualifier = false;
            for (int position = 0; position < bindings.Count; position++)
            {
                var binding = bindings[position];
                if (!MatchesQualifier(binding, column))
                {
                    continue;
                }
                localQualifier |= column.TableAlias is not null;

                for (int i = 0; i < binding.Source.Columns.Count; i++)
                {
                    if (column.TableAlias is null && binding.HiddenColumns?.Contains(i) == true ||
                        !string.Equals(binding.Source.Columns[i].Name, column.ColumnName, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    if (resolved >= 0)
                    {
                        throw new SqlPlanningException("CS01015", string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.ResolveLocalColumnSqlPlanning, ColumnName(column)), column.Location);
                    }

                    resolved = binding.Offset + i;
                }
            }

            return resolved >= 0 ? resolved : throw UnknownColumn(column, localQualifier);
        }

        if (Relation is { } reference && !MatchesQualifier(reference, column))
        {
            throw UnknownColumn(column);
        }

        for (int i = 0; i < _columns.Count; i++)
        {
            if (string.Equals(_columns[i].Name, column.ColumnName, StringComparison.OrdinalIgnoreCase))
            {
                return i;
            }
        }

        throw UnknownColumn(column, column.TableAlias is not null && Relation is not null);
    }

    /// <summary>Expands a local relation's own columns, including columns hidden by USING.</summary>
    internal IReadOnlyList<int> QualifiedStarOrdinals(SqlQualifiedStarExpression star, bool allowMissing = false)
    {
        if (_relations is IReadOnlyList<SqlRelationBinding> bindings)
        {
            SqlRelationBinding? match = null;
            int matches = 0;
            for (int i = 0; i < bindings.Count; i++)
            {
                if ((bindings[i].Source.Derived is not { IsCommonTable: true } || star.SchemaName is null) &&
                    MatchesQualifier(bindings[i].Reference, star.TableName, star.SchemaName)) { matches++; match = bindings[i]; }
            }
            if (matches == 1) { return SqlListExtensions.Ordinals(match!.Offset, match.Source.Columns.Count); }
            if (matches > 1)
            {
                throw new SqlPlanningException("CS01015", string.Format(CultureInfo.CurrentCulture,
                    ErrorMessages.ResolveLocalColumnSqlPlanning, star.TableName + ".*"), star.Location);
            }
        }
        else if (Relation is { } reference && MatchesQualifier(reference, star.TableName, star.SchemaName))
        {
            return SqlListExtensions.Ordinals(0, _columns.Count);
        }
        if (allowMissing) { return []; }
        throw new SqlPlanningException("CS01015", string.Format(CultureInfo.CurrentCulture,
            ErrorMessages.MissingFromClauseEntry, star.SchemaName is null ? star.TableName : star.SchemaName + "." + star.TableName), star.Location) { UnresolvedStar = star };
    }

    private static SqlPlanningException UnknownColumn(SqlColumnReferenceExpression column, bool localQualifier = false)
        => new("CS01015", string.Format(CultureInfo.CurrentCulture,
            !localQualifier && column.TableAlias is not null ? ErrorMessages.MissingFromClauseEntry : ErrorMessages.UnknownColumn,
            ColumnName(column)), column.Location)
        { UnresolvedColumn = column, HasLocalQualifier = localQualifier };

    /// <summary>
    /// Resolves a column reference to its declared type, or null when the evaluator's scope
    /// carries no column metadata for it.
    /// </summary>
    /// <exception cref="DatabaseException">The column is unknown or ambiguous.</exception>
    internal DatabaseType? ResolveColumnType(SqlColumnReferenceExpression column)
    {
        return ColumnMetadata(column).Type.Type;
    }

    /// <summary>Gets unqualified USING metadata while qualified names retain their physical types.</summary>
    internal SqlCatalogColumn ColumnMetadata(SqlColumnReferenceExpression column)
    {
        int ordinal = ResolveColumn(column, comparison: true);
        if (ordinal < 0) { return OuterReference(ordinal).Column; }
        return column.TableAlias is null && column.SchemaName is null && MergedColumn(ordinal) is { } merged
            ? merged.Column : _columns[ordinal];
    }

    /// <summary>Finds a merged output without allocating state for ordinary single-source scopes.</summary>
    internal SqlUsingColumn? MergedColumn(int ordinal)
    {
        if (_relations is IReadOnlyList<SqlRelationBinding> bindings)
        {
            for (int position = 0; position < bindings.Count; position++)
            {
                var binding = bindings[position];
                if (binding.UsingColumns is { } merged && merged.TryGetValue(ordinal, out var column)) { return column; }
            }
        }
        return null;
    }

    /// <summary>
    /// Resolves the collation two expressions compare under, explicit expression, column, then
    /// database collation in that order: the planner's question, asked once per statement. A
    /// subquery is opaque here, as it was while planning: its values' collation applies once the
    /// expression is bound (<see cref="Bind(SqlExpression)"/>).
    /// </summary>
    internal Collation ResolveCollation(SqlExpression? expression, SqlExpression? other = null)
        => SqlCollationCandidate.Choose(FindCollation(expression, bound: false), FindCollation(other, bound: false)).Require()
            ?? _defaultCollation;

    /// <summary>Resolves a directly projected column against the database default.</summary>
    internal Collation ResolveColumnCollation(int ordinal)
        => (ordinal < 0 ? OuterReference(ordinal).Column : _columns[ordinal]).Collation ?? _defaultCollation;

    private SqlOuterReference OuterReference(int ordinal) => _typing!.OuterReferences![-ordinal - 1];

    internal bool IsOuterColumn(SqlColumnReferenceExpression column) => ResolveColumn(column, comparison: true) < 0;

    internal SqlExpressionEvaluator ForRelations(IReadOnlyList<SqlRelationBinding> bindings)
        => new(_columns, _parameters, bindings, defaultCollation: _defaultCollation,
            subquerySlots: _subquerySlots, functions: _functions, cancellationToken: _cancellationToken,
            foldConstants: _foldConstants);

    /// <summary>The collation a column contributes: 2 when declared on the column, 1 when inherited.</summary>
    private SqlCollationCandidate ColumnCollation(int ordinal, Location? location = null)
        => ColumnCollation(ordinal < 0 ? OuterReference(ordinal).Column : _columns[ordinal], location);

    private SqlCollationCandidate ColumnCollation(SqlCatalogColumn column, Location? location)
        => (column.Type.ElementType ?? column.Type).Type is DatabaseType.String or DatabaseType.Character
            ? new(column.Collation ?? _defaultCollation, column.Collation is null ? 1 : 2, location) : default;

    /// <summary>
    /// Finds the collation an expression contributes to a comparison, and how strongly it binds,
    /// by walking the expression.
    /// </summary>
    /// <param name="expression">The expression, or null for none.</param>
    /// <param name="bound">
    /// <see langword="false"/> for the planner's question: a subquery is opaque, and a column or
    /// collation that does not resolve throws now. <see langword="true"/> for a bound expression,
    /// which evaluation compares: a subquery contributes its values' collation, and a failure is
    /// deferred to the comparison that would have raised it.
    /// </param>
    /// <returns>The candidate.</returns>
    private SqlCollationCandidate FindCollation(SqlExpression? expression, bool bound)
    {
        RuntimeHelpers.EnsureSufficientExecutionStack();
        if (expression is null || expression is SqlQuantifiedComparisonExpression or SqlQuantifiedArrayComparisonExpression)
        {
            return default;
        }

        // A materialized subquery carries its child column's collation on each value.
        if (bound && expression is SqlSubqueryExpression or SqlExistsExpression or SqlInExpression { Subquery: not null }
            && _subquerySlots is not null && _subquerySlots.TryGetValue(expression, out var slot))
        {
            return SubqueryCollation(slot, expression.Location, expression is SqlInExpression membership
                ? FindCollation(membership.Operand, bound) : default);
        }

        return FindCollationCore(expression, bound);
    }

    private SqlCollationCandidate FindCollationCore(SqlExpression expression, bool bound)
    {
        if (expression is SqlJsonFunctionExpression) { return new SqlCollationCandidate(_defaultCollation, 1); }
        if (expression is SqlIsJsonExpression or SqlBetweenExpression or SqlIsNullExpression or SqlDistinctExpression
            or SqlBooleanTestExpression or SqlLikeExpression or SqlInExpression) { return default; }
        if (expression is SqlArraySubscriptExpression subscript) { return FindCollation(subscript.Operand, bound); }
        if (expression is SqlCastExpression cast && StaticTypeOf(cast) is not
            (DatabaseType.String or DatabaseType.Character or DatabaseType.Array)) { return default; }
        // The unbound planner walks each operand to resolve its references. Only
        // concatenation and JSON text access can pass a binary input's collation on.
        if (expression is SqlBinaryExpression binary)
        {
            if (SqlJsonAccess.IsOperator(binary.Operator))
            { return binary.Operator == SqlBinaryOperator.JsonTextAccess ? FindCollation(binary.Right, bound) : default; }
            var left = FindCollation(binary.Left, bound);
            var right = FindCollation(binary.Right, bound);
            return binary.Operator == SqlBinaryOperator.DoublePipe ? SqlCollationCandidate.Fold(left, right) : default;
        }
        if (expression is SqlLogicalExpression logical)
        {
            for (int i = 0; i < logical.Operands.Count; i++) { FindCollation(logical.Operands[i], bound); }
            return default;
        }
        if (expression is SqlWindowExpression window)
        {
            var args = window.Function.Arguments;
            if (_functions.Catalog.IsAggregate(window.Function.FunctionName)) { return FindCollation(window.Function, bound); }
            return window.Function.FunctionName.ToUpperInvariant() is "LAG" or "LEAD" or "FIRST_VALUE" or "LAST_VALUE" or "NTH_VALUE" && args.Count > 0
                ? SqlCollationCandidate.Fold(FindCollation(args[0], bound), args.Count > 2 ? FindCollation(args[2], bound) : default) : default;
        }
        if (expression is SqlFunctionCallExpression grouping && SqlStandardLibrary.IsGrouping(grouping.FunctionName)) { return default; }
        if (_projectionSources is not null && _projectionSources.TryGetValue(expression, out var source))
        {
            return source.ColumnOrdinal is int ordinal ? ColumnCollation(ordinal, expression.Location)
                : source.Value is SqlBoundVirtualColumn generated ? ColumnCollation(generated.Ordinal, expression.Location)
                : FindCollation(source.Expression, bound);
        }
        if (expression is SqlCollateExpression collate)
        {
            return CollateCollation(FindCollation(collate.Operand, bound), collate, bound);
        }
        if (expression is SqlColumnReferenceExpression column)
        {
            return ColumnReferenceCollation(column, bound);
        }

        SqlCollationCandidate result = default;
        if (expression is SqlCaseExpression conditional)
        {
            // CASE conditions select a result. Only its alternatives contribute.
            for (int i = 0; i < conditional.WhenClauses.Count; i++)
            {
                result = SqlCollationCandidate.Fold(result, FindCollation(conditional.WhenClauses[i].Result, bound));
            }
            return SqlCollationCandidate.Fold(result, FindCollation(conditional.ElseResult, bound));
        }
        if (expression is SqlFunctionCallExpression call)
        {
            int count = call.FunctionName.Equals("STRING_AGG", StringComparison.OrdinalIgnoreCase) ||
                call.FunctionName.Equals("LISTAGG", StringComparison.OrdinalIgnoreCase) ? Math.Min(1, call.Arguments.Count) : call.Arguments.Count;
            for (int i = 0; i < count; i++)
            {
                result = SqlCollationCandidate.Fold(result, FindCollation(call.Arguments[i], bound));
            }
            if ((result.Priority >= 2 || result.IsDeferred) && StaticCallType(call) is not
                (DatabaseType.String or DatabaseType.Character or DatabaseType.Array)) { return default; }
            return result;
        }
        foreach (var child in SqlPlanner.Children(expression))
        {
            var input = FindCollation(child, bound);
            result = SqlCollationCandidate.Fold(result, expression is SqlArrayExpression ? input.Comparand : input);
        }
        return result;
    }

    /// <summary>
    /// The collation a materialized subquery contributes: a scalar's value carries the subquery
    /// column's collation, an <c>EXISTS</c>'s Boolean none, and an <c>IN</c> subquery's values the
    /// column's collation when it returned rows and the IN's operand's otherwise.
    /// </summary>
    /// <param name="slot">The subquery's slot.</param>
    /// <param name="location">The subquery operand.</param>
    /// <param name="unmaterialized">
    /// For an <c>IN</c> subquery, the collation the node contributes when the subquery returned no
    /// rows; unused for the other kinds.
    /// </param>
    private static SqlCollationCandidate SubqueryCollation(SqlSubquerySlot slot, Location? location, SqlCollationCandidate unmaterialized) => slot.Kind switch
    {
        SqlSubqueryKind.Scalar or SqlSubqueryKind.Array => slot.Collation(location),
        SqlSubqueryKind.Exists => default,
        _ => SqlCollationCandidate.Deferred(new SqlCollationSubqueryTerm(slot.Id, slot.Collation(location), unmaterialized)),
    };

    /// <summary>An explicit <c>COLLATE</c>: an inner explicit collation still wins.</summary>
    private SqlCollationCandidate CollateCollation(SqlCollationCandidate operand, SqlCollateExpression syntax, bool bound)
    {
        if (operand.Priority == 3) { return operand; }
        if (operand.Priority == 0 && !operand.IsDeferred && StaticTypeOf(syntax.Operand) is not
            (DatabaseType.String or DatabaseType.Character or DatabaseType.Array or DatabaseType.Null)) { return default; }
        string name = syntax.CollationName;
        if (operand.IsDeferred)
        {
            // The operand decides at run time whether the clause applies; the clause's own
            // collation is resolved now, so the comparison does not look it up by name per row.
            Collation? collation;
            try
            {
                collation = Collation.FromName(name);
            }
            catch (Exception exception) when (IsDeferrable(exception))
            {
                collation = null;
            }

            return SqlCollationCandidate.Deferred(new SqlCollationCollateTerm(operand, collation, syntax));
        }
        if (!bound)
        {
            return new(Collation.FromName(name), syntax);
        }

        try
        {
            return new(Collation.FromName(name), syntax);
        }
        catch (Exception exception) when (IsDeferrable(exception))
        {
            return CollationFailure(name);
        }
    }

    /// <summary>A column reference's collation; one that does not resolve fails now or, bound, when compared.</summary>
    private SqlCollationCandidate ColumnReferenceCollation(SqlColumnReferenceExpression column, bool bound)
    {
        if (!bound) { return Resolve(); }
        try { return Resolve(); }
        catch (Exception exception) when (IsDeferrable(exception)) { return ColumnCollationFailure(column); }

        SqlCollationCandidate Resolve()
        {
            int ordinal = ResolveColumn(column, comparison: true);
            if (ordinal >= 0 && column.TableAlias is null && column.SchemaName is null && MergedColumn(ordinal) is { } merged)
            {
                return ColumnCollation(merged.Column, column.Location);
            }
            return ColumnCollation(ordinal, column.Location);
        }
    }

    // Deferred collation failures are built by factories, so the closure over the name or column
    // is allocated only when binding defers one, not on every call (see Bind's remarks).

    private static SqlCollationCandidate CollationFailure(string name)
        => SqlCollationCandidate.Deferred(new SqlCollationFailureTerm(() => Collation.FromName(name)));

    private SqlCollationCandidate ColumnCollationFailure(SqlColumnReferenceExpression column)
        => SqlCollationCandidate.Deferred(new SqlCollationFailureTerm(() => ResolveColumn(column)));

    /// <summary>
    /// Cancellation, resource exhaustion and collation conflicts must surface at binding.
    /// </summary>
    private static bool IsDeferrable(Exception exception)
        => exception is not (OperationCanceledException or InsufficientExecutionStackException or OutOfMemoryException or SqlDefinitionChangedException)
            && !SqlPlanningException.IsCollationMismatch(exception);

    /// <summary>An alias hides the base name in every statement (PostgreSQL parse_relation.c:3759).</summary>
    private static bool MatchesQualifier(SqlRelationBinding binding, SqlColumnReferenceExpression column)
        // A CTE has no catalog/schema qualifier identity (PostgreSQL
        // src/backend/parser/parse_relation.c:120-168,241-279).
        => (binding.Source.Derived is not { IsCommonTable: true } || column.SchemaName is null)
            && MatchesQualifier(binding.Reference, column);

    internal static bool MatchesQualifier(SqlRelationReference reference, SqlColumnReferenceExpression column)
        => MatchesQualifier(reference, column.TableAlias, column.SchemaName);

    internal static bool MatchesQualifier(SqlRelationReference reference, string? table, string? schema)
    {
        if (table is null)
        {
            return schema is null;
        }

        if (reference.Alias is { } alias)
        {
            return schema is null && string.Equals(alias, table, StringComparison.OrdinalIgnoreCase);
        }

        if (reference is SqlTableFunctionReference function)
        { return schema is null && string.Equals(function.Call.FunctionName, table, StringComparison.OrdinalIgnoreCase); }
        return reference is SqlTableReference named && string.Equals(named.TableName, table, StringComparison.OrdinalIgnoreCase)
            && (schema is null || string.Equals(named.SchemaName ?? SqlPlanner.DefaultSchema, schema, StringComparison.OrdinalIgnoreCase));
    }

    internal static string ColumnName(SqlColumnReferenceExpression column)
        => (column.SchemaName is null ? string.Empty : column.SchemaName + ".") +
            (column.TableAlias is null ? string.Empty : column.TableAlias + ".") + column.ColumnName;

    /// <summary>The magnitude of the BIGINT minimum, which only a negated literal can spell.</summary>
    private const ulong bigIntMinimumMagnitude = 9223372036854775808UL;

    /// <remarks>
    /// A numeric literal its type cannot hold raises <see cref="OverflowException"/> with
    /// the literal's text. <see cref="Evaluate(SqlBoundExpression, object?[])"/> codes it as out of
    /// range, and a CAST operand still reports it as a conversion failure. Binding parses each
    /// literal once; one that does not parse raises this when it is evaluated.
    /// </remarks>
    internal static object? EvaluateLiteral(SqlLiteralExpression literal)
    {
        return literal.LiteralType switch
        {
            SqlLiteralType.Null => null,
            SqlLiteralType.String => literal.Value,
            SqlLiteralType.Boolean => Box(literal.Value.Equals("TRUE", StringComparison.OrdinalIgnoreCase)),
            SqlLiteralType.Integer => ParseIntegerLiteral(literal.Value),
            SqlLiteralType.Float => ParseFractionalLiteral(literal.Value),
            SqlLiteralType.Date => SqlTemporalText.ParseDate(literal.Value),
            SqlLiteralType.Time => SqlTemporalText.ParseTime(literal.Value),
            SqlLiteralType.Timestamp => SqlTemporalText.ParseTimestamp(literal.Value),
            SqlLiteralType.TimestampWithTimeZone => SqlTemporalText.ParseTimestampWithTimeZone(literal.Value),
            SqlLiteralType.Interval => SqlTemporalText.ParseInterval(literal.Value),
            SqlLiteralType.Binary => SqlLiteralText.ParseBinary(literal.Value),
            _ => throw new SqlPlanningException("CS05013", string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.EvaluatorEvaluateLiteralSqlPlanning, literal.LiteralType), literal.Location),
        };
    }

    private static object ParseIntegerLiteral(string text)
    {
        try
        {
            long value = long.Parse(text, CultureInfo.InvariantCulture);
            return value is >= int.MinValue and <= int.MaxValue ? (object)(int)value : value;
        }
        catch (OverflowException exception)
        {
            throw new OverflowException(string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.EvaluatorParseIntegerLiteralOverflow, text), exception);
        }
    }

    private static decimal ParseFractionalLiteral(string text)
    {
        try
        {
            return SqlCastConverter.ParseNumericLiteral(text);
        }
        catch (OverflowException exception)
        {
            throw new OverflowException(string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.ParseFractionalLiteralOverflow, text), exception);
        }
    }

    /// <summary>
    /// Reports operand range/precision errors in the context of the requested conversion.
    /// Arithmetic inside the operand keeps its own coded fault: a division by zero or an
    /// overflowing operator is not a conversion failure.
    /// </summary>
    private object? EvaluateCast(SqlBoundCast cast, object?[] row, bool copySharedBinary)
    {
        object? value;
        try
        {
            // An application conversion owns delivery of its result, as a scalar call does.
            // Only an identity binary cast passes delivery through to its operand.
            bool deliverOperand = copySharedBinary && cast.Casts[(int)DatabaseType.Binary] is null;
            value = EvaluateCore(cast.Operand, row, deliverOperand);
        }
        catch (Exception exception) when (exception is FormatException or OverflowException)
        {
            throw SqlEvaluationException.CastValueFailed(string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.EvaluatorEvaluateCastSqlEvaluation, cast.TargetText), exception).At(cast.Location);
        }

        try
        {
            return SqlCastConverter.Convert(value, cast, _cancellationToken, copySharedBinary);
        }
        catch (SqlExecutionException exception) when (exception.Diagnostics[0].Start is null && cast.Location is not null)
        {
            throw exception.At(cast.Location);
        }
        catch (SqlEvaluationException exception) when (exception.Diagnostics[0].Start is null && cast.Location is not null)
        {
            throw exception.At(cast.Location);
        }
        catch (SqlPlanningException exception) when (exception.Diagnostics[0].Start is null && cast.Location is not null)
        {
            throw exception.At(cast.Location);
        }
    }

    /// <summary>
    /// Gets the value the statement supplied for a parameter, which lets the planner check what
    /// the value alone decides — such as a sign's operand type — before any row is read.
    /// </summary>
    /// <param name="parameter">The parameter reference.</param>
    /// <param name="value">The supplied value, which may be null.</param>
    /// <returns><see langword="true"/> when the statement supplied a value for the parameter.</returns>
    internal bool TryGetParameterValue(SqlParameterExpression parameter, out object? value)
    {
        // The AST keeps the sigil ('@name' / '$1'); callers bind by bare name.
        string name = ParameterBindings.BareName(parameter.ParameterName);
        value = null;
        return _parameters is not null &&
            _parameters.TryGetValue(name, out value);
    }

    /// <summary>
    /// Whether a sign accepts a non-null value: unary minus negates the signed numeric types, and
    /// unary plus returns any numeric value unchanged.
    /// </summary>
    /// <param name="sign"><see cref="SqlUnaryOperator.Negate"/> or <see cref="SqlUnaryOperator.Plus"/>.</param>
    /// <param name="value">The operand value.</param>
    /// <returns><see langword="true"/> when the sign evaluates over the value.</returns>
    internal static bool IsSignOperand(SqlUnaryOperator sign, object value) => sign == SqlUnaryOperator.Plus
        ? value is sbyte or byte or short or ushort or int or uint or long or ulong or float or double or decimal
        : value is sbyte or short or int or long or float or double or decimal or TimeSpan;

    /// <summary>
    /// Evaluates an <c>AND</c> or <c>OR</c> chain with SQL three-valued logic over nullable
    /// Booleans, term by term from the first (#1151): a chain of any length costs one level of
    /// recursion, not one per term.
    /// </summary>
    /// <remarks>
    /// The first term that decides the chain (<see langword="false"/> for <c>AND</c>,
    /// <see langword="true"/> for <c>OR</c>) ends it, and no later term is evaluated, so a guard
    /// such as <c>d &lt;&gt; 0 AND x / d &gt; 1</c> never divides by zero. Otherwise the chain is
    /// unknown when any term was NULL. A non-null, non-Boolean term raises CS02003. The
    /// operator's identity is returned when no term was unknown. This preserves the nested
    /// operators' order and faults: evaluating
    /// <c>(a AND b) AND c</c> left operand first visits a, b, c in turn and stops at the same
    /// term (the #1069 short-circuit contract).
    /// </remarks>
    private object? EvaluateLogical(SqlBoundLogical logical, object?[] row)
    {
        bool deciding = logical.IsOr;
        bool unknown = false;
        var operands = logical.Operands;
        for (int index = 0; index < operands.Length; index++)
        {
            bool? value = BooleanValue(EvaluateCore(operands[index], row), logical.IsOr ? "OR" : "AND", logical.Location);
            if (value is null)
            {
                unknown = true;
            }
            else if (value.Value == deciding)
            {
                return Box(deciding);
            }
        }

        return unknown ? null : Box(!deciding);
    }

    private object? EvaluateBinary(SqlBoundBinary binary, object?[] row)
    {
        object? leftValue = EvaluateCore(binary.Left, row);
        object? rightValue = EvaluateCore(binary.Right, row);

        if (leftValue is null || rightValue is null)
        {
            return null; // SQL null propagation
        }

        var collation = binary.Collation.Resolve(_subqueryValues);

        try
        {
            if (binary.Operator is SqlBinaryOperator.DoubleAmpersand or SqlBinaryOperator.QueryPhrase &&
                leftValue is DatabaseGeometry or DatabaseGeography)
            {
                return SqlSpatial.Pair(binary.Operator == SqlBinaryOperator.QueryPhrase ? "<->" : "&&",
                    leftValue, rightValue, _cancellationToken);
            }
            if (IsContainmentOrDoubleAmpersand(binary.Operator) && leftValue is SqlArray first && rightValue is SqlArray second)
            {
                bool reversed = binary.Operator == SqlBinaryOperator.ContainedBy;
                return Box(SqlArrayOperations.Contains(reversed ? second : first, reversed ? first : second,
                    binary.Operator == SqlBinaryOperator.DoubleAmpersand, collation, SqlJsonPathExecution.ForExpression(_cancellationToken)));
            }
            return binary.Operator switch
            {
                SqlBinaryOperator.Equal => Box(Compare(leftValue, rightValue, collation) == 0),
                SqlBinaryOperator.NotEqual => Box(Compare(leftValue, rightValue, collation) != 0),
                SqlBinaryOperator.LessThan => Box(Compare(leftValue, rightValue, collation) < 0),
                SqlBinaryOperator.GreaterThan => Box(Compare(leftValue, rightValue, collation) > 0),
                SqlBinaryOperator.LessOrEqual => Box(Compare(leftValue, rightValue, collation) <= 0),
                SqlBinaryOperator.GreaterOrEqual => Box(Compare(leftValue, rightValue, collation) >= 0),
                SqlBinaryOperator.Add or SqlBinaryOperator.Subtract or SqlBinaryOperator.Multiply
                    or SqlBinaryOperator.Divide or SqlBinaryOperator.Modulo => Arithmetic(binary.Operator, leftValue, rightValue),
                SqlBinaryOperator.DoublePipe => SqlCastText.Format(leftValue) + SqlCastText.Format(rightValue),
                SqlBinaryOperator.Contains or SqlBinaryOperator.ContainedBy or SqlBinaryOperator.JsonExists
                    or SqlBinaryOperator.JsonExistsAny or SqlBinaryOperator.JsonExistsAll => Box(SqlJsonbOperators.Evaluate(
                        binary.Operator, leftValue, rightValue, binary.Location, SqlJsonPathExecution.ForExpression(_cancellationToken))),
                _ => throw new SqlPlanningException("CS05013", string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.EvaluatorEvaluateBinarySqlPlanning, binary.Operator), binary.Location),
            };
        }
        catch (SqlEvaluationException exception) when (exception.Diagnostics[0].Start is null && binary.Location is not null)
        {
            throw exception.At(binary.Location);
        }
        catch (SqlPlanningException exception) when (exception.Diagnostics[0].Start is null && binary.Location is not null)
        {
            throw exception.At(binary.Location);
        }
        catch (ArithmeticException exception)
        {
            throw SqlEvaluationException.FromArithmetic(exception).At(binary.Location);
        }
    }

    private object? EvaluateBitwise(SqlBoundBitwise expression, object?[] row)
    {
        var left = EvaluateCore(expression.Left, row);
        var right = expression.Right is null ? null : EvaluateCore(expression.Right, row);
        if (left is null || expression.Right is not null && right is null) { return null; }
        try
        {
            return expression.Right is null ? SqlBitwise.Not(left, expression.Type, expression.Location)
                : SqlBitwise.Binary(expression.Operator, left, right!, expression.Type, expression.Location);
        }
        catch (ArithmeticException exception)
        {
            throw SqlEvaluationException.FromArithmetic(exception).At(expression.Location);
        }
    }

    private object? EvaluateUnary(SqlBoundUnary unary, object?[] row)
    {
        object? operand = EvaluateCore(unary.Operand, row);

        if (operand is null)
        {
            return null;
        }

        try
        {
            return unary.Operator switch
            {
                SqlUnaryOperator.Negate => operand switch
                {
                    sbyte value => -(long)value,
                    short value => -(long)value,
                    int value => -(long)value,
                    // Two's complement has no positive counterpart for the minimum BIGINT.
                    long value => value == long.MinValue
                        ? throw SqlEvaluationException.NumericValueOutOfRange(string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.EvaluatorEvaluateUnarySqlEvaluation, value.ToString(CultureInfo.InvariantCulture)))
                        : -value,
                    double value => -value,
                    float value => -(double)value,
                    decimal value => -value,
                    TimeSpan value => value.Negate(),
                    _ => throw SqlEvaluationException.InvalidOperandType("-", OperandTypeName(operand)),
                },
                // ISO unary plus: a number passes through with its type unchanged.
                SqlUnaryOperator.Plus => IsSignOperand(SqlUnaryOperator.Plus, operand)
                    ? operand
                    : throw SqlEvaluationException.InvalidOperandType("+", OperandTypeName(operand)),
                SqlUnaryOperator.Not => Box(!BooleanValue(operand, "NOT", unary.Location)!.Value),
                _ => throw new SqlPlanningException("CS05013", string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.EvaluatorEvaluateUnarySqlPlanning, unary.Operator), unary.Location),
            };
        }
        catch (SqlEvaluationException exception) when (exception.Diagnostics[0].Start is null && unary.Location is not null)
        {
            throw exception.At(unary.Location);
        }
        catch (SqlPlanningException exception) when (exception.Diagnostics[0].Start is null && unary.Location is not null)
        {
            throw exception.At(unary.Location);
        }
        catch (ArithmeticException exception)
        {
            throw SqlEvaluationException.FromArithmetic(exception).At(unary.Location);
        }
    }

    /// <summary>Names a runtime value's type the way the dialect's types are named.</summary>
    internal static string OperandTypeName(object value) => value switch
    {
        SqlCharacter => nameof(DatabaseType.Character),
        string => nameof(DatabaseType.String),
        bool => nameof(DatabaseType.Boolean),
        byte[] => nameof(DatabaseType.Binary),
        DateOnly => nameof(DatabaseType.Date),
        TimeOnly => nameof(DatabaseType.Time),
        DateTime => nameof(DatabaseType.DateTime),
        DateTimeOffset => nameof(DatabaseType.DateTimeOffset),
        TimeSpan => nameof(DatabaseType.TimeSpan),
        Guid => nameof(DatabaseType.Guid),
        _ => value.GetType().Name,
    };

    private object? EvaluateBetween(SqlBoundBetween expression, object?[] row)
    {
        object? lowValue = EvaluateCore(expression.LowOperand, row);
        // Only literals/parameters get separate CHAR comparands. Keep evaluating a
        // shared expression once, including a volatile function call.
        object? highValue = ReferenceEquals(expression.LowOperand, expression.HighOperand)
            ? lowValue : EvaluateCore(expression.HighOperand, row);
        object? lower = EvaluateCore(expression.Low, row);
        object? upper = EvaluateCore(expression.High, row);
        if (expression.IsSymmetric)
        {
            // Each bound can be the lower one, so neither comparison decides alone and an unknown one leaves the result unknown.
            int? first = lowValue is null || lower is null ? null : Compare(lowValue, lower, expression.LowCollation.Resolve(_subqueryValues));
            int? second = highValue is null || upper is null ? null : Compare(highValue, upper, expression.HighCollation.Resolve(_subqueryValues));
            if (first is null || second is null) { return null; }
            return Box((first >= 0 && second <= 0 || first <= 0 && second >= 0) != expression.IsNegated);
        }

        // A false comparison decides the conjunction even if its peer is unknown.
        bool? aboveLow = lowValue is null || lower is null ? null
            : Compare(lowValue, lower, expression.LowCollation.Resolve(_subqueryValues)) >= 0;
        if (aboveLow is false) { return Box(expression.IsNegated); }
        bool? belowHigh = highValue is null || upper is null ? null
            : Compare(highValue, upper, expression.HighCollation.Resolve(_subqueryValues)) <= 0;
        return (aboveLow & belowHigh) is bool between ? Box(between != expression.IsNegated) : null;
    }

    private object? EvaluateIn(SqlBoundIn expression, object?[] row)
    {
        var candidates = expression.Candidates;

        // Membership of an empty set is FALSE, even for a NULL left operand.
        if (candidates.Length == 0)
        {
            return Box(expression.IsNegated);
        }

        // Common coercion has no typmod (PostgreSQL parse_coerce.c:1583-1585).
        // CHAR identity applies to typed TEXT/VARCHAR candidates too; no column width applies.
        object? value = SqlCharacter.Input(EvaluateCore(expression.Operand, row), expression.ComparisonType);

        if (value is null)
        {
            return null;
        }

        if (expression.Lookup(_cancellationToken) is { } set)
        {
            var result = set.Probe(value, SqlBinaryOperator.Equal, false, _cancellationToken);
            return result is bool hit ? Box(hit != expression.IsNegated) : null;
        }
        bool hasUnknown = false;
        for (int index = 0; index < candidates.Length; index++)
        {
            _cancellationToken.ThrowIfCancellationRequested();
            object? candidateValue = SqlCharacter.Input(EvaluateCore(candidates[index], row), expression.ComparisonType);

            if (candidateValue is null)
            {
                hasUnknown = true;
            }
            else if (Compare(value, candidateValue, expression.Collations[index].Resolve(_subqueryValues)) == 0)
            {
                return Box(!expression.IsNegated);
            }
        }

        // No match with a NULL candidate is UNKNOWN for both IN and NOT IN.
        // CHECK permits UNKNOWN; WHERE filters it out.
        return hasUnknown ? null : Box(expression.IsNegated);
    }

    private object? EvaluateQuantifiedComparison(SqlBoundQuantifiedComparison expression, object?[] row)
    {
        var candidates = SqlSubqueryValues.Get(_subqueryValues, expression.Slot);
        // Empty ANY/SOME is FALSE; empty ALL is TRUE, including for NULL operands.
        if (candidates.Length == 0) { return Box(expression.All); }
        object? value = EvaluateCore(expression.Operand, row);
        if (value is null) { return null; }
        if (_subqueryValues!.StatementValues.Membership(candidates) is { } set)
        {
            var result = set.Probe(value, expression.Operator, expression.All, _cancellationToken);
            return result is bool hit ? Box(hit) : null;
        }
        if (SqlMembershipVector.For(candidates) is { } vector)
        { return vector.Probe(value, expression.Collation, _subqueryValues, expression.Operator, expression.All); }
        bool unknown = false;
        foreach (var candidate in candidates)
        {
            _cancellationToken.ThrowIfCancellationRequested();
            if (candidate is null) { unknown = true; continue; }
            int comparison = Compare(value, candidate, expression.Collation.Resolve(_subqueryValues));
            bool matches = ComparisonMatches(expression.Operator, comparison, expression.Location);
            if (matches != expression.All) { return Box(matches); }
        }
        return unknown ? null : Box(expression.All);
    }

    internal static bool ComparisonMatches(SqlBinaryOperator op, int comparison, Location? location) => op switch
    {
        SqlBinaryOperator.Equal => comparison == 0,
        SqlBinaryOperator.NotEqual => comparison != 0,
        SqlBinaryOperator.LessThan => comparison < 0,
        SqlBinaryOperator.LessOrEqual => comparison <= 0,
        SqlBinaryOperator.GreaterThan => comparison > 0,
        SqlBinaryOperator.GreaterOrEqual => comparison >= 0,
        _ => throw new SqlPlanningException("CS05013", string.Format(CultureInfo.CurrentCulture,
            ErrorMessages.EvaluatorEvaluateBinarySqlPlanning, op), location),
    };

    private object? EvaluateInSubquery(SqlBoundInSubquery expression, object?[] row)
    {
        // A subquery contributes its whole result set as the candidate list, resolved
        // before the empty-set rule below applies: IN over a subquery that returned no
        // rows is an empty set, not a one-value set.
        var candidates = SqlSubqueryValues.Get(_subqueryValues, expression.Slot);

        // Membership of an empty set is FALSE, even for a NULL left operand.
        if (candidates.Length == 0)
        {
            return Box(expression.IsNegated);
        }

        object? value = EvaluateCore(expression.Operand, row);

        if (value is null)
        {
            return null;
        }

        if (_subqueryValues!.StatementValues.Membership(candidates) is { } set)
        {
            var result = set.Probe(value, SqlBinaryOperator.Equal, false, _cancellationToken);
            return result is bool hit ? Box(hit != expression.IsNegated) : null;
        }
        if (SqlMembershipVector.For(candidates) is { } vector)
        {
            var match = vector.Probe(value, expression.Collation, _subqueryValues, SqlBinaryOperator.Equal, false);
            return match is bool membership ? Box(membership != expression.IsNegated) : null;
        }
        bool hasUnknown = false;
        foreach (object? candidateValue in candidates)
        {
            _cancellationToken.ThrowIfCancellationRequested();
            if (candidateValue is null)
            {
                hasUnknown = true;
            }
            else if (Compare(value, candidateValue, expression.Collation.Resolve(_subqueryValues)) == 0)
            {
                return Box(!expression.IsNegated);
            }
        }

        return hasUnknown ? null : Box(expression.IsNegated);
    }

    private object EvaluateDistinct(SqlBoundDistinct expression, object?[] row)
    {
        object? left = EvaluateCore(expression.Left, row);
        object? right = EvaluateCore(expression.Right, row);
        try
        {
            bool distinct = left is null ? right is not null : right is null ||
                SqlValueComparer.Compare(left, right, expression.Collation.Resolve(_subqueryValues)) != 0;
            return Box(distinct != expression.IsNegated);
        }
        catch (SqlEvaluationException exception) when (exception.Diagnostics[0].Start is null && expression.Location is not null)
        {
            throw exception.At(expression.Location);
        }
        catch (SqlPlanningException exception) when (exception.Diagnostics[0].Start is null && expression.Location is not null)
        {
            throw exception.At(expression.Location);
        }
    }

    private object EvaluateBooleanTest(SqlBoundBooleanTest expression, object?[] row)
    {
        object? value = EvaluateCore(expression.Operand, row);
        if (value is not null and not bool)
        {
            throw new SqlPlanningException("CS02003", ErrorMessages.BooleanTestOperand, expression.Location);
        }
        bool matches = expression.TruthValue switch
        {
            SqlTruthValue.True => value is true,
            SqlTruthValue.False => value is false,
            _ => value is null,
        };
        return Box(matches != expression.IsNegated);
    }

    private object? EvaluateLike(SqlBoundLike expression, object?[] row)
    {
        object? value = EvaluateCore(expression.Operand, row);
        object? pattern = EvaluateCore(expression.Pattern, row);
        object? escape = EvaluateCore(expression.Escape, row);
        if (value is null || pattern is null || escape is null) { return null; }
        var collation = expression.Collation.Resolve(_subqueryValues);
        try
        {
            var compiled = expression.Compiled ?? SqlLikePattern.Compile(LikeText(pattern), LikeText(escape), _cancellationToken);
            bool matches = compiled.Match(LikeText(SqlCharacter.Output(value)), collation, _cancellationToken, out _, _beforeLikeMatch, expression.IsCaseInsensitive);
            return Box(matches != expression.IsNegated);
        }
        catch (SqlPlanningException exception) when (exception.Diagnostics[0].Start is null && expression.Location is not null)
        {
            throw exception.At(expression.Location);
        }
    }

    private object? EvaluateCase(SqlBoundCase expression, object?[] row, bool copySharedBinary)
    {
        object? input = expression.Input is null ? null : EvaluateCore(expression.Input, row);

        foreach (var when in expression.Whens)
        {
            if (expression.Input is null)
            {
                if (BooleanValue(EvaluateCore(when.Condition, row), "CASE WHEN", when.Location) is true)
                {
                    return SqlTemporalArithmetic.Promote(EvaluateCore(when.Result, row, copySharedBinary), expression.ResultType);
                }
            }
            else
            {
                object? candidate = EvaluateCore(when.Condition, row);

                if (input is not null && candidate is not null && Compare(input, candidate,
                    when.Collation.Resolve(_subqueryValues)) == 0)
                {
                    return SqlTemporalArithmetic.Promote(EvaluateCore(when.Result, row, copySharedBinary), expression.ResultType);
                }
            }
        }

        return expression.ElseResult is null ? null : SqlTemporalArithmetic.Promote(EvaluateCore(expression.ElseResult, row, copySharedBinary), expression.ResultType);
    }

    /// <summary>
    /// Computes a scalar function call. The binder resolved the call to its function once, before
    /// any row was read (a call no overload accepts bound as a <see cref="SqlBoundFailure"/>), so each
    /// row evaluates the arguments, returns NULL without calling a strict function over a NULL
    /// argument, and makes one call through the function's internal <c>InvokeResolved</c>, which
    /// converts the arguments, codes what the function throws as <c>CS05007</c> and checks its
    /// result, as the public <see cref="SqlScalarFunction.Invoke"/> does.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Every argument is evaluated before the call, as PostgreSQL's executor does. Only the values
    /// stay in this frame while the arguments recurse, never the call's buffer: the frame of a
    /// one-argument call, the shape of every standard-library scalar and the most common
    /// application one, holds no buffer at all, so a deep nest of calls costs this walk no more
    /// stack per level than before. It is kept out of line, so its locals never join the frame of
    /// <see cref="EvaluateCore"/>, which every node of every tree recurses through.
    /// </para>
    /// <para>
    /// Every function takes the same path, whoever wrote it: the strict test, the conversion of
    /// each argument to its parameter's type, the coded call and the result's check. Each shape
    /// has a frame of its own, chosen by the number of arguments alone: one, none (only an
    /// application's function has that shape) and more.
    /// </para>
    /// </remarks>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private object? EvaluateCall(SqlBoundCall call, object?[] row)
    {
        var arguments = call.Arguments;
        if (arguments.Length != 1)
        {
            return arguments.Length == 0 ? InvokeScalarNone(call) : EvaluateCallArguments(call, row);
        }

        object? value = EvaluateCore(arguments[0], row);
        var function = call.Function;
        if (value is null && function.NullBehavior == SqlNullBehavior.ReturnsNullOnNullInput)
        {
            return null; // PostgreSQL's EEOP_FUNCEXPR_STRICT: a strict function is not called
        }

        // One frame converts, calls and checks (SqlScalarFunction.InvokeResolved), and holds no buffer.
        return function.InvokeResolved(value, call.FirstTarget, call.Database, call.Collation.Resolve(_subqueryValues), _cancellationToken, _functions.TransactionStart ?? call.TransactionStart);
    }

    /// <summary>
    /// Calls a function of no arguments: nothing to evaluate, test for NULL or convert, so the one
    /// coded call over an empty argument list is made from a frame that holds no buffer, as the
    /// grouping executor adds a row of <c>COUNT(*)</c>.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private object? InvokeScalarNone(SqlBoundCall call)
        => call.Function.InvokeResolved(new SqlArguments([], call.Database, call.Collation.Resolve(_subqueryValues), _cancellationToken, _functions.TransactionStart ?? call.TransactionStart));

    /// <summary>Evaluates the arguments of a call with more than one, then calls it.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private object? EvaluateCallArguments(SqlBoundCall call, object?[] row)
    {
        var arguments = call.Arguments;
        if (arguments.Length <= SqlObjectBuffer.Length)
        {
            SqlObjectBuffer buffer = default;
            Span<object?> values = buffer[..arguments.Length];
            for (int index = 0; index < values.Length; index++)
            {
                values[index] = EvaluateCore(arguments[index], row);
            }

            return InvokeScalarMany(call, values);
        }

        object?[] rented = ArrayPool<object?>.Shared.Rent(arguments.Length);
        try
        {
            for (int index = 0; index < arguments.Length; index++)
            {
                rented[index] = EvaluateCore(arguments[index], row);
            }

            return InvokeScalarMany(call, rented.AsSpan(0, arguments.Length));
        }
        finally
        {
            Array.Clear(rented, 0, arguments.Length);
            ArrayPool<object?>.Shared.Return(rented);
        }
    }

    /// <summary>
    /// Calls a function over its evaluated arguments, more than one: NULL without a call
    /// when the function is strict and an argument is NULL (PostgreSQL's
    /// <c>EEOP_FUNCEXPR_STRICT</c>), otherwise the arguments converted to the value ABI, in an
    /// inline buffer of four (a pooled one past four), each to its parameter's type, and one call
    /// of the function's core.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private object? InvokeScalarMany(SqlBoundCall call, ReadOnlySpan<object?> values)
    {
        var function = call.Function;
        if (function.NullBehavior == SqlNullBehavior.ReturnsNullOnNullInput)
        {
            foreach (object? candidate in values)
            {
                if (candidate is null)
                {
                    return null;
                }
            }
        }

        var collation = call.Collation.Resolve(_subqueryValues);
        // Ordinary execution can share a tokenless evaluator. The regex matcher
        // cancels through the statement grant; its function ABI must see that token
        // too, so it propagates cancellation from the matching loop to the caller.
        var token = function is SqlRegexpFunction && SqlJsonPathExecution.ActiveRegexCache is { } cache
            ? cache.CancellationToken : _cancellationToken;
        if (values.Length > SqlValueBuffer.Length)
        {
            return InvokeScalarPooled(call, values, collation, token, _functions.TransactionStart ?? call.TransactionStart);
        }

        SqlValueBuffer buffer = default;
        Span<SqlValue> arguments = buffer[..values.Length];
        ConvertArguments(call, values, arguments);
        return function.InvokeResolved(new SqlArguments(arguments, call.Database, collation, token, _functions.TransactionStart ?? call.TransactionStart));
    }

    private static object? InvokeScalarPooled(SqlBoundCall call, ReadOnlySpan<object?> values, Collation collation,
        CancellationToken cancellationToken, DateTimeOffset? transactionStart)
    {
        SqlValue[] rented = ArrayPool<SqlValue>.Shared.Rent(values.Length);
        try
        {
            Span<SqlValue> arguments = rented.AsSpan(0, values.Length);
            ConvertArguments(call, values, arguments);
            return call.Function.InvokeResolved(new SqlArguments(arguments, call.Database, collation, cancellationToken, transactionStart));
        }
        finally
        {
            ArrayPool<SqlValue>.Shared.Return(rented, clearArray: true);
        }
    }

    /// <summary>Converts evaluated arguments to SQL values of their parameters' types.</summary>
    private static void ConvertArguments(SqlBoundCall call, ReadOnlySpan<object?> values, Span<SqlValue> arguments)
    {
        var targets = call.Targets;
        for (int index = 0; index < values.Length; index++)
        {
            ref var argument = ref arguments[index];
            argument = SqlValue.FromArgument(values[index], call.Function, index);
            if (targets is not null && targets[index] != DatabaseType.Null
                && (targets[index] != argument.Type || targets[index] is DatabaseType.Character or DatabaseType.Array))
            {
                argument = SqlFunctionResolver.Coerce(argument, targets[index], call.Function, index);
            }
        }
    }

    /// <summary>The first non-NULL argument, evaluated left to right and no further.</summary>
    private object? Coalesce(SqlBoundCoalesce expression, object?[] row, bool copySharedBinary)
    {
        var arguments = expression.Arguments;
        for (int index = 0; index < arguments.Length; index++)
        {
            object? value = EvaluateCore(arguments[index], row, copySharedBinary);

            if (value is not null)
            {
                return SqlTemporalArithmetic.Promote(value, expression.ResultType);
            }
        }

        return null;
    }

    /// <summary>
    /// Uses the same non-null value order as grouping, sorting and extrema.
    /// </summary>
    internal static int Compare(object left, object right, Collation? collation = null)
        => SqlValueComparer.Compare(left, right, collation);

    /// <summary>
    /// Retains decimal arithmetic conversion independently of value comparison. An
    /// approximate operand counts by the digits it prints. One outside Decimal's range,
    /// or a NaN or infinity, cannot take part in Decimal arithmetic and fails the
    /// statement as out of range. A nonzero approximate operand below Decimal's smallest
    /// step (1e-28) rounds to 0 like any other digit the conversion drops;
    /// <see cref="Arithmetic"/> rejects it as a divisor.
    /// </summary>
    private static decimal ToArithmeticNumber(object value)
    {
        try
        {
            return value switch
            {
                sbyte v => v,
                short v => v,
                int v => v,
                long v => v,
                float v => ApproximateNumber.ToDecimal(v),
                double v => ApproximateNumber.ToDecimal(v),
                decimal v => v,
                _ => throw new SqlPlanningException("CS02003", ErrorMessages.ToArithmeticNumberSqlPlanning),
            };
        }
        catch (OverflowException exception)
        {
            throw SqlEvaluationException.NumericValueOutOfRange(
                string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.ToArithmeticNumberSqlEvaluation, ApproximateText(value)), exception);
        }
    }

    private static string ApproximateText(object value) => value is float single
        ? single.ToString("R", CultureInfo.InvariantCulture)
        : ((double)value).ToString("R", CultureInfo.InvariantCulture);

    private static bool IsArithmeticNumber(object value)
        => value is sbyte or short or int or long or float or double or decimal;

    private static bool IsExactInteger(object value) => value is sbyte or short or int or long;

    /// <summary>
    /// Applies a binary arithmetic operator. Exact integer operands compute in BIGINT
    /// with overflow checking; any approximate or decimal operand promotes both sides
    /// to Decimal. A zero divisor, a nonzero approximate divisor that Decimal cannot
    /// distinguish from zero, and a result outside the computed type fail the
    /// statement with their coded diagnostics; nothing wraps or saturates.
    /// </summary>
    private static object Arithmetic(SqlBinaryOperator op, object left, object right)
    {
        if (left is DateOnly or DateTime or DateTimeOffset or TimeOnly or TimeSpan || right is DateOnly or DateTime or DateTimeOffset or TimeOnly or TimeSpan)
        {
            return SqlTemporalArithmetic.Evaluate(op, left, right);
        }
        if (!IsArithmeticNumber(left) || !IsArithmeticNumber(right))
        {
            throw new SqlPlanningException("CS02003", ErrorMessages.ToArithmeticNumberSqlPlanning);
        }

        if (IsExactInteger(left) && IsExactInteger(right))
        {
            long a = Convert.ToInt64(left, CultureInfo.InvariantCulture);
            long b = Convert.ToInt64(right, CultureInfo.InvariantCulture);
            if (b == 0 && op is SqlBinaryOperator.Divide or SqlBinaryOperator.Modulo)
            {
                throw SqlEvaluationException.DivisionByZero(OperatorText(op));
            }

            try
            {
                return op switch
                {
                    SqlBinaryOperator.Add => checked(a + b),
                    SqlBinaryOperator.Subtract => checked(a - b),
                    SqlBinaryOperator.Multiply => checked(a * b),
                    // The minimum BIGINT divided by -1 has no BIGINT quotient.
                    SqlBinaryOperator.Divide => checked(a / b),
                    // Every integer is divisible by -1; computing it would trap on the
                    // minimum BIGINT, whose remainder is still zero.
                    _ => b == -1 ? 0L : a % b,
                };
            }
            catch (OverflowException exception)
            {
                throw SqlEvaluationException.NumericValueOutOfRange(string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.EvaluatorArithmeticSqlEvaluation, OperatorText(op)), exception);
            }
        }

        decimal x = ToArithmeticNumber(left);
        decimal y = ToArithmeticNumber(right);
        if (y == 0m && op is SqlBinaryOperator.Divide or SqlBinaryOperator.Modulo)
        {
            // Zero is judged on the operand as supplied. A nonzero REAL or DOUBLE below
            // Decimal's smallest step converts to 0, and dividing by it has no Decimal
            // result: that is out of range, not a division by zero.
            if (right is float single && single != 0f || right is double number && number != 0d)
            {
                throw SqlEvaluationException.NumericValueOutOfRange(
                    string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.EvaluatorArithmeticSqlEvaluation2, ApproximateText(right), OperatorText(op)));
            }

            throw SqlEvaluationException.DivisionByZero(OperatorText(op));
        }

        return ApplyDecimal(op, x, y);
    }

    // Both operands are decimal and any divisor has already passed the zero check.
    internal static decimal ApplyDecimal(SqlBinaryOperator op, decimal x, decimal y)
    {
        try
        {
            return op switch
            {
                SqlBinaryOperator.Add => x + y,
                SqlBinaryOperator.Subtract => x - y,
                SqlBinaryOperator.Multiply => SqlCastConverter.Product(x, y),
                SqlBinaryOperator.Divide => x / y,
                _ => SqlCastConverter.Remainder(x, y),
            };
        }
        catch (OverflowException exception)
        {
            throw SqlEvaluationException.NumericValueOutOfRange(string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.EvaluatorArithmeticSqlEvaluation3, OperatorText(op)), exception);
        }
    }

    private static string OperatorText(SqlBinaryOperator op) => op switch
    {
        SqlBinaryOperator.Add => "+",
        SqlBinaryOperator.Subtract => "-",
        SqlBinaryOperator.Multiply => "*",
        SqlBinaryOperator.Divide => "/",
        _ => "%",
    };

    /// <summary>Matches LIKE using the PostgreSQL default backslash escape.</summary>
    internal static bool LikeMatches(string input, string pattern, Collation? collation = null)
        => SqlLikePattern.Compile(pattern, "\\", default).Match(input, collation ?? Collation.Binary, default);

    private sealed class DebugView
    {
        public DebugView(global::Assimalign.Cohesion.Database.Sql.Internal.SqlExpressionEvaluator value)
        {
            _ = value;
        }
    }
}
