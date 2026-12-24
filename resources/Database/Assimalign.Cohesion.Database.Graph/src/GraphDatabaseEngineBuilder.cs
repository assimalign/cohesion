using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Graph.Internal;

namespace Assimalign.Cohesion.Database.Graph;

/// <summary>
/// Composes one graph engine: its options, the databases it declares, and its deferred worker
/// and server factories, for one construction attempt that provisions every declared
/// database before it returns.
/// </summary>
/// <remarks>
/// <para>
/// <b>The engine level</b> of the three composition levels (B3 of the engine extensibility design,
/// the SQL builder's shape). The engine name is written once, as the first argument of
/// <see cref="GraphDatabaseEngine.CreateBuilder(string)"/> or the <c>AddGraphEngine</c> verb. The engine's
/// settings are <see cref="Options"/>, values only, which <see cref="BuildAsync"/> copies, so a later
/// change cannot reach the running engine. The builder holds no container, configuration binding or
/// <see cref="IServiceProvider"/>.
/// </para>
/// <para>
/// <b>The build runs fixed phases</b>, each seeing only what earlier phases produced: (1) the options
/// are copied and checked and all named scripts are parsed before anything is created;
/// (2) the engine is created and its
/// built-in workers start; (3) the <see cref="AddWorker"/> products are attached, then the
/// <see cref="AddServer(Action{GraphDatabaseServerOptions})"/> and
/// <see cref="AddServer(Func{GraphDatabaseEngine, DatabaseServer})"/> products (servers are created
/// stopped), and composition is frozen; (4) each
/// declared database is provisioned in declaration order; (5) the
/// engine is returned. A failure in phases 2 to 4 disposes the engine, with its servers, workers and
/// open databases, before the build throws.
/// </para>
/// <para>
/// Worker and server factories run after the engine exists, in registration order (every worker
/// before every server), and each receives the typed engine; a factory runs only when its product
/// is attached, so it sees the products attached before it. The products belong to the engine. The
/// engine refuses a worker whose name another worker of the engine has (ordinal, ignoring case; the
/// built-in workers are named <c>{engine}/{role}</c>), a product a factory returned twice, and a
/// server that fronts another engine. A worker's blank name is refused by the worker's own
/// constructor, inside its factory.
/// </para>
/// <para>
/// The builder supports one build attempt: a second, and any change after the first has begun,
/// throws <see cref="InvalidOperationException"/>, except a change to <see cref="Options"/>, a
/// plain options object, which no longer reaches the engine.
/// </para>
/// <para>
/// <b>Shape (concrete-types plan, D5, phase 4, #1260).</b> Sealed, with an internal constructor:
/// <see cref="GraphDatabaseEngine.CreateBuilder"/> and the <c>AddGraphEngine</c> composition verb
/// create it. It replaces the former <c>IGraphDatabaseEngineBuilder</c> interface, and its
/// factories are typed over the graph engine instead of the root interfaces. The properties
/// that mirrored the options type were replaced by <see cref="Options"/> in B3.
/// </para>
/// </remarks>
// Deviates from the repo interface-first rule per design decision: Database engines are concrete-first — abstract bases with protected cores and sealed model leaves (owner, 2026-10-04; database-area.md).
[global::System.Diagnostics.DebuggerDisplay("GraphDatabaseEngineBuilder {Name,nq}")]
[global::System.Diagnostics.DebuggerTypeProxy(typeof(global::Assimalign.Cohesion.Database.Graph.GraphDatabaseEngineBuilder.DebugView))]
public sealed class GraphDatabaseEngineBuilder
{
    private readonly DatabaseEngineBuilderState<GraphDatabaseEngine> _state;
    private readonly GraphDatabaseEngineOptions _options = new();
    private readonly List<GraphDatabaseBuilder> _databases = [];

    /// <summary>Initializes a builder for the engine of that name.</summary>
    /// <param name="name">The engine name.</param>
    /// <exception cref="ArgumentNullException"><paramref name="name"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="name"/> is empty or white space.</exception>
    internal GraphDatabaseEngineBuilder(string name)
    {
        _state = new(name, GraphDatabaseEngine.ModelName);
        Functions = new GraphFunctionCollection(_state.EnsureMutable);
    }

    /// <summary>
    /// Gets the engine name: the first argument of <c>AddGraphEngine</c> or
    /// <see cref="GraphDatabaseEngine.CreateBuilder(string)"/>, written once (owner decision 52 of
    /// 2026-10-09).
    /// </summary>
    public string Name => _state.Name;

    /// <summary>
    /// Gets the engine's settings: storage, durability, checkpoints, worker cadences and limits.
    /// </summary>
    /// <remarks>
    /// Values only, with no engine name: the engine is <see cref="Name"/>. <see cref="BuildAsync"/>
    /// checks them and keeps a copy, so a change made after the build began never reaches the
    /// engine.
    /// </remarks>
    public GraphDatabaseEngineOptions Options => _options;

