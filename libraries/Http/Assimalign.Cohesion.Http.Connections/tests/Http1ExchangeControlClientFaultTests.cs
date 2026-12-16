using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;

using Xunit;

using Assimalign.Cohesion.Http.Connections.Tests.TestObjects;

namespace Assimalign.Cohesion.Http.Connections.Tests;

/// <summary>
/// The HTTP/1.1 exchange control's client-fault report (#1340). A body read after dispatch that fails
/// on the client's side throws, and the transport latches the status it answers with: <c>400</c> for
/// malformed chunked framing (#1333), <c>413</c> over the body-size cap and <c>408</c> below the minimum
/// data rate (#1339). A body the peer cuts short cancels the exchange (#1439).
/// <see cref="IHttpExchangeControl.ClientFaultStatusCode"/> reports that status to the
/// code that observes the exception, so it can tell the client's fault from the application's.
/// </summary>
public class Http1ExchangeControlClientFaultTests
{
    [Theory(DisplayName = "Cohesion Test [Http.Connections] - Http1 Client Fault: DuplexConnection loss should cancel pending and later reads with the exchange token")]
    [InlineData(false, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, false, false)]
    [InlineData(true, true, false)]
    [InlineData(false, false, true)]
    [InlineData(false, true, true)]
    [InlineData(true, false, true)]
    [InlineData(true, true, true)]
    public async Task ReadBody_OnConnectionLoss_ShouldCancelWithExchangeToken(bool gated, bool chunked, bool pendingRead)
    {
        // Arrange — connection closure alone must cancel the exchange, even before a read.
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(10));
        string framing = chunked ? "Transfer-Encoding: chunked\r\n\r\n10\r\na" : "Content-Length: 16\r\n\r\na";
        TestConnection transport = new(HttpProtocolPayloadFactory.CreateHttp1Request(
            "POST /upload HTTP/1.1\r\nHost: api.test\r\n" + framing), completeInput: false);
        HttpConnectionListenerOptions options = new();
        options.UseHttp1(new TestConnectionListener(transport), http1 =>
            http1.Limits.MinRequestBodyDataRate = gated ? new HttpMinDataRate(1, TimeSpan.FromMinutes(1)) : null);
        options.Interceptors.Add(new ControlCapturingInterceptor());
        await using HttpConnectionListener listener = new(options);
        await listener.BindAsync(timeout.Token);
        await using IHttpConnection connection = await listener.AcceptAsync(timeout.Token);
        IHttpConnectionContext connectionContext = await connection.OpenAsync(timeout.Token);
        await using var requests = connectionContext.ReceiveAsync(timeout.Token).GetAsyncEnumerator();
        (await requests.MoveNextAsync()).ShouldBeTrue();
        await using IHttpContext exchange = requests.Current;
        IHttpExchangeControl control = exchange.Features.Get<CapturedControlFeature>().ShouldNotBeNull().Control;
        CancellationToken requestToken = exchange.RequestCancelled;
        Task<int>? pending = null;
        if (pendingRead)
        {
            (await exchange.Request.Body.ReadAsync(new byte[1], timeout.Token)).ShouldBe(1);
            pending = exchange.Request.Body.ReadAsync(new byte[1], timeout.Token).AsTask();
            pending.IsCompleted.ShouldBeFalse();
        }
        TaskCompletionSource cancelled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using CancellationTokenRegistration registration = requestToken.Register(() => cancelled.TrySetResult());

        // Act
        transport.Abort();
        await Task.WhenAny(cancelled.Task, Task.Delay(100, timeout.Token));

