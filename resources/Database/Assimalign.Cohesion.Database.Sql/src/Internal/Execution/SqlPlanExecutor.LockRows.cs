using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Sql.Language;
using Assimalign.Cohesion.Database.Transactions;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal sealed partial class SqlPlanExecutor
{
    private const int maximumLockedRows = 10_000;

    // The mark is independent of user values. Equal rows and aliases of the
    // same table must retain the identity of the exact version that qualified.
    private readonly record struct RowMark(ulong Location, TransactionSequence Writer);

    private IEnumerable<object?[]> ReadMarkedRows(SqlCatalogTable table, SqlAccessPath access,
        SqlStatementContext statement, CancellationToken cancellationToken)
    {
        foreach (var (location, values, writer) in EnumerateDmlTargetRows(table, access, statement, cancellationToken))
        {
            var marked = new object?[values.Length + 1];
            values.CopyTo(marked, 0);
            marked[^1] = new RowMark(SqlRecordLocation.Pack(location.PageId, location.SlotIndex), writer);
            yield return marked;
        }
    }

    private async Task<DatabaseResult> ExecuteLockRowsAsync(SqlLockRowsPlan plan, SqlStatementContext statement,
        CancellationToken cancellationToken)
    {
        var input = (SqlRelationPlan)InitializeWindow(plan.Input, cancellationToken);
        var (where, ordering, limit, offset) = input is SqlSelectPlan scan
            ? (scan.Where, scan.OrderBy, scan.Limit, scan.Offset)
            : JoinClauses((SqlLockJoinPlan)input);
        var locks = statement.Coordinator.LockManager;
        var owner = statement.Transaction.Sequence;
        var intent = plan.Clause.IsUpdate ? LockMode.IntentExclusive : LockMode.IntentShared;
        var tables = new List<SqlCatalogTable>(plan.Targets.Count);
        foreach (var target in plan.Targets) { tables.Add(target.Table); }
        foreach (var table in SortForLocking(tables))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var resource = LockResource.Object(table.ObjectId);
            if (plan.Clause.WaitPolicy == SqlLockWaitPolicy.NoWait)
            {
                if (!locks.TryAcquire(owner, resource, intent)) { throw Unavailable(table); }
            }
            else { await AcquireReadLockAsync(statement, resource, intent, cancellationToken).ConfigureAwait(false); }
            EnsureCurrentDefinition(table);
        }

        if (input is SqlSelectPlan { Access: SqlOrderedIndexPath ordered } indexed &&
            TryResolveSeekTree(indexed.Table, ordered.Index, out _))
        { ordering = []; }
        // SKIP needs the ordered suffix beyond the usual top-N heap. Finish
        // closes every input and releases its cursor before the first row wait.
        bool skip = plan.Clause.WaitPolicy == SqlLockWaitPolicy.SkipLocked;
        var projections = plan.OutputProjections;
        if (limit?.Count == 0) { return MaterializeProjected(projections, []); }
        var shared = input is SqlJoinPlan ? new bool[plan.OutputColumns.Count] : null;
        var evaluator = ExecutionEvaluator(_subqueryValues, cancellationToken, shared);
        int width = plan.OutputColumns.Count;
        var orderedOutputs = ordering.Count == 0 ? null : OutputSlots(input is SqlSelectPlan single
            ? single.OrderByProjections : ((SqlJoinPlan)input).OrderByProjections);
        if (orderedOutputs is not null && OrderingUsesSequence(projections, orderedOutputs))
        {
            // NEXT VALUE FOR shares one value across projections of the same
            // row. Keep sequence outputs together in projection order.
            var slots = new HashSet<int>();
            for (int i = 0; i < projections.Count; i++)
            {
                if (orderedOutputs.Contains(i) || ContainsSequenceCall(projections[i].Value)) { slots.Add(i); }
            }
            orderedOutputs = slots;
        }
        using var collector = new SqlRowCollector(ordering, _subqueryValues, skip ? null : limit, offset,
            cancellationToken, statement.Metrics, SelectBufferBudget);
        await foreach (var source in LockInputsAsync(input, shared, statement, cancellationToken).ConfigureAwait(false))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (statement.Metrics.Analysis(plan.Input) is { } work) { work.Candidates++; }
            await PrepareSubqueriesAsync(where, source, statement, cancellationToken).ConfigureAwait(false);
            if (!evaluator.Matches(where, source)) { continue; }
            // A sequence independent of sorting must never advance for a skipped row.
            var candidate = source;
            if (orderedOutputs is { Count: > 0 })
            {
                foreach (int i in orderedOutputs)
                { await PrepareSubqueriesAsync(projections[i].Value, source, statement, cancellationToken).ConfigureAwait(false); }
                using var rowScope = SqlSequenceExecution.Current?.BeginRow();
                candidate = OrderingRow(source[..width], projections, orderedOutputs, evaluator, cancellationToken);
                Array.Resize(ref candidate, candidate.Length + plan.Targets.Count);
                Array.Copy(source, width, candidate, width + projections.Count, plan.Targets.Count);
            }
            var keys = new object?[ordering.Count];
            for (int i = 0; i < keys.Length; i++)
            {
                await PrepareSubqueriesAsync(ordering[i].Key, candidate, statement, cancellationToken).ConfigureAwait(false);
                keys[i] = evaluator.Evaluate(ordering[i].Key, candidate);
            }
            collector.Add(candidate, keys);
            if (collector.IsComplete) { break; }
        }
        var candidates = collector.Finish(resolveEmptyCollations: false);
        long bytes = AdmitSelectRows(candidates, cancellationToken);
        try
        {
            var acquired = new Dictionary<LockResource, (SqlCatalogTable Table, RowMark Row)>();
            var keysToReturn = new List<object?[]>();
            foreach (var candidate in candidates)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (statement.Metrics.Analysis(plan) is { } work) { work.Candidates++; }
                // Refuse excess keys before a wait. With SKIP the entire
                // candidate can still fall away, even on its last binding.
                bool nearLimit = acquired.Count + plan.Targets.Count > maximumLockedRows;
                if (nearLimit && !skip)
                { CheckLockCount(plan, candidate, acquired); }
                if (!await LockCandidateAsync(plan, candidate, acquired, statement, cancellationToken).ConfigureAwait(false))
                { continue; }
                if (nearLimit && skip)
                { CheckLockCount(plan, candidate, acquired); }
                for (int i = 0; i < plan.Targets.Count; i++)
                {
                    var target = plan.Targets[i].Table;
                    var mark = (RowMark)candidate[candidate.Length - plan.Targets.Count + i]!;
                    var key = LockResource.Entry(target.ObjectId, mark.Location);
                    if (acquired.TryAdd(key, (target, mark)))
                    {
                        if (RecursiveState is { } state) { state.Memory.Reserve(160); }
                        else { ReserveSelectMemory(ref bytes, 160); }
                    }
                }
                keysToReturn.Add(candidate);
                if (keysToReturn.Count == limit?.Count) { break; }
            }
            RevalidateLockedRows(plan.Clause, acquired, owner, cancellationToken);
            for (int i = 0; i < keysToReturn.Count; i++)
            {
                var row = keysToReturn[i];
                for (int j = 0; j < projections.Count; j++)
                {
                    if (orderedOutputs?.Contains(j) != true)
                    { await PrepareSubqueriesAsync(projections[j].Value, row, statement, cancellationToken).ConfigureAwait(false); }
                }
                var output = ProjectRow(row, projections, evaluator, cancellationToken, orderedOutputs, width);
                if (RecursiveState is { } state) { state.Memory.Retain(output); }
                else { ReserveSelectMemory(ref bytes, SqlSelectMemory.VectorBytes(output)); }
                keysToReturn[i] = output;
            }
            return MaterializeProjected(projections, keysToReturn);
        }
        finally { ReleaseSelectMemory(ref bytes); }

        static (SqlBoundExpression?, IReadOnlyList<SqlBoundOrdering>, SqlRowCount?, SqlRowCount?) JoinClauses(SqlJoinPlan join)
            => (join.Where, join.OrderBy, join.Limit, join.Offset);
    }

    private async IAsyncEnumerable<object?[]> LockInputsAsync(SqlRelationPlan input, bool[]? shared,
        SqlStatementContext statement, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        if (input is SqlSelectPlan scan)
        {
            foreach (var row in ReadMarkedRows(scan.Table, scan.Access, statement, cancellationToken))
            { yield return row; }
            yield break;
        }
        var join = (SqlLockJoinPlan)input;
        var (derived, bytes) = await PrepareJoinInputsAsync(join, statement, cancellationToken).ConfigureAwait(false);
        try
        {
            await foreach (var row in EnumerateJoinRowsAsync(join, statement, shared!, cancellationToken, derived,
                streamRoot: true).ConfigureAwait(false))
            { yield return row; }
        }
        finally { ReleaseSelectMemory(ref bytes); }
    }

    private static void CheckLockCount(SqlLockRowsPlan plan, object?[] row,
        Dictionary<LockResource, (SqlCatalogTable Table, RowMark Row)> acquired)
    {
        var additional = new HashSet<LockResource>();
        for (int i = 0; i < plan.Targets.Count; i++)
        {
            var mark = (RowMark)row[row.Length - plan.Targets.Count + i]!;
            var key = LockResource.Entry(plan.Targets[i].Table.ObjectId, mark.Location);
            if (!acquired.ContainsKey(key) && additional.Add(key) && acquired.Count + additional.Count > maximumLockedRows)
            { throw new SqlExecutionException("CS04078", string.Format(CultureInfo.CurrentCulture, ErrorMessages.LockRowsLimit, maximumLockedRows)); }
        }
    }

    private static async ValueTask AcquireReadLockAsync(SqlStatementContext statement, LockResource resource,
        LockMode mode, CancellationToken cancellationToken)
    {
        var context = statement.Transaction;
        var locks = statement.Coordinator.LockManager;
        var pending = locks.AcquireAsync(context.Sequence, resource, mode, cancellationToken);
        // Host rollback may finish between scanning and enqueuing. An earlier
        // ReleaseAll cannot have observed this request. End it before awaiting.
        if (context.State != TransactionState.Active) { locks.ReleaseAll(context.Sequence); }
        await pending.ConfigureAwait(false);
        if (context.State != TransactionState.Active)
        { throw new TransactionAbortedException(ErrorMessages.TransactionOperationsAborted); }
    }

    private static async ValueTask<bool> LockCandidateAsync(SqlLockRowsPlan plan, object?[] candidate,
        Dictionary<LockResource, (SqlCatalogTable Table, RowMark Row)> acquired, SqlStatementContext statement,
        CancellationToken cancellationToken)
    {
        var context = statement.Transaction;
        var coordinator = statement.Coordinator;
        var locks = coordinator.LockManager;
        var mode = plan.Clause.IsUpdate ? LockMode.Exclusive : LockMode.Shared;
        // A joined candidate is all-or-nothing. A later busy target must
        // also undo an upgrade of an earlier, already shared target.
        var marker = plan.Targets.Count > 1 && plan.Clause.WaitPolicy == SqlLockWaitPolicy.SkipLocked
            ? await coordinator.CreateSavepointAsync(context, cancellationToken).ConfigureAwait(false) : null;
        for (int i = 0; i < plan.Targets.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var table = plan.Targets[i].Table;
            var row = (RowMark)candidate[candidate.Length - plan.Targets.Count + i]!;
            var resource = LockResource.Entry(table.ObjectId, row.Location);
            if (acquired.ContainsKey(resource)) { continue; }
            if (plan.Clause.WaitPolicy == SqlLockWaitPolicy.Wait)
            { await AcquireReadLockAsync(statement, resource, mode, cancellationToken).ConfigureAwait(false); }
            else if (!locks.TryAcquire(context.Sequence, resource, mode))
            {
                if (plan.Clause.WaitPolicy == SqlLockWaitPolicy.NoWait) { throw Unavailable(table); }
                if (marker is not null)
                {
                    await coordinator.RollbackToSavepointAsync(context, marker).ConfigureAwait(false);
                    await coordinator.ReleaseSavepointAsync(context, marker).ConfigureAwait(false);
                }
                return false;
            }
        }
        if (marker is not null) { await coordinator.ReleaseSavepointAsync(context, marker).ConfigureAwait(false); }
        return true;
    }

    private static SqlExecutionException Unavailable(SqlCatalogTable table)
        => new("CS04077", string.Format(CultureInfo.CurrentCulture, ErrorMessages.LockRowsUnavailable, table.Schema, table.Name));

    private void RevalidateLockedRows(SqlLockingClause clause, Dictionary<LockResource, (SqlCatalogTable Table, RowMark Row)> acquired,
        TransactionSequence owner, CancellationToken cancellationToken)
    {
        // The snapshot pin protects the old slot. Take the same gate as apply
        // without enrolling this read as a durable writer. Never await here.
        using var gate = TransactionCheckpointInterlock.ForStorage(_storage).Enter("LockRows",
            unchecked((long)owner.Value), cancellationToken);
        foreach (var (key, (table, row)) in acquired)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (page, slot) = SqlRecordLocation.Unpack(row.Location);
            var (writer, deleter) = ReadVersionStamps(table, page, slot);
            if (writer != row.Writer || deleter != TransactionSequence.None && deleter != owner)
            {
                // NOWAIT and SKIP LOCKED never wait, so the statement begins again without the row.
                throw SqlExecutionException.SerializationFailure(new SqlWriteConflictException(
                    string.Format(CultureInfo.CurrentCulture, ErrorMessages.DmlTargetVersionChanged, table.Schema, table.Name),
                    clause.WaitPolicy == SqlLockWaitPolicy.Wait ? key : null, clause.IsUpdate ? LockMode.Exclusive : LockMode.Shared));
            }
        }
    }
}
