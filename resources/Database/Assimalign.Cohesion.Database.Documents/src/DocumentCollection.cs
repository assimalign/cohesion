using System;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Documents.Internal;
using Assimalign.Cohesion.Database.Transactions;

using Assimalign.Cohesion.Database.Documents.Protocol;

namespace Assimalign.Cohesion.Database.Documents;

/// <summary>
/// A named collection of versioned documents.
/// </summary>
/// <remarks>
/// <para>
/// Operations take the session they execute in so document reads and writes share the session's
/// transaction and MVCC snapshot: each runs as one statement of that session. Optimistic
/// concurrency uses <see cref="DocumentVersion"/>: pass the expected version to make a write
/// conditional; a mismatch fails with a <see cref="DatabaseException"/>.
/// </para>
/// <para>
/// A collection is bound to the session that returned it
/// (<see cref="DocumentDatabaseSession.CreateCollectionAsync"/> and its siblings) and refuses any
/// other. Every collection comes from a session: the database has no collection operations of its
/// own (owner decision 32 of 2026-10-06), so no collection runs outside a session.
/// </para>
/// <para>
/// <b>Shape (concrete-types plan, phase 4, #1260).</b> A public sealed type with an internal
/// constructor, replacing the former <c>IDocumentCollection</c> interface and its internal
/// implementation; its operations take the typed <see cref="DocumentDatabaseSession"/>.
/// </para>
/// </remarks>
[global::System.Diagnostics.DebuggerDisplay("DocumentCollection {Name,nq}")]
[global::System.Diagnostics.DebuggerTypeProxy(typeof(global::Assimalign.Cohesion.Database.Documents.DocumentCollection.DebugView))]
public sealed class DocumentCollection
{
    private readonly DocumentDatabase _database;
    private readonly DocumentCollectionMetadata _collection;
    private readonly DocumentDatabaseSession _boundSession;

    /// <summary>
    /// Initializes a new instance of the <see cref="DocumentCollection"/> class.
    /// </summary>
    /// <param name="database">The document database that owns the collection.</param>
    /// <param name="collection">The catalog metadata of the collection.</param>
    /// <param name="boundSession">The session the collection is bound to.</param>
    internal DocumentCollection(DocumentDatabase database, DocumentCollectionMetadata collection, DocumentDatabaseSession boundSession)
    {
        _database = database;
        _collection = collection;
        _boundSession = boundSession;
    }

    /// <summary>
    /// Gets the name of the collection, unique within its database.
    /// </summary>
    public string Name => _collection.Name;

    /// <summary>
    /// Reads a document by identity.
    /// </summary>
    /// <param name="session">The session the read executes in.</param>
    /// <param name="id">The document identity.</param>
    /// <param name="cancellationToken">Cancellation token for the operation.</param>
    /// <returns>The document, or null when no visible document has the identity.</returns>
    /// <exception cref="ArgumentException"><paramref name="id"/> is empty or white space.</exception>
    /// <exception cref="ArgumentNullException"><paramref name="session"/> is null.</exception>
    /// <exception cref="ObjectDisposedException">The database has been disposed.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was canceled.</exception>
    /// <exception cref="DatabaseException">
    /// The session belongs to another database, or the collection is bound to another session; the
    /// session is closed, another statement holds it, or its transaction refuses statements
    /// (<c>CD04101</c>); or the collection is no longer available in the statement's snapshot.
    /// </exception>
    /// <exception cref="DatabaseOfflineException">The database is offline (<c>CD06102</c>, #1243).</exception>
    /// <exception cref="DatabaseTransactionCommitUnconfirmedException">An autocommit statement's commit record could not be confirmed durable.</exception>
    public ValueTask<Document?> GetAsync(DocumentDatabaseSession session, DocumentId id, CancellationToken cancellationToken = default)
    {
        ValidateId(id);
        return _database.RunAsync(ValidateSession(session), operation =>
        {
            EnsureCollection(operation.Context);
            var entry = _database.Catalog.FindDocument(_collection.Id, id.Value, operation.Context.Snapshot);
            return new ValueTask<Document?>(entry is null ? null : _database.ReadDocument(entry.Value));
        }, cancellationToken);
    }

