using System;
using System.Collections.Generic;
using System.Diagnostics.Tracing;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Connections.InMemory;
using Assimalign.Cohesion.Database.Protocol;
using Assimalign.Cohesion.Testing;

// Deviates from RootNamespace because each model supplies its own engine and protocol family.
namespace Assimalign.Cohesion.Database.Tests;

public sealed partial class DatabaseContractTests
{
    [Theory(DisplayName = "Cohesion Test [Database] - A session of a closed or dropped database hears why it ends, and a new one uses what is there")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Request_DatabaseClosedBesideSession_ShouldReportItAndEndSession(bool dropped)
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        await using var listener = new InMemoryConnectionListener();
        await using var engine = await CreateBuilder().AddServer(options => options.Listener = listener).BuildAsync(token);
        await engine.Servers.Single().StartAsync(token);

        // Act
        var (message, diagnostic) = await CloseBesideSessionAsync(engine, listener, dropped, token);

        // Assert
        message.ShouldBe("Database 'Sales' was closed or dropped. Connect again to use it.");
        diagnostic.Code.ShouldBe("CK07006");
        diagnostic.Message.ShouldBe(message);
        if (dropped)
        {
            engine.TryGetDatabase("Sales", out _).ShouldBeFalse();
            return;
        }

        // A closed database opens again for the next login.
        await TestWire.ConnectAsync(listener, "Sales", async channel =>
        {
            await TestWire.SendAsync(channel, TestWire.Request.Type, TestWire.Request.Payload, token);
            await TestWire.SendAsync(channel, ProtocolMessageType.Ping, ReadOnlyMemory<byte>.Empty, token);
            ProtocolFrame frame;
            do
            {
                frame = (await channel.Reader.ReadFrameAsync(token)).ShouldNotBeNull();
                frame.Type.ShouldNotBe(ProtocolMessageType.Error);
            }
            while (frame.Type != ProtocolMessageType.Pong);
        }, token);
    }

    [Fact(DisplayName = "Cohesion Test [Database] - A disposed object under an open database is not reported as a closed database")]
    public async Task Request_StorageDisposedUnderOpenDatabase_ShouldNotReportClosedDatabase()
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        await using var listener = new InMemoryConnectionListener();
        await using var engine = await CreateBuilder().AddServer(options => options.Listener = listener).BuildAsync(token);
        await engine.Servers.Single().StartAsync(token);
        var database = await engine.CreateDatabaseAsync("Sales", token);
        await TestWire.ConnectAsync(listener, "Sales", async channel =>
        {
            await database.DataStorage.DisposeAsync();

            // Act
            await TestWire.SendAsync(channel, TestWire.Request.Type, TestWire.Request.Payload, token);
            var answer = new List<ProtocolFrame>();
            do
            {
                answer.Add((await channel.Reader.ReadFrameAsync(token)).ShouldNotBeNull());
            }
            while (answer[^1].Type != ProtocolMessageType.Error && !EndsResponse(answer[^1].Type));

            // Assert: the models report this failure in different ways.
            answer.Where(frame => frame.Type == ProtocolMessageType.Error)
                .Select(frame => ProtocolErrorMessage.Decode(frame.Payload.Span).Code)
                .ShouldNotContain(ProtocolErrorCode.Unavailable);
        }, token);
    }

    [Theory(DisplayName = "Cohesion Test [Database] - A login whose database is closed or dropped before it ends hears that")]
    [InlineData("closed")]
    [InlineData("dropped")]
    [InlineData("reopened")]
    public async Task Handshake_DatabaseClosedBesideLogin_ShouldReportItAndRefuse(string change)
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        await using var listener = new InMemoryConnectionListener();
        await using var engine = await CreateBuilder().AddServer(options => options.Listener = listener).BuildAsync(token);
        await engine.Servers.Single().StartAsync(token);
        var database = await engine.CreateDatabaseAsync("Sales", token);

        // Act
        var (message, diagnostics) = await TestWire.ReadRefusalAsync(listener, "Sales", ProtocolErrorCode.Unavailable, token, async () =>
        {
            if (change == "dropped") { await engine.DropDatabaseAsync("Sales", token); }
            else { await database.DisposeAsync(); }
            if (change == "reopened") { await engine.OpenDatabaseAsync("Sales", token); }
        });

        // Assert
        message.ShouldBe("Database 'Sales' was closed or dropped. Connect again to use it.");
        diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CK07006");
    }

    // Each model runs this in its event source collection so another test cannot throttle the events.
    internal static async Task AssertClosedDatabaseEventsAsync(EventSource source, int sessionClosedId, int sessionFaultedId)
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        await using var listener = new InMemoryConnectionListener();
        await using var engine = await CreateBuilder().AddServer(options => options.Listener = listener).BuildAsync(token);
        var server = engine.Servers.Single();
        await server.StartAsync(token);
        using var recorder = new EventSourceRecorder(source, EventLevel.Verbose);

        // Act
        await CloseBesideSessionAsync(engine, listener, dropped: false, token);
        var reopened = await engine.OpenDatabaseAsync("Sales", token);
        await TestWire.ReadRefusalAsync(listener, "Sales", ProtocolErrorCode.Unavailable, token, reopened.DisposeAsync);
        await server.StopAsync(token);

        // Assert
        recorder.Events.ShouldNotContain(item => item.EventId == sessionFaultedId);
        recorder.Events.ShouldNotContain(item => item.Level <= EventLevel.Error);
        recorder.Events.Where(item => item.EventId == sessionClosedId).Select(item => item.Payload![1])
            .ShouldBe(["DatabaseClosed", "HandshakeRefused"]);
    }

    // Closes or drops the database of an idle session and returns the answer to its next request.
    private static async Task<(string Message, ProtocolDiagnostic Diagnostic)> CloseBesideSessionAsync(DatabaseEngine engine,
        InMemoryConnectionListener listener, bool dropped, CancellationToken token)
    {
        (string, ProtocolDiagnostic) answer = default;
        var database = await engine.CreateDatabaseAsync("Sales", token);
        await TestWire.ConnectAsync(listener, "Sales", async channel =>
        {
            if (dropped) { await engine.DropDatabaseAsync("Sales", token); }
            else { await database.DisposeAsync(); }

            await TestWire.SendAsync(channel, TestWire.Request.Type, TestWire.Request.Payload, token);
            var diagnostics = ProtocolDiagnosticsMessage.Decode((await TestWire.ReadAsync(channel, ProtocolMessageType.Diagnostics, token)).Payload.Span);
            var error = ProtocolErrorMessage.Decode((await TestWire.ReadAsync(channel, ProtocolMessageType.Error, token)).Payload.Span);
            error.Code.ShouldBe(ProtocolErrorCode.Unavailable);
            (await channel.Reader.ReadFrameAsync(token)).ShouldBeNull();
            answer = (error.Message, diagnostics.Entries.ShouldHaveSingleItem());
        }, token);
        return answer;
    }
}
