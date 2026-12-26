using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Internal;
using Assimalign.Cohesion.Database.Blob.Internal;
using Assimalign.Cohesion.Database.Transactions;

using Assimalign.Cohesion.Database.Blob.Protocol;

namespace Assimalign.Cohesion.Database.Blob;

/// <summary>
/// A blob-model database: named containers of streamed large objects with a transactional
/// metadata catalog.
/// </summary>
/// <remarks>
/// <para>
/// A database composes its blob storage, the transaction coordinator every session binds to, and
/// the catalog of containers and blob metadata (<see cref="BlobCatalog"/>). Every container and
/// blob operation takes a session (owner decision 32 of 2026-10-06): the container operations are
/// the session's (<see cref="BlobDatabaseSession.CreateContainerAsync"/> and its siblings), each an
/// operation of it, in its explicit transaction when one is open, and a container is bound to the
/// session that returned it. Until that decision the database had container operations of its
/// own, which ran in autocommit outside any session, as did the operations of a container they
/// returned, so one called through a session's <see cref="BlobDatabaseSession.Database"/> while
/// that session's transaction had written waited for the transaction's writer lock, which only
/// the caller could release.
/// </para>
/// <para>
/// <b>Shape (concrete-types plan, phase 4, #1260).</b> A public sealed leaf of
/// <see cref="DatabaseInstance"/> with an internal constructor, replacing the former
/// <c>IBlobDatabase</c> interface, its internal implementation and the session-bound view a
/// session returned as its database (option B, §6.6: <see cref="BlobDatabaseSession.Database"/>
/// is this unbound database, and disposing it closes the database for every session, never a
/// session itself; once the close ends the engine forgets it, and the engine's
/// <c>OpenDatabaseAsync</c> opens it again from its files, owner decision 33, #1289; until then
/// its workers skip it, so the engine stays <see cref="EngineState.Running"/>). The engine creates
/// and opens it. The base owns the name, the owning engine (re-exposed typed with <c>new</c>) and
/// the disposed flag.
/// </para>
/// </remarks>
[global::System.Diagnostics.DebuggerDisplay("BlobDatabase {Name,nq}")]
[global::System.Diagnostics.DebuggerTypeProxy(typeof(global::Assimalign.Cohesion.Database.Blob.BlobDatabase.DebugView))]
public sealed class BlobDatabase : DatabaseInstance
{
    private static readonly string _workerFailureRefusalFormat = ErrorMessages.WorkerFailureRefusal;
    private readonly BlobDatabaseEngine _engine;

    // Test seam at the snapshot cleanup boundary, including operations without a pin.
    internal Action? BeforeSnapshotPinRelease { get; set; }

    internal BlobDatabase(DatabaseName name, BlobDatabaseEngine engine, BlobStorage storage, bool recover)
        : base(name, engine)
    {
        _engine = engine;
        DataStorage = storage;
        Coordinator = new TransactionCoordinator(storage, storage.WriteAheadJournal, storage.Records, indexPruner: null,
            engine.TempSpace, engine.EngineOptions.UndoLedgerLimit, engine.EngineOptions.UndoMemoryLimit);

        // A wait for a writer's lock ends when the database goes offline (#1268 review):
        // an offline database undoes nothing, so the writer that holds the lock keeps it until the
        // reopen, and a writer queued behind it would otherwise wait that long.
        storage.OnOffline = Coordinator.AbandonLockWaits;
        if (storage.OfflineError is { } alreadyOffline)
        {
            Coordinator.AbandonLockWaits(alreadyOffline);
        }

        // A deferred undo is retried on its own backoff, from about 100 ms up to the
        // maintenance interval, and the purge worker wakes for it (#1226).
        Coordinator.DeferredUndoRetryLimit = engine.EngineOptions.MaintenanceInterval;
        Coordinator.DeferredUndoRetryDelay = engine.EngineOptions.DeferredUndoRetryDelay;
        Coordinator.OnUndoDeferred = engine.UndoDeferredSignal.Set;

        // The scrub below writes. A damaged principal record refuses the open before that.
        try { Principals = DatabasePrincipalStore.Load(storage, storage.InsertOwned, storage.DeleteEntry); }
        catch { Coordinator.DisposeAsync().AsTask().GetAwaiter().GetResult(); throw; }

        if (recover)
        {
            Coordinator.AnalyzeAndScrub();
            Coordinator.CompleteRecovery();
        }
        Catalog = BlobCatalog.Open(storage, Coordinator);
    }

