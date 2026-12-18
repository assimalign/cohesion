using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Documents.Internal;
using Assimalign.Cohesion.Database.Documents.Storage;
using Assimalign.Cohesion.Database.Indexing;
using Assimalign.Cohesion.Database.Indexing.Internal;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Transactions;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Documents.Catalog;

public sealed partial class DocumentCatalog
{
    // A null change means no document. An existing document contributes
    // either a graph element or a reference under this single B-tree key.
    private static readonly object _nullDistance = new();
    private static readonly IndexKey _nullKey = new(new byte[] { 1 });

    private static HnswIndexRegistration GraphRegistration(BTreeIndexRegistration registration)
        => new(registration.ObjectId, registration.Definition.Name, registration.RootPageId);

    internal HnswIndex ResolveGraph(DocumentIndexMetadata metadata)
        => _graphs.TryGetIndex(metadata.ObjectId, metadata.Name, out var index)
            ? index : throw new DocumentCatalogException("CD06105", ErrorMessages.PhysicalRegistrationInvalid);

    internal BTreeIndex ResolveNulls(DocumentIndexMetadata metadata)
        => _indexes.TryGetIndex(metadata.NullOwner, metadata.Name, out var index)
            ? index : throw new DocumentCatalogException("CD06105", ErrorMessages.PhysicalRegistrationInvalid);

    // m=16, efConstruction=64. One live beam and visited table (67,584
    // bytes at layer zero), 34 rows of floats, ranks, links, page handles
    // and headers. Forward and reciprocal selection reuse the same rows.
    private static long VectorWorkspace(int dimension) => 96 * 1024L + 34 * sizeof(float) * dimension;

    private object ReadVector(DocumentCatalogEntry document, DocumentIndexMetadata index,
        IndexBuildBudget memory, CancellationToken token)
    {
        using var extraction = memory.Reserve();
        extraction.Charge(256L + document.Length + 8L * index.Dimension);
        var reference = new DocumentContentReference(document.HeadLocation, document.Length, document.Checksum);
        try
        {
            var content = _storage.ReadContentForTraversal(reference);
            DocumentIndexKeys.ReserveDom(content, index.Path.Length, token, extraction.Charge);
            using var json = JsonDocument.Parse(content, new JsonDocumentOptions { MaxDepth = 128 });
            var value = DocumentIndexKeys.NavigateStored(json.RootElement, DocumentIndexKeys.ParsePath(index.Path));
            return DocumentVectorValue.Read(value, index.Similarity, token, index.Dimension) ?? _nullDistance;
        }
        catch (JsonException error)
        {
            throw new StorageCorruptionException(string.Format(CultureInfo.CurrentCulture,
                ErrorMessages.DocumentStorageReadContentFailure2, error.Message));
        }
    }

    private IndexChange PrepareVectorChange(DocumentIndexMetadata metadata, Found? previous, DocumentCatalogEntry? document,
        IndexBuildBudget memory, CancellationToken token)
    {
        // Reserve retained inputs and receipts across all indexes before
        // extracting either version. Only one insertion runs at a time.
        memory.Charge(1024L + metadata.Dimension * 8L);
        return new IndexChange(metadata,
            previous?.Record.Document is { } before ? ReadVector(before, metadata, memory, token) : null,
            document is { } after ? ReadVector(after, metadata, memory, token) : null,
            previous is { } prior ? DocumentStorage.PackLocation(prior.Reference.PageId, prior.Reference.SlotIndex) : 0, false);
    }

    private async ValueTask ApplyVectorChangeAsync(DocumentIndexMetadata metadata, object value, ulong reference, bool insert,
        TransactionContext context, CancellationToken token)
    {
        var ledger = _coordinator.VersionStore;
        if (value is DatabaseVector vector)
        {
            var graph = ResolveGraph(metadata);
            var undo = insert
                ? await graph.InsertAsync(context, reference, vector, token).ConfigureAwait(false)
                : await graph.DeleteAsync(context, reference, token).ConfigureAwait(false);
            undo.Record(ledger);
            return;
        }

        var nulls = ResolveNulls(metadata);
        var binding = new IndexUndo(this, metadata);
        if (insert)
        {
            await nulls.InsertAsync(context, _nullKey, reference, token).ConfigureAwait(false);
            ledger.RecordIndexEntryCreated(context.Sequence, binding, _nullKey.Encoded, reference);
        }
        else
        {
            await nulls.DeleteAsync(context, _nullKey, reference, token).ConfigureAwait(false);
            ledger.RecordIndexEntryTombstoned(context.Sequence, binding, _nullKey.Encoded, reference);
        }
    }

