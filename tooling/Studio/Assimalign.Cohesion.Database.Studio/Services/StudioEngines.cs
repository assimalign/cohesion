using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Connections.Tcp;
using Assimalign.Cohesion.Database.Blob;
using Assimalign.Cohesion.Database.Documents;
using Assimalign.Cohesion.Database.Graph;
using Assimalign.Cohesion.Database.KeyValuePair;
using Assimalign.Cohesion.Database.Sql;

namespace Assimalign.Cohesion.Database.Studio;

/// <summary>
/// Owns one in-process engine per model (each on its own sub-folder of the data root) and the
/// optional loopback servers the Studio starts for wire mode. Each engine is held as the typed
/// engine its model's builder returns, so nothing downcasts from <see cref="DatabaseEngine"/>.
/// </summary>
internal sealed class StudioEngines : IAsyncDisposable
{
    /// <summary>
    /// The database every engine's builder declares: the engine creates it on its first build over a
    /// data root and opens it on later ones, and refuses to drop it while the declaration stands.
    /// </summary>
    public const string DeclaredDatabase = "studio";

    private readonly Dictionary<StudioModel, (DatabaseServer Server, TcpConnectionListener Listener)> _servers = [];
    private readonly Dictionary<StudioModel, string> _declarationFailures = [];
    private SqlDatabaseEngine? _sql;
    private DocumentDatabaseEngine? _documents;
    private GraphDatabaseEngine? _graph;
    private KeyValueDatabaseEngine? _keyValue;
    private BlobDatabaseEngine? _blob;

    private StudioEngines(string dataRoot)
    {
        DataRoot = dataRoot;
    }

    public string DataRoot { get; }

    public SqlDatabaseEngine Sql => _sql ?? throw Disposed();

    public DocumentDatabaseEngine Documents => _documents ?? throw Disposed();

    public GraphDatabaseEngine Graph => _graph ?? throw Disposed();

    public KeyValueDatabaseEngine KeyValue => _keyValue ?? throw Disposed();

    public BlobDatabaseEngine Blob => _blob ?? throw Disposed();

    /// <summary>
    /// The models whose <see cref="DeclaredDatabase"/> could not be opened or provisioned while the
    /// engine was built, each with the build's error. That engine runs without the declaration.
    /// </summary>
    public IReadOnlyDictionary<StudioModel, string> DeclarationFailures => _declarationFailures;

    public string GetModelRoot(StudioModel model) => System.IO.Path.Combine(DataRoot, model.FolderName);

    /// <summary>
    /// Creates all five engines on file storage under <paramref name="dataRoot"/>, each composed
    /// through its model's engine builder: named once, with its options on the builder, declaring
    /// <see cref="DeclaredDatabase"/>, and (SQL) with the Studio's registered functions and the
    /// declared database's schema. A model whose declared database fails its build runs without the
    /// declaration (<see cref="DeclarationFailures"/>), so the other models still start.
    /// </summary>
    public static StudioEngines Create(string dataRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataRoot);
        dataRoot = System.IO.Path.GetFullPath(dataRoot);
        var engines = new StudioEngines(dataRoot);

        try
        {
            foreach (StudioModel model in Enum.GetValues<StudioModel>())
            {
                Directory.CreateDirectory(engines.GetModelRoot(model));
            }

            engines._sql = engines.BuildDeclaring(StudioModel.Sql, declare =>
            {
                SqlDatabaseEngineBuilder sql = SqlDatabaseEngine.CreateBuilder("studio-sql");
                sql.Options.RootPath = engines.GetModelRoot(StudioModel.Sql);
                sql.AddStudioFunctions();
                if (declare)
                {
                    sql.AddStudioDatabase(DeclaredDatabase);
                }

                return sql.Build();
            });

            engines._documents = engines.BuildDeclaring(StudioModel.Documents, declare =>
            {
                DocumentDatabaseEngineBuilder documents = DocumentDatabaseEngine.CreateBuilder("studio-documents");
                documents.Options.RootPath = engines.GetModelRoot(StudioModel.Documents);
                if (declare)
                {
                    documents.AddDatabase(DeclaredDatabase);
                }

                return documents.Build();
            });

            engines._graph = engines.BuildDeclaring(StudioModel.Graph, declare =>
            {
                GraphDatabaseEngineBuilder graph = GraphDatabaseEngine.CreateBuilder("studio-graph");
                graph.Options.RootPath = engines.GetModelRoot(StudioModel.Graph);
                if (declare)
                {
                    graph.AddDatabase(DeclaredDatabase);
                }

                return graph.Build();
            });

            engines._keyValue = engines.BuildDeclaring(StudioModel.KeyValue, declare =>
            {
                KeyValueDatabaseEngineBuilder keyValue = KeyValueDatabaseEngine.CreateBuilder("studio-keyvalue");
                keyValue.Options.RootPath = engines.GetModelRoot(StudioModel.KeyValue);
                if (declare)
                {
                    keyValue.AddDatabase(DeclaredDatabase);
                }

                return keyValue.Build();
            });

            engines._blob = engines.BuildDeclaring(StudioModel.Blob, declare =>
            {
                BlobDatabaseEngineBuilder blob = BlobDatabaseEngine.CreateBuilder("studio-blob");
                blob.Options.RootPath = engines.GetModelRoot(StudioModel.Blob);
                if (declare)
                {
                    blob.AddDatabase(DeclaredDatabase);
                }

                return blob.Build();
            });
        }
        catch
        {
            engines.DisposeAsync().AsTask().GetAwaiter().GetResult();
            throw;
        }

