using System;
using System.Collections.Generic;
using System.Threading;

using Assimalign.Cohesion.Database.Indexing;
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
            return RowValues(FetchPostings(source, result.Matches.MapToArray(static hit =>
            {
                SqlRowId.TryReadDocument(hit.EntryReference, 0, 1, out var row);
                return row;
            }), statement, token));
        }
        catch (IndexException error) when (RequiresTextScan(error)) { return null; }
    }

    private IEnumerable<(SqlRowId Row, object?[] Values)> SearchRows(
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
                return FetchPostings(source, References(scan, (byte)path.Column, (byte)path.Index.ColumnNames.Count, token), statement, token, target);
            }
            catch (IndexException error) when (RequiresTextScan(error)) { }
        }
        statement.Metrics.AccessPath = "scan";
        return Scan(source, statement, token, target: target);
    }

    private static IEnumerable<SqlRowId> References(PostingQueryScan scan, byte column, byte columns, CancellationToken token)
    {
        try
        {
            while (scan.MoveNextAsync(token).GetAwaiter().GetResult())
            {
                if (SqlRowId.TryReadDocument(scan.CurrentEntryReference, column, columns, out var row)) { yield return row; }
            }
            if (scan.StoppedAtBound)
            { throw new SqlExecutionException(SqlExecutionException.StatementMemoryBudgetCode, ErrorMessages.TextScanBudget); }
        }
        finally { scan.DisposeAsync().GetAwaiter().GetResult(); }
    }

    private IEnumerable<(SqlRowId Row, object?[] Values)> FetchPostings(
        SqlRelationSource source, IEnumerable<SqlRowId> references, SqlStatementContext statement, CancellationToken token, bool target = false)
    {
        var defaults = _definitions.Get(source.Table!, token).MissingValues;
        foreach (SqlRowId reference in references)
        {
            token.ThrowIfCancellationRequested();
            if (FetchPosting(source, reference, defaults, statement, token, target) is { } values)
            { yield return (reference, values); }
        }
    }

    private ReadOnlyMemory<byte> PostingClusteringKey(SqlCatalogTable table, SqlRowId row, SqlStatementContext statement)
    {
        var key = IndexKey.FromUInt64(row.Number);
        if (!RowNumberTree(table).TryReadVisible(statement.Snapshot, key.Encoded.Span, row.Number, out var entry))
        { throw SqlRowVersions.MissingLiveRow(table, row); }
        int length = SqlRowVersions.ReadClusteringKey(entry.Payload.Span).Length;
        return entry.Payload.Slice(sizeof(ushort), length);
    }

    // Null when the statement does not see a record-page version.
    private object?[]? FetchPosting(SqlRelationSource source, SqlRowId reference,
        IReadOnlyList<SqlBoundExpression?> defaults, SqlStatementContext statement, CancellationToken token, bool target = false)
    {
        var table = source.Table!;
        source.Reads?.Close();
        if (table.ClusteredIndex is not null)
        {
            var key = PostingClusteringKey(table, reference, statement);
            return FetchClustered(table, source.Reads, reference, key.Span, statement.Snapshot, statement,
                pinned: true, token, target)!.Value.Values;
        }
        statement.Metrics.RecordsExamined++;
        statement.Metrics.RecordIndexEntry(source.Reads);
        statement.Metrics.RecordBaseFetch(source.Reads);
        if (!SqlRowVersions.TryRead(_storage, table, reference, out var record)) { return null; }
        return MustDecode(record.Span, table, statement.Snapshot) ? DecodeRow(record, reference, table, defaults, out _, out _, target, source.Reads) : null;
    }
}