    /// <summary>
    /// Writes a document, inserting or replacing by identity.
    /// </summary>
    /// <param name="session">The session the write executes in.</param>
    /// <param name="id">The document identity.</param>
    /// <param name="content">The document content as UTF-8 JSON.</param>
    /// <param name="expectedVersion">When set, the write succeeds only if the stored version matches.</param>
    /// <param name="cancellationToken">Cancellation token for the operation.</param>
    /// <returns>The stored document with its new version.</returns>
    /// <exception cref="ArgumentException"><paramref name="id"/> is empty or white space.</exception>
    /// <exception cref="ArgumentNullException"><paramref name="session"/> is null.</exception>
    /// <exception cref="ObjectDisposedException">The database has been disposed.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was canceled.</exception>
    /// <exception cref="DatabaseException">
    /// <paramref name="content"/> is outside the document format, including invalid Unicode in a
    /// string or property name (<c>CD02008</c>). Other causes include a mismatched
    /// <paramref name="expectedVersion"/>, a session belonging to another
    /// database, a collection bound to another session, a closed or busy session, a transaction
    /// refusing statements (<c>CD04101</c>), or a collection absent from the statement's snapshot.
    /// An index can reject a composite key over 1024 bytes (<c>CD02026</c>), a point outside its planar extent
    /// (<c>CD02032</c>) or maintenance beyond the statement memory budget (<c>CD05018</c>).
    /// </exception>
    /// <exception cref="DatabaseOfflineException">The database is offline (<c>CD06102</c>, #1243).</exception>
    /// <exception cref="DatabaseTransactionAbortedException">In a transaction at SNAPSHOT: the document, the collection or its indexes changed since its snapshot (retryable).</exception>
    /// <exception cref="DatabaseTransactionCommitUnconfirmedException">An autocommit statement's commit record could not be confirmed durable.</exception>
    /// <exception cref="DocumentConstraintViolationException">A UNIQUE index rejects a duplicate valued scalar key or a non-scalar component.</exception>
    public ValueTask<Document> PutAsync(DocumentDatabaseSession session, DocumentId id, ReadOnlyMemory<byte> content, DocumentVersion? expectedVersion = null, CancellationToken cancellationToken = default)
    {
        ValidateId(id);
        // Capture caller memory before any await; subsequent mutations cannot alter stored bytes.
        var bytes = content.ToArray();
        return _database.RunAsync(ValidateSession(session), operation =>
            WriteAsync(operation, id, bytes, expectedVersion, insertOnly: false, cancellationToken), cancellationToken);
    }

    // The caller already owns its session operation. All writes share the lock, conflict,
    // version, content and index-maintenance path without entering a second operation.
    // A statement has validated its content before its first write.
    internal async ValueTask<Document> WriteAsync(DocumentOperation operation, DocumentId id, byte[] bytes,
        DocumentVersion? expectedVersion, bool insertOnly, CancellationToken cancellationToken, ulong? reservedVersion = null,
        long remainingMemory = long.MaxValue, bool isValidated = false)
    {
        await operation.LockWriterAsync(cancellationToken).ConfigureAwait(false);
        var context = operation.Context;
        EnsureCollection(context, writing: true);
        var previous = _database.Catalog.FindDocument(_collection.Id, id.Value, context.Snapshot);
        EnsureCurrent(context, id, previous, expectedVersion);
        if (insertOnly && previous is not null) { throw new DocumentDuplicateKeyException(Name, id); }
        using var image = isValidated ? new DocumentImage(bytes) : Validate(bytes);
        var reference = await _database.DataStorage.WriteContentAsync(_database.Coordinator, context, image, cancellationToken).ConfigureAwait(false);
        if (previous is not null)
        {
            await _database.DataStorage.TombstoneContentAsync(_database.Coordinator, context, DocumentDatabase.Content(previous.Value), cancellationToken).ConfigureAwait(false);
        }
        // Use the durable kernel allocator: versions never repeat, even after delete/reinsert or restart.
        ulong version = reservedVersion ?? (ulong)_database.DataStorage.ReserveTransactionSequence();
        var entry = new DocumentCatalogEntry(_collection.Id, id.Value, version, reference.Head, reference.Length, reference.Checksum);
        if (await _database.Catalog.SaveDocumentAsync(entry, image, context, cancellationToken, remainingMemory).ConfigureAwait(false) is { } overtaken)
        {
            DatabaseTransactionAbortedException.ThrowDocumentConflict(Name, new DocumentId(overtaken));
        }
        return new Document(id, new DocumentVersion(version), bytes);

        static DocumentImage Validate(byte[] bytes)
        {
            try
            {
                return DocumentImage.Validate(bytes);
            }
            catch (JsonException error)
            {
                throw DatabaseException.InvalidDocumentContent(error);
            }
        }
    }

