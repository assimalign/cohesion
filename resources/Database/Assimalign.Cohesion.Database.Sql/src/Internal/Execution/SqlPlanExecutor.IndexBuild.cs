using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Indexing;
using Assimalign.Cohesion.Database.Indexing.Internal;
using Assimalign.Cohesion.Database.Sql.Catalog;
using Assimalign.Cohesion.Database.Storage;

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

    private async Task BuildDeferredIndexAsync(SqlCatalogTable table, IndexDefinition definition,
        int[] ordinals, SqlStatementContext statement, Action created, CancellationToken cancellationToken, SqlCatalogIndex? metadata = null,
        ulong physicalOwner = 0, bool retryRootAdmission = false)
    {
        ulong eventOwner = physicalOwner == 0 ? await WithCatalogMigrationAdmissionAsync(
            () => _catalog.ReserveIndexTreeOwner(table.ObjectId, cancellationToken), statement, cancellationToken).ConfigureAwait(false) : physicalOwner;
        bool buildSucceeded = false;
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
            statement.ObserveCopyJournalStart(_storage.JournalLength);
            statement.CheckCopySpace(1);
            long journalStart = 0;
            // Ordinary B-tree brackets share one data wait. Prepared replacements and
            // posting builds have their own checkpoint and publication protocols.
            bool waitPerBracket = physicalOwner != 0 || definition.Kind == IndexKind.Posting;
            PostingIndex? posting = null;
            var index = await WithMigrationAdmissionAsync(() => statement.Coordinator.ApplyStatementAsync(statement.Transaction,
                async bracket =>
                {
                    IndexBuildBracketOpened?.Invoke(bracket);
                    statement.ObserveCopyJournalStart(_storage.JournalLength - 38);
                    statement.CheckCopySpace(1);
                    long allocationStart = statement.CaptureCopyAllocations();
                    journalStart = _storage.JournalLength - 38;
                    if (definition.Kind == IndexKind.Posting)
                    {
                        posting = await _indexManager.CreatePostingAsync(statement.Transaction, table.ObjectId, eventOwner,
                            definition, physicalOwner != 0, cancellationToken).ConfigureAwait(false);
                    }
                    var createdIndex = posting is not null ? null : physicalOwner == 0
                        ? await _indexManager.CreateIndexAsync(statement.Transaction, table.ObjectId, definition, cancellationToken, eventOwner).ConfigureAwait(false)
                        : await _indexManager.CreatePreparedAsync(statement.Transaction, table.ObjectId, physicalOwner, definition, cancellationToken).ConfigureAwait(false);
                    // Track registration before the bracket's commit can fail.
                    created();
                    statement.AddCopyAllocations(allocationStart);
                    IndexBuildBoundary?.Invoke("root-before-commit", 0, _storage.JournalLength);
                    return createdIndex;
                },
                durable: waitPerBracket, cancellationToken, waitForAdmission: false), false, statement, cancellationToken,
                retryIndexAdmission: retryRootAdmission).ConfigureAwait(false);
            IndexBuildBoundary?.Invoke("root-committed", 0, _storage.JournalLength);
            await CheckpointReplacementCopyAsync(statement, journalStart, cancellationToken).ConfigureAwait(false);
            if (posting is not null)
            {
                await BuildPostingsAsync(table, metadata!, posting, ordinals, statement, physicalOwner != 0, cancellationToken).ConfigureAwait(false);
                buildSucceeded = true;
                return;
            }
            // A root never moves on splits. Capture once, outside the row-bracket loop;
            // per-bracket costing must not walk/allocate the whole database directory.
            var registration = _indexManager.Registration(table.ObjectId, definition.Name, includePrepared: physicalOwner != 0);
            long root = registration.RootPageId;
            ulong owner = _indexManager.PageOwner(registration);
            long processed = 0;
            int maximumEntry = 28;

            // Each bracket is bounded; no table-sized storage gate prevents another table
            // from committing. The table lock and snapshot pin outlive every bracket.
            SqlDmlMemory? memory = null;
            await IndexBuildLoop.RunAsync(ScanVersions(table, cancellationToken), async (batch, token) =>
            {
                var included = metadata?.Predicate is null ? batch : batch.Where(version => MatchesIndex(table, metadata, version.Values, cancellationToken: cancellationToken, record: false)).ToArray();
                long touches = 0, allocations = 0;
                if (statement.CheckpointCopy)
                {
                    foreach (var version in included)
                    { maximumEntry = Math.Max(maximumEntry, BuildEntryWidth(table, metadata, ordinals, version.Values)); }
                    int height = SqlSchemaProvisioner.JointTreeHeight(_storage, root, owner, out int free);
                    if (free < included.Length * maximumEntry) { height += SqlSchemaProvisioner.JointTreeGrowth(included.Length, maximumEntry); }
                    touches = included.Length * (4L * height + 3);
                    allocations = included.Length * 2L * height;
                    statement.ObserveCopyJournalStart(_storage.JournalLength);
                    statement.CheckCopySpace(touches, allocations);
                }
                IndexBuildBoundary?.Invoke("chunk-start", batch.Length, _storage.JournalLength);
                await WithMigrationAdmissionAsync(() => statement.Coordinator.ApplyStatementAsync(statement.Transaction, async bracket =>
                {
                    IndexBuildBracketOpened?.Invoke(bracket);
                    statement.ObserveCopyJournalStart(_storage.JournalLength - 38);
                    statement.CheckCopySpace(touches, allocations);
                    long allocationStart = statement.CaptureCopyAllocations();
                    journalStart = _storage.JournalLength - 38;
                    foreach (var version in included)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var key = BuildIndexKey(table, ordinals, version.Values, metadata?.KeyOrders);
                        await index!.InsertVersionAsync(bracket, key, SqlRecordLocation.Pack(version.Location.PageId, version.Location.SlotIndex),
                            version.Writer, version.Deleter, BuildIndexPayload(table, metadata, version.Values), cancellationToken).ConfigureAwait(false);
                    }
                    statement.AddCopyAllocations(allocationStart);
                    IndexBuildBoundary?.Invoke("chunk-before-commit", included.Length, _storage.JournalLength);
                    return true;
                }, durable: waitPerBracket, cancellationToken, waitForAdmission: false), false, statement, cancellationToken,
                    retryIndexAdmission: true).ConfigureAwait(false);
                IndexBuildBoundary?.Invoke("chunk-committed", batch.Length, _storage.JournalLength);
                await CheckpointReplacementCopyAsync(statement, journalStart, cancellationToken).ConfigureAwait(false);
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
            if (!waitPerBracket)
            {
                // The catalog has a separate journal. Cover the root (even for an
                // empty table) and every chunk before publication can be appended.
                try { _storage.ConfirmDdlCommit(_storage.WriteAheadJournal.LastLsn); }
                catch (StorageOfflineException offline)
                {
                    throw DatabaseTransactionCommitUnconfirmedException.Create(SqlDatabase.OfflineCode, statement.DatabaseName, offline);
                }
            }
            statement.ProvisioningProgress?.Invoke(processed, processed);
            buildSucceeded = true;
        }
        finally
        {
            if (!buildSucceeded) { _catalog.EndIndexBuild(eventOwner, false); }
            if (!buildSucceeded && physicalOwner == 0) { _catalog.AbandonTableAs(eventOwner); }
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
                        if (nullsDistinct && valueOrdinals.Any(ordinal => values[ordinal] is null)) { continue; }
                        value = SafeValue(valueOrdinals.Select(ordinal => values[ordinal]).ToArray());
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
    private BTreeIndexRegistration[] PublishedRegistrations(IReadOnlyList<SqlCatalogIndex> added, bool includePrepared = false)
        => added.Select(index => _indexManager.Registration(index.TableObjectId, index.Name, includePrepared)).ToArray();
}
