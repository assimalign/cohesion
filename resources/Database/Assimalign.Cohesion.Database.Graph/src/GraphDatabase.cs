using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Internal;
using Assimalign.Cohesion.Database.Graph.Internal;
using Assimalign.Cohesion.Database.Transactions;
using Assimalign.Cohesion.Database.Types;

using Assimalign.Cohesion.Database.Graph.Protocol;

namespace Assimalign.Cohesion.Database.Graph;

/// <summary>
/// A property-graph database: labeled nodes connected by typed, directed relationships, both
/// carrying properties.
/// </summary>
/// <remarks>
/// <para>
/// The catalog describes labels, relationship types, property keys and indexes. The transaction
/// coordinator binds each session to the database. Typed node and relationship operations run
/// as statements of that session, so a failure inside an explicit transaction aborts it (#1188).
/// </para>
/// <para>
/// Disposing the database outside the engine closes it for every session. The engine forgets
/// the instance when the close ends (#1289). A call to
/// <see cref="GraphDatabaseEngine.OpenDatabaseAsync(DatabaseName, System.Threading.CancellationToken)"/>
/// opens it again from its files, with its nodes and relationships, as a new instance. Until then
/// its workers skip it, so the engine stays <see cref="EngineState.Running"/>.
/// </para>
/// </remarks>
[global::System.Diagnostics.DebuggerDisplay("GraphDatabase {Name,nq}")]
[global::System.Diagnostics.DebuggerTypeProxy(typeof(global::Assimalign.Cohesion.Database.Graph.GraphDatabase.DebugView))]
public sealed partial class GraphDatabase : DatabaseInstance
{
    // The callback runs only after database composition has attached its current index manager.
    private ValueTask<long> PruneIndexesAsync(TransactionSequence bound, CancellationToken cancellationToken)
        => Store.PruneIndexesAsync(bound, cancellationToken);


    private readonly GraphDatabaseEngine _engine;

    /// <summary>
    /// Gets the statements that the sessions of this database share.
    /// </summary>
    internal DatabaseStatementCache<GraphStatement> Statements { get; } = new();

