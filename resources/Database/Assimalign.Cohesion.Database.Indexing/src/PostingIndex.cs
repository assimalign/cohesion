using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Indexing.Internal;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Indexing;

/// <summary>
/// A physical term dictionary over compressed, independently versioned postings.
/// The model supplies one complete sorted set of terms per document update.
/// An initial bulk build accepts document lengths and a term-ordered posting stream.
/// </summary>
[DebuggerDisplay("{Name,nq}")]
[DebuggerTypeProxy(typeof(DebugView))]
public sealed partial class PostingIndex
{
    /// <summary>
    /// The maximum encoded term size in bytes.
    /// </summary>
    public const int MaxTermLength = BTreeIndex.MaxKeyLength;
    /// <summary>
    /// The maximum caller payload in bytes, including room for 256 packed positions and weights.
    /// </summary>
    public const int MaxPayloadLength = 520;
    /// <summary>
    /// The maximum number of distinct lexemes in a 1,048,575-byte text vector.
    /// A stripped vector reaches this count with 127 one-byte spellings,
    /// 18,049 two-byte spellings and 337,450 three-byte spellings.
    /// </summary>
    public const int MaxTerms = 355_626;
    /// <summary>
    /// Gets the supported posting format.
    /// </summary>
    public static int FormatVersion => PostingTree.Version;

    private readonly BTreeIndexManagerOptions _options;
    private readonly BTreeIndex _dictionary;
    private readonly PostingTree _tree;
    private readonly PostingQueryGuard _queryGuard;
    private Storage.Storage Storage => _options.Storage;
    internal StoragePageLatch Latch => _dictionary.Latch;
    internal PostingIndexRegistration Registration { get; }
    internal Action? PageVisitedForTest
    {
        get => _tree.PageVisited;
        set => _tree.PageVisited = value;
    }
    internal Action<int>? BranchSearchedForTest
    {
        set => _tree.BranchSearchedForTest = value;
    }
    internal Action<long, int, int, int>? BatchDecodedForTest
    {
        set => _tree.BatchDecodedForTest = value;
    }
    internal bool SkipPostingPageLatchForTest
    {
        get => _tree.SkipPostingPageLatchForTest;
        set => _tree.SkipPostingPageLatchForTest = value;
    }

    /// <summary>
    /// Gets the model catalog name.
    /// </summary>
    public string Name => Registration.Name;

    internal PostingUndoBinding UndoBinding { get; }

    internal PostingIndex(BTreeIndexManagerOptions options, PostingIndexRegistration registration, long dictionaryRoot)
    {
        _options = options;
        UndoBinding = new PostingUndoBinding(this);
        Registration = registration;
        var latch = BTreeLatches.Get(Storage, registration.RootPageId);
        _queryGuard = PostingQueryGuard.For(latch);
        _dictionary = new BTreeIndex(Storage, options.TransactionSource, null, registration.OwnerId,
            new IndexDefinition(registration.Name), dictionaryRoot, structureLatch: latch);
        _tree = new PostingTree(Storage, latch, registration.OwnerId, registration.Name);
    }

    internal static PostingIndex Create(BTreeIndexManagerOptions options, StorageTransaction bracket, ulong owner, string name)
    {
        var storage = options.Storage;
        // The root identity determines the latch. Enlist the initial allocation before publication.
        long root;
        using (var allocated = storage.AllocatePageForWrite(bracket, PageType.Index, owner)) { root = (long)allocated.Id; }
        var latch = BTreeLatches.Get(storage, root);
        latch.EnterWrite();
        try
        {
            using var dictionary = storage.AllocatePageForWrite(bracket, PageType.Index, latch, owner);
            BTreeNode.Initialize(dictionary.Page.AsBodySpan(), BTreeNode.LeafKind);
            dictionary.MarkDirty();
            using var metadata = storage.OpenPageForWrite(bracket, (PageId)root, latch);
            var body = metadata.Page.AsBodySpan();
            body.Clear();
            "POST"u8.CopyTo(body);
            body[4] = (byte)FormatVersion;
            BinaryPrimitives.WriteInt64LittleEndian(body[8..], (long)dictionary.Id);
            metadata.MarkDirty();
            return new PostingIndex(options, new PostingIndexRegistration(owner, name, root), (long)dictionary.Id)
            {
                _bulkBuildAvailable = true
            };
        }
        finally { latch.ExitWrite(); }
    }

