using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

using Assimalign.Cohesion.Database.Sql.Catalog;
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
                ? function.Call.Arguments : ((SqlValuesReference)reference).Rows.SelectMany(row => row);
            var queries = BindSubqueries(roots.SelectMany(WalkSubqueries), deferValues: true);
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
            var derived = new SqlDerivedRelation(reference.Alias ?? plan.Name ?? "*VALUES*", plan, plan.Columns, dependencies.Count != 0);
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
                    else if (!Equals(facets, info)) { facets = null; }
                    if (!string.Equals(domain, name, StringComparison.OrdinalIgnoreCase)) { domain = null; facets = null; }
                }
            }
            if (type == DatabaseType.Null) { type = DatabaseType.String; }
            SqlCollationCandidate collation = default;
            for (int i = 0; i < rows.Length; i++)
            {
                rows[i][column] = evaluator.BindRowValue(source.Rows[i][column], type, out var candidate);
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
        if (SqlTableFunctions.TryBind(source.Call, evaluator, out var builtin))
        {
            if (source.Definitions.Count > 0)
            { throw new SqlPlanningException("CS01093", ErrorMessages.TableFunctionDefinitionList, source.Call.Location); }
            var result = new SqlCatalogColumn(source.Alias ?? name.ToLowerInvariant(), new DatabaseTypeInfo(builtin.Type), false);
            return new SqlRowScanPlan(name, Output([result]), [builtin.Arguments], queries, source.WithOrdinality)
            { Builtin = builtin, Strict = true };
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

    private static void RenameColumns(SqlCatalogColumn[] columns, IReadOnlyList<string> names, string relation)
    {
        if (names.Count > columns.Length)
        { throw new SqlPlanningException("CS05013", string.Format(CultureInfo.CurrentCulture, ErrorMessages.DerivedColumnCount, relation, columns.Length, names.Count)); }
        for (int i = 0; i < names.Count; i++)
        {
            if (string.IsNullOrWhiteSpace(names[i])) { throw new SqlPlanningException("CS05013", ErrorMessages.DerivedColumnName); }
            var column = columns[i];
            columns[i] = new SqlCatalogColumn(names[i], column.Type, column.IsNullable, collation: column.Collation, domainName: column.DomainName);
        }
    }
}