    /// <summary>Gets native and developer functions, mutable until this builder begins its one build attempt.</summary>
    public GraphFunctionCollection Functions { get; }

    /// <summary>
    /// Declares a database the engine owns. The build provisions databases in declaration
    /// order after attaching workers and servers. By default it creates missing databases.
    /// </summary>
    /// <param name="name">The database name, written once.</param>
    /// <param name="configure">Configures provisioning at this call. If it throws, this declaration is discarded.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="name"/> is null.</exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="name"/> is empty or white space, or breaks the database-name rule (1 to 128 ASCII
    /// letters, digits, <c>_</c>, <c>-</c> and <c>.</c>; no leading, trailing or doubled dot; no Windows
    /// device name; the database's files live in a directory named for it): refused here, before
    /// anything is created.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    /// A build was attempted, or the engine already declares a database of that name (ignoring case,
    /// as database names compare).
    /// </exception>
    /// <remarks>
    /// The declaration owns the database: the built engine refuses to drop it
    /// (<see cref="DatabaseObjectLockedException"/>, owner decision 56 of 2026-10-09).
    /// </remarks>
    public GraphDatabaseEngineBuilder AddDatabase(string name, Action<GraphDatabaseBuilder>? configure = null)
    {
        _state.EnsureMutable();
        DatabaseFileNames.ThrowIfInvalid(name);
        var databaseName = new DatabaseName(name);
        foreach (var declared in _databases)
        {
            if (declared.Name == databaseName)
            {
                throw DatabaseDeclarations.AlreadyDeclared(GraphDatabaseEngine.ModelName, Name, declared.Name);
            }
        }

        var database = new GraphDatabaseBuilder(databaseName, _state.EnsureMutable);
        _databases.Add(database);
        try { configure?.Invoke(database); }
        catch
        {
            _databases.Remove(database);
            throw;
        }
        return this;
    }

    /// <summary>
    /// Registers an engine-owned server the model creates: the build runs <paramref name="configure"/>
    /// on new server options and creates a <see cref="GraphDatabaseServer"/> over the engine with them.
    /// </summary>
    /// <param name="configure">Configures the server options, its listener included; invoked once, during the build.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="InvalidOperationException">A build was attempted.</exception>
    /// <exception cref="ArgumentNullException"><paramref name="configure"/> is null.</exception>
    /// <remarks>
    /// The server is created stopped and starts with the application, after its services; it keeps
    /// a copy of the options, so a later change to the object the callback configured never reaches
    /// it. When the server cannot be created, the listener the options carry is disposed.
    /// </remarks>
    public GraphDatabaseEngineBuilder AddServer(Action<GraphDatabaseServerOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        _state.AddServer(engine =>
        {
            var options = new GraphDatabaseServerOptions();
            try
            {
                configure(options);
                return GraphDatabaseServer.Create(engine, options);
            }
            catch (Exception failure) when (failure is not OutOfMemoryException)
            {
                // Nothing owns the listener the callback created until the server does.
                if (options.Listener is { } listener)
                {
                    try
                    {
                        Task.Run(async () => await listener.DisposeAsync().ConfigureAwait(false)).GetAwaiter().GetResult();
                    }
                    catch (Exception cleanup) when (cleanup is not OutOfMemoryException)
                    {
                        throw new AggregateException(failure, cleanup);
                    }
                }

                throw;
            }
        });
        return this;
    }

    /// <summary>Registers a factory for an engine-owned server.</summary>
    /// <param name="factory">The factory, invoked once against the engine the server must front, after every worker.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="InvalidOperationException">A build was attempted.</exception>
    /// <exception cref="ArgumentNullException"><paramref name="factory"/> is null.</exception>
    public GraphDatabaseEngineBuilder AddServer(Func<GraphDatabaseEngine, DatabaseServer> factory)
    {
        _state.AddServer(factory);
        return this;
    }

    /// <summary>Registers a factory for an engine-owned background worker.</summary>
    /// <param name="factory">The factory, invoked once against the constructed engine, after every worker registered before it.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="InvalidOperationException">A build was attempted.</exception>
    /// <exception cref="ArgumentNullException"><paramref name="factory"/> is null.</exception>
    public GraphDatabaseEngineBuilder AddWorker(Func<GraphDatabaseEngine, DatabaseEngineWorker> factory)
    {
        _state.AddWorker(factory);
        return this;
    }