    internal static long ReadDictionaryRoot(Storage.Storage storage, PostingIndexRegistration registration)
    {
        var latch = BTreeLatches.Get(storage, registration.RootPageId);
        latch.EnterRead();
        try
        {
            using var page = storage.PageManager.GetPage((PageId)registration.RootPageId);
            var body = page.Page.AsBodySpan();
            int version = page.Page.Type == PageType.Index && page.Page.OwnerId == registration.OwnerId &&
                body[..4].SequenceEqual("POST"u8) ? body[4] : 0;
            if (version == FormatVersion)
            {
                long id = BinaryPrimitives.ReadInt64LittleEndian(body[8..]);
                if (id > 0 && id != registration.RootPageId)
                {
                    using var dictionary = storage.PageManager.GetPage((PageId)id);
                    if (dictionary.Page.Type == PageType.Index && dictionary.Page.OwnerId == registration.OwnerId &&
                        BTreeNode.IsCurrentFormat(dictionary.Page.AsBodySpan())) { return id; }
                }
                version = 0;
            }
            IndexEventSource.Log.IndexFormatRefused(storage,
                new BTreeIndexRegistration(registration.OwnerId, new IndexDefinition(registration.Name, IndexKind.Posting), registration.RootPageId), version);
            throw new IndexFormatException(registration.Name, registration.OwnerId, registration.RootPageId, version, FormatVersion);
        }
        finally { latch.ExitRead(); }
    }

    /// <summary>
    /// Inserts a document version and all its terms in its paired physical statement bracket.
    /// </summary>
    /// <param name="transaction">The logical writer.</param>
    /// <param name="entryReference">The opaque document reference.</param>
    /// <param name="documentLength">Document length supplied by the analyzer.</param>
    /// <param name="terms">All distinct terms in ascending byte order.</param>
    /// <param name="cancellationToken">Cancels between terms. Roll back the bracket on any failure.</param>
    /// <returns>The receipt for logical statement undo after physical commit.</returns>
    /// <exception cref="IndexException">A term, payload or document is outside its limit, or a live version conflicts.</exception>
    public ValueTask<PostingUndo> InsertAsync(TransactionContext transaction, ulong entryReference, int documentLength,
        IReadOnlyList<PostingTerm> terms, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(transaction);
        return InsertAsync(_options.TransactionSource(transaction), transaction.Snapshot, entryReference, documentLength, terms, cancellationToken);
    }

    /// <summary>
    /// Inserts a whole document in an explicitly supplied physical bracket.
    /// </summary>
    /// <param name="bracket">The caller's physical bracket.</param>
    /// <param name="snapshot">The pinned statement snapshot whose owner is the logical writer.</param>
    /// <param name="entryReference">The opaque document reference.</param>
    /// <param name="documentLength">The document's nonnegative length.</param>
    /// <param name="terms">All distinct terms in ascending byte order.</param>
    /// <param name="cancellationToken">Cancels between terms.</param>
    /// <returns>The logical undo receipt.</returns>
    /// <exception cref="IndexException">The input exceeds a limit or conflicts with an incumbent version.</exception>
    public ValueTask<PostingUndo> InsertAsync(StorageTransaction bracket, TransactionSnapshot snapshot, ulong entryReference,
        int documentLength, IReadOnlyList<PostingTerm> terms, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(documentLength);
        return new(ChangeDocument(bracket, snapshot, entryReference, terms, documentLength, cancellationToken));
    }

    /// <summary>
    /// Tombstones a document version and its postings in the paired statement bracket.
    /// </summary>
    /// <param name="transaction">The logical deleter.</param>
    /// <param name="entryReference">The document reference.</param>
    /// <param name="terms">The complete sorted term set extracted from the old document. Payload bytes are ignored.</param>
    /// <param name="cancellationToken">Cancels between terms.</param>
    /// <returns>The receipt to restore this deletion on logical rollback.</returns>
    /// <exception cref="IndexException">The supplied version is absent or conflicts with the snapshot.</exception>
    public ValueTask<PostingUndo> DeleteAsync(TransactionContext transaction, ulong entryReference,
        IReadOnlyList<PostingTerm> terms, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(transaction);
        return DeleteAsync(_options.TransactionSource(transaction), transaction.Snapshot, entryReference, terms, cancellationToken);
    }

