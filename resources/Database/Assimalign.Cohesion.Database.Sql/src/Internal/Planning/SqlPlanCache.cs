using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Threading;

using Assimalign.Cohesion.Database.Execution.Internal;
using Assimalign.Cohesion.Database.Sql.Language;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Internal;

/// <summary>
/// One open database's statement templates, all of one catalog generation and function environment.
/// </summary>
[DebuggerDisplay("SQL plans: {Count}, weight {Weight}")]
[DebuggerTypeProxy(typeof(SqlPlanCache.DebugView))]
internal sealed class SqlPlanCache
{
    internal const int TextLimit = DatabaseStatementCache<Entry>.TextLimit;
    internal const int EntryLimit = DatabaseStatementCache<Entry>.EntryLimit;
    internal const int WeightLimit = DatabaseStatementCache<Entry>.WeightLimit;
    private const int bucketWeight = DatabaseStatementCache<Entry>.BucketWeightLimit;

    private Directory? _directory;

    // Per-database test seams. A hot entry has no hit counter and no lock; see DatabaseStatementCache.Use.
    internal bool Disabled { get; set; }
    internal Action? BeforeValidation { get; set; }
    internal Action<SqlPlan, bool>? Planned { get; set; }
    internal int Count => Volatile.Read(ref _directory)?.Entries.Count ?? 0;
    internal int Weight => Volatile.Read(ref _directory)?.Entries.Weight ?? 0;
    internal void Clear() => Volatile.Write(ref _directory, null);

    internal readonly record struct Parameter(string Name, DatabaseType Type, DatabaseType ElementType = DatabaseType.Null);

    internal readonly record struct Key
    {
        // Only the test oracle needs a different signature. Keep the key copied
        // into every execution frame the size of the ordinary four fields.
        private sealed record Unordered(Parameter[] Values);
        private readonly object _signature;
        internal string Text { get; }
        internal (ulong Definition, ulong Storage) Generation { get; init; }
        internal SqlFunctionEnvironment Functions { get; init; }
        internal Parameter[] Parameters => _signature is Unordered other ? other.Values : (Parameter[])_signature;
        private bool DisableReadOrder => _signature is Unordered;

        internal Key(string text, Parameter[] parameters, (ulong Definition, ulong Storage) generation,
            SqlFunctionEnvironment functions)
        {
            Text = text;
            Generation = generation;
            Functions = functions;
            _signature = parameters;
        }

        internal Key(string text, Parameter[] parameters, (ulong Definition, ulong Storage) generation,
            SqlFunctionEnvironment functions, bool disabled) : this(text, parameters, generation, functions)
        {
            if (disabled) { _signature = new Unordered(parameters); }
        }

        internal bool Matches(in Key other)
            => DisableReadOrder == other.DisableReadOrder && Generation.Definition == other.Generation.Definition &&
                Generation.Storage == other.Generation.Storage &&
                ReferenceEquals(Functions, other.Functions) &&
                Parameters.AsSpan().SequenceEqual(other.Parameters) &&
                string.Equals(Text, other.Text, StringComparison.Ordinal);
    }

    // A binding stops before value substitution, access paths and join search.
    // Do not retain the producing plan, planner or its parameter dictionary.
    internal sealed record Binding(SqlRelationSource First, IReadOnlyList<SqlCatalogColumn> Columns,
        IReadOnlyList<SqlRelationBinding>? Relations, IReadOnlyList<SqlProjection>? Projections, SqlBoundExpression? Comparisons)
    {
        internal SqlStatementUsage StatementUsage { get; init; }
    }

    internal sealed record Entry(Key Key, SqlRelationPlan? Plan, Binding? Source, string?[]? Probes, int Weight, SqlWindowTemplate? Window = null)
        : DatabaseStatementEntry(Key.Text, Weight)
    {
        internal override bool IsFor(DatabaseStatementEntry other) => Key.Matches(((Entry)other).Key);
    }

    private sealed record Directory((ulong Definition, ulong Storage) Generation, SqlFunctionEnvironment Functions,
        DatabaseStatementCache<Entry> Entries);

