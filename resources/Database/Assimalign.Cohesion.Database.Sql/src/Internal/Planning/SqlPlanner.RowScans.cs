using System;
using System.Collections.Generic;
using System.Globalization;

using Assimalign.Cohesion.Database.Sql.Language;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal sealed partial class SqlPlanner
{
    private SqlRelationSource BindRowScan(SqlRelationReference reference, SqlSelectExpression? owner, SqlLateralScope? lateral)
    {
        var parent = OuterScope;
        var parentDependencies = OuterDependencies;
        var dependencies = new HashSet<int>();
        OuterDependencies = dependencies;
        OuterScope = lateral ?? parent;
        try
        {
            var evaluator = new SqlExpressionEvaluator([], _parameters, defaultCollation: _catalog.DefaultCollation,
                subquerySlots: _subquerySlots, functions: _functions, cancellationToken: _cancellationToken,
                outerScope: OuterScope, outerDependencies: dependencies, foldConstants: FoldQueryConstants);
            var roots = reference is SqlTableFunctionReference function
                ? function.Call.Arguments : CellsOf(((SqlValuesReference)reference).Rows);
            int reads = RecursiveReads;
            var queries = BindSubqueries(WalkSubqueries(roots), deferValues: true);
            foreach (var root in roots)
            {
                _cancellationToken.ThrowIfCancellationRequested();
                if (ContainsStar(root)) { throw new SqlPlanningException("CS05013", ErrorMessages.RowSourceStar, root.Location); }
                if (ContainsAggregate(root))
                { throw new SqlPlanningException("CS05017", ErrorMessages.RowSourceAggregate, root.Location); }
                ValidateExpression(root, evaluator, _subqueryTypes);
                if (ViewDefinitionBinding is not null) { CaptureViewExpression(root, [], null, null, evaluator); }
            }
            var plan = reference is SqlValuesReference values
                ? BindValuesScan(values, evaluator, queries) : BindFunctionScan((SqlTableFunctionReference)reference, evaluator, queries);
            var derived = new SqlDerivedRelation(reference.Alias ?? plan.Name ?? "*VALUES*", plan, plan.Columns, dependencies.Count != 0)
            { ReadsRecursiveQuery = RecursiveReads != reads };
            if (lateral is not null && dependencies.Remove(lateral.Id)) { derived = lateral.Bind(derived); }
            parentDependencies?.UnionWith(dependencies);
            return new SqlRelationSource(derived);
        }
        catch (SqlPlanningException failure) when (reference is SqlValuesReference { IsLateral: false } &&
            !failure.HasLocalQualifier && (failure.UnresolvedColumn is not null || failure.UnresolvedStar is not null))
        {
            CheckMissingLateral(failure, owner, reference, parentDependencies);
            throw;
        }
        finally
        {
            OuterScope = parent;
            OuterDependencies = parentDependencies;
        }
    }

    private SqlRowScanPlan BindValuesScan(SqlValuesReference source, SqlExpressionEvaluator evaluator,
        IReadOnlyList<SqlSubqueryBinding> queries)
    {
        int width = source.Rows[0].Count;
        CheckTargetList(0, width, source.Rows[0][0].Location);
        var rows = new SqlBoundExpression[source.Rows.Count][];
        for (int i = 0; i < rows.Length; i++) { rows[i] = new SqlBoundExpression[width]; }
        var columns = new SqlCatalogColumn[width];
        for (int column = 0; column < width; column++)
        {
            var type = DatabaseType.Null;
            DatabaseTypeInfo? facets = null;
            SqlEnumDefinition? enumType = null;
            string? domain = null;
            for (int i = 0; i < rows.Length; i++)
            {
                var cell = source.Rows[i][column];
                type = evaluator.CombineRowType(type, cell);
                var info = evaluator.OutputTypeInfo(cell);
                var name = evaluator.OutputDomainName(cell);
                if (name is not null && _functions.Types.HasEnums) { enumType ??= _functions.Types.Find(name)?.Enum; }
                if (i == 0) { facets = info; domain = name; }
                else
                {
                    if (type == DatabaseType.Array)
                    {
                        if (info?.ElementType is not null && facets?.ElementType is not null &&
                            info.ElementType.Type != facets.ElementType.Type) { throw SqlArray.Invalid(); }
                        if (facets?.ElementType is null) { facets = info; }
                    }
                    else if (!SqlExpressionEvaluator.SameOutputTypeInfo(facets, info)) { facets = null; }
                    if (!string.Equals(domain, name, StringComparison.OrdinalIgnoreCase)) { domain = null; facets = null; }
                }
            }
            if (type == DatabaseType.Null) { type = DatabaseType.String; }
            // A CASE or COALESCE can lose its modifiers and still have a known element.
            if (type == DatabaseType.Array && facets?.ElementType is null)
            {
                foreach (var row in source.Rows)
                {
                    if (evaluator.ElementOf(row[column]) is not { } element) { continue; }
                    facets = new DatabaseTypeInfo(type, elementType: element);
                    break;
                }
                if (facets?.ElementType is null) { throw SqlArray.Invalid(); }
            }
            SqlCollationCandidate collation = default;
            for (int i = 0; i < rows.Length; i++)
            {
                rows[i][column] = evaluator.BindRowValue(source.Rows[i][column], type, out var candidate, facets?.ElementType);
                if (enumType is not null)
                {
                    rows[i][column] = evaluator.BindEnum(source.Rows[i][column], rows[i][column], enumType);
                    domain ??= enumType.Name;
                }
                if ((facets?.ElementType?.Type ?? type) is DatabaseType.Character or DatabaseType.String) { collation = SqlCollationCandidate.Fold(collation, candidate); }
            }
            columns[column] = new SqlCatalogColumn("column" + (column + 1).ToString(CultureInfo.InvariantCulture),
                facets?.Type == type ? facets : new DatabaseTypeInfo(type),
                collation: collation.Priority >= 2 ? collation.Collation : null, domainName: domain);
        }
        RenameColumns(columns, source.Columns, source.Alias ?? "*VALUES*");
        return new SqlRowScanPlan(null, columns, rows, queries, false);
    }

    private SqlRowScanPlan BindFunctionScan(SqlTableFunctionReference source, SqlExpressionEvaluator evaluator,
        IReadOnlyList<SqlSubqueryBinding> queries)
    {
        string name = source.Call.FunctionName;
        if (source.JsonTable is { } root)
        {
            var outputs = new List<SqlCatalogColumn>();
            var table = BindJsonTable(root, evaluator, outputs, nested: false);
            // JsonTableInitOpaque evaluates PASSING before the document expression.
            var inputs = new SqlBoundExpression[table.Query.Passing.Length + 1];
            for (int i = 0; i < inputs.Length - 1; i++) { inputs[i] = table.Query.Passing[i].Value; }
            inputs[^1] = table.Query.Context;
            return new SqlRowScanPlan(name, Output(outputs.ToArray()), [inputs], queries, false)
            { JsonTable = table, ContainsJsonPath = true };
        }
        if (SqlTableFunctions.TryBind(source.Call, evaluator, out var builtin))
        {
            if (source.Definitions.Count > 0)
            { throw new SqlPlanningException("CS01093", ErrorMessages.TableFunctionDefinitionList, source.Call.Location); }
            int width = builtin.Outputs.Length;
            var results = new SqlCatalogColumn[width];
            for (int i = 0; i < width; i++)
            {
                string column = width == 1 && source.Alias is not null ? source.Alias : name.ToLowerInvariant();
                var output = builtin.Outputs[i];
                results[i] = new SqlCatalogColumn(column, output.Type, output.IsNullable, collation: output.Collation);
            }
            return new SqlRowScanPlan(name, Output(results), [builtin.Arguments], queries, source.WithOrdinality)
            { Builtin = builtin, Strict = width == 1, ExactRows = evaluator.CountRows(builtin, isStrict: width == 1) };
        }

        var (body, columns, arguments, function, conversions) = BindTableFunction(source, evaluator);
        return new SqlRowScanPlan(name, Output(columns), [arguments], queries, source.WithOrdinality)
        {
            Body = body,
            Conversions = conversions,
            Strict = function.NullBehavior == SqlNullBehavior.ReturnsNullOnNullInput,
        };

        SqlCatalogColumn[] Output(SqlCatalogColumn[] declared)
        {
            if (source.WithOrdinality)
            {
                Array.Resize(ref declared, declared.Length + 1);
                declared[^1] = new SqlCatalogColumn("ordinality", new DatabaseTypeInfo(DatabaseType.Int64), false);
            }
            CheckTargetList(0, declared.Length, source.Call.Location);
            RenameColumns(declared, source.Columns, source.Alias ?? name);
            return declared;
        }
    }

    private SqlJsonTableScan BindJsonTable(SqlJsonTablePath path, SqlExpressionEvaluator evaluator,
        List<SqlCatalogColumn> outputs, bool nested)
    {
        System.Runtime.CompilerServices.RuntimeHelpers.EnsureSufficientExecutionStack();
        int offset = outputs.Count;
        CheckTargetList(offset, path.Columns.Count, path.Query.Location);
        var query = (SqlBoundJsonFunction)evaluator.Bind(path.Query);
        var columns = new SqlBoundJsonFunction?[path.Columns.Count];
        for (int i = 0; i < columns.Length; i++)
        {
            _cancellationToken.ThrowIfCancellationRequested();
            var (name, expression) = path.Columns[i];
            if (expression is null)
            {
                outputs.Add(new SqlCatalogColumn(name, new DatabaseTypeInfo(DatabaseType.Int32), nested));
                continue;
            }
            var column = (SqlBoundJsonFunction)evaluator.Bind(expression);
            columns[i] = column;
            var type = column.Conversion.Target;
            if (expression.Kind == SqlJsonFunctionKind.Value && type.Storage.Type is not (DatabaseType.Json or DatabaseType.JsonBinary) &&
                (expression.OnEmpty is SqlJsonBehavior.EmptyArray or SqlJsonBehavior.EmptyObject ||
                 expression.OnError is SqlJsonBehavior.EmptyArray or SqlJsonBehavior.EmptyObject))
            { throw new SqlPlanningException("CS01069", ErrorMessages.JsonFunctionSignature, expression.Location); }
            outputs.Add(new SqlCatalogColumn(name, type.Storage,
                collation: type.Storage.Type is DatabaseType.String or DatabaseType.Character ? _catalog.DefaultCollation : null,
                domainName: type.IsDomain ? type.Name : null) { Spatial = type.Spatial });
        }
        var children = new SqlJsonTableScan[path.Nested.Count];
        int depth = 1;
        for (int i = 0; i < children.Length; i++)
        {
            children[i] = BindJsonTable(path.Nested[i], evaluator, outputs, nested: true);
            depth = Math.Max(depth, children[i].Depth + 1);
        }
        return new SqlJsonTableScan(query, offset, columns, children, depth);
    }

    private static void RenameColumns(SqlCatalogColumn[] columns, IReadOnlyList<string> names, string relation)
    {
        if (names.Count > columns.Length)
        { throw new SqlPlanningException("CS05013", string.Format(CultureInfo.CurrentCulture, ErrorMessages.DerivedColumnCount, relation, columns.Length, names.Count)); }
        for (int i = 0; i < names.Count; i++)
        {
            if (string.IsNullOrWhiteSpace(names[i])) { throw new SqlPlanningException("CS05013", ErrorMessages.DerivedColumnName); }
            var column = columns[i];
            columns[i] = new SqlCatalogColumn(names[i], column.Type, column.IsNullable, collation: column.Collation, domainName: column.DomainName)
                { Spatial = column.Spatial };
        }
    }
}
