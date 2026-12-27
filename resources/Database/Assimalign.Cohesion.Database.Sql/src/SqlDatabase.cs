using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Internal;
using Assimalign.Cohesion.Database.Indexing;
using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Transactions;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql;

/// <summary>
/// A SQL-model database: relational tables and their indexes, queried and changed through the
/// sessions it creates (<see cref="CreateSessionAsync"/>).
/// </summary>
/// <remarks>
/// <para>
/// A database composes the storage, its catalog (<see cref="SqlCatalog"/>), and the transaction coordinator: the per-database MVCC
/// composition (transaction manager, lock manager, version store) every session binds to.
/// </para>
/// <para>
/// The engine builder runs declared scripts before returning. Physical table rewrites
/// report progress through <see cref="DatabaseInstance.Provisioning"/>.
/// </para>
/// <para>
/// <b>Closed by its holder.</b> Disposing the database closes it for every session. Once the
/// close ends the engine forgets it (owner decision 33 of 2026-10-06, #1289), and
/// <see cref="SqlDatabaseEngine.OpenDatabaseAsync(DatabaseName, CancellationToken)"/> opens it
/// again from its files, with its data, as a new instance; until then the engine's workers skip
/// it, so the engine stays <see cref="EngineState.Running"/> and its server keeps serving the
/// engine's other databases.
/// </para>
/// <para>
/// <b>Shape (concrete-types plan, phase 4, #1260).</b> A public sealed leaf of
/// <see cref="DatabaseInstance"/> with an internal constructor, replacing the former
/// <c>ISqlDatabase</c> interface and its internal implementation; the engine creates and opens
/// it. The base owns the name, the owning engine (re-exposed typed with <c>new</c>) and the
/// disposed flag.
/// </para>
/// </remarks>
[global::System.Diagnostics.DebuggerDisplay("SqlDatabase")]
[global::System.Diagnostics.DebuggerTypeProxy(typeof(global::Assimalign.Cohesion.Database.Sql.SqlDatabase.DebugView))]
public sealed partial class SqlDatabase : DatabaseInstance
{
    // The callback runs only after database composition has attached its current index manager.
    private ValueTask<long> PruneIndexesAsync(TransactionSequence bound, CancellationToken cancellationToken)
        => _indexManager.PruneAsync(bound, cancellationToken);

    private readonly SqlStorage _storage;
    private readonly SqlCatalog _catalog;
    private readonly TransactionCoordinator _coordinator;
    private readonly SqlIndexManager _indexManager;
    internal SqlDdlInterlock DdlInterlock { get; } = new();
    internal SqlTableMaintenance Maintenance { get; }
    internal SqlTableReclamation TableReclamation { get; }
    internal BTreePruneQueue IndexPruning { get; }
    internal void ReportProvisioning(DatabaseProvisioningProgress? progress) => SetProvisioningProgress(progress);
    private readonly SqlBoundTableCache _definitions;
    private readonly SqlDatabaseEngine _engine;

    // PublishDatabase must be able to release the coordinator on any failure and
    // retry the offline fence if the constructor could not latch it.
    internal ref struct ConstructionState
    {
        public TransactionCoordinator? Coordinator;
        public string? InterruptionReason;
    }

    internal SqlDatabase(DatabaseName name, SqlDatabaseEngine engine, SqlStorage storage,
        bool recover, bool resume, Collation collation, ref ConstructionState construction, CancellationToken cancellationToken)
        : base(name, engine)
    {
        _engine = engine;
        _storage = storage;
        // The check of an open has read the catalog. Only a new storage comes without one.
        _catalog = (SqlCatalog?)storage.CheckedCatalog ?? (recover
            ? throw new InvalidOperationException(string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.StorageNotChecked, name))
            : SqlCatalog.Open(storage));
        Principals = DatabasePrincipalStore.Load(storage, storage.InsertRow, storage.DeleteRow,
            engine.FindDeclaration(name)?.PrincipalNames);

