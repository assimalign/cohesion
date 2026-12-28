using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading;

using Assimalign.Cohesion.Database.Sql.Language;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Internal;

// The tree and its overload pins survive between statements. Physical table and view
// versions belong to the calling statement, including after TRUNCATE or a view replacement.
internal sealed record SqlFunctionQuery(SqlSubqueryExpression Body, SqlTableReference Parameters,
    IReadOnlyList<string> Names, SqlType[] Types, IReadOnlyDictionary<SqlFunctionCallExpression, string> Pins,
    SqlFunctionNesting ViewNesting)
{
    internal HashSet<string>? Tables { get; init; }
    internal SqlStatementUsage StatementUsage { get; init; }
    internal SqlBoundCast? ArrayResult { get; init; }
}

internal sealed partial class SqlPlanner
{
    internal static (string Body, IReadOnlyList<string> Calls, HashSet<string> Dependencies) DeclareFunctionQuery(
        SqlCatalog catalog, SqlFunctionEnvironment environment, string name, SqlCatalogColumn[] columns,
        SqlSubqueryExpression body, SqlFunctionVolatility volatility, CancellationToken token, bool returnsSet)
    {
        // Parse the canonical query first so source offsets address the rendered text.
        string text = SqlExpressionRenderer.Render(body.Select);
        var query = SqlPersistedExpression.LoadQuery(text, name, declaring: true);
        if (!SqlPersistedExpression.SameQuery(body.Select, query)) { throw ViewError(ErrorMessages.ViewRoundTrip); }
        if (SqlViewQuery.Nodes(query).Any(node => node is SqlParameterExpression))
        { throw SqlDefinitionBinder.Refuse(ErrorMessages.ViewParameters, body.Location); }

        var parameters = ParameterRelation(name);
        var binding = new ViewBinding();
        var planner = new SqlPlanner(catalog, null, environment.WithViewCalls(binding.Calls), token);
        try { planner.BindQueryBody(body, query, parameters, columns, binding, returnsSet); }
        catch (DatabaseException failure) when (failure.Diagnostics is [{ Start: not null }, ..])
        {
            // Keep the rendered query for edits and locate a refusal in the authored body.
            var authored = new ViewBinding();
            planner = new SqlPlanner(catalog, null, environment.WithViewCalls(authored.Calls), token);
            planner.BindQueryBody(body, body.Select, parameters, columns, authored, returnsSet);
            throw SqlExecutionException.FromPersisted(failure);
        }
        var expanded = new StringBuilder(text);
        foreach (var edit in binding.Edits.OrderByDescending(pair => pair.Key))
        { expanded.Remove(edit.Key, edit.Value.Length).Insert(edit.Key, edit.Value.Text); }
        var frozen = SqlPersistedExpression.LoadQuery(expanded.ToString(), name, declaring: true);
        var final = new ViewBinding();
        planner = new SqlPlanner(catalog, null, environment.WithViewCalls(final.Calls), token);
        planner.BindQueryBody(body, frozen, parameters, columns, final, returnsSet);
        var calls = FunctionNodes(frozen).Select(call => final.Calls.TryGetValue(call, out var key) ? key :
            throw SqlDefinitionBinder.Refuse(string.Format(CultureInfo.CurrentCulture, ErrorMessages.FunctionQueryContract, name), call.Location)).ToArray();
        ValidateQueryVolatility(name, environment, volatility, calls, final.Dependencies, catalog.Views,
            readsRelation: !returnsSet || ReadsCatalogRelation(final));
        var dependencies = final.Dependencies.Where(key => !key.StartsWith("C:", StringComparison.Ordinal))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        dependencies.UnionWith(calls);
        foreach (var table in catalog.Tables)
        {
            if (!final.Tables.Contains(table.ObjectId)) { continue; }
            dependencies.Add(SqlObjectIdentity.Table(table.Schema, table.Name));
            foreach (var column in table.Columns)
            {
                if (final.Dependencies.Contains(SqlObjectIdentity.Column(table.ObjectId, column.Name)))
                { dependencies.Add(SqlObjectIdentity.FunctionColumn(table.Schema, table.Name, column.Name)); }
            }
        }
        string canonical = "(" + SqlExpressionRenderer.Render(frozen) + ")";
        if (SqlPersistedExpression.Load(canonical, name) is not SqlSubqueryExpression scalar ||
            !SqlPersistedExpression.SameQuery(frozen, scalar.Select)) { throw ViewError(ErrorMessages.ViewRoundTrip); }
        return (canonical, calls, dependencies);
    }

