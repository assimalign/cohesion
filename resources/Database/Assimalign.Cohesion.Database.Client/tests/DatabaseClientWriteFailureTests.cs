using System;
using System.Diagnostics.Tracing;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Connections;
using Assimalign.Cohesion.Database.Client.Internal;
using Assimalign.Cohesion.Database.Protocol;
using Assimalign.Cohesion.Database.Types;
using static Assimalign.Cohesion.Database.Client.Tests.ScriptedClientPeer;

namespace Assimalign.Cohesion.Database.Client.Tests;

/// <summary>
/// Covers a peer that rejects a handshake or ends a session while the client is writing.
/// </summary>
[Collection(nameof(DatabaseClientEventSourceCollection))]
public sealed class DatabaseClientWriteFailureTests
{
    private const string reason = "The server is unavailable.";

    [Theory(DisplayName = "Cohesion Test [Database.Client] - A failed handshake write reports the server's rejection once")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConnectAsync_FailedHandshakeWrite_ShouldReportRejection(bool authentication)
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var peer = new ScriptedClientPeer(async channel =>
        {
            await ExpectAsync(channel, ProtocolMessageType.Startup, timeout.Token);
            if (authentication)
            {
                await SendAsync(channel, ProtocolMessageType.Authenticate, timeout.Token);
                await ExpectAsync(channel, ProtocolMessageType.AuthenticateResponse, timeout.Token);
            }
            await RejectAsync(channel, authentication, timeout.Token);
        }, failFlush: authentication ? 2 : 1);
        using var recorder = new EventSourceRecorder(DatabaseClientEventSource.Log, EventLevel.Verbose);
        await using var client = peer.CreateClient();

        // Act
        var error = await Should.ThrowAsync<TestClientException>(() =>
            client.ConnectAsync(timeout.Token).AsTask());

        // Assert
        AssertRejection(error, authentication);
        var failed = recorder.Events.Where(e => Equals(e.Payload?[0], peer.Database)).ShouldHaveSingleItem();
        failed.EventId.ShouldBe(2);
        failed.Payload![2].ShouldBe(nameof(ProtocolErrorCode.Unavailable));
        failed.Payload[3].ShouldBe(reason);
    }

    [Theory(DisplayName = "Cohesion Test [Database.Client] - A failed request write reports a single break with the server's reason")]
    [InlineData("materialized")]
    [InlineData("streaming")]
    [InlineData("second write")]
    public async Task ExecuteAsync_FailedRequestWrite_ShouldReportTerminalError(string request)
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        bool second = request == "second write";
        var peer = new ScriptedClientPeer(async channel =>
        {
            await HandshakeAsync(channel, timeout.Token);
            await ExpectAsync(channel, request == "materialized" ? ProtocolMessageType.Ping : (ProtocolMessageType)64, timeout.Token);
            if (second)
            {
                await SendAsync(channel, (ProtocolMessageType)65, timeout.Token);
                await SendAsync(channel, (ProtocolMessageType)66, timeout.Token);
                await ExpectAsync(channel, (ProtocolMessageType)66, timeout.Token);
            }
            await RejectAsync(channel, second, timeout.Token);
        }, failFlush: second ? 4 : 3);
        using var recorder = new EventSourceRecorder(DatabaseClientEventSource.Log, EventLevel.Verbose);
        await using var client = peer.CreateClient();
        await using var connection = await client.ConnectAsync(timeout.Token);

        // Act
        var error = await Should.ThrowAsync<TestClientException>(async () =>
        {
            if (second)
            {
                await connection.ExecuteAsync(new TwoFrameExchange(), timeout.Token);
            }
            else if (request == "streaming")
            {
                await using var stream = await connection.ExecuteStreamingAsync(StreamingClientTestHarness.CreateExchange(), timeout.Token);
            }
            else
            {
                await connection.ExecuteAsync(StreamingClientTestHarness.CreatePing(), timeout.Token);
            }
        });

