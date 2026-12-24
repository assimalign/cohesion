using System;
using System.Collections.Generic;
using System.IO.Pipelines;
using System.Linq;
using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Connections;
using Assimalign.Cohesion.Connections.InMemory;
using Assimalign.Cohesion.Database.Client;
using Assimalign.Cohesion.Database.Documents.Client;
using Assimalign.Cohesion.Database.Documents.Protocol;
using Assimalign.Cohesion.Database.Protocol;

namespace Assimalign.Cohesion.Database.Documents.Orm.Tests;

/// <summary>
/// Serves a database of a real Documents engine in memory, and records the statements that reach it.
/// </summary>
internal sealed class DocumentTestDatabase : IAsyncDisposable
{
    private readonly DocumentDatabaseEngine _engine;
    private readonly InMemoryConnectionListener _listener;
    private readonly DocumentDatabaseServer _server;
    private readonly ConnectionFactory _connections;

    private DocumentTestDatabase(DocumentDatabaseEngine engine, InMemoryConnectionListener listener, DocumentDatabaseServer server)
    {
        _engine = engine;
        _listener = listener;
        _server = server;
        _connections = new ConnectionFactory(this, listener.CreateFactory());
        Client = DocumentClient.Create(new DocumentClientOptions
        {
            Settings = new DatabaseConnectionSettings { Database = "app", Principal = "tester", EndPoint = listener.EndPoint },
            ConnectionFactory = _connections
        });
    }

    public DocumentClient Client { get; }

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
    /// <param name="collections">JSON objects with a collection under each name, and there a document under each id.</param>
    /// <returns>The database with these documents.</returns>
    public static async Task<DocumentTestDatabase> CreateAsync(params string[] collections)
    {
        DocumentDatabaseEngine engine = DocumentDatabaseEngine.Create("orm", new DocumentDatabaseEngineOptions());
        await engine.CreateDatabaseAsync("app");
        InMemoryConnectionListener listener = new();
        DocumentDatabaseServer server = DocumentDatabaseServer.Create(engine, new DocumentDatabaseServerOptions { Listener = listener });
        await server.StartAsync();
        DocumentTestDatabase database = new(engine, listener, server);
        await database.StoreAsync(collections);
        return database;
    }

    /// <summary>
    /// Stores documents without a context, and creates the collections that are missing.
    /// </summary>
    /// <param name="collections">JSON objects with a collection under each name, and there a document under each id.</param>
    /// <returns>A task for the documents.</returns>
    public async Task StoreAsync(params string[] collections)
    {
        await using DocumentConnection connection = await Client.ConnectAsync();
        HashSet<string> names = [.. await connection.GetCollectionsAsync()];
        foreach (JsonProperty collection in collections.SelectMany(text => JsonElement.Parse(text).EnumerateObject()))
        {
            if (names.Add(collection.Name))
            {
                await connection.CreateCollectionAsync(collection.Name);
            }

            foreach (JsonProperty document in collection.Value.EnumerateObject())
            {
                await connection.PutAsync(collection.Name, document.Name, Encoding.UTF8.GetBytes(document.Value.GetRawText()));
            }
        }
    }

    /// <summary>
    /// Runs a statement without a context.
    /// </summary>
    /// <param name="text">The statement.</param>
    /// <returns>The JSON text of each result.</returns>
    public async Task<string[]> ExecuteAsync(string text)
    {
        await using DocumentConnection connection = await Client.ConnectAsync();
        DocumentResultSet rows = await connection.QueryAsync(text);
        Statements.Clear();
        return [.. rows.Documents.Select(document => document.GetRawText())];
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
        private readonly DocumentTestDatabase _database;
        private readonly InMemoryConnectionFactory _factory;

        public ConnectionFactory(DocumentTestDatabase database, InMemoryConnectionFactory factory)
        {
            _database = database;
            _factory = factory;
        }

        public List<IDuplexConnection> Opened { get; } = [];

        public override ConnectionCapabilities Capabilities => _factory.Capabilities;

        protected override async ValueTask<IDuplexConnection> ConnectCoreAsync(EndPoint endPoint, CancellationToken cancellationToken = default)
        {
            IDuplexConnection connection = new RecordedConnection(_database, await _factory.ConnectAsync(endPoint, cancellationToken));
            lock (Opened)
            {
                Opened.Add(connection);
            }

            return connection;
        }
    }

    private sealed class RecordedConnection : DuplexConnection
    {
        private readonly IDuplexConnection _connection;

        public RecordedConnection(DocumentTestDatabase database, IDuplexConnection connection)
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
        private readonly DocumentTestDatabase _database;
        private readonly PipeWriter _writer;
        private readonly List<byte> _bytes = [];
        private Memory<byte> _memory;

        public Recorder(DocumentTestDatabase database, PipeWriter writer)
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
                if (header.Type == (ProtocolMessageType)DocumentProtocolMessageType.Execute)
                {
                    _database.Record(DocumentProtocolExecuteMessage.Decode(CollectionsMarshal.AsSpan(_bytes)[ProtocolFrameHeader.Size..length]).Statement);
                }

                _bytes.RemoveRange(0, length);
            }

            return _writer.FlushAsync(cancellationToken);
        }

        public override void CancelPendingFlush() => _writer.CancelPendingFlush();

        public override void Complete(Exception? exception = null) => _writer.Complete(exception);
    }
}