    internal bool TryKey(SqlSelectExpression select, IReadOnlyDictionary<string, object?>? parameters,
        SqlCatalog catalog, SqlFunctionEnvironment functions, SqlStatementContext statement, out Key key)
    {
        key = default;
        if (Disabled || select.Text is not { Length: > 0 and <= TextLimit } text ||
            SqlPlanExecutor.PreferGreedyJoinSearchForTest is not null) { return false; }

        var generation = catalog.BindingGeneration;
        if (catalog.NeedsRetiredBindings(statement.Snapshot, statement.CatalogSnapshot)) { return false; }
        Parameter[] signature = [];
        if (parameters is { Count: > 0 })
        {
            // Normalization made an ordinal, insertion-ordered snapshot. Charge
            // even surplus names and bound the vector before allocating it.
            if (parameters.Count > bucketWeight / 32) { return false; }
            signature = new Parameter[parameters.Count];
            int i = 0;
            foreach (var pair in parameters)
            {
                var type = SqlPlanner.GroupValueType(pair.Value);
                if (type == DatabaseType.Null && pair.Value is not null) { return false; }
                var elementType = pair.Value is SqlArray array ? array.Element.Type : DatabaseType.Null;
                signature[i++] = new(pair.Key, type, elementType);
            }
        }
        key = new(text, signature, generation, functions, catalog.DisableReadOrder);
        return true;
    }

    internal Entry? Find(in Key key, SqlCatalog? catalog = null)
    {
        var directory = Volatile.Read(ref _directory);
        if (catalog is not null && directory is not null && directory.Generation.Storage == key.Generation.Storage &&
            !ReferenceEquals(directory.Functions, key.Functions))
        {
            directory = RefreshWindows(directory, key, catalog);
        }
        if (directory is null) { return null; }
        foreach (var entry in directory.Entries.Read(key.Text))
        {
            if (entry.Key.Matches(key))
            {
                directory.Entries.Use(entry);
                BeforeValidation?.Invoke();
                return entry;
            }
        }
        return null;
    }

    // Only registration changes can preserve a window entry. Re-key the
    // surviving subset once, keeping both existing directory bounds intact.
    private Directory? RefreshWindows(Directory previous, in Key key, SqlCatalog catalog)
    {
        var (generation, functions) = (key.Generation, key.Functions);
        var next = new Directory(generation, functions, previous.Entries.Select(entry =>
            entry.Window is { } window && window.Matches(catalog, previous.Functions, functions)
                ? entry with { Key = entry.Key with { Generation = generation, Functions = functions } } : null));
        if (catalog.BindingGeneration != key.Generation ||
            !ReferenceEquals(Interlocked.CompareExchange(ref _directory, next, previous), previous)) { return null; }
        return next;
    }

    internal void Publish(in Key key, SqlCatalog catalog, SqlSelectExpression select, SqlPlan bound, SqlPlan costed)
    {
        if (bound is not SqlRelationPlan relation ||
            !Admit(select, relation, catalog, key, out var source, out int weight, out var window)) { return; }

        var input = relation switch
        {
            SqlGroupPlan group => group.Input,
            SqlWindowAggregatePlan aggregate => aggregate.Input,
            _ => relation
        };
        if (input is SqlSelectPlan single) { single.Source.Reads?.Close(rebind: source is not null); }
        if (input is SqlJoinPlan joined)
        {
            for (int i = 0; i < joined.Bindings.Count; i++) { joined.Bindings[i].Source.Reads?.Close(); }
        }

        // Only scan-input searches consume exactly one full-range observation per
        // binding. A seek can have losing alternatives whose counts the winner
        // doesn't retain. Re-cost those and every other bound template at use.
        string?[]? probes = null;
        if (source is null && costed is SqlSearchedJoinPlan { InputEstimates: not null } searched &&
            bound is SqlJoinPlan join && searched.Bindings.Count == join.Bindings.Count && AllScans(join))
        {
            relation = searched;
            probes = new string?[join.Bindings.Count];
            for (int i = 0; i < probes.Length; i++)
            {
                var table = join.Bindings[i].Source.Table!;
                probes[i] = SqlPlanExecutor.FullRangeIndex(catalog.GetPlanningIndexes(table.ObjectId))?.Name;
            }
        }
        if (source is null && key.Parameters.Length != 0) { relation = BindProjection(relation, null); }
        if (catalog.BindingGeneration != key.Generation) { return; }

        var directory = Volatile.Read(ref _directory);
        if (directory is null || directory.Generation != key.Generation || !ReferenceEquals(directory.Functions, key.Functions))
        {
            var fresh = new Directory(key.Generation, key.Functions, new DatabaseStatementCache<Entry>());
            if (!ReferenceEquals(Interlocked.CompareExchange(ref _directory, fresh, directory), directory)) { return; }
            directory = fresh;
        }

        directory.Entries.Add(new(key, source is null ? relation : null, source, probes, weight, window));
    }

    private static bool AllScans(SqlJoinPlan join)
    {
        for (int i = 0; i < join.Inputs.Count; i++)
        {
            if (join.Inputs[i].Access is not SqlScanPath { Cost: null }) { return false; }
        }
        return true;
    }

