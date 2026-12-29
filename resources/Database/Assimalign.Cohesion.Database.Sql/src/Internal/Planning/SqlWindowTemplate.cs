using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

using Assimalign.Cohesion.Database.Sql.Language;

namespace Assimalign.Cohesion.Database.Sql.Internal;

/// <summary>
/// Registration dependencies of a single-table window binding. An ordinary hit
/// compares the environment by identity. Only a publication needs to compare
/// overload sets and follow the signatures pinned in stored definitions.
/// </summary>
internal sealed record SqlWindowTemplate(SqlRelationSource Source, IReadOnlyList<SqlCatalogIndex> Indexes,
    HashSet<string> Names, HashSet<string> Domains)
{
    private SqlCatalogTable Table => Source.Table!;

    // Keep the definition binder's existing lookup tables with their unclocked
    // environment. A clock, a session and the hot cache key need no extra fields.
    private sealed record Definitions(Dictionary<string, SqlCatalogFunction> Functions, Dictionary<string, SqlCatalogDomain> Domains);
    private static readonly ConditionalWeakTable<SqlFunctionEnvironment, Definitions> _definitions = new();

    internal static void Register(SqlFunctionEnvironment functions, Dictionary<string, SqlCatalogFunction> bodies,
        Dictionary<string, SqlCatalogDomain> domains)
        => _definitions.Add(functions, new(bodies, domains));

    internal static SqlWindowTemplate? Create(SqlSelectExpression select,
        SqlRelationSource source, SqlCatalog catalog, SqlFunctionEnvironment functions, out bool specialize, out long size)
    {
        var table = source.Table!;
        specialize = false;
        size = 0;
        var indexes = catalog.GetPlanningIndexes(table.ObjectId);
        long weight = 2048L + 4L * select.Text!.Length + 256L * table.Columns.Count + 512L * indexes.Count;
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var domains = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        bool rebind = false;
        for (int i = 0; i < select.Columns.Count; i++)
        { if (!Accept(select.Columns[i].Expression)) { return null; } }
        for (int i = 0; i < select.OrderBy.Count; i++)
        { if (!Accept(select.OrderBy[i].Expression)) { return null; } }
        if (!Accept(select.Where) || !Accept(select.Limit) || !Accept(select.Offset)) { return null; }
        specialize = rebind;
        size = weight;
        return new(source, indexes, names, domains);

        bool Accept(SqlExpression? expression)
        {
            if (expression is null) { return true; }
            if (!RuntimeHelpers.TryEnsureSufficientExecutionStack()) { return false; }
            weight += 512;
            switch (expression)
            {
                case SqlColumnReferenceExpression or SqlLiteralExpression or SqlStarExpression:
                    return true;
                case SqlWindowExpression window:
                    names.Add(window.Function.FunctionName);
                    rebind |= !SqlPlanner.IsWindowFunction(window.Function.FunctionName);
                    break;
                case SqlFunctionCallExpression call:
                    rebind = true;
                    names.Add(call.FunctionName);
                    break;
                case SqlCastExpression cast:
                    rebind = true;
                    if (functions.Types.Resolve(cast.TargetType, out _) is not { } type) { return false; }
                    if (type.IsDomain) { domains.Add(SqlDefinitionBinder.DomainKey(type.Name)); }
                    break;
                case SqlBinaryExpression binary when binary.Operator is SqlBinaryOperator.Add or SqlBinaryOperator.Subtract
                    or SqlBinaryOperator.Multiply or SqlBinaryOperator.Divide or SqlBinaryOperator.Modulo or SqlBinaryOperator.Equal
                    or SqlBinaryOperator.NotEqual or SqlBinaryOperator.LessThan or SqlBinaryOperator.GreaterThan
                    or SqlBinaryOperator.LessOrEqual or SqlBinaryOperator.GreaterOrEqual:
                case SqlLogicalExpression or SqlIsNullExpression:
                    break;
                default:
                    return false;
            }
            foreach (var child in SqlPlanner.Children(expression))
            { if (!Accept(child)) { return false; } }
            return true;
        }
    }

    internal bool Matches(SqlCatalog catalog, SqlFunctionEnvironment previous, SqlFunctionEnvironment current)
    {
        if (!catalog.TryGetTable(Table.Schema, Table.Name, out var table) || !ReferenceEquals(Table, table) ||
            !ReferenceEquals(Indexes, catalog.GetPlanningIndexes(Table.ObjectId))) { return false; }
        if (ReferenceEquals(previous, current)) { return true; }
        _definitions.TryGetValue(previous, out var before);
        _definitions.TryGetValue(current, out var after);
        HashSet<string>? visited = null;
        foreach (string name in Names)
        {
            previous.Catalog.TryGetOverloads(name, out var oldSet);
            current.Catalog.TryGetOverloads(name, out var newSet);
            if (ReferenceEquals(oldSet, newSet)) { continue; }
            if (oldSet is null || newSet is null || oldSet.Length != newSet.Length) { return false; }
            for (int i = 0; i < oldSet.Length; i++)
            {
                if (ReferenceEquals(oldSet[i], newSet[i])) { continue; }
                if (oldSet[i] is not SqlExpressionFunction || newSet[i] is not SqlExpressionFunction ||
                    !SameDefinition(SqlDefinitionBinder.Key(oldSet[i]))) { return false; }
            }
        }
        foreach (string domain in Domains) { if (!SameDefinition(domain)) { return false; } }
        return true;

        bool SameDefinition(string key)
        {
            if (!(visited ??= new(StringComparer.OrdinalIgnoreCase)).Add(key)) { return true; }
            if (!RuntimeHelpers.TryEnsureSufficientExecutionStack()) { return false; }
            if (key.StartsWith("D:", StringComparison.Ordinal))
            {
                var oldDomain = before?.Domains.GetValueOrDefault(key);
                if (!ReferenceEquals(oldDomain, after?.Domains.GetValueOrDefault(key))) { return false; }
                return oldDomain is null || SameDependencies(oldDomain.CheckFunctionCalls) && SameDependencies(oldDomain.Dependencies);
            }
            if (!key.StartsWith("F:", StringComparison.Ordinal)) { return false; }
            var oldBody = before?.Functions.GetValueOrDefault(key);
            if (!ReferenceEquals(oldBody, after?.Functions.GetValueOrDefault(key))) { return false; }
            return oldBody is null || SameDependencies(oldBody.BodyFunctionCalls) && SameDependencies(oldBody.Dependencies);
        }

        bool SameDependencies(IReadOnlyList<string> dependencies)
        {
            for (int i = 0; i < dependencies.Count; i++)
            { if (!SameDefinition(dependencies[i])) { return false; } }
            return true;
        }
    }
}
