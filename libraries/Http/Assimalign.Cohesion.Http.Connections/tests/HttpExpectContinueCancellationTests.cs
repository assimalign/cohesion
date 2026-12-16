using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;

using Xunit;

using Assimalign.Cohesion.Http.Connections.Internal;
using Assimalign.Cohesion.Http.Connections.Tests.TestObjects;

namespace Assimalign.Cohesion.Http.Connections.Tests;

/// <summary>
/// Verifies cancellation and failure precedence when the first body read sends 100 Continue.
/// </summary>
public class HttpExpectContinueCancellationTests
{
    private static readonly TimeSpan _timeout = TimeSpan.FromSeconds(10);

    [Theory(DisplayName = "Cohesion Test [Http.Connections] - Http1 Continue: A peer lost during the interim flush should cancel the body read with the exchange token")]
    [InlineData(false, false, false)]
    [InlineData(false, false, true)]
    [InlineData(true, false, false)]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    [InlineData(true, true, true)]
    public async Task Http1_ReadAsync_OnPeerLossDuringInterimFlush_ShouldCancelWithExchangeToken(
        bool closeBeforeFailure, bool observeCancellation, bool passCallerToken)
    {
        // Arrange — the peer withholds its body while the first read flushes 100 Continue.
        byte[] head = Encoding.ASCII.GetBytes(
            "POST /upload HTTP/1.1\r\nHost: api.test\r\nContent-Length: 5\r\nExpect: 100-continue\r\n\r\n");
        TestConnection transport = new(head, completeInput: false);
        InterimFlushConnection output = new(transport);
        HttpConnectionListenerOptions options = new();
        options.UseHttp1(new TestConnectionListener(output), http1 => http1.Limits.MinRequestBodyDataRate = null);
        await using HttpConnectionListener listener = new(options);
        await listener.BindAsync(CancellationToken.None);
        await using IHttpConnection connection = await listener.AcceptAsync();
        IHttpConnectionContext context = await connection.OpenAsync();
        await using IAsyncEnumerator<IHttpContext> contexts = context.ReceiveAsync().GetAsyncEnumerator();
        (await contexts.MoveNextAsync()).ShouldBeTrue();
        IHttpContext exchange = contexts.Current;

        // Act / Assert
        await VerifyPeerLossAsync(exchange, output, () => transport.Abort(new IOException("The peer disconnected.")),
            closeBeforeFailure, observeCancellation, passCallerToken);
        ((Http1RequestBodyStream)exchange.Request.Body).RejectedStatusCode.ShouldBeNull();
    }

    [Theory(DisplayName = "Cohesion Test [Http.Connections] - Http2 Continue: A peer lost during the interim flush should cancel the body read with the exchange token")]
    [InlineData(false, false, false)]
    [InlineData(false, false, true)]
    [InlineData(true, false, false)]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    [InlineData(true, true, true)]
    public async Task Http2_ReadAsync_OnPeerLossDuringInterimFlush_ShouldCancelWithExchangeToken(
        bool closeBeforeFailure, bool observeCancellation, bool passCallerToken)
    {
        // Arrange
        InterimFlushConnection? output = null;
        await using Http2TestPeer peer = await Http2TestPeer.ConnectAsync(
            configure: http2 => http2.Limits.MinRequestBodyDataRate = null,
            decorate: transport => output = new InterimFlushConnection(transport));
        await peer.SendHeadersAsync(1, endStream: false,
            Http2TestPeer.Request("POST", "/upload", ("content-length", "5"), ("expect", "100-continue")));
        Http2Context exchange = (Http2Context)await peer.ReceiveContextAsync();
        await peer.SyncAsync();

        // Act / Assert
        await VerifyPeerLossAsync(exchange, output.ShouldNotBeNull(), peer.Transport.CompleteInput,
            closeBeforeFailure, observeCancellation, passCallerToken);
        exchange.Stream.ClientFaultStatusCode.ShouldBeNull();
    }