    // The principals whose callers may log in to this database through a server.
    internal DatabasePrincipalStore Principals { get; }

    // Stores the principals that the program declares, before a server starts.
    internal void ApplyPrincipals(IReadOnlyList<DatabasePrincipal> declared, CancellationToken cancellationToken)
    {
        try
        {
            Principals.Apply(declared, ReportUndeclaredPrincipal, cancellationToken);
        }
        catch (Exception failure) when (TranslateFailure(failure) is var translated && !ReferenceEquals(translated, failure))
        {
            throw translated;
        }
    }

    // Runs inside the open of the storage, before recovery writes a page.
    internal static void EnsureFormats(BlobStorage storage)
    {
        using var records = storage.GetUnitIterator(0);
        while (records.MoveNext())
        {
            var unit = records.Current;
            _ = BlobCatalogCodec.Decode(unit.Data.Span, unit.PageId, unit.SlotIndex);
        }
    }

    /// <summary>
    /// Gets the blob engine that owns this database.
    /// </summary>
    public new BlobDatabaseEngine Engine => _engine;

    /// <summary>
    /// Gets the data storage file set, for the engine's background workers.
    /// </summary>
    internal BlobStorage DataStorage { get; }

    /// <summary>
    /// Gets the database's transaction coordinator (the MVCC composition sessions bind to), for
    /// the engine's background workers and tests.
    /// </summary>
    internal TransactionCoordinator Coordinator { get; }

    // Fault injection belongs to this model boundary; no cross-assembly test visibility is needed.
    internal Action? BeforeTransactionBegin { get; set; }

    internal ValueTask<TransactionContext> BeginContextAsync(IsolationLevel isolation, CancellationToken token)
    {
        BeforeTransactionBegin?.Invoke();
        return Coordinator.BeginAsync(isolation, token);
    }

    /// <summary>
    /// Gets the database's catalog of containers and blob metadata.
    /// </summary>
    internal BlobCatalog Catalog { get; }

    /// <summary>
    /// The code that leads the message of every operation refused because the database is
    /// offline (#1243).
    /// </summary>
    internal const string OfflineCode = "CB06002";

    /// <summary>
    /// The code that leads the message of the server's refusal of the database while a background
    /// worker of its engine holds a failure of it (owner decision 42 of 2026-10-07).
    /// </summary>
    internal const string WorkerFailureCode = "CB06003";

    /// <summary>
    /// Gets whether a failed durable flush took the database offline.
    /// </summary>
    internal bool IsOffline => DataStorage.IsOffline;