    /// <summary>
    /// Tombstones one document in the supplied physical bracket.
    /// </summary>
    /// <param name="bracket">The caller's physical bracket.</param>
    /// <param name="snapshot">The pinned statement snapshot whose owner is the deleter.</param>
    /// <param name="entryReference">The opaque document reference.</param>
    /// <param name="terms">The complete sorted term set of the old document.</param>
    /// <param name="cancellationToken">Cancels between terms.</param>
    /// <returns>The logical undo receipt.</returns>
    /// <exception cref="IndexException">The supplied version is absent or conflicts with the snapshot.</exception>
    public ValueTask<PostingUndo> DeleteAsync(StorageTransaction bracket, TransactionSnapshot snapshot, ulong entryReference,
        IReadOnlyList<PostingTerm> terms, CancellationToken cancellationToken = default)
        => new(ChangeDocument(bracket, snapshot, entryReference, terms, null, cancellationToken));

    private PostingUndo ChangeDocument(StorageTransaction bracket, TransactionSnapshot snapshot, ulong reference,
        IReadOnlyList<PostingTerm> terms, int? length, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(bracket);
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(terms);
        ArgumentOutOfRangeException.ThrowIfZero(snapshot.Owner.Value);
        token.ThrowIfCancellationRequested();
        if (terms.Count > MaxTerms) { throw new IndexException(ErrorMessages.PostingTermLimit); }
        for (int i = 0; i < terms.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            ValidateTerm(terms[i].Term);
            if (i != 0 && terms[i - 1].Term.CompareTo(terms[i].Term) >= 0)
            { throw new IndexException(ErrorMessages.PostingTermOrder); }
            if (length.HasValue && terms[i].Payload.Length > MaxPayloadLength)
            { throw new IndexException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.PayloadTooLarge, terms[i].Payload.Length, MaxPayloadLength)); }
        }

        // Slot zero is the private document marker. Validate the entire public
        // term set before the metadata page or any user term can change.
        var undo = new PostingUndo.Entry[terms.Count + 1];
        long documents = 0;
        Span<byte> document = stackalloc byte[sizeof(int)];
        BinaryPrimitives.WriteInt32LittleEndian(document, length.GetValueOrDefault());
        for (int i = 0; i < undo.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            var term = i == 0 ? default : terms[i - 1];
            bool editing = false;
            Latch.EnterWrite();
            try
            {
                token.ThrowIfCancellationRequested();
                if (i == 0) { ClaimMetadata(bracket); }
                var state = _dictionary.ReadDictionaryValue(term.Term, bracket);
                bool found = _tree.TryGetLatest(state, reference, out var latest);
                ulong writer = snapshot.Owner.Value;
                ulong order;
                ulong deleteOrder = _tree.UndoFloor(state);
                byte[] next;
                if (length.HasValue)
                {
                    if (found && (latest.Deleter == 0 || !snapshot.IsVisible(new(latest.Deleter))))
                    { throw new IndexException(ErrorMessages.PostingConflict); }
                    order = found ? Math.Max(deleteOrder, checked(latest.Order + 1)) : deleteOrder;
                    editing = true;
                    next = _tree.Insert(bracket, state, reference, order, writer, i == 0 ? document : term.Payload.Span);
                    if (i == 0) { AdjustCounters(bracket, 1, length.Value); }
                }
                else
                {
                    if (!found || latest.Deleter != 0 || (latest.Writer != 0 && !snapshot.IsVisible(new(latest.Writer))))
                    { throw new IndexException(ErrorMessages.PostingConflict); }
                    order = latest.Order;
                    writer = latest.Writer;
                    editing = true;
                    next = _tree.SetDeleter(bracket, state, reference, order, writer, 0, snapshot.Owner.Value, deleteOrder, out _);
                    if (i == 0) { documents = ReadDocumentCount(); }
                }
                _dictionary.WriteDictionaryValue(bracket, term.Term, state, next);
                undo[i] = new PostingUndo.Entry(new IndexKey(term.Term.Encoded.ToArray()), order, writer, deleteOrder);
            }
            catch
            {
                if (editing) { _queryGuard.MarkFailed(bracket); }
                throw;
            }
            finally { Latch.ExitWrite(); }
        }
        if (!length.HasValue) { _options.PruneQueue?.AddDead(Registration.OwnerId, Name, snapshot.Owner.Value, documents); }
        return new PostingUndo(this, reference, snapshot.Owner.Value, length.HasValue, length.GetValueOrDefault(), undo);
    }

    /// <summary>
    /// Reverses exactly the identities in a committed statement receipt. The caller keeps
    /// writer ownership while undoing receipts in reverse order in a fresh physical bracket.
    /// </summary>
    /// <param name="bracket">The caller's undo bracket.</param>
    /// <param name="undo">The receipt returned by the completed operation.</param>
    /// <param name="cancellationToken">Cancels between entries.</param>
    /// <returns>A completed task.</returns>
    /// <exception cref="IndexException">The receipt belongs to a different physical structure.</exception>
    public ValueTask UndoAsync(StorageTransaction bracket, PostingUndo undo, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(bracket);
        ArgumentNullException.ThrowIfNull(undo);
        if (!ReferenceEquals(undo.Latch, Latch)) { throw new IndexException(ErrorMessages.PostingUndoMismatch); }
        for (int i = undo.Entries.Length - 1; i >= 0; i--)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var entry = undo.Entries[i];
            bool editing = false;
            Latch.EnterWrite();
            try
            {
                if (i == undo.Entries.Length - 1) { ClaimMetadata(bracket); }
                var state = _dictionary.ReadDictionaryValue(entry.Term, bracket);
                bool changed;
                editing = true;
                var next = undo.Inserted
                    ? _tree.Erase(bracket, state, undo.Reference, entry.Order, entry.Writer, out changed)
                    : _tree.SetDeleter(bracket, state, undo.Reference, entry.Order, entry.Writer, undo.Sequence, 0, entry.DeleteOrder, out changed);
                if (changed)
                {
                    _dictionary.WriteDictionaryValue(bracket, entry.Term, state, next);
                    if (undo.Inserted && i == 0) { AdjustCounters(bracket, -1, -undo.DocumentLength); }
                }
            }
            catch
            {
                if (editing) { _queryGuard.MarkFailed(bracket); }
                throw;
            }
            finally { Latch.ExitWrite(); }
        }
        return default;
    }

    private static void ValidateTerm(IndexKey term)
    {
        if (term.Length is 0 or > MaxTermLength) { throw new IndexException(ErrorMessages.PostingTermInvalid); }
    }

    // Acquire the fail-fast writer lock before the first structural change. It
    // lasts through bracket resolution even when subsequent terms yield the latch.
    private void ClaimMetadata(StorageTransaction bracket)
    {
        using var metadata = Storage.OpenPageForWrite(bracket, (PageId)Registration.RootPageId, Latch);
        MetadataBody(metadata);
    }

    private Span<byte> MetadataBody(StoragePageHandle handle)
    {
        var body = handle.Page.AsBodySpan();
        int version = body[..4].SequenceEqual("POST"u8) ? body[4] : 0;
        if (handle.Page.Type != PageType.Index || handle.Page.OwnerId != Registration.OwnerId ||
            version != FormatVersion || BinaryPrimitives.ReadInt64LittleEndian(body[8..]) != _dictionary.RootPageId)
        {
            IndexEventSource.Log.IndexCorruptionDetected(Storage, Name, Registration.RootPageId, version);
            throw new IndexCorruptionException(Name, Registration.RootPageId, version, FormatVersion);
        }
        return body;
    }

    // Counts deleted documents until a prune removes them. The caller holds the write latch.
    private long ReadDocumentCount()
    {
        using var handle = Storage.PageManager.GetPage((PageId)Registration.RootPageId);
        return BinaryPrimitives.ReadInt64LittleEndian(MetadataBody(handle)[16..]);
    }

    private void AdjustCounters(StorageTransaction bracket, long entries, long length)
    {
        using var handle = Storage.OpenPageForWrite(bracket, (PageId)Registration.RootPageId, Latch);
        var body = MetadataBody(handle);
        BinaryPrimitives.WriteInt64LittleEndian(body[16..], checked(BinaryPrimitives.ReadInt64LittleEndian(body[16..]) + entries));
        BinaryPrimitives.WriteInt64LittleEndian(body[24..], checked(BinaryPrimitives.ReadInt64LittleEndian(body[24..]) + length));
        handle.MarkDirty();
    }

    private sealed class DebugView
    {
        private readonly PostingIndex _target;
        public DebugView(PostingIndex target) { _target = target; }
        public string Name => _target.Name;
    }
}
