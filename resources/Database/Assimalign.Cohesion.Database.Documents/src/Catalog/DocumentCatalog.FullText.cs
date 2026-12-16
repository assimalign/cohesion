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

namespace Assimalign.Cohesion.Database.Documents.Catalog;

public sealed partial class DocumentCatalog
{
    // The engine supplies the analyzer. Catalog only handles encoded postings.
    internal Func<ReadOnlyMemory<byte>, DocumentIndexMetadata, CancellationToken, Action<long>?, DocumentText>? AnalyzeText { get; set; }

    private static PostingIndexRegistration PostingRegistration(BTreeIndexRegistration registration)
        => new(registration.ObjectId, registration.Definition.Name, registration.RootPageId);

    internal PostingIndex ResolvePostings(DocumentIndexMetadata metadata)
        => _postings.TryGetIndex(metadata.ObjectId, metadata.Name, out var index)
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

    private DocumentText ReadText(DocumentCatalogEntry document, DocumentIndexMetadata metadata,
        CancellationToken token, Action<long>? reserve = null)
    {
        token.ThrowIfCancellationRequested();
        reserve?.Invoke(32L + document.Length);
        var reference = new DocumentContentReference(document.HeadLocation, document.Length, document.Checksum);
        try
        {
            var analyze = AnalyzeText ?? throw new DocumentCatalogException("CD06105", ErrorMessages.IndexDescriptorInvalid);
            return analyze(reserve is null ? _storage.ReadContent(reference) : _storage.ReadContentForTraversal(reference),
                metadata, token, reserve);
        }
        catch (JsonException error)
        {
            throw new StorageCorruptionException(string.Format(CultureInfo.CurrentCulture,
                ErrorMessages.DocumentStorageReadContentFailure2, error.Message));
        }
    }

    private async ValueTask BuildFullTextAsync(DocumentIndexMetadata metadata, string[] names, IndexBuildBudget memory,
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

        // Charge the sorted inputs, including list growth, and the core's slabs,
        // copied input group and rightmost branches. Only one DOM is live at a time.
        memory.Charge(192 * 1024L + 16L * names.Length);
        var documents = new List<(ulong Reference, int Length)>(names.Length);
        var postings = new List<(IndexKey Term, ulong Reference, ReadOnlyMemory<byte> Payload)>();
        foreach (string name in names)
        {
            token.ThrowIfCancellationRequested();
            Found? visible;
            lock (_sync) { visible = FindDocumentVersion(metadata.CollectionId, name, context.Snapshot); }
            if (visible is not { } found) { continue; }
            using var extraction = memory.Reserve();
            var text = ReadText(found.Record.Document!.Value, metadata, token, extraction.Charge);
            ulong reference = DocumentStorage.PackLocation(found.Reference.PageId, found.Reference.SlotIndex);
            documents.Add((reference, text.Length));
            foreach (var term in text.Terms)
            {
                memory.Charge(192L + term.Term.Length + term.Payload.Length);
                postings.Add((term.Term, reference, term.Payload));
            }
        }
        documents.Sort(static (left, right) => left.Reference.CompareTo(right.Reference));
        postings.Sort(static (left, right) =>
        {
            int order = left.Term.CompareTo(right.Term);
            return order != 0 ? order : left.Reference.CompareTo(right.Reference);
        });
        var admission = TransactionCheckpointInterlock.ForStorage(_storage);
        using var build = index.BulkBuild(context.Snapshot, documents, postings, token).GetEnumerator();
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
        var location = await ApplyIndexBuildAsync(context, bracket =>
        {
            _storage.UpdateEntry(bracket, receipt.PageId, receipt.SlotIndex, RegistrationBytes(owner, root, metadata.Name, 2));
            var inserted = _storage.InsertEntry(bracket, definition);
            _coordinator.VersionStore.RecordCreated(context.Sequence, inserted.PageId, inserted.SlotIndex);
            return ValueTask.FromResult(inserted);
        }, token).ConfigureAwait(false);
        OpenIndexes();
        lock (_sync)
        {
            Add(new CatalogRecord(null, null, metadata), new Reference(location.PageId, location.SlotIndex, context.Sequence));
        }
        AfterIndexRetirementMutation?.Invoke("build-published");
    }
}
