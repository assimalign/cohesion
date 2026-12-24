using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Connections;
using Assimalign.Cohesion.Connections.InMemory;
using Assimalign.Cohesion.Database.Client;
using Assimalign.Cohesion.Database.Sql.Client;

namespace Assimalign.Cohesion.Database.Sql.Orm.Tests;

/// <summary>
/// Serves an empty database of a real SQL engine in memory, and records the statements that reach it.
/// </summary>
internal sealed class SqlTestDatabase : IAsyncDisposable
{
    private readonly SqlDatabaseEngine _engine;
    private readonly InMemoryConnectionListener _listener;
    private readonly SqlDatabaseServer _server;
    private readonly ConnectionFactory _connections;

    private SqlTestDatabase(SqlDatabaseEngine engine, InMemoryConnectionListener listener, SqlDatabaseServer server)
    {
        _engine = engine;
        _listener = listener;
        _server = server;
        _connections = new ConnectionFactory(listener.CreateFactory());
        Client = SqlClient.Create(new SqlClientOptions
        {
            Settings = new DatabaseConnectionSettings { Database = "app", Principal = "tester", EndPoint = listener.EndPoint },
            ConnectionFactory = _connections,
            Observer = new Recorder(this)
        });
    }

    public SqlClient Client { get; }

    /// <summary>
    /// Gets the statements that a context sent since <see cref="ExecuteAsync"/> ran.
    /// </summary>
    public List<string> Statements { get; } = [];

    /// <summary>
    /// Gets or sets what happens before a statement is sent.
    /// </summary>
    public Action<string>? Sending { get; set; }

    public static async Task<SqlTestDatabase> CreateAsync(params string[] scripts)
    {
        SqlDatabaseEngine engine = SqlDatabaseEngine.Create("orm", new SqlDatabaseEngineOptions());
        await engine.CreateDatabaseAsync("app");
        InMemoryConnectionListener listener = new();
        SqlDatabaseServer server = SqlDatabaseServer.Create(engine, new SqlDatabaseServerOptions { Listener = listener });
        await server.StartAsync();
        SqlTestDatabase database = new(engine, listener, server);
        foreach (string statement in scripts.SelectMany(script => script.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)))
        {
            await database.ExecuteAsync(statement);
        }

        return database;
    }

    /// <summary>
    /// Runs a statement without a context.
    /// </summary>
    /// <param name="text">The statement.</param>
    /// <returns>The rows as text, with a comma between the columns.</returns>
    public async Task<string[]> ExecuteAsync(string text)
    {
        await using SqlConnection connection = await Client.ConnectAsync();
        SqlResultSet rows = await connection.QueryAsync(new SqlCommand(text));
        Statements.Clear();
        return [.. rows.Select(row => string.Join(", ", Enumerable.Range(0, row.FieldCount).Select(i => FormattableString.Invariant($"{row[i] ?? "NULL"}"))))];
    }

    /// <summary>
    /// Breaks the open connections as a network failure does. New ones are possible.
    /// </summary>
    public void Break() => _connections.Opened.ForEach(connection => connection.Abort());

    /// <summary>
    /// Ends the open connections with a notice, and takes no new ones.
    /// </summary>
    /// <returns>A task for the stop.</returns>
    public async Task StopAsync() => await _server.DisposeAsync();

    public async ValueTask DisposeAsync()
    {
        await Client.DisposeAsync();
        await StopAsync();
        await _listener.DisposeAsync();
        await _engine.DisposeAsync();
    }

    private sealed class ConnectionFactory : DuplexConnectionFactory
    {
        private readonly InMemoryConnectionFactory _factory;

        public ConnectionFactory(InMemoryConnectionFactory factory)
        {
            _factory = factory;
        }

        public List<IDuplexConnection> Opened { get; } = [];

        public override ConnectionCapabilities Capabilities => _factory.Capabilities;

        protected override async ValueTask<IDuplexConnection> ConnectCoreAsync(EndPoint endPoint, CancellationToken cancellationToken = default)
        {
            IDuplexConnection connection = await _factory.ConnectAsync(endPoint, cancellationToken);
            lock (Opened)
            {
                Opened.Add(connection);
            }

            return connection;
        }
    }

    private sealed class Recorder : SqlClientObserver
    {
        private readonly SqlTestDatabase _database;

        public Recorder(SqlTestDatabase database)
        {
            _database = database;
        }

        protected override void OnExecuting(string text, int parameterCount)
        {
            lock (_database.Statements)
            {
                _database.Statements.Add(text);
            }

            _database.Sending?.Invoke(text);
        }
    }
}