    /// <summary>
    /// Verifies that a body rejection latched during the interim flush survives peer loss and a failed flush.
    /// </summary>
    /// <returns>A task that completes after the read reports the original rejection.</returns>
    [Fact(DisplayName = "Cohesion Test [Http.Connections] - Http2 Continue: A body fault racing the interim flush should retain precedence")]
    public async Task Http2_ReadAsync_OnBodyFaultDuringInterimFlush_ShouldKeepLatchedFailure()
    {
        // Arrange
        InterimFlushConnection? output = null;
        Http2OutputTapConnection? tap = null;
        await using Http2TestPeer peer = await Http2TestPeer.ConnectAsync(
            decorate: transport =>
            {
                tap = new Http2OutputTapConnection(transport);
                return output = new InterimFlushConnection(tap);
            });
        await peer.SendHeadersAsync(1, endStream: false,
            Http2TestPeer.Request("POST", "/upload", ("content-length", "5"), ("expect", "100-continue")));
        Http2Context exchange = (Http2Context)await peer.ReceiveContextAsync();
        InterimFlushConnection writer = output.ShouldNotBeNull();
        IOException bodyFailure = new("The body exceeded its configured limit.");
        Task<int> pending;
        try
        {
            // Arm as soon as the PING ACK is readable, before the pump's explicit flush.
            Http2OutputTapConnection.FrameHeader lastFrame = default;
            tap.ShouldNotBeNull().OnFrameStarted = frame =>
            {
                lastFrame = frame;
                if (frame.Type == Http2WireFrame.PingType)
                {
                    writer.HoldFlush(observeCancellation: false);
                }
            };
            await peer.SyncAsync();
            pending = exchange.Request.Body.ReadAsync(new byte[1], CancellationToken.None).AsTask();
            await writer.FlushEntered.WaitAsync(_timeout);
            lastFrame.Type.ShouldBe(Http2WireFrame.HeadersType);
            lastFrame.StreamId.ShouldBe(1);

            // Act — a transport body rejection wins before the output reports its own failure.
            exchange.Stream.LatchClientFault(HttpStatusCode.ContentTooLarge, bodyFailure);
            peer.Transport.CompleteInput();
            await exchange.RequestCancelled.WhenCancelledAsync();
        }
        finally
        {
            writer.FailFlush(new IOException("The interim flush failed."));
        }

        // Assert
        IOException failure = await Should.ThrowAsync<IOException>(() => pending.WaitAsync(_timeout));
        failure.ShouldBeSameAs(bodyFailure);
        exchange.Stream.ClientFaultStatusCode.ShouldBe(HttpStatusCode.ContentTooLarge);
    }

    [Fact(DisplayName = "Cohesion Test [Http.Connections] - Http1 Continue: Caller-only cancellation during the interim flush should preserve the caller token")]
    public async Task Http1_ReadAsync_OnCallerCancellationDuringInterimFlush_ShouldKeepCallerToken()
    {
        // Arrange — preserve the caller-only cancellation contract from before exchange linkage.
        byte[] head = Encoding.ASCII.GetBytes(
            "POST /upload HTTP/1.1\r\nHost: api.test\r\nContent-Length: 5\r\nExpect: 100-continue\r\n\r\n");
        TestConnection transport = new(head, completeInput: false);
        InterimFlushConnection output = new(transport);
        HttpConnectionListenerOptions options = new();
        options.UseHttp1(new TestConnectionListener(output), http1 => http1.Limits.MinRequestBodyDataRate = null);
        await using HttpConnectionListener listener = new(options);
        await listener.BindAsync(CancellationToken.None);
        await using IHttpConnection connection = await listener.AcceptAsync();
        IHttpConnectionContext context = await connection.OpenAsync();
        await using IAsyncEnumerator<IHttpContext> contexts = context.ReceiveAsync().GetAsyncEnumerator();
        (await contexts.MoveNextAsync()).ShouldBeTrue();

        // Act / Assert
        await VerifyCallerCancellationAsync(contexts.Current, output, () => transport.Abort());
    }