    /// <summary>
    /// Gets the refusal message (<see cref="WorkerFailureCode"/>) with which
    /// <see cref="BlobDatabaseServer"/> refuses the database's handshakes and exchanges while a
    /// background worker of its engine holds a failure of it
    /// (<see cref="DatabaseEngine.HasFailingWorker"/>), or null while none does (owner decision 42
    /// of 2026-10-07). The engine's other databases are served meanwhile.
    /// </summary>
    /// <returns>The refusal's message, or null.</returns>
    /// <remarks>
    /// <para>
    /// The refusal lasts until a pass finishes the failing work, or the engine gives up on the
    /// database, which is then refused as offline (<see cref="OfflineCode"/>) until it is reopened.
    /// It concerns the wire server only: an operation in process runs, and fails or succeeds, as
    /// the failing work lets it.
    /// </para>
    /// <para>
    /// An offline database is not refused here, so the offline refusal wins: a database a failure
    /// of its own storage took offline keeps a worker's record until that worker's next pass,
    /// which can be a whole <see cref="BlobDatabaseEngineOptions.MaintenanceInterval"/> away for
    /// the version purge, and it is refused with <see cref="OfflineCode"/> meanwhile (owner
    /// decision 42 review).
    /// </para>
    /// </remarks>
    internal string? GetWorkerFailureRefusal()
        => !IsOffline && _engine.HasFailingWorker(Name)
            ? string.Format(System.Globalization.CultureInfo.CurrentCulture, _workerFailureRefusalFormat, Name)
            : null;

    /// <summary>
    /// Gets whether the database's close has started: by the engine, or by a holder of the
    /// database, a session's <see cref="BlobDatabaseSession.Database"/> included. The engine keeps
    /// a database its holder is closing registered until the close ends, then forgets it; its
    /// workers skip it meanwhile.
    /// </summary>
    internal bool IsClosed => IsDisposed;

    /// <summary>
    /// Creates a new lightweight blob session scoped to this database.
    /// </summary>
    /// <param name="cancellationToken">Observed before the session is created.</param>
    /// <returns>A new session.</returns>
    /// <exception cref="ObjectDisposedException">The database has been disposed.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was canceled.</exception>
    /// <exception cref="DatabaseOfflineException">The database is offline (<c>CB06002</c>, #1243).</exception>
    public new async ValueTask<BlobDatabaseSession> CreateSessionAsync(CancellationToken cancellationToken = default)
        => (BlobDatabaseSession)await base.CreateSessionAsync(cancellationToken).ConfigureAwait(false);

    /// <summary>
    /// Refuses an operation on an offline database with <see cref="DatabaseOfflineException"/>
    /// (<see cref="OfflineCode"/>): every operation, in process and over the wire server, until
    /// the database is reopened.
    /// </summary>
    /// <exception cref="DatabaseOfflineException">The database is offline.</exception>
    internal void ThrowIfOffline()
    {
        if (GetOfflineRefusal() is { } refusal)
        {
            throw refusal;
        }
    }

    /// <summary>
    /// Gets the coded refusal (<see cref="OfflineCode"/>) of an operation on the database while it
    /// is offline, or null while it is online: the vocabulary the root transaction base reads
    /// before a commit or rollback, and before each kernel rollback, which an offline database skips.
    /// </summary>
    /// <returns>The refusal, or null.</returns>
    internal DatabaseOfflineException? GetOfflineRefusal()
        => DataStorage.OfflineError is { } error ? DatabaseOfflineException.Create(OfflineCode, Name, error) : null;

    /// <summary>
    /// Throws <see cref="ObjectDisposedException"/> once the database has been disposed: the base's
    /// check, for the model's sessions, operations, containers and engine.
    /// </summary>
    /// <exception cref="ObjectDisposedException">The database has been disposed.</exception>
    internal void EnsureNotDisposed() => ThrowIfDisposed();

