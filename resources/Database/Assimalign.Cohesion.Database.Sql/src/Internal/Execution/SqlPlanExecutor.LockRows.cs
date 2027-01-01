using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Indexing;
using Assimalign.Cohesion.Database.Sql.Language;
using Assimalign.Cohesion.Database.Transactions;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal sealed partial class SqlPlanExecutor
{
    private const int maximumLockedRows = 10_000;

    private static (SqlRowId Row, TransactionSequence Writer) LockTarget(SqlLockRowsPlan plan, int index, object?[] row)
    {
        var target = plan.Targets[index];
        int ordinal = plan.Input is SqlJoinPlan join
            ? join.Bindings[target.Binding].HiddenOrdinal : target.Table.Columns.Count;
        return SqlRowId.Read(row, ordinal);
    }

    private async Task<DatabaseResult> ExecuteLockRowsAsync(SqlLockRowsPlan plan, SqlStatementContext statement,
        CancellationToken cancellationToken)
    {
        var input = plan.Input;
        var (where, ordering, limit, offset) = input is SqlSelectPlan scan
            ? (scan.Where, scan.OrderBy, scan.Limit, scan.Offset)
            : JoinClauses((SqlJoinPlan)input);
        var locks = statement.Coordinator.LockManager;
        var owner = statement.Transaction.Sequence;
        var intent = plan.Clause.IsUpdate ? LockMode.IntentExclusive : LockMode.IntentShared;
        var tables = new List<SqlCatalogTable>(plan.Targets.Count);
        foreach (var target in plan.Targets)
        {
            tables.Add(target.Table);
        }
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
        bool skip = plan.Clause.WaitPolicy == SqlLockWaitPolicy.SkipLocked;
        var projections = plan.OutputProjections;
        var shared = input is SqlJoinPlan ? new bool[plan.OutputColumns.Count] : null;
        var evaluator = ExecutionEvaluator(_subqueryValues, cancellationToken, shared);
        int width = plan.OutputColumns.Count;
        if (input is SqlSelectPlan)
        {
            // A single table binds its ordering aliases after the SQL columns.
            // The lock reader puts them after the two hidden cells instead.
            width += SqlRowId.FrameCells;
            if (ordering.Exists(static order => order.Key is SqlBoundSlot))
            {
                ordering = ordering.MapToArray(static order => order.Key is SqlBoundSlot slot
                    ? order with { Key = new SqlBoundSlot(slot.Ordinal + SqlRowId.FrameCells) } : order);
            }
        }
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
        long bytes = 0;
        bool buffered = false;
        SqlSelectMemory retained = default;
        try
        {
            var acquired = new Dictionary<(ulong ObjectId, SqlRowId Row), (object Place, TransactionSequence Writer)>();
            var keysToReturn = new List<object?[]>();
            await foreach (var candidate in CandidatesAsync().ConfigureAwait(false))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (statement.Metrics.Analysis(plan) is { } work) { work.Candidates++; }
                // Refuse excess keys before a wait. With SKIP the entire
                // candidate can still fall away, even on its last binding.
                bool nearLimit = acquired.Count + plan.Targets.Count > maximumLockedRows;
                if (nearLimit && !skip)
                { CheckLockCount(plan, candidate, acquired); }
                if (!await LockCandidateAsync(plan, candidate, acquired, statement, cancellationToken).ConfigureAwait(false))
                {
                    if (buffered) { ReleaseFrame(candidate); }
                    continue;
                }
                if (nearLimit && skip)
                { CheckLockCount(plan, candidate, acquired); }
                for (int i = 0; i < plan.Targets.Count; i++)
                {
                    var target = plan.Targets[i].Table;
                    var mark = LockTarget(plan, i, candidate);
                    var key = (target.ObjectId, mark.Row);
                    if (target.ClusteredIndex is not null && acquired.ContainsKey(key)) { continue; }
                    var place = LockPlace(plan, i, candidate, ref bytes);
                    if (acquired.TryAdd(key, (place, mark.Writer)))
                    {
                        if (skip)
                        {
                            // No input holds a latch across a yield. The snapshot protects the
                            // row and the successful nonwaiting grant protects this version.
                            using var gate = TransactionCheckpointInterlock.ForStorage(_storage).Enter("LockRows",
                                unchecked((long)owner.Value), cancellationToken);
                            RevalidateLockedRow(plan.Clause, owner, place, mark.Row, mark.Writer);
                        }
                        if (RecursiveState is { } state) { state.Memory.Reserve(160); }
                        else { ReserveSelectMemory(ref bytes, 160); }
                    }
                }
                if (!buffered) { RetainSelectRow(ref retained, candidate); }
                keysToReturn.Add(candidate);
                if (keysToReturn.Count == limit?.Count) { break; }
            }
            if (!skip)
            {
                // The snapshot protects the old versions. This is the gate of a write, but the read is
                // not enrolled as a durable writer. Never await while it is held.
                using var gate = TransactionCheckpointInterlock.ForStorage(_storage).Enter("LockRows",
                    unchecked((long)owner.Value), cancellationToken);
                foreach (var ((_, rowId), (table, writer)) in acquired)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    RevalidateLockedRow(plan.Clause, owner, table, rowId, writer);
                }
            }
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
                ReleaseFrame(row);
            }
            return MaterializeProjected(projections, keysToReturn);
        }
        finally { ReleaseSelectMemory(ref retained); ReleaseSelectMemory(ref bytes); }

        // A consumed frame no longer owns its cells. Keep the list and wide-cell
        // map capacity charged until the end, including any shared cells still live.
        void ReleaseFrame(object?[] row)
        {
            if (retained.Bytes == 0) { return; }
            long released = retained.RemoveConsumedPayload(row);
            statement.Metrics.ReleasePlainSelectMemory(released);
            retained.Bytes -= released;
        }

        async IAsyncEnumerable<object?[]> CandidatesAsync()
        {
            bool stream = skip && ordering.Count == 0;
            long remaining = offset?.Count ?? 0;
            using var collector = new SqlRowCollector(ordering, _subqueryValues, skip ? null : limit, offset,
                cancellationToken, statement.Metrics, SelectBufferBudget, catalog: _catalog, projected: false);
            await foreach (var source in LockInputsAsync(input, shared, statement, cancellationToken).ConfigureAwait(false))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (statement.Metrics.Analysis(plan.Input) is { } work) { work.Candidates++; }
                await PrepareSubqueriesAsync(where, source, statement, cancellationToken).ConfigureAwait(false);
                if (!evaluator.Matches(where, source)) { continue; }
                if (stream)
                {
                    if (remaining > 0) { remaining--; continue; }
                    yield return source;
                    continue;
                }
                // A sequence independent of sorting must never advance for a skipped row.
                var candidate = source;
                if (orderedOutputs is { Count: > 0 })
                {
                    foreach (int i in orderedOutputs)
                    { await PrepareSubqueriesAsync(projections[i].Value, source, statement, cancellationToken).ConfigureAwait(false); }
                    using var rowScope = SqlSequenceExecution.Current?.BeginRow();
                    candidate = OrderingRow(source, projections, orderedOutputs, evaluator, cancellationToken);
                }
                var keys = collector.Keys();
                for (int i = 0; i < keys.Length; i++)
                {
                    await PrepareSubqueriesAsync(ordering[i].Key, candidate, statement, cancellationToken).ConfigureAwait(false);
                    keys[i] = evaluator.Evaluate(ordering[i].Key, candidate);
                }
                collector.Add(candidate, keys, ordering.Count == 0 ? null : statement.ExecutionSession);
                if (collector.IsComplete) { break; }
            }
            if (stream) { yield break; }
            // Finish the sort and close all storage inputs before a possible row wait.
            if (collector.HasSpilled)
            {
                await using var sorted = collector.TakeSpilled([], remaining, skip ? -1 : limit?.Count ?? -1);
                foreach (var candidate in sorted.ReadValues(statement.Metrics, _definitions.StatementMemoryBudget,
                    cancellationToken, rawValues: true))
                { yield return candidate; }
                yield break;
            }
            var candidates = collector.Finish(resolveEmptyCollations: false);
            foreach (var candidate in candidates)
            {
                cancellationToken.ThrowIfCancellationRequested();
                RetainSelectRow(ref retained, candidate);
            }
            buffered = true;
            int next = 0;
            try
            {
                while (next < candidates.Count)
                {
                    var candidate = candidates[next];
                    candidates[next++] = [];
                    yield return candidate;
                }
            }
            finally
            {
                // A sorted SKIP LOCKED page can end with an unconsumed suffix.
                for (; next < candidates.Count; next++) { ReleaseFrame(candidates[next]); }
                candidates.Clear();
            }
        }

        static (SqlBoundExpression?, IReadOnlyList<SqlBoundOrdering>, SqlRowCount?, SqlRowCount?) JoinClauses(SqlJoinPlan join)
            => (join.Where, join.OrderBy, join.Limit, join.Offset);
    }

    private async IAsyncEnumerable<object?[]> LockInputsAsync(SqlRelationPlan input, bool[]? shared,
        SqlStatementContext statement, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        if (input is SqlSelectPlan scan)
        {
            foreach (var (_, row) in EnumerateRows(new(scan.Table), scan.Access, _subqueryValues, statement, cancellationToken, target: true))
            { yield return row; }
            yield break;
        }
        var join = (SqlJoinPlan)input;
        var (derived, bytes) = await PrepareJoinInputsAsync(join, statement, cancellationToken, locking: true).ConfigureAwait(false);
        try
        {
            if (statement.ExecutionSession is { } owner) { statement = statement.WithSession(owner); }
            await foreach (var row in EnumerateJoinRowsAsync(join, statement, shared!, cancellationToken, derived,
                streamRoot: true, spillOwner: statement.Session).ConfigureAwait(false))
            { yield return row; }
        }
        finally { ReleaseSelectMemory(ref bytes); }
    }

    // The dictionary slot is one reference in either layout. A clustered
    // lock needs the key for the recheck after the input buffers are gone.
    private object LockPlace(SqlLockRowsPlan plan, int i, object?[] candidate, ref long bytes)
    {
        var target = plan.Targets[i].Table;
        if (target.ClusteredIndex is null) { return target; }
        int offset = plan.Input is SqlJoinPlan join ? join.Bindings[plan.Targets[i].Binding].Offset : 0;
        var key = RowKey(target, offset == 0 ? candidate : candidate[offset..(offset + target.Columns.Count)]);
        if (RecursiveState is { } state) { state.Memory.Reserve(64 + key.Length); }
        else { ReserveSelectMemory(ref bytes, 64 + key.Length); }
        return (target, key);
    }

    private static void CheckLockCount(SqlLockRowsPlan plan, object?[] row,
        Dictionary<(ulong ObjectId, SqlRowId Row), (object Place, TransactionSequence Writer)> acquired)
    {
        var additional = new HashSet<(ulong ObjectId, SqlRowId Row)>();
        for (int i = 0; i < plan.Targets.Count; i++)
        {
            var mark = LockTarget(plan, i, row);
            var key = (plan.Targets[i].Table.ObjectId, mark.Row);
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
        Dictionary<(ulong ObjectId, SqlRowId Row), (object Place, TransactionSequence Writer)> acquired, SqlStatementContext statement,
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
            var (row, _) = LockTarget(plan, i, candidate);
            if (acquired.ContainsKey((table.ObjectId, row))) { continue; }
            var resource = SqlRowVersions.Lock(table, row);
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

    private void RevalidateLockedRow(SqlLockingClause clause, TransactionSequence owner,
        object place, SqlRowId rowId, TransactionSequence expected)
    {
        TransactionSequence writer, deleter;
        SqlCatalogTable table;
        if (place is SqlCatalogTable heap)
        {
            table = heap;
            (writer, deleter) = ReadVersionStamps(table, rowId);
        }
        else
        {
            (table, var key) = ((SqlCatalogTable, IndexKey))place;
            writer = MainTree(table, table.ClusteredIndex!).TryReadLive(key.Encoded.Span, rowId.Number, out var entry)
                ? entry.Version.Writer : TransactionSequence.None;
            deleter = TransactionSequence.None;
        }
        if (writer != expected || deleter != TransactionSequence.None && deleter != owner)
        {
            // NOWAIT and SKIP LOCKED never wait, so the statement begins again without the row.
            throw SqlExecutionException.SerializationFailure(new SqlWriteConflictException(
                string.Format(CultureInfo.CurrentCulture, ErrorMessages.DmlTargetVersionChanged, table.Schema, table.Name),
                clause.WaitPolicy == SqlLockWaitPolicy.Wait ? (table, rowId) : null, clause.IsUpdate ? LockMode.Exclusive : LockMode.Shared));
        }
    }
}