        // Assert
        AssertRejection(error, second);
        connection.IsOpen.ShouldBeFalse();
        peer.Transport.ShouldNotBeNull().State.ShouldBe(ConnectionState.Aborted);
        var events = recorder.Events.Where(e => Equals(e.Payload?[0], peer.Database)).ToArray();
        events.ShouldNotContain(e => e.EventId == 7);
        var broken = events.Where(e => e.EventId == 4).ShouldHaveSingleItem();
        broken.Payload![1].ShouldBe(nameof(ProtocolErrorCode.Unavailable));
        broken.Payload[2].ShouldBe(reason);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Client] - A failure of the exchange's own work is not taken for a failed write")]
    public async Task ExecuteAsync_SourceFailure_ShouldReportThatFailure()
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var peer = new ScriptedClientPeer(async channel =>
        {
            await HandshakeAsync(channel, timeout.Token);
            await ExpectAsync(channel, (ProtocolMessageType)64, timeout.Token);
            await RejectAsync(channel, diagnostics: false, timeout.Token);
        });
        await using var client = peer.CreateClient();
        await using var connection = await client.ConnectAsync(timeout.Token);
        var failure = new IOException("The source stream failed.");

        // Act
        var error = await Should.ThrowAsync<TestClientException>(
            () => connection.ExecuteAsync(new FailingSourceExchange(peer.Session, failure), timeout.Token).AsTask());

        // Assert
        error.Code.ShouldBe(ProtocolErrorCode.Internal);
        error.Message.ShouldBe("The connection failed during an exchange.");
        error.InnerException.ShouldBeSameAs(failure);
        connection.IsOpen.ShouldBeFalse();
    }

    [Theory(DisplayName = "Cohesion Test [Database.Client] - EOF without a reason preserves the failed write")]
    [InlineData(false, false, "The connection failed while sending a frame.")]
    [InlineData(true, false, "The connection failed during an exchange.")]
    [InlineData(true, true, "The connection failed during an exchange.")]
    public async Task WriteAsync_NoServerError_ShouldKeepTransportFailure(bool statement, bool diagnostics, string message)
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var peer = new ScriptedClientPeer(async channel =>
        {
            if (statement)
            {
                await HandshakeAsync(channel, timeout.Token);
                await ExpectAsync(channel, ProtocolMessageType.Ping, timeout.Token);
            }
            else
            {
                await ExpectAsync(channel, ProtocolMessageType.Startup, timeout.Token);
            }
            if (diagnostics)
            {
                await SendDiagnosticsAsync(channel, timeout.Token);
            }
        }, failFlush: statement ? 3 : 1);
        await using var client = peer.CreateClient();

        // Act
        var error = await Should.ThrowAsync<TestClientException>(async () =>
        {
            await using var connection = await client.ConnectAsync(timeout.Token);
            await connection.ExecuteAsync(StreamingClientTestHarness.CreatePing(), timeout.Token);
        });

        // Assert
        error.Code.ShouldBe(ProtocolErrorCode.Internal);
        error.Message.ShouldBe(message);
        error.InnerException.ShouldBeOfType<IOException>().InnerException
            .ShouldBeSameAs(peer.Transport.ShouldBeOfType<FailingFlushConnection>().Failure);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Client] - Caller cancellation ends the search for a silent peer's reason")]
    public async Task ConnectAsync_SilentPeer_ShouldStopReadingOnCallerCancellation()
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var caller = new CancellationTokenSource();
        var received = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var peer = new ScriptedClientPeer(async channel =>
        {
            await ExpectAsync(channel, ProtocolMessageType.Startup, timeout.Token);
            received.SetResult();
            (await channel.Reader.ReadFrameAsync(timeout.Token)).ShouldBeNull();
        }, failFlush: 1, silent: true);
        await using var client = peer.CreateClient();
        var pending = client.ConnectAsync(caller.Token).AsTask();
        await received.Task.WaitAsync(timeout.Token);
        pending.IsCompleted.ShouldBeFalse();

        // Act
        caller.Cancel();
        var error = await Should.ThrowAsync<TestClientException>(() =>
            pending.WaitAsync(TimeSpan.FromSeconds(2)));

        // Assert
        error.Code.ShouldBe(ProtocolErrorCode.Internal);
        error.InnerException.ShouldBeOfType<IOException>().InnerException
            .ShouldBeSameAs(peer.Transport.ShouldBeOfType<FailingFlushConnection>().Failure);
        await peer.Session;
    }

    [Theory(DisplayName = "Cohesion Test [Database.Client] - A failed write cannot legitimize an invalid Error frame")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConnectAsync_InvalidRejection_ShouldReportProtocolViolation(bool malformed)
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var peer = new ScriptedClientPeer(async channel =>
        {
            await ExpectAsync(channel, ProtocolMessageType.Startup, timeout.Token);
            byte[] payload = malformed ? [0] : new ProtocolErrorMessage(ProtocolErrorCode.ConnectionFailure, reason).Encode();
            await SendAsync(channel, ProtocolMessageType.Error, timeout.Token, payload);
        }, failFlush: 1);
        await using var client = peer.CreateClient();

        // Act
        var error = await Should.ThrowAsync<TestClientException>(() =>
            client.ConnectAsync(timeout.Token).AsTask());

        // Assert
        error.Code.ShouldBe(ProtocolErrorCode.ProtocolViolation);
        if (malformed)
        {
            error.InnerException.ShouldBeOfType<ProtocolException>();
        }
        else
        {
            error.Message.ShouldContain(nameof(ProtocolErrorCode.ConnectionFailure), Case.Sensitive);
        }
    }

    private static async Task RejectAsync(ProtocolChannel channel, bool diagnostics, CancellationToken token)
    {
        if (diagnostics)
        {
            await SendDiagnosticsAsync(channel, token);
        }
        await SendAsync(channel, ProtocolMessageType.Error, token, new ProtocolErrorMessage(ProtocolErrorCode.Unavailable, reason).Encode());
    }

    private static Task SendDiagnosticsAsync(ProtocolChannel channel, CancellationToken token)
        => SendAsync(channel, ProtocolMessageType.Diagnostics, token,
            new ProtocolDiagnosticsMessage([new(ProtocolDiagnosticSeverity.Error, "CK06008", "In use.", 2, 5, 1)]).Encode());

    private static void AssertRejection(DatabaseClientException error, bool diagnostics)
    {
        error.Code.ShouldBe(ProtocolErrorCode.Unavailable);
        error.Message.ShouldBe(reason);
        if (!diagnostics)
        {
            error.Diagnostics.ShouldBeEmpty();
            return;
        }

        var entry = error.Diagnostics.ShouldHaveSingleItem();
        entry.Code.ShouldBe("CK06008");
        entry.Severity.ShouldBe(DiagnosticSeverity.Error);
        entry.Message.ShouldBe("In use.");
        entry.Start.ShouldBe(2);
        entry.End.ShouldBe(5);
        entry.Line.ShouldBe(1);
    }
}