    // A direct output parameter has no consumers in predicates, seek bounds,
    // ordering or folded expressions. Erase its value before publication and
    // reconstruct just the root, projection vector and parameter leaves on use.
    internal static SqlRelationPlan BindProjection(SqlRelationPlan plan, IReadOnlyDictionary<string, object?>? parameters)
    {
        var projections = new SqlProjection[plan.OutputProjections.Count];
        for (int i = 0; i < projections.Length; i++)
        {
            var item = plan.OutputProjections[i];
            projections[i] = item.Value is SqlBoundParameter parameter
                ? item with { Value = new SqlBoundParameter(parameter.Name, parameters?[ParameterBindings.BareName(parameter.Name)]) } : item;
        }
        return plan switch
        {
            SqlConstantPlan constant => constant with { Projections = projections },
            SqlSelectPlan select => select with { Projections = projections },
            SqlJoinPlan join => join with { Projections = projections },
            _ => throw new UnreachableException()
        };
    }

    // In a simple comparison the operator, column ordinal and collation
    // depend only on syntax and scope. Copy the parameter leaves in both
    // directions. CHAR comparands, virtual expressions, folds and every
    // other conversion fall back to the normal predicate binder.
    internal static SqlBoundExpression? BindComparisons(SqlExpression? syntax, SqlBoundExpression? bound,
        IReadOnlyDictionary<string, object?>? parameters)
    {
        if (syntax is SqlLogicalExpression list && bound is SqlBoundLogical logical &&
            list.Operands.Count == logical.Operands.Length)
        {
            var terms = new SqlBoundExpression[logical.Operands.Length];
            for (int i = 0; i < terms.Length; i++)
            {
                if (Comparison(list.Operands[i], logical.Operands[i], parameters) is not { } term) { return null; }
                terms[i] = term;
            }
            return new SqlBoundLogical(logical.IsOr, terms, logical.Location);
        }
        return Comparison(syntax, bound, parameters);

        static SqlBoundExpression? Comparison(SqlExpression? syntax, SqlBoundExpression? bound,
            IReadOnlyDictionary<string, object?>? values)
        {
            if (syntax is not SqlBinaryExpression comparison || bound is not SqlBoundBinary binary ||
                binary.Operator is not (SqlBinaryOperator.Equal or SqlBinaryOperator.NotEqual or SqlBinaryOperator.LessThan
                    or SqlBinaryOperator.GreaterThan or SqlBinaryOperator.LessOrEqual or SqlBinaryOperator.GreaterOrEqual) ||
                Atom(comparison.Left, binary.Left, values) is not { } left ||
                Atom(comparison.Right, binary.Right, values) is not { } right) { return null; }
            return ReferenceEquals(left, binary.Left) && ReferenceEquals(right, binary.Right) ? binary
                : new SqlBoundBinary(binary.Operator, left, right, binary.Collation, binary.Location);
        }

        static SqlBoundExpression? Atom(SqlExpression syntax, SqlBoundExpression bound, IReadOnlyDictionary<string, object?>? values)
            => (syntax, bound) switch
            {
                (SqlColumnReferenceExpression, SqlBoundColumn) => bound,
                (SqlLiteralExpression, SqlBoundConstant and not SqlBoundParameterConstant) => bound,
                (SqlParameterExpression, SqlBoundParameter { Value: not SqlCharacter } parameter) =>
                    new SqlBoundParameter(parameter.Name, values?[ParameterBindings.BareName(parameter.Name)]),
                _ => null
            };
    }

