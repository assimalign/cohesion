using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Execution;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal sealed partial class SqlPlanExecutor
{
    // Marks the private projected list at the window-to-relation handoff.
    private sealed class WindowOutputRows : List<object?[]> { }

    private RelationRows? _materializedRelations;

    // Nobody else holds the rows of a window or of a joined operand.
    private static List<object?[]>? PrivateRows(SqlDerivedRelation relation, DatabaseResultSet result)
        => result is not SqlMaterializedResultSet { Rows: List<object?[]> rows } ? null
            : relation is SqlJoinOperand ? rows : relation.IsCorrelated ? null : rows as WindowOutputRows;
    private DateTimeOffset? ViewTransactionStart => _materializedRelations?.TransactionStart;

    private async Task<List<object?[]>> MaterializeRelationAsync(SqlDerivedRelation relation,
        SqlStatementContext statement, CancellationToken cancellationToken)
    {
        if (RecursiveState is { } recursive)
        {
            var recursiveRows = new List<object?[]>();
            await foreach (var row in ReadRecursiveRelationAsync(relation, _subqueryValues, statement, cancellationToken).ConfigureAwait(false))
            { recursive.Memory.Retain(row); recursive.Memory.Reserve(32); recursiveRows.Add(row); }
            return recursiveRows;
        }
        if (!relation.IsCorrelated && _materializedRelations?.TryGetValue(relation, out var cached) == true) { return cached; }
        var parent = _subqueryValues;
        var previousRelations = _materializedRelations;
        if (relation.CatalogView is not null) { _materializedRelations = new RelationRows(statement.TransactionStart); }
        _subqueryValues = relation.CatalogView is not null ? null : parent is null ? null : new SqlSubqueryValues(parent);
        var rows = new List<object?[]>();
        SqlSelectMemory retainedBytes = default;
        long resultBytes = 0;
        statement.Metrics.BeginInternalResult();
        try
        {
            using var analysis = statement.Metrics.EnterRelationAnalysis(relation);
            await using var result = (DatabaseResultSet)await ExecuteAsync(relation.Query, statement, cancellationToken).ConfigureAwait(false);
            if (!relation.IsCorrelated && result is SqlSpilledResultSet spilled)
            { spilled.RetainRelation(rows, statement.Metrics); }
            else
            {
                resultBytes = AdmitSelectResult(result, cancellationToken);
                var taken = PrivateRows(relation, result);
                bool spills = statement.Session?.Database.Engine.TempSpace is not null;
                if (taken is not null && (!spills || relation.IsCorrelated ||
                    resultBytes <= _definitions.StatementMemoryBudget - statement.Metrics.HashMemoryBytes))
                {
                    // The result is private until it enters this cache, so the relation takes its rows.
                    rows = taken;
                    retainedBytes.Bytes = resultBytes;
                    resultBytes = 0;
                }
                else if (taken is not null && statement.MembershipSession is null)
                {
                    // Rows that leave less memory free than they take go to a file, as the rows of
                    // every other relation do: a later operator may have no file to use.
                    SqlOutputSpool.SpillMaterialized((SqlMaterializedResultSet)result, statement.Metrics,
                        _definitions.StatementMemoryBudget, statement.Session!, ref resultBytes, cancellationToken)
                        .RetainRelation(rows, statement.Metrics);
                }
                else
                {
                    await foreach (var row in result.GetRowsAsync(cancellationToken).ConfigureAwait(false))
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var values = new object?[row.FieldCount];
                        for (int i = 0; i < values.Length; i++)
                        { values[i] = SqlMaterializedRow.RetainValue(row, i, result.Columns[i].Type); }
                        try { RetainSelectRow(ref retainedBytes, values); }
                        catch (SqlExecutionException failure) when (failure.Diagnostics[0].Code == SqlExecutionException.StatementMemoryBudgetCode
                            && !relation.IsCorrelated && statement.Session?.Database.Engine.TempSpace is not null && result is SqlMaterializedResultSet)
                        {
                            // Membership children previously had no spill permission for
                            // their derived inputs. Preserve this exact copy refusal.
                            if (statement.MembershipSession is not null) { SqlOperatorSpillRefusal.Record(statement.Metrics, failure); }
                            rows.Clear(); rows.Capacity = 0; ReleaseSelectMemory(ref retainedBytes);
                            var cache = SqlOutputSpool.SpillMaterialized((SqlMaterializedResultSet)result, statement.Metrics,
                                _definitions.StatementMemoryBudget, statement.Session, ref resultBytes, cancellationToken);
                            cache.RetainRelation(rows, statement.Metrics); break;
                        }
                        rows.Add(values);
                    }
                }
            }
            if (!relation.IsCorrelated)
            {
                // A view's nested cache is scoped to its body, whereas these copied rows
                // enter the enclosing statement cache after catalog scope restoration.
                var destination = relation.CatalogView is not null ? previousRelations : _materializedRelations;
                destination ??= new RelationRows();
                destination.Add(relation, rows);
                destination.Reserved += retainedBytes.Bytes;
                retainedBytes.Clear();
                if (relation.CatalogView is not null) { previousRelations = destination; }
                else { _materializedRelations = destination; }
            }

        }
        catch (Exception failure)
        {
            try { SqlSpilledResultSet.ReleaseRelation(rows, _metrics!); }
            catch (SqlExecutionException cleanup) { failure.Data[nameof(SqlSpilledResultSet)] = cleanup; }
            throw;
        }
        finally
        {
            statement.Metrics.EndInternalResult();
            ReleaseSelectMemory(ref resultBytes);
            ReleaseSelectMemory(ref retainedBytes);
            if (relation.CatalogView is not null && _materializedRelations is { } scoped)
            { ReleaseRelations(scoped); }
            _subqueryValues = parent;
            if (relation.CatalogView is not null) { _materializedRelations = previousRelations; }
        }
        return rows;
    }

    private void ReleaseRelations(RelationRows relations)
    {
        try
        {
            foreach (var entry in relations)
            {
                var rows = entry.Value;
                try { SqlSpilledResultSet.ReleaseRelation(rows, _metrics!); }
                catch (SqlExecutionException) { /* Storage counted cleanup; preserve the enclosing statement outcome. */ }
                rows.Clear(); rows.Capacity = 0;
            }
        }
        finally { ReleaseSelectMemory(ref relations.Reserved); }
    }

    // Optional relation state keeps ordinary stored-table execution allocation-neutral.
    private class RelationRows : Dictionary<SqlDerivedRelation, List<object?[]>>
    {
        internal RelationRows(DateTimeOffset? transactionStart = null) : base(ReferenceEqualityComparer.Instance)
        { TransactionStart = transactionStart; }
        internal DateTimeOffset? TransactionStart { get; }
        internal long Reserved;
    }
}