    /// <summary>
    /// Builds the engine, then provisions every declared database: <see cref="BuildAsync"/>,
    /// bridged on the thread pool, so the caller's synchronization context is never captured.
    /// </summary>
    /// <returns>The operational engine, every declared database open and its servers still stopped.</returns>
    /// <exception cref="InvalidOperationException">See <see cref="BuildAsync"/>.</exception>
    /// <exception cref="ArgumentException">See <see cref="BuildAsync"/>.</exception>
    /// <exception cref="ArgumentOutOfRangeException">See <see cref="BuildAsync"/>.</exception>
    /// <exception cref="DatabaseException">See <see cref="BuildAsync"/>, including root refusal <c>CK06007</c>.</exception>
    /// <exception cref="AggregateException">See <see cref="BuildAsync"/>.</exception>
    public GraphDatabaseEngine Build()
        => Task.Run(async () => await BuildAsync(CancellationToken.None).ConfigureAwait(false)).GetAwaiter().GetResult();

    /// <summary>
    /// Freezes composition, builds the engine with its workers and servers, and provisions
    /// every declared database before it returns.
    /// </summary>
    /// <param name="cancellationToken">Observed before the engine is created and before each declared database.</param>
    /// <returns>The operational engine, every declared database open and its servers still stopped.</returns>
    /// <exception cref="InvalidOperationException">
    /// A build was already attempted; a factory returned null; or the engine refused a product (a
    /// duplicate worker name, a product returned twice, a server that fronts another engine).
    /// </exception>
    /// <exception cref="ArgumentException">A server's options are invalid (see <see cref="GraphDatabaseServer.Create"/>), or a factory refused its arguments.</exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// An option is outside its range (see <see cref="GraphDatabaseEngine.Create"/>); checked before
    /// anything is created, and the refusal names the engine.
    /// </exception>
    /// <exception cref="DatabaseException">
    /// A declaration failed to apply or verify, the Unix engine root cannot be tightened automatically (<c>CK06007</c>), or
    /// a declared database's storage format was refused, or opening it failed with corruption
    /// (<c>CK06003</c>) or coded I/O failure (<c>CG06006</c>); the engine was disposed.
    /// </exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was canceled; a created engine was disposed.</exception>
    /// <exception cref="AggregateException">The failure, together with a failure to dispose what it rejected.</exception>
    public async ValueTask<GraphDatabaseEngine> BuildAsync(CancellationToken cancellationToken = default)
    {
        _state.BeginBuild();

        // Phase 1: the options, copied, then the copy checked, before anything is created; a change
        // racing the build cannot reach the engine unchecked.
        GraphDatabaseEngineOptions options = _options.Snapshot();
        GraphDatabaseEngine.ValidateOptions(Name, options);
        cancellationToken.ThrowIfCancellationRequested();
        foreach (var database in _databases)
        {
            GraphDeclaredDatabase.ParseScripts(Name, database, options, cancellationToken);
        }

        // Phases 2 and 3: the engine and its built-in workers, then the factories' products. A
        // failure here disposes what the engine and the composition hold.
        GraphFunctionCatalog functions = Functions.Freeze();
        var engine = GraphDatabaseEngine.CreateUncomposed(Name, options, functions);
        _state.Complete(engine, engine.Compose, GraphDatabaseEngine.ReleaseRefusedWorkerAsync);

        // Phase 4: each declared database, in declaration order; a failure disposes the engine.
        try
        {
            var names = new DatabaseName[_databases.Count];
            for (int i = 0; i < names.Length; i++) { names[i] = _databases[i].Name; }
            engine.Declare(names);
            foreach (var database in _databases)
            {
                await GraphDeclaredDatabase.ProvisionAsync(engine, database, cancellationToken).ConfigureAwait(false);
            }
            cancellationToken.ThrowIfCancellationRequested();
        }
        catch (Exception failure) when (failure is not OutOfMemoryException)
        {
            await _state.AbortAsync(failure).ConfigureAwait(false);
            throw;
        }

        // Phase 5.
        return engine;
    }

    /// <summary>
    /// Disposes the engine a completed build returned, when the composition that consumed it
    /// failed afterwards (the <c>AddGraphEngine</c> verb's compensation).
    /// </summary>
    /// <param name="failure">The failure that abandoned the engine.</param>
    internal void Abort(Exception failure) => _state.Abort(failure);

    private sealed class DebugView
    {
        private readonly global::Assimalign.Cohesion.Database.Graph.GraphDatabaseEngineBuilder _target;

        public DebugView(global::Assimalign.Cohesion.Database.Graph.GraphDatabaseEngineBuilder value)
        {
            _target = value;
        }

        public string Name => _target.Name;
        public global::Assimalign.Cohesion.Database.Graph.GraphDatabaseEngineOptions Options => _target.Options;
        public GraphFunctionCollection Functions => _target.Functions;
    }
}
