using System.Collections.Generic;
using System;
using System.Threading.Tasks;

using Shouldly;

using Assimalign.Cohesion.Connections;
using Assimalign.Cohesion.Database.Protocol;

using Assimalign.Cohesion.Database.Graph.Protocol;

namespace Assimalign.Cohesion.Database.Graph.Tests;

/// <summary>
/// A hand-driven protocol client over one in-memory connection, so the server tests exercise
/// the wire contract directly.
/// </summary>
internal sealed class GraphProtocolClient : IAsyncDisposable
{
    private readonly IDuplexConnection _connection;
    private readonly ProtocolFrameReader _reader;
    private readonly ProtocolFrameWriter _writer;

    internal GraphProtocolClient(IDuplexConnection connection)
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

    public Task SendAsync(GraphProtocolMessageType type, ReadOnlyMemory<byte> payload = default)
        => SendAsync((ProtocolMessageType)type, payload);

    internal IReadOnlyList<ProtocolDiagnostic> Diagnostics { get; private set; } = [];

    public async Task<ProtocolFrame?> ReadAsync(int timeoutSeconds = 60) => await ReadResponseAsync(timeoutSeconds, false);

    private async Task<ProtocolFrame?> ReadResponseAsync(int timeoutSeconds, bool expectDiagnostics)
    {
        ProtocolFrame? frame = await _reader.ReadFrameAsync(TestTimeout.Token(timeoutSeconds));
        Diagnostics = [];
        if (frame is { Type: ProtocolMessageType.Diagnostics } diagnosticFrame && !expectDiagnostics)
        {
            Diagnostics = ProtocolDiagnosticsMessage.Decode(diagnosticFrame.Payload.Span).Entries;
            frame = await _reader.ReadFrameAsync(TestTimeout.Token(timeoutSeconds));
            frame.ShouldNotBeNull().Type.ShouldBeOneOf(ProtocolMessageType.Error,
                (ProtocolMessageType)GraphProtocolMessageType.ResultComplete, (ProtocolMessageType)GraphProtocolMessageType.PathsComplete);
        }
        if (frame is { } response && (response.Type is (ProtocolMessageType)GraphProtocolMessageType.ResultComplete
            or (ProtocolMessageType)GraphProtocolMessageType.PathsComplete ||
            response.Type == ProtocolMessageType.Error && ProtocolErrorMessage.Decode(response.Payload.Span).Code is
                ProtocolErrorCode.ParseFailure or ProtocolErrorCode.ExecutionFailure))
        {
            var ready = (await _reader.ReadFrameAsync(TestTimeout.Token(timeoutSeconds))).ShouldNotBeNull();
            ready.Type.ShouldBe(ProtocolMessageType.Ready);
            ProtocolTransactionStatusMessage.Decode(ready.Payload.Span);
        }
        // After observing the server's EOF, close the peer half so terminal drains can join.
        if (frame is null) { await _connection.Output.CompleteAsync(); }
        return frame;
    }

    /// <summary>
    /// Reads the next frame, asserting the stream did not end.
    /// </summary>
    public async Task<ProtocolFrame> ExpectAsync(ProtocolMessageType type)
    {
        ProtocolFrame? frame = await ReadResponseAsync(60, type == ProtocolMessageType.Diagnostics);

        frame.ShouldNotBeNull();
        frame.Value.Type.ShouldBe(type);
        return frame.Value;
    }

    /// <summary>
    /// Runs the startup → authenticate → ready handshake to completion.
    /// </summary>
    public async Task HandshakeAsync(string database = GraphServerHarness.DatabaseName, string principal = "tester")
    {
        await SendAsync(ProtocolMessageType.Startup, new ProtocolStartupMessage(ProtocolVersion.Current, database, principal).Encode());
        await ExpectAsync(ProtocolMessageType.Authenticate);
        await SendAsync(ProtocolMessageType.AuthenticateResponse);
        await ExpectAsync(ProtocolMessageType.Ready);
    }

    public async ValueTask DisposeAsync()
    {
        await _reader.DisposeAsync();
        await _writer.DisposeAsync();
        await _connection.DisposeAsync();
    }
}