        // Bind canonical CHECK and DEFAULT definitions once at open so a broken
        // definition fails here with the table name. Writes reuse these bindings.
        _definitions = new SqlBoundTableCache(_catalog, new SqlFunctionEnvironment(engine.Functions, name, engine.Types), cancellationToken)
        { Engine = engine, StatementMemoryBudget = engine.EngineOptions.StatementMemoryBudget, ExpressionNestingLimit = engine.EngineOptions.ExpressionNestingLimit };
        try
        {
            _definitions.BindCatalog(cancellationToken);
        }
        catch (DatabaseException exception)
        {
            throw new DatabaseException(string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.SqlDatabaseDatabase, name, exception.Message), exception.Diagnostics, exception);
        }

        _coordinator = new TransactionCoordinator(storage, storage.WriteAheadJournal, new SqlTransactionRecordSpace(storage),
            PruneIndexesAsync, engine.TempSpace, engine.EngineOptions.UndoLedgerLimit, engine.EngineOptions.UndoMemoryLimit)
        {
            GuardIndependentWrites = true
        };
        construction.Coordinator = _coordinator;

        // A deferred undo is retried on its own backoff, from about 100 ms up to the
        // maintenance interval, and the purge worker wakes for it (#1226).
        _coordinator.DeferredUndoRetryLimit = engine.EngineOptions.MaintenanceInterval;
        _coordinator.DeferredUndoRetryDelay = engine.EngineOptions.DeferredUndoRetryDelay;
        _coordinator.OnUndoDeferred = engine.UndoDeferredSignal.Set;

        // Offline transactions retain locks until reopen. End their waiters now.
        _storage.OnOffline = error => _coordinator.AbandonLockWaits(error);
        if (OfflineError is { } offlineAtOpen)
        {
            _coordinator.AbandonLockWaits(offlineAtOpen);
        }

        // Re-attach the persisted secondary indexes before recovery: the
        // open-time scrub must be able to purge unproven writers' entries out of
        // every tree. Storage recovery has already replayed the tree pages.
        IndexPruning = BTreePruneQueue.Create(storage, () => _coordinator.PruneBound, owner => _indexManager!.FindManager(owner));
        IndexPruning.Filled = engine.IndexMaintenanceSignal.Set;
        try
        {
            _indexManager = SqlIndexManager.Create(new BTreeIndexManagerOptions
            {
                PruneQueue = IndexPruning,
                Storage = storage,
                TransactionSource = context => ResolveStatementBracket(_coordinator, context),
                PruneBound = () => _coordinator.PruneBound,
                LockManager = _coordinator.LockManager,
                ExistingIndexes = _catalog.GetIndexRegistrations(),
            }, _catalog.Tables.Select(table => table.ObjectId).Concat(_catalog.Sequences.Select(sequence => sequence.ObjectId))
                .Concat(_catalog.GetPendingTableReclamations()).ToHashSet(), _catalog.NextReservedIdentity,
                _catalog.AbandonTableAs, _catalog.PhysicalIndexOwner, _catalog.IsOwnerRetiring);
        }
        catch (IndexFormatException exception)
        {
            // The check of the open vouches for the trees only through the
            // catalog's marker. The index manager checks each tree's own page
            // format as it attaches it, and a tree the marker does not describe —
            // a damaged root, or pages written by another engine build — fails the
            // open before recovery writes anything, never a read later.
            throw new SqlDataStorageFormatException(string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.SqlDatabaseFailure, name, _catalog.RecordSpaceFormatVersion, exception.Message), IndexFormatException.ErrorCode, exception);
        }
        _catalog.IndexPageOwner = _indexManager.PageOwner;
        _catalog.DetachIndex = _indexManager.DetachIndex;
        _catalog.IndexOwnerKnown = registration => _indexManager.IsKnownRegistration(registration) &&
            _storage.GetOwnerIndexPageCount(_indexManager.PageOwner(registration)) != 0;
        TableReclamation = new SqlTableReclamation(this);
        _catalog.EngineName = engine.Name;
        _catalog.IndexReclamationRequested = TableReclamation.Request;
        _catalog.IndexBuildStarted = owner => SqlDatabaseEventSource.Log.IndexBuildBegan(engine.Name, _storage, owner);
        _catalog.IndexBuildFinished = (owner, succeeded) => SqlDatabaseEventSource.Log.IndexBuildEnded(engine.Name, _storage, owner, succeeded);
        Maintenance = new SqlTableMaintenance(this);
        engine.BeforeProvisioning?.Invoke(this);

        construction.InterruptionReason = string.Format(System.Globalization.CultureInfo.CurrentCulture,
            !recover || resume ? ErrorMessages.CreationInterrupted : ErrorMessages.RecoveryInterrupted, name);
        try
        {
            if (recover)
            {
                var plan = _coordinator.AnalyzeAndScrub(cancellationToken);
                if (plan.Aborted.Count > 0)
                {
                    TransactionCheckpointInterlock.ForStorage(_storage).ThrowIfWriteNested();
                    using var scrub = _storage.BeginTransaction();
                    _indexManager.PurgeWritersAsync(scrub, plan.Aborted, cancellationToken)
                        .AsTask().GetAwaiter().GetResult();
                    scrub.Commit();
                }

                // A clean checkpoint already describes an idle database. A resume
                // must not advance the generation until its marker is committed.
                if (!resume && (storage.CheckpointActiveTransactions.Count != 0 ||
                    storage.WriteAheadJournal.ReadSequential().Any(record => record.Type != JournalRecordType.Checkpoint)))
                {
                    _coordinator.CompleteRecovery(cancellationToken);
                }
            }
            if (!recover || resume)
            {
                StampNewCatalog(collation, resume, cancellationToken);
                _coordinator.Checkpoint(cancellationToken);
            }
        }
        // Even an OutOfMemoryException must not let disposal checkpoint partial recovery or creation.
        catch (Exception failure)
        {
            _storage.TakeOffline(StorageOfflineCause.RecoveryInterrupted, construction.InterruptionReason, failure);
            throw;
        }
    }

    internal static void EnsureIndexFormats(string name, SqlStorage storage, SqlCatalog catalog)
    {
        try
        {
            var registrations = catalog.GetIndexRegistrations();
            BTreeIndexManager.EnsureFormat(storage, registrations.Where(item => item.Definition.Kind == IndexKind.BTree).ToArray());
            PostingIndexManager.EnsureFormat(storage, registrations.Where(item => item.Definition.Kind == IndexKind.Posting)
                .Select(item => new PostingIndexRegistration(catalog.PhysicalIndexOwner(item), item.Definition.Name, item.RootPageId)));
            var owners = new HashSet<ulong>();
            var forbidden = catalog.Tables.Select(table => table.ObjectId).Concat(catalog.Sequences.Select(sequence => sequence.ObjectId))
                .Concat(catalog.GetPendingTableReclamations()).ToHashSet();
            foreach (var registration in registrations)
            {
                if (registration.Definition.Kind == IndexKind.Posting &&
                    catalog.TryGetIndex(registration.ObjectId, registration.Definition.Name, out var index) &&
                    index.Analyzer is { } analyzer)
                { SqlTextSearch.VerifyAnalyzer(analyzer); }
                using var root = storage.PageManager.GetPage((PageId)registration.RootPageId);
                ulong owner = root.Page.OwnerId;
                if (owner != catalog.PhysicalIndexOwner(registration) || owner == 0 || owner >= catalog.NextReservedIdentity ||
                    forbidden.Contains(owner) || !owners.Add(owner))
                { throw new StorageCorruptionException(root.Id, ErrorMessages.IndexShapeInvalid); }
            }
        }
        catch (IndexFormatException exception)
        {
            throw new SqlDataStorageFormatException(string.Format(System.Globalization.CultureInfo.CurrentCulture,
                ErrorMessages.SqlDatabaseFailure, name, catalog.RecordSpaceFormatVersion, exception.Message), IndexFormatException.ErrorCode, exception);
        }
    }

    /// <summary>
    /// Checks the format marker before recovery can write any pages.
    /// </summary>
    /// <param name="name">The database name, for the message.</param>
    /// <param name="version">The format version recorded in the database's catalog.</param>
    /// <exception cref="SqlDataStorageFormatException">The data-storage format is not <see cref="SqlRowCodec.RecordSpaceFormatVersion"/>.</exception>
    internal static void ThrowIfFormatIsNotCurrent(string name, int version)
    {
        int current = SqlRowCodec.RecordSpaceFormatVersion;

        if (version == current)
        {
            return;
        }

        string remedy = version < current ? ErrorMessages.ThrowIfFormatIsNotCurrentFailure3 : ErrorMessages.ThrowIfFormatIsNotCurrentFailure4;
        throw new SqlDataStorageFormatException(string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.ThrowIfFormatIsNotCurrentFailure, name, version, current, remedy), "CS06041");
    }

    // Never stamp a database with tables. Only a verified resume can
    // already have a marker when it reaches this point.
    private void StampNewCatalog(Collation collation, bool resume, CancellationToken cancellationToken)
    {
        if ((!resume && _catalog.RecordSpaceFormatVersion != 0) || _catalog.Tables.Count != 0)
        {
            throw DatabaseException.CreateEngineFailure("CS06041",
                string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.SqlDatabaseStampNewCatalogDatabase, Name, _catalog.RecordSpaceFormatVersion, _catalog.Tables.Count));
        }

        cancellationToken.ThrowIfCancellationRequested();
        _catalog.InitializeDefaultCollation(collation);
        if (_catalog.Namespaces.Count == 0)
        {
            _catalog.CreateSchemaAsync(new SqlCatalogNamespace(SqlNamespaces.DefaultName), cancellationToken)
                .AsTask().GetAwaiter().GetResult();
        }
        _catalog.SetRecordSpaceFormatVersionAsync(SqlRowCodec.RecordSpaceFormatVersion, cancellationToken)
            .AsTask().GetAwaiter().GetResult();
    }

    /// <summary>
    /// Gets the SQL engine that owns this database.
    /// </summary>
    public new SqlDatabaseEngine Engine => _engine;

    /// <summary>
    /// Gets the data storage file set, for the engine's background workers.
    /// </summary>
    internal SqlStorage DataStorage => _storage;

    /// <summary>
    /// Gets the database's catalog (schema authority), for the engine's background
    /// workers and tests.
    /// </summary>
    internal SqlCatalog Catalog => _catalog;

    /// <summary>
    /// Gets the database's index manager (the live B+Tree directory over the data
    /// file set), for the executor, the engine's background workers, and tests.
    /// </summary>
    internal SqlIndexManager IndexManager => _indexManager;

    /// <summary>
    /// Gets the database's bound table versions — every persisted CHECK and DEFAULT, parsed
    /// once — for the executor and tests.
    /// </summary>
    internal SqlBoundTableCache Definitions => _definitions;

    internal SqlPlanCache PlanCache { get; } = new();

    // The principals whose callers may log in to this database through a server.
    internal DatabasePrincipalStore Principals { get; }

    // Stores the principals that the program declares, before a server starts.
    internal void ApplyPrincipals(IReadOnlyList<DatabasePrincipalBuilder> declared, CancellationToken cancellationToken)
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

    /// <summary>
    /// Gets the database's transaction coordinator (the MVCC composition sessions
    /// bind to), for the engine's background workers and tests.
    /// </summary>
    internal TransactionCoordinator Coordinator => _coordinator;

    /// <summary>
    /// Checkpoints the data storage through the coordinator, so the truncating
    /// checkpoint record carries the sequences of in-flight logical transactions
    /// (recovery classification stays sound).
    /// </summary>
    /// <param name="cancellationToken">Cancels the wait for the coordinator's apply gate.</param>
    internal void CheckpointDataStorage(CancellationToken cancellationToken = default) => _coordinator.Checkpoint(cancellationToken);

    /// <summary>
    /// Checkpoints the data storage through the coordinator without waiting for a statement:
    /// when one holds the apply gate, the checkpoint is deferred to its end
    /// (<see cref="TransactionCoordinator.TryCheckpoint"/>), so the checkpoint worker never
    /// waits on one database while the others' journals grow.
    /// </summary>
    /// <param name="cancellationToken">Cancels the attempt.</param>
    /// <returns>True when the checkpoint ran; false when it was deferred to the statement applying.</returns>
    internal bool TryCheckpointDataStorage(CancellationToken cancellationToken) => _coordinator.TryCheckpoint(TimeSpan.Zero, cancellationToken);

    /// <summary>
    /// The code that leads the message of every operation refused because the database is
    /// offline (#1243).
    /// </summary>
    internal const string OfflineCode = "CS04004";

    /// <summary>
    /// Gets whether a failed durable flush of the storage took the database offline.
    /// </summary>
    internal bool IsOffline => OfflineError is not null;

    /// <summary>
    /// Gets the error latched by the database's storage, or null while online.
    /// </summary>
    internal StorageOfflineException? OfflineError => _storage.OfflineError;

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
    /// Gets the coded refusal of an operation on the offline database (<see cref="OfflineCode"/>),
    /// or null while it is online: what <see cref="ThrowIfOffline"/> throws, for the
    /// transaction base's offline refusal.
    /// </summary>
    /// <returns>The refusal, or null.</returns>
    internal DatabaseOfflineException? GetOfflineRefusal()
        => OfflineError is { } error ? DatabaseOfflineException.Create(OfflineCode, Name, error) : null;

    /// <summary>
    /// Gets whether the database's close has started: by the engine, or by a holder of the
    /// database (<c>await using var database = await engine.CreateDatabaseAsync(...)</c>, or a
    /// session's <see cref="SqlDatabaseSession.Database"/>). The engine keeps a database its holder
    /// is closing registered until the close ends, then forgets it; its workers skip it meanwhile.
    /// </summary>
    internal bool IsClosed => IsDisposed;

    /// <summary>
    /// Translates a failure the storage's offline state caused into the coded refusal
    /// (<see cref="DatabaseOfflineException"/>), or into
    /// <see cref="DatabaseTransactionCommitUnconfirmedException"/> when the work may survive the
    /// reopen: a storage commit record was written before its flush failed
    /// (<see cref="StorageOfflineException.CommitRecordWritten"/>), or the operation is a
    /// self-committing statement that had already committed a catalog change a reopened database
    /// shows. Both lead with <see cref="OfflineCode"/>. An unconfirmed commit that already has its
    /// own type is returned unchanged, and so is any other failure.
    /// </summary>
    /// <param name="error">The failure to translate.</param>
    /// <param name="selfCommitted">
    /// True for a self-committing statement (DDL) that committed at least one catalog change a
    /// reopened database shows (a published, altered or removed definition) before the failure:
    /// that part survives the reopen, so it is never reported as refused. A DDL statement that met
    /// the offline storage before it committed such a change passes false and is reported as
    /// refused, exactly as any other statement (#1272), even when it had durably committed work
    /// nothing can reach: a reserved table identity, or index trees no catalog entry describes.
    /// </param>
    /// <returns>The translated failure, or <paramref name="error"/> itself.</returns>
    internal Exception TranslateOffline(Exception error, bool selfCommitted = false)
    {
        if (error is DatabaseCorruptionException) { return error; }

        if (Assimalign.Cohesion.Database.Storage.StorageCorruptionException.Find(error) is { } corruption)
        {
            return DatabaseCorruptionException.Create(Name, corruption);
        }

        if (DatabaseFailure.Find<Assimalign.Cohesion.Database.Indexing.IndexCorruptionException>(error) is { } indexCorruption)
        {
            return DatabaseCorruptionException.Create(Name, indexCorruption, [new Types.Diagnostic
            { Code = "CS06041", Message = error.Message, Severity = Types.DiagnosticSeverity.Error }]);
        }

        if (error is DatabaseOfflineException or DatabaseTransactionCommitUnconfirmedException or TransactionCommitUnconfirmedException
            || StorageOfflineException.Find(error) is not { } offline)
        {
            return error;
        }

        return offline.CommitRecordWritten || selfCommitted
            ? DatabaseTransactionCommitUnconfirmedException.Create(OfflineCode, Name, offline)
            : DatabaseOfflineException.Create(OfflineCode, Name, OfflineError ?? offline);
    }

    internal static bool IsStorageFailure(Exception error) => DatabaseFailure.IsStorageFailure(error);

    // Offline/unconfirmed and area-wide corruption classifications take precedence over I/O.
    internal Exception TranslateFailure(Exception error, bool selfCommitted = false)
    {
        if (error is DatabaseException { Diagnostics: [{ Code: "CK06003" }, ..] }) { return error; }
        // A subsequent command on an aborted transaction keeps its refusal. The original
        // kernel abort can still identify a storage failure that took the database offline.
        if (error is DatabaseException { Diagnostics: [{ Code: SqlDatabaseTransaction.AbortedCode }, ..] }
            and not DatabaseTransactionAbortedException) { return error; }
        var translated = TranslateOffline(error, selfCommitted);
        if (!ReferenceEquals(translated, error)) { return translated; }
        if (error is DatabaseException { Diagnostics: [{ Code: "CS06041" }, ..] }) { return error; }
        return error switch
        {
            _ when DatabaseFailure.TranslateUndoFailure(error) is { } undo => undo,
            _ when DatabaseFailure.Find<TransactionUndoLimitException>(error) is { } limit =>
                new SqlExecutionException(SqlExecutionException.StatementMemoryBudgetCode,
                    string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.UndoLedgerLimit, limit.Message), innerException: error),
            _ when DatabaseFailure.IsStorageFailure(error) => new DatabaseException(error.Message, [new Types.Diagnostic
            { Code = "CS06041", Message = error.Message, Severity = Types.DiagnosticSeverity.Error }], error),
            _ => error,
        };
    }

    /// <summary>
    /// Translates the transaction kernel's unconfirmed commit into the area root's, its message led
    /// by <see cref="OfflineCode"/> as on every other unconfirmed path (owner decision 24 of
    /// 2026-10-06, #1272): an explicit transaction's commit and an auto-commit statement's.
    /// </summary>
    /// <param name="error">The kernel's unconfirmed commit, kept as the inner exception.</param>
    /// <returns>The exception to throw.</returns>
    internal DatabaseTransactionCommitUnconfirmedException CreateUnconfirmedCommit(TransactionCommitUnconfirmedException error)
        => DatabaseTransactionCommitUnconfirmedException.Create(OfflineCode, Name, error);

    /// <summary>
    /// Creates a new lightweight SQL session scoped to this database.
    /// </summary>
    /// <param name="cancellationToken">Observed before the session is created.</param>
    /// <returns>A new session.</returns>
    /// <exception cref="ObjectDisposedException">The database has been disposed.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was canceled before the session was created.</exception>
    /// <exception cref="DatabaseOfflineException">The database is offline (<c>CS04004</c>, #1243).</exception>
    public new async ValueTask<SqlDatabaseSession> CreateSessionAsync(CancellationToken cancellationToken = default)
        => (SqlDatabaseSession)await base.CreateSessionAsync(cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    protected override ValueTask<DatabaseSession> CreateSessionCoreAsync(CancellationToken cancellationToken)
    {
        ThrowIfOffline();

        var executor = new SqlQueryExecutor(_storage, _catalog, _indexManager, _definitions);
        var session = new SqlDatabaseSession(this, _coordinator, executor, _engine.ParserOptions);

        return new ValueTask<DatabaseSession>(session);
    }

    /// <summary>
    /// Creates the script runner's private session. Only this path stamps ownership
    /// and authorizes schema-owned DDL; ordinary sessions have no ownership bypass.
    /// </summary>
    internal SqlDatabaseSession CreateSchemaSession(string provisioningSchema, CancellationToken cancellationToken,
        TransactionSequence? ddlLockOwner = null)
    {
        // Test seam: retain one lock owner for parity/cost baselines and adjacent-FK lock probes.
        ThrowIfDisposed();
        ThrowIfOffline();
        cancellationToken.ThrowIfCancellationRequested();
        var executor = new SqlQueryExecutor(_storage, _catalog, _indexManager, _definitions);
        return new SqlDatabaseSession(this, _coordinator, executor, _engine.ParserOptions, provisioningSchema, ddlLockOwner)
        {
            StatementTimeout = TimeSpan.Zero,
            LockTimeout = TimeSpan.Zero,
        };
    }

    /// <inheritdoc />
    protected override void DisposeCore()
    {
        _catalog.CloseAllocation();
        TableReclamation.Stop();
        Maintenance.StopRewriteAsync().AsTask().GetAwaiter().GetResult();
        // Undo needs the storage. Even a failed abort must release the handles.
        try { _coordinator.DisposeAsync().AsTask().GetAwaiter().GetResult(); }
        finally { _storage.Dispose(); }
    }

    /// <inheritdoc />
    protected override async ValueTask DisposeAsyncCore()
    {
        _catalog.CloseAllocation();
        TableReclamation.Stop();
        await Maintenance.StopRewriteAsync().ConfigureAwait(false);
        try { await _coordinator.DisposeAsync().ConfigureAwait(false); }
        finally { await _storage.DisposeAsync().ConfigureAwait(false); }
    }

    /// <summary>
    /// Resolves the index manager's storage transaction for a context: the statement bracket
    /// the shared coordinator owns, with the area's pairing error at the engine boundary.
    /// </summary>
    /// <param name="coordinator">The transaction coordinator for the index.</param>
    /// <param name="context">The transaction an index mutation belongs to.</param>
    /// <returns>The context's current statement bracket.</returns>
    /// <exception cref="DatabaseException">No statement of the transaction is applying on this database.</exception>
    internal static StorageTransaction ResolveStatementBracket(TransactionCoordinator coordinator, TransactionContext context)
    {
        if (coordinator.TryGetStorageTransaction(context, out var transaction))
        {
            return transaction;
        }

        throw DatabaseException.CreateEngineFailure("CK04003",
            string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.ResolveStatementBracketDatabase, context.Sequence));
    }

    private sealed class DebugView
    {
        private readonly global::Assimalign.Cohesion.Database.Sql.SqlDatabase _target;

        public DebugView(global::Assimalign.Cohesion.Database.Sql.SqlDatabase value)
        {
            _target = value;
        }

        public global::Assimalign.Cohesion.Database.Sql.SqlDatabaseEngine Engine => _target.Engine;
        public global::Assimalign.Cohesion.Database.DatabaseName Name => _target.Name;
        public bool IsDisposed => _target.IsDisposed;
    }
}