    private async ValueTask BuildVectorAsync(DocumentIndexMetadata metadata, string[] names, IndexBuildBudget memory,
        byte[] definition, TransactionContext context, CancellationToken token)
    {
        // Neither structure enters live maintenance until both roots and
        // the definition can be published in one durable bracket.
        memory.Charge(VectorWorkspace(metadata.Dimension) + 16 * 1024L);
        var trees = BTreeIndexManager.Create(new BTreeIndexManagerOptions
        { Storage = _storage, TransactionSource = ResolveStatementBracket });
        var graphs = HnswIndexManager.Create(trees);
        ulong owner = metadata.ObjectId, nullOwner = metadata.NullOwner;
        var (graph, nulls, graphRoot, treeRoot, graphReceipt, treeReceipt) = await ApplyIndexBuildAsync(context, async bracket =>
        {
            var graph = await graphs.CreateIndexAsync(context, owner, metadata.Name, metadata.Dimension,
                DocumentVectorValue.Metric(metadata.Similarity), cancellationToken: token).ConfigureAwait(false);
            var tree = await trees.CreateIndexAsync(context, nullOwner, new IndexDefinition(metadata.Name), token).ConfigureAwait(false);
            long root = graphs.ExportRegistrations().Single().RootPageId;
            long companion = trees.ExportRegistrations().Single().RootPageId;
            BeforeIndexRegistrationInsert?.Invoke();
            var first = _storage.InsertIndexRegistration(bracket, RegistrationBytes(owner, -root, metadata.Name, 3));
            var second = _storage.InsertIndexRegistration(bracket, RegistrationBytes(nullOwner, -companion, metadata.Name, 0));
            return (graph, tree, root, companion, first, second);
        }, token).ConfigureAwait(false);
        lock (_indexRegistrySync)
        {
            _registrations[owner] = (graphReceipt.PageId, graphReceipt.SlotIndex, -graphRoot);
            _registrations[nullOwner] = (treeReceipt.PageId, treeReceipt.SlotIndex, -treeRoot);
        }
        AfterIndexRetirementMutation?.Invoke("build-root");

        IEnumerable<(ulong Reference, object Value)> Entries()
        {
            foreach (string name in names)
            {
                token.ThrowIfCancellationRequested();
                using var source = memory.Reserve();
                source.Charge(256L + 2L * name.Length);
                Found? visible;
                lock (_sync) { visible = FindDocumentVersion(metadata.CollectionId, name, context.Snapshot); }
                if (visible is not { } found) { continue; }
                yield return (DocumentStorage.PackLocation(found.Reference.PageId, found.Reference.SlotIndex),
                    ReadVector(found.Record.Document!.Value, metadata, memory, token));
            }
        }

        // Account for both chunk arrays during the last resize and all
        // 64 vector copies. The builder never retains the whole corpus.
        memory.Charge(128L + IndexBuildLoop.ChunkSize * (96L + 4L * metadata.Dimension));
        await IndexBuildLoop.RunAsync(Entries(), async (chunk, cancellation) =>
        {
            IndexBuildPostingsBuffered?.Invoke(chunk.Length);
            AfterIndexRetirementMutation?.Invoke("build-chunk-start");
            await ApplyIndexBuildAsync(context, async bracket =>
            {
                foreach (var entry in chunk)
                {
                    if (entry.Value is DatabaseVector vector)
                    { await graph.InsertAsync(bracket, context.Snapshot, entry.Reference, vector, cancellation).ConfigureAwait(false); }
                    else
                    { await nulls.InsertVersionAsync(bracket, _nullKey, entry.Reference, context.Sequence, TransactionSequence.None, cancellation).ConfigureAwait(false); }
                }
                return true;
            }, cancellation).ConfigureAwait(false);
            AfterIndexRetirementMutation?.Invoke("build-chunk");
        }, async cancellation =>
        {
            var location = await ApplyIndexBuildAsync(context, bracket =>
            {
                _storage.UpdateEntry(bracket, graphReceipt.PageId, graphReceipt.SlotIndex, RegistrationBytes(owner, graphRoot, metadata.Name, 3));
                _storage.UpdateEntry(bracket, treeReceipt.PageId, treeReceipt.SlotIndex, RegistrationBytes(nullOwner, treeRoot, metadata.Name, 0));
                var inserted = _storage.InsertEntry(bracket, definition);
                _coordinator.VersionStore.RecordCreated(context.Sequence, inserted.PageId, inserted.SlotIndex);
                return ValueTask.FromResult(inserted);
            }, cancellation).ConfigureAwait(false);
            OpenIndexes();
            lock (_sync)
            {
                Add(new CatalogRecord(null, null, metadata), new Reference(location.PageId, location.SlotIndex, context.Sequence));
            }
            AfterIndexRetirementMutation?.Invoke("build-published");
        }, token).ConfigureAwait(false);
    }
}