    // Admission inspects the original syntax. A parameter or a clock can
    // disappear from the result of binding. Only the small, closed subset
    // below can retain a whole plan (including its pre-cost alternatives).
    private static bool Admit(SqlSelectExpression select, SqlRelationPlan plan, SqlCatalog catalog,
        in Key key, out Binding? source, out int weight, out SqlWindowTemplate? window)
    {
        source = null;
        window = null;
        weight = 0;
        if (select.CommonTables.Count != 0 || select.Windows.Count != 0 ||
            select.DistinctOn.Count != 0 || select.Locking is not null) { return false; }

        if (plan is SqlWindowAggregatePlan { Input: SqlSelectPlan windowScan })
        {
            if (key.Parameters.Length != 0 || select.From.Count != 1 || select.From[0].Table is not SqlTableReference ||
                select.From[0].Joins.Count != 0 || windowScan.Table.HasVirtualColumns || plan.ContainsLike || plan.ContainsJsonPath ||
                catalog.ContainsPartialIndex(windowScan.Table.ObjectId)) { return false; }
            window = SqlWindowTemplate.Create(select, windowScan.Source, catalog, key.Functions, out bool specialize, out long size);
            if (window is null || size > bucketWeight) { return false; }
            weight = (int)size;
            if (specialize)
            {
                source = new(windowScan.Source, windowScan.Table.Columns, null, null, null) { StatementUsage = plan.StatementUsage };
            }
            return true;
        }

        var input = plan is SqlGroupPlan group ? group.Input : plan;
        if (input is not (SqlConstantPlan or SqlSelectPlan or SqlJoinPlan)) { return false; }
        var shape = new Admission(key, plan.OutputProjections.Count + select.OrderBy.Count);
        if (plan is SqlGroupPlan || select.OrderBy.Count != 0 && key.Parameters.Length != 0) { shape.Rebind = true; }
        // Keep deferred failures and computed or generated programs out
        // of the whole-plan path. They can have execution-local state.
        for (int i = 0; i < plan.OutputProjections.Count; i++)
        {
            var value = plan.OutputProjections[i].Value;
            shape.Rebind |= value is not (null or SqlBoundParameter or SqlBoundConstant) || value is SqlBoundParameterConstant;
        }
        for (int i = 0; i < select.GroupBy.Count; i++)
        {
            if (select.GroupBy[i] is not SqlColumnReferenceExpression) { return false; }
        }
        for (int i = 0; i < select.Columns.Count; i++)
        {
            var expression = select.Columns[i].Expression;
            if (expression is not (SqlStarExpression or SqlQualifiedStarExpression) &&
                !shape.Accept(expression, projection: true)) { return false; }
        }
        if (!shape.Accept(select.Where) || !shape.Accept(select.Having) ||
            !shape.Accept(select.Limit) || !shape.Accept(select.Offset)) { return false; }
        for (int i = 0; i < select.OrderBy.Count; i++)
        {
            if (!shape.Accept(select.OrderBy[i].Expression)) { return false; }
        }
        for (int i = 0; i < select.From.Count; i++)
        {
            var item = select.From[i];
            if (item.Table is not SqlTableReference) { return false; }
            for (int j = 0; j < item.Joins.Count; j++)
            {
                var clause = item.Joins[j];
                if (clause.Table is not SqlTableReference || clause.IsNatural || clause.UsingColumns.Count != 0 ||
                    clause.JoinType is not (SqlJoinType.Inner or SqlJoinType.Cross or SqlJoinType.LeftOuter) ||
                    !shape.Accept(clause.Condition)) { return false; }
            }
        }

        SqlRelationSource first = default;
        if (input is SqlSelectPlan single)
        {
            first = single.Source;
            if (!shape.Table(single.Table, catalog)) { return false; }
        }
        else if (input is SqlJoinPlan join)
        {
            if (join.Tree is not null || join.Bindings.Count > SqlLinearJoinSearch.RelationLimit) { return false; }
            for (int i = 0; i < join.Bindings.Count; i++)
            {
                if (join.Bindings[i].Source.Table is not { } table || !shape.Table(table, catalog)) { return false; }
            }
            first = join.Bindings[0].Source;
        }
        if (shape.Size > bucketWeight) { return false; }
        weight = (int)shape.Size;
        if (shape.Rebind)
        {
            // Only pass-through columns survive. A computed output may have
            // captured a parameter, a folded result or a transaction instant.
            var outputs = plan.OutputProjections;
            for (int i = 0; i < outputs.Count; i++)
            {
                if (outputs[i].ColumnOrdinal is null) { outputs = null; break; }
            }
            var where = plan switch { SqlSelectPlan scan => scan.Where, SqlJoinPlan joined => joined.Where, _ => null };
            source = new(first, plan.OutputColumns, plan.OutputBindings, outputs, BindComparisons(select.Where, where, null))
            { StatementUsage = plan.StatementUsage };
        }
        return true;
    }

    private struct Admission
    {
        private readonly SqlFunctionEnvironment _functions;
        private readonly HashSet<string>? _names;
        internal long Size;
        internal bool Rebind;

        internal Admission(in Key key, int outputs)
        {
            _functions = key.Functions;
            Size = 1024 + 4L * key.Text.Length + 256L * outputs;
            if (key.Parameters.Length == 0) { return; }
            _names = new(StringComparer.Ordinal);
            foreach (var parameter in key.Parameters)
            {
                _names.Add(parameter.Name);
                Size += 48 + 2L * parameter.Name.Length;
            }
        }

