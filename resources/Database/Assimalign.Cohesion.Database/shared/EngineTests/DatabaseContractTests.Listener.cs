using System;
using System.Diagnostics.Tracing;
using System.IO;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Connections;
using Assimalign.Cohesion.Connections.InMemory;
using Assimalign.Cohesion.Database.Protocol;
using Assimalign.Cohesion.Testing;

// Deviates from RootNamespace because each model supplies its own server.
namespace Assimalign.Cohesion.Database.Tests;

public sealed partial class DatabaseContractTests
{
    [Theory(DisplayName = "Cohesion Test [Database] - A listener that ends under a running server is reported, its sessions keep running, and the stop ends them before it throws the failure (#2316)")]
    [InlineData("failed")]
    [InlineData("aborted")]
    [InlineData("released")]
    public async Task StopAsync_ListenerEndedWhileRunning_ShouldEndSessionsAndThrowTheFailure(string kind)
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = timeout.Token;
        await using var connections = new InMemoryConnectionListener();
        var listener = new EndingListener(connections);
        await using var engine = await CreateBuilder().AddDatabase("Sales").AddServer(options => options.Listener = listener).BuildAsync(token);
        var server = engine.Servers.Single();
        using var recorder = RecordServerEvents();
        await server.StartAsync(token);

        await TestWire.ConnectAsync(connections, "Sales", async channel =>
        {
            // Act: accepting ends while a session is open.
            var before = server.Fault;
            Exception? cause = kind switch
            {
                "failed" => new IOException("The socket can no longer accept."),
                "aborted" => new ConnectionAbortedException("The accept was aborted."),
                _ => null,
            };
            if (cause is null) { await connections.DisposeAsync(); }
            else { listener.End(cause); }
            while (!ServerEvents(recorder).Contains("ServerListenerFailed")) { await Task.Delay(10, token); }
            var fault = server.Fault.ShouldNotBeNull();

            // Assert: the session that was accepted keeps its connection.
            before.ShouldBeNull();
            await TestWire.SendAsync(channel, ProtocolMessageType.Ping, ReadOnlyMemory<byte>.Empty, token);
            await TestWire.ReadAsync(channel, ProtocolMessageType.Pong, token);
            server.Sessions.Count.ShouldBe(1);

            // Act: the stop still has a session to end.
            var thrown = await Record.ExceptionAsync(() => server.StopAsync(token));
            var again = await Record.ExceptionAsync(() => server.StopAsync(token));

            // Assert: a released listener reaches the server as a cancellation that nobody asked for.
            thrown.ShouldBeSameAs(fault);
            again.ShouldBeNull();
            server.Fault.ShouldBeSameAs(fault);
            server.Sessions.ShouldBeEmpty();
            listener.WasDisposed.ShouldBeTrue();
            if (cause is null)
            {
                fault.ShouldBeOfType<ConnectionAbortedException>().InnerException.ShouldBeAssignableTo<OperationCanceledException>();
            }
            else
            {
                fault.ShouldBeSameAs(cause);
            }

            ServerEvents(recorder).ShouldBe(["ServerStarted", "ServerListenerFailed", "ServerStopped"]);
            var reported = recorder.Events.Single(item => item.EventName == "ServerListenerFailed" && Equals(item.Payload![0], engine.Name));
            reported.Level.ShouldBe(EventLevel.Error);
            reported.Payload.ShouldBe([engine.Name, engine.Model.ToString(), server.GetType().Name, fault.GetType().FullName, fault.Message]);
        }, token);
    }

    [Theory(DisplayName = "Cohesion Test [Database] - An accept that ends because of the stop is no listener failure, and one that breaks during the stop is (#2316)")]
    [InlineData("canceled")]
    [InlineData("aborted")]
    [InlineData("failed")]
    public async Task StopAsync_AcceptEndsWithTheStop_ShouldReportOnlyAFailure(string kind)
    {
        // Arrange: a listener may answer the canceled accept with either of the first two exceptions.
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = timeout.Token;
        await using var connections = new InMemoryConnectionListener();
        var broken = new IOException("The socket broke.");
        var listener = new EndingListener(connections)
        {
            CanceledAccept = kind switch
            {
                "canceled" => null,
                "aborted" => exception => new ConnectionAbortedException("The accept was canceled.", exception),
                _ => _ => broken,
            },
        };
        await using var engine = await CreateBuilder().AddServer(options => options.Listener = listener).BuildAsync(token);
        var server = engine.Servers.Single();
        using var recorder = RecordServerEvents();
        await server.StartAsync(token);

        // Act
        var thrown = await Record.ExceptionAsync(() => server.StopAsync(token));

        // Assert
        var expected = kind == "failed" ? broken : null;
        thrown.ShouldBeSameAs(expected);
        server.Fault.ShouldBeSameAs(expected);
        listener.WasDisposed.ShouldBeTrue();
        ServerEvents(recorder).ShouldBe(expected is null ? ["ServerStarted", "ServerStopped"] : ["ServerStarted", "ServerListenerFailed", "ServerStopped"]);
    }

    private static EventSourceRecorder RecordServerEvents()
        => new(EventSource.GetSources().Single(source => source.Name == "Assimalign.Cohesion.Database"), EventLevel.Informational);

    // The source is process-wide. These events belong to this class, whose tests run one at a time.
    private static string[] ServerEvents(EventSourceRecorder recorder)
        => [.. recorder.Events.Where(item => item.EventName!.StartsWith("Server", StringComparison.Ordinal)
            && item.EventName != "ServerSessionAuthenticated" && Equals(item.Payload![0], "contracts")).Select(item => item.EventName!)];

    // Accepts from the inner listener until the test ends accepting with a failure of its own.
    private sealed class EndingListener : DuplexConnectionListener
    {
        private readonly InMemoryConnectionListener _inner;
        private readonly TaskCompletionSource<IDuplexConnection> _end = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal EndingListener(InMemoryConnectionListener inner)
        {
            _inner = inner;
        }

        internal Func<Exception, Exception>? CanceledAccept { get; init; }
        internal bool WasDisposed { get; private set; }
        public override ListenerId Id => _inner.Id;
        public override EndPoint EndPoint => _inner.EndPoint;
        public override ConnectionCapabilities Capabilities => _inner.Capabilities;

        internal void End(Exception failure) => _end.SetException(failure);

        public override ValueTask BindAsync(CancellationToken cancellationToken = default) => _inner.BindAsync(cancellationToken);

        protected override async ValueTask<IDuplexConnection> AcceptCoreAsync(CancellationToken cancellationToken = default)
        {
            try
            {
                return await await Task.WhenAny(_inner.AcceptAsync(cancellationToken).AsTask(), _end.Task);
            }
            catch (OperationCanceledException exception) when (CanceledAccept is not null)
            {
                throw CanceledAccept(exception);
            }
        }

        public override async ValueTask DisposeAsync()
        {
            WasDisposed = true;
            await _inner.DisposeAsync();
        }
    }
}
