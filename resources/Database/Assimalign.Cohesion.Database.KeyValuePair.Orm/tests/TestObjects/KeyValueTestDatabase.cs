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
using Assimalign.Cohesion.Database.KeyValuePair.Client;
using Assimalign.Cohesion.Database.KeyValuePair.Protocol;
using Assimalign.Cohesion.Database.Protocol;

namespace Assimalign.Cohesion.Database.KeyValuePair.Orm.Tests;

/// <summary>
/// Serves a database of a real Key-Value engine in memory, and records the commands that reach it.
/// </summary>
internal sealed class KeyValueTestDatabase : IAsyncDisposable
{
    private readonly KeyValueDatabaseEngine _engine;
    private readonly InMemoryConnectionListener _listener;
    private readonly KeyValueDatabaseServer _server;

    private KeyValueTestDatabase(KeyValueDatabaseEngine engine, InMemoryConnectionListener listener, KeyValueDatabaseServer server)
    {
        _engine = engine;
        _listener = listener;
        _server = server;
        Client = CreateClient(new ConnectionFactory(this, listener.CreateFactory()));
    }

    public KeyValueClient Client { get; }

    /// <summary>
    /// Gets the commands that a context sent since this database was read without one.
    /// </summary>
    public List<string> Commands { get; } = [];

    /// <summary>
    /// Gets or sets what happens before a command is sent.
    /// </summary>
    public Action<string>? Sending { get; set; }

    /// <summary>
    /// Starts a database.
    /// </summary>
    /// <param name="entries">A JSON object with the value of an entry under each key.</param>
    /// <returns>The database with these entries.</returns>
    public static async Task<KeyValueTestDatabase> CreateAsync(string entries = "{}")
    {
        KeyValueDatabaseEngine engine = KeyValueDatabaseEngine.Create("orm", new KeyValueDatabaseEngineOptions());
        await engine.CreateDatabaseAsync("app");
        InMemoryConnectionListener listener = new();
        KeyValueDatabaseServer server = KeyValueDatabaseServer.Create(engine, new KeyValueDatabaseServerOptions { Listener = listener });
        await server.StartAsync();
        KeyValueTestDatabase database = new(engine, listener, server);
        await database.StoreAsync(entries);
        return database;
    }

    /// <summary>
    /// Creates a client whose commands are not recorded.
    /// </summary>
    /// <returns>The client.</returns>
    public KeyValueClient CreateClient() => CreateClient(_listener.CreateFactory());

    /// <summary>
    /// Stores entries without a context.
    /// </summary>
    /// <param name="entries">A JSON object with the value of an entry under each key.</param>
    /// <returns>A task for the entries.</returns>
    public async Task StoreAsync(string entries)
    {
        await using KeyValueConnection connection = await Client.ConnectAsync();
        foreach (JsonProperty entry in JsonElement.Parse(entries).EnumerateObject())
        {
            await connection.PutAsync(Encoding.UTF8.GetBytes(entry.Name), Encoding.UTF8.GetBytes(entry.Value.GetRawText()));
        }

        Commands.Clear();
    }

    /// <summary>
    /// Deletes an entry without a context.
    /// </summary>
    /// <param name="key">The key.</param>
    /// <returns>A task for the deletion.</returns>
    public async Task DeleteAsync(string key)
    {
        await using KeyValueConnection connection = await Client.ConnectAsync();
        await connection.TryDeleteAsync(Encoding.UTF8.GetBytes(key));
        Commands.Clear();
    }

    /// <summary>
    /// Reads the entries without a context.
    /// </summary>
    /// <param name="prefix">The start of their keys.</param>
    /// <returns>The key and the value of each entry, such as <c>carts/1 {"id":1}</c>, in the order of the keys.</returns>
    public async Task<string[]> ReadAsync(string prefix = "")
    {
        await using KeyValueConnection connection = await Client.ConnectAsync();
        var entries = await connection.ScanAsync(new KeyValueScanRange { Prefix = Encoding.UTF8.GetBytes(prefix) });
        Commands.Clear();
        return [.. entries.Select(entry => $"{Encoding.UTF8.GetString(entry.Key.Span)} {Encoding.UTF8.GetString(entry.Value.Span)}")];
    }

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

    private KeyValueClient CreateClient(DuplexConnectionFactory factory) => KeyValueClient.Create(new KeyValueClientOptions
    {
        Settings = new DatabaseConnectionSettings { Database = "app", Principal = "tester", EndPoint = _listener.EndPoint },
        ConnectionFactory = factory
    });

    private void Record(string command)
    {
        lock (Commands)
        {
            Commands.Add(command);
        }

        Sending?.Invoke(command);
    }

    private sealed class ConnectionFactory : DuplexConnectionFactory
    {
        private readonly KeyValueTestDatabase _database;
        private readonly InMemoryConnectionFactory _factory;

        public ConnectionFactory(KeyValueTestDatabase database, InMemoryConnectionFactory factory)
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

        public RecordedConnection(KeyValueTestDatabase database, IDuplexConnection connection)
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

    // The client tells nobody which commands it sends, so they are read from its frames.
    private sealed class Recorder : PipeWriter
    {
        private readonly KeyValueTestDatabase _database;
        private readonly PipeWriter _writer;
        private readonly List<byte> _bytes = [];
        private Memory<byte> _memory;

        public Recorder(KeyValueTestDatabase database, PipeWriter writer)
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
                if (header.Type == (ProtocolMessageType)KeyValueProtocolMessageType.Execute)
                {
                    _database.Record(ProtocolExecuteMessage.Decode(CollectionsMarshal.AsSpan(_bytes)[ProtocolFrameHeader.Size..length]).Statement);
                }

                _bytes.RemoveRange(0, length);
            }

            return _writer.FlushAsync(cancellationToken);
        }

        public override void CancelPendingFlush() => _writer.CancelPendingFlush();

        public override void Complete(Exception? exception = null) => _writer.Complete(exception);
    }
}
