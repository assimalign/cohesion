using System;
using System.Collections.Generic;
using System.Threading;

using Assimalign.Cohesion.Database.Indexing;
using Assimalign.Cohesion.Database.Storage;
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

    private IEnumerable<object?[]>? TryTopPostings(SqlRelationSource source, SqlFullTextPath path, int count,
        SqlExpressionEvaluator evaluator, SqlStatementContext statement, CancellationToken token)
    {
        if (!ResolvePosting(source.Table!, path, statement, out var posting)) { return null; }
        if (evaluator.EvaluateSearch(path.Query, []) is not TextQuery query) { return []; }
        long budget = _definitions.StatementMemoryBudget - statement.Metrics.HashMemoryBytes;
        if (budget <= 0) { return null; }
        try
        {
            PostingTopKResult result = posting.FindTopK(statement.Snapshot, query, count, int.MaxValue, budget,
                coverDensity: path.CoverDensity, cancellationToken: token);
            if (result.StoppedAtBound) { return null; }
            return RowValues(FetchPostings(source, result.Matches.MapToArray(hit => hit.EntryReference), statement, token));
        }
        catch (IndexException error) when (RequiresTextScan(error)) { return null; }
    }

    private IEnumerable<((PageId PageId, int SlotIndex) Location, object?[] Values)> SearchRows(
        SqlRelationSource source, SqlFullTextPath path, SqlStatementContext statement, CancellationToken token, bool target = false)
    {
        long budget = _definitions.StatementMemoryBudget - statement.Metrics.HashMemoryBytes;
        if (budget > 0 && ResolvePosting(source.Table!, path, statement, out var posting))
        {
            var evaluator = ExecutionEvaluator(_subqueryValues, token);
            if (evaluator.EvaluateSearch(path.Query, []) is not TextQuery query) { return []; }
            try
            {
                var scan = posting.OpenScan(statement.Snapshot, query, int.MaxValue, budget, cancellationToken: token);
                statement.Metrics.AccessPath = "fulltext:" + path.Index.Name;
                return FetchPostings(source, References(scan, path.Column, token), statement, token, target);
            }
            catch (IndexException error) when (RequiresTextScan(error)) { }
        }
        statement.Metrics.AccessPath = "scan";
        return Scan(source, statement, token, target: target);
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
        SqlRelationSource source, IEnumerable<ulong> references, SqlStatementContext statement, CancellationToken token, bool target = false)
    {
        var defaults = _definitions.Get(source.Table!, token).MissingValues;
        foreach (ulong reference in references)
        {
            token.ThrowIfCancellationRequested();
            if (FetchPosting(source, reference, defaults, statement, target) is { } values)
            { yield return (SqlRecordLocation.Unpack(reference), values); }
        }
    }

    // Null when the statement does not see the version.
    private object?[]? FetchPosting(SqlRelationSource source, ulong reference,
        IReadOnlyList<SqlBoundExpression?> defaults, SqlStatementContext statement, bool target = false)
    {
        var table = source.Table!;
        source.Reads?.Close();
        statement.Metrics.RecordsExamined++;
        statement.Metrics.RecordIndexEntry(source.Reads);
        statement.Metrics.RecordBaseFetch(source.Reads);
        var (page, slot) = SqlRecordLocation.Unpack(reference);
        if (!_storage.TryReadRecord(page, slot, table.ObjectId, out var record)) { return null; }
        return MustDecode(record.Span, table, statement.Snapshot) ? DecodeRow(record, page, slot, table, defaults, out _, out _, target, source.Reads) : null;
    }
}
