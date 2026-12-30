using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO.Pipelines;
using System.Linq;
using System.Net;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Connections;
using Assimalign.Cohesion.Connections.InMemory;
using Assimalign.Cohesion.Database.Client;
using Assimalign.Cohesion.Database.Graph.Client;
using Assimalign.Cohesion.Database.Graph.Protocol;
using Assimalign.Cohesion.Database.Protocol;
using Assimalign.Cohesion.Orm;

namespace Assimalign.Cohesion.Database.Graph.Orm.Tests;

/// <summary>
/// Serves a database of a real Graph engine in memory, and records the statements that reach it.
/// </summary>
internal sealed class GraphTestDatabase : IAsyncDisposable
{
    private readonly GraphDatabaseEngine _engine;
    private readonly InMemoryConnectionListener _listener;
    private readonly GraphDatabaseServer _server;

    private GraphTestDatabase(GraphDatabaseEngine engine, InMemoryConnectionListener listener, GraphDatabaseServer server)
    {
        _engine = engine;
        _listener = listener;
        _server = server;
        Client = GraphClient.Create(new GraphClientOptions
        {
            Settings = new DatabaseConnectionSettings { Database = "app", Principal = "tester", EndPoint = listener.EndPoint },
            ConnectionFactory = new ConnectionFactory(this, listener.CreateFactory())
        });
    }

    public GraphClient Client { get; }

    /// <summary>
    /// Gets the statements that a context sent since a query without a context.
    /// </summary>
    public List<string> Statements { get; } = [];

    /// <summary>
    /// Gets or sets what happens before a statement is sent.
    /// </summary>
    public Action<string>? Sending { get; set; }

    /// <summary>
    /// Starts a database.
    /// </summary>
    /// <param name="statements">The statements that fill it.</param>
    /// <returns>The database.</returns>
    public static async Task<GraphTestDatabase> CreateAsync(params IEnumerable<string> statements)
    {
        GraphDatabaseEngine engine = GraphDatabaseEngine.Create("orm", new GraphDatabaseEngineOptions());
        await engine.CreateDatabaseAsync("app");
        InMemoryConnectionListener listener = new();
        GraphDatabaseServer server = GraphDatabaseServer.Create(engine, new GraphDatabaseServerOptions { Listener = listener });
        await server.StartAsync();
        GraphTestDatabase database = new(engine, listener, server);
        foreach (string statement in statements)
        {
            await database.ExecuteAsync(statement);
        }

        return database;
    }

    /// <summary>
    /// Runs a statement without a context.
    /// </summary>
    /// <param name="text">The statement.</param>
    /// <returns>The values of each row.</returns>
    public async Task<object?[][]> ExecuteAsync(string text)
    {
        await using GraphConnection connection = await Client.ConnectAsync();
        GraphResultSet rows = await connection.QueryAsync(text);
        Statements.Clear();
        return [.. rows.Select(row => row.ToArray())];
    }

    /// <summary>
    /// Runs a query without a context.
    /// </summary>
    /// <param name="text">The query.</param>
    /// <returns>A text for each row.</returns>
    public async Task<string[]> ReadAsync(string text)
        => [.. (await ExecuteAsync(text)).Select(row => string.Join(", ", row.Select(value => value is null ? "null" : Convert.ToString(value, CultureInfo.InvariantCulture))))];

    /// <summary>
    /// Breaks the open connections at the end of the server, as a network failure does. New ones are possible.
    /// </summary>
    public void Break()
    {
        foreach (IDuplexConnection connection in _listener.Connections)
        {
            connection.Abort();
        }
    }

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

    private void Record(string statement)
    {
        lock (Statements)
        {
            Statements.Add(statement);
        }

        Sending?.Invoke(statement);
    }

    private sealed class ConnectionFactory : DuplexConnectionFactory
    {
        private readonly GraphTestDatabase _database;
        private readonly InMemoryConnectionFactory _factory;

        public ConnectionFactory(GraphTestDatabase database, InMemoryConnectionFactory factory)
        {
            _database = database;
            _factory = factory;
        }

        public override ConnectionCapabilities Capabilities => _factory.Capabilities;

        protected override async ValueTask<IDuplexConnection> ConnectCoreAsync(EndPoint endPoint, CancellationToken cancellationToken = default)
            => new RecordedConnection(_database, await _factory.ConnectAsync(endPoint, cancellationToken));
    }

    private sealed class RecordedConnection : DuplexConnection
    {
        private readonly IDuplexConnection _connection;

        public RecordedConnection(GraphTestDatabase database, IDuplexConnection connection)
        {
            _connection = connection;
            Output = new Recorder(database, connection.Output);
        }

        public override PipeReader Input => _connection.Input;

        public override PipeWriter Output { get; }

        public override ConnectionId Id => _connection.Id;

        public override EndPoint? LocalEndPoint => _connection.LocalEndPoint;

        public override EndPoint? RemoteEndPoint => _connection.RemoteEndPoint;

        public override ConnectionCapabilities Capabilities => _connection.Capabilities;

        public override ConnectionState State => _connection.State;

        public override CancellationToken ConnectionClosed => _connection.ConnectionClosed;

        protected override IConnectionFeatureCollection InnerFeatures => _connection.Features;

        public override void Abort(Exception? reason = null) => _connection.Abort(reason);

        public override ValueTask DisposeAsync() => _connection.DisposeAsync();
    }

    // The client tells nobody which statements it sends, so they are read from its frames.
    private sealed class Recorder : PipeWriter
    {
        private readonly GraphTestDatabase _database;
        private readonly PipeWriter _writer;
        private readonly List<byte> _bytes = [];
        private Memory<byte> _memory;

        public Recorder(GraphTestDatabase database, PipeWriter writer)
        {
            _database = database;
            _writer = writer;
        }

        public override Memory<byte> GetMemory(int sizeHint = 0) => _memory = _writer.GetMemory(sizeHint);

        public override Span<byte> GetSpan(int sizeHint = 0) => GetMemory(sizeHint).Span;

        public override void Advance(int bytes)
        {
            _bytes.AddRange(_memory.Span[..bytes]);
            _memory = _memory[bytes..];
            _writer.Advance(bytes);
        }

        public override ValueTask<FlushResult> FlushAsync(CancellationToken cancellationToken = default)
        {
            while (ProtocolFrameHeader.TryParse(CollectionsMarshal.AsSpan(_bytes), out ProtocolFrameHeader header)
                && ProtocolFrameHeader.Size + (int)header.PayloadLength is var length && _bytes.Count >= length)
            {
                if (header.Type == (ProtocolMessageType)GraphProtocolMessageType.Execute)
                {
                    _database.Record(GraphProtocolExecuteMessage.Decode(CollectionsMarshal.AsSpan(_bytes)[ProtocolFrameHeader.Size..length]).Statement);
                }

                _bytes.RemoveRange(0, length);
            }

            return _writer.FlushAsync(cancellationToken);
        }

        public override void CancelPendingFlush() => _writer.CancelPendingFlush();

        public override void Complete(Exception? exception = null) => _writer.Complete(exception);
    }
}
