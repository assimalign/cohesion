using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

using Assimalign.Cohesion.Database.Sql.Catalog;
using Assimalign.Cohesion.Database.Sql.Language;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal sealed partial class SqlPlanner
{
    // Index selection uses the ordinary path for a wholly independent LATERAL body.
    private bool HasOuterAccessScope
    {
        get
        {
            for (var scope = OuterScope; scope is not null; scope = scope.Parent)
            { if (scope is not SqlLateralScope || OuterDependencies?.Contains(scope.Id) == true) { return true; } }
            return false;
        }
    }

    private bool IsLateralScope(int id)
    {
        for (var scope = OuterScope; scope is not null; scope = scope.Parent)
        { if (scope.Id == id) { return scope is SqlLateralScope; } }
        return false;
    }

    private IReadOnlyList<int> QualifiedStarColumns(SqlExpressionEvaluator local, SqlQualifiedStarExpression star,
        out SqlLateralScope? sibling)
    {
        sibling = null;
        var candidate = OuterScope;
        while (candidate is not null && candidate is not SqlLateralScope) { candidate = candidate.Parent; }
        if (candidate is null) { return local.QualifiedStarOrdinals(star); }

        var columns = local.QualifiedStarOrdinals(star, allowMissing: true);
        if (columns.Count > 0) { return columns; }
        for (var scope = OuterScope; scope is not null; scope = scope.Parent)
        {
            columns = scope.Local.QualifiedStarOrdinals(star, allowMissing: true);
            if (columns.Count == 0) { continue; }
            if (scope is not SqlLateralScope lateral) { break; }
            lateral.CheckGroupAmbiguity(star);
            sibling = lateral;
            foreach (int ordinal in columns) { lateral.RecordStar(ordinal, star); }
            OuterDependencies!.Add(lateral.Id);
            return columns;
        }
        return local.QualifiedStarOrdinals(star);
    }

    private void BindQualifiedStar(List<SqlProjection> projections, SqlQualifiedStarExpression star, SqlExpressionEvaluator local)
    {
        var ordinals = QualifiedStarColumns(local, star, out var sibling);
        EnsureTargetCapacity(projections, ordinals.Count, star.Location);
        var source = sibling?.Local ?? local;
        foreach (int ordinal in ordinals)
        {
            var column = source.Columns[ordinal];
            var projection = PassThrough(column.Name, ordinal, source.Columns, source, location: star.Location);
            if (sibling is not null)
            {
                var reference = new SqlOuterReference(sibling.Id, projection.Value ?? new SqlBoundColumn(ordinal), column);
                projection = projection with { ColumnOrdinal = null, Value = new SqlBoundOuterColumn(reference) };
            }
            projections.Add(projection);
        }
    }

    private SqlRelationSource ResolveLateralRelation(SqlRelationReference derived, SqlSelectExpression owner,
        IReadOnlyList<SqlRelationBinding> bindings, IReadOnlyList<SqlCatalogColumn> columns, HashSet<int>? inaccessible)
    {
        var key = (owner, (SqlRelationReference)derived);
        _queryScopes ??= new();
        if (_queryScopes.Relations.TryGetValue(key, out var cached)) { return cached; }
        var local = new SqlExpressionEvaluator(columns, _parameters, bindings, defaultCollation: _catalog.DefaultCollation,
            subquerySlots: _subquerySlots, functions: _functions, cancellationToken: _cancellationToken, foldConstants: FoldQueryConstants);
        var groupPrefix = OuterDependencies is SqlLateralGroupPrefix prefix && ReferenceEquals(prefix.Owner, owner) ? prefix.Scope : null;
        var scope = new SqlLateralScope(NextCorrelationScope(), local, groupPrefix ?? OuterScope, bindings, inaccessible, groupPrefix);
        var source = derived is SqlDerivedTableReference query
            ? BindDerivedTable(query, owner, scope) : BindRowScan(derived, owner, scope);
        _queryScopes.Relations.Add(key, source);
        return source;
    }

    private static bool IsLateralInput(SqlRelationReference reference)
        => reference is SqlDerivedTableReference { IsLateral: true } or SqlTableFunctionReference or SqlValuesReference { IsLateral: true };

    private static bool ContainsLateralInput(SqlRelationReference reference)
    {
        RuntimeHelpers.EnsureSufficientExecutionStack();
        if (IsLateralInput(reference)) { return true; }
        if (reference is not SqlJoinedTableReference group) { return false; }
        if (ContainsLateralInput(group.Item.Table)) { return true; }
        foreach (var join in group.Item.Joins)
        { if (ContainsLateralInput(join.Table)) { return true; } }
        return false;
    }

    private SqlJoinTree MarkLateralSteps(SqlJoinTree tree, IReadOnlyList<SqlRelationBinding> bindings, List<SqlJoinStep> steps)
    {
        // Walk in postorder. Each leaf supplies its free outer column ordinals. Their
        // lowest joining ancestor binds the ones it provides and passes the rest up.
        var pending = new Stack<(SqlJoinTree Node, bool Visit)>();
        var results = new Stack<(SqlJoinTree Tree, int Start, int End, SortedSet<int>? Needed)>();
        var replacements = new Dictionary<SqlJoinStep, SqlJoinStep>(ReferenceEqualityComparer.Instance);
        pending.Push((tree, false));
        while (pending.TryPop(out var task))
        {
            _cancellationToken.ThrowIfCancellationRequested();
            var node = task.Node;
            if (node.Step is not { } step)
            {
                var input = bindings[node.Binding];
                var needed = input.Source.Derived is SqlLateralRelation lateral ? new SortedSet<int>(lateral.OuterColumns) : null;
                results.Push((node, input.Offset, input.Offset + input.Source.Columns.Count, needed));
                continue;
            }
            if (!task.Visit)
            {
                pending.Push((node, true));
                pending.Push((node.Right!, false));
                pending.Push((node.Left!, false));
                continue;
            }
            var right = results.Pop();
            var left = results.Pop();
            if (right.Needed is { Count: > 0 } free && left.Start < left.End)
            {
                var supplied = free.GetViewBetween(left.Start, left.End - 1);
                if (supplied.Count > 0)
                {
                    var names = new List<string>(supplied.Count);
                    foreach (int ordinal in supplied)
                    {
                        var input = bindings[SqlLateralScope.SourceOf(bindings, ordinal)];
                        names.Add((input.Reference.Alias ?? input.Source.Name) + "." + input.Source.Columns[ordinal - input.Offset].Name);
                    }
                    supplied.Clear();
                    var loop = new SqlLateralLoopStep(step, names);
                    replacements.Add(step, loop);
                    step = loop;
                }
            }
            if (step.Access is not null)
            {
                // This executor buffers an independent right subtree once and
                // rescans a parameterized one. Neither path performs an index probe.
                var scan = step with { Access = null };
                replacements.Add(step, scan);
                step = scan;
            }
            var remaining = left.Needed ?? right.Needed;
            if (left.Needed is not null && right.Needed is not null) { left.Needed.UnionWith(right.Needed); }
            var subtree = ReferenceEquals(node.Step, step) && ReferenceEquals(node.Left, left.Tree) && ReferenceEquals(node.Right, right.Tree)
                ? node : new SqlJoinTree(-1, left.Tree, right.Tree, step);
            results.Push((subtree, Math.Min(left.Start, right.Start), Math.Max(left.End, right.End), remaining));
        }
        for (int i = 0; i < steps.Count; i++)
        { if (replacements.TryGetValue(steps[i], out var replacement)) { steps[i] = replacement; } }
        return results.Pop().Tree;
    }

    private static SqlJoinTree LateralJoinTree(IReadOnlyList<SqlFromItem> from, IReadOnlyList<SqlJoinStep> steps)
    {
        // This builder is for otherwise-flat inputs. Parentheses and RIGHT/FULL
        // have already produced a normalized tree during ordinary join binding.
        int binding = 0;
        SqlJoinTree? whole = null;
        foreach (var item in from)
        {
            int head = binding++;
            var part = new SqlJoinTree(head);
            foreach (var join in item.Joins)
            {
                part = new(-1, part, new(binding), steps[binding - 1]);
                binding++;
            }
            whole = whole is null ? part : new(-1, whole, part, steps[head - 1]);
        }
        return whole!;
    }
}