    /// <summary>
    /// Deletes a document by identity.
    /// </summary>
    /// <param name="session">The session the delete executes in.</param>
    /// <param name="id">The document identity.</param>
    /// <param name="expectedVersion">When set, the delete succeeds only if the stored version matches.</param>
    /// <param name="cancellationToken">Cancellation token for the operation.</param>
    /// <returns>True when a document was deleted; false when none was visible.</returns>
    /// <exception cref="ArgumentException"><paramref name="id"/> is empty or white space.</exception>
    /// <exception cref="ArgumentNullException"><paramref name="session"/> is null.</exception>
    /// <exception cref="ObjectDisposedException">The database has been disposed.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was canceled.</exception>
    /// <exception cref="DatabaseException">
    /// <paramref name="expectedVersion"/> is set and does not match; the session belongs to another
    /// database, or the collection is bound to another session; the session is closed, another
    /// statement holds it, or its transaction refuses statements (<c>CD04101</c>); or the
    /// collection is no longer available in the statement's snapshot.
    /// </exception>
    /// <exception cref="DatabaseOfflineException">The database is offline (<c>CD06102</c>, #1243).</exception>
    /// <exception cref="DatabaseTransactionAbortedException">In a transaction at SNAPSHOT: the document, the collection or its indexes changed since its snapshot (retryable).</exception>
    /// <exception cref="DatabaseTransactionCommitUnconfirmedException">An autocommit statement's commit record could not be confirmed durable.</exception>
    public ValueTask<bool> DeleteAsync(DocumentDatabaseSession session, DocumentId id, DocumentVersion? expectedVersion = null, CancellationToken cancellationToken = default)
    {
        ValidateId(id);
        return _database.RunAsync(ValidateSession(session), operation =>
            DeleteAsync(operation, id, expectedVersion, cancellationToken), cancellationToken);
    }

    // The caller owns the statement, as with WriteAsync. Content tombstones and index
    // removal use its one context, so failure undoes every document in statement DML.
    internal async ValueTask<bool> DeleteAsync(DocumentOperation operation, DocumentId id,
        DocumentVersion? expectedVersion, CancellationToken cancellationToken, long remainingMemory = long.MaxValue)
    {
        await operation.LockWriterAsync(cancellationToken).ConfigureAwait(false);
        var context = operation.Context;
        EnsureCollection(context, writing: true);
        var previous = _database.Catalog.FindDocument(_collection.Id, id.Value, context.Snapshot);
        EnsureCurrent(context, id, previous, expectedVersion);
        if (previous is null) { return false; }
        await _database.DataStorage.TombstoneContentAsync(_database.Coordinator, context, DocumentDatabase.Content(previous.Value), cancellationToken).ConfigureAwait(false);
        await _database.Catalog.DeleteDocumentAsync(_collection.Id, id.Value, context, cancellationToken, remainingMemory).ConfigureAwait(false);
        return true;
    }

    private DocumentDatabaseSession ValidateSession(DocumentDatabaseSession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        if (!ReferenceEquals(session.Database, _database) || !ReferenceEquals(_boundSession, session))
        {
            throw DatabaseException.CreateDocumentsFailure("CD07001", ErrorMessages.CollectionValidateSessionDatabase);
        }
        session.ThrowIfNotOpen();
        return session;
    }

    private static void ValidateId(DocumentId id) => ArgumentException.ThrowIfNullOrWhiteSpace(id.Value);

    private void EnsureCurrent(TransactionContext context, DocumentId id, DocumentCatalogEntry? previous, DocumentVersion? expectedVersion)
    {
        if (previous != _database.Catalog.FindDocument(_collection.Id, id.Value, _database.LatestSnapshot(context))) { DatabaseTransactionAbortedException.ThrowDocumentConflict(Name, id); }
        if (expectedVersion is not null && previous?.Version != expectedVersion.Value.Value)
        {
            throw DatabaseException.CreateDocumentsFailure("CD04103", string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.CollectionEnsureCurrentDatabase, id, expectedVersion));
        }
    }

    private void EnsureCollection(TransactionContext context, bool writing = false)
    {
        var current = _database.Catalog.FindCollection(Name, context.Snapshot);
        if (current?.Id != _collection.Id) { throw DatabaseException.CreateDocumentsFailure("CD09001", string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.CollectionEnsureCollectionDatabase, Name)); }
        if (!writing) { return; }
        if (current != _database.Catalog.FindCollection(Name, _database.LatestSnapshot(context))) { DatabaseTransactionAbortedException.ThrowCollectionChanged(Name); }
        if (!_database.Catalog.GetIndexes(_collection.Id, context.Snapshot).SequenceEqual(_database.Catalog.GetIndexes(_collection.Id, _database.LatestSnapshot(context))))
        {
            DatabaseTransactionAbortedException.ThrowIndexesChanged(Name);
        }
    }

    private sealed class DebugView
    {
        private readonly global::Assimalign.Cohesion.Database.Documents.DocumentCollection _target;

        public DebugView(global::Assimalign.Cohesion.Database.Documents.DocumentCollection value)
        {
            _target = value;
        }

        public string Name => _target.Name;
    }
}
