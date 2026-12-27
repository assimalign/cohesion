using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;

using Assimalign.Cohesion.Connections;
using Assimalign.Cohesion.Database.Protocol;

using Assimalign.Cohesion.Database.Blob.Protocol;

namespace Assimalign.Cohesion.Database.Blob.Tests;

/// <summary>
/// A hand-driven protocol client over one in-memory connection, so the server tests exercise
/// the wire contract directly.
/// </summary>
internal sealed class BlobProtocolClient : IAsyncDisposable
{
    private readonly IDuplexConnection _connection;
    private readonly ProtocolFrameReader _reader;
    private readonly ProtocolFrameWriter _writer;
    internal IReadOnlyList<ProtocolDiagnostic> Diagnostics { get; private set; } = [];

    internal BlobProtocolClient(IDuplexConnection connection)
    {
        _connection = connection;
        var stream = connection.AsStream();
        _reader = ProtocolFrameReader.Create(stream, leaveOpen: true);
        _writer = ProtocolFrameWriter.Create(stream, leaveOpen: true);
    }

    public async Task SendAsync(ProtocolMessageType type, ReadOnlyMemory<byte> payload = default)
    {
        await _writer.WriteFrameAsync(new ProtocolFrame(type, payload), TestTimeout.Token());
        await _writer.FlushAsync(TestTimeout.Token());
    }

    public Task SendAsync(BlobProtocolMessageType type, ReadOnlyMemory<byte> payload = default)
        => SendAsync((ProtocolMessageType)type, payload);

    public Task<ProtocolFrame?> ReadAsync(int timeoutSeconds = 60)
        => ReadAsync(TestTimeout.Token(timeoutSeconds));

    public async Task<ProtocolFrame?> ReadAsync(CancellationToken token)
    {
        ProtocolFrame? frame = await _reader.ReadFrameAsync(token);
        // After observing the server's EOF, close the peer half so terminal drains can join.
        if (frame is null) { await _connection.Output.CompleteAsync(); }
        return frame;
    }

    /// <summary>
    /// Reads the next frame, asserting the stream did not end.
    /// </summary>
    public async Task<ProtocolFrame> ExpectAsync(ProtocolMessageType type)
    {
        ProtocolFrame? frame = await ReadAsync();
        Diagnostics = [];
        if (type == ProtocolMessageType.Error && frame is { Type: ProtocolMessageType.Diagnostics } diagnostics)
        {
            Diagnostics = ProtocolDiagnosticsMessage.Decode(diagnostics.Payload.Span).Entries;
            frame = await ReadAsync();
        }

        frame.ShouldNotBeNull();
        frame.Value.Type.ShouldBe(type);
        return frame.Value;
    }

    /// <summary>
    /// Runs the startup → authenticate → ready handshake to completion.
    /// </summary>
    public async Task HandshakeAsync(string database = BlobServerHarness.DatabaseName, string principal = "tester")
    {
        var startup = new ProtocolStartupMessage(ProtocolVersion.Current, database, principal);
        await SendAsync(ProtocolMessageType.Startup, startup.Encode());
        await ExpectAsync(ProtocolMessageType.Authenticate);
        await SendAsync(ProtocolMessageType.AuthenticateResponse);
        var ready = await ExpectAsync(ProtocolMessageType.Ready);
        ProtocolReadyMessage.Decode(ready.Payload.Span).Capabilities.ShouldBeEmpty();
    }

    public async ValueTask DisposeAsync()
    {
        await _reader.DisposeAsync();
        await _writer.DisposeAsync();
        await _connection.DisposeAsync();
    }
}
