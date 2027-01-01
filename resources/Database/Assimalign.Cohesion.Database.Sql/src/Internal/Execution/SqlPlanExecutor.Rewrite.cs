using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Indexing;
using Assimalign.Cohesion.Database.Indexing.Internal;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal sealed partial class SqlPlanExecutor
{
    internal static Action<string, long>? RewriteStage { get; set; }

    // Physical compaction and ALTER TYPE share this copier and publication path.
    internal async Task RewriteTableAsync(SqlCatalogTable table, SqlStatementContext statement,
        CancellationToken cancellationToken, Func<SqlCatalogTable, ulong, SqlCatalogTable>? describe = null,
        Func<object?[], object?[]>? transform = null, Action<SqlCatalogTable, SqlCatalogIndex[]>? validate = null, bool definitionChange = false, IReadOnlyList<SqlCatalogIndex>? additionalIndexes = null)
    {
        // Lock/latch order: fail-fast schema admission -> shared definition lease -> old
        // table X (both before queueing) -> reserved table X -> coordinator apply gate
        // -> index directory/tree latch/page pins. DROP SCHEMA and sequence DDL take the lease
        // after their object locks instead; the lock manager sees each of these waits and
        // picks a victim when they close a cycle. No apply gate
        // or page/tree latch spans catalog publication. The snapshot gate precedes the
        // catalog writer, which takes admission for its bracket. The statement epoch
        // and logical transaction pin outlive all copying, directory cleanup and undo.
        // A source scan may retain a source-page pin (no latch) before target apply;
        // source and target owners are disjoint and reclamation waits for these pins.
        var ownedGrants = await LockOwnedSequencesAsync([table], statement, cancellationToken).ConfigureAwait(false);
        await statement.Coordinator.LockManager.AcquireAsync(statement.DdlLockOwner,
            LockResource.Object(table.ObjectId), LockMode.Exclusive, cancellationToken).ConfigureAwait(false);
        VerifyOwnedSequences([table], ownedGrants, statement);
        // Exact description identity also refuses a metadata edit with unchanged owner id.
        if (!_catalog.TryGetTable(table.Schema, table.Name, out var current) || !ReferenceEquals(current, table))
        {
            throw new SqlDefinitionChangedException(table);
        }
        describe ??= static (previous, id) => new SqlCatalogTable(id, previous.Schema, previous.Name,
            previous.Columns, previous.PrimaryKeyColumns, previous.Owner, previous.OwningSchema, previous.Constraints);
        await ReplaceTableStorageAsync([table], null, describe, transform, copyRows: true, restartIdentity: false,
            SqlObjectIdentity.Table(table.Schema, table.Name), statement, cancellationToken, validate, definitionChange, additionalIndexes).ConfigureAwait(false);
    }

    private async Task ReplaceTableStorageAsync(SqlCatalogTable[] previous, IReadOnlyList<SqlCatalogTable>? named,
        Func<SqlCatalogTable, ulong, SqlCatalogTable>? describe, Func<object?[], object?[]>? transform,
        bool copyRows, bool restartIdentity, string actualObject, SqlStatementContext statement, CancellationToken cancellationToken,
        Action<SqlCatalogTable, SqlCatalogIndex[]>? validate = null, bool definitionChange = false,
        IReadOnlyList<SqlCatalogIndex>? additionalIndexes = null, SqlCatalogIndex? removedIndex = null,
        bool createsIndex = false, long? replayThrough = null)
    {
        var oldIndexes = previous.SelectMany(table => table.AllIndexes(_catalog.GetIndexes(table.ObjectId))).ToArray();
        var retiredIndexes = new Dictionary<SqlCatalogIndex, BTreeIndex>(ReferenceEqualityComparer.Instance);
        foreach (var index in oldIndexes)
        {
            if (index.IsClustered) { retiredIndexes.Add(index, MainTree(previous.First(t => t.ObjectId == index.TableObjectId), index)); }
            else if (_indexManager.TryGetIndex(index.TableObjectId, index.Name, out var tree)) { retiredIndexes.Add(index, tree); }
        }
        if (statement.ScriptReceipt is { } receipt)
        {
            SqlCatalog.CheckScriptReceipt(receipt, actualObject, generationAdvance: definitionChange ? 1UL : 0UL, createsObject: createsIndex);
        }
        var replacements = await _catalog.ReserveStorageReplacementAsync(previous, named, describe, cancellationToken).ConfigureAwait(false);
        var created = new List<SqlCatalogIndex>();
        var treeOwners = new Dictionary<SqlCatalogIndex, ulong>();
        bool published = false;
        long reported = replayThrough ?? -1;
        bool copying = false;
        void Progress(long count)
        {
            if (count <= reported) { return; }
            reported = count;
            statement.ProvisioningProgress?.Invoke(count, null);
        }
        Exception? operationFailure = null;
        try
        {
            var mapping = previous.Select((table, index) => (table.ObjectId, Replacement: replacements[index]))
                .ToDictionary(pair => pair.ObjectId, pair => pair.Replacement);
            // Replacing a name keeps its position, including after reopen. Only a new name appends.
            var indexes = new List<SqlCatalogIndex>();
            foreach (var old in oldIndexes)
            {
                if (old.IsRowNumber) { continue; }
                var index = old == removedIndex ? additionalIndexes?.Single() : old;
                if (index is not null) { indexes.Add(index.WithTableObjectId(mapping[old.TableObjectId].ObjectId)); }
            }
            if (removedIndex is null && additionalIndexes is not null)
            {
                foreach (var index in additionalIndexes) { indexes.Add(index.WithTableObjectId(replacements[0].ObjectId)); }
            }
            foreach (var index in indexes)
            {
                if (!index.IsClustered) { continue; }
                var owner = replacements.First(table => table.ObjectId == index.TableObjectId);
                RequireFirst(owner, owner.ClusteredIndex);
                owner.ClusteredIndex = index;
            }
            foreach (var table in replacements)
            {
                if (table.ClusteredIndex is not null &&
                    indexes.Any(index => index.TableObjectId == table.ObjectId && index.Posting is not null))
                {
                    table.RowNumberIndex = SqlCatalogIndex.RowNumbers(table.ObjectId);
                    indexes.Add(table.RowNumberIndex);
                }
            }
            if (copyRows) { RewriteStage?.Invoke("Reserved", checked((long)replacements[0].ObjectId)); }
            else { TruncateReserved?.Invoke(); }
            foreach (var table in replacements)
            {
                // Newly reserved sequences are unreachable through either SQL name/id
                // lookup. Taking their X grant here cannot wait for another session.
                foreach (var column in copyRows ? table.Columns.Where(column => column.Identity is not null && previous[0].FindColumn(column.Name)?.Identity is null) : Enumerable.Empty<SqlCatalogColumn>())
                {
                    var sequence = _catalog.IdentitySequence(table.ObjectId, column.Name);
                    await statement.Coordinator.LockManager.AcquireAsync(statement.DdlLockOwner,
                        LockResource.Object(sequence.ObjectId), LockMode.Exclusive, cancellationToken).ConfigureAwait(false);
                    SqlSequenceExecution.CheckGrant(statement, statement.DdlLockOwner);
                }
                await statement.Coordinator.LockManager.AcquireAsync(statement.DdlLockOwner,
                    LockResource.Object(table.ObjectId), LockMode.Exclusive, cancellationToken).ConfigureAwait(false);
                _definitions.Get(table, cancellationToken);
            }
            if (indexes.Count != 0)
            {
                foreach (var index in indexes)
                {
                    treeOwners.Add(index, await _catalog.ReserveIndexTreeOwnerAsync(index.TableObjectId, cancellationToken).ConfigureAwait(false));
                }
                foreach (ulong owner in treeOwners.Values) { _catalog.BeginIndexBuild(owner); }
                await statement.Coordinator.ApplyStatementAsync(statement.Transaction, async _ =>
                {
                    foreach (var index in indexes)
                    {
                        var definition = new IndexDefinition(index.Name, index.Kind, index.IsUnique);
                        if (index.Posting is not null)
                        {
                            await _indexManager.CreatePostingAsync(statement.Transaction, index.TableObjectId, treeOwners[index],
                                definition, cancellationToken).ConfigureAwait(false);
                        }
                        else
                        {
                            await _indexManager.CreateIndexAsync(statement.Transaction, index.TableObjectId,
                                treeOwners[index], definition, cancellationToken).ConfigureAwait(false);
                        }
                        created.Add(index);
                    }
                    return true;
                }, durable: false, cancellationToken).ConfigureAwait(false);
                _storage.ConfirmPendingCommits();
                if (copyRows) { RewriteStage?.Invoke("RootsCommitted", 0); }
            }
            if (copyRows)
            {
                var descriptions = indexes.ToArray();
                copying = true;
                long copied = await CopyReplacementRowsAsync(previous[0], replacements[0], statement,
                    transform, Progress, replayThrough is null, cancellationToken).ConfigureAwait(false);
                copying = false;
                await BuildReplacementIndexesAsync(replacements[0], descriptions, statement,
                    cancellationToken).ConfigureAwait(false);
                validate?.Invoke(replacements[0], descriptions);
                statement.ProvisioningProgress?.Invoke(copied, copied);
                RewriteStage?.Invoke("Prepared", 0);
            }
            else { TruncatePrepared?.Invoke(); }
            while (true)
            {
                await _catalog.TruncateSnapshotGate.WaitAsync(cancellationToken).ConfigureAwait(false);
                TransactionContext? marker = null;
                try
                {
                    marker = await statement.Coordinator.BeginVisibilityMarkerAsync(cancellationToken).ConfigureAwait(false);
                    await _catalog.PublishStorageReplacementAsync(previous, named, replacements, indexes, PublishedRegistrations(indexes),
                        retiredIndexes, restartIdentity, marker.Sequence,
                        actualObject,
                        statement.ScriptReceipt, cancellationToken, definitionChange, createsIndex).ConfigureAwait(false);
                    // Set before any observer can throw: publication is irrevocable, and cleanup
                    // must remove old handles even when cancellation or a test observer intervenes.
                    published = true;
                    statement.Metrics.RecordSelfCommit();
                    if (copyRows) { RewriteStage?.Invoke("Published", 0); }
                    else { TruncatePublished?.Invoke(); }
                    break;
                }
                catch (TransactionAdmissionCanceledException) when (!published && !cancellationToken.IsCancellationRequested)
                {
                    // The publication bracket did not start. Release the marker and snapshot
                    // gate before waiting, then retry only publication with a fresh marker.
                }
                finally
                {
                    try
                    {
                        if (marker is not null)
                        {
                            await statement.Coordinator.RollbackAsync(marker, CancellationToken.None).ConfigureAwait(false);
                            if (published) { _catalog.ReleaseTruncatePublication(previous, marker.Sequence); }
                        }
                    }
                    finally { _catalog.TruncateSnapshotGate.Release(); }
                }
                await _catalog.WaitForAdmissionAsync(cancellationToken, bracketClass: null).ConfigureAwait(false);
            }
            AfterSelfCommit?.Invoke();
        }
        catch (StorageTempException failure) when (copying && replayThrough is null && SqlClusteredCopy.SpaceUnavailable(failure))
        {
            // Other statements may take the shared quota after the local check. A failed
            // Append or Complete destroys the sorter's inputs. Abandon this entire
            // unpublished owner before retrying without files, still under table X.
        }
        catch (StorageTempException failure) when (copying)
        {
            operationFailure = SqlSpilledResultSet.Translate(failure);
            throw operationFailure;
        }
        catch (Exception failure)
        {
            // Preserve the original coded storage/cancellation failure if mandatory
            // directory cleanup also fails; neither outcome may hide the other.
            operationFailure = failure;
            throw;
        }
        finally
        {
            try
            {
                // On failure the finally below abandons every reservation, including
                // trees that did not reach the directory. Detach here without notifying twice.
                await RemoveDroppedIndexesAsync(statement, published ? oldIndexes : created,
                    cancellationToken: CancellationToken.None, abandonOwner: published).ConfigureAwait(false);
            }
            catch (Exception cleanupFailure) when (operationFailure is not null)
            {
                throw new AggregateException(operationFailure, cleanupFailure);
            }
            finally
            {
                if (!published)
                {
                    foreach (ulong owner in treeOwners.Values) { _catalog.AbandonTableAs(owner); }
                    _catalog.AbandonStorageReplacement(replacements);
                }
            }
        }
        if (!published)
        {
            await ReplaceTableStorageAsync(previous, named, describe, transform, copyRows, restartIdentity,
                actualObject, statement, cancellationToken, validate, definitionChange, additionalIndexes,
                removedIndex, createsIndex, reported).ConfigureAwait(false);
        }
    }

    private async Task<long> CopyReplacementRowsAsync(SqlCatalogTable previous, SqlCatalogTable replacement,
        SqlStatementContext statement, Func<object?[], object?[]>? transform, Action<long> progress,
        bool allowSpill, CancellationToken token)
    {
        long processed = 0;
        progress(0);
        // Table X has waited for all writers and their undo. Older snapshots read the old
        // owner. Only live versions enter this owner, with the committed writer and step zero.
        // A source page may stay pinned across brackets, but no latch spans the conversion.
        var snapshot = ConstraintCurrentSnapshot(statement);
        using var scan = ScanVersions(previous, token, statement.Metrics, snapshot).GetEnumerator();
        var layout = replacement.ClusteredIndex is { } main ? _definitions.Get(replacement, token).GetIndex(main) : null;
        using var clustered = layout is null ? null : new SqlClusteredCopy(_storage, replacement,
            MainTree(replacement, layout.Index), statement, _definitions.StatementMemoryBudget, allowSpill ? _definitions.Engine : null, token);
        int piece = 4096, remaining = 0;
        ulong next = 0;
        while (scan.MoveNext())
        {
            // A main tree keeps only encoded rows. A page batch holds the converted
            // arrays until apply, where one encoded record at a time occupies memory.
            using var memory = new SqlDmlMemory(statement.Metrics, _definitions.StatementMemoryBudget);
            const int limit = IndexBuildLoop.ChunkSize;
            if (clustered is null) { memory.Reserve(24L + limit * 16L); }
            var batch = clustered is null ? new (object?[] Values, TransactionSequence Writer)[limit] : null;
            long largeBytes = 0;
            int count = 0;
            do
            {
                token.ThrowIfCancellationRequested();
                var version = scan.Current;
                var values = transform is null ? version.Values : transform(version.Values);
                if (clustered is null)
                {
                    memory.Retain(values);
                    batch![count] = (values, version.Writer);
                }
                else
                {
                    // Numbers ascend in the order of the source, so equal keys arrive in the order of the
                    // tree. Reserve them before apply. Discard the unused suffix, even on cancellation.
                    if (remaining == 0)
                    {
                        next = _catalog.TakeRowNumbers(piece, token);
                        remaining = piece;
                        piece = Math.Min(piece * 2, 1 << 20);
                    }
                    remaining--;
                    var key = ClusteringKey(replacement, layout!, values);
                    byte[] image = SqlRowCodec.Encode(replacement, values, version.Writer, layout, key);
                    long rowBytes = SqlHashJoinTable.RowBytes(values);
                    if (!ReferenceEquals(values, version.Values)) { rowBytes += 24L + 8L * version.Values.Length; }
                    await clustered.AddAsync(image, next++, version.Writer, rowBytes).ConfigureAwait(false);
                }
                count++;
                largeBytes += LargeValueBytes(version.Values);
            } while (count < limit && largeBytes <= LargeBatchBytes && scan.MoveNext());

            if (batch is not null)
            {
                await statement.Coordinator.ApplyStatementAsync(statement.Transaction, bracket =>
                {
                    for (int i = 0; i < count; i++)
                    {
                        token.ThrowIfCancellationRequested();
                        var row = batch[i];
                        byte[] record = SqlRowCodec.Encode(replacement, row.Values, row.Writer);
                        long bytes = (24L + record.Length + 7) & ~7L;
                        memory.Reserve(bytes);
                        SqlRowVersions.Insert(_storage, replacement, bracket, record);
                        memory.Release(bytes);
                    }
                    return new ValueTask<bool>(true);
                }, durable: false, token).ConfigureAwait(false);
                _storage.ConfirmPendingCommits();
            }
            processed += count;
            progress(processed);
            RewriteStage?.Invoke("Copied", processed);
        }
        if (clustered is not null) { await clustered.FinishAsync().ConfigureAwait(false); }
        return processed;
    }

    // Read the compact layout once per secondary. The copy and each build give their
    // workspace back before the next one starts. Only the copy reports row progress.
    private async Task BuildReplacementIndexesAsync(SqlCatalogTable replacement,
        SqlCatalogIndex[] descriptions, SqlStatementContext statement, CancellationToken token)
    {
        var indexes = descriptions.Where(description => description.Posting is null).Select(description =>
        {
            _indexManager.TryGetIndex(description.TableObjectId, description.Name, out var index);
            if (description.Predicate is not null) { _definitions.GetIndexPredicate(replacement, description, token); }
            return (Metadata: description, Index: index,
                Ordinals: description.ColumnNames.Select(name => FindColumnOrdinal(replacement, name)).ToArray());
        }).ToArray();
        foreach (var index in indexes)
        {
            if (index.Metadata.IsClustered) { continue; }
            await InsertIndexEntriesAsync(replacement, index.Ordinals, index.Index, statement, null,
                index.Metadata, token).ConfigureAwait(false);
        }
        foreach (var description in descriptions)
        {
            if (description.Posting is null) { continue; }
            if (!_indexManager.TryGetPosting(replacement.ObjectId, description.Name, out var posting))
            { throw new SqlExecutionException(SqlExecutionException.InternalErrorCode, ErrorMessages.PostingIndexUnavailable); }
            var ordinals = description.ColumnNames.Select(name => FindColumnOrdinal(replacement, name)).ToArray();
            await BuildPostingsAsync(replacement, description, posting, ordinals, statement, token, report: false).ConfigureAwait(false);
        }
        foreach (var index in indexes)
        {
            await ValidateBuiltUniqueIndexAsync(replacement, index.Index, statement, token, index.Ordinals,
                index.Metadata.Predicate is not null).ConfigureAwait(false);
        }
    }
}