    /// <summary>
    /// Parses a text, or takes the statement that an earlier execution of the same text left.
    /// </summary>
    /// <param name="text">The text of the statement.</param>
    /// <returns>The statement, which has no error.</returns>
    internal GraphStatement ReadStatement(string text)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(text);
        bool keeps = text.Length <= DatabaseStatementCache<GraphStatement>.TextLimit;
        if (keeps && Statements.Find(text) is { } known) { return known; }
        var statement = GraphStatement.Parse(text, _engine.ParserOptions);
        GraphQueryRequest.ThrowIfInvalid(statement.Syntax);
        if (keeps) { Statements.Add(statement); }
        return statement;
    }

    // Per-database fault seam for the cleanup after a statement's commit.
    internal Action<TransactionContext>? BeforeSnapshotPinRelease { get; set; }
    internal Func<ValueTask>? BeforeTransactionEndAsync { get; set; }

    internal GraphDatabase(DatabaseName name, GraphDatabaseEngine engine, GraphStorage storage, bool recover)
        : base(name, engine)
    {
        _engine = engine;
        DataStorage = storage;
        Coordinator = new TransactionCoordinator(storage, storage.WriteAheadJournal, storage.Records,
            PruneIndexesAsync, engine.TempSpace, engine.EngineOptions.UndoLedgerLimit, engine.EngineOptions.UndoMemoryLimit);

        // A wait for the database writer lock ends when the database goes offline (#1268 review):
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

        var recovery = recover ? Coordinator.AnalyzeAndScrub() : null;
        Catalog = GraphCatalog.Open(storage, Coordinator, name.ToString());
        Store = GraphStore.Open(storage, Coordinator);
        Store.AnalyzeText = AnalyzeText;
        Store.ReadPointKey = (name, snapshot, record) =>
            Catalog.FindIndex(name, snapshot) is { Kind: GraphIndexKind.Point } index
                ? GraphPointCells.Member(index, record)
                : throw DatabaseException.CreateGraphFailure("CG06006", ErrorMessages.TextIndexKindInvalid);
        Store.ReadVector = (name, snapshot, record) =>
            Catalog.FindIndex(name, snapshot) is { Kind: GraphIndexKind.Vector } index
                ? GraphVectors.Member(index, record)
                : throw DatabaseException.CreateGraphFailure("CG06006", ErrorMessages.VectorIndexUnavailable);
        Store.IndexBuildStarted = owner => GraphDatabaseEventSource.Log.IndexBuildBegan(storage, owner);
        Store.IndexBuildStopped = (owner, succeeded) => GraphDatabaseEventSource.Log.IndexBuildEnded(storage, owner, succeeded);
        Store.IndexPagesReclaimed = (owner, pages) => GraphDatabaseEventSource.Log.PagesReclaimed(storage, owner, pages);
        Store.IndexPruning.Filled = engine.IndexMaintenanceSignal.Set;
        Store.Retirement.Started = owner => GraphDatabaseEventSource.Log.IndexReclamationStarted(storage, owner);
        Store.Retirement.Completed = (owner, pages) => GraphDatabaseEventSource.Log.IndexReclamationCompleted(storage, owner, pages);
        Store.Retirement.Failed = (owner, error) =>
        {
            if (!IsClosed && !IsOffline)
            {
                GraphDatabaseEventSource.Log.IndexReclamationFailed(storage, owner, error);
            }
        };
        Store.ReclamationCheckpointDue = () => engine.CheckpointNeededSignal.IsSet || storage.IsCheckpointDue(engine.EngineOptions.CheckpointInterval);
        if (recovery is not null)
        {
            // The stop closes the activity the start opened on this flow even when the recovery
            // throws; the root's failed open reports the failure itself.
            long recoveryStarted = GraphDatabaseEventSource.Log.IndexRecoveryStart(name, recovery.Aborted.Count);
            bool recovered = false;
            try
            {
                Store.RecoverIndexesAsync(recovery.Aborted).AsTask().GetAwaiter().GetResult();
                Coordinator.CompleteRecovery();
                recovered = true;
            }
            finally
            {
                GraphDatabaseEventSource.Log.IndexRecoveryStop(name, recovered, recoveryStarted);
            }
        }
    }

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

    // Runs inside the open of the storage, before recovery writes a page.
    internal static void EnsureFormats(DatabaseName name, GraphStorage storage)
    {
        try
        {
            GraphStore.EnsureIndexFormat(storage);
            GraphCatalog.EnsureFormat(storage);
        }
        catch (GraphCatalogException exception)
        {
            if (exception.Diagnostics is [{ Code: "CG06019" }, ..])
            {
                string message = string.Format(System.Globalization.CultureInfo.CurrentCulture,
                    ErrorMessages.DatabaseOpenRefused, name, exception.Message);
                throw new DatabaseException(message, [new Diagnostic
                { Code = "CG06019", Message = message, Severity = DiagnosticSeverity.Error }], exception);
            }
            throw new DatabaseException(exception.Message, exception.Diagnostics, exception);
        }
        catch (Exception exception) when (exception is Indexing.IndexFormatException or Assimalign.Cohesion.Database.Storage.StorageCorruptionException)
        {
            // The decoder's format diagnostic survives physical context without parsing text.
            const string formatCode = "CG06017";
            if (exception.InnerException is GraphRecordFormatException { Diagnostics: [{ Code: formatCode }, ..] })
            {
                string message = string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.DatabaseOpenRefused,
                    name, exception.Message);
                throw new DatabaseException(message, [new Diagnostic
                { Code = formatCode, Message = message, Severity = DiagnosticSeverity.Error }], exception);
            }
            string code = exception is Indexing.IndexFormatException
                ? Indexing.IndexFormatException.ErrorCode
                : Assimalign.Cohesion.Database.Storage.StorageCorruptionException.ErrorCode;
            throw DatabaseException.CreateEngineFailure(code,
                string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.DatabaseOpenRefused, name, exception.Message), exception);
        }

    }

    /// <summary>
    /// Gets the graph engine that owns this database.
    /// </summary>
    public new GraphDatabaseEngine Engine => _engine;

    /// <summary>
    /// Gets the data storage file set, for the engine's background workers.
    /// </summary>
    internal GraphStorage DataStorage { get; }

    /// <summary>
    /// Gets the database's transaction coordinator (the MVCC composition sessions bind to), for
    /// the engine's background workers and tests.
    /// </summary>
    internal TransactionCoordinator Coordinator { get; }

    /// <summary>
    /// Gets the database's catalog of labels, relationship types, property keys and indexes.
    /// </summary>
    internal GraphCatalog Catalog { get; }

    /// <summary>
    /// Gets the database's store of nodes, relationships, adjacency and property indexes.
    /// </summary>
    internal GraphStore Store { get; }

    /// <summary>
    /// The code that leads the message of every operation refused because the database is
    /// offline (#1243).
    /// </summary>
    internal const string OfflineCode = "CG06012";

    /// <summary>
    /// Gets whether a failed durable flush took the database offline.
    /// </summary>
    internal bool IsOffline => DataStorage.IsOffline;

    /// <summary>
    /// Gets whether the database's close has started: by the engine, or by a holder of the
    /// database (a session's <see cref="GraphDatabaseSession.Database"/> is the same instance).
    /// The engine keeps a database its holder is closing registered until the close ends, then
    /// forgets it; its workers skip it meanwhile.
    /// </summary>
    internal bool IsClosed => IsDisposed;

    /// <summary>
    /// Creates a new lightweight graph session scoped to this database.
    /// </summary>
    /// <param name="cancellationToken">Observed before the session is created.</param>
    /// <returns>A new session.</returns>
    /// <exception cref="ObjectDisposedException">The database has been disposed.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was canceled.</exception>
    /// <exception cref="DatabaseOfflineException">The database is offline (<c>CG06012</c>, #1243).</exception>
    public new async ValueTask<GraphDatabaseSession> CreateSessionAsync(CancellationToken cancellationToken = default)
        => (GraphDatabaseSession)await base.CreateSessionAsync(cancellationToken).ConfigureAwait(false);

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
    /// check, for the model's sessions, statements and engine.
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
        if (error is DatabaseCorruptionException) { return error; }

        if (Assimalign.Cohesion.Database.Storage.StorageCorruptionException.Find(error) is { } corruption)
        {
            return DatabaseCorruptionException.Create(Name, corruption);
        }

        if (DatabaseFailure.Find<Assimalign.Cohesion.Database.Indexing.IndexCorruptionException>(error) is { } indexCorruption)
        {
            return DatabaseCorruptionException.Create(Name, indexCorruption, [new Types.Diagnostic
            { Code = "CG06006", Message = error.Message, Severity = Types.DiagnosticSeverity.Error }]);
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
    /// Creates a node with the specified labels and properties.
    /// </summary>
    /// <param name="session">The session the write executes in.</param>
    /// <param name="labels">The labels applied to the node.</param>
    /// <param name="properties">The node's properties, or null for none.</param>
    /// <param name="cancellationToken">Cancellation token for the operation.</param>
    /// <returns>The created node.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="session"/> or <paramref name="labels"/> or one of its labels is null.</exception>
    /// <exception cref="ArgumentException">A label is empty or whitespace.</exception>
    /// <exception cref="ObjectDisposedException">The database has been disposed.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was canceled.</exception>
    /// <exception cref="DatabaseException">
    /// The session belongs to another database (<c>CG07005</c>), it is closed, another statement
    /// holds it, its transaction refuses statements (<c>CG04007</c>), or the write failed (a
    /// property that does not match the graph definition, <c>CG03003</c>, or an omitted implied
    /// label required by a node type, <c>CG03012</c>, a closed type refuses the node or token discovery, <c>CG03014</c>, or work/memory is exhausted, <c>CG05004</c>/<c>CG05020</c>).
    /// </exception>
    /// <exception cref="DatabaseOfflineException">The database is offline (<c>CG06012</c>, #1243).</exception>
    /// <exception cref="DatabaseTransactionAbortedException">The graph catalog changed since the transaction's snapshot (retryable).</exception>
    /// <exception cref="DatabaseTransactionCommitUnconfirmedException">An autocommit statement's commit record could not be confirmed durable.</exception>
    public ValueTask<GraphNode> CreateNodeAsync(GraphDatabaseSession session, IReadOnlyList<string> labels,
        IReadOnlyDictionary<string, object?>? properties = null, CancellationToken cancellationToken = default)
    {
        RequireOwnSession(session);
        // Argument validation runs before the statement starts, so it never aborts an explicit
        // transaction. The catalog rejects the same names inside the statement.
        ArgumentNullException.ThrowIfNull(labels);
        foreach (string label in labels)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(label, nameof(labels));
        }
        return RunAsync(session, operation => CreateNodeCoreAsync(operation, labels, properties, cancellationToken), cancellationToken);
    }

    /// <summary>
    /// Reads a node by identity.
    /// </summary>
    /// <param name="session">The session the read executes in.</param>
    /// <param name="id">The node identity.</param>
    /// <param name="cancellationToken">Cancellation token for the operation.</param>
    /// <returns>The node, or null when no visible node has the identity.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="session"/> is null.</exception>
    /// <exception cref="ObjectDisposedException">The database has been disposed.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was canceled.</exception>
    /// <exception cref="DatabaseException">
    /// The session belongs to another database (<c>CG07005</c>), it is closed, another statement
    /// holds it, or its transaction refuses statements (<c>CG04007</c>).
    /// </exception>
    /// <exception cref="DatabaseOfflineException">The database is offline (<c>CG06012</c>, #1243).</exception>
    public ValueTask<GraphNode?> GetNodeAsync(GraphDatabaseSession session, GraphNodeId id, CancellationToken cancellationToken = default)
        => RunAsync(RequireOwnSession(session), operation => new ValueTask<GraphNode?>(
            Store.FindNode(id.Value, operation.Context.Snapshot) is { } node ? Materialize(node) : null), cancellationToken);

    /// <summary>
    /// Deletes a node and its attached relationships.
    /// </summary>
    /// <param name="session">The session the delete executes in.</param>
    /// <param name="id">The node identity.</param>
    /// <param name="cancellationToken">Cancellation token for the operation.</param>
    /// <returns>True when a node was deleted; false when none was visible.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="session"/> is null.</exception>
    /// <exception cref="ObjectDisposedException">The database has been disposed.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was canceled.</exception>
    /// <exception cref="DatabaseException">
    /// The session belongs to another database (<c>CG07005</c>), it is closed, another statement
    /// holds it, its transaction refuses statements (<c>CG04007</c>), the text-index work/memory budget
    /// is exhausted (<c>CG05004</c>/<c>CG05020</c>), or the delete failed.
    /// </exception>
    /// <exception cref="DatabaseOfflineException">The database is offline (<c>CG06012</c>, #1243).</exception>
    /// <exception cref="DatabaseTransactionAbortedException">The node or one of its relationships changed since the transaction's snapshot (retryable).</exception>
    /// <exception cref="DatabaseTransactionCommitUnconfirmedException">An autocommit statement's commit record could not be confirmed durable.</exception>
    public ValueTask<bool> DeleteNodeAsync(GraphDatabaseSession session, GraphNodeId id, CancellationToken cancellationToken = default)
        => RunAsync(RequireOwnSession(session), async operation =>
        {
            await LockWriterAsync(operation, cancellationToken).ConfigureAwait(false);
            bool found = Store.FindNode(id.Value, operation.Context.Snapshot) is not null;
            if (Store.HasBudgetedIndexes)
            {
                var budget = operation.EnsureQueryBudget();
                using var memory = new GraphMemoryOwner(budget.Memory);
                await Store.DeleteNodeAsync(id.Value, true, operation.Context, cancellationToken, budget.Consume, memory.Add).ConfigureAwait(false);
            }
            else { await Store.DeleteNodeAsync(id.Value, true, operation.Context, cancellationToken, visit: null, reserve: null).ConfigureAwait(false); }
            return found;
        }, cancellationToken);

    /// <summary>
    /// Creates a typed, directed relationship between two nodes.
    /// </summary>
    /// <param name="session">The session the write executes in.</param>
    /// <param name="from">The origin node.</param>
    /// <param name="to">The target node.</param>
    /// <param name="type">The relationship type.</param>
    /// <param name="properties">The relationship's properties, or null for none.</param>
    /// <param name="cancellationToken">Cancellation token for the operation.</param>
    /// <returns>The created relationship.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="session"/> or <paramref name="type"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="type"/> is empty or whitespace.</exception>
    /// <exception cref="ObjectDisposedException">The database has been disposed.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was canceled.</exception>
    /// <exception cref="DatabaseException">
    /// Either endpoint node does not exist, or a property does not match the graph definition
    /// (both <c>CG03003</c>), endpoint labels violate the declared edge type (<c>CG03013</c>), or the closed type refuses the edge or token discovery (<c>CG03014</c>);
    /// the session belongs to another database (<c>CG07005</c>), it is
    /// closed, another statement holds it, or its transaction refuses statements (<c>CG04007</c>).
    /// </exception>
    /// <exception cref="DatabaseOfflineException">The database is offline (<c>CG06012</c>, #1243).</exception>
    /// <exception cref="DatabaseTransactionAbortedException">The graph catalog or an endpoint changed since the transaction's snapshot (retryable).</exception>
    /// <exception cref="DatabaseTransactionCommitUnconfirmedException">An autocommit statement's commit record could not be confirmed durable.</exception>
    public ValueTask<GraphRelationship> CreateRelationshipAsync(GraphDatabaseSession session, GraphNodeId from, GraphNodeId to,
        string type, IReadOnlyDictionary<string, object?>? properties = null, CancellationToken cancellationToken = default)
    {
        RequireOwnSession(session);
        // Argument validation runs before the statement starts, so it never aborts an explicit transaction.
        ArgumentException.ThrowIfNullOrWhiteSpace(type);
        return RunAsync(session, operation => CreateRelationshipCoreAsync(operation, from, to, type, properties, cancellationToken), cancellationToken);
    }

    /// <summary>
    /// Deletes a relationship by identity.
    /// </summary>
    /// <param name="session">The session the delete executes in.</param>
    /// <param name="id">The relationship identity.</param>
    /// <param name="cancellationToken">Cancellation token for the operation.</param>
    /// <returns>True when a relationship was deleted; false when none was visible.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="session"/> is null.</exception>
    /// <exception cref="ObjectDisposedException">The database has been disposed.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was canceled.</exception>
    /// <exception cref="DatabaseException">
    /// The session belongs to another database (<c>CG07005</c>), it is closed, another statement
    /// holds it, its transaction refuses statements (<c>CG04007</c>), or the delete failed.
    /// </exception>
    /// <exception cref="DatabaseOfflineException">The database is offline (<c>CG06012</c>, #1243).</exception>
    /// <exception cref="DatabaseTransactionAbortedException">The relationship changed since the transaction's snapshot (retryable).</exception>
    /// <exception cref="DatabaseTransactionCommitUnconfirmedException">An autocommit statement's commit record could not be confirmed durable.</exception>
    public ValueTask<bool> DeleteRelationshipAsync(GraphDatabaseSession session, GraphRelationshipId id, CancellationToken cancellationToken = default)
        => RunAsync(RequireOwnSession(session), async operation =>
        {
            await LockWriterAsync(operation, cancellationToken).ConfigureAwait(false);
            bool found = Store.FindRelationship(id.Value, operation.Context.Snapshot) is not null;
            if (Store.HasSearchIndexes)
            {
                var budget = operation.EnsureQueryBudget();
                using var memory = new GraphMemoryOwner(budget.Memory);
                await Store.DeleteRelationshipAsync(id.Value, operation.Context, cancellationToken, budget.Consume, memory.Add).ConfigureAwait(false);
            }
            else { await Store.DeleteRelationshipAsync(id.Value, operation.Context, cancellationToken, visit: null, reserve: null).ConfigureAwait(false); }
            return found;
        }, cancellationToken);

    /// <summary>
    /// Traverses the graph from a starting node, streaming visited nodes. The traversal runs as one
    /// statement in one snapshot when the enumeration starts; the nodes are then yielded.
    /// </summary>
    /// <param name="session">The session the traversal executes in.</param>
    /// <param name="traversal">The traversal specification.</param>
    /// <param name="cancellationToken">Cancellation token for the operation.</param>
    /// <returns>An async sequence of visited nodes, excluding the start node.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="session"/> is null.</exception>
    /// <exception cref="ObjectDisposedException">The database has been disposed.</exception>
    /// <exception cref="OperationCanceledException">
    /// <paramref name="cancellationToken"/> was canceled, while the traversal runs or while its
    /// nodes are yielded.
    /// </exception>
    /// <exception cref="DatabaseException">
    /// The traversal's depth or direction is invalid (<c>CG05001</c>); the session belongs to
    /// another database (<c>CG07005</c>), it is closed (also while the nodes are yielded), another
    /// statement holds it, its transaction refuses statements (<c>CG04007</c>), a query limit is
    /// invalid (<c>CG08021</c>), or retained memory / physical work exhausts the configured
    /// ceiling (<c>CG05020</c> / <c>CG05004</c>). Default work is capped at 1,000,000 units.
    /// </exception>
    /// <exception cref="DatabaseOfflineException">The database is offline (<c>CG06012</c>, #1243).</exception>
    public async IAsyncEnumerable<GraphNode> TraverseAsync(GraphDatabaseSession session, GraphTraversal traversal,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        RequireOwnSession(session);
        if (traversal.MaxDepth < 0 || !Enum.IsDefined(traversal.Direction))
        {
            throw DatabaseException.CreateEngineFailure("CG05001", ErrorMessages.GraphDatabaseTraverseAsyncDatabase);
        }
        // Materialize in one statement snapshot, then release the transaction.
        // Each node is visited once; the start is seeded as visited and never emitted.
        var nodes = await RunAsync(session, async operation =>
        {
            var budget = session.StartQueryBudget(operation, traversal.Limits);
            using var memory = new GraphMemoryOwner(budget.Memory);
            memory.Add(1024);
            var result = new List<GraphNode>();
            IReadOnlyCollection<Guid>? types = traversal.RelationshipType is { } name
                ? Catalog.FindRelationshipType(name, operation.Context.Snapshot) is { } type ? new[] { type.Id } : [] : null;
            var direction = traversal.Direction switch
            {
                GraphDirection.Outgoing => GraphIncidentDirection.Outgoing,
                GraphDirection.Incoming => GraphIncidentDirection.Incoming,
                _ => GraphIncidentDirection.Both,
            };
            var visited = new HashSet<ulong> { traversal.Start.Value };
            var queue = new Queue<(ulong Id, int Depth)>();
            budget.Consume();
            if (Store.FindNode(traversal.Start.Value, operation.Context.Snapshot) is not null)
            {
                queue.Enqueue((traversal.Start.Value, 0));
            }
            while (queue.TryDequeue(out var current))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (current.Depth >= traversal.MaxDepth) { continue; }
                await foreach (var relationship in operation.Updates.StreamIncidentAsync(current.Id, direction, types,
                    cancellationToken, budget).ConfigureAwait(false))
                {
                    bool outgoing = relationship.SourceId == current.Id;
                    ulong next = outgoing ? relationship.TargetId : relationship.SourceId;
                    if (visited.Add(next))
                    {
                        memory.Add(80); // Identity set and queue capacity, including invisible targets.
                        if (Store.FindNode(next, operation.Context.Snapshot) is { } node)
                        {
                            var materialized = Materialize(node);
                            memory.Add(32);
                            memory.RetainValue(materialized, cancellationToken);
                            budget.ConsumeViable();
                            result.Add(materialized);
                            if (current.Depth + 1 < traversal.MaxDepth) { queue.Enqueue((next, current.Depth + 1)); }
                        }
                    }
                }
            }
            return result;
        }, cancellationToken).ConfigureAwait(false);
        foreach (var node in nodes)
        {
            cancellationToken.ThrowIfCancellationRequested();
            session.ThrowIfNotOpen();
            yield return node;
        }
    }

    /// <summary>
    /// Checks that a typed operation's session is open and belongs to this database, before the
    /// operation's statement starts.
    /// </summary>
    /// <param name="session">The session the caller passed.</param>
    /// <returns><paramref name="session"/>.</returns>
    /// <exception cref="ObjectDisposedException">The database has been disposed.</exception>
    /// <exception cref="ArgumentNullException"><paramref name="session"/> is null.</exception>
    /// <exception cref="DatabaseException">The session belongs to another database, or it is closed.</exception>
    internal GraphDatabaseSession RequireOwnSession(GraphDatabaseSession session)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(session);
        if (!ReferenceEquals(session.Database, this))
        {
            throw DatabaseException.CreateEngineFailure("CG07005", ErrorMessages.DatabaseRequireOwnSessionDatabase);
        }
        session.ThrowIfNotOpen();
        return session;
    }

    internal async ValueTask<GraphNode> CreateNodeCoreAsync(GraphOperation operation, IReadOnlyList<string> labels,
        IReadOnlyDictionary<string, object?>? properties, CancellationToken token)
    {
        await LockWriterAsync(operation, token).ConfigureAwait(false);
        if (Catalog.ClosedEndpoints is not null)
        {
            operation.EnsureQueryBudget();
            operation.Updates.Charge(32L + 8L * labels.Count);
            labels = labels.ToArray();
            properties = CopyClosedProperties(operation, properties);
            properties = GraphNumberAssignment.Assign(operation, labels, null, properties);
            ValidateClosedNodeWrite(operation, labels, properties, false, token);
        }
        else
        {
            properties = GraphNumberAssignment.Assign(operation, labels, null, properties);
            await ValidateOpenNodeAsync(operation, labels, properties, token).ConfigureAwait(false);
        }
        if (Store.HasBudgetedIndexes)
        {
            var budget = operation.EnsureQueryBudget();
            using var memory = new GraphMemoryOwner(budget.Memory);
            if (Store.HasVectorIndexes) { memory.Add(GraphStore.VectorWorkspace); }
            return Materialize(await Store.CreateNodeAsync(new StoredGraphNode((ulong)DataStorage.ReserveTransactionSequence(), labels, properties ?? new Dictionary<string, object?>()),
                NodeLabelIds(labels, operation), operation.Context, token, budget.Consume, memory.Add).ConfigureAwait(false));
        }
        return Materialize(await Store.CreateNodeAsync(new StoredGraphNode((ulong)DataStorage.ReserveTransactionSequence(), labels, properties ?? new Dictionary<string, object?>()),
            NodeLabelIds(labels, operation), operation.Context, token, visit: null, reserve: null).ConfigureAwait(false));
    }

    internal IReadOnlyDictionary<string, Guid> NodeLabelIds(IReadOnlyList<string> labels, GraphOperation operation)
        => labels.Distinct(StringComparer.Ordinal).ToDictionary(label => label,
            label => Catalog.FindLabel(label, operation.Context.Snapshot)!.Value.Id, StringComparer.Ordinal);

    internal ValueTask ValidateNodeAsync(GraphOperation operation, IReadOnlyList<string> labels,
        IReadOnlyDictionary<string, object?>? properties, CancellationToken token, bool deferRequired = false)
    {
        if (Catalog.ClosedEndpoints is null) { return ValidateOpenNodeAsync(operation, labels, properties, token, deferRequired); }
        ValidateClosedNodeWrite(operation, labels, properties, deferRequired, token);
        return ValueTask.CompletedTask;
    }

    private async ValueTask ValidateOpenNodeAsync(GraphOperation operation, IReadOnlyList<string> labels,
        IReadOnlyDictionary<string, object?>? properties, CancellationToken token, bool deferRequired = false)
    {
        if (labels.Count == 0 && properties is not null)
        {
            foreach (var property in properties)
            { await Catalog.DiscoverPropertyKeyAsync(property.Key, operation.Context, token).ConfigureAwait(false); }
        }
        foreach (string label in labels)
        {
            var latest = LatestSnapshot(operation.Context);
            var nodeType = Catalog.GetNodeTypeForWrite(label, operation.Context.Snapshot, latest);
            if (nodeType is not null) { ValidateNodeType(nodeType, labels, properties, deferRequired, existingData: false); }
            var metadata = Catalog.FindLabel(label, operation.Context.Snapshot);
            if (metadata != Catalog.FindLabel(label, latest)) { DatabaseTransactionAbortedException.ThrowGraphConflict(); }
            if (metadata is null)
            {
                metadata = new GraphLabelMetadata(Guid.NewGuid(), label);
                await Catalog.SaveLabelAsync(metadata.Value, operation.Context, token).ConfigureAwait(false);
            }
            await ValidatePropertiesAsync(metadata.Value.Id, label, properties, operation, token, deferRequired).ConfigureAwait(false);
        }
    }

    internal static void ValidateNodeType(GraphNodeTypeDeclaration type, IReadOnlyList<string> labels,
        IReadOnlyDictionary<string, object?>? properties, bool deferRequired, bool existingData)
    {
        if (!deferRequired)
        {
            foreach (string label in type.ImpliedLabels)
            {
                if (!labels.Contains(label, StringComparer.Ordinal))
                {
                    throw DatabaseException.CreateGraphFailure(existingData ? "CG03010" : "CG03012",
                        string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.GraphImpliedLabelMissing, type.IdentifyingLabel, label));
                }
            }
        }
        foreach (var property in type.Properties)
        {
            GraphNumberAssignment.Validate(properties, type.IdentifyingLabel, property.Name, property.Type, !deferRequired && property.Required);
        }
    }

    internal async ValueTask<GraphRelationship> CreateRelationshipCoreAsync(GraphOperation operation, GraphNodeId from, GraphNodeId to,
        string type, IReadOnlyDictionary<string, object?>? properties, CancellationToken token)
    {
        await LockWriterAsync(operation, token).ConfigureAwait(false);
        GraphEdgeTypeDeclaration? edgeType;
        Guid typeId;
        if (Catalog.ClosedEndpoints is not null)
        {
            properties = CopyClosedProperties(operation, properties);
            properties = GraphNumberAssignment.Assign(operation, null, type, properties);
            typeId = ValidateClosedEdgeWrite(operation, type, properties, false, null, null, token, out edgeType, from, to);
        }
        else
        {
            properties = GraphNumberAssignment.Assign(operation, null, type, properties);
            edgeType = Catalog.GetEdgeTypeForWrite(type, operation.Context.Snapshot, LatestSnapshot(operation.Context));
            if (edgeType is not null)
            {
                var latest = LatestSnapshot(operation.Context);
                var source = Store.FindNode(from.Value, latest);
                var target = from == to ? source : Store.FindNode(to.Value, latest);
                if (source is { } first && target is { } last)
                { ValidateEdgeType(edgeType, first.Labels, last.Labels, properties, false, false); }
            }
            typeId = await ValidateOpenRelationshipAsync(operation, type, properties, token, edgeType).ConfigureAwait(false);
        }
        Action<StoredGraphNode, StoredGraphNode>? validate = edgeType is null ? null : EdgeEndpointValidator(edgeType, properties);
        if (Store.HasSearchIndexes)
        {
            var budget = operation.EnsureQueryBudget();
            using var memory = new GraphMemoryOwner(budget.Memory);
            if (Store.HasVectorIndexes) { memory.Add(GraphStore.VectorWorkspace); }
            return Materialize(await Store.CreateRelationshipAsync(new StoredGraphRelationship((ulong)DataStorage.ReserveTransactionSequence(),
                from.Value, to.Value, type, properties ?? new Dictionary<string, object?>()), typeId, operation.Context, token, validate,
                budget.Consume, memory.Add).ConfigureAwait(false));
        }
        return Materialize(await Store.CreateRelationshipAsync(new StoredGraphRelationship((ulong)DataStorage.ReserveTransactionSequence(), from.Value, to.Value, type, properties ?? new Dictionary<string, object?>()), typeId, operation.Context, token, validate).ConfigureAwait(false));
    }

    internal ValueTask<Guid> ValidateRelationshipAsync(GraphOperation operation, string type,
        IReadOnlyDictionary<string, object?>? properties, CancellationToken token, bool deferRequired = false,
        IReadOnlyList<string>? sourceLabels = null, IReadOnlyList<string>? targetLabels = null)
    {
        if (Catalog.ClosedEndpoints is not null)
        {
            return new ValueTask<Guid>(ValidateClosedEdgeWrite(operation, type, properties, deferRequired,
                sourceLabels, targetLabels, token, out _));
        }
        var edgeType = Catalog.GetEdgeTypeForWrite(type, operation.Context.Snapshot, LatestSnapshot(operation.Context));
        return ValidateOpenRelationshipAsync(operation, type, properties, token, edgeType, deferRequired, sourceLabels, targetLabels);
    }

    private async ValueTask<Guid> ValidateOpenRelationshipAsync(GraphOperation operation, string type,
        IReadOnlyDictionary<string, object?>? properties, CancellationToken token, GraphEdgeTypeDeclaration? edgeType,
        bool deferRequired = false, IReadOnlyList<string>? sourceLabels = null, IReadOnlyList<string>? targetLabels = null)
    {
        if (edgeType is not null)
        {
            if (sourceLabels is not null && targetLabels is not null)
            { ValidateEdgeType(edgeType, sourceLabels, targetLabels, properties, deferRequired, false); }
            else { ValidateEdgeProperties(edgeType, properties, deferRequired); }
        }
        var metadata = Catalog.FindRelationshipType(type, operation.Context.Snapshot);
        if (metadata != Catalog.FindRelationshipType(type, LatestSnapshot(operation.Context))) { DatabaseTransactionAbortedException.ThrowGraphConflict(); }
        if (metadata is null)
        {
            metadata = new GraphRelationshipTypeMetadata(Guid.NewGuid(), type);
            await Catalog.SaveRelationshipTypeAsync(metadata.Value, operation.Context, token).ConfigureAwait(false);
        }
        await ValidatePropertiesAsync(metadata.Value.Id, type, properties, operation, token, deferRequired).ConfigureAwait(false);
        return metadata.Value.Id;
    }

    internal static Action<StoredGraphNode, StoredGraphNode> EdgeEndpointValidator(GraphEdgeTypeDeclaration type, IReadOnlyDictionary<string, object?>? properties)
        => (source, target) => ValidateEdgeType(type, source.Labels, target.Labels, properties, false, false);

    internal static void ValidateEdgeType(GraphEdgeTypeDeclaration type, IReadOnlyList<string> sourceLabels,
        IReadOnlyList<string> targetLabels, IReadOnlyDictionary<string, object?>? properties, bool deferRequired, bool existingData)
    {
        // An empty endpoint label matches any node.
        if (!deferRequired && ((type.SourceLabel.Length != 0 && !sourceLabels.Contains(type.SourceLabel, StringComparer.Ordinal))
            || (type.TargetLabel.Length != 0 && !targetLabels.Contains(type.TargetLabel, StringComparer.Ordinal))))
        { throw DatabaseException.CreateGraphFailure(existingData ? "CG03010" : "CG03013", EndpointViolation(type)); }
        ValidateEdgeProperties(type, properties, deferRequired);
    }

    // The message names only the endpoints that have a label.
    private static string EndpointViolation(GraphEdgeTypeDeclaration type)
        => (type.SourceLabel.Length, type.TargetLabel.Length) switch
        {
            (0, _) => string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.GraphEdgeTargetViolation,
                type.RelationshipType, type.TargetLabel),
            (_, 0) => string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.GraphEdgeSourceViolation,
                type.RelationshipType, type.SourceLabel),
            _ => string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.GraphEdgeEndpointViolation,
                type.RelationshipType, type.SourceLabel, type.TargetLabel),
        };

    private static void ValidateEdgeProperties(GraphEdgeTypeDeclaration type, IReadOnlyDictionary<string, object?>? properties,
        bool deferRequired)
    {
        foreach (var property in type.Properties)
        {
            GraphNumberAssignment.Validate(properties, type.RelationshipType, property.Name, property.Type, !deferRequired && property.Required);
        }
    }

    internal static GraphNode Materialize(StoredGraphNode node) => new(new GraphNodeId(node.Id), node.Labels, node.Properties);
    internal static GraphRelationship Materialize(StoredGraphRelationship relationship)
        => new(new GraphRelationshipId(relationship.Id), relationship.Type, new GraphNodeId(relationship.SourceId), new GraphNodeId(relationship.TargetId), relationship.Properties);

    private async ValueTask ValidatePropertiesAsync(Guid definition, string owner, IReadOnlyDictionary<string, object?>? properties, GraphOperation operation, CancellationToken token, bool deferRequired = false)
    {
        ValidateConstraints(definition, owner, properties, operation, deferRequired);
        if (properties is null) { return; }
        foreach (var property in properties)
        {
            if (!Catalog.HasPropertyKey(definition, property.Key, operation.Context.Snapshot))
            {
                await Catalog.SavePropertyKeyAsync(new GraphPropertyKeyMetadata(definition, property.Key), operation.Context, token).ConfigureAwait(false);
            }
        }
    }

    private void ValidateConstraints(Guid definition, string owner,
        IReadOnlyDictionary<string, object?>? properties, GraphOperation operation, bool deferRequired)
    {
        var rules = Catalog.GetConstraints(definition, operation.Context.Snapshot);
        if (!rules.SequenceEqual(Catalog.GetConstraints(definition, LatestSnapshot(operation.Context)))) { DatabaseTransactionAbortedException.ThrowGraphConflict(); }
        foreach (var rule in rules)
        {
            GraphNumberAssignment.Validate(properties, owner, rule.PropertyKey, rule.Type, !deferRequired && rule.Type is null);
        }
    }

    internal static DatabaseType TypeOf(object? value) => value switch
    {
        null => DatabaseType.Null, bool => DatabaseType.Boolean, sbyte => DatabaseType.Int8,
        byte or short => DatabaseType.Int16, ushort or int => DatabaseType.Int32, uint or long => DatabaseType.Int64,
        float => DatabaseType.Float32, double => DatabaseType.Float64, decimal or ulong => DatabaseType.Decimal,
        string => DatabaseType.String,
        DatabaseVector => DatabaseType.Vector, GraphPoint => DatabaseType.Geometry,
        DatabaseGeometry or DatabaseGeography or Array => throw DatabaseException.CreateGraphFailure("CG03003", ErrorMessages.PropertyKindUnsupported),
        _ => throw DatabaseException.CreateEngineFailure("CG03003", ErrorMessages.GraphDatabaseTypeOfDatabase),
    };

    /// <inheritdoc />
    protected override ValueTask<DatabaseSession> CreateSessionCoreAsync(CancellationToken cancellationToken)
    {
        ThrowIfOffline();
        return new ValueTask<DatabaseSession>(new GraphDatabaseSession(this));
    }

    private sealed class DebugView
    {
        private readonly global::Assimalign.Cohesion.Database.Graph.GraphDatabase _target;

        public DebugView(global::Assimalign.Cohesion.Database.Graph.GraphDatabase value)
        {
            _target = value;
        }

        public global::Assimalign.Cohesion.Database.Graph.GraphDatabaseEngine Engine => _target.Engine;
        public global::Assimalign.Cohesion.Database.DatabaseName Name => _target.Name;
    }
}
