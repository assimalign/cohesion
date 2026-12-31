using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Indexing;
using Assimalign.Cohesion.Database.Indexing.Internal;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal sealed partial class SqlPlanExecutor
{
    // Test-only observation; null in production. Observers retain weak references only.
    internal static Action<object?[]>? RowDecoded { get; set; }
    internal static Action<IndexKey>? IndexKeyBuilt { get; set; }

    // Test seam: sample retained workspace while the validation cursor is still walking.
    internal static Action? UniqueIndexEntryValidated { get; set; }
    internal static Action<string, int, long>? IndexBuildBoundary { get; set; }
    internal static Action<StorageTransaction>? IndexBuildBracketOpened { get; set; }

    // Table X spans both bounded builds and the one description transaction. The
    // second build alone reports progress. Both reservations survive until publication.
    private async Task BuildFirstPostingAsync(SqlCatalogTable table, SqlCatalogIndex index, int[] ordinals,
        SqlStatementContext statement, CancellationToken token)
    {
        var numbers = SqlCatalogIndex.RowNumbers(table.ObjectId);
        var created = new List<SqlCatalogIndex>(2);
        int commits = statement.Metrics.SelfCommits;
        try
        {
            await BuildIndexAsync(table, new IndexDefinition(numbers.Name), [], statement,
                () => created.Add(numbers), token, numbers).ConfigureAwait(false);
            await BuildIndexAsync(table, new IndexDefinition(index.Name, index.Kind), ordinals, statement,
                () => created.Add(index), token, index).ConfigureAwait(false);
            IndexBuildBoundary?.Invoke("publication-before", 0, _storage.JournalLength);
            await SelfCommitAsync(statement, _catalog.CreateIndexAsync(index, PublishedRegistrations(created),
                token, statement.ScriptReceipt, numbers: numbers)).ConfigureAwait(false);
            IndexBuildBoundary?.Invoke("publication-after", 0, _storage.JournalLength);
        }
        finally
        {
            if (statement.Metrics.SelfCommits == commits)
            { await RemoveDroppedIndexesAsync(statement, created).ConfigureAwait(false); }
        }
    }

    private async Task BuildIndexAsync(SqlCatalogTable table, IndexDefinition definition,
        int[] ordinals, SqlStatementContext statement, Action created, CancellationToken cancellationToken, SqlCatalogIndex? metadata = null, bool empty = false, bool replacement = false)
    {
        ulong eventOwner = await _catalog.ReserveIndexTreeOwnerAsync(table.ObjectId, cancellationToken).ConfigureAwait(false);
        bool registered = false;
        try
        {
            _catalog.BeginIndexBuild(eventOwner);
            if (replacement) { RewriteStage?.Invoke("Reserved", (long)eventOwner); }
            IndexBuildBoundary?.Invoke("owner-reserved", 0, _storage.JournalLength);
            // Only progress consumers need a second scan. It counts the versions and decodes none.
            var progress = metadata?.IsRowNumber == true ? null : statement.ProvisioningProgress;
            long total = empty || progress is null ? 0 : CountVersions(table, cancellationToken);
            progress?.Invoke(0, total);
            // Publication confirms the root and every build bracket in journal order.
            // The reservation covers an abandoned tree until that commit.
            PostingIndex? posting = null;
            var index = await statement.Coordinator.ApplyStatementAsync(statement.Transaction,
                async bracket =>
                {
                    IndexBuildBracketOpened?.Invoke(bracket);
                    if (definition.Kind == IndexKind.Posting)
                    {
                        posting = await _indexManager.CreatePostingAsync(statement.Transaction, table.ObjectId, eventOwner,
                            definition, cancellationToken).ConfigureAwait(false);
                    }
                    var createdIndex = posting is not null ? null
                        : await _indexManager.CreateIndexAsync(statement.Transaction, table.ObjectId, eventOwner, definition, cancellationToken, replacement).ConfigureAwait(false);
                    // Track registration before the bracket's commit can fail.
                    created();
                    registered = true;
                    IndexBuildBoundary?.Invoke("root-before-commit", 0, _storage.JournalLength);
                    return createdIndex;
                },
                durable: false, cancellationToken).ConfigureAwait(false);
            _storage.ConfirmPendingCommits();
            IndexBuildBoundary?.Invoke("root-committed", 0, _storage.JournalLength);
            if (replacement) { RewriteStage?.Invoke("RootsCommitted", 0); }
            if (empty) { statement.ProvisioningProgress?.Invoke(0, 0); return; }
            if (posting is not null)
            {
                await BuildPostingsAsync(table, metadata!, posting, ordinals, statement, cancellationToken).ConfigureAwait(false);
                return;
            }
            long processed = await InsertIndexEntriesAsync(table, ordinals, index!, statement, progress is null ? null : total, metadata,
                cancellationToken, replacement).ConfigureAwait(false);
            await ValidateBuiltUniqueIndexAsync(table, index!, statement, cancellationToken,
                metadata is not null && (metadata.Predicate is not null || statement.ProvisioningProgress is null || replacement) ? ordinals : null,
                metadata?.Predicate is not null).ConfigureAwait(false);
            progress?.Invoke(processed, processed);
            if (replacement) { RewriteStage?.Invoke("Prepared", 0); }
        }
        finally
        {
            // After registration the caller detaches and abandons on failure.
            // Before it, even a canceled apply leaves a durable intent to reclaim.
            if (!registered) { _catalog.AbandonTableAs(eventOwner); }
        }
    }

    // Reads the table's versions and inserts their entries in sorted runs, so consecutive entries
    // meet in one leaf whatever order the rows have. A run takes up to half of the statement's
    // memory budget; a table with more entries takes several runs, and no temporary file.
    private async Task<long> InsertIndexEntriesAsync(SqlCatalogTable table, int[] ordinals, BTreeIndex index,
        SqlStatementContext statement, long? total, SqlCatalogIndex? metadata, CancellationToken cancellationToken,
        bool replacement = false)
    {
        long budget = _definitions.StatementMemoryBudget;
        using var run = new IndexEntryRun(budget,
            bytes => statement.Metrics.RemainingHashMemory(budget, bytes) >= bytes,
            bytes => statement.Metrics.ReserveHashMemory(bytes, budget),
            statement.Metrics.ReleaseHashMemory);
        long inserted = 0;
        long read = 0;
        foreach (var version in ScanVersions(table, cancellationToken))
        {
            if ((metadata?.Predicate is null || MatchesBuiltIndex(table, metadata, version.Values, version.Deleter, statement.Coordinator, cancellationToken))
                && TryBuildIndexEntry(table, ordinals, metadata, version.Row, version.Values, version.Deleter, statement.Coordinator,
                    out var key, out var payload))
            {
                ulong reference = version.Row.Number;
                // The shared sorted run stores step zero. A repeated write by the same
                // transaction needs the full identity, including its step.
                if (version.Step != 0)
                {
                    await InsertSteppedEntryAsync(index, key, reference, version.Writer, version.Deleter,
                        version.Step, payload, statement, cancellationToken).ConfigureAwait(false);
                }
                else if (!run.TryAdd(key, reference, version.Writer, version.Deleter, payload))
                {
                    await InsertRunAsync(index, run, statement, inserted, read, total, cancellationToken, replacement).ConfigureAwait(false);
                    inserted = read;
                    run.TryAdd(key, reference, version.Writer, version.Deleter, payload);
                }
            }
            read++;
        }
        await InsertRunAsync(index, run, statement, inserted, read, total, cancellationToken, replacement).ConfigureAwait(false);
        return read;
    }

    private async Task InsertSteppedEntryAsync(BTreeIndex index, IndexKey key, ulong reference,
        TransactionSequence writer, TransactionSequence deleter, uint step, ReadOnlyMemory<byte> payload,
        SqlStatementContext statement, CancellationToken token)
    {
        await statement.Coordinator.ApplyStatementAsync(statement.Transaction, async bracket =>
        {
            await index.InsertVersionAsync(bracket, key, reference, writer, deleter, step, payload, token).ConfigureAwait(false);
            return true;
        }, durable: false, token).ConfigureAwait(false);
        _storage.ConfirmPendingCommits();
    }

    // Each bracket is bounded; no table-sized storage gate prevents another table
    // from committing. The table lock and snapshot pin outlive every bracket.
    private async Task InsertRunAsync(BTreeIndex index, IndexEntryRun run, SqlStatementContext statement,
        long inserted, long read, long? total, CancellationToken cancellationToken, bool replacement)
    {
        run.Sort();
        for (int start = 0; start < run.Count; start += IndexBuildLoop.ChunkSize)
        {
            int first = start;
            int count = Math.Min(IndexBuildLoop.ChunkSize, run.Count - first);
            IndexBuildBoundary?.Invoke("chunk-start", count, _storage.JournalLength);
            await statement.Coordinator.ApplyStatementAsync(statement.Transaction, async bracket =>
            {
                IndexBuildBracketOpened?.Invoke(bracket);
                for (int position = first; position < first + count; position++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    await run.InsertAsync(index, bracket, position, cancellationToken).ConfigureAwait(false);
                }
                IndexBuildBoundary?.Invoke("chunk-before-commit", count, _storage.JournalLength);
                return true;
            }, durable: false, cancellationToken).ConfigureAwait(false);
            _storage.ConfirmPendingCommits();
            IndexBuildBoundary?.Invoke("chunk-committed", count, _storage.JournalLength);

            // Progress counts rows. A partial index takes fewer entries than the run read rows.
            long processed = inserted + (read - inserted) * (first + count) / run.Count;
            if (total is { } expected) { statement.ProvisioningProgress?.Invoke(processed, Math.Max(processed, expected)); }
            if (replacement) { RewriteStage?.Invoke("Copied", processed); }
        }
        run.Clear();
    }

    private long CountVersions(SqlCatalogTable table, CancellationToken cancellationToken)
    {
        long count = 0;
        if (table.ClusteredIndex is { } main)
        {
            var cursor = MainTree(table, main).OpenVersionCursor(IndexKeyRange.All, cancellationToken: cancellationToken);
            try
            {
                while (cursor.MoveNextAsync(cancellationToken).GetAwaiter().GetResult()) { count++; }
                return count;
            }
            finally { cursor.DisposeAsync().GetAwaiter().GetResult(); }
        }
        using var iterator = SqlRowVersions.Scan(_storage, table);
        while (iterator.MoveNext())
        {
            cancellationToken.ThrowIfCancellationRequested();
            count++;
        }
        return count;
    }

    // The build reads every version, also those the purge may remove at any moment. The purge can
    // take the large values of a deleted version before the version itself. No snapshot reads such
    // a version any more, so it needs no entry. Any other version without its values is damage.
    private bool MatchesBuiltIndex(SqlCatalogTable table, SqlCatalogIndex index, object?[] values, TransactionSequence deleter,
        TransactionCoordinator coordinator, CancellationToken cancellationToken)
    {
        try { return MatchesIndex(table, index, values, cancellationToken: cancellationToken, record: false); }
        catch (StorageCorruptionException) when (IsPurgeable(deleter, coordinator)) { return false; }
    }

    private static bool IsPurgeable(TransactionSequence deleter, TransactionCoordinator coordinator)
        => deleter != TransactionSequence.None && deleter < coordinator.PruneBound;

    private bool TryBuildIndexEntry(SqlCatalogTable table, int[] ordinals, SqlCatalogIndex? index, SqlRowId row, object?[] values,
        TransactionSequence deleter, TransactionCoordinator coordinator, out IndexKey key, out ReadOnlyMemory<byte> payload)
    {
        try
        {
            key = index?.IsRowNumber == true ? IndexKey.FromUInt64(row.Number) :
                BuildIndexKey(table, ordinals, values, index?.KeyOrders);
            payload = EntryPayload(table, index, values, key.Length);
            return true;
        }
        catch (StorageCorruptionException) when (IsPurgeable(deleter, coordinator))
        {
            key = default; payload = default;
            return false;
        }
    }

    private async ValueTask ValidateBuiltUniqueIndexAsync(SqlCatalogTable table, BTreeIndex index,
        SqlStatementContext statement, CancellationToken cancellationToken, int[]? valueOrdinals = null, bool nullsDistinct = false)
    {
        if (!index.IsUnique) { return; }

        // Lock/latch order: the caller holds table X before any apply gate, then the
        // cursor takes the tree read latch and page pins for one bounded batch. It
        // takes no key locks and retains no latch across a move or disposal. Table X
        // outlives validation and publication, so latest-state visibility is stable
        // even when the DDL transaction's original snapshot predates live writers.
        // All versions remain in the tree for older readers; only live keys compare.
        await using var cursor = index.OpenCursor(ConstraintCurrentSnapshot(statement), IndexKeyRange.All,
            cancellationToken: cancellationToken);
        IndexKey? previous = null;
        while (await cursor.MoveNextAsync(cancellationToken).ConfigureAwait(false))
        {
            var key = cursor.CurrentKey;
            if (previous is { } last && last.Encoded.Span.SequenceEqual(key.Encoded.Span))
            {
                object? value = null;
                if (valueOrdinals is not null)
                {
                    // Preserve CREATE INDEX's safe scalar diagnostic without retaining
                    // the build's rows or decoding any row on the successful path.
                    var rowId = new SqlRowId(cursor.CurrentEntryReference);
                    if (table.ClusteredIndex is not null)
                    {
                        var found = FetchClustered(table, null, rowId,
                            table.ClusteredIndex.Name.Equals(index.Name, StringComparison.OrdinalIgnoreCase)
                                ? key.Encoded.Span : SqlRowVersions.ReadClusteringKey(cursor.CurrentPayload.Span),
                            ConstraintCurrentSnapshot(statement), statement, pinned: true, cancellationToken)!.Value;
                        if (nullsDistinct && valueOrdinals.Exists(ordinal => found.Values[ordinal] is null)) { continue; }
                        value = SafeValue(valueOrdinals.MapToArray(ordinal => found.Values[ordinal]));
                    }
                    else if (SqlRowVersions.TryRead(_storage, table, rowId, out var record))
                    {
                        var values = DecodeRow(record, rowId, table,
                            _definitions.Get(table, cancellationToken).MissingValues, out _, out _);
                        if (nullsDistinct && valueOrdinals.Exists(ordinal => values[ordinal] is null)) { continue; }
                        value = SafeValue(valueOrdinals.MapToArray(ordinal => values[ordinal]));
                    }
                }
                throw new SqlConstraintViolationException(index.Name, $"{table.Schema}.{table.Name}", "UNIQUE", value);
            }
            // CurrentKey owns its bytes; retaining it across a batch needs no copy.
            previous = key;
            IndexKeyBuilt?.Invoke(key);
            UniqueIndexEntryValidated?.Invoke();
        }
    }

    // The caller holds the affected table grants. Capture just those trees.
    private BTreeIndexRegistration[] PublishedRegistrations(IReadOnlyList<SqlCatalogIndex> added)
        => added.MapToArray(index => _indexManager.Registration(index.TableObjectId, index.Name));
}
