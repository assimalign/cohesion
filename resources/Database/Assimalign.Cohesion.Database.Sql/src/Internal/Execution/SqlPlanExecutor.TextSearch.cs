using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

using Assimalign.Cohesion.Database.Indexing;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Transactions;
using Assimalign.Cohesion.Database.Types.Text;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal sealed partial class SqlPlanExecutor
{
    private bool ResolvePosting(SqlCatalogTable table, SqlFullTextPath path, SqlStatementContext statement, out PostingIndex posting)
        => _indexManager.TryGetPosting(table.ObjectId, path.Index.Name, out posting, statement.Snapshot) &&
            _catalog.TryGetIndex(table.ObjectId, path.Index.Name, out var current) && ReferenceEquals(path.Index, current);

    // Both conditions are raised during candidate planning, before the first hit.
    private static bool RequiresTextScan(IndexException error)
        => error.Message.StartsWith("CK06103:", StringComparison.Ordinal) || error.Message.StartsWith("CK06104:", StringComparison.Ordinal);

    private IEnumerable<object?[]>? TryTopPostings(SqlCatalogTable table, SqlFullTextPath path, int count,
        SqlExpressionEvaluator evaluator, SqlStatementContext statement, CancellationToken token)
    {
        if (!ResolvePosting(table, path, statement, out var posting)) { return null; }
        if (evaluator.EvaluateSearch(path.Query, []) is not TextQuery query) { return []; }
        long budget = _definitions.StatementMemoryBudget - statement.Metrics.HashMemoryBytes;
        if (budget <= 0) { return null; }
        try
        {
            PostingTopKResult result = posting.FindTopK(statement.Snapshot, query, count, int.MaxValue, budget,
                coverDensity: path.CoverDensity, cancellationToken: token);
            if (result.StoppedAtBound) { return null; }
            return FetchPostings(table, result.Matches.Select(hit => hit.EntryReference), statement, token).Select(hit => hit.Values);
        }
        catch (IndexException error) when (RequiresTextScan(error)) { return null; }
    }

    private IEnumerable<((PageId PageId, int SlotIndex) Location, object?[] Values)> SearchRows(
        SqlCatalogTable table, SqlFullTextPath path, SqlStatementContext statement, CancellationToken token)
    {
        long budget = _definitions.StatementMemoryBudget - statement.Metrics.HashMemoryBytes;
        if (budget > 0 && ResolvePosting(table, path, statement, out var posting))
        {
            var evaluator = ExecutionEvaluator(_subqueryValues, token);
            if (evaluator.EvaluateSearch(path.Query, []) is not TextQuery query) { return []; }
            try
            {
                var scan = posting.OpenScan(statement.Snapshot, query, int.MaxValue, budget, cancellationToken: token);
                statement.Metrics.AccessPath = "fulltext:" + path.Index.Name;
                return FetchPostings(table, References(scan, path.Column, token), statement, token);
            }
            catch (IndexException error) when (RequiresTextScan(error)) { }
        }
        statement.Metrics.AccessPath = "scan";
        return Scan(table, statement, token);
    }

    private static IEnumerable<ulong> References(PostingQueryScan scan, int column, CancellationToken token)
    {
        try
        {
            ulong tag = (ulong)column << postingColumnShift;
            while (scan.MoveNextAsync(token).GetAwaiter().GetResult())
            {
                ulong document = scan.CurrentEntryReference;
                if ((document & postingColumnMask) == tag) { yield return document & ~postingColumnMask; }
            }
            if (scan.StoppedAtBound)
            { throw new SqlExecutionException(SqlExecutionException.StatementMemoryBudgetCode, ErrorMessages.TextScanBudget); }
        }
        finally { scan.DisposeAsync().GetAwaiter().GetResult(); }
    }

    private IEnumerable<((PageId PageId, int SlotIndex) Location, object?[] Values)> FetchPostings(
        SqlCatalogTable table, IEnumerable<ulong> references, SqlStatementContext statement, CancellationToken token)
    {
        var defaults = _definitions.Get(table, token).MissingValues;
        foreach (ulong reference in references)
        {
            token.ThrowIfCancellationRequested();
            if (FetchPosting(table, reference, defaults, statement) is { } values)
            { yield return (SqlRecordLocation.Unpack(reference), values); }
        }
    }

    // Null when the statement does not see the version.
    private object?[]? FetchPosting(SqlCatalogTable table, ulong reference,
        IReadOnlyList<SqlBoundExpression?> defaults, SqlStatementContext statement)
    {
        statement.Metrics.RecordsExamined++;
        statement.Metrics.RecordIndexEntry();
        statement.Metrics.RecordBaseFetch();
        var (page, slot) = SqlRecordLocation.Unpack(reference);
        if (!_storage.TryReadRecord(page, slot, table.ObjectId, out var record)) { return null; }
        var values = DecodeRow(record, page, slot, table, defaults, out var writer, out var deleter);
        var snapshot = statement.Snapshot;
        return snapshot.IsVisible(writer) && (deleter == TransactionSequence.None || !snapshot.IsVisible(deleter)) ? values : null;
    }
}
