using System;
using System.Collections.Generic;
using System.Threading;

using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal sealed partial class SqlPlanExecutor
{
    // Rows whose key is NULL while a later term of the condition may still fail. Every lookup gets them.
    private const int unknownKey = 0;

    // A join compares the rows of its inputs with each other, or keeps them. So it gets only the rows of the key,
    // also in a run that reads the table. A table on its own passes all rows, and the condition is their first check.
    private IEnumerable<((PageId PageId, int SlotIndex) Location, object?[] Values)> ReadKeyedRows(SqlRelationSource source,
        SqlKeyedRowsPath path, bool isJoined, SqlSubqueryValues? frame, SqlStatementContext statement, CancellationToken token, bool target = false)
    {
        var kept = statement.Metrics.BeginSpill().Kept ??= new SqlKeptRows(statement.Metrics, _definitions.StatementMemoryBudget);
        if (kept.Begin(path, source, target) is { } scan)
        {
            statement.Metrics.AccessPath = "rows-by-key";
            return LookUpRows(scan, true, isJoined, frame, statement, token);
        }
        statement.Metrics.AccessPath = path is SqlKeyedIndexPath indexed ? $"seek:{indexed.Seek.Index.Name}" : "scan";
        return isJoined && kept.Find(path) is { } unread ? LookUpRows(unread, false, true, frame, statement, token)
            : KeyedSource(source, path, statement, token, target);
    }

    private IEnumerable<((PageId PageId, int SlotIndex) Location, object?[] Values)> KeyedSource(
        SqlRelationSource source, SqlKeyedRowsPath path, SqlStatementContext statement, CancellationToken token, bool target)
        => path is SqlKeyedIndexPath indexed && TryResolveSeekTree(source.Table!, indexed.Seek.Index, out var tree)
            ? SeekRows(source, indexed.Seek, tree, statement, token, target: target) : Scan(source, statement, token, target: target);

    // A reservation can drop the kept rows in the middle of a run. The run then reads their source again and
    // skips the returned rows, so both reads need one order. Another session can drop the index between them:
    // the tree of the first read stays readable until the statement ends.
    private IEnumerable<((PageId PageId, int SlotIndex) Location, object?[] Values)> KeyedSource(SqlKeptScan scan,
        SqlStatementContext statement, CancellationToken token)
    {
        if (scan.Path is not SqlKeyedIndexPath indexed) { return Scan(scan.Source, statement, token, target: scan.IsTarget); }
        if (scan.Tree is null && TryResolveSeekTree(scan.Table, indexed.Seek.Index, out var tree)) { scan.Tree = tree; }
        return scan.Tree is { } first ? SeekRows(scan.Source, indexed.Seek, first, statement, token, target: scan.IsTarget)
            : Scan(scan.Source, statement, token, target: scan.IsTarget);
    }

    private IEnumerable<((PageId PageId, int SlotIndex) Location, object?[] Values)> LookUpRows(SqlKeptScan scan, bool isKept,
        bool isJoined, SqlSubqueryValues? frame, SqlStatementContext statement, CancellationToken token)
    {
        // A frame remembers what the condition computed for its row. A term is computed here for other
        // rows, so the evaluator of the kept rows has no frame.
        var evaluator = ExecutionEvaluator(null, token);
        int passed = 0;
        if (TryHashOuterKey(scan.Path, ExecutionEvaluator(frame, token), token, out int? key))
        {
            if (key is not { } hash) { yield break; }
            var rows = isKept ? scan.Open(KeyedSource(scan, statement, token)) : null;
            int match = -1, unknown = -1;
            while (rows is not null && ReferenceEquals(scan.Rows, rows))
            {
                token.ThrowIfCancellationRequested();
                int nextMatch = Next(rows, hash, match);
                int nextUnknown = scan.Path.IsWholeCondition || hash == unknownKey ? -1 : Next(rows, unknownKey, unknown);
                int entry;
                if (nextMatch >= 0 && (nextUnknown < 0 || nextMatch < nextUnknown)) { entry = match = nextMatch; }
                else if (nextUnknown >= 0) { entry = unknown = nextUnknown; }
                else if (ReadToKey(scan, evaluator, hash, token)) { continue; }
                else if (ReferenceEquals(scan.Rows, rows)) { yield break; }
                else { break; }
                passed = entry + 1;
                yield return (default, rows.RowAt(entry));
            }
        }

        // The key gives no lookup, or no rows are kept, or they were dropped. The scan passes the rows that
        // were kept up to the last one this run returned, and goes on with those that follow.
        foreach (var row in KeyedSource(scan, statement, token))
        {
            if (passed != 0) { passed -= TryHashRow(scan, row.Values, evaluator, out _) ? 1 : 0; }
            else if (!isJoined || key is not { } hash || CanMatch(scan, row.Values, hash, evaluator)) { yield return row; }
        }

        static int Next(SqlKeyedRows rows, int hash, int entry) => entry < 0 ? rows.First(hash) : rows.Next(entry);
    }

    // Whether a lookup in the kept rows would find a row.
    private static bool CanMatch(SqlKeptScan scan, object?[] row, int hash, SqlExpressionEvaluator evaluator)
    {
        try
        {
            return TryHashRow(scan, row, evaluator, out int key) && (key == hash || key == unknownKey && !scan.Path.IsWholeCondition);
        }
        catch (Exception exception) when (exception is DatabaseException or DatabaseTypeException)
        {
            // The planner admits no term that can fail. Should one fail, the condition reports it.
            return true;
        }
    }

    // Reads on until a row came that the lookup returns, or the whole table without a hash. False at
    // the end of the table, and when a row is not kept.
    private static bool ReadToKey(SqlKeptScan scan, SqlExpressionEvaluator evaluator, int? hash, CancellationToken token)
    {
        while (scan.TryRead(out var row))
        {
            token.ThrowIfCancellationRequested();
            int key;
            try
            {
                if (!TryHashRow(scan, row, evaluator, out key)) { continue; }
            }
            catch (Exception exception) when (exception is DatabaseException or DatabaseTypeException)
            {
                // The planner admits no term that can fail. Should one fail, the condition reports it.
                scan.Refuse();
                return false;
            }
            if (!scan.TryKeep(row, key)) { return false; }
            if (hash is not null && (key == hash || key == unknownKey && !scan.Path.IsWholeCondition)) { return true; }
        }
        return false;
    }

    /// <summary>
    /// Computes the hash under which a row is kept. A row that the condition cannot admit has none.
    /// </summary>
    private static bool TryHashRow(SqlKeptScan scan, object?[] row, SqlExpressionEvaluator evaluator, out int hash)
    {
        var path = scan.Path;
        row = scan.JoinedRow(row);
        hash = unknownKey;
        foreach (var filter in path.Filters)
        {
            object? result = evaluator.Evaluate(filter, row);
            if (result is false || result is null && path.IsWholeCondition) { return false; }
        }
        var code = new HashCode();
        bool isUnknown = false;
        foreach (var key in path.Keys)
        {
            object? value = evaluator.Evaluate(key.Inner, row);
            if (value is null && !key.MatchesNull)
            {
                if (path.IsWholeCondition) { return false; }
                isUnknown = true;
            }
            code.Add(SqlValueComparer.GetHashCode(value, key.Collation));
        }
        if (!isUnknown) { hash = code.ToHashCode(); }
        return true;
    }

    /// <summary>
    /// Computes the hash that a run looks up. It is null when no row can match.
    /// </summary>
    /// <returns>
    /// <see langword="false"/> when the run must read the table: the value fails, no comparison accepts
    /// it, or it is NULL and a later term of the condition may still fail.
    /// </returns>
    private static bool TryHashOuterKey(SqlKeyedRowsPath path, SqlExpressionEvaluator evaluator, CancellationToken token, out int? hash)
    {
        hash = null;
        var code = new HashCode();
        bool isUnknown = false;
        try
        {
            // Every value, also after a NULL: one that fails is reported only by the condition.
            foreach (var key in path.Keys)
            {
                object? value = evaluator.Evaluate(key.Outer, []);
                if (value is string or SqlCharacter && !IsValidText(value, token)) { return false; }
                isUnknown |= value is null && !key.MatchesNull;
                code.Add(SqlValueComparer.GetHashCode(value, key.Collation));
            }
        }
        catch (DatabaseException) { return false; }
        if (isUnknown) { return path.IsWholeCondition; }
        hash = code.ToHashCode();
        return true;
    }
}
