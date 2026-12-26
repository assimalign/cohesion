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

    private async Task BuildIndexAsync(SqlCatalogTable table, IndexDefinition definition,
        int[] ordinals, SqlStatementContext statement, Action created, CancellationToken cancellationToken, SqlCatalogIndex? metadata = null)
    {
        ulong eventOwner = await _catalog.ReserveIndexTreeOwnerAsync(table.ObjectId, cancellationToken).ConfigureAwait(false);
        bool registered = false;
        try
        {
            _catalog.BeginIndexBuild(eventOwner);
            IndexBuildBoundary?.Invoke("owner-reserved", 0, _storage.JournalLength);
            // Only progress consumers need a second, counting scan.
            long total = 0;
            if (statement.ProvisioningProgress is not null)
            {
                foreach (var row in ScanVersions(table, cancellationToken)) { total++; }
            }
            statement.ProvisioningProgress?.Invoke(0, total);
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
                        : await _indexManager.CreateIndexAsync(statement.Transaction, table.ObjectId, eventOwner, definition, cancellationToken).ConfigureAwait(false);
                    // Track registration before the bracket's commit can fail.
                    created();
                    registered = true;
                    IndexBuildBoundary?.Invoke("root-before-commit", 0, _storage.JournalLength);
                    return createdIndex;
                },
                durable: false, cancellationToken).ConfigureAwait(false);
            _storage.ConfirmPendingCommits();
            IndexBuildBoundary?.Invoke("root-committed", 0, _storage.JournalLength);
            if (posting is not null)
            {
                await BuildPostingsAsync(table, metadata!, posting, ordinals, statement, cancellationToken).ConfigureAwait(false);
                return;
            }
            long processed = 0;

            // Each bracket is bounded; no table-sized storage gate prevents another table
            // from committing. The table lock and snapshot pin outlive every bracket.
            SqlDmlMemory? memory = null;
            await IndexBuildLoop.RunAsync(ScanVersions(table, cancellationToken), async (batch, token) =>
            {
                var included = metadata?.Predicate is null ? batch : Array.FindAll(batch,
                    version => MatchesBuiltIndex(table, metadata, version.Values, version.Deleter, statement.Coordinator, cancellationToken));
                IndexBuildBoundary?.Invoke("chunk-start", batch.Length, _storage.JournalLength);
                await statement.Coordinator.ApplyStatementAsync(statement.Transaction, async bracket =>
                {
                    IndexBuildBracketOpened?.Invoke(bracket);
                    foreach (var version in included)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        if (!TryBuildIndexEntry(table, ordinals, metadata, version.Values, version.Deleter, statement.Coordinator, out var key, out var payload)) { continue; }
                        await index!.InsertVersionAsync(bracket, key, SqlRecordLocation.Pack(version.Location.PageId, version.Location.SlotIndex),
                            version.Writer, version.Deleter, payload, cancellationToken).ConfigureAwait(false);
                    }
                    IndexBuildBoundary?.Invoke("chunk-before-commit", included.Length, _storage.JournalLength);
                    return true;
                }, durable: false, cancellationToken).ConfigureAwait(false);
                _storage.ConfirmPendingCommits();
                IndexBuildBoundary?.Invoke("chunk-committed", batch.Length, _storage.JournalLength);
                processed += batch.Length;
                statement.ProvisioningProgress?.Invoke(processed, Math.Max(processed, total));
            }, _ => default, cancellationToken,
                beginChunk: () =>
                {
                    memory = new SqlDmlMemory(statement.Metrics, _definitions.StatementMemoryBudget);
                    try { memory.Reserve(80L + IndexBuildLoop.ChunkSize * 96L); return memory; }
                    catch { memory.Dispose(); throw; }
                }, retain: version => memory!.Retain(version.Values)).ConfigureAwait(false);
            await ValidateBuiltUniqueIndexAsync(table, index!, statement, cancellationToken,
                metadata is not null && (metadata.Predicate is not null || statement.ProvisioningProgress is null) ? ordinals : null,
                metadata?.Predicate is not null).ConfigureAwait(false);
            statement.ProvisioningProgress?.Invoke(processed, processed);
        }
        finally
        {
            // After registration the caller detaches and abandons on failure.
            // Before it, even a canceled apply leaves a durable intent to reclaim.
            if (!registered) { _catalog.AbandonTableAs(eventOwner); }
        }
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

    private bool TryBuildIndexEntry(SqlCatalogTable table, int[] ordinals, SqlCatalogIndex? index, object?[] values,
        TransactionSequence deleter, TransactionCoordinator coordinator, out IndexKey key, out ReadOnlyMemory<byte> payload)
    {
        try
        {
            key = BuildIndexKey(table, ordinals, values, index?.KeyOrders);
            payload = BuildIndexPayload(table, index, values);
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
                    var (pageId, slotIndex) = SqlRecordLocation.Unpack(cursor.CurrentEntryReference);
                    if (_storage.TryReadRecord(pageId, slotIndex, table.ObjectId, out var record))
                    {
                        var values = DecodeRow(record, pageId, slotIndex, table,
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
