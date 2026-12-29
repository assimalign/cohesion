using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal sealed partial class SqlPlanExecutor
{
    private static bool JoinedDml(SqlPlan plan)
        => StatementInput(plan) is SqlUpdatePlan { Source: not null } or SqlDeletePlan { Source: not null } or SqlMergePlan;

    internal static SqlPlan StatementInput(SqlPlan plan)
    {
        while (true)
        {
            switch (plan)
            {
                case SqlWithPlan with: plan = with.Input; break;
                case SqlSubqueryPlan query: plan = query.Input; break;
                case SqlCorrelatedSubqueryPlan query: plan = query.Input; break;
                default: return plan;
            }
        }
    }

    // This scope surrounds WITH and independent subquery materialization as well as apply.
    // ApplyStatementAsync finishes undo before propagating an error to this catch.
    private async Task<DatabaseResult> ExecuteJoinedStatementAsync(SqlPlan plan, SqlStatementContext statement,
        CancellationToken cancellationToken)
    {
        var locks = statement.Coordinator.LockManager;
        var mark = locks.MarkStatement(statement.Transaction.Sequence);
        statement.Metrics.JoinedDmlStatement = (plan, mark);
        try
        {
            if (plan is SqlWithPlan or SqlSubqueryPlan or SqlCorrelatedSubqueryPlan)
            {
                await AcquireDmlSourceIntentLocksAsync(plan, statement, cancellationToken).ConfigureAwait(false);
            }
            return await ExecuteCoreAsync(plan, statement, cancellationToken).ConfigureAwait(false);
        }
        catch (SqlDefinitionChangedException) { throw; }
        catch when (!_storage.IsOffline)
        {
            locks.ReleaseSince(mark);
            throw;
        }
        finally
        {
            statement.Metrics.ReleaseDmlMemory();
            statement.Metrics.JoinedDmlStatement = null;
        }
    }

    private async ValueTask AcquireDmlSourceIntentLocksAsync(SqlPlan plan, SqlStatementContext statement,
        CancellationToken cancellationToken, bool cascade = false)
    {
        var tables = new SortedDictionary<ulong, SqlCatalogTable>();
        var visited = new HashSet<SqlPlan>(ReferenceEqualityComparer.Instance);
        Visit(plan);
        var locks = statement.Coordinator.LockManager;
        var owner = statement.Transaction.Sequence;
        var mark = locks.MarkStatement(owner);
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            SqlCatalogTable? blocked = null;
            foreach (var table in tables.Values)
            {
                if (!locks.TryAcquire(owner, LockResource.Object(table.ObjectId), LockMode.IntentShared))
                { blocked = table; break; }
            }
            if (blocked is null)
            {
                foreach (var table in tables.Values) { EnsureCurrentDefinition(table); }
                return;
            }
            var resource = LockResource.Object(blocked.ObjectId);
            if (cascade) { throw new SqlCascadeLockRetry(resource, LockMode.IntentShared); }
            locks.ReleaseSince(mark);
            await locks.AcquireAsync(owner, resource, LockMode.IntentShared, cancellationToken).ConfigureAwait(false);
            locks.ReleaseSince(mark);
        }

        void Visit(SqlPlan input)
        {
            System.Runtime.CompilerServices.RuntimeHelpers.EnsureSufficientExecutionStack();
            if (!visited.Add(input)) { return; }
            switch (input)
            {
                case SqlLockRowsPlan locking: Visit(locking.Input); break;
                case SqlSelectPlan select: tables[select.Table.ObjectId] = select.Table; break;
                case SqlJoinPlan join:
                    foreach (var binding in join.Bindings)
                    {
                        if (binding.Source.Table is { } table) { tables[table.ObjectId] = table; }
                        if (binding.Source.Derived is { } derived) { Visit(derived.Query); }
                    }
                    break;
                case SqlUpdatePlan { Source: { } source }: Visit(source.Associations); break;
                case SqlDeletePlan { Source: { } source }: Visit(source.Associations); break;
                case SqlMergePlan merge:
                    Visit(merge.Source.Associations);
                    foreach (var action in merge.Actions)
                    {
                        foreach (var query in action.Queries) { Visit(query.Query); }
                    }
                    break;
                case SqlWithPlan with:
                    foreach (var relation in with.Relations) { Visit(relation.Query); }
                    Visit(with.Input);
                    break;
                case SqlSubqueryPlan query:
                    foreach (var child in query.Queries) { Visit(child.Query); }
                    Visit(query.Input);
                    break;
                case SqlCorrelatedSubqueryPlan query:
                    foreach (var child in query.Queries) { Visit(child.Query); }
                    Visit(query.Input);
                    break;
                case SqlSetOperationPlan set:
                    foreach (var operand in set.Operands) { Visit(operand.Query); }
                    break;
                case SqlRecursiveUnionPlan recursive:
                    Visit(recursive.Anchor.Query);
                    Visit(recursive.Recursive.Query);
                    break;
                case SqlDistinctOnPlan distinct: Visit(distinct.Input); break;
                case SqlWindowAggregatePlan window: Visit(window.Input); break;
                case SqlGroupPlan group: Visit(group.Input); break;
            }
        }
    }

    private async ValueTask PrepareJoinedUpdateIntentsAsync(SqlUpdatePlan plan, SqlStatementContext statement,
        CancellationToken cancellationToken)
    {
        var locks = statement.Coordinator.LockManager;
        var owner = statement.Transaction.Sequence;
        var scope = statement.Metrics.JoinedDmlStatement!.Value;
        while (true)
        {
            try
            {
                await AcquireDmlSourceIntentLocksAsync(scope.Plan, statement, cancellationToken, cascade: true).ConfigureAwait(false);
                await AcquireReferenceIntentLocksAsync(plan.Table, statement, cancellationToken, cascade: true, assignments: plan.Assignments).ConfigureAwait(false);
                return;
            }
            catch (SqlCascadeLockRetry refused)
            {
                // All metadata intents form one preparation unit. A reference-table wait
                // must release source and wrapper grants too, including target read intents.
                locks.ReleaseSince(scope.Mark);
                await locks.AcquireAsync(owner, refused.Resource, refused.Mode, cancellationToken).ConfigureAwait(false);
                locks.ReleaseSince(scope.Mark);
                statement.References.ClearAfterCascadeRetry();
            }
        }
    }

    private sealed record DmlAssociation(PageId PageId, int SlotIndex, TransactionSequence Writer,
        object?[] TargetValues, object?[] Values);

    private DmlAssociation RetainTarget(SqlRelationBinding binding, object?[] row, SqlStatementContext statement)
    {
        var (location, writer) = SqlRecordLocation.Read(row, binding.HiddenOrdinal);
        var (page, slot) = SqlRecordLocation.Unpack(location);
        // The write helpers accept a table-width old image. Only selected targets need one.
        var values = row[binding.Offset..binding.HiddenOrdinal];
        var memory = statement.Metrics.DmlMemory(_definitions.StatementMemoryBudget)!;
        memory.Reserve(24L + 8L * values.Length + 192); // old image, association, location map and apply references
        return new(page, slot, writer, values, row);
    }

    private async Task<Dictionary<ulong, DmlAssociation>> CollectDmlAssociationsAsync(SqlDmlSource source,
        SqlStatementContext statement, CancellationToken cancellationToken, bool rejectMultiple)
    {
        var result = new Dictionary<ulong, DmlAssociation>();
        await foreach (var row in DmlRowsAsync(source.Associations, statement, cancellationToken).ConfigureAwait(false))
        {
            var (key, _) = SqlRecordLocation.Read(row, source.Target.HiddenOrdinal);
            if (result.ContainsKey(key))
            {
                if (rejectMultiple)
                {
                    var target = source.Target.Source.Table!;
                    throw new SqlExecutionException(SqlExecutionException.DmlMultipleSourceMatchesCode, string.Format(CultureInfo.CurrentCulture,
                        ErrorMessages.DmlMultipleSourceMatches, target.Schema, target.Name));
                }
                continue;
            }
            statement.Metrics.DmlMemory(_definitions.StatementMemoryBudget)!.Retain(row);
            result.Add(key, RetainTarget(source.Target, row, statement));
            statement.Metrics.RecordDmlTargetRows(result.Count);
        }
        return result;
    }

    // Source intents precede the write intents. Only selected frames survive this enumeration.
    private async IAsyncEnumerable<object?[]> DmlRowsAsync(SqlJoinPlan plan, SqlStatementContext statement,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        if (plan.IsEmpty) { yield break; }
        long readsBefore = statement.Metrics.RowReads;
        Dictionary<SqlDerivedRelation, List<object?[]>>? derivedRows = null;
        foreach (var binding in plan.Bindings)
        {
            if (binding.Source.Derived is not { } derived) { continue; }
            (derivedRows ??= new(ReferenceEqualityComparer.Instance))[derived] =
                await MaterializeDmlSourceAsync(derived, statement, cancellationToken).ConfigureAwait(false);
        }
        if (plan.Bindings.Exists(binding => binding.Source.View is not null)) { _ = statement.RequireCatalogSnapshot(); }
        var shared = new bool[plan.Columns.Count];
        var evaluator = ExecutionEvaluator(_subqueryValues, cancellationToken, shared);
        if (statement.ExecutionSession is { } owner) { statement = statement.WithSession(owner); }
        await foreach (var row in EnumerateJoinRowsAsync(plan, statement, shared, cancellationToken, derivedRows,
            streamRoot: true, spillOwner: statement.Session).ConfigureAwait(false))
        {
            cancellationToken.ThrowIfCancellationRequested();
            await PrepareSubqueriesAsync(plan.Where, row, statement, cancellationToken).ConfigureAwait(false);
            if (evaluator.Matches(plan.Where, row)) { yield return row; }
        }
        statement.Metrics.DmlAssociationRowReads = statement.Metrics.RowReads - readsBefore;
    }

    // A relation that a joined write reads is a query of its own. It has the operators and the temporary
    // files of a SELECT, and the ledger of the write does not count its hash tables.
    private async Task<List<object?[]>> MaterializeDmlSourceAsync(SqlDerivedRelation relation, SqlStatementContext statement,
        CancellationToken cancellationToken)
    {
        if (RecursiveState is not null) { return await MaterializeRelationAsync(relation, statement, cancellationToken).ConfigureAwait(false); }
        if (statement.ExecutionSession is { } owner) { statement = statement.WithSession(owner); }
        var metrics = statement.Metrics;
        var write = metrics.JoinedDmlStatement;
        metrics.JoinedDmlStatement = null;
        _expressionFlags |= writeSource;
        try { return await MaterializeRelationAsync(relation, statement, cancellationToken).ConfigureAwait(false); }
        finally
        {
            _expressionFlags = (byte)(_expressionFlags & ~writeSource);
            metrics.JoinedDmlStatement = write;
        }
    }

    private void RecheckDmlTargets(SqlCatalogTable table, Dictionary<ulong, DmlAssociation> associations,
        SqlStatementContext statement, CancellationToken cancellationToken)
    {
        foreach (var row in associations.Values)
        {
            cancellationToken.ThrowIfCancellationRequested();
            EnsureLatestVersion(table, row.PageId, row.SlotIndex, statement.Transaction.Sequence);
            if (ReadVersionStamps(table, row.PageId, row.SlotIndex).Writer != row.Writer)
            {
                throw new SqlWriteConflictException(string.Format(CultureInfo.CurrentCulture,
                    ErrorMessages.DmlTargetVersionChanged, table.Schema, table.Name));
            }
        }
    }

    private static object?[] DmlReturningRow(object?[] association, object?[] target)
    {
        var row = (object?[])association.Clone();
        target.CopyTo(row, 0);
        return row;
    }

    private List<((PageId PageId, int SlotIndex) Location, object?[] Values)> CollectConstraintMatches(
        IEnumerable<((PageId PageId, int SlotIndex) Location, object?[] Values)> rows, SqlStatementContext statement)
    {
        if (statement.Metrics.DmlMemory(_definitions.StatementMemoryBudget) is not { } memory) { return [.. rows]; }
        var matches = new List<((PageId PageId, int SlotIndex) Location, object?[] Values)>();
        foreach (var row in rows)
        {
            memory.Retain(row.Values);
            memory.Reserve(96); // tuple list storage, including growth
            matches.Add(row);
        }
        return matches;
    }
}