    /// <summary>
    /// Translates a failure the storage's offline state caused into the coded refusal
    /// (<see cref="DatabaseOfflineException"/>), or into
    /// <see cref="DatabaseTransactionCommitUnconfirmedException"/> when a storage commit record
    /// was written before its flush failed
    /// (<see cref="Assimalign.Cohesion.Database.Storage.StorageOfflineException.CommitRecordWritten"/>),
    /// so the work may survive the reopen. An unconfirmed commit that already has its own type is
    /// returned unchanged, and so is any other failure.
    /// </summary>
    /// <param name="error">The failure to translate.</param>
    /// <returns>The translated failure, or <paramref name="error"/> itself.</returns>
    internal Exception TranslateOffline(Exception error)
    {
        if (error is DatabaseException { Diagnostics: [{ Code: "CB04001" }, ..] }) { return error; }
        if (error is DatabaseCorruptionException) { return error; }

        if (Assimalign.Cohesion.Database.Storage.StorageCorruptionException.Find(error) is { } corruption)
        {
            return DatabaseCorruptionException.Create(Name, corruption);
        }

        if (DatabaseFailure.Find<Assimalign.Cohesion.Database.Indexing.IndexCorruptionException>(error) is { } indexCorruption)
        {
            return DatabaseCorruptionException.Create(Name, indexCorruption, [new Types.Diagnostic
            { Code = "CB06006", Message = error.Message, Severity = Types.DiagnosticSeverity.Error }]);
        }

        if (error is DatabaseOfflineException or DatabaseTransactionCommitUnconfirmedException or TransactionCommitUnconfirmedException
            || Assimalign.Cohesion.Database.Storage.StorageOfflineException.Find(error) is not { } offline)
        {
            return error;
        }

        return offline.CommitRecordWritten
            ? DatabaseTransactionCommitUnconfirmedException.Create(OfflineCode, Name, offline)
            : DatabaseOfflineException.Create(OfflineCode, Name, DataStorage.OfflineError ?? offline);
    }

    /// <summary>
    /// Translates an operation's failure: one the offline storage caused becomes the coded
    /// refusal (#1243), any other kernel failure the area root's exception.
    /// </summary>
    /// <param name="error">The failure to translate.</param>
    /// <returns>The translated failure, or <paramref name="error"/> itself.</returns>
    internal Exception TranslateFailure(Exception error)
    {
        var offline = TranslateOffline(error);
        return ReferenceEquals(offline, error) ? TranslateKernelFailure(error) : offline;
    }

    /// <summary>
    /// Translates a failure of the transaction kernel into the area root's exception (the area
    /// error policy: the layer that owns both vocabularies translates at its boundary); any other
    /// failure is returned unchanged. Operations and the explicit transaction's commit and
    /// rollback share it. An unconfirmed commit leads with <see cref="OfflineCode"/>, as on every
    /// other unconfirmed path (owner decision 24 of 2026-10-06, #1272).
    /// </summary>
    /// <param name="error">The failure to translate.</param>
    /// <returns>The translated failure, or <paramref name="error"/> itself.</returns>
    internal Exception TranslateKernelFailure(Exception error) => error switch
    {
        _ when DatabaseFailure.TranslateUndoFailure(error) is { } undo => undo,
        _ when DatabaseFailure.Find<TransactionUndoLimitException>(error) is { } limit =>
            CodedFailure("CB05001", error, string.Format(System.Globalization.CultureInfo.CurrentCulture,
                ErrorMessages.UndoLedgerLimit, limit.Message)),
        DatabaseOfflineException or DatabaseTransactionCommitUnconfirmedException
            or DatabaseTransactionAbortedException or DatabaseTransactionDeadlockException => error,
        DatabaseException { Diagnostics.Count: > 0 } => error,
        TransactionDeadlockException => DatabaseTransactionDeadlockException.CreateEngineDeadlock(error),
        TransactionAbortedException => DatabaseTransactionAbortedException.CreateEngineAbort("CB04001", error),
        TransactionCommitUnconfirmedException unconfirmed => DatabaseTransactionCommitUnconfirmedException.Create(OfflineCode, Name, unconfirmed),
        _ when DatabaseFailure.IsStorageOperationFailure(error) => CodedFailure("CB06005", error),
        BlobUploadException => CodedFailure(BlobUploadException.Code, error),
        BlobCatalogException catalog => CodedFailure("CB06006", catalog),
        _ => error,
    };

    private static DatabaseException CodedFailure(string code, Exception error, string? message = null)
        => new(message ?? error.Message, [new Types.Diagnostic
        { Code = code, Message = message ?? error.Message, Severity = Types.DiagnosticSeverity.Error }], error);

