using System;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Indexing;
using Assimalign.Cohesion.Database.Indexing.Internal;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Documents.Internal;

internal sealed partial class DocumentCatalog
{
    // The engine supplies the analyzer. Catalog only handles encoded postings.
    internal Func<JsonElement, DocumentIndexMetadata, CancellationToken, Action<long>?, DocumentText>? AnalyzeText { get; set; }

    // Null keeps the input of a full-text index build in memory.
    internal StorageTempSpace? TempSpace { get; set; }

    private static PostingIndexRegistration PostingRegistration(BTreeIndexRegistration registration)
        => new(registration.ObjectId, registration.Definition.Name, registration.RootPageId);

    internal PostingIndex ResolvePostings(DocumentIndexMetadata metadata)
        => PostingIndexes.TryGetIndex(metadata.ObjectId, metadata.Name, out var index)
            ? index : throw new DocumentCatalogException("CD06105", ErrorMessages.PhysicalRegistrationInvalid);

    internal DocumentCatalogEntry? PostingDocument(Guid collection, ulong reference, TransactionSnapshot snapshot)
    {
        var (page, slot) = DocumentStorage.UnpackLocation(reference);
        if (!_storage.TryReadRecord(page, slot, 0, out var bytes)) { return null; }
        var (writer, deleter) = RecordVersionStamp.ReadStamps(bytes.Span);
        if (!snapshot.IsVisible(writer) || deleter != TransactionSequence.None && snapshot.IsVisible(deleter)) { return null; }
        var document = DocumentCatalogCodec.Decode(bytes.Span, page, slot).Document;
        return document?.CollectionId == collection ? document : null;
    }

    // The terms of a document that an index build reads.
    private DocumentText TextFor(DocumentCatalogEntry document, DocumentIndexMetadata metadata, CancellationToken token, Action<long> reserve)
    {
        using var image = OpenImage(document);
        return ReadText(image, metadata, reserve, reserve, token);
    }

    // The terms of an image. The first reservation pays for the image, the second one for what the
    // analysis needs.
    private DocumentText ReadText(DocumentImage image, DocumentIndexMetadata metadata, Action<long>? reserveImage,
        Action<long>? reserve, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        try
        {
            var analyze = AnalyzeText ?? throw new DocumentCatalogException("CD06105", ErrorMessages.IndexDescriptorInvalid);
            return analyze(image.Read(reserveImage, token), metadata, token, reserve);
        }
        catch (JsonException error)
        {
            throw DocumentStorage.InvalidContent(error.Message);
        }
    }

    private async ValueTask BuildFullTextAsync(DocumentIndexMetadata metadata, IndexBuildBudget memory,
        byte[] definition, TransactionContext context, CancellationToken token)
    {
        // Keep unfinished pages outside the live maintenance directory. The negative
        // registration commits with the new root and covers every detached page.
        ulong owner = metadata.ObjectId;
        var manager = PostingIndexManager.Create(BTreeIndexManager.Create(new BTreeIndexManagerOptions
        { Storage = _storage, TransactionSource = ResolveStatementBracket }));
        var (index, root, receipt) = await ApplyIndexBuildAsync(context, async bracket =>
        {
            var created = await manager.CreateIndexAsync(context, owner, metadata.Name, token).ConfigureAwait(false);
            long root = manager.ExportRegistrations().Single().RootPageId;
            BeforeIndexRegistrationInsert?.Invoke();
            var location = _storage.InsertIndexRegistration(bracket, RegistrationBytes(owner, -root, metadata.Name, 2));
            return (created, root, location);
        }, token).ConfigureAwait(false);
        lock (_indexRegistrySync) { _registrations[owner] = (receipt.PageId, receipt.SlotIndex, -root); }
        AfterIndexRetirementMutation?.Invoke("build-root");

        // The core keeps its slabs, one copied input group and the rightmost branches.
        memory.Charge(192 * 1024L);
        using var input = new DocumentPostingBuildInput(memory, TempSpace, token);
        foreach (var (document, version) in EnumerateDocuments(metadata.CollectionId, context.Snapshot, cancellationToken: token))
        {
            // Only one DOM is live at a time.
            using var extraction = memory.Reserve();
            DocumentText text;
            try { text = TextFor(document, metadata, token, extraction.Charge); }
            catch (DocumentCatalogException refusal) when (refusal.Code == "CD05018")
            {
                // The entries so far may hold the memory that a large document needs.
                extraction.Dispose();
                if (!input.TrySpill()) { throw; }
                text = TextFor(document, metadata, token, extraction.Charge);
            }
            input.AddDocument(version.Location, text.Length);
            foreach (var term in text.Terms) { input.AddPosting(term, version.Location); }
        }
        input.Complete();
        var admission = TransactionCheckpointInterlock.ForStorage(_storage);
        using var build = index.BulkBuild(context.Snapshot, input.Documents(), input.Postings(), input.TryReserve, token).GetEnumerator();
        while (true)
        {
            AfterIndexRetirementMutation?.Invoke("build-chunk-start");
            using (admission.Enter("PostingBuild", (long)owner, token))
            {
                if (!build.MoveNext()) { break; }
            }
            IndexBuildPostingsBuffered?.Invoke(build.Current);
            AfterIndexRetirementMutation?.Invoke("build-chunk");
        }
        AfterIndexRetirementMutation?.Invoke("build-installed");
        await ApplyIndexBuildAsync(context, bracket =>
        {
            _storage.UpdateEntry(bracket, receipt.PageId, receipt.SlotIndex, RegistrationBytes(owner, root, metadata.Name, 2));
            var inserted = _storage.InsertEntry(bracket, definition);
            _coordinator.VersionStore.RecordCreated(context.Sequence, inserted.PageId, inserted.SlotIndex);
            return ValueTask.FromResult(inserted);
        }, token, location =>
        {
            Publish(new CatalogRecord(null, null, metadata), location, context.Sequence);
            ForgetIndexes();
        }).ConfigureAwait(false);
        AfterIndexRetirementMutation?.Invoke("build-published");
    }
}
