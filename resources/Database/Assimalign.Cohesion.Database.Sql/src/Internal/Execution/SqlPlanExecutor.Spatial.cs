using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;

using Assimalign.Cohesion.Database.Indexing;
using Assimalign.Cohesion.Database.Sql.Catalog;
using Assimalign.Cohesion.Database.Sql.Language;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Types;
using Assimalign.Cohesion.Database.Types.Spatial;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal sealed partial class SqlPlanExecutor
{
    private static bool SpatialTerm(SqlBoundExpression term) => term is
        SqlBoundCall { Function: SqlBuiltinScalarFunction { Name: "ST_INTERSECTS" or "ST_CONTAINS" or "ST_WITHIN" or "ST_COVERS" or "ST_DWITHIN" } }
        or SqlBoundBinary { Operator: SqlBinaryOperator.DoubleAmpersand };

    private static bool MayUseSpatial(SqlBoundExpression? where)
    {
        if (where is SqlBoundLogical { IsOr: false } logical)
        {
            RuntimeHelpers.EnsureSufficientExecutionStack();
            foreach (var part in logical.Operands) { if (MayUseSpatial(part)) { return true; } }
            return false;
        }
        return where is not null && SpatialTerm(where);
    }

    private SqlAccessPath? SpatialAccess(SqlSelectPlan select, SqlStatementContext statement, CancellationToken token)
    {
        if (!MayUseSpatial(select.Where)) { return null; }
        var table = select.Table;
        var indexes = _catalog.GetPlanningIndexes(table.ObjectId);
        int i = 0;
        while (i < indexes.Count && indexes[i].Spatial is null) { i++; }
        if (i == indexes.Count) { return null; }
        if (!_catalog.TryGetTable(table.Schema, table.Name, out var current) || !ReferenceEquals(current, table))
        { return Exact("table definition changed"); }

        SqlSpatialPath? selected = null;
        foreach (var term in SqlPredicateImplication.Conjuncts(select.Where!))
        {
            // A skipped row must not hide an error in another conjunct.
            if (!SpatialTerm(term))
            {
                if (SafeResidual(term, table)) { continue; }
                return Exact("another conjunct requires row evaluation");
            }
            var call = term as SqlBoundCall;
            var binary = term as SqlBoundBinary;
            var left = call?.Arguments[0] ?? binary!.Left;
            var right = call?.Arguments[1] ?? binary!.Right;
            var input = left as SqlBoundColumn ?? right as SqlBoundColumn;
            if (input is null || (uint)input.Ordinal >= (uint)table.Columns.Count)
            { return Exact("no direct column operand"); }
            var column = table.Columns[input.Ordinal];
            var index = indexes.FirstOrDefault(candidate => candidate.Spatial is not null &&
                candidate.ColumnNames[0].Equals(column.Name, StringComparison.OrdinalIgnoreCase));
            if (index?.Spatial is not { } spatial) { return Exact("column has no spatial index"); }
            if (selected is not null && selected.Index != index) { return Exact("different spatial columns require row evaluation"); }
            if (binary is not null && column.Type.Type == DatabaseType.Geography)
            { return Exact("geography && supports only points and empties"); }

            int argument = ReferenceEquals(input, left) ? 1 : 0;
            var operand = argument == 1 ? right : left;
            if (!SpatialArgument(operand) || call is not null && call.Arguments.Skip(2).Any(value => !SpatialArgument(value)))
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
            catch (DatabaseException) { return Exact("invalid spatial argument"); }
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
        SqlScanPath? Exact(string reason) => select.Access is SqlScanPath ? new() { SpatialReason = reason } : null;

        static object? Argument(SqlBoundCall call, int index, SqlExpressionEvaluator evaluator)
        {
            var value = SqlValue.FromArgument(evaluator.Evaluate(call.Arguments[index], []), call.Function, index);
            if (value.IsNull) { return null; }
            return SqlFunctionResolver.Coerce(value, call.Function.ParameterAt(index).Storage.Type, call.Function, index).ToObject();
        }
    }

    private static bool SpatialArgument(SqlBoundExpression expression)
    {
        RuntimeHelpers.EnsureSufficientExecutionStack();
        return expression switch
        {
            SqlBoundConstant or SqlBoundParameter => true,
            SqlBoundCast cast => !cast.Target.IsDomain && cast.Casts.All(c => c is null || SqlStandardCasts.Contains(c)) &&
                SpatialArgument(cast.Operand),
            SqlBoundUnary unary => SpatialArgument(unary.Operand),
            SqlBoundCall { Function: SqlBuiltinScalarFunction { Volatility: SqlFunctionVolatility.Immutable } } call
                => call.Arguments.All(SpatialArgument),
            _ => false,
        };
    }

    private static bool SafeResidual(SqlBoundExpression term, SqlCatalogTable table)
    {
        if (term is SqlBoundIsNull { Operand: SqlBoundColumn } or SqlBoundConstant { Value: bool or null }) { return true; }
        if (term is SqlBoundColumn flag) { return table.Columns[flag.Ordinal].Type.Type == DatabaseType.Boolean; }
        if (term is not SqlBoundBinary { Operator: SqlBinaryOperator.Equal or SqlBinaryOperator.NotEqual or
            SqlBinaryOperator.GreaterThan or SqlBinaryOperator.GreaterOrEqual or SqlBinaryOperator.LessThan or SqlBinaryOperator.LessOrEqual } comparison)
        { return false; }
        var column = comparison.Left as SqlBoundColumn ?? comparison.Right as SqlBoundColumn;
        if (column is null) { return false; }
        var other = ReferenceEquals(column, comparison.Left) ? comparison.Right : comparison.Left;
        var value = other switch { SqlBoundConstant c => c.Value, SqlBoundParameter p => p.Value, _ => null };
        return value is not null && SqlValue.FromObject(value).Type == table.Columns[column.Ordinal].Type.Type;
    }

    private IEnumerable<((PageId PageId, int SlotIndex) Location, object?[] Values)> SpatialRows(
        SqlCatalogTable table, SqlSpatialPath path, SqlStatementContext statement, CancellationToken token)
    {
        var metrics = statement.Metrics;
        var work = metrics.Analysis(path);
        long budget = _definitions.StatementMemoryBudget;
        if (metrics.RemainingHashMemory(budget, 320) >= 320)
        {
            using var memory = new SqlDmlMemory(metrics, budget);
            var seen = new SortedSet<ulong>();
            if (Collect(seen, memory))
            {
                metrics.AccessPath = "spatial:" + path.Index.Name;
                foreach (var row in FetchPostings(table, seen, statement, token)) { yield return row; }
                yield break;
            }
        }
        // No row has escaped yet. Release all workspace before restarting.
        metrics.AccessPath = "scan";
        if (work is not null) { work.SpatialFallbacks++; }
        foreach (var row in Scan(table, statement, token)) { yield return row; }

        bool Collect(SortedSet<ulong> seen, SqlDmlMemory memory)
        {
            foreach (var range in path.Ranges)
            {
                var interval = new IndexKeyRange(IndexKey.FromUInt64(range.Start), IndexKey.FromUInt64(range.End), true, true);
                foreach (var key in path.Posting.EnumerateTerms(interval, token))
                {
                    if (!Read(key, false, seen, memory)) { return false; }
                }
            }
            return !path.Overflow || Read(SqlSpatialIndex.Overflow, true, seen, memory);
        }

        bool Read(IndexKey key, bool overflow, SortedSet<ulong> seen, SqlDmlMemory memory)
        {
            var cursor = path.Posting.OpenCursor(statement.Snapshot, key);
            try
            {
                while (cursor.MoveNextAsync(token).GetAwaiter().GetResult())
                {
                    if (overflow && work is not null) { work.Candidates++; }
                    ulong reference = cursor.CurrentEntryReference;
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
