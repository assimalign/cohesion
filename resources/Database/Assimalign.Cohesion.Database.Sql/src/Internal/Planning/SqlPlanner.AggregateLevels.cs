using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.CompilerServices;

using Assimalign.Cohesion.Database.Sql.Language;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal sealed partial class SqlPlanner
{
    private void RejectOuterOnlyAggregates(SqlSelectExpression select)
    {
        foreach (var expression in SubquerySources(select))
        {
            if (expression is SqlFunctionCallExpression call && IsAggregate(call) &&
                AggregateLevel(call, new List<SqlSelectExpression?> { select }) is > 0 and var level)
            {
                var owner = OuterScope;
                for (int index = 1; index < level && owner is not null; index++) { owner = owner.Parent; }
                if (owner?.IsWindowFilter == true)
                { throw new SqlPlanningException("CS05073", ErrorMessages.FilterContainsAggregate, call.Location); }
                // parse_agg.c:646-690,1327-1334: a subquery aggregate whose arguments
                // belong to an outer recursive level is an aggregate of that level.
                if (_commonTableState?.HasRecursion == true)
                {
                    var recursive = owner?.Bindings?.Find(binding => binding.Source.Derived?.IsRecursiveReference == true)?.Source.Derived;
                    if (recursive is not null)
                    {
                        throw new SqlPlanningException("CS01061", string.Format(CultureInfo.CurrentCulture,
                            ErrorMessages.CteRecursiveAggregate, recursive.Name), call.Location);
                    }
                }
                throw new SqlUnsupportedQueryException(ErrorMessages.OuterOnlyAggregate, location: call.Location);
            }
        }
    }

    // PostgreSQL parse_agg.c:646-690,762,850: descend into query bodies, subtract
    // their depth, ignore their local variables, and take the lowest remaining level.
    // Inspect namespace names before grouped-row substitution or child planning:
    // arguments of an aggregate of a grouped level may read its ungrouped source
    // columns (parse_agg.c:1385-1405). This walk never plans a derived body or sublink.
    private int AggregateLevel(SqlFunctionCallExpression call, List<SqlSelectExpression?> scopes, SqlExpression? argument = null,
        Dictionary<SqlSelectExpression, HashSet<SqlRelationReference>>? prefixes = null)
    {
        int minimum = int.MaxValue;
        bool unresolved = false;
        if (argument is not null) { Visit(argument, 0); }
        else { foreach (var child in Children(call)) { Visit(child, 0); } }
        return unresolved ? -1 : minimum == int.MaxValue ? 0 : minimum;

        void Visit(SqlExpression expression, int depth)
        {
            RuntimeHelpers.EnsureSufficientExecutionStack();
            _cancellationToken.ThrowIfCancellationRequested();
            if (expression is SqlColumnReferenceExpression column)
            {
                int index = 0;
                foreach (var scope in scopes)
                {
                    var match = scope is null ? (Found: false, Stops: false) : AggregateNameMatch(scope, column, prefixes?.GetValueOrDefault(scope));
                    if (match.Stops)
                    {
                        if (match.Found) { Include(index - depth); }
                        else { unresolved = true; }
                        return;
                    }
                    index++;
                }
                for (var outer = OuterScope; outer is not null; outer = outer.Parent, index++)
                {
                    var lateral = outer as SqlLateralScope;
                    lateral?.CheckGroupAmbiguity(column);
                    lateral?.CheckQualifier(column);
                    try
                    {
                        int ordinal = outer.Local.ResolveLocalColumn(column);
                        lateral?.CheckAccess(ordinal, column);
                    }
                    catch (SqlPlanningException exception) when (exception.UnresolvedColumn is not null && !exception.HasLocalQualifier) { continue; }
                    Include(index - depth);
                    return;
                }
                unresolved = true; // Ordinary binding owns unknown/ambiguous-column diagnostics.
                return;
            }
            if (expression is SqlFunctionCallExpression nested && IsAggregate(nested))
            {
                int level = AggregateLevel(nested, scopes, prefixes: prefixes);
                if (level < 0) { unresolved = true; }
                else { Include(level - depth); }
                // Its level already summarizes every dependency in its arguments. Walking
                // them again here would double the work for every nested aggregate.
                return;
            }
            var query = expression switch
            {
                SqlSubqueryExpression scalar => scalar.Select,
                SqlExistsExpression exists => exists.Subquery,
                SqlInExpression member => member.Subquery,
                SqlQuantifiedComparisonExpression quantified => quantified.Subquery,
                _ => null,
            };
            if (query is not null) { VisitQuery(query, depth + 1); }
            foreach (var child in Children(expression)) { Visit(child, depth); }
        }

        void Include(int level)
        {
            if (level >= 0) { minimum = Math.Min(minimum, level); }
        }

        void VisitQuery(SqlQueryBodyExpression body, int depth)
        {
            RuntimeHelpers.EnsureSufficientExecutionStack();
            _cancellationToken.ThrowIfCancellationRequested();
            if (body is SqlSetOperationExpression set)
            {
                VisitQuery(set.Left, depth);
                VisitQuery(set.Right, depth);
                return;
            }
            var query = (SqlSelectExpression)body;
            scopes.Insert(0, query);
            try
            {
                foreach (var root in SubqueryRoots(query)) { Visit(root, depth); }
                foreach (var relation in QueryRelations(query))
                {
                    if (relation is not (SqlDerivedTableReference or SqlValuesReference or SqlTableFunctionReference)) { continue; }
                    // A derived query adds a level. Function arguments and VALUES cells
                    // belong to this level. In either case a lateral source sees only its
                    // preceding siblings, excluding its own output names.
                    bool lateral = IsLateralInput(relation);
                    scopes[0] = lateral ? query : null;
                    if (lateral)
                    {
                        var preceding = new HashSet<SqlRelationReference>();
                        foreach (var item in SourceRelations(query.From))
                        {
                            if (ReferenceEquals(item, relation)) { break; }
                            preceding.Add(item);
                        }
                        (prefixes ??= [])[query] = preceding;
                    }
                    try
                    {
                        if (relation is SqlDerivedTableReference derived) { VisitQuery(derived.Query, depth + 1); }
                        else if (relation is SqlTableFunctionReference function)
                        {
                            foreach (var input in function.Call.Arguments) { Visit(input, depth); }
                        }
                        else
                        {
                            foreach (var row in ((SqlValuesReference)relation).Rows)
                            {
                                foreach (var cell in row) { Visit(cell, depth); }
                            }
                        }
                    }
                    finally { if (lateral) { prefixes!.Remove(query); } }
                }
            }
            finally { scopes.RemoveAt(0); }
        }
    }

    private (bool Found, bool Stops) AggregateNameMatch(SqlSelectExpression select, SqlColumnReferenceExpression column,
        HashSet<SqlRelationReference>? prefix)
    {
        int matches = 0;
        bool qualifier = false;
        foreach (var item in select.From)
        {
            Match(item.Table, false);
            var leftNames = item.Joins.Exists(join => join.IsNatural) ? AggregateColumnNames(item.Table, select) : null;
            foreach (var join in item.Joins)
            {
                if (prefix is not null && !IsWithin(join.Table, prefix))
                {
                    Match(join.Table, false);
                    break;
                }
                if (leftNames is null)
                {
                    Match(join.Table, column.TableAlias is null && join.UsingColumns.ContainsName(column.ColumnName));
                    continue;
                }
                var rightNames = AggregateColumnNames(join.Table, select);
                var names = NaturalUsingNames(join, leftNames, rightNames);
                Match(join.Table, column.TableAlias is null && names.ContainsName(column.ColumnName));
                AddNames(leftNames, rightNames, except: names);
            }
        }
        return (matches == 1, matches > 0 || qualifier);

        void Match(SqlRelationReference relation, bool hidden)
        {
            if (relation is SqlJoinedTableReference group)
            {
                RuntimeHelpers.EnsureSufficientExecutionStack();
                Match(group.Item.Table, hidden);
                var leftNames = group.Item.Joins.Exists(join => join.IsNatural) ? AggregateColumnNames(group.Item.Table, select) : null;
                foreach (var join in group.Item.Joins)
                {
                    if (prefix is not null && !IsWithin(join.Table, prefix))
                    {
                        Match(join.Table, hidden);
                        break;
                    }
                    if (leftNames is null)
                    {
                        Match(join.Table, hidden || column.TableAlias is null && join.UsingColumns.ContainsName(column.ColumnName));
                        continue;
                    }
                    var rightNames = AggregateColumnNames(join.Table, select);
                    var names = NaturalUsingNames(join, leftNames, rightNames);
                    Match(join.Table, hidden || column.TableAlias is null && names.ContainsName(column.ColumnName));
                    AddNames(leftNames, rightNames, except: names);
                }
                return;
            }
            if (hidden || prefix is not null && !prefix.Contains(relation) || !SqlExpressionEvaluator.MatchesQualifier(relation, column)) { return; }
            qualifier |= column.TableAlias is not null;
            foreach (string name in AggregateColumnNames(relation, select))
            {
                if (string.Equals(name, column.ColumnName, StringComparison.OrdinalIgnoreCase)) { matches++; }
            }
        }
    }

    private List<string> AggregateColumnNames(SqlRelationReference reference, SqlSelectExpression owner)
    {
        RuntimeHelpers.EnsureSufficientExecutionStack();
        _cancellationToken.ThrowIfCancellationRequested();
        if (reference is SqlJoinedTableReference group)
        {
            var groupNames = AggregateColumnNames(group.Item.Table, owner);
            foreach (var join in group.Item.Joins)
            {
                if (!join.IsNatural)
                {
                    AddNames(groupNames, AggregateColumnNames(join.Table, owner), except: join.UsingColumns);
                    continue;
                }
                groupNames = NaturalOutputNames(join, groupNames, AggregateColumnNames(join.Table, owner));
            }
            return groupNames;
        }
        if (reference is SqlValuesReference or SqlTableFunctionReference)
        {
            // Resolving a lateral source here would bind its arguments before
            // its left input exists and cache that incomplete binding for the join.
            if (_queryScopes is { } state && state.Relations.TryGetValue((owner, reference), out var source))
            { return [.. source.Columns.MapToArray(column => column.Name)]; }
            return [.. reference is SqlValuesReference values
                ? ValuesColumnNames(values) : TableFunctionColumnNames((SqlTableFunctionReference)reference)];
        }
        if (reference is not SqlDerivedTableReference derived)
        {
            return [.. ResolveRelation(reference, owner).Columns.MapToArray(column => column.Name)];
        }
        if (derived.Columns.Count > 0)
        {
            CheckTargetList(0, derived.Columns.Count, derived.Query.Location);
            return [.. derived.Columns];
        }
        var body = derived.Query;
        while (body is SqlSetOperationExpression set) { body = set.Left; }
        var query = (SqlSelectExpression)body;
        CheckTargetList(0, query.Columns.Count, query.Location);
        var names = new List<string>();
        bool grouped = query.GroupBy.Count > 0 || query.Having is not null || ProjectsOrOrdersByAggregate(query);
        foreach (var projection in query.Columns)
        {
            if (projection.Expression is SqlStarExpression)
            {
                foreach (var item in query.From)
                {
                    if (!item.Joins.Exists(join => join.IsNatural))
                    {
                        Append(AggregateColumnNames(item.Table, query));
                        foreach (var join in item.Joins)
                        {
                            Append(AggregateColumnNames(join.Table, query), except: join.UsingColumns);
                        }
                        continue;
                    }
                    var visible = AggregateColumnNames(item.Table, query);
                    foreach (var join in item.Joins)
                    {
                        visible = NaturalOutputNames(join, visible, AggregateColumnNames(join.Table, query));
                    }
                    Append(visible);
                }
            }
            else if (projection.Expression is SqlQualifiedStarExpression star)
            {
                foreach (var relation in QueryRelations(query))
                {
                    if (SqlExpressionEvaluator.MatchesQualifier(relation, star.TableName, star.SchemaName)) { Append(AggregateColumnNames(relation, query)); }
                }
            }
            else
            {
                EnsureTargetCapacity(names, 1, projection.Expression.Location);
                names.Add(projection.Alias ?? (projection.Expression switch
                {
                    SqlColumnReferenceExpression column => column.ColumnName,
                    SqlFunctionCallExpression aggregate when grouped && IsAggregate(aggregate) => aggregate.FunctionName.ToLowerInvariant(),
                    _ => $"column{names.Count + 1}",
                }));
            }
        }
        return names;

        void Append(List<string> additional, IReadOnlyList<string>? except = null)
        {
            foreach (string name in additional)
            {
                if (except?.ContainsName(name) == true) { continue; }
                _cancellationToken.ThrowIfCancellationRequested();
                EnsureTargetCapacity(names, 1, query.Location);
                names.Add(name);
            }
        }
    }

    private static IEnumerable<string> ValuesColumnNames(SqlValuesReference values)
    {
        int width = values.Rows[0].Count;
        CheckTargetList(0, width, values.Rows[0][0].Location);
        for (int index = 0; index < width; index++)
        {
            yield return index < values.Columns.Count ? values.Columns[index]
                : "column" + (index + 1).ToString(CultureInfo.InvariantCulture);
        }
    }

    private IEnumerable<string> TableFunctionColumnNames(SqlTableFunctionReference function)
    {
        var call = function.Call;
        if (function.JsonTable is { } root) { return Output([.. JsonColumnNames(root)]); }
        if (function.Definitions.Count > 0)
        { return Output(function.Definitions.MapToArray(column => column.Name)); }
        if (call.Arguments.Count > 1 && call.FunctionName.Equals("UNNEST", StringComparison.OrdinalIgnoreCase))
        { return Output(call.Arguments.MapToArray(_ => "unnest")); }
        if (SqlTableFunctions.IsRegistered(call.FunctionName)) { return Output([]); }
        if (!_functions.Catalog.TryGetOverloads(call.FunctionName, out var overloads)) { return []; }

        // An overload may depend on the type of a preceding column. Reserve
        // possible local names until ordinary binding selects the actual result.
        var possible = new List<string>();
        var distinct = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var candidate in overloads)
        {
            if (candidate is not SqlExpressionFunction { ResultSet: { } result } || candidate.Parameters.Count != call.Arguments.Count) { continue; }
            foreach (string name in Output(result.Names)) { if (distinct.Add(name)) { possible.Add(name); } }
        }
        return possible;

        static IEnumerable<string> JsonColumnNames(SqlJsonTablePath level)
        {
            RuntimeHelpers.EnsureSufficientExecutionStack();
            foreach (var column in level.Columns) { yield return column.Name; }
            foreach (var child in level.Nested)
            { foreach (string name in JsonColumnNames(child)) { yield return name; } }
        }

        IEnumerable<string> Output(string[] declared)
        {
            int width = Math.Max(1, declared.Length);
            CheckTargetList(0, width + (function.WithOrdinality ? 1 : 0), call.Location);
            for (int index = 0; index < width; index++)
            {
                yield return index < function.Columns.Count ? function.Columns[index]
                    : declared.Length > 0 ? declared[index] : function.Alias ?? call.FunctionName;
            }
            if (function.WithOrdinality)
            { yield return function.Columns.Count > width ? function.Columns[width] : "ordinality"; }
        }
    }

    private static IReadOnlyList<string> NaturalUsingNames(SqlJoinClause join, List<string> left, List<string> right)
        => join.IsNatural ? left.FindAll(name => right.ContainsName(name)) : join.UsingColumns;

    // A NATURAL join names its merged columns first, then the rest of each side.
    private static List<string> NaturalOutputNames(SqlJoinClause join, List<string> left, List<string> right)
    {
        var merged = NaturalUsingNames(join, left, right);
        var names = new List<string>(merged);
        AddNames(names, left, except: merged);
        AddNames(names, right, except: merged);
        return names;
    }

    private static void AddNames(List<string> target, List<string> names, IReadOnlyList<string> except)
    {
        foreach (string name in names)
        {
            if (!except.ContainsName(name)) { target.Add(name); }
        }
    }

    private static IEnumerable<SqlRelationReference> QueryRelations(SqlSelectExpression select)
    {
        foreach (var item in select.From)
        {
            if (item.Table is SqlJoinedTableReference group)
            { foreach (var relation in SourceRelations([group.Item])) { yield return relation; } }
            else { yield return item.Table; }
            foreach (var join in item.Joins)
            {
                if (join.Table is SqlJoinedTableReference right)
                { foreach (var relation in SourceRelations([right.Item])) { yield return relation; } }
                else { yield return join.Table; }
            }
        }
    }
}
