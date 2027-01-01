using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;

using Assimalign.Cohesion.Database.Indexing;
using Assimalign.Cohesion.Database.Sql.Language;
using Assimalign.Cohesion.Database.Types;
using Assimalign.Cohesion.Database.Types.Spatial;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal sealed partial class SqlPlanExecutor
{
    // On a warm 131,072-key index the 16,384-entry probe took 0.36 ms
    // median and 0.59 ms at p95. Doubling it raised p95 to 1.56 ms.
    // Keep the extra read-latch hold below a millisecond in that workload.
    private const int SpatialProbeCeiling = 16_384;

    private static bool SpatialTerm(SqlBoundExpression term) => term is
        SqlBoundCall { Function: SqlBuiltinScalarFunction { Name: "ST_INTERSECTS" or "ST_CONTAINS" or "ST_WITHIN" or "ST_COVERS" or "ST_DWITHIN" } }
        or SqlBoundBinary { Operator: SqlBinaryOperator.DoubleAmpersand };

    internal static bool MayUseSpatial(SqlBoundExpression? where, int offset = 0, int width = int.MaxValue)
    {
        if (where is SqlBoundLogical { IsOr: false } logical)
        {
            RuntimeHelpers.EnsureSufficientExecutionStack();
            foreach (var part in logical.Operands) { if (MayUseSpatial(part, offset, width)) { return true; } }
            return false;
        }
        if (where is null || !SpatialTerm(where)) { return false; }
        if (width == int.MaxValue) { return true; }
        var column = where is SqlBoundCall call
            ? call.Arguments[0] as SqlBoundColumn ?? call.Arguments[1] as SqlBoundColumn
            : ((SqlBoundBinary)where).Left as SqlBoundColumn ?? ((SqlBoundBinary)where).Right as SqlBoundColumn;
        return column is not null && (uint)(column.Ordinal - offset) < (uint)width;
    }

    // A complete unique equality needs neither a range probe nor a spatial
    // argument evaluation. Check alternatives too, before costing an ordered scan.
    private static SqlIndexSeekPath? UniqueEquality(SqlAccessPath access)
    {
        if (access is not SqlIndexSeekPath seek) { return null; }
        if (seek.IsUniqueEquality) { return seek; }
        if (seek.Cost?.Alternatives is { } choices)
        {
            for (int i = 0; i < choices.Count; i++)
            {
                if (choices[i].IsUniqueEquality) { return choices[i]; }
            }
        }
        return null;
    }

    // Null leaves the ordinary access path in place. A seek without evidence
    // still needs Choose/ChooseOrdered, or its tree changed during the probe.
    private SqlAccessPath? ChooseSpatialAccess(SqlCatalogTable table, SqlBoundExpression? where,
        SqlAccessPath access, SqlStatementContext statement, CancellationToken token, ref bool definitionChanged,
        int offset = 0, IReadOnlyList<SqlCatalogColumn>? columns = null)
    {
        if (!MayUseSpatial(where, offset, columns is null ? int.MaxValue : table.Columns.Count)) { return null; }
        if (UniqueEquality(access) is { } unique) { return unique; }
        if (access is SqlIndexSeekPath raw && raw.Cost?.Estimate is null) { return null; }

        var candidate = SpatialAccess(table, where!, access, statement, token, offset, columns ?? table.Columns);
        if (candidate is not SqlSpatialPath spatial || access is not SqlIndexSeekPath seek ||
            seek.Keys.IsAll)
        { return candidate; }

        var estimate = seek.Cost!.Estimate!.Value;
        int testLimit = estimate.IsComplete ? 0 : SpatialProbeEntryLimit.Value;
        int ceiling = testLimit is > 0 and < SpatialProbeCeiling ? testLimit : SpatialProbeCeiling;

        // An incomplete probe can still grow. Only the maximum possible
        // estimate after extension is a safe stopping point for the sum.
        double stopAfter = estimate.IsComplete ? estimate.Count : Estimate(estimate with { Count = ceiling });
        // A clustered posting needs a row number lookup before the main tree.
        // Keep physical counts in the plan and compare costs in B-tree fetches.
        int weight = table.ClusteredIndex is null ? 1 : 2;
        stopAfter /= weight;
        long count = 0;
        // Physical versions include unpruned entries. Duplicate references across
        // cells only increase this bound. No posting cursor is opened for costing.
        foreach (var term in SpatialTerms(spatial, token))
        {
            long postings = spatial.Posting.GetCounters(term).PostingCount;
            count = postings > long.MaxValue - count ? long.MaxValue : count + postings;
            if (count > stopAfter) { break; }
        }

        double? fallback = null;
        double cost = (double)count * weight;
        bool useSpatial = cost < estimate.Count;
        if (!useSpatial && !estimate.IsComplete)
        {
            int limit = cost >= ceiling ? ceiling : (int)cost + 1;
            if (ProbeRange(table, seek, statement, token, ref definitionChanged, limit) is not { } extended)
            { return null; }
            estimate = extended;
            if (extended.IsComplete) { useSpatial = cost < extended.Count; }
            else if (extended.EntriesExamined > cost && extended.EntriesExamined < ceiling)
            { useSpatial = true; }
            else
            {
                // At the entry ceiling or page limit use the same visible-row
                // estimate as ordinary costing, including its tie preference.
                fallback = Estimate(extended);
                useSpatial = cost < fallback.Value;
            }
        }

        var comparison = new SqlSpatialComparisonCost(estimate, count, count > stopAfter, fallback);
        return useSpatial ? spatial with { Comparison = comparison } : seek with { Cost = comparison };
    }

    private static bool HasSpatialIndex(IReadOnlyList<SqlCatalogIndex> indexes)
    {
        for (int i = 0; i < indexes.Count; i++)
        { if (indexes[i].Spatial is not null) { return true; } }
        return false;
    }

    private SqlAccessPath? SpatialAccess(SqlCatalogTable table, SqlBoundExpression where, SqlAccessPath access,
        SqlStatementContext statement, CancellationToken token, int offset, IReadOnlyList<SqlCatalogColumn> columns)
    {
        var indexes = _catalog.GetPlanningIndexes(table.ObjectId);
        if (!HasSpatialIndex(indexes)) { return null; }
        if (!_catalog.TryGetTable(table.Schema, table.Name, out var current) || !ReferenceEquals(current, table))
        { return Exact("table definition changed"); }

        SqlSpatialPath? selected = null;
        foreach (var term in SqlPredicateImplication.Conjuncts(where))
        {
            // A skipped row must not hide an error in another conjunct.
            if (!SpatialTerm(term))
            {
                if (SafeResidual(term, columns)) { continue; }
                return Exact("another conjunct requires row evaluation");
            }
            var call = term as SqlBoundCall;
            var binary = term as SqlBoundBinary;
            var left = call?.Arguments[0] ?? binary!.Left;
            var right = call?.Arguments[1] ?? binary!.Right;
            var input = left as SqlBoundColumn ?? right as SqlBoundColumn;
            if (input is null || (uint)(input.Ordinal - offset) >= (uint)table.Columns.Count)
            { return Exact("no direct column operand"); }
            var column = table.Columns[input.Ordinal - offset];
            var index = indexes.Find(candidate => candidate.Spatial is not null &&
                candidate.ColumnNames[0].Equals(column.Name, StringComparison.OrdinalIgnoreCase));
            if (index?.Spatial is not { } spatial) { return Exact("column has no spatial index"); }
            if (selected is not null && selected.Index != index) { return Exact("different spatial columns require row evaluation"); }
            if (binary is not null && column.Type.Type == DatabaseType.Geography)
            { return Exact("geography && supports only points and empties"); }

            int argument = ReferenceEquals(input, left) ? 1 : 0;
            var operand = argument == 1 ? right : left;
            if (!SpatialArgument(operand) || call is not null && !call.Arguments.TrueForAll(SpatialArgument, start: 2))
            { return Exact("expected literal or parameter arguments"); }

            object? query;
            double distance = 0;
            try
            {
                var evaluator = ExecutionEvaluator(null, token);
                query = call is null ? evaluator.Evaluate(operand, []) : Argument(call, argument, evaluator);
                if (call is { Arguments.Length: >= 3 })
                {
                    if (Argument(call, 2, evaluator) is not double d || !double.IsFinite(d) || d < 0)
                    { return Exact("invalid or NULL distance"); }
                    distance = d;
                    if (call.Arguments.Length == 4 && Argument(call, 3, evaluator) is not bool)
                    { return Exact("invalid or NULL use_spheroid"); }
                }
            }
            catch (DatabaseException failure) when (failure is not SqlDefinitionChangedException) { return Exact("invalid spatial argument"); }
            catch (ArithmeticException) { return Exact("numeric argument out of range"); }

            var grid = SqlSpatialIndex.Grid(spatial, column);
            if (grid.IsGeography ? query is not DatabaseGeography : query is not DatabaseGeometry)
            { return Exact("NULL or incompatible shape"); }
            var shape = SqlSpatial.Shape(query!);
            if (shape.Srid != grid.Srid) { return Exact("query SRID differs from declared SRID"); }
            if (shape.IsEmpty) { return Exact("empty query shape"); }
            string predicate = call?.Function.Name ?? "&&";
            bool overflow = false;
            SpatialCell[] cells;
            if (query is DatabaseGeography earth)
            {
                if (!SphericalGeography.IsValid(earth, out _, token)) { return Exact("invalid geography"); }
                cells = grid.Cover(earth, distance, token);
            }
            else
            {
                if (!PlanarGeometry.IsValid(shape, out _, token)) { return Exact("invalid geometry"); }
                if (predicate == "ST_COVERS" && !SqlSpatialIndex.CanWrap(shape, token))
                { return Exact("ST_Covers collection limits"); }
                cells = SqlSpatialIndex.PlanarCover(grid, shape, distance, token, out overflow);
            }
            // The shared covering is disjoint, including across cube faces.
            ulong leaves = 0;
            foreach (var cell in cells) { leaves += 1UL << (2 * (SpatialCell.MaxLevel - cell.Level)); }
            if (leaves == (grid.IsGeography ? 6UL : 1UL) << (2 * SpatialCell.MaxLevel))
            { return Exact("covering spans the whole domain"); }
            if (!_indexManager.TryGetPosting(table.ObjectId, index.Name, out var posting, statement.Snapshot) ||
                !_catalog.TryGetIndex(table.ObjectId, index.Name, out var live) || !ReferenceEquals(index, live))
            { return Exact("index unavailable on this snapshot"); }
            selected ??= new SqlSpatialPath(index, posting, predicate, grid.Ranges(cells), overflow);
        }
        return selected;

        // Keep an existing non-spatial access path and its original evaluation order.
        SqlScanPath? Exact(string reason) => access is SqlScanPath and not (SqlOuterSeekPath or SqlKeyedRowsPath)
            ? new() { SpatialReason = reason } : null;

        static object? Argument(SqlBoundCall call, int index, SqlExpressionEvaluator evaluator)
        {
            var value = SqlValue.FromArgument(evaluator.Evaluate(call.Arguments[index], []), call.Function, index);
            if (value.IsNull) { return null; }
            return SqlFunctionResolver.Coerce(value, call.Function.ParameterAt(index).Storage.Type, call.Function, index).ToObject();
        }
    }

    private void ChooseSpatialJoinInputs(SqlJoinPlan join, SqlJoinInput[] inputs, IReadOnlyList<SqlJoinStep> steps,
        int first, SqlStatementContext statement, CancellationToken token, ref bool definitionChanged)
    {
        for (int i = 0; i < inputs.Length; i++)
        {
            var binding = join.Bindings[i];
            if (binding.Source.Table is not { } table || !MayUseSpatial(join.Where, binding.Offset, table.Columns.Count))
            { continue; }
            if (i != first && (join is SqlSearchedJoinPlan ? join.AddingStep(i)! : steps[i == 0 ? 0 : i - 1]).Access is not null) { continue; }
            // The spatial predicate stays at its written level. Do not skip a
            // potentially throwing ON evaluation or cross a null-extension boundary.
            if (UniqueEquality(inputs[i].Access) is null)
            {
                foreach (var step in steps)
                {
                    if (step.Kind is not (SqlJoinType.Cross or SqlJoinType.Inner) ||
                        step.Condition is { } on && !SqlPlanner.JoinRestrictionColumns(on, new HashSet<int>(), join.Columns))
                    { return; }
                }
            }
            var access = ChooseSpatialAccess(table, join.Where, inputs[i].Access, statement, token, ref definitionChanged, binding.Offset, join.Columns);
            if (access is not null && !ReferenceEquals(access, inputs[i].Access))
            { inputs[i] = inputs[i] with { Access = access }; }
        }
    }

    private static bool SpatialArgument(SqlBoundExpression expression)
    {
        RuntimeHelpers.EnsureSufficientExecutionStack();
        return expression switch
        {
            SqlBoundConstant or SqlBoundParameter => true,
            SqlBoundCast cast => !cast.Target.IsDomain && cast.Casts.TrueForAll(c => c is null || SqlStandardCasts.Contains(c)) &&
                SpatialArgument(cast.Operand),
            SqlBoundUnary unary => SpatialArgument(unary.Operand),
            SqlBoundCall { Function: SqlBuiltinScalarFunction { Volatility: SqlFunctionVolatility.Immutable } } call
                => call.Arguments.TrueForAll(SpatialArgument),
            _ => false,
        };
    }

    private static bool SafeResidual(SqlBoundExpression term, IReadOnlyList<SqlCatalogColumn> columns)
    {
        if (term is SqlBoundIsNull { Operand: SqlBoundColumn } or SqlBoundConstant { Value: bool or null }) { return true; }
        if (term is SqlBoundColumn flag) { return columns[flag.Ordinal].Type.Type == DatabaseType.Boolean; }
        if (term is SqlBoundBetween { IsNegated: false, LowOperand: SqlBoundColumn low, HighOperand: SqlBoundColumn high } between &&
            low.Ordinal == high.Ordinal)
        {
            var type = columns[low.Ordinal].Type.Type;
            return MatchesType(between.Low, type) && MatchesType(between.High, type);
        }
        if (term is not SqlBoundBinary { Operator: SqlBinaryOperator.Equal or SqlBinaryOperator.NotEqual or
            SqlBinaryOperator.GreaterThan or SqlBinaryOperator.GreaterOrEqual or SqlBinaryOperator.LessThan or SqlBinaryOperator.LessOrEqual } comparison)
        { return false; }
        var column = comparison.Left as SqlBoundColumn ?? comparison.Right as SqlBoundColumn;
        if (column is null) { return false; }
        var other = ReferenceEquals(column, comparison.Left) ? comparison.Right : comparison.Left;
        return MatchesType(other, columns[column.Ordinal].Type.Type);

        static bool MatchesType(SqlBoundExpression bound, DatabaseType type)
        {
            var value = bound switch { SqlBoundConstant c => c.Value, SqlBoundParameter p => p.Value, _ => null };
            return value is not null && SqlValue.FromObject(value).Type == type;
        }
    }

    private static IndexKeyRange SpatialInterval(SpatialKeyRange range)
        => new(IndexKey.FromUInt64(range.Start), IndexKey.FromUInt64(range.End), true, true);

    private static IEnumerable<IndexKey> SpatialTerms(SqlSpatialPath path, CancellationToken token)
        => path.Terms ?? EnumerateTerms(path, token);

    private static IEnumerable<IndexKey> EnumerateTerms(SqlSpatialPath path, CancellationToken token)
    {
        foreach (var range in path.Ranges)
        {
            foreach (var key in path.Posting.EnumerateTerms(SpatialInterval(range), cancellationToken: token)) { yield return key; }
        }
        if (path.Overflow)
        {
            token.ThrowIfCancellationRequested();
            yield return SqlSpatialIndex.Overflow;
        }
    }

    private IEnumerable<(SqlRowId Row, object?[] Values)> SpatialRows(
        SqlRelationSource source, SqlSpatialPath path, SqlStatementContext statement, CancellationToken token, bool target = false)
    {
        var table = source.Table!;
        var metrics = statement.Metrics;
        var work = metrics.Analysis(path);
        long budget = _definitions.StatementMemoryBudget;
        if (metrics.RemainingHashMemory(budget, 320) >= 320)
        {
            using var memory = new SqlDmlMemory(metrics, budget);
            var seen = new SortedSet<SqlRowId>();
            if (Collect(seen, memory))
            {
                metrics.AccessPath = "spatial:" + path.Index.Name;
                foreach (var row in FetchPostings(source, seen, statement, token, target)) { yield return row; }
                yield break;
            }
        }
        // No row has escaped yet. Release all workspace before restarting.
        metrics.AccessPath = "scan";
        if (work is not null) { work.SpatialFallbacks++; }
        foreach (var row in Scan(source, statement, token, target: target)) { yield return row; }

        bool Collect(SortedSet<SqlRowId> seen, SqlDmlMemory memory)
        {
            foreach (var key in SpatialTerms(path, token))
            {
                if (!Read(key, key.Equals(SqlSpatialIndex.Overflow), seen, memory)) { return false; }
            }
            return true;
        }

        bool Read(IndexKey key, bool overflow, SortedSet<SqlRowId> seen, SqlDmlMemory memory)
        {
            var cursor = path.Posting.OpenCursor(statement.Snapshot, key);
            try
            {
                while (cursor.MoveNextAsync(token).GetAwaiter().GetResult())
                {
                    if (overflow && work is not null) { work.Candidates++; }
                    var reference = new SqlRowId(cursor.CurrentEntryReference);
                    if (seen.Contains(reference)) { continue; }
                    if (metrics.RemainingHashMemory(budget, 64) < 64) { return false; }
                    memory.Reserve(64);
                    seen.Add(reference);
                }
            }
            finally { cursor.DisposeAsync().GetAwaiter().GetResult(); }
            return true;
        }
    }
}
