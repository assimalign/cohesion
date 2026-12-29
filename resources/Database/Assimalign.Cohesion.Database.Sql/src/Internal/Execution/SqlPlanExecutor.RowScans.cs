using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Execution;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal sealed partial class SqlPlanExecutor
{
    // Prepare the argument vector once for an independent function. Nested loops
    // rewind the cursor over those same values, including volatile operands.
    private Task<List<object?[]>> PrepareJoinRelationAsync(SqlDerivedRelation relation,
        SqlStatementContext statement, CancellationToken token)
        => relation.Query is SqlRowScanPlan { StreamsRows: true } scan
            ? EvaluateScanInputsAsync(scan, _subqueryValues, statement, token)
            : MaterializeRelationAsync(relation, statement, token);

    private async Task<List<object?[]>> EvaluateScanInputsAsync(SqlRowScanPlan scan, SqlSubqueryValues? parent,
        SqlStatementContext statement, CancellationToken token)
    {
        var previous = _subqueryValues;
        var frame = scan.Queries.Count == 0 ? null : SqlSubqueryValues.WithMemory(parent, scan.Queries[0].ScopeId,
            scan.Queries, true, statement.Metrics, _definitions.StatementMemoryBudget, ownStatementValues: true);
        SqlSelectMemory retained = default;
        try
        {
            _subqueryValues = frame ?? parent;
            var evaluator = ExecutionEvaluator(_subqueryValues, token, transactionTimestamp: statement.TransactionStart);
            var result = new List<object?[]>();
            foreach (var row in scan.Rows)
            {
                token.ThrowIfCancellationRequested();
                var values = new object?[row.Length];
                for (int i = 0; i < row.Length; i++)
                {
                    if (frame is not null) { await PrepareSubqueriesAsync(row[i], [], statement, token).ConfigureAwait(false); }
                    values[i] = evaluator.Evaluate(row[i], []);
                }
                if (scan.Name is null) { ReserveSelectRow(ref retained, values); }
                result.Add(values);
            }
            return result;
        }
        finally
        {
            _subqueryValues = previous;
            ReleaseSelectMemory(ref retained);
            frame?.ClearCorrelated(RecursiveState?.Memory);
            frame?.ReleaseMemory(RecursiveState?.Memory);
        }
    }

    private static IEnumerable<object?[]> ScanFunction(SqlRowScanPlan scan, object?[] arguments,
        SqlSubqueryValues? frame, SqlStatementContext statement, CancellationToken token)
        => scan.JsonTable is { } table
            ? SqlExpressionEvaluator.ForExecution(frame, token, transactionStart: statement.TransactionStart)
                .ScanJsonTable(table, scan.Columns.Length, arguments, scan.Queries.Count != 0)
            : ScanSeries(scan, arguments, token);

    private static IEnumerable<object?[]> ScanSeries(SqlRowScanPlan scan, object?[] arguments, CancellationToken token)
    {
        if (scan.Strict && Array.IndexOf(arguments, null) >= 0) { yield break; }
        long position = 0;
        foreach (var value in scan.Builtin!.Scan(arguments, token))
        {
            token.ThrowIfCancellationRequested();
            if (scan.Ordinality && position == long.MaxValue)
            { throw new SqlExecutionException("CS02092", ErrorMessages.SeriesOverflow); }
            if (scan.Builtin.Outputs.Length > 1)
            {
                var row = (object?[])value!;
                if (scan.Ordinality)
                {
                    Array.Resize(ref row, row.Length + 1);
                    row[^1] = ++position;
                }
                yield return row;
            }
            else { yield return scan.Ordinality ? [value, ++position] : [value]; }
        }
    }

    private async IAsyncEnumerable<object?[]> ReadRecursiveScanAsync(SqlRowScanPlan scan, SqlSubqueryValues? frame,
        SqlStatementContext statement, [EnumeratorCancellation] CancellationToken token)
    {
        if (scan.StreamsRows)
        {
            var inputs = await EvaluateScanInputsAsync(scan, frame, statement, token).ConfigureAwait(false);
            foreach (var row in ScanFunction(scan, inputs[0], frame, statement, token)) { yield return row; }
            yield break;
        }
        await using var result = (SqlMaterializedResultSet)await ExecuteRowScanAsync(scan, frame, statement, token).ConfigureAwait(false);
        long retained = AdmitSelectResult(result, token);
        try
        {
            foreach (var row in result.Rows) { token.ThrowIfCancellationRequested(); yield return row; }
        }
        finally { ReleaseSelectMemory(ref retained); }
    }

    // VALUES and the single SELECT in an SQL function use the existing derived
    // table lifetime. Only the parameter frame crosses the definition boundary.
    private async Task<DatabaseResult> ExecuteRowScanAsync(SqlRowScanPlan scan, SqlSubqueryValues? parent,
        SqlStatementContext statement, CancellationToken token)
    {
        var projections = scan.Columns.MapToArray((column, index) => new SqlProjection(column.Name, index, null, column.Type.Type)
        { IsNullable = column.IsNullable, MaxLength = column.Type.MaxLength, ElementType = column.Type.ElementType?.Type });
        var inputs = await EvaluateScanInputsAsync(scan, parent, statement, token).ConfigureAwait(false);
        if (scan.Name is null) { return MaterializeProjected(projections, inputs); }
        var arguments = inputs[0];
        if (scan.Strict && Array.IndexOf(arguments, null) >= 0) { return MaterializeProjected(projections, []); }
        var body = scan.Body!;
        var parameters = new SqlSubqueryValues(scope: body.ScopeId);
        parameters.BeginRow(arguments);
        var executor = CreateQueryChild();
        executor._subqueryValues = parameters;
        executor.ContainsLike = true;
        SqlSelectMemory output = default;
        long resultBytes = 0;
        try
        {
            ReserveSelectRow(ref output, arguments, overhead: 512);
            await using var result = (DatabaseResultSet)await executor.ExecuteRootAsync(body.Query, statement, token,
                statement.Session).ConfigureAwait(false);
            resultBytes = result is SqlSpilledResultSet spilled
                ? spilled.ReserveReader(statement.Metrics, _definitions.StatementMemoryBudget, converting: true)
                : AdmitSelectResult(result, token);
            var rows = new List<object?[]>();
            await foreach (var row in result.GetRowsAsync(token).ConfigureAwait(false))
            {
                token.ThrowIfCancellationRequested();
                var values = new object?[scan.Columns.Length];
                for (int i = 0; i < row.FieldCount; i++)
                {
                    var value = SqlMaterializedRow.ReadValue(row, i, result.Columns[i].Type);
                    values[i] = SqlBinaryValue.CopyShared(SqlCastConverter.Convert(value, scan.Conversions![i], token));
                }
                if (scan.Ordinality) { values[^1] = rows.Count + 1L; }
                ReserveSelectRow(ref output, values);
                rows.Add(values);
            }
            return MaterializeProjected(projections, rows);
        }
        finally { ReleaseSelectMemory(ref output); ReleaseSelectMemory(ref resultBytes); }
    }

    private static bool HasStreamingFunction(SqlJoinPlan plan)
    {
        for (int i = 0; i < plan.Bindings.Count; i++)
        { if (plan.Bindings[i].Source.Derived?.Query is SqlRowScanPlan { StreamsRows: true }) { return true; } }
        return false;
    }

    // COUNT(*) of a single unrestricted integer range has exact cardinality.
    // No predicate, grouping expression, argument or projected expression can
    // be skipped by this shortcut. Filtered counts use the ordinary group stream.
    private static bool CanCountFunction(SqlGroupPlan group)
        => group is { Keys.Count: 0, Having: null, OrderBy.Count: 0, IsDistinct: false,
            Projections: [{ Value: SqlBoundSlot { Ordinal: 0 } }],
            Aggregates: [{ Function: SqlCountFunction, Arguments.Length: 0, Filter: null, OrderBy.Count: 0 }],
            Input: SqlJoinPlan { Where: null, Steps.Count: 0,
                Bindings: [{ Source.Derived.Query: SqlRowScanPlan { Builtin.Count: not null } }] } };

    private async Task<DatabaseResult> CountFunctionAsync(SqlGroupPlan group, SqlStatementContext statement, CancellationToken token)
    {
        var source = (SqlJoinPlan)group.Input;
        var scan = (SqlRowScanPlan)source.Bindings[0].Source.Derived!.Query;
        var inputs = await EvaluateScanInputsAsync(scan, _subqueryValues, statement, token).ConfigureAwait(false);
        var arguments = inputs[0];
        long count = scan.Strict && Array.IndexOf(arguments, null) >= 0 ? 0 : scan.Builtin!.Count!(arguments);
        if (statement.Metrics.Analysis(source) is { } work)
        {
            work.Candidates += count;
            statement.Metrics.Analysis(source.Bindings[0])!.Candidates += count;
        }
        var rows = ApplyRowWindow([[count]], group.Limit, group.Offset);
        var window = SqlWindowMemory.TakeOutput(_metrics, group.Projections);
        if (rows.Count != 0) { window?.Retain(rows[0]); }
        return MaterializeProjected(group.Projections, rows);
    }
}
