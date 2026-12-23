using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Indexing;
using Assimalign.Cohesion.Database.Sql.Catalog;
using Assimalign.Cohesion.Database.Transactions;
using Assimalign.Cohesion.Database.Types;
using Assimalign.Cohesion.Database.Types.Text;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal sealed partial class SqlPlanExecutor
{
    // SQL slots use fewer than eleven bits (even the slot directory alone
    // costs four bytes per slot in an 8 KiB page). Keep the page id intact.
    private const int postingColumnShift = 11;
    private const ulong postingColumnMask = 31UL << postingColumnShift;

    private static TextVector AnalyzeColumn(TextAnalyzer analyzer, object? value)
    {
        try
        {
            var vector = analyzer.Analyze(value switch
            {
                string text => text,
                SqlCharacter character => character.Text.TrimEnd(' '),
                null => string.Empty,
                _ => throw new SqlPlanningException("CS05103", ErrorMessages.TextIndexColumns),
            });
            foreach (var lexeme in vector.Lexemes)
            {
                if (Encoding.UTF8.GetByteCount(lexeme.Text) > PostingIndex.MaxTermLength)
                { throw new SqlExecutionException("CS05110", ErrorMessages.TextIndexTermLimit); }
            }
            return vector;
        }
        catch (TextException error) { throw SqlTextSearch.Translate(error); }
    }

    private static async ValueTask ChangePostingsAsync(SqlCatalogTable table, SqlStatementContext statement, SqlLiveIndex live,
        PostingIndex posting, object?[] values, ulong reference, bool insert, CancellationToken token)
    {
        // Row locks already established which physical version can be written.
        // A writer may have started before DDL or refreshed an upsert probe.
        var snapshot = statement.Transaction.CaptureCommittedSnapshot();
        if (!statement.Coordinator.TryGetStorageTransaction(statement.Transaction, out var bracket))
        { throw new SqlExecutionException(SqlExecutionException.InternalErrorCode, ErrorMessages.PostingIndexUnavailable); }
        if (live.Metadata.Spatial is { } spatial)
        {
            int ordinal = live.KeyOrdinals[0];
            var keys = SqlSpatialIndex.Terms(SqlSpatialIndex.Grid(spatial, table.Columns[ordinal]), values[ordinal], token);
            if (keys.Length == 0) { return; }
            var change = insert
                ? await posting.InsertAsync(bracket, snapshot, reference, 0, keys, token).ConfigureAwait(false)
                : await posting.DeleteAsync(bracket, snapshot, reference, keys, token).ConfigureAwait(false);
            change.Record(statement.Coordinator.VersionStore);
            return;
        }
        var analyzer = SqlTextSearch.Analyzer(live.Metadata.Analyzer!.Name);
        for (int column = 0; column < live.KeyOrdinals.Length; column++)
        {
            var vector = AnalyzeColumn(analyzer, values[live.KeyOrdinals[column]]);
            var terms = new PostingTerm[vector.Lexemes.Count];
            for (int i = 0; i < terms.Length; i++) { terms[i] = PostingTerm.Encode(vector.Lexemes[i]); }
            ulong document = reference | ((ulong)column << postingColumnShift);
            var undo = insert
                ? await posting.InsertAsync(bracket, snapshot, document, PostingTerm.GetDocumentLength(vector), terms, token).ConfigureAwait(false)
                : await posting.DeleteAsync(bracket, snapshot, document, terms, token).ConfigureAwait(false);
            undo.Record(statement.Coordinator.VersionStore);
        }
    }

    private async Task BuildPostingsAsync(SqlCatalogTable table, SqlCatalogIndex metadata, PostingIndex posting,
        int[] ordinals, SqlStatementContext statement, CancellationToken token)
    {
        // BulkBuild opens its own physical brackets outside the root apply.
        var gate = TransactionCheckpointInterlock.ForStorage(_storage);
        gate.ThrowIfWriteNested();
        // The DDL table lock excludes writers. Retain only the sorted build
        // streams, charging capacity, key and position bytes before retaining.
        using var memory = new SqlDmlMemory(statement.Metrics, _definitions.StatementMemoryBudget);
        memory.Reserve(64 * 1024);
        var documents = new List<(ulong Reference, int Length)>();
        var terms = new List<(IndexKey Term, ulong Reference, ReadOnlyMemory<byte> Payload)>();
        var builder = await statement.Coordinator.BeginAsync(IsolationLevel.Snapshot, token).ConfigureAwait(false);
        try
        {
            var grid = metadata.Spatial is { } spatial ? SqlSpatialIndex.Grid(spatial, table.Columns[ordinals[0]]) : null;
            var analyzer = metadata.Analyzer is { } descriptor ? SqlTextSearch.Analyzer(descriptor.Name) : null;
            var snapshot = builder.Snapshot;
            foreach (var version in ScanVersions(table, token))
            {
                if (!snapshot.IsVisible(version.Writer) ||
                    version.Deleter != TransactionSequence.None && snapshot.IsVisible(version.Deleter)) { continue; }
                ulong reference = SqlRecordLocation.Pack(version.Location.PageId, version.Location.SlotIndex);
                if (grid is not null)
                {
                    var keys = SqlSpatialIndex.Terms(grid, version.Values[ordinals[0]], token);
                    if (keys.Length == 0) { continue; }
                    memory.Reserve(48 + 200L * keys.Length);
                    documents.Add((reference, 0));
                    foreach (var key in keys) { terms.Add((key.Term, reference, key.Payload)); }
                    continue;
                }
                for (int column = 0; column < ordinals.Length; column++)
                {
                    var vector = AnalyzeColumn(analyzer!, version.Values[ordinals[column]]);
                    ulong document = reference | ((ulong)column << postingColumnShift);
                    memory.Reserve(48);
                    documents.Add((document, PostingTerm.GetDocumentLength(vector)));
                    foreach (var lexeme in vector.Lexemes)
                    {
                        memory.Reserve(192L + Encoding.UTF8.GetByteCount(lexeme.Text) + 2L * lexeme.Positions.Count);
                        var term = PostingTerm.Encode(lexeme);
                        terms.Add((term.Term, document, term.Payload));
                    }
                }
            }
            documents.Sort(static (left, right) => left.Reference.CompareTo(right.Reference));
            terms.Sort(static (left, right) =>
            {
                int order = left.Term.CompareTo(right.Term);
                return order == 0 ? left.Reference.CompareTo(right.Reference) : order;
            });

            using var build = posting.BulkBuild(snapshot, documents, terms, token).GetEnumerator();
            while (true)
            {
                IndexBuildBoundary?.Invoke("chunk-start", 0, _storage.JournalLength);
                // Each move writes one batch or installs the completed dictionary.
                // Admission precedes every page latch and may truncate the journal.
                long start;
                bool more;
                using (gate.EnterIndependent("SqlIndexBuild", unchecked((long)builder.Sequence.Value), token))
                {
                    start = _storage.JournalLength;
                    more = build.MoveNext();
                }
                IndexBuildBoundary?.Invoke(more ? "chunk-committed" : "posting-installed", more ? build.Current : 0, _storage.JournalLength);
                await CheckpointReplacementCopyAsync(statement, start, token).ConfigureAwait(false);
                if (!more) { break; }
            }

            // Publication is a separate durable catalog commit. Its crash
            // recovery must never scrub a published build as an aborted writer.
            await statement.Coordinator.CommitAsync(builder, token).ConfigureAwait(false);
            _indexManager.MarkPostingBuild(table.ObjectId, metadata.Name, builder.Sequence);
            statement.ProvisioningProgress?.Invoke(documents.Count, documents.Count);
        }
        finally
        {
            if (builder.State == TransactionState.Active && !_storage.IsOffline)
            { await statement.Coordinator.RollbackAsync(builder, CancellationToken.None).ConfigureAwait(false); }
        }
    }
}
