using System;
using System.Diagnostics.Tracing;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Connections;
using Assimalign.Cohesion.Database.Client.Internal;
using Assimalign.Cohesion.Database.Protocol;
using static Assimalign.Cohesion.Database.Client.Tests.ScriptedClientPeer;

namespace Assimalign.Cohesion.Database.Client.Tests;

/// <summary>
/// Checks what the pool does when a peer ends a session between rentals.
/// </summary>
[Collection(nameof(DatabaseClientEventSourceCollection))]
public sealed class DatabaseClientIdleConnectionTests
{
    [Fact(DisplayName = "Cohesion Test [Database.Client] - A one-slot pool replaces idle sessions closed with and without notice")]
    public async Task ConnectAsync_PeerClosedIdleSessions_ShouldCloseEachAndRedial()
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var returned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int sessions = 0;
        var peer = new ScriptedClientPeer(async channel =>
        {
            int session = ++sessions;
            await HandshakeAsync(channel, timeout.Token);
            await AnswerPingAsync(channel, timeout.Token);
            if (session <= 2)
            {
                await returned.Task.WaitAsync(timeout.Token);
                if (session == 1)
                {
                    await SendNoticeAsync(channel, timeout.Token);
                }
            }
        });
        using var recorder = new EventSourceRecorder(DatabaseClientEventSource.Log, EventLevel.Verbose);
        await using var client = peer.CreateClient();

        // Act
        for (int session = 0; session < 2; session++)
        {
            await using (var lease = await client.ConnectAsync(timeout.Token))
            {
                await lease.ExecuteAsync(StreamingClientTestHarness.CreatePing(), timeout.Token);
            }
            returned.SetResult();
            await peer.Session;
            returned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        await using var replacement = await client.ConnectAsync(timeout.Token);
        var reply = await replacement.ExecuteAsync(StreamingClientTestHarness.CreatePing(), timeout.Token);
        await peer.Session;

        // Assert
        reply.ShouldBe(ProtocolMessageType.Pong);
        peer.Dials.ShouldBe(3);
        recorder.Events.Where(e => Equals(e.Payload?[0], peer.Database) && e.EventId is 1 or 3)
            .Select(e => e.EventName).ShouldBe(["ConnectionOpened", "ConnectionClosed", "ConnectionOpened",
                "ConnectionClosed", "ConnectionOpened"]);
    }

    [Theory(DisplayName = "Cohesion Test [Database.Client] - Idle input or a failed peek retires a still-open connection")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConnectAsync_TransportStillOpen_ShouldDiscardUnusableInput(bool failedPeek)
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var returned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int sessions = 0;
        var peer = new ScriptedClientPeer(async channel =>
        {
            await HandshakeAsync(channel, timeout.Token);
            if (++sessions == 1)
            {
                await returned.Task.WaitAsync(timeout.Token);
                if (!failedPeek)
                {
                    await SendNoticeAsync(channel, timeout.Token);
                }
                ready.SetResult();
                await ExpectAsync(channel, ProtocolMessageType.Terminate, timeout.Token);
                return;
            }
            await AnswerPingAsync(channel, timeout.Token);
        });
        await using var client = peer.CreateClient();
        var first = await client.ConnectAsync(timeout.Token);
        await first.DisposeAsync();
        var closing = peer.Session;
        returned.SetResult();
        await ready.Task.WaitAsync(timeout.Token);
        var idle = peer.Transport.ShouldNotBeNull();
        if (failedPeek)
        {
            await idle.Input.CompleteAsync();
        }
        idle.State.ShouldBe(ConnectionState.Open);
        idle.ConnectionClosed.IsCancellationRequested.ShouldBeFalse();

        // Act
        await using var replacement = await client.ConnectAsync(timeout.Token);
        var reply = await replacement.ExecuteAsync(StreamingClientTestHarness.CreatePing(), timeout.Token);

        // Assert
        reply.ShouldBe(ProtocolMessageType.Pong);
        peer.Dials.ShouldBe(2);
        await closing;
        await peer.Session;
    }

    [Fact(DisplayName = "Cohesion Test [Database.Client] - Renting a healthy idle connection neither dials nor pings")]
    public async Task ConnectAsync_HealthyIdleSession_ShouldReuseWithoutSending()
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var peer = new ScriptedClientPeer(async channel =>
        {
            await HandshakeAsync(channel, timeout.Token);
            await ExpectAsync(channel, ProtocolMessageType.Terminate, timeout.Token);
        });
        await using var client = peer.CreateClient();
        var first = await client.ConnectAsync(timeout.Token);
        await first.DisposeAsync();

        // Act
        var second = await client.ConnectAsync(timeout.Token);
        await second.DisposeAsync();
        await client.DisposeAsync();
        await peer.Session;

        // Assert
        peer.Dials.ShouldBe(1);
    }

    private static async Task AnswerPingAsync(ProtocolChannel channel, CancellationToken token)
    {
        await ExpectAsync(channel, ProtocolMessageType.Ping, token);
        await SendAsync(channel, ProtocolMessageType.Pong, token);
    }

    private static Task SendNoticeAsync(ProtocolChannel channel, CancellationToken token)
        => SendAsync(channel, ProtocolMessageType.Error, token,
            new ProtocolErrorMessage(ProtocolErrorCode.Unavailable, "Idle timeout.").Encode());
}