    [Fact(DisplayName = "Cohesion Test [Http.Connections] - Http2 Continue: Caller-only cancellation during the interim flush should preserve the caller token")]
    public async Task Http2_ReadAsync_OnCallerCancellationDuringInterimFlush_ShouldKeepCallerToken()
    {
        // Arrange — the independently cancelled caller must not cancel the exchange.
        InterimFlushConnection? output = null;
        await using Http2TestPeer peer = await Http2TestPeer.ConnectAsync(
            decorate: transport => output = new InterimFlushConnection(transport));
        await peer.SendHeadersAsync(1, endStream: false,
            Http2TestPeer.Request("POST", "/upload", ("content-length", "5"), ("expect", "100-continue")));
        IHttpContext exchange = await peer.ReceiveContextAsync();
        await peer.SyncAsync();

        // Act / Assert
        await VerifyCallerCancellationAsync(exchange, output.ShouldNotBeNull(), peer.Transport.CompleteInput);
    }

    private static async Task VerifyCallerCancellationAsync(
        IHttpContext exchange, InterimFlushConnection output, Action disconnect)
    {
        using CancellationTokenSource caller = new();
        Task pending = Task.CompletedTask;
        output.HoldFlush(observeCancellation: true);
        try
        {
            pending = exchange.Request.Body.ReadAsync(new byte[1], caller.Token).AsTask();
            await output.FlushEntered.WaitAsync(_timeout);
            pending.IsCompleted.ShouldBeFalse();

            // Act
            caller.Cancel();

            // Assert
            OperationCanceledException failure = await Should.ThrowAsync<OperationCanceledException>(() => pending.WaitAsync(_timeout));
            failure.CancellationToken.ShouldBe(caller.Token);
            exchange.RequestCancelled.IsCancellationRequested.ShouldBeFalse();
        }
        finally
        {
            output.FailFlush(new IOException("Release the test's interim flush."));
            disconnect();
            await ObserveReadAsync(pending);
        }
    }

    private static async Task VerifyPeerLossAsync(
        IHttpContext exchange, InterimFlushConnection output, Action disconnect,
        bool closeBeforeFailure, bool observeCancellation, bool passCallerToken)
    {
        using CancellationTokenSource caller = new();
        CancellationToken exchangeToken = exchange.RequestCancelled;
        Task pending = Task.CompletedTask;
        output.HoldFlush(observeCancellation);
        try
        {
            pending = exchange.Request.Body.ReadAsync(new byte[1],
                passCallerToken ? caller.Token : CancellationToken.None).AsTask();
            await output.FlushEntered.WaitAsync(_timeout);
            pending.IsCompleted.ShouldBeFalse();

            // Act — model both the driver's closure-first and pipe-failure-first ordering.
            if (closeBeforeFailure)
            {
                disconnect();
                await exchangeToken.WhenCancelledAsync();
            }

            if (!observeCancellation)
            {
                output.FailFlush(new IOException("The peer disconnected during the interim flush."));
            }

            // Assert — a tokenless pending flush must wake too, and caller tokens cannot replace the exchange's.
            OperationCanceledException failure = await Should.ThrowAsync<OperationCanceledException>(() => pending.WaitAsync(_timeout));
            exchangeToken.IsCancellationRequested.ShouldBeTrue();
            failure.CancellationToken.ShouldBe(exchangeToken);
            caller.IsCancellationRequested.ShouldBeFalse();
        }
        finally
        {
            output.FailFlush(new IOException("Release the test's interim flush."));
            disconnect();
            await ObserveReadAsync(pending);
        }
    }

    // A failed assertion can leave the read waiting for input. Disconnect first and bound cleanup too.
    private static Task ObserveReadAsync(Task pending, CancellationToken cancellationToken = default)
        => pending.ContinueWith(static read => { _ = read.Exception; }, CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default).WaitAsync(_timeout, cancellationToken);
}