        internal bool Table(SqlCatalogTable table, SqlCatalog catalog)
        {
            Rebind |= table.HasVirtualColumns;
            Size += 1024 + 64L * table.Columns.Count;
            var indexes = catalog.GetPlanningIndexes(table.ObjectId);
            for (int i = 0; i < indexes.Count; i++)
            {
                Rebind |= indexes[i].Predicate is not null;
                Size += 512 + 128L * indexes[i].ColumnNames.Count;
            }
            return Size <= bucketWeight;
        }

        internal bool Accept(SqlExpression? expression, bool projection = false)
        {
            if (Size > bucketWeight || !RuntimeHelpers.TryEnsureSufficientExecutionStack()) { return false; }
            switch (expression)
            {
                case null or SqlColumnReferenceExpression:
                    return true;
                case SqlLiteralExpression literal:
                    Rebind |= literal.LiteralType is not (SqlLiteralType.Integer or SqlLiteralType.Boolean or SqlLiteralType.Null or SqlLiteralType.String);
                    return true;
                case SqlParameterExpression parameter:
                    Rebind |= !projection;
                    return _names?.Contains(ParameterBindings.BareName(parameter.ParameterName)) == true;
                case SqlCastExpression { Operand: SqlLiteralExpression { LiteralType: SqlLiteralType.String } } cast
                    when _functions.Types.HasEnums && _functions.Types.Resolve(cast.TargetType, out _) is { IsEnum: true }:
                    // Binding already resolved the constant. The definition
                    // generation and environment pin this exact label identity.
                    Size += 256;
                    return true;
                case SqlBetweenExpression between:
                    Rebind = true;
                    Size += 768;
                    return Accept(between.Operand) && Accept(between.Low) && Accept(between.High);
                case SqlDistinctExpression distinct:
                    Rebind = true;
                    Size += 512;
                    return Accept(distinct.Left) && Accept(distinct.Right);
                case SqlIsNullExpression test:
                    Rebind = true;
                    Size += 256;
                    return Accept(test.Operand);
                case SqlInExpression { Values: { } values, Subquery: null } member:
                    Rebind = true;
                    Size += 256L * values.Count;
                    for (int i = 0; i < values.Count; i++) { if (!Accept(values[i])) { return false; } }
                    return Accept(member.Operand);
                case SqlLogicalExpression logical:
                    Size += 64L * logical.Operands.Count;
                    for (int i = 0; i < logical.Operands.Count; i++)
                    {
                        if (!Accept(logical.Operands[i])) { return false; }
                    }
                    return true;
                case SqlBinaryExpression binary:
                    Size += 512;
                    if (binary.Operator is SqlBinaryOperator.Add or SqlBinaryOperator.Subtract or SqlBinaryOperator.Multiply
                        or SqlBinaryOperator.Divide or SqlBinaryOperator.Modulo or SqlBinaryOperator.DoublePipe or SqlBinaryOperator.DoubleAmpersand
                        or SqlBinaryOperator.TextMatch or SqlBinaryOperator.QueryPhrase) { Rebind = true; }
                    else if (binary.Operator is not (SqlBinaryOperator.Equal or SqlBinaryOperator.NotEqual or SqlBinaryOperator.LessThan
                        or SqlBinaryOperator.GreaterThan or SqlBinaryOperator.LessOrEqual or SqlBinaryOperator.GreaterOrEqual)) { return false; }
                    return Accept(binary.Left) && Accept(binary.Right);
                case SqlUnaryExpression unary:
                    Rebind = true;
                    Size += 256;
                    return Accept(unary.Operand);
                case SqlFunctionCallExpression call when call.Filter is null && call.OrderBy.Count == 0:
                    Rebind = true;
                    Size += 512;
                    if (!_functions.Catalog.TryGetOverloads(call.FunctionName, out var overloads)) { return false; }
                    foreach (var function in overloads)
                    {
                        if (!SqlStandardLibrary.Contains(function)) { return false; }
                        if (function is SqlAggregateFunction) { continue; }
                        if (function.Volatility != SqlFunctionVolatility.Immutable || function is not SqlBuiltinScalarFunction)
                        { return false; }
                    }
                    for (int i = 0; i < call.Arguments.Count; i++)
                    {
                        if (call.Arguments[i] is not SqlStarExpression && !Accept(call.Arguments[i])) { return false; }
                    }
                    return true;
                default:
                    return false;
            }
        }
    }

    private sealed class DebugView
    {
        public DebugView(SqlPlanCache cache) { (Count, Weight) = (cache.Count, cache.Weight); }
        public int Count { get; }
        public int Weight { get; }
    }
}