    internal static IEnumerable<SqlFunctionCallExpression> FunctionNodes(SqlQueryBodyExpression query)
        => SqlViewQuery.Nodes(query).OfType<SqlFunctionCallExpression>()
            .Where(call => !SqlStandardLibrary.IsEvaluatorForm(call.FunctionName) && !IsGrouping(call));

    private static bool ReadsCatalogRelation(ViewBinding binding)
        => binding.Tables.Count != 0 || binding.SystemRelations.Count != 0 ||
            binding.Dependencies.Any(key => key.StartsWith("V:", StringComparison.Ordinal));

    // Use a qualified parameter scope so later ADD COLUMN cannot capture a parameter.
    // The synthetic relation only supplies a qualifier. It is never a catalog lookup.
    private static SqlTableReference ParameterRelation(string name)
        => (SqlTableReference)((SqlSelectExpression)SqlPersistedExpression.LoadQuery(
            "SELECT * FROM " + SqlObjectIdentity.Quote(name), name)).From[0].Table;

    internal static SqlFunctionQuery BindFunctionQuery(SqlCatalog catalog, SqlFunctionEnvironment environment,
        SqlCatalogFunction function, SqlType[] types, SqlSubqueryExpression body, CancellationToken token,
        SqlFunctionResultSet? resultSet, SqlCatalogSnapshot? snapshot = null)
    {
        var nodes = FunctionNodes(body.Select).ToArray();
        if (nodes.Length != function.BodyFunctionCalls.Count)
        { throw SqlDefinitionBinder.Refuse(ErrorMessages.DefinitionBinderPinCallsSqlPlanning, body.Location); }
        var pins = nodes.Select((call, i) => (call, key: function.BodyFunctionCalls[i])).ToDictionary(pair => pair.call, pair => pair.key);
        var query = new SqlFunctionQuery(body, ParameterRelation(function.Name), function.ParameterNames, types, pins, default);
        var binding = new ViewBinding();
        var image = new ViewImage(snapshot ?? catalog.CaptureSnapshot(), new SqlBindingEntry<SqlFunctionEnvironment>(environment));
        using var nesting = new SqlFunctionNesting.PlanningScope(SqlQueryParserOptions.MaximumExpressionNestingLimit);
        using var dependencies = new SqlStatementBinding(environment, collectTables: true);
        var plan = PlanFunctionQuery(catalog, image, query, catalog.DefaultCollation, binding, token, resultSet is not null);
        SqlBoundCast? arrayResult = null;
        if (resultSet is { IsRecord: false })
        {
            resultSet.BindOutputs(function.Name, QueryOutput(plan.Query).Projections, environment, catalog.DefaultCollation,
                body.Location, recordList: false);
        }
        else if (resultSet is null)
        {
            var target = SqlDefinitionBinder.ResolveType(function.ReturnType, environment, body.Location);
            arrayResult = SqlDefinitionBinder.BindArrayResult(function.Name, target, plan.Type,
                plan.UseSite.TypeInfo?.ElementType?.Type, null, environment, catalog.DefaultCollation, body.Location);
        }
        ValidateQueryVolatility(function.Name, environment, SqlDefinitionBinder.Volatility(function.Volatility),
            function.BodyFunctionCalls, binding.Dependencies, image.Snapshot.Views,
            readsRelation: resultSet is null || ReadsCatalogRelation(binding));
        // A scalar query is re-planned against the caller's relation image.
        // Its pinned functions survive, but a referenced view can be replaced.
        var usage = dependencies.Usage;
        if ((usage & SqlStatementUsage.View) != 0) { usage |= SqlStatementUsage.WholeCatalog; }
        return query with { ViewNesting = nesting.Measured, ArrayResult = arrayResult, StatementUsage = usage, Tables = dependencies.Tables };
    }

    internal static void ValidateViewReplacement(SqlCatalog catalog, SqlCatalogView proposed, SqlFunctionEnvironment environment)
    {
        string key = SqlObjectIdentity.View(proposed.Schema, proposed.Name);
        var views = catalog.Views.Select(view => SqlObjectIdentity.View(view.Schema, view.Name)
            .Equals(key, StringComparison.OrdinalIgnoreCase) ? proposed : view).ToArray();
        foreach (var function in catalog.Functions)
        {
            if (function.Volatility != "STABLE") { continue; }
            ValidateQueryVolatility(function.Name, environment, SqlFunctionVolatility.Stable, [],
                function.Dependencies, views, key);
        }
    }