    internal ValueTask<BlobContainer> CreateContainerAsync(string name, BlobDatabaseSession session, CancellationToken token)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        return RunAsync(session, async operation =>
        {
            await LockContainerAsync(operation.Context, name, token).ConfigureAwait(false);
            var previous = Catalog.FindContainer(name, operation.Context.Snapshot);
            if (previous != Catalog.FindContainer(name, LatestSnapshot(operation.Context)))
            {
                DatabaseTransactionAbortedException.ThrowContainerChanged(name);
            }

            if (previous is not null)
            {
                throw DatabaseException.CreateBlobFailure("CB03001", string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.DatabaseCreateContainerAsyncDatabase, name));
            }

            var metadata = new BlobContainerMetadata(Guid.NewGuid(), name);
            await Catalog.SaveContainerAsync(metadata, operation.Context, token).ConfigureAwait(false);
            return new BlobContainer(this, metadata, session);
        }, token);
    }

    internal ValueTask<BlobContainer> GetContainerAsync(string name, BlobDatabaseSession session, CancellationToken token)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        return RunAsync(session, operation => new ValueTask<BlobContainer>(new BlobContainer(this,
            RequireContainer(name, operation.Context.Snapshot), session)), token);
    }

    internal ValueTask<BlobContainerStatistics> GetContainerStatisticsAsync(string container, BlobDatabaseSession session, CancellationToken token)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(container);
        return RunAsync(session, operation =>
        {
            var snapshot = operation.Context.Snapshot;
            var metadata = RequireContainer(container, snapshot);
            var (count, bytes, lastModified) = Catalog.GetContainerStatistics(metadata.Id, snapshot, token);
            return new ValueTask<BlobContainerStatistics>(new BlobContainerStatistics
            {
                BlobCount = count,
                TotalBytes = bytes,
                LastModified = lastModified,
            });
        }, token);
    }

    private BlobContainerMetadata RequireContainer(string name, TransactionSnapshot snapshot)
        => Catalog.FindContainer(name, snapshot)
            ?? throw DatabaseException.CreateBlobFailure("CB01001", string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.BlobDatabaseGetContainerAsyncDatabase, name));

    internal async ValueTask ProvisionContainersAsync(IReadOnlySet<string> declared, CancellationToken cancellationToken = default)
    {
        await using var session = await CreateSessionAsync(cancellationToken).ConfigureAwait(false);
        await RunAsync(session, async operation =>
        {
            var context = operation.Context;
            await LockDatabaseAsync(context, cancellationToken).ConfigureAwait(false);
            var existing = Catalog.GetContainers(context.Snapshot);
            if (!existing.SequenceEqual(Catalog.GetContainers(LatestSnapshot(context))))
            {
                DatabaseTransactionAbortedException.ThrowContainersChanged(Name);
            }

            var remaining = new HashSet<string>(declared, StringComparer.Ordinal);
            string owningSchema = Name;
            foreach (var container in existing)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (remaining.Remove(container.Name))
                {
                    if (container.Owner != DatabaseObjectOwner.Schema || container.OwningSchema != owningSchema)
                    {
                        await Catalog.SaveContainerAsync(container with { Owner = DatabaseObjectOwner.Schema, OwningSchema = owningSchema },
                            context, cancellationToken).ConfigureAwait(false);
                    }
                }
                else if (container.Owner == DatabaseObjectOwner.Schema &&
                    string.Equals(container.OwningSchema, owningSchema, StringComparison.OrdinalIgnoreCase))
                {
                    await Catalog.SaveContainerAsync(container with { Owner = DatabaseObjectOwner.Adhoc, OwningSchema = null },
                        context, cancellationToken).ConfigureAwait(false);
                }
            }

            foreach (string name in remaining.Order(StringComparer.Ordinal))
            {
                await Catalog.SaveContainerAsync(new BlobContainerMetadata(Guid.NewGuid(), name, DatabaseObjectOwner.Schema, owningSchema),
                    context, cancellationToken).ConfigureAwait(false);
            }
            cancellationToken.ThrowIfCancellationRequested();
            return true;
        }, cancellationToken).ConfigureAwait(false);
    }

    internal async ValueTask DropContainerAsync(string name, BlobDatabaseSession session, CancellationToken token)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        await RunAsync(session, async operation =>
        {
            await LockContainerAsync(operation.Context, name, token).ConfigureAwait(false);
            var container = RequireContainer(name, operation.Context.Snapshot);
            if (container != Catalog.FindContainer(name, LatestSnapshot(operation.Context)))
            {
                DatabaseTransactionAbortedException.ThrowContainerChanged(name);
            }
            // Builder provisioning owns schema containers. Session operations may drop ad hoc containers.
            if (container.Owner == DatabaseObjectOwner.Schema)
            {
                throw new DatabaseObjectLockedException(container.Name, container.OwningSchema!, "DROP CONTAINER");
            }

            if (!Catalog.SeesSameBlobs(container.Id, operation.Context.Snapshot, LatestSnapshot(operation.Context)))
            {
                DatabaseTransactionAbortedException.ThrowBlobsChanged(name);
            }

            foreach (var blob in Catalog.GetBlobs(container.Id, null, operation.Context.Snapshot))
            {
                var removeRest = await DataStorage.TombstoneContentAsync(Coordinator, operation.Context, Content(blob), token).ConfigureAwait(false);
                await Catalog.DeleteBlobAsync(container.Id, blob.Name, operation.Context, token, removeRest).ConfigureAwait(false);
            }
            await Catalog.DeleteContainerAsync(container.Id, operation.Context, token).ConfigureAwait(false);
            return true;
        }, token).ConfigureAwait(false);
    }

    internal async IAsyncEnumerable<BlobContainer> GetContainersAsync(BlobDatabaseSession session, [EnumeratorCancellation] CancellationToken token)
    {
        var containers = await RunAsync(session, operation => new ValueTask<IReadOnlyList<BlobContainerMetadata>>(
            Catalog.GetContainers(operation.Context.Snapshot)), token).ConfigureAwait(false);
        foreach (var metadata in containers)
        {
            token.ThrowIfCancellationRequested();
            ThrowIfDisposed();
            session.ThrowIfNotOpen();
            yield return new BlobContainer(this, metadata, session);
        }
    }

    /// <summary>
    /// Starts one operation of a session: holds the session and admits the operation into the
    /// session's explicit transaction, or begins an autocommit context when none is open, and pins
    /// a read-committed statement snapshot. A failure releases whatever the operation took.
    /// </summary>
    /// <param name="session">The session the operation runs on.</param>
    /// <param name="token">Cancellation token for the start.</param>
    /// <param name="expectedTransaction">The wire upload host that admission must still select, or null.</param>
    /// <returns>The running operation.</returns>
    internal async ValueTask<BlobOperation> BeginOperationAsync(BlobDatabaseSession session, CancellationToken token, BlobDatabaseTransaction? expectedTransaction = null)
    {
        ThrowIfDisposed();
        ThrowIfOffline();
        token.ThrowIfCancellationRequested();
        var explicitTransaction = session.EnterOperation();
        BlobOperation? operation = null;
        try
        {
            // Admission holds the session and the selected transaction. A stale host must
            // never turn a borrowed stream into an autocommit operation.
            if (expectedTransaction is not null && !ReferenceEquals(expectedTransaction, explicitTransaction))
            { throw expectedTransaction.CreateOperationRefusal(); }
            var context = explicitTransaction?.Context ?? await BeginContextAsync(IsolationLevel.Snapshot, token).ConfigureAwait(false);
            operation = new BlobOperation(this, session, context, explicitTransaction);
            await operation.InitializeAsync(token).ConfigureAwait(false);
            session.Track(operation);
            return operation;
        }
        catch (Exception error)
        {
            var reported = TranslateOffline(error);
            if (ReferenceEquals(reported, error)) { reported = TranslateKernelFailure(error); }
            if (operation is not null)
            {
                // The operation owns the session hold and the admission, and releases them as it ends.
                await operation.AbortAsync(reported).ConfigureAwait(false);
            }
            else
            {
                session.ReleaseOperation(explicitTransaction);
            }

            if (ReferenceEquals(reported, error)) { throw; }
            throw reported;
        }
    }

    internal async ValueTask<T> RunAsync<T>(BlobDatabaseSession session, Func<BlobOperation, ValueTask<T>> action, CancellationToken token)
    {
        var operation = await BeginOperationAsync(session, token).ConfigureAwait(false);
        try
        {
            var result = await action(operation).ConfigureAwait(false);
            await operation.CompleteAsync().ConfigureAwait(false);
            return result;
        }
        catch (Exception error)
        {
            // An explicit transaction records the error its caller sees as the cause of its abort.
            // A failure the offline storage caused is reported with the database's offline code
            // (#1243); the unconfirmed commit that took it offline keeps its own type.
            var reported = TranslateFailure(error);
            await operation.AbortAsync(reported).ConfigureAwait(false);
            if (ReferenceEquals(reported, error)) { throw; }
            throw reported;
        }
    }

    // A writer keeps every other writer from what it changes until its transaction ends: an upload and
    // a deletion lock the name of the blob, and the creation and the drop of a container lock the name
    // of the container. Each of them marks the levels above as well, so a drop waits for the writers in
    // its container, and provisioning waits for all writers. Readers take no lock.
    internal ValueTask LockDatabaseAsync(TransactionContext context, CancellationToken token)
        => LockAsync(context, [(LockResource.Database(), LockMode.Exclusive)], token);

    internal ValueTask LockContainerAsync(TransactionContext context, string container, CancellationToken token)
        => LockAsync(context, [(LockResource.Database(), LockMode.IntentExclusive), (GetContainerLock(container), LockMode.Exclusive)], token);

    internal ValueTask LockBlobAsync(TransactionContext context, string container, string blob, CancellationToken token)
        => LockAsync(context, [(LockResource.Database(), LockMode.IntentExclusive), (GetContainerLock(container), LockMode.IntentExclusive),
            (GetBlobLock(container, blob), LockMode.Exclusive)], token);

    internal static LockResource GetContainerLock(string container) => LockResource.Object(HashName(container));

    internal static LockResource GetBlobLock(string container, string blob) => LockResource.Entry(HashName(container), HashName(blob));

    // The 64-bit FNV-1a hash of a name. Two names with one hash share a lock and wait for each other.
    private static ulong HashName(string name)
    {
        ulong hash = 14695981039346656037UL;
        foreach (char character in name) { hash = (hash ^ character) * 1099511628211UL; }
        return hash;
    }

    // Takes the locks of one operation. While it waits for one of them it holds none of the others: the
    // transaction it waits for may have to drop the container next, and a mark on the container would keep
    // it from that. So only the locks of a transaction's earlier operations can be part of a deadlock, and
    // an operation outside an explicit transaction never is. A session runs one operation at a time, so
    // what was granted since the mark is this operation's, which has written nothing yet.
    private async ValueTask LockAsync(TransactionContext context, (LockResource Resource, LockMode Mode)[] locks, CancellationToken token)
    {
        var manager = Coordinator.LockManager;
        var mark = manager.MarkStatement(context.Sequence);
        while (true)
        {
            int missing = Array.FindIndex(locks, item => !manager.TryAcquire(context.Sequence, item.Resource, item.Mode));
            try
            {
                // A session may close or its transaction may roll back while this
                // request waits. ReleaseAll at the end fails the requests it finds
                // queued, but one queued just after it is granted later to the ended
                // owner, which must release that grant before the operation leaves
                // the wait; otherwise the lock stays granted to an ended
                // transaction. The kernel sets the state before it releases.
                // While the transaction manager still tracks the owner (a rollback
                // whose undo is deferred), the coordinator's lock manager leaves that
                // release to the manager, which makes it once the undo completes (#1226).
                // An offline database grants no new writer (#1243).
                token.ThrowIfCancellationRequested();
                ThrowIfDisposed();
                ThrowIfOffline();
                if (context.State != TransactionState.Active)
                {
                    throw DatabaseException.CreateBlobFailure("CK04002", ErrorMessages.BlobDatabaseLockWriterAsyncDatabase);
                }
            }
            catch
            {
                manager.ReleaseAll(context.Sequence);
                throw;
            }

            if (missing < 0) { return; }
            manager.ReleaseSince(mark);
            // The wait ends with the coded refusal when the database goes offline: the coordinator
            // fails it with the storage's offline error (TransactionCoordinator.AbandonLockWaits),
            // which the caller translates.
            await manager.AcquireAsync(context.Sequence, locks[missing].Resource, locks[missing].Mode, token).ConfigureAwait(false);
        }
    }

    // Called only for a name whose lock the caller holds, so all earlier writers
    // of that name have finished. Preserve the caller's own uncommitted writes in
    // the latest view. Committed writers may still be tracked after releasing the
    // lock; they must already be visible to the next writer during that handoff.
    internal TransactionSnapshot LatestSnapshot(TransactionContext context) => new(context.Sequence,
        TransactionSequence.None, new TransactionSequence(ulong.MaxValue), Coordinator.GetOpenContexts().Where(item => item.State != TransactionState.Committed).Select(item => item.Sequence));

    internal static BlobContentReference Content(BlobCatalogEntry entry) => new(entry.HeadLocation, entry.Length, entry.Checksum);
    internal static BlobProperties Properties(BlobCatalogEntry entry)
        => new(entry.Name, entry.Length, entry.ContentType, entry.ETag, entry.CreatedAt, entry.ModifiedAt, entry.Checksum);

    /// <inheritdoc />
    protected override ValueTask<DatabaseSession> CreateSessionCoreAsync(CancellationToken cancellationToken)
    {
        ThrowIfOffline();
        return new ValueTask<DatabaseSession>(new BlobDatabaseSession(this));
    }

    /// <inheritdoc />
    /// <remarks>
    /// The coordinator first: it aborts every still-active transaction while the storage is open.
    /// The storage closes even when the coordinator reports a writer whose undo still failed: it
    /// kept that writer in flight in the storage, so the close does not truncate the journal
    /// recovery classifies the writer from (#1226).
    /// </remarks>
    protected override void DisposeCore()
    {
        try
        {
            Coordinator.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
        finally
        {
            DataStorage.Dispose();
        }
    }

    /// <inheritdoc />
    /// <remarks>See <see cref="DisposeCore"/>: the coordinator first, then the storage.</remarks>
    protected override async ValueTask DisposeAsyncCore()
    {
        try
        {
            await Coordinator.DisposeAsync().ConfigureAwait(false);
        }
        finally
        {
            await DataStorage.DisposeAsync().ConfigureAwait(false);
        }
    }

    private sealed class DebugView
    {
        private readonly global::Assimalign.Cohesion.Database.Blob.BlobDatabase _target;

        public DebugView(global::Assimalign.Cohesion.Database.Blob.BlobDatabase value)
        {
            _target = value;
        }

        public global::Assimalign.Cohesion.Database.Blob.BlobDatabaseEngine Engine => _target.Engine;
        public global::Assimalign.Cohesion.Database.DatabaseName Name => _target.Name;
    }
}
