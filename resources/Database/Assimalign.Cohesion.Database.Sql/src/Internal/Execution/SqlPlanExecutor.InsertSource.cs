using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Storage;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal sealed partial class SqlPlanExecutor
{
    private async IAsyncEnumerable<object?[]> ReadInsertSourceAsync(SqlInsertSelectPlan insert, SqlInsertBatch batch,
        SqlStatementContext statement,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var plan = insert.Source;
        // Read the whole source first if it could see our writes or interleave sequence draws.
        bool lazily = insert.StreamSource && !(insert.CallsSequences && WriteCallsSequences(insert));
        if (lazily && RecursiveState is not null)
        {
            await foreach (var row in ReadRecursiveQueryAsync(plan, _subqueryValues, statement, cancellationToken).ConfigureAwait(false))
            { cancellationToken.ThrowIfCancellationRequested(); yield return row; }
            yield break;
        }
        var owner = statement.ExecutionSession;
        bool spills = lazily && CanExecuteSpillSelect(plan, owner);
        if (spills)
        {
            statement = statement.WithSession(owner!);
            SqlJsonPathExecution.SetAside(statement.Metrics, owner!);
        }
        var parent = _subqueryValues;
        List<SqlSubqueryValues>? frames = null;
        try
        {
            // Frames must stay live across yields, including the last row of a subquery.
            while (lazily)
            {
                ContainsLike |= plan.ContainsLike;
                if (plan is SqlWithPlan with)
                {
                    foreach (var relation in with.Relations)
                    { await MaterializeRelationAsync(relation, statement, cancellationToken).ConfigureAwait(false); }
                    plan = with.Input;
                    continue;
                }
                var queries = plan switch
                {
                    SqlSubqueryPlan p => p.Queries,
                    SqlCorrelatedSubqueryPlan p => p.Queries,
                    _ => null,
                };
                if (queries is null) { break; }
                var frame = CreateSubqueryFrame(queries, queries.Exists(query => query.IsDeferred));
                (frames ??= []).Add(frame);
                _subqueryValues = frame;
                await FillSubqueryFrameAsync(frame, queries, statement, spills, cancellationToken).ConfigureAwait(false);
                var access = DeferredAccess(plan);
                plan = plan is SqlSubqueryPlan subquery ? subquery.Input : ((SqlCorrelatedSubqueryPlan)plan).Input;
                plan = ChooseDeferred(plan, access, frame, statement, cancellationToken);
                if (frame.HasRowCounts) { await PrepareSubqueryCountsAsync(plan, statement, cancellationToken).ConfigureAwait(false); }
            }

            bool correlated = _subqueryValues is { HasCorrelatedQueries: true };
            // Only the path that consumes the rows may evaluate LIMIT and OFFSET.
            // The SELECT root evaluates them itself, and either can call nextval.
            if (lazily && plan is SqlSelectPlan { IsDistinct: false } scan &&
                TryOpenInsertScan(scan, correlated, statement, cancellationToken, out var candidates))
            {
                scan = (SqlSelectPlan)InitializeWindow(scan, cancellationToken);
                long skip = scan.Offset?.Count ?? 0, remaining = scan.Limit?.Count ?? long.MaxValue;
                if (remaining == 0) { yield break; }
                var evaluator = ExecutionEvaluator(_subqueryValues, cancellationToken);
                foreach (var (_, values) in candidates)
                {
                    var output = correlated
                        ? await ReadCorrelatedInsertRowAsync(values, scan, evaluator, statement, cancellationToken).ConfigureAwait(false)
                        : evaluator.Matches(scan.Where, values)
                            ? ProjectRow(values, scan.Projections, evaluator, cancellationToken) : null;
                    if (output is null) { continue; }
                    if (skip > 0) { skip--; continue; }
                    yield return output;
                    if (--remaining == 0) { yield break; }
                }
            }
            else if (lazily && plan is SqlJoinPlan { IsDistinct: false, OrderBy.Count: 0 } join &&
                CanPipelineJoinOutput(join))
            {
                join = (SqlJoinPlan)InitializeWindow(join, cancellationToken);
                long skip = join.Offset?.Count ?? 0, remaining = join.Limit?.Count ?? long.MaxValue;
                if (remaining == 0) { yield break; }
                var (derived, derivedBytes) = await PrepareJoinInputsAsync(join, statement, cancellationToken).ConfigureAwait(false);
                try
                {
                    var shared = new bool[join.Columns.Count];
                    var evaluator = ExecutionEvaluator(_subqueryValues, cancellationToken, shared);
                    await foreach (var values in EnumerateRetentionJoinRowsAsync(join, statement, shared, derived,
                        evaluator, cancellationToken, spills ? owner : null).ConfigureAwait(false))
                    {
                        if (join.Tree is null && !evaluator.Matches(join.Where, values)) { continue; }
                        var output = ProjectRow(values, join.Projections, evaluator, cancellationToken);
                        if (skip > 0) { skip--; continue; }
                        yield return output;
                        if (--remaining == 0) { yield break; }
                    }
                }
                finally { ReleaseSelectMemory(ref derivedBytes); }
            }
            else
            {
                var result = await ExecuteRootAsync(plan, statement, cancellationToken, owner).ConfigureAwait(false);
                if (result is SqlSpilledResultSet spilled)
                {
                    await using var reader = spilled;
                    foreach (var row in spilled.ReadValues(statement.Metrics, _definitions.StatementMemoryBudget,
                        cancellationToken, rawValues: true))
                    {
                        yield return row;
                    }
                    yield break;
                }
                var materialized = (SqlMaterializedResultSet)result;
                // A SELECT root releases its result at handoff. Admit the unread rows
                // here and give back each slot as the batch takes its row.
                foreach (var row in materialized.Rows)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    ReserveSelectRow(ref batch.Source, row);
                }
                for (int index = 0; index < materialized.Rows.Count; index++)
                {
                    var row = materialized.Rows[index];
                    long bytes = batch.Source.RemoveRow(row);
                    statement.Metrics.ReleasePlainSelectMemory(bytes);
                    batch.Source.Bytes -= bytes;
                    materialized.ClearRow(index);
                    yield return row;
                }
            }
        }
        finally
        {
            for (int index = (frames?.Count ?? 0) - 1; index >= 0; index--)
            {
                frames![index].ClearCorrelated(null);
                frames[index].ReleaseMemory(RecursiveState?.Memory);
            }
            _subqueryValues = parent;
        }
    }

    private bool TryOpenInsertScan(SqlSelectPlan plan, bool correlated, SqlStatementContext statement,
        CancellationToken cancellationToken, out IEnumerable<((PageId PageId, int SlotIndex) Location, object?[] Values)> rows)
    {
        rows = [];
        if (!correlated && (plan.Access is SqlCoveredIndexPath covered ? covered.Seek : plan.Access) is SqlOrderedIndexPath ordered)
        {
            if (!TryResolveOrderedTree(plan, ordered, statement, out var tree)) { return false; }
            rows = plan.Access is SqlCoveredIndexPath leaf
                ? ReadCoveredAccess(plan.Source, leaf, statement, cancellationToken)
                : SeekRows(plan.Source, ordered, tree, statement, cancellationToken);
            return true;
        }
        if (plan.OrderBy.Count != 0 || plan.Access is SqlFullTextPath { TopK: true }) { return false; }
        rows = EnumerateRows(plan.Source, plan.Access, statement, cancellationToken);
        return true;
    }

    // A sequence call in WHERE shares a row with the projection only for a sequence projection.
    private async ValueTask<object?[]?> ReadCorrelatedInsertRowAsync(object?[] source, SqlSelectPlan scan,
        SqlExpressionEvaluator evaluator, SqlStatementContext statement, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        bool sequences = HasSequenceProjection(scan.Projections);
        using var candidate = sequences ? SqlSequenceExecution.Current?.BeginRow() : null;
        await PrepareSubqueriesAsync(scan.Where, source, statement, cancellationToken).ConfigureAwait(false);
        if (!evaluator.Matches(scan.Where, source)) { return null; }
        using var selected = sequences ? null : SqlSequenceExecution.Current?.BeginRow();
        return await ProjectCorrelatedRowAsync(source, scan.Projections, evaluator, statement, sequences,
            cancellationToken).ConfigureAwait(false);
    }
}