        // Assert
        requestToken.IsCancellationRequested.ShouldBeTrue();
        if (pending is not null)
        {
            Exception? failure = await Record.ExceptionAsync(async () => await pending.WaitAsync(timeout.Token));
            failure.ShouldBeAssignableTo<OperationCanceledException>().CancellationToken.ShouldBe(requestToken);
        }
        Exception? later = await Record.ExceptionAsync(async () => await exchange.Request.Body.ReadAsync(new byte[1], timeout.Token));
        later.ShouldBeAssignableTo<OperationCanceledException>().CancellationToken.ShouldBe(requestToken);
        control.ClientFaultStatusCode.ShouldBeNull();
    }

    [Fact(DisplayName = "Cohesion Test [Http.Connections] - Http1 Client Fault: A malformed chunked body should be reported as a 400 client fault once the read fails")]
    public async Task ClientFaultStatusCode_OnMalformedChunkedBody_ShouldReportBadRequest()
    {
        // Arrange — "zz" is not a chunk size (RFC 9112 §7.1).
        byte[] payload = HttpProtocolPayloadFactory.CreateHttp1Request(
            "POST /upload HTTP/1.1\r\nHost: api.test\r\nTransfer-Encoding: chunked\r\n\r\n"
            + "zz\r\nabc\r\n0\r\n\r\n");

        // Act
        Observed observed = await ServeAsync(payload, http1 => { });

        // Assert
        observed.BeforeRead.ShouldBeNull();
        observed.ReadFailure.ShouldBeOfType<InvalidDataException>();
        observed.AfterRead.ShouldBe(HttpStatusCode.BadRequest);
        observed.Output.ShouldStartWith("HTTP/1.1 400");
    }

    [Fact(DisplayName = "Cohesion Test [Http.Connections] - Http1 Client Fault: A body over the size cap should be reported as a 413 client fault once the read fails")]
    public async Task ClientFaultStatusCode_OnBodyOverCap_ShouldReportContentTooLarge()
    {
        // Arrange
        byte[] payload = HttpProtocolPayloadFactory.CreateHttp1Request(
            "POST /upload HTTP/1.1\r\nHost: api.test\r\nContent-Length: 32\r\n\r\n" + new string('a', 32));

        // Act
        Observed observed = await ServeAsync(payload, http1 => http1.Limits.MaxRequestBodySize = 16);

        // Assert
        observed.BeforeRead.ShouldBeNull();
        observed.ReadFailure.ShouldBeAssignableTo<IOException>();
        observed.AfterRead.ShouldBe(HttpStatusCode.RequestEntityTooLarge);
        observed.Output.ShouldStartWith("HTTP/1.1 413");
    }

    [Fact(DisplayName = "Cohesion Test [Http.Connections] - Http1 Client Fault: A body below the minimum data rate should be reported as a 408 client fault once the read fails")]
    public async Task ClientFaultStatusCode_OnBodyBelowMinimumDataRate_ShouldReportRequestTimeout()
    {
        // Arrange — the head declares a body the peer never sends.
        byte[] head = HttpProtocolPayloadFactory.CreateHttp1Request(
            "POST /upload HTTP/1.1\r\nHost: api.test\r\nContent-Length: 100\r\n\r\n");

        // Act
        Observed observed = await ServeAsync(
            head,
            http1 => http1.Limits.MinRequestBodyDataRate = new HttpMinDataRate(bytesPerSecond: 1000, gracePeriod: TimeSpan.FromMilliseconds(100)),
            completeInput: false);

        // Assert
        observed.ReadFailure.ShouldBeAssignableTo<IOException>();
        observed.AfterRead.ShouldBe(HttpStatusCode.RequestTimeout);
        observed.Output.ShouldStartWith("HTTP/1.1 408");
    }

    [Theory(DisplayName = "Cohesion Test [Http.Connections] - Http1 Client Fault: A body the peer cuts short should cancel the exchange without a client fault")]
    [InlineData("Content-Length: 100\r\n\r\n{")]
    [InlineData("Transfer-Encoding: chunked\r\n\r\n10\r\nshort")]
    [InlineData("Transfer-Encoding: chunked\r\n\r\n5\r\nhello\r\n")]
    [InlineData("Transfer-Encoding: chunked\r\n\r\n1")]
    public async Task ClientFaultStatusCode_OnBodyCutShortByThePeer_ShouldReportCancellation(string framingAndBody)
    {
        // Arrange — the peer closes its side before the body its framing declared is complete: a
        // Content-Length body short of its length, a chunk cut off inside its data, a chunked body cut
        // off before the next chunk-size line, and one cut off inside a chunk-size line. Decision 45
        // classifies loss of the connection as cancellation, including incomplete framing EOF.
        byte[] payload = HttpProtocolPayloadFactory.CreateHttp1Request(
            "POST /upload HTTP/1.1\r\nHost: api.test\r\n" + framingAndBody);

        // Act
        Observed observed = await ServeAsync(payload, http1 => { });

        // Assert
        observed.BeforeRead.ShouldBeNull();
        observed.ReadFailure.ShouldBeAssignableTo<OperationCanceledException>();
        observed.AfterRead.ShouldBeNull();
    }

    [Fact(DisplayName = "Cohesion Test [Http.Connections] - Http1 Client Fault: A well-formed body should report no client fault")]
    public async Task ClientFaultStatusCode_OnWellFormedChunkedBody_ShouldReportNull()
    {
        // Arrange
        byte[] payload = HttpProtocolPayloadFactory.CreateHttp1Request(
            "POST /upload HTTP/1.1\r\nHost: api.test\r\nTransfer-Encoding: chunked\r\n\r\n"
            + "3\r\nabc\r\n0\r\n\r\n");

        // Act
        Observed observed = await ServeAsync(payload, http1 => { });

        // Assert
        observed.ReadFailure.ShouldBeNull();
        observed.AfterRead.ShouldBeNull();
        observed.Output.ShouldStartWith("HTTP/1.1 200");
    }

    /// <summary>
    /// Serves the one request on a connection whose listener registers a response interceptor that
    /// captures the exchange control, reads the request body to its end, and sends the response. Returns
    /// the control's report before and after the read, the read's failure, and everything the server
    /// wrote.
    /// </summary>
    private static async Task<Observed> ServeAsync(
        byte[] payload,
        Action<Http1ConnectionListenerOptions> configure,
        bool completeInput = true)
    {
        TestConnection transport = new(payload, completeInput: completeInput);
        HttpConnectionListenerOptions options = new();
        options.UseHttp1(new TestConnectionListener(transport), configure);
        options.Interceptors.Add(new ControlCapturingInterceptor());

        Observed observed = new();

        await using (HttpConnectionListener listener = new(options))
        {
            await listener.BindAsync(CancellationToken.None);
            await using IHttpConnection connection = await listener.AcceptAsync();
            IHttpConnectionContext connectionContext = await connection.OpenAsync();

            await foreach (IHttpContext exchange in connectionContext.ReceiveAsync())
            {
                IHttpExchangeControl control = exchange.Features.Get<CapturedControlFeature>().ShouldNotBeNull().Control;

                observed.BeforeRead = control.ClientFaultStatusCode;
                observed.ReadFailure = await TryReadToEndAsync(exchange.Request.Body);
                observed.AfterRead = control.ClientFaultStatusCode;

                await connectionContext.SendAsync(exchange);
            }
        }

        observed.Output = System.Text.Encoding.ASCII.GetString(await transport.ReadOutputAsync().WaitAsync(TimeSpan.FromSeconds(10)));
        return observed;
    }

    private static async Task<Exception?> TryReadToEndAsync(Stream body)
    {
        try
        {
            byte[] buffer = new byte[256];
            while (await body.ReadAsync(buffer).AsTask().WaitAsync(TimeSpan.FromSeconds(10)) > 0)
            {
            }

            return null;
        }
        catch (Exception exception)
        {
            return exception;
        }
    }

    private sealed class Observed
    {
        public HttpStatusCode? BeforeRead { get; set; }

        public Exception? ReadFailure { get; set; }

        public HttpStatusCode? AfterRead { get; set; }

        public string Output { get; set; } = string.Empty;
    }

    /// <summary>
    /// Takes every exchange into the response phase and publishes its control as a feature.
    /// </summary>
    private sealed class ControlCapturingInterceptor : HttpExchangeInterceptor
    {
        public override HttpInterceptorScopes Scopes => HttpInterceptorScopes.Response;

        public override void BeforeResponse(HttpExchangeInterceptorResponseContext context)
        {
            context.Features.Set(new CapturedControlFeature(context.Control.ShouldNotBeNull()));
        }
    }

    private sealed class CapturedControlFeature : IHttpFeature
    {
        public CapturedControlFeature(IHttpExchangeControl control)
        {
            Control = control;
        }

        public string Name => nameof(CapturedControlFeature);

        public IHttpExchangeControl Control { get; }
    }
}