    private static void ValidateQueryVolatility(string name, SqlFunctionEnvironment environment,
        SqlFunctionVolatility volatility, IReadOnlyList<string> calls, IEnumerable<string> dependencies,
        IReadOnlyList<SqlCatalogView> views, string? changedView = null, bool readsRelation = true)
    {
        if (readsRelation && volatility == SqlFunctionVolatility.Immutable)
        { throw new SqlPlanningException("CS03307", string.Format(CultureInfo.CurrentCulture, ErrorMessages.FunctionReadsRelation, name)); }
        if (UnavailableQueryCall(environment, volatility, calls, dependencies, views, changedView) is { } identity)
        { throw SqlDefinitionBinder.Refuse(string.Format(CultureInfo.CurrentCulture, ErrorMessages.BinderDependenciesSqlPlanning, identity, volatility)); }
    }

    internal static string? UnavailableQueryCall(SqlFunctionEnvironment environment, SqlFunctionVolatility volatility,
        IReadOnlyList<string> calls, IEnumerable<string> dependencies, IReadOnlyList<SqlCatalogView> views, string? changedView = null)
    {
        // A view can conceal a weaker call several levels below the SELECT.
        var reachable = new HashSet<string>(dependencies, StringComparer.OrdinalIgnoreCase);
        var targets = new HashSet<string>(calls, StringComparer.OrdinalIgnoreCase);
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        bool added;
        do
        {
            added = false;
            foreach (var view in views)
            {
                string key = SqlObjectIdentity.View(view.Schema, view.Name);
                if (!reachable.Contains(key) || !visited.Add(key)) { continue; }
                targets.UnionWith(view.FunctionCalls);
                reachable.UnionWith(view.Dependencies);
                added = true;
            }
        } while (added);
        if (changedView is not null && !visited.Contains(changedView)) { return null; }

        // Aggregates always carry Volatile to prevent scalar folding. The built-in
        // aggregates are deterministic over the rows of this statement's snapshot.
        foreach (var identity in targets)
        {
            var callee = environment.Catalog.FirstOrDefault(function => SqlDefinitionBinder.Key(function).Equals(identity, StringComparison.OrdinalIgnoreCase));
            if (callee is null or SqlExpressionFunction { Unresolved: not null } || callee.Volatility < volatility &&
                !(callee is SqlAggregateFunction && SqlStandardLibrary.Contains(callee)))
            { return identity; }
        }
        return null;
    }

    internal static SqlSubqueryBinding PlanFunctionQuery(SqlCatalog catalog, ViewImage image, SqlFunctionQuery query,
        Collation collation, ViewBinding binding, CancellationToken token, bool returnsSet = false)
    {
        var columns = query.Names.Select((name, i) => new SqlCatalogColumn(name, query.Types[i].Storage,
            collation: (query.Types[i].Storage.ElementType ?? query.Types[i].Storage).Type is DatabaseType.String or DatabaseType.Character ? collation : null,
            domainName: query.Types[i].IsDomain ? query.Types[i].Name : null) { Spatial = query.Types[i].Spatial }).ToArray();
        var planner = new SqlPlanner(catalog, null, image.Functions.Get(token).WithViewCalls(query.Pins), token);
        planner.ViewImageState = image;
        return planner.BindQueryBody(query.Body, query.Body.Select, query.Parameters, columns, binding, returnsSet);
    }

    private SqlSubqueryBinding BindQueryBody(SqlSubqueryExpression body, SqlQueryBodyExpression query,
        SqlTableReference parameters, SqlCatalogColumn[] columns, ViewBinding binding, bool returnsSet)
    {
        ViewImageState ??= new ViewImage(_catalog.CaptureSnapshot(), new SqlBindingEntry<SqlFunctionEnvironment>(_functions));
        binding.Parameters = parameters;
        ViewDefinitionBinding = binding;
        var local = new SqlExpressionEvaluator(columns, null, defaultCollation: _catalog.DefaultCollation, functions: _functions,
            cancellationToken: _cancellationToken, bindingContext: SqlBindingContext.Function, foldConstants: false, relation: parameters);
        var scope = new SqlCorrelationScope(NextCorrelationScope(), local, null);
        var queries = new List<SqlSubqueryBinding>();
        ValidateFunctionCalls(query, allowNextValue: false);
        BindSubquery(body, query, returnsSet ? SqlSubqueryKind.Table : SqlSubqueryKind.Scalar, false,
            queries, null, null, ref scope, false);
        return queries[0];
    }

    internal void ValidateDependentViews(HashSet<string> changed)
    {
        ViewImageState = new ViewImage(_catalog.CaptureSnapshot(), new SqlBindingEntry<SqlFunctionEnvironment>(_functions));
        foreach (var view in _catalog.Views)
        {
            if (changed.Contains(SqlObjectIdentity.View(view.Schema, view.Name))) { BindCatalogView(view); }
        }
    }
}
