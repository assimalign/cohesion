using System;
using System.Globalization;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

using Assimalign.Cohesion.Database.Sql.Language;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal sealed partial class SqlPlanner
{
    /// <summary>Binds every step before execution, with ON visibility limited to its comma item.</summary>
    private IReadOnlyList<SqlRelationBinding> BindJoin(SqlSelectExpression select, SqlRelationSource first,
        out IReadOnlyList<SqlCatalogColumn> columns, out IReadOnlyList<SqlJoinStep> steps,
        out IReadOnlyList<int> outputOrdinals, out SqlJoinTree? tree, bool metadataOnly = false)
        => BindJoinSources(select.From, select, first, out columns, out steps, out outputOrdinals, out tree, metadataOnly, select);

    // Ordinal metadata only. Name lookup and star expansion visit Source.Columns.
    private static readonly SqlCatalogColumn _hiddenBigInt = new("location", new DatabaseTypeInfo(DatabaseType.Int64), true);

    // A cached flat FROM already has source identities, offsets and nullable
    // column images. No USING or nested relation can hide or reorder outputs.
    // Rebuild ON in each comma item's original visibility prefix, before
    // PushJoinPredicates can infer restrictions or change the first driver.
    private SqlJoinStep[] BindStoredSteps(SqlSelectExpression select, IReadOnlyList<SqlRelationBinding> bindings,
        IReadOnlyList<SqlCatalogColumn> columns)
    {
        var steps = new SqlJoinStep[bindings.Count - 1];
        int next = 0;
        foreach (var item in select.From)
        {
            int start = next++;
            if (start > 0) { steps[start - 1] = new(start, SqlJoinType.Cross, null, null); }
            foreach (var join in item.Joins)
            {
                _cancellationToken.ThrowIfCancellationRequested();
                int right = next++;
                SqlBoundExpression? condition = null;
                SqlJoinIndexPath? access = null;
                if (join.Condition is { } on)
                {
                    var local = new SqlRelationBinding[next - start];
                    for (int i = start; i < next; i++) { local[i - start] = bindings[i]; }
                    var scope = new SqlExpressionEvaluator(columns, _parameters, local, defaultCollation: _catalog.DefaultCollation,
                        subquerySlots: _subquerySlots, functions: _functions, cancellationToken: _cancellationToken, foldConstants: FoldQueryConstants);
                    var equalities = new List<(int Left, int Right, Collation Collation)>();
                    condition = BindJoinCondition(on, scope, equalities);
                    access = SelectJoinAccessPath(bindings, columns, equalities, right,
                        right == 1 && start == 0 && join.JoinType == SqlJoinType.Inner);
                }
                steps[right - 1] = new(right, join.JoinType, condition, access);
            }
        }
        return steps;
    }

    private SqlBoundExpression BindJoinCondition(SqlExpression on, SqlExpressionEvaluator scope,
        List<(int Left, int Right, Collation Collation)> equalities)
    {
        ValidatePredicate(on, scope, "JOIN ON", _subqueryTypes);
        var condition = scope.BindPredicate(on);
        if (ViewDefinitionBinding is not null) { CaptureViewJoin(on, scope.RelationBindings!, scope); }
        CollectJoinEqualities(on, scope, equalities);
        return condition;
    }

    private IReadOnlyList<SqlRelationBinding> BindJoinSources(IReadOnlyList<SqlFromItem> from, SqlQueryExpression statement,
        SqlRelationSource first, out IReadOnlyList<SqlCatalogColumn> columns, out IReadOnlyList<SqlJoinStep> steps,
        out IReadOnlyList<int> outputOrdinals, out SqlJoinTree? tree, bool metadataOnly = false, SqlSelectExpression? queryOwner = null,
        SqlTableReference? target = null, bool forceTree = false, bool sourceFirst = false,
        Dictionary<SqlExpression, SqlExpressionEvaluator>? dmlScopes = null)
    {
        var bindings = new List<SqlRelationBinding>();
        var allColumns = new List<SqlCatalogColumn>();
        var allSteps = new List<SqlJoinStep>();
        var output = new List<int>();
        if (target is not null && !sourceFirst) { AddTarget(target); }
        bool treeNeeded = forceTree;
        for (int i = 0; !treeNeeded && i < from.Count; i++)
        {
            treeNeeded = NeedsJoinTree(from[i]);
        }
        SqlJoinTree? whole = treeNeeded && target is not null && !sourceFirst ? new(0) : null;
        foreach (var item in from)
        {
            int start = bindings.Count;
            int stepStart = allSteps.Count;
            var part = BindItem(item, null);
            if (start > 0)
            {
                var comma = new SqlJoinStep(start, SqlJoinType.Cross, null, null);
                allSteps.Insert(stepStart, comma);
                if (treeNeeded) { whole = new(-1, whole, part.Tree, comma); }
            }
            else { whole = part.Tree; }
            output.AddRange(part.Visible);
        }
        if (sourceFirst)
        {
            int index = bindings.Count;
            AddTarget(target!);
            var step = new SqlJoinStep(index, SqlJoinType.Cross, null, null);
            allSteps.Add(step);
            if (treeNeeded) { whole = new(-1, whole, new(index), step); }
        }
        columns = allColumns;
        steps = allSteps;
        outputOrdinals = output;
        tree = treeNeeded ? whole : null;
        if (bindings.Exists(static binding => binding.Source.Derived is SqlLateralRelation))
        {
            // A dependency can reach into a comma item's JOIN tree.
            tree = MarkLateralSteps(tree ?? LateralJoinTree(from, allSteps), bindings, allSteps);
        }
        return bindings;

        void AddTarget(SqlTableReference reference)
        {
            // MERGE can start with the source. RETURNING * still starts with the target.
            int offset = allColumns.Count;
            Add(reference, false, null, isTarget: true);
            output.InsertRange(0, SqlListExtensions.Ordinals(offset, first.Columns.Count));
        }

        (List<int> Visible, SqlJoinTree? Tree) BindItem(SqlFromItem item, HashSet<int>? inaccessible)
        {
            Stack<(IEnumerator<SqlJoinClause> Joins, HashSet<int>? Inaccessible, int Start,
                List<int>? Visible, SqlJoinTree? Root, int Right)>? parents = null;
            int start = bindings.Count, rightIndex = start;
            var joins = item.Joins.GetEnumerator();
            List<int>? visible = null;
            SqlJoinTree? root = null;
            var child = item.Table;
            var rightScope = inaccessible;
            (List<int> Visible, SqlJoinTree? Tree) rightPart;
            while (true)
            {
                _cancellationToken.ThrowIfCancellationRequested();
                if (child is SqlJoinedTableReference group)
                {
                    (parents ??= new()).Push((joins, inaccessible, start, visible, root, rightIndex));
                    joins = group.Item.Joins.GetEnumerator();
                    child = group.Item.Table;
                    inaccessible = rightScope;
                    start = rightIndex;
                    visible = null;
                    root = null;
                    continue;
                }
                bool nullable = visible is not null && joins.Current is { JoinType: SqlJoinType.LeftOuter, IsNatural: false };
                Add(child, nullable, rightScope);
                var binding = bindings[rightIndex];
                rightPart = ([.. SqlListExtensions.Ordinals(binding.Offset, binding.Source.Columns.Count)],
                    treeNeeded ? new(rightIndex) : null);
                while (true)
                {
                    if (visible is null) { (visible, root) = rightPart; }
                    else
                    {
                        Join(joins.Current, start, rightIndex, rightPart, ref visible, ref root);
                    }
                    if (joins.MoveNext())
                    {
                        var following = joins.Current;
                        child = following.Table;
                        rightScope = inaccessible;
                        rightIndex = bindings.Count;
                        if (following.JoinType is SqlJoinType.RightOuter or SqlJoinType.FullOuter && ContainsLateralInput(child))
                        {
                            rightScope = inaccessible is null ? [] : new(inaccessible);
                            for (int i = start; i < rightIndex; i++) { rightScope.Add(i); }
                        }
                        break;
                    }
                    joins.Dispose();
                    if (parents is null || parents.Count == 0) { return (visible, root); }
                    rightPart = (visible, root);
                    (joins, inaccessible, start, visible, root, rightIndex) = parents.Pop();
                    if (visible is not null && joins.Current is { JoinType: SqlJoinType.LeftOuter, IsNatural: false })
                    { Nullify(rightIndex, bindings.Count, []); }
                }
            }
        }

        void Join(SqlJoinClause join, int start, int rightIndex,
            (List<int> Visible, SqlJoinTree? Tree) rightPart, ref List<int> visible, ref SqlJoinTree? root)
        {
            var kind = join.JoinType;
            var scope = new SqlExpressionEvaluator(allColumns, _parameters, BindingRange(bindings, start, bindings.Count - start),
                defaultCollation: _catalog.DefaultCollation, subquerySlots: _subquerySlots,
                functions: _functions, cancellationToken: _cancellationToken, foldConstants: FoldQueryConstants,
                outerScope: OuterScope, outerDependencies: OuterDependencies);
            if (metadataOnly && join.Condition is { } scopedCondition && (queryOwner is not null || dmlScopes is not null))
            {
                var local = BindingRange(bindings, start, bindings.Count - start).MapToArray(binding =>
                {
                    var copy = new SqlRelationBinding(binding.Source, binding.Reference, binding.Offset) { IsTarget = binding.IsTarget };
                    if (binding.HiddenColumns is { } hidden) { copy.HiddenColumns = new(hidden); }
                    if (binding.UsingColumns is { } merged) { copy.UsingColumns = new(merged); }
                    return copy;
                });
                var joinedScope = new SqlExpressionEvaluator(
                    allColumns.ToArray(), _parameters, local, defaultCollation: _catalog.DefaultCollation,
                    subquerySlots: _subquerySlots, functions: _functions, cancellationToken: _cancellationToken, foldConstants: FoldQueryConstants);
                if (queryOwner is not null) { (_queryScopes ??= new()).JoinScopes[(queryOwner, scopedCondition)] = joinedScope; }
                dmlScopes?.Add(scopedCondition, joinedScope);
            }
            // PostgreSQL parse_clause.c:1242-1274 derives USING names in left-output order.
            // The dialect compares identifiers ignoring case and retains duplicates for FindUsing.
            IReadOnlyList<string> usingColumns = join.UsingColumns;
            if (join.IsNatural)
            {
                bool hasMerged = bindings.Exists(binding => binding.UsingColumns is not null);
                SqlCatalogColumn NaturalColumn(int ordinal)
                {
                    var column = (hasMerged ? scope.MergedColumn(ordinal)?.Column : null) ?? allColumns[ordinal];
                    if (column.HasSynthesizedName)
                    {
                        throw new SqlPlanningException("CS01015", string.Format(CultureInfo.CurrentCulture,
                            ErrorMessages.NaturalSynthesizedName, column.Name), join.Location);
                    }
                    return column;
                }
                var rightNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (int ordinal in rightPart.Visible) { rightNames.Add(NaturalColumn(ordinal).Name); }
                var shared = new List<string>();
                foreach (int ordinal in visible)
                {
                    string name = NaturalColumn(ordinal).Name;
                    if (rightNames.Contains(name)) { shared.Add(name); }
                }
                usingColumns = shared;
                if (usingColumns.Count == 0)
                {
                    if (!metadataOnly && kind == SqlJoinType.FullOuter)
                    {
                        throw new SqlPlanningException("CS05070", ErrorMessages.FullJoinCondition, join.Location);
                    }
                    if (kind == SqlJoinType.Inner) { kind = SqlJoinType.Cross; }
                }
                else if (kind == SqlJoinType.Cross) { kind = SqlJoinType.Inner; }
                if (kind == SqlJoinType.LeftOuter) { Nullify(rightIndex, bindings.Count, []); }
                if (ViewDefinitionBinding is { } binding)
                {
                    string keyword = kind switch
                    {
                        SqlJoinType.Cross => "CROSS JOIN",
                        SqlJoinType.LeftOuter => "LEFT OUTER JOIN",
                        SqlJoinType.RightOuter => "RIGHT OUTER JOIN",
                        SqlJoinType.FullOuter => "FULL OUTER JOIN",
                        _ => "INNER JOIN",
                    };
                    var header = join.KeywordLocation!;
                    binding.Edits[header.Start] = (header.End - header.Start, keyword);
                    if (usingColumns.Count > 0)
                    {
                        binding.Edits[join.Location!.End] = (0, " USING (" + string.Join(", ", usingColumns.MapToArray(SqlObjectIdentity.Quote)) + ")");
                    }
                    else if (kind is SqlJoinType.LeftOuter or SqlJoinType.RightOuter)
                    {
                        binding.Edits[join.Location!.End] = (0, " ON TRUE");
                    }
                }
            }
            var equalities = new List<(int Left, int Right, Collation Collation)>();
            // PostgreSQL parse_clause.c:1408-1411 preserves zero-name outer joins.
            SqlBoundExpression? condition = join.IsNatural && usingColumns.Count == 0 &&
                kind is SqlJoinType.LeftOuter or SqlJoinType.RightOuter ? new SqlBoundConstant(true) : null;
            if (join.Condition is { } on)
            {
                if (ContainsAggregate(on))
                {
                    if (!metadataOnly) { throw new SqlPlanningException("CS05017", ErrorMessages.SqlPlannerBindJoinSqlPlanning, on.Location); }
                }
                if (!metadataOnly)
                {
                    condition = BindJoinCondition(on, scope, equalities);
                }
            }
            else if (usingColumns.Count > 0)
            {
                var merged = new List<int>();
                var predicates = new List<SqlBoundExpression>();
                var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                List<string>? comparisons = ViewDefinitionBinding?.Rename?.ColumnName is { } renamed &&
                    usingColumns.ContainsName(renamed) ? [] : null;
                for (int index = 0; index < usingColumns.Count; index++)
                {
                    string name = usingColumns[index];
                    try
                    {
                        if (!names.Add(name))
                        {
                            throw new SqlPlanningException("CS01015", string.Format(CultureInfo.CurrentCulture,
                                ErrorMessages.SqlPlannerBindJoinSqlPlanning2, name));
                        }
                        int leftOrdinal = FindUsing(visible, name, "left");
                        int rightOrdinal = FindUsing(rightPart.Visible, name, "right");
                        if (ViewDefinitionBinding is not null)
                        {
                            var leftSource = OwnerOf(bindings, leftOrdinal);
                            RecordViewColumn(leftSource.Source, leftOrdinal - leftSource.Offset);
                            var rightSource = OwnerOf(bindings, rightOrdinal);
                            RecordViewColumn(rightSource.Source, rightOrdinal - rightSource.Offset);
                        }
                        if (comparisons is not null)
                        {
                            comparisons.Add(RenderViewColumn(leftOrdinal, allColumns, bindings, bindings[start].Reference, scope, merged: true) +
                                " = " + RenderViewColumn(rightOrdinal, allColumns, bindings, bindings[rightIndex].Reference, scope, merged: true));
                        }
                        var previous = scope.MergedColumn(leftOrdinal);
                        var leftColumn = previous?.Column ?? allColumns[leftOrdinal];
                        var previousRight = scope.MergedColumn(rightOrdinal);
                        var rightColumn = previousRight?.Column ?? allColumns[rightOrdinal];
                        SqlSpatial.RequireComparable(leftColumn.Type.Type);
                        SqlSpatial.RequireComparable(rightColumn.Type.Type);
                        var common = UsingType(leftColumn.Type, rightColumn.Type, name, statement);
                        bool sameDomain = string.Equals(leftColumn.DomainName, rightColumn.DomainName, StringComparison.OrdinalIgnoreCase);
                        string? domain = leftColumn.DomainName;
                        if (!sameDomain)
                        {
                            common = new DatabaseTypeInfo(common.Type);
                            // USING strips a domain, but its base can still be
                            // an enum. Keep that identity on the merged column.
                            var enumeration = scope.EnumByName(domain);
                            if (enumeration != scope.EnumByName(rightColumn.DomainName))
                            { throw SqlEnumOperations.Mismatch(); }
                            domain = enumeration?.Name;
                        }
                        // A plain USING equality only compares the operands. A merged
                        // output promotes the chosen input when its name is bound. A
                        // coercion or a FULL join builds a new value from both inputs.
                        bool comparison = kind != SqlJoinType.FullOuter &&
                            SameUsingType(leftColumn.Type, common) && SameUsingType(rightColumn.Type, common);
                        var leftValue = previous?.Value ?? scope.BindSourceColumn(leftOrdinal, comparison);
                        var rightValue = previousRight?.Value ?? scope.BindSourceColumn(rightOrdinal, comparison);
                        if (!comparison)
                        {
                            if (previous?.Value is SqlBoundColumn a) { scope.MarkColumn(a.Ordinal); }
                            if (previousRight?.Value is SqlBoundColumn b) { scope.MarkColumn(b.Ordinal); }
                        }
                        // PostgreSQL parse_clause.c:1676-1709,1718-1733: choose a common type,
                        // coerce inputs, prefer an unchanged INNER input, and preserve the outer side.
                        // RIGHT reads the coerced right value (parse_clause.c:1735-1738).
                        var value = kind == SqlJoinType.RightOuter
                            ? CoerceUsing(rightValue, rightColumn.Type, common)
                            : CoerceUsing(leftValue, leftColumn.Type, common);
                        if (kind == SqlJoinType.FullOuter)
                        {
                            // PostgreSQL parse_clause.c:1740-1756: a FULL merged column
                            // reads the first non-NULL input after both common-type coercions.
                            value = new SqlBoundCoalesce([value, CoerceUsing(rightValue, rightColumn.Type, common)], common.Type);
                        }
                        if (kind == SqlJoinType.Inner && !ReferenceEquals(value, leftValue))
                        {
                            // PostgreSQL parse_clause.c:1680-1700 also relabels a typmod
                            // mismatch; prefer the right input only if it needs no coercion.
                            var coercedRight = CoerceUsing(rightValue, rightColumn.Type, common);
                            if (ReferenceEquals(coercedRight, rightValue)) { value = rightValue; }
                        }
                        var candidate = SqlCollationCandidate.Combine(
                            new SqlCollationCandidate(leftColumn.Collation ?? _catalog.DefaultCollation, leftColumn.Collation is null ? 1 : 2),
                            new SqlCollationCandidate(rightColumn.Collation ?? _catalog.DefaultCollation, rightColumn.Collation is null ? 1 : 2));
                        if (candidate.IsIndeterminate)
                        {
                            throw new SqlPlanningException("CS02101", string.Format(CultureInfo.CurrentCulture,
                                ErrorMessages.JoinColumnCollationConflict, name, leftColumn.Collation!.Name, rightColumn.Collation!.Name));
                        }
                        var collation = new SqlBoundCollation(candidate.Collation!);
                        predicates.Add(new SqlBoundBinary(SqlBinaryOperator.Equal, leftValue, rightValue, collation));
                        if (leftValue is SqlBoundColumn physical && !allColumns[rightOrdinal].IsVirtual)
                        {
                            equalities.Add((physical.Ordinal, rightOrdinal, collation.Resolve(null)));
                        }
                        var owner = OwnerOf(bindings, leftOrdinal);
                        owner.UsingColumns ??= [];
                        owner.UsingColumns[leftOrdinal] = new SqlUsingColumn(
                            new SqlCatalogColumn(name, common,
                                kind == SqlJoinType.FullOuter ? leftColumn.IsNullable || rightColumn.IsNullable
                                    : kind == SqlJoinType.RightOuter ? rightColumn.IsNullable : leftColumn.IsNullable,
                                collation: kind == SqlJoinType.FullOuter
                                    ? leftColumn.Collation is not null || rightColumn.Collation is not null ? collation.Resolve(null) : null
                                    : kind == SqlJoinType.RightOuter ? rightColumn.Collation : leftColumn.Collation,
                                // PostgreSQL parse_coerce.c:1360-1387 preserves identical domains.
                                domainName: domain)
                            { HasSynthesizedName = leftColumn.HasSynthesizedName || rightColumn.HasSynthesizedName }, value);
                        merged.Add(leftOrdinal);
                        var hiddenOwner = OwnerOf(bindings, rightOrdinal);
                        (hiddenOwner.HiddenColumns ??= []).Add(rightOrdinal - hiddenOwner.Offset);
                    }
                    catch (SqlPlanningException failure)
                    {
                        throw failure.AtJoinColumn(join.Location, join.IsNatural ? null : index, name);
                    }
                }
                condition = predicates.Count == 1 ? predicates[0] : new SqlBoundLogical(false, predicates.ToArray());
                if (comparisons is not null) { RewriteUsing(ViewDefinitionBinding!, join, comparisons); }
                visible = MergedFirst(merged, visible);
            }
            if (!metadataOnly && (!SqlLanguageProfile.SupportsJoin(kind) ||
                (kind != SqlJoinType.Cross && condition is null) ||
                (kind == SqlJoinType.Cross && condition is not null)))
            {
                throw new SqlPlanningException("CS05013", ErrorMessages.SqlPlannerBindJoinSqlPlanning3, statement.Location);
            }
            if (kind is SqlJoinType.RightOuter or SqlJoinType.FullOuter)
            {
                Nullify(start, rightIndex, usingColumns);
            }
            if (kind == SqlJoinType.FullOuter) { Nullify(rightIndex, bindings.Count, []); }
            foreach (int ordinal in rightPart.Visible)
            {
                var owner = OwnerOf(bindings, ordinal);
                if (owner.HiddenColumns?.Contains(ordinal - owner.Offset) != true) { visible.Add(ordinal); }
            }
            var access = kind is not (SqlJoinType.FullOuter or SqlJoinType.RightOuter) && bindings.Count == rightIndex + 1
                ? SelectJoinAccessPath(bindings, allColumns, equalities, rightIndex,
                    !treeNeeded && rightIndex == 1 && start == 0 && kind == SqlJoinType.Inner) : null;
            if (kind == SqlJoinType.RightOuter)
            {
                access = rightIndex == 1 && start == 0 && bindings.Count == 2
                    ? SelectJoinAccessPath(bindings, allColumns, equalities, rightIndex, false, 1) : null;
            }
            var step = new SqlJoinStep(rightIndex, kind, condition, access);
            if (!metadataOnly && kind == SqlJoinType.FullOuter)
            {
                var keys = HashKeys(condition, bindings, allColumns, rightIndex, bindings.Count - 1,
                    fullFrame: true, allowFallibleKeys: true, isFull: true)
                    ?? FullVirtualKey(condition, bindings, allColumns, rightIndex);
                if (keys is null)
                {
                    throw new SqlPlanningException("CS05070", ErrorMessages.FullJoinCondition, join.Condition?.Location ?? statement.Location);
                }
                step = step with { Hash = keys };
            }
            allSteps.Add(step);
            if (treeNeeded)
            {
                root = kind == SqlJoinType.RightOuter
                    ? new(-1, rightPart.Tree, root, step) : new(-1, root, rightPart.Tree, step);
            }
        }

        void Nullify(int start, int end, IReadOnlyList<string> preservedMerged)
        {
            for (int i = start; i < end; i++)
            {
                var binding = bindings[i];
                binding.IsNullExtended = true;
                for (int ordinal = binding.Offset; ordinal < binding.Offset + binding.Source.Columns.Count; ordinal++)
                {
                    allColumns[ordinal] = Nullable(allColumns[ordinal]);
                }
                if (binding.UsingColumns is not { } merged) { continue; }
                foreach (int ordinal in new List<int>(merged.Keys))
                {
                    if (preservedMerged.ContainsName(allColumns[ordinal].Name)) { continue; }
                    merged[ordinal] = merged[ordinal] with { Column = Nullable(merged[ordinal].Column) };
                }
            }
        }

        int FindUsing(List<int> ordinals, string name, string side)
        {
            int found = 0, match = -1;
            foreach (int ordinal in ordinals)
            {
                if (string.Equals(allColumns[ordinal].Name, name, StringComparison.OrdinalIgnoreCase)) { found++; match = ordinal; }
            }
            if (found != 1)
            {
                throw new SqlPlanningException("CS01015", string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.SqlPlannerBindJoinSqlPlanning4, name, (found == 0 ? ErrorMessages.UsingColumnMissing : ErrorMessages.UsingColumnAmbiguous), side), statement.Location);
            }
            return match;
        }

        static SqlCatalogColumn Nullable(SqlCatalogColumn column) => column.IsNullable ? column
            : new SqlCatalogColumn(column.Name, column.Type, true, column.DefaultLiteral,
                column.Collation, column.DomainName, column.DefaultFunctionCalls) { HasSynthesizedName = column.HasSynthesizedName, Generation = column.Generation, Spatial = column.Spatial };

        void Add(SqlRelationReference reference, bool nullable, HashSet<int>? inaccessible, bool isTarget = false)
        {
            var source = isTarget || target is null && bindings.Count == 0 ? first
                : IsLateralInput(reference) && queryOwner is not null
                    ? ResolveLateralRelation(reference, queryOwner, bindings, allColumns, inaccessible)
                    : ResolveRelation(reference, queryOwner);
            string name = reference.Alias ?? source.Name;
            if (reference is not SqlValuesReference { Alias: null } && bindings.Exists(binding =>
                binding.Reference is not SqlValuesReference { Alias: null } &&
                string.Equals(name, binding.Reference.Alias ?? binding.Source.Name, StringComparison.OrdinalIgnoreCase) &&
                (reference.Alias is not null || binding.Reference.Alias is not null ||
                    source.Derived is { IsCommonTable: true } || binding.Source.Derived is { IsCommonTable: true } ||
                    string.Equals(source.Schema, binding.Source.Schema, StringComparison.OrdinalIgnoreCase))))
            {
                throw new SqlPlanningException("CS01019", string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.SqlPlannerBindJoinSqlPlanning5, name), statement.Location);
            }
            isTarget |= queryOwner?.Locking is { } clause &&
                (clause.Tables.Count == 0 || clause.Tables.ContainsName(name));
            bindings.Add(new SqlRelationBinding(source, reference, allColumns.Count)
            { IsTarget = isTarget, IsNullExtended = nullable });
            allColumns.AddRange(!nullable ? source.Columns : source.Columns.MapToArray(column => !column.IsNullable
                ? new SqlCatalogColumn(column.Name, column.Type, true, column.DefaultLiteral, column.Collation, column.DomainName, column.DefaultFunctionCalls)
                    { HasSynthesizedName = column.HasSynthesizedName, Generation = column.Generation, Spatial = column.Spatial }
                : column));
            if (isTarget)
            {
                allColumns.Add(_hiddenBigInt);
                allColumns.Add(_hiddenBigInt);
            }
        }
    }

    private static IEnumerable<SqlRelationReference> SourceRelations(IReadOnlyList<SqlFromItem> sources)
    {
        foreach (var item in sources)
        {
            foreach (var relation in RelationLeaves(item.Table)) { yield return relation; }
            foreach (var join in item.Joins)
            { foreach (var relation in RelationLeaves(join.Table)) { yield return relation; } }
        }
    }

    private static SqlRelationBinding[] BindingRange(IReadOnlyList<SqlRelationBinding> bindings, int start, int count)
    {
        var range = new SqlRelationBinding[count];
        for (int i = 0; i < range.Length; i++) { range[i] = bindings[start + i]; }
        return range;
    }

    private static SqlRelationBinding OwnerOf(List<SqlRelationBinding> bindings, int ordinal)
    {
        int owner = bindings.Count - 1;
        while (bindings[owner].Offset > ordinal) { owner--; }
        return bindings[owner];
    }

    // The merged columns of USING precede the other visible columns, each once.
    private static List<int> MergedFirst(List<int> merged, List<int> visible)
    {
        var result = new List<int>(visible.Count);
        result.AddRange(merged);
        foreach (int ordinal in visible) { if (!result.Contains(ordinal)) { result.Add(ordinal); } }
        return result;
    }

    // Indexes of one table in name order; equal names keep the catalog's order.
    internal static List<SqlCatalogIndex> IndexesByName(IReadOnlyList<SqlCatalogIndex> indexes)
    {
        var ordered = new List<SqlCatalogIndex>(indexes.Count);
        for (int i = 0; i < indexes.Count; i++)
        {
            int position = ordered.Count;
            while (position > 0 && StringComparer.OrdinalIgnoreCase.Compare(ordered[position - 1].Name, indexes[i].Name) > 0) { position--; }
            ordered.Insert(position, indexes[i]);
        }
        return ordered;
    }

    // The pairs of columns that a condition's AND terms compare for equality, behind a guard as well.
    private static List<(int Left, int Right, Collation Collation)> ColumnEqualities(SqlBoundExpression? condition, bool fixedCollation = false)
    {
        var equalities = new List<(int Left, int Right, Collation Collation)>();
        foreach (var conjunct in SqlPredicateImplication.Conjuncts(condition, throughTrue: true))
        {
            if (conjunct is SqlBoundBinary { Operator: SqlBinaryOperator.Equal, Left: SqlBoundColumn left, Right: SqlBoundColumn right } term &&
                (!fixedCollation || term.Collation.IsFixed))
            {
                equalities.Add((left.Ordinal, right.Ordinal, term.Collation.Resolve(null)));
            }
        }
        return equalities;
    }

    private static bool IsWithin(SqlRelationReference reference, HashSet<SqlRelationReference> relations)
    {
        foreach (var leaf in RelationLeaves(reference))
        {
            if (!relations.Contains(leaf)) { return false; }
        }
        return true;
    }

    private static IEnumerable<SqlRelationReference> RelationLeaves(SqlRelationReference reference)
    {
        RuntimeHelpers.EnsureSufficientExecutionStack();
        if (reference is not SqlJoinedTableReference group) { yield return reference; }
        else { foreach (var relation in GroupLeaves(group.Item)) { yield return relation; } }
    }

    private static IEnumerable<SqlJoinClause> SourceJoins(IReadOnlyList<SqlFromItem> sources)
    {
        RuntimeHelpers.EnsureSufficientExecutionStack();
        foreach (var item in sources)
        {
            if (item.Table is SqlJoinedTableReference first)
            { foreach (var join in GroupJoins(first.Item)) { yield return join; } }
            foreach (var join in item.Joins)
            {
                if (join.Table is SqlJoinedTableReference right)
                { foreach (var child in GroupJoins(right.Item)) { yield return child; } }
                yield return join;
            }
        }
    }

    private static IEnumerable<SqlRelationReference> GroupLeaves(SqlFromItem item)
    {
        var pending = new Stack<(SqlFromItem Item, int Next)>();
        pending.Push((item, -1));
        while (pending.TryPop(out var visit))
        {
            var (part, next) = visit;
            if (next == part.Joins.Count) { continue; }
            var child = next < 0 ? part.Table : part.Joins[next].Table;
            pending.Push((part, next + 1));
            if (child is SqlJoinedTableReference group) { pending.Push((group.Item, -1)); }
            else { yield return child; }
        }
    }

    private static IEnumerable<SqlJoinClause> GroupJoins(SqlFromItem item)
    {
        var pending = new Stack<(SqlFromItem Item, int Next)>();
        pending.Push((item, -1));
        while (pending.TryPop(out var visit))
        {
            var (part, next) = visit;
            if (next > 0) { yield return part.Joins[next - 1]; }
            if (next == part.Joins.Count) { continue; }
            var child = next < 0 ? part.Table : part.Joins[next].Table;
            pending.Push((part, next + 1));
            if (child is SqlJoinedTableReference group) { pending.Push((group.Item, -1)); }
        }
    }

    private static bool NeedsJoinTree(SqlFromItem item)
    {
        if (item.Table is SqlJoinedTableReference) { return true; }
        var joins = item.Joins;
        for (int i = 0; i < joins.Count; i++)
        {
            var join = joins[i];
            if (join.JoinType is SqlJoinType.RightOuter or SqlJoinType.FullOuter || join.Table is SqlJoinedTableReference)
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>Selects the common USING type, retaining modifiers only when both inputs agree.</summary>
    private DatabaseTypeInfo UsingType(DatabaseTypeInfo left, DatabaseTypeInfo right, string name, SqlQueryExpression statement, bool setOperation = false)
    {
        if (left.ElementType?.Type != right.ElementType?.Type) { Refuse(); }
        var common = left.Type;
        if (left.Type != right.Type)
        {
            // PostgreSQL parse_coerce.c:1393-1437: categories must match; switch candidates
            // only for a one-way implicit conversion. CHAR/VARCHAR both convert implicitly.
            static int Category(DatabaseType type) => type switch
            {
                DatabaseType.Int8 or DatabaseType.Int16 or DatabaseType.Int32 or DatabaseType.Int64
                    or DatabaseType.Decimal or DatabaseType.Float32 or DatabaseType.Float64 => 1,
                DatabaseType.Character or DatabaseType.String => 2,
                DatabaseType.Date or DatabaseType.DateTime or DatabaseType.DateTimeOffset => 3,
                _ => 0,
            };
            bool CanConvert(DatabaseType from, DatabaseType to)
                => from == to || _functions.Types.ResolveCast(null, from, SqlType.ForStorage(new DatabaseTypeInfo(to)))
                    is { Context: SqlCastContext.Implicit };
            if (Category(left.Type) == 0 || Category(left.Type) != Category(right.Type)) { Refuse(); }
            if (CanConvert(left.Type, right.Type) && !CanConvert(right.Type, left.Type)) { common = right.Type; }
            if (!CanConvert(left.Type, common) || !CanConvert(right.Type, common)) { Refuse(); }
        }
        // PostgreSQL parse_coerce.c:1648-1678: a type or typmod mismatch clears the typmod.
        return SameUsingType(left, right)
                ? left : new DatabaseTypeInfo(common, elementType: left.ElementType is { } element ? new DatabaseTypeInfo(element.Type) : null);

        void Refuse() => throw new SqlPlanningException(setOperation ? "CS02003" : "CS01015",
            setOperation ? string.Format(CultureInfo.CurrentCulture, ErrorMessages.SetColumnTypes, name, left.Type, right.Type)
                : string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.SqlPlannerUsingTypeSqlPlanning, name, left.Type, right.Type), statement.Location);
    }

    private static bool SameUsingType(DatabaseTypeInfo source, DatabaseTypeInfo common)
        => source.Type == common.Type && source.MaxLength == common.MaxLength &&
            source.Precision == common.Precision && source.Scale == common.Scale;

    /// <summary>Coerces the merged value without changing the physical input or qualified references.</summary>
    private SqlBoundExpression CoerceUsing(SqlBoundExpression value, DatabaseTypeInfo source, DatabaseTypeInfo common)
    {
        if (SameUsingType(source, common)) { return value; }
        var target = SqlType.ForStorage(common);
        return new SqlBoundCast(value, target.Name, target, _functions.Types.ResolveCasts(null, target),
            _functions.Database, _catalog.DefaultCollation, sourceType: source.Type);
    }

    /// <summary>
    /// Seeks into the added input. Only the first INNER pair may reverse direction.
    /// </summary>
    private SqlJoinIndexPath? SelectJoinAccessPath(IReadOnlyList<SqlRelationBinding> bindings,
        IReadOnlyList<SqlCatalogColumn> columns, List<(int Left, int Right, Collation Collation)> equalities,
        int added, bool maySwap, int? firstBinding = null,
        IReadOnlyList<SqlBoundExpression>[]? restrictions = null)
    {
        if (ViewDefinitionBinding is not null) { return null; }
        SqlJoinIndexPath? best = null;
        var alternatives = new List<SqlJoinIndexPath>();
        foreach (int inner in firstBinding is int driver ? new[] { driver == 1 ? 0 : added }
            : maySwap ? new[] { added, 0 } : new[] { added })
        {
            var innerBinding = bindings[inner];
            if (innerBinding.Source.Table is not { } table) { continue; }
            foreach (var index in IndexesByName(ReadIndexes(table.ObjectId)))
            {
                if (index.Posting is not null) { continue; }
                string? proof = null;
                if (index.Predicate is not null)
                {
                    if (restrictions is null || ProvePartialIndex(table, index, restrictions[inner], out _, innerBinding.Offset) is not { } proven) { continue; }
                    proof = proven;
                }
                var outerOrdinals = new List<int>();
                var innerColumns = new List<SqlCatalogColumn>();
                foreach (string key in index.ColumnNames)
                {
                    int local = FindColumnOrdinal(table, key);
                    int joined = innerBinding.Offset + local;
                    int outer = -1;
                    foreach (var equality in equalities)
                    {
                        int candidate = equality.Left == joined ? equality.Right : equality.Right == joined ? equality.Left : -1;
                        bool inOuter = inner == 0 ? candidate >= bindings[1].Offset && candidate < bindings[1].Offset + bindings[1].Source.Columns.Count
                            : candidate >= 0 && InputOf(bindings, candidate) < inner;
                        if (inOuter && columns[joined].Type.ElementType?.Type == columns[candidate].Type.ElementType?.Type &&
                            CanSeekJoinEquality(columns[joined].Type.Type, columns[candidate].Type.Type) &&
                            ((columns[joined].Type.ElementType ?? columns[joined].Type).Type is not (DatabaseType.String or DatabaseType.Character or DatabaseType.Json) ||
                                equality.Collation == (columns[joined].Collation ?? _catalog.DefaultCollation)))
                        {
                            outer = candidate;
                            break;
                        }
                    }
                    if (outer < 0) { break; }
                    outerOrdinals.Add(outer);
                    innerColumns.Add(columns[joined]);
                }
                if (outerOrdinals.Count == 0) { continue; }
                SqlJoinIndexPath path = proof is null ? new SqlJoinIndexPath(inner, index, outerOrdinals, innerColumns)
                    : new SqlPartialJoinIndexPath(inner, index, outerOrdinals, innerColumns, proof);
                alternatives.Add(path);
                if (best is null || outerOrdinals.Count > best.OuterOrdinals.Count ||
                    outerOrdinals.Count == best.OuterOrdinals.Count && (index.IsUnique && !best.Index.IsUnique ||
                    index.IsUnique == best.Index.IsUnique && StringComparer.OrdinalIgnoreCase.Compare(index.Name, best.Index.Name) < 0))
                {
                    best = path;
                }
            }
        }
        if (best is not null && alternatives.Count > 1) { best.Alternatives = alternatives; }
        return best;
    }

    /// <summary>Collects only mandatory column equalities, never OR alternatives.</summary>
    private static void CollectJoinEqualities(SqlExpression expression, SqlExpressionEvaluator evaluator,
        List<(int Left, int Right, Collation Collation)> equalities)
    {
        RuntimeHelpers.EnsureSufficientExecutionStack();
        if (expression is SqlLogicalExpression { Operator: SqlLogicalOperator.And } conjunction)
        {
            foreach (var term in conjunction.Operands)
            {
                CollectJoinEqualities(term, evaluator, equalities);
            }
        }
        else if (expression is SqlBinaryExpression { Operator: SqlBinaryOperator.Equal } binary
            && UnwrapCollation(binary.Left) is SqlColumnReferenceExpression left
            && UnwrapCollation(binary.Right) is SqlColumnReferenceExpression right)
        {
            if (evaluator.BindComparisonColumn(left) is SqlBoundColumn a &&
                evaluator.BindComparisonColumn(right) is SqlBoundColumn b)
            {
                equalities.Add((a.Ordinal, b.Ordinal, evaluator.ResolveCollation(binary.Left, binary.Right)));
            }
        }
    }

    /// <summary>
    /// Requires key equality to match evaluator equality. Floating join admission
    /// remains conservative even after SQL key identity canonicalization (#1631).
    /// Timestamps qualify: their keys encode only the ticks
    /// (TIMESTAMP) or the instant (TIMESTAMPTZ), the identity the comparer uses.
    /// </summary>
    internal static bool CanSeekJoinEquality(DatabaseType inner, DatabaseType outer)
    {
        static bool ExactNumeric(DatabaseType type) => type is DatabaseType.Int8 or DatabaseType.Int16
            or DatabaseType.Int32 or DatabaseType.Int64 or DatabaseType.Decimal;

        return ExactNumeric(inner) && ExactNumeric(outer)
            || inner == outer && inner is DatabaseType.Boolean or DatabaseType.String or DatabaseType.Character or DatabaseType.Json
                or DatabaseType.Date or DatabaseType.Time or DatabaseType.DateTime or DatabaseType.DateTimeOffset
                or DatabaseType.TimeSpan or DatabaseType.Guid;
    }
}
