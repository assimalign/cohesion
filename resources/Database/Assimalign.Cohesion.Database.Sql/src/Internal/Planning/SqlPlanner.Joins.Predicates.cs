using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

using Assimalign.Cohesion.Database.Sql.Language;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal sealed partial class SqlPlanner
{
    /// <summary>Attaches proven non-throwing singleton restrictions without changing ON/WHERE residuals.</summary>
    private SqlJoinPlan PushJoinPredicates(SqlJoinPlan plan, bool pinFirst = false)
    {
        plan = AddWhereConditions(plan.Tree is null ? SimplifyNullRejectingOuterJoin(plan) : plan, pinFirst);
        if (plan.Tree is not null)
        {
            // Restrictions retain their written level across grouped and swapped boundaries.
            return PlanPartialJoinAccess(plan with { Inputs = plan.Bindings.MapToArray(_ => new SqlJoinInput(SqlScanPath.Instance, null)) });
        }
        var filters = plan.Bindings.MapToArray(_ => new List<SqlBoundExpression>());
        var predicates = plan.Bindings.MapToArray(_ => new Dictionary<int, List<(SqlBinaryOperator Op, object? Value)>>());
        var nullable = new bool[plan.Bindings.Count];
        foreach (var step in plan.Steps) { nullable[step.Binding] = step.Kind == SqlJoinType.LeftOuter; }
        var edges = new List<(int From, int To, Collation Collation)>();
        List<(int Binding, SqlBoundExpression Term)>? demanded = null;
        foreach (var term in SqlPredicateImplication.Conjuncts(plan.Where))
        {
            // The WHERE cannot restrict the added table of an outer join below the join. But every result satisfies it.
            if (AddFilter(term, null) is int binding) { (demanded ??= []).Add((binding, term)); }
            AddEqualities(term, null);
        }
        foreach (var step in plan.Steps)
        {
            // The conditions that a step has from the WHERE have been read there.
            foreach (var term in SqlPredicateImplication.Conjuncts(step is SqlWhereJoinStep joined ? joined.Written.Condition : step.Condition))
            {
                // An ON restriction on a LEFT input is safe only on the added (nullable) side.
                // Later INNER conditions never filter an earlier nullable input below its LEFT.
                AddFilter(term, step);
                AddEqualities(term, step);
            }
        }

        // Each column receives at most one inferred equality. Original restrictions and the full
        // residual still detect contradictions. A queue reaches transitive INNER equalities without
        // repeatedly walking the expression trees or inventing language AST nodes.
        var pending = new Queue<(int Ordinal, object Value)>();
        var known = new HashSet<int>();
        for (int i = 0; i < predicates.Length; i++)
        {
            foreach (var entry in predicates[i])
            {
                var equality = entry.Value.Find(value => value.Op == SqlBinaryOperator.Equal);
                if (equality.Value is not null)
                {
                    int ordinal = plan.Bindings[i].Offset + entry.Key;
                    known.Add(ordinal);
                    pending.Enqueue((ordinal, equality.Value));
                }
            }
        }
        while (pending.TryDequeue(out var constant))
        {
            _cancellationToken.ThrowIfCancellationRequested();
            foreach (var edge in edges)
            {
                if (edge.From != constant.Ordinal || known.Contains(edge.To)) { continue; }
                int target = BindingOf(edge.To);
                int local = edge.To - plan.Bindings[target].Offset;
                if (!TryJoinBound(target, local, SqlBinaryOperator.Equal, constant.Value, edge.Collation)) { continue; }
                known.Add(edge.To);
                object value = predicates[target][local][^1].Value!;
                filters[target].Add(new SqlBoundBinary(SqlBinaryOperator.Equal, new SqlBoundColumn(edge.To),
                    new SqlBoundConstant(value), new SqlBoundCollation(edge.Collation)));
                pending.Enqueue((edge.To, value));
            }
        }

        var inputs = plan.Bindings.MapToArray((binding, i) => binding.Source.Derived is not null && filters[i].Count != 0
            ? DerivedInput(filters[i], plan.Columns)
            : new SqlJoinInput(binding.Source.Table is { } table ? SelectAccessPath(table, predicates[i]) : SqlScanPath.Instance,
                Conjunction(filters[i])));
        if (HasOuterAccessScope)
        {
            SelectOuterAccess(plan, inputs, nullable);
            if (!pinFirst) { SelectKeyedRows(plan, inputs, nullable); }
        }
        var steps = plan.Steps.CopyToArray();
        int first = steps.Length > 0 && steps[0].Access?.InnerBinding == 0 ? 1 : 0;
        // A recursive query that drives the join keeps its place: as the repeated input its rows have
        // to be kept, and an endless one never reaches the second row of the other input.
        if (steps.Length > 0 && steps[0].Kind == SqlJoinType.Inner && (pinFirst || !ReadsRecursiveQuery(0) && !ReadsRecursiveQuery(1)))
        {
            bool Unique(int binding) => inputs[binding].Access is SqlIndexSeekPath seek && seek.Index.IsUnique &&
                seek.EqualityValues.Count == seek.Index.ColumnNames.Count;
            int? preferred = pinFirst || Unique(0) ? 0 : Unique(1) ? 1 : null;
            if (preferred is int driver)
            {
                first = driver;
                var equalities = ColumnEqualities(steps[0].Condition);
                steps[0] = steps[0] with { Access = SelectJoinAccessPath(plan.Bindings, plan.Columns, equalities, 1, false, driver) };
            }
            else if (HasOuterAccessScope) { first = SelectOuterDriver(plan, inputs, steps, first); }
        }
        plan = plan with { Inputs = inputs, Steps = steps, FirstBinding = first };
        // A join that starts at one row needs no way to it. A way finds its rows once for the statement, so it would give up the
        // key that an outer row supplies to each run.
        if (!pinFirst && steps.Length > 0 && inputs[first].Access is not (SqlIndexSeekPath { IsUniqueEquality: true } or SqlOuterSeekPath or SqlKeyedRowsPath))
        {
            if (demanded is not null)
            {
                foreach (var (binding, term) in demanded)
                {
                    filters[binding].Add(term);
                    // A comparison with a constant also says that a result has a row of that table.
                    if (CollectBounds(term, binding)) { nullable[binding] = false; }
                }
            }
            plan = AddRoutes(plan, filters, predicates, nullable);
        }
        return PlanPartialJoinAccess(plan);

        bool ReadsRecursiveQuery(int binding) => plan.Bindings[binding].Source.Derived is { ReadsRecursiveQuery: true };

        int BindingOf(int ordinal)
        {
            for (int i = plan.Bindings.Count - 1; i >= 0; i--)
            {
                if (ordinal >= plan.Bindings[i].Offset) { return i; }
            }
            return -1;
        }

        // Returns the table of a term that cannot restrict it, because an outer join adds the table later.
        int? AddFilter(SqlBoundExpression term, SqlJoinStep? step)
        {
            var columns = new HashSet<int>();
            if (!JoinRestrictionColumns(term, columns, plan.Columns) || columns.Count == 0) { return null; }
            int binding = -1;
            foreach (int ordinal in columns)
            {
                int owner = BindingOf(ordinal);
                if (binding >= 0 && owner != binding) { return null; }
                binding = owner;
            }
            if (
                (step?.Kind == SqlJoinType.LeftOuter ? binding != step.Binding : nullable[binding])) { return binding; }
            // Derived text can come straight from a parameter or an application call, without the
            // stored row's guarantee of valid Unicode, and then its comparison fails.
            if (plan.Bindings[binding].Source.Derived is { } derived && !IsTextCheckable(derived) &&
                columns.Exists(ordinal => IsText(plan.Columns[ordinal].Type))) { return null; }
            filters[binding].Add(term);
            CollectBounds(term, binding);
            return null;
        }

        bool CollectBounds(SqlBoundExpression term, int binding)
        {
            if (term is SqlBoundBetween { IsNegated: false, IsSymmetric: false } between)
            {
                return AddBound(between.LowOperand, between.Low, SqlBinaryOperator.GreaterOrEqual, between.LowCollation) |
                    AddBound(between.HighOperand, between.High, SqlBinaryOperator.LessOrEqual, between.HighCollation);
            }
            if (term is SqlBoundBinary binary && binary.Operator is SqlBinaryOperator.Equal or SqlBinaryOperator.LessThan
                or SqlBinaryOperator.LessOrEqual or SqlBinaryOperator.GreaterThan or SqlBinaryOperator.GreaterOrEqual)
            {
                return binary.Left is SqlBoundColumn ? AddBound(binary.Left, binary.Right, binary.Operator, binary.Collation)
                    : AddBound(binary.Right, binary.Left, Flip(binary.Operator), binary.Collation);
            }
            return false;

            bool AddBound(SqlBoundExpression column, SqlBoundExpression comparand, SqlBinaryOperator op, SqlBoundCollation collation)
            {
                if (column is not SqlBoundColumn key || !collation.IsFixed) { return false; }
                var referenced = new HashSet<int>();
                if (!JoinRestrictionColumns(comparand, referenced, plan.Columns) || referenced.Count != 0) { return false; }
                try
                {
                    return TryJoinBound(binding, key.Ordinal - plan.Bindings[binding].Offset, op,
                        ScopelessEvaluator.Evaluate(comparand, []), collation.Resolve(null));
                }
                catch (DatabaseException) { return false; /* Evaluation failures belong to the original residual. */ }
            }
        }

        bool TryJoinBound(int binding, int local, SqlBinaryOperator op, object? value, Collation collation)
        {
            if (value is null || plan.Bindings[binding].Source.Table is not { } table) { return false; }
            var column = table.Columns[local];
            if ((column.Type.ElementType ?? column.Type).Type is DatabaseType.String or DatabaseType.Character or DatabaseType.Json &&
                collation != (column.Collation ?? _catalog.DefaultCollation)) { return false; }
            if (op != SqlBinaryOperator.Equal && !IsRangeSargable(column.Type.Type)) { return false; }
            object? stored;
            try
            {
                stored = SqlPlanExecutor.CoerceComparand(value, column);
                if (stored is null || SqlExpressionEvaluator.Compare(value, stored) != 0) { return false; }
            }
            catch (DatabaseException) { return false; }
            if (stored is double number && number == 0d || stored is float single && single == 0f) { return false; }
            if (!predicates[binding].TryGetValue(local, out var values)) { predicates[binding][local] = values = []; }
            values.Add((op, stored));
            return true;
        }

        void AddEqualities(SqlBoundExpression term, SqlJoinStep? step)
        {
            if (term is not SqlBoundBinary { Operator: SqlBinaryOperator.Equal, Left: SqlBoundColumn left, Right: SqlBoundColumn right } equality ||
                !equality.Collation.IsFixed) { return; }
            int a = BindingOf(left.Ordinal), b = BindingOf(right.Ordinal);
            if (a == b || a < 0 || b < 0) { return; }
            var leftColumn = plan.Columns[left.Ordinal];
            var rightColumn = plan.Columns[right.Ordinal];
            if (leftColumn.Type.ElementType?.Type != rightColumn.Type.ElementType?.Type ||
                !CanSeekJoinEquality(leftColumn.Type.Type, rightColumn.Type.Type)) { return; }
            var collation = equality.Collation.Resolve(null);
            if ((leftColumn.Type.ElementType ?? leftColumn.Type).Type is DatabaseType.String or DatabaseType.Character or DatabaseType.Json ||
                (rightColumn.Type.ElementType ?? rightColumn.Type).Type is DatabaseType.String or DatabaseType.Character or DatabaseType.Json)
            {
                // CHAR/text cross-type comparison trims a comparand; it is not a transitive
                // equivalence over text keys. Inference needs the same type and collation.
                if (leftColumn.Type.Type != rightColumn.Type.Type ||
                    collation != (leftColumn.Collation ?? _catalog.DefaultCollation) ||
                    collation != (rightColumn.Collation ?? _catalog.DefaultCollation)) { return; }
            }
            if (step?.Kind == SqlJoinType.LeftOuter)
            {
                if (b == step.Binding && !nullable[a]) { edges.Add((left.Ordinal, right.Ordinal, collation)); }
                if (a == step.Binding && !nullable[b]) { edges.Add((right.Ordinal, left.Ordinal, collation)); }
            }
            else if (!nullable[a] && !nullable[b])
            {
                edges.Add((left.Ordinal, right.Ordinal, collation));
                edges.Add((right.Ordinal, left.Ordinal, collation));
            }
        }
    }

    // The two-input LEFT plan can omit its synthesized row when the entire WHERE
    // term rejects it without executing work that could fail on that row. Keep
    // complex operand evaluation and all later predicates at their written level.
    private static SqlJoinPlan SimplifyNullRejectingOuterJoin(SqlJoinPlan plan)
    {
        if (plan.Steps.Count != 1 || plan.Steps[0] is not { Kind: SqlJoinType.LeftOuter } step)
        { return plan; }
        var term = plan.Where;
        var binding = plan.Bindings[step.Binding];
        int end = binding.Offset + binding.Source.Columns.Count;
        for (int ordinal = binding.Offset; ordinal < end; ordinal++)
        {
            if (IsNullRejectionCandidate(term, ordinal) && SqlPredicateImplication.RejectsNull(term, ordinal))
            { return plan with { Steps = [step with { Kind = SqlJoinType.Inner }] }; }
        }
        return plan;

        static bool IsNullRejectionCandidate(SqlBoundExpression? term, int ordinal) => term switch
        {
            SqlBoundBinary binary when binary.Operator is SqlBinaryOperator.Contains or SqlBinaryOperator.ContainedBy
                or SqlBinaryOperator.DoubleAmpersand or SqlBinaryOperator.JsonExistsAny or SqlBinaryOperator.JsonExistsAll
                => Plain(binary.Left) && Plain(binary.Right),
            SqlBoundQuantifiedArrayComparison quantified => Plain(quantified.Operand) && Plain(quantified.Array),
            SqlBoundIsNull test => NullArray(test.Operand, ordinal),
            SqlBoundBinary binary when binary.Operator is SqlBinaryOperator.Equal or SqlBinaryOperator.NotEqual or
                SqlBinaryOperator.GreaterThan or SqlBinaryOperator.GreaterOrEqual or SqlBinaryOperator.LessThan or SqlBinaryOperator.LessOrEqual
                => NullArray(binary.Left, ordinal) && Plain(binary.Right) || Plain(binary.Left) && NullArray(binary.Right, ordinal),
            _ => false,
        };

        static bool Plain(SqlBoundExpression operand) => operand is SqlBoundColumn or SqlBoundConstant or SqlBoundParameter;

        static bool NullArray(SqlBoundExpression operand, int ordinal) => operand switch
        {
            SqlBoundArraySubscript { Operand: SqlBoundColumn column } => column.Ordinal == ordinal,
            SqlBoundArrayCall { IsConcat: true, Name: "ARRAY_CAT" } cat =>
                cat.Arguments[0] is SqlBoundColumn left && left.Ordinal == ordinal &&
                cat.Arguments[1] is SqlBoundColumn right && right.Ordinal == ordinal,
            _ => false,
        };
    }

    /// <summary>Only expressions proven non-throwing for their operand types may run before a join.</summary>
    internal static bool JoinRestrictionColumns(SqlBoundExpression expression, HashSet<int> columns, IReadOnlyList<SqlCatalogColumn> schema)
        => JoinRestrictionType(expression, columns, schema) is not null;

    // Volatility alone says nothing about errors. Keep an explicit allowlist, including each
    // comparison's type compatibility and collation, rather than accepting arbitrary binary
    // operators, standard casts or immutable application calls.
    private static DatabaseType? JoinRestrictionType(SqlBoundExpression expression, HashSet<int> columns, IReadOnlyList<SqlCatalogColumn> schema)
    {
        RuntimeHelpers.EnsureSufficientExecutionStack();
        switch (expression)
        {
            case SqlBoundColumn column:
                columns.Add(column.Ordinal);
                return schema[column.Ordinal].Type.Type is DatabaseType.Null ? null : schema[column.Ordinal].Type.Type;
            case SqlBoundConstant constant: return ValueType(constant.Value);
            case SqlBoundParameter parameter: return ValueType(parameter.Value);
            case SqlBoundCast cast:
                var source = TypeOf(cast.Operand);
                var target = cast.Target.Storage;
                if (source is null or DatabaseType.Array || cast.Target.IsDomain || target.MaxLength is not null ||
                    target.Precision is not null || target.Scale is not null || !Widening(source.Value, target.Type)) { return null; }
                var conversion = cast.Casts[(int)source.Value];
                return conversion is null ? source == target.Type || source == DatabaseType.Null ? target.Type : null
                    : SqlStandardCasts.Contains(conversion) ? target.Type : null;
            case SqlBoundCoalesce coalesce:
                return coalesce.Arguments.TrueForAll(argument => TypeOf(argument) == coalesce.ResultType)
                    ? coalesce.ResultType : null;
            case SqlBoundCall call:
                // Clock calls retain the statement's captured transaction instant at both
                // planning and execution. No other Stable/Immutable declaration proves safety.
                if (call.Function is SqlBuiltinScalarFunction && call.Arguments.Length == 0 && call.TransactionStart is not null &&
                    call.Function.Name is "CURRENT_DATE" or "CURRENT_TIME" or "CURRENT_TIMESTAMP" or "LOCALTIME" or "LOCALTIMESTAMP" or "NOW")
                {
                    return call.Function.ReturnType.Storage.Type;
                }
                if (call.Function is SqlBuiltinScalarFunction { Name: "LENGTH" or "CHAR_LENGTH" or "CHARACTER_LENGTH" } &&
                    call.Arguments.Length == 1 && TextOrNull(TypeOf(call.Arguments[0]))) { return call.Function.ReturnType.Storage.Type; }
                return null;
            case SqlBoundBinary binary when binary.Operator is SqlBinaryOperator.Equal or SqlBinaryOperator.NotEqual
                or SqlBinaryOperator.LessThan or SqlBinaryOperator.LessOrEqual or SqlBinaryOperator.GreaterThan or SqlBinaryOperator.GreaterOrEqual:
                return Comparison(binary.Left, binary.Right, binary.Collation) ? DatabaseType.Boolean : null;
            case SqlBoundDistinct distinct:
                return Comparison(distinct.Left, distinct.Right, distinct.Collation) ? DatabaseType.Boolean : null;
            case SqlBoundIsNull isNull: return TypeOf(isNull.Operand) is not null ? DatabaseType.Boolean : null;
            case SqlBoundBooleanTest test:
                return BooleanOrNull(TypeOf(test.Operand)) ? DatabaseType.Boolean : null;
            case SqlBoundUnary { Operator: SqlUnaryOperator.Not } unary:
                return BooleanOrNull(TypeOf(unary.Operand)) ? DatabaseType.Boolean : null;
            case SqlBoundLogical logical:
                return logical.Operands.TrueForAll(operand => BooleanOrNull(TypeOf(operand))) ? DatabaseType.Boolean : null;
            case SqlBoundBetween between:
                return Comparison(between.LowOperand, between.Low, between.LowCollation) &&
                    Comparison(between.HighOperand, between.High, between.HighCollation) ? DatabaseType.Boolean : null;
            case SqlBoundIn member:
                var operand = TypeOf(member.Operand);
                if (operand is null) { return null; }
                for (int i = 0; i < member.Candidates.Length; i++)
                {
                    if (!Comparable(operand, TypeOf(member.Candidates[i]), member.Collations[i])) { return null; }
                }
                return DatabaseType.Boolean;
            case SqlBoundLike like:
                // Row-dependent patterns/escapes can be malformed. Binding validates and
                // compiles constant/parameter patterns; only those have a safety proof.
                return like.Compiled is not null && like.Collation.IsFixed &&
                    TextOrNull(TypeOf(like.Operand)) && TextOrNull(TypeOf(like.Pattern)) && TextOrNull(TypeOf(like.Escape))
                    ? DatabaseType.Boolean : null;
            default: return null;
        }

        DatabaseType? TypeOf(SqlBoundExpression child) => JoinRestrictionType(child, columns, schema);
        bool Comparison(SqlBoundExpression left, SqlBoundExpression right, SqlBoundCollation collation)
            => Comparable(TypeOf(left), TypeOf(right), collation);

        static DatabaseType? ValueType(object? value)
        {
            // Parameters need not have a supported CLR type, and malformed UTF-16 must not
            // raise a collation error earlier merely because its comparison was pushed.
            try
            {
                if (value is string text) { Collation.Binary.Normalize(text); }
                if (value is SqlCharacter character) { Collation.Binary.Normalize(character.Value); }
                return value switch
                {
                    null => DatabaseType.Null,
                    SqlCharacter => DatabaseType.Character,
                    SqlJsonbValue => DatabaseType.JsonBinary,
                    string => DatabaseType.String,
                    sbyte => DatabaseType.Int8, short => DatabaseType.Int16, int => DatabaseType.Int32, long => DatabaseType.Int64,
                    float => DatabaseType.Float32, double => DatabaseType.Float64, decimal => DatabaseType.Decimal,
                    bool => DatabaseType.Boolean, byte[] => DatabaseType.Binary,
                    DateOnly => DatabaseType.Date, TimeOnly => DatabaseType.Time, DateTime => DatabaseType.DateTime,
                    DateTimeOffset => DatabaseType.DateTimeOffset, TimeSpan => DatabaseType.TimeSpan, Guid => DatabaseType.Guid,
                    _ => null,
                };
            }
            catch (DatabaseTypeException) { return null; }
        }
    }

    private static bool BooleanOrNull(DatabaseType? type) => type is DatabaseType.Boolean or DatabaseType.Null;

    private static bool TextOrNull(DatabaseType? type) => type is DatabaseType.String or DatabaseType.Character or DatabaseType.Json or DatabaseType.Null;

    private static SqlBoundExpression? Conjunction(List<SqlBoundExpression> terms)
        => terms.Count == 0 ? null : terms.Count == 1 ? terms[0] : new SqlBoundLogical(false, terms.ToArray());

    // A restriction that compares derived text waits in its own field: the executor applies it
    // early only after it has checked that text.
    private static SqlJoinInput DerivedInput(List<SqlBoundExpression> terms, IReadOnlyList<SqlCatalogColumn> columns)
    {
        List<SqlBoundExpression> safe = [], text = [];
        foreach (var term in terms)
        {
            var read = new HashSet<int>();
            _ = JoinRestrictionColumns(term, read, columns);
            (read.Exists(ordinal => IsText(columns[ordinal].Type)) ? text : safe).Add(term);
        }
        return Conjunction(text) is { } waiting ? new SqlDerivedTextInput(SqlScanPath.Instance, Conjunction(safe), waiting)
            : new SqlJoinInput(SqlScanPath.Instance, Conjunction(safe));
    }

    // Comparing these values reads their text, which fails for half of a surrogate pair.
    internal static bool IsText(DatabaseTypeInfo type)
        => (type.ElementType ?? type).Type is DatabaseType.String or DatabaseType.Character or DatabaseType.Json;

    // The join holds the rows of every other derived input, or the arguments of its function,
    // before it reads the first pair. JSON_TABLE streams texts it takes out of a document. A
    // LATERAL input depends on an outer row, but a join that has one compares its pairs.
    internal static bool IsTextCheckable(SqlDerivedRelation derived)
        => derived.Query is not SqlRowScanPlan { JsonTable: not null };

    private static bool Comparable(DatabaseType? left, DatabaseType? right, SqlBoundCollation collation)
    {
        if (left is null || right is null || !collation.IsFixed) { return false; }
        if (TextOrNull(left) && TextOrNull(right)) { return true; }
        if (left == DatabaseType.Null || right == DatabaseType.Null) { return true; }
        if (SqlFunctionResolver.IsNumeric(left.Value) && SqlFunctionResolver.IsNumeric(right.Value)) { return true; }
        if (left is DatabaseType.Date or DatabaseType.DateTime or DatabaseType.DateTimeOffset &&
            right is DatabaseType.Date or DatabaseType.DateTime or DatabaseType.DateTimeOffset) { return true; }
        return left == right && left is DatabaseType.Array or DatabaseType.Boolean or DatabaseType.Binary or DatabaseType.JsonBinary
            or DatabaseType.Time or DatabaseType.TimeSpan or DatabaseType.Guid;
    }

    private static bool Widening(DatabaseType source, DatabaseType target)
        => source == DatabaseType.Null || source == target || source switch
        {
            DatabaseType.Int8 => target is DatabaseType.Int16 or DatabaseType.Int32 or DatabaseType.Int64 or DatabaseType.Decimal,
            DatabaseType.Int16 => target is DatabaseType.Int32 or DatabaseType.Int64 or DatabaseType.Decimal,
            DatabaseType.Int32 => target is DatabaseType.Int64 or DatabaseType.Decimal,
            DatabaseType.Int64 => target == DatabaseType.Decimal,
            DatabaseType.Float32 => target == DatabaseType.Float64,
            _ => false,
        };

    /// <summary>Proves and extracts mandatory hash keys for binding and optional physical costing.</summary>
    internal static SqlHashJoinPath? HashKeys(SqlBoundExpression? condition, IReadOnlyList<SqlRelationBinding> bindings,
        IReadOnlyList<SqlCatalogColumn> columns, int inner, int? lastInner = null, bool fullFrame = false,
        int innerMask = 0, bool allowFallibleKeys = false, bool isFull = false)
    {
        // Skipping nonmatching pairs must not suppress errors, application calls or lazy scalars.
        if (condition is null) { return null; }
        var referenced = new HashSet<int>();
        if (!JoinRestrictionColumns(condition, referenced, columns))
        {
            // Only an unconditional equality can evaluate a potentially failing or
            // volatile operand at input time. Keep arbitrary ON residuals, predicate
            // pushdown, join reordering and MERGE on the original safety proof.
            if (!allowFallibleKeys || !fullFrame || condition is not SqlBoundBinary { Operator: SqlBinaryOperator.Equal } key ||
                !Comparable(HashOperandType(key.Left, referenced, columns),
                    HashOperandType(key.Right, referenced, columns), key.Collation)) { return null; }
        }
        // Every ON term is skipped for nonmatching hash keys. Derived text has no stored
        // codec guarantee of valid Unicode, even when it appears only in a residual term. The
        // executor checks the text it holds before the first pair, and hashes only valid text.
        // FULL has no other algorithm: its hash fails for the text that a comparison refuses.
        if (!isFull && bindings.Exists(binding => binding.Source.Derived is { } derived && !IsTextCheckable(derived) &&
            referenced.Exists(ordinal => ordinal >= binding.Offset && ordinal < binding.Offset + binding.Source.Columns.Count &&
                IsText(columns[ordinal].Type)))) { return null; }
        var binding = bindings[inner];
        var end = bindings[lastInner ?? inner];
        int endOrdinal = end.Offset + end.Source.Columns.Count;
        var outer = new List<int>();
        var local = new List<int>();
        var collations = new List<Collation>();
        List<SqlBoundExpression>? outerExpressions = null;
        List<SqlBoundExpression>? innerExpressions = null;
        // Plain column joins already recheck their entire condition. Avoid
        // allocating residual lists for them, including those with inequalities.
        bool keepResidual = fullFrame && condition is SqlBoundLogical && HasComputedEquality(condition);
        List<SqlBoundExpression>? residual = null;
        foreach (var term in Terms(condition))
        {
            if (term is not SqlBoundBinary { Operator: SqlBinaryOperator.Equal } equality)
            {
                if (keepResidual) { (residual ??= []).Add(term); }
                continue;
            }
            SqlBoundExpression source, probe;
            if (equality.Left is SqlBoundColumn a && equality.Right is SqlBoundColumn b)
            {
                // Keep column-only extraction on its original ordinal path, without expression analysis.
                bool leftInner = innerMask == 0 ? a.Ordinal >= binding.Offset && a.Ordinal < endOrdinal : InsideJoinMask(a.Ordinal, bindings, innerMask);
                bool rightInner = innerMask == 0 ? b.Ordinal >= binding.Offset && b.Ordinal < endOrdinal : InsideJoinMask(b.Ordinal, bindings, innerMask);
                if (leftInner == rightInner)
                {
                    if (keepResidual) { (residual ??= []).Add(term); }
                    continue;
                }
                source = leftInner ? a : b;
                probe = leftInner ? b : a;
            }
            else
            {
                if (!fullFrame || !TryHashExpressionKey(equality, columns, bindings, binding.Offset, endOrdinal, innerMask, out bool leftInner))
                {
                    if (keepResidual) { (residual ??= []).Add(term); }
                    continue;
                }
                source = leftInner ? equality.Left : equality.Right;
                probe = leftInner ? equality.Right : equality.Left;
                // Backfill earlier column keys only when this side first needs an expression vector.
                if (probe is not SqlBoundColumn)
                {
                    outerExpressions ??= ColumnKeys(outer);
                }
                if (source is not SqlBoundColumn)
                {
                    innerExpressions ??= ColumnKeys(local);
                }
            }
            outer.Add(probe is SqlBoundColumn outerColumn ? outerColumn.Ordinal : -1);
            local.Add(source is SqlBoundColumn innerColumn ? fullFrame ? innerColumn.Ordinal : innerColumn.Ordinal - binding.Offset : -1);
            outerExpressions?.Add(probe);
            innerExpressions?.Add(source);
            collations.Add(equality.Collation.Resolve(null));
        }
        if (outerExpressions is not null || innerExpressions is not null)
        {
            // Use only slots belonging to the opposite input, including when
            // the search chose non-contiguous leaves. No extra slots on column paths.
            int nextProbe = 0, nextBuild = 0;
            foreach (int ordinal in referenced)
            {
                bool inside = innerMask == 0 ? ordinal >= binding.Offset && ordinal < endOrdinal
                    : InsideJoinMask(ordinal, bindings, innerMask);
                var ordinals = inside ? outer : local;
                ref int slot = ref (inside ? ref nextProbe : ref nextBuild);
                while (slot < ordinals.Count && ordinals[slot] >= 0) { slot++; }
                if (slot < ordinals.Count) { ordinals[slot++] = ordinal; }
            }
            int probeExtra = 0, buildExtra = 0;
            for (int i = 0; i < outer.Count; i++)
            {
                if (outer[i] < 0) { outer[i] = --probeExtra; }
                if (local[i] < 0) { local[i] = --buildExtra; }
            }
            // All accepted equalities are tested on the saved values. Keep
            // only the remaining conjuncts, in written order, for the caller.
            return new SqlComputedHashJoinPath(outer.ToArray(), local.ToArray(), collations.ToArray(),
                outerExpressions?.ToArray(), innerExpressions?.ToArray(),
                residual is null ? null : residual.Count == 1 ? residual[0] : new SqlBoundLogical(false, residual.ToArray()));
        }
        return outer.Count == 0 ? null : new(outer.ToArray(), local.ToArray(), collations.ToArray());

        static List<SqlBoundExpression> ColumnKeys(List<int> ordinals)
        {
            var vector = new List<SqlBoundExpression>(ordinals.Count + 1);
            foreach (int ordinal in ordinals) { vector.Add(new SqlBoundColumn(ordinal)); }
            return vector;
        }

        static bool HasComputedEquality(SqlBoundExpression expression)
        {
            RuntimeHelpers.EnsureSufficientExecutionStack();
            if (expression is SqlBoundLogical { IsOr: false } and)
            {
                foreach (var operand in and.Operands) { if (HasComputedEquality(operand)) { return true; } }
            }
            return expression is SqlBoundBinary { Operator: SqlBinaryOperator.Equal } equality &&
                (equality.Left is not SqlBoundColumn || equality.Right is not SqlBoundColumn);
        }

        static IEnumerable<SqlBoundExpression> Terms(SqlBoundExpression expression)
        {
            System.Runtime.CompilerServices.RuntimeHelpers.EnsureSufficientExecutionStack();
            if (expression is SqlBoundLogical { IsOr: false } logical)
            { foreach (var operand in logical.Operands) { foreach (var item in Terms(operand)) { yield return item; } } }
            else { yield return expression; }
        }
    }

    // A single column equality is itself the mandatory FULL JOIN key. Compute
    // each virtual operand in its own input frame. Do not push it through an
    // arbitrary ON condition, where it could change short-circuit behaviour.
    private static SqlHashJoinPath? FullVirtualKey(SqlBoundExpression? condition, IReadOnlyList<SqlRelationBinding> bindings,
        IReadOnlyList<SqlCatalogColumn> columns, int right)
    {
        if (condition is not SqlBoundBinary { Operator: SqlBinaryOperator.Equal } equality ||
            equality.Left is not SqlBoundVirtualColumn && equality.Right is not SqlBoundVirtualColumn) { return null; }
        int boundary = bindings[right].Offset;
        int a = Ordinal(equality.Left), b = Ordinal(equality.Right);
        if (a < 0 || b < 0 || (a < boundary) == (b < boundary)) { return null; }
        var left = columns[a].Type.Type;
        var other = columns[b].Type.Type;
        if (!Comparable(left, other, equality.Collation)) { return null; }
        var probe = a < boundary ? equality.Left : equality.Right;
        var build = a < boundary ? equality.Right : equality.Left;
        return new SqlComputedHashJoinPath([probe is SqlBoundColumn ? Ordinal(probe) : Ordinal(build)],
            [build is SqlBoundColumn ? Ordinal(build) : Ordinal(probe)], [equality.Collation.Resolve(null)],
            [probe], [build], null);

        static int Ordinal(SqlBoundExpression key) => key switch
        {
            SqlBoundColumn physical => physical.Ordinal,
            SqlBoundVirtualColumn generated => generated.Ordinal,
            _ => -1,
        };
    }

    private static bool InsideJoinMask(int ordinal, IReadOnlyList<SqlRelationBinding> bindings, int mask)
    {
        for (int i = bindings.Count - 1; i >= 0; i--)
        { if (ordinal >= bindings[i].Offset) { return (mask & (1 << i)) != 0; } }
        return false;
    }

    // Unlike a pushed restriction, a join key may fail. Prove its comparison
    // family and collect every dependency without folding or running the operand.
    private static DatabaseType? HashOperandType(SqlBoundExpression expression, HashSet<int> columns,
        IReadOnlyList<SqlCatalogColumn> schema)
    {
        RuntimeHelpers.EnsureSufficientExecutionStack();
        switch (expression)
        {
            case SqlBoundCast cast:
                return TypeOf(cast.Operand) is null ? null : cast.Target.Storage.Type;
            case SqlBoundCoalesce coalesce:
                foreach (var argument in coalesce.Arguments) { if (TypeOf(argument) is null) { return null; } }
                return coalesce.ResultType;
            case SqlBoundCase choice:
                if (choice.Input is not null && TypeOf(choice.Input) is null) { return null; }
                foreach (var branch in choice.Whens)
                {
                    if (!branch.Collation.IsFixed || TypeOf(branch.Condition) is null || TypeOf(branch.Result) is null) { return null; }
                }
                return choice.ElseResult is not null && TypeOf(choice.ElseResult) is null ? null : choice.ResultType;
            case SqlBoundCall call when call.Collation.IsFixed:
                foreach (var argument in call.Arguments) { if (TypeOf(argument) is null) { return null; } }
                return call.Function.ReturnType.Storage.Type is DatabaseType.Null ? null : call.Function.ReturnType.Storage.Type;
            case SqlBoundBinary { Operator: SqlBinaryOperator.Add or SqlBinaryOperator.Subtract or SqlBinaryOperator.Multiply
                or SqlBinaryOperator.Divide or SqlBinaryOperator.Modulo } binary:
                // The comparison proof needs the numeric family. The evaluator
                // determines the actual width and representation of each result.
                return TypeOf(binary.Left) is { } left && SqlFunctionResolver.IsNumeric(left) &&
                    TypeOf(binary.Right) is { } right && SqlFunctionResolver.IsNumeric(right) ? left : null;
            case SqlBoundBinary { Operator: SqlBinaryOperator.Equal or SqlBinaryOperator.NotEqual
                or SqlBinaryOperator.LessThan or SqlBinaryOperator.LessOrEqual or SqlBinaryOperator.GreaterThan or SqlBinaryOperator.GreaterOrEqual } comparison:
                return Comparable(TypeOf(comparison.Left), TypeOf(comparison.Right), comparison.Collation) ? DatabaseType.Boolean : null;
            case SqlBoundIsNull test:
                return TypeOf(test.Operand) is not null ? DatabaseType.Boolean : null;
            case SqlBoundUnary { Operator: SqlUnaryOperator.Negate or SqlUnaryOperator.Plus } sign:
                return TypeOf(sign.Operand) is { } type && SqlFunctionResolver.IsNumeric(type) ? type : null;
            default:
                return JoinRestrictionType(expression, columns, schema);
        }

        DatabaseType? TypeOf(SqlBoundExpression child) => HashOperandType(child, columns, schema);
    }

    private static bool TryHashExpressionKey(SqlBoundBinary equality, IReadOnlyList<SqlCatalogColumn> columns,
        IReadOnlyList<SqlRelationBinding> bindings, int startOrdinal, int endOrdinal, int innerMask, out bool leftInner)
    {
        var left = new HashSet<int>();
        var right = new HashSet<int>();
        leftInner = false;
        if (HashOperandType(equality.Left, left, columns) is null || HashOperandType(equality.Right, right, columns) is null ||
            left.Count == 0 || right.Count == 0) { return false; }
        bool Inside(int ordinal) => innerMask == 0 ? ordinal >= startOrdinal && ordinal < endOrdinal
            : InsideJoinMask(ordinal, bindings, innerMask);
        leftInner = left.TrueForAll(Inside);
        bool rightInner = right.TrueForAll(Inside);
        return leftInner != rightInner && (leftInner ? right : left).TrueForAll(ordinal => !Inside(ordinal));
    }

    /// <summary>
    /// Collects the columns that the condition of an accepted hash join reads.
    /// </summary>
    internal static void AddHashColumns(SqlBoundExpression condition, HashSet<int> referenced, IReadOnlyList<SqlCatalogColumn> columns)
    {
        // The equality that may fail has operands outside the proof for restrictions.
        if (JoinRestrictionColumns(condition, referenced, columns) || condition is not SqlBoundBinary equality) { return; }
        _ = HashOperandType(equality.Left, referenced, columns);
        _ = HashOperandType(equality.Right, referenced, columns);
    }
}