        return engines;
    }

    /// <summary>
    /// Builds a model's engine with <see cref="DeclaredDatabase"/> declared, and builds it again
    /// without the declaration when that build fails.
    /// </summary>
    /// <remarks>
    /// A declared database is opened or provisioned inside the build, so its stored files can fail
    /// the build: an older catalog format after a format bump, or a <c>studio</c> SQL database whose
    /// <c>notes</c> table the declaration did not create. A failed build disposes what it created.
    /// One model's data must not keep the other four from starting, so the error is kept in
    /// <see cref="DeclarationFailures"/> and the engine runs without the declaration, as every model
    /// ran before P7; its other databases fail only when they are selected. A failure of the second
    /// build is not the declaration's and propagates.
    /// </remarks>
    private TEngine BuildDeclaring<TEngine>(StudioModel model, Func<bool, TEngine> build)
        where TEngine : DatabaseEngine
    {
        try
        {
            return build(true);
        }
        catch (Exception exception)
        {
            _declarationFailures[model] = ErrorText.Describe(exception).ReplaceLineEndings(" | ");
            return build(false);
        }
    }

    public IPEndPoint? GetServerEndPoint(StudioModel model)
        => _servers.TryGetValue(model, out var entry) && entry.Listener.EndPoint is IPEndPoint { Port: > 0 } endPoint ? endPoint : null;

    /// <summary>
    /// Starts the model's loopback server and waits for its listener to bind.
    /// </summary>
    /// <param name="model">The database model to serve.</param>
    /// <param name="port">The requested port, or zero to let the operating system assign one.</param>
    /// <param name="cancellationToken">A token that cancels startup.</param>
    /// <returns>The bound endpoint of the new or already running server.</returns>
    /// <exception cref="ArgumentOutOfRangeException">The requested port is outside the range 0 through 65535.</exception>
    /// <exception cref="NotSupportedException">The model has no wire server.</exception>
    /// <exception cref="ObjectDisposedException">The engine has been disposed.</exception>
    /// <exception cref="OperationCanceledException">Startup was canceled.</exception>
    /// <exception cref="System.Net.Sockets.SocketException">The listener could not bind the endpoint.</exception>
    public async Task<IPEndPoint> StartServerAsync(StudioModel model, int port, CancellationToken cancellationToken = default)
    {
        if (!model.HasWireServer)
        {
            throw new NotSupportedException(string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.WireServerUnsupported, model.DisplayName));
        }

        if (GetServerEndPoint(model) is { } existing)
        {
            return existing;
        }

        TcpConnectionListener listener = TcpConnectionListener.Create(options => options.EndPoint = new IPEndPoint(IPAddress.Loopback, port));
        TimeSpan drain = TimeSpan.FromSeconds(2);
        DatabaseServer server = model switch
        {
            StudioModel.Sql => SqlDatabaseServer.Create(Sql, new SqlDatabaseServerOptions { Listener = listener, Authenticator = null, ShutdownDrainTimeout = drain }),
            StudioModel.Graph => GraphDatabaseServer.Create(Graph, new GraphDatabaseServerOptions { Listener = listener, Authenticator = null, ShutdownDrainTimeout = drain }),
            StudioModel.KeyValue => KeyValueDatabaseServer.Create(KeyValue, new KeyValueDatabaseServerOptions { Listener = listener, Authenticator = null, ShutdownDrainTimeout = drain }),
            StudioModel.Blob => BlobDatabaseServer.Create(Blob, new BlobDatabaseServerOptions { Listener = listener, Authenticator = null, ShutdownDrainTimeout = drain }),
            _ => throw new NotSupportedException(model.ToString()),
        };

        _servers[model] = (server, listener);
        await server.StartAsync(cancellationToken).ConfigureAwait(false);

        return (IPEndPoint)listener.EndPoint;
    }

    public async Task StopServerAsync(StudioModel model)
    {
        if (!_servers.Remove(model, out var entry))
        {
            return;
        }

        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await entry.Server.StopAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Best effort: a throw-away tool must still release the engine below.
        }

        try
        {
            await entry.Server.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception)
        {
        }
    }

    public async ValueTask DisposeAsync()
    {
        foreach (StudioModel model in _servers.Keys.ToArray())
        {
            await StopServerAsync(model).ConfigureAwait(false);
        }

        // Typed fields upcast to the root for a uniform best-effort dispose; a field is null when
        // Create failed before its engine was built.
        DatabaseEngine?[] engines = [_sql, _documents, _graph, _keyValue, _blob];
        _sql = null;
        _documents = null;
        _graph = null;
        _keyValue = null;
        _blob = null;

        foreach (DatabaseEngine? engine in engines)
        {
            if (engine is null)
            {
                continue;
            }

            try
            {
                await engine.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception)
            {
            }
        }
    }

    private static ObjectDisposedException Disposed() => new(nameof(StudioEngines));
}
