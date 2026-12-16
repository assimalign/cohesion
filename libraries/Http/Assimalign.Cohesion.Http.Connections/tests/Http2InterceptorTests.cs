using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Http.Connections.Internal;
using Assimalign.Cohesion.Http.Connections.Tests.TestObjects;

using Shouldly;

using Xunit;

using static Assimalign.Cohesion.Http.Connections.Tests.TestObjects.RequestInterceptorDoubles;

namespace Assimalign.Cohesion.Http.Connections.Tests;

/// <summary>
/// Exercises the request-parse interceptor seam end to end over the HTTP/2 transport at its
/// context-construction site (<c>Http2Stream.CreateContextAsync</c>, reached from the frame pump's
/// END_HEADERS dispatch): head hooks attaching features and observing read-only headers, body
/// hooks wrapping the streaming request-body stream, the freeze contract, CONNECT body-hook
/// skipping, empty-body invocation, enforcement of the frozen per-request cap, and typed rejection
/// surfaced as an RST_STREAM.
/// </summary>
public class Http2InterceptorTests
{
    [Fact(DisplayName = "Cohesion Test [Http.Connections] - Http2 Interceptors: Head hook should attach a feature visible on the dispatched context")]
    public async Task AfterRequestHead_ShouldAttachFeatureVisibleOnContext()
    {
        byte[] payload = HttpProtocolPayloadFactory.CreateHttp2Request(1, "GET", "/", "http", "api.test");
        HttpConnectionListenerOptions options = new();
        options.Interceptors.Add(new HostFeatureAttachingInterceptor());

        IHttpContext httpContext = await ReceiveFirstContextAsync(payload, options);

        RecordingFeature? feature = httpContext.Features.Get<RecordingFeature>();
        feature.ShouldNotBeNull();
        feature!.ObservedHost.ShouldBe("api.test");
    }

    [Fact(DisplayName = "Cohesion Test [Http.Connections] - Http2 Interceptors: Body hooks should wrap the request stream, last registered outermost")]
    public async Task AfterRequestBody_ShouldWrapStreamInRegistrationOrder()
    {
        byte[] payload = HttpProtocolPayloadFactory.CreateHttp2Request(
            1, "POST", "/upload", "http", "api.test", body: System.Text.Encoding.UTF8.GetBytes("hello"));
        HttpConnectionListenerOptions options = new();
        options.Interceptors.Add(new WrappingInterceptor("inner"));
        options.Interceptors.Add(new WrappingInterceptor("outer"));

        IHttpContext httpContext = await ReceiveFirstContextAsync(payload, options);

        // Last registered = outermost wrapper; the payload still reads intact through the chain.
        TaggedStream outermost = httpContext.Request.Body.ShouldBeOfType<TaggedStream>();
        outermost.Tag.ShouldBe("outer");
        outermost.Inner.ShouldBeOfType<TaggedStream>().Tag.ShouldBe("inner");

        using StreamReader reader = new(httpContext.Request.Body);
        (await reader.ReadToEndAsync()).ShouldBe("hello");
    }

    [Fact(DisplayName = "Cohesion Test [Http.Connections] - Http2 Interceptors: A rejecting head hook should reset the stream and yield no context")]
    public async Task AfterRequestHead_Rejecting_ShouldResetStreamWithCancel()
    {
        byte[] payload = HttpProtocolPayloadFactory.CreateHttp2Request(1, "GET", "/forbidden", "http", "api.test");
        HttpConnectionListenerOptions options = new();
        options.Interceptors.Add(new HeadRejectingInterceptor(HttpStatusCode.Forbidden));

        (bool yielded, IReadOnlyList<(long FrameType, byte[] Payload)> frames) = await DriveAsync(payload, options);

        // No context is dispatched, and the peer observes an RST_STREAM(CANCEL) on the stream —
        // the h2 analogue of the h1 status-response-and-close, scoped to the single stream.
        yielded.ShouldBeFalse();
        AssertResetStream(frames, Http2ErrorCode.Cancel);
    }

    [Fact(DisplayName = "Cohesion Test [Http.Connections] - Http2 Interceptors: A body-hook rejection should reset the stream and dispose the wrapper chain and features")]
    public async Task AfterRequestBody_Rejecting_ShouldResetStreamAndDisposeWrapperChainAndFeatures()
    {
        // Interceptor 1 attaches a disposable feature and wraps the body; interceptor 2 rejects
        // from its body hook. The already-built wrapper chain and the attached feature must both be
        // torn down before the stream is reset, since no exchange context will own their disposal.
        byte[] payload = HttpProtocolPayloadFactory.CreateHttp2Request(
            1, "POST", "/upload", "http", "api.test", body: System.Text.Encoding.UTF8.GetBytes("hello"));
        HttpConnectionListenerOptions options = new();
        DisposableFeatureAttachingInterceptor first = new();
        WrappingInterceptor wrapper = new("inner");
        BodyRejectingInterceptor rejecting = new(HttpStatusCode.UnprocessableContent);
        options.Interceptors.Add(first);
        options.Interceptors.Add(wrapper);
        options.Interceptors.Add(rejecting);

        (bool yielded, IReadOnlyList<(long FrameType, byte[] Payload)> frames) = await DriveAsync(payload, options);

        yielded.ShouldBeFalse();
        AssertResetStream(frames, Http2ErrorCode.Cancel);
        first.Feature!.DisposeCount.ShouldBe(1);
        wrapper.Created.ShouldNotBeNull();
        wrapper.Created!.Disposed.ShouldBeTrue();
    }

    [Fact(DisplayName = "Cohesion Test [Http.Connections] - Http2 Interceptors: The body-size knob should freeze once the head hooks have run")]
    public async Task Knob_ShouldFreezeAfterHeadHooks()
    {
        byte[] payload = HttpProtocolPayloadFactory.CreateHttp2Request(
            1, "POST", "/upload", "http", "api.test", body: System.Text.Encoding.UTF8.GetBytes("hello"));
        HttpConnectionListenerOptions options = new();
        ContextCapturingInterceptor interceptor = new();
        options.Interceptors.Add(interceptor);

        await ReceiveFirstContextAsync(payload, options);

        interceptor.Captured.ShouldNotBeNull();
        interceptor.WasWritableDuringHeadHook.ShouldBeTrue();
        interceptor.Captured!.IsMaxRequestBodySizeReadOnly.ShouldBeTrue();
        Should.Throw<InvalidOperationException>(() => interceptor.Captured.MaxRequestBodySize = 1);
    }

    [Fact(DisplayName = "Cohesion Test [Http.Connections] - Http2 Interceptors: Head hooks should observe read-only headers")]
    public async Task AfterRequestHead_Headers_ShouldBeReadOnly()
    {
        byte[] payload = HttpProtocolPayloadFactory.CreateHttp2Request(
            1, "GET", "/", "http", "api.test", headers: new Dictionary<string, string> { ["content-type"] = "text/plain" });
        HttpConnectionListenerOptions options = new();
        HeaderProbingInterceptor interceptor = new();
        options.Interceptors.Add(interceptor);

        await ReceiveFirstContextAsync(payload, options);

        interceptor.HeadersWereReadOnly.ShouldBeTrue();
        interceptor.ObservedContentType.ShouldBe("text/plain");
        interceptor.MutationThrew.ShouldBeTrue();
    }

    [Fact(DisplayName = "Cohesion Test [Http.Connections] - Http2 Interceptors: CONNECT should run head hooks but skip body hooks")]
    public async Task Connect_ShouldRunHeadHookAndSkipBodyHook()
    {
        // A valid extended CONNECT (RFC 8441): its post-head octets are tunnel traffic, so body
        // hooks are skipped while head hooks still run — matching the h1 CONNECT behavior.
        byte[] preface = Http2TestSettings.Preface();
        byte[] settings = Http2TestSettings.RawFrame(frameType: 0x4, flags: 0, streamId: 0, payload: Array.Empty<byte>());
        byte[] headers = HttpProtocolPayloadFactory.CreateHttp2HeadersFrame(
            1,
            0x4 | 0x1, // END_HEADERS + END_STREAM
            (":method", "CONNECT"),
            (":protocol", "websocket"),
            (":scheme", "http"),
            (":path", "/chat"),
            (":authority", "api.test"));
        HttpConnectionListenerOptions options = new();
        InvocationRecordingInterceptor interceptor = new();
        options.Interceptors.Add(interceptor);

        IHttpContext httpContext = await ReceiveFirstContextAsync(Combine(preface, settings, headers), options);

        httpContext.Request.Method.ShouldBe(HttpMethod.Connect);
        interceptor.HeadInvocations.ShouldBe(1);
        interceptor.BodyInvocations.ShouldBe(0);
    }

    [Fact(DisplayName = "Cohesion Test [Http.Connections] - Http2 Interceptors: Head hooks should observe the validated :protocol of an extended CONNECT")]
    public async Task AfterRequestHead_OnExtendedConnect_ShouldObserveProtocol()
    {
        // Arrange — RFC 8441 §4: the :protocol is the only signal that tells an extended CONNECT from a
        // classic one, so the transport hands the validated value to the head hooks (#1368).
        byte[] preface = Http2TestSettings.Preface();
        byte[] settings = Http2TestSettings.RawFrame(frameType: 0x4, flags: 0, streamId: 0, payload: Array.Empty<byte>());
        byte[] headers = HttpProtocolPayloadFactory.CreateHttp2HeadersFrame(
            1,
            0x4 | 0x1, // END_HEADERS + END_STREAM
            (":method", "CONNECT"),
            (":protocol", "websocket"),
            (":scheme", "http"),
            (":path", "/chat"),
            (":authority", "api.test"));
        HttpConnectionListenerOptions options = new();
        ContextCapturingInterceptor interceptor = new();
        options.Interceptors.Add(interceptor);

        // Act
        await ReceiveFirstContextAsync(Combine(preface, settings, headers), options);

        // Assert
        interceptor.Captured.ShouldNotBeNull();
        interceptor.Captured!.Protocol.ShouldBe("websocket");
    }

    [Theory(DisplayName = "Cohesion Test [Http.Connections] - Http2 Interceptors: Head hooks should observe no :protocol on any other request")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AfterRequestHead_OnClassicConnectOrOrdinaryRequest_ShouldObserveNoProtocol(bool classicConnect)
    {
        // Arrange — a classic CONNECT carries only :method and :authority (RFC 9113 §8.5).
        byte[] preface = Http2TestSettings.Preface();
        byte[] settings = Http2TestSettings.RawFrame(frameType: 0x4, flags: 0, streamId: 0, payload: Array.Empty<byte>());
        byte[] headers = classicConnect
            ? HttpProtocolPayloadFactory.CreateHttp2HeadersFrame(1, 0x4 | 0x1, (":method", "CONNECT"), (":authority", "api.test:443"))
            : HttpProtocolPayloadFactory.CreateHttp2HeadersFrame(1, 0x4 | 0x1, (":method", "GET"), (":scheme", "http"), (":path", "/"), (":authority", "api.test"));
        HttpConnectionListenerOptions options = new();
        ContextCapturingInterceptor interceptor = new();
        options.Interceptors.Add(interceptor);

        // Act
        await ReceiveFirstContextAsync(Combine(preface, settings, headers), options);

        // Assert
        interceptor.Captured.ShouldNotBeNull();
        interceptor.Captured!.Protocol.ShouldBeNull();
    }

    [Fact(DisplayName = "Cohesion Test [Http.Connections] - Http2 Interceptors: Body hooks should run for empty bodies")]
    public async Task EmptyBody_ShouldStillRunBodyHooks()
    {
        byte[] payload = HttpProtocolPayloadFactory.CreateHttp2Request(1, "GET", "/", "http", "api.test");
        HttpConnectionListenerOptions options = new();
        InvocationRecordingInterceptor interceptor = new();
        options.Interceptors.Add(interceptor);

        await ReceiveFirstContextAsync(payload, options);

        interceptor.HeadInvocations.ShouldBe(1);
        interceptor.BodyInvocations.ShouldBe(1);
    }

    [Fact(DisplayName = "Cohesion Test [Http.Connections] - Http2 Interceptors: A lowered cap should reject the streamed body with 413")]
    public async Task AfterRequestHead_LoweringCap_ShouldRejectBodyWith413()
    {
        // The head hook lowers the per-request cap below the 64-octet body; HTTP/2 enforces the
        // frozen value on receipt (RFC 9110 §15.5.14), so the stream is answered 413 and the
        // handler's body read fails instead of delivering the oversized body.
        byte[] payload = HttpProtocolPayloadFactory.CreateHttp2Request(
            1, "POST", "/upload", "http", "api.test", body: System.Text.Encoding.UTF8.GetBytes(new string('x', 64)));
        HttpConnectionListenerOptions options = new();
        options.Interceptors.Add(new CapSettingInterceptor(16));
        TestConnection connection = new(payload);
        options.UseHttp2(new TestConnectionListener(connection));

        await using HttpConnectionListener listener = new(options);
        await listener.BindAsync(CancellationToken.None);
        IHttpConnectionContext context = await (await listener.AcceptAsync()).OpenAsync();
        IHttpContext httpContext = await ReadSingleContextAsync(context);

        bool readFailed = false;
        try
        {
            using StreamReader reader = new(httpContext.Request.Body);
            await reader.ReadToEndAsync();
        }
        catch (Exception exception) when (exception is IOException or OperationCanceledException)
        {
            // The 413 condition itself, or the request abort once the transport ended the stream.
            readFailed = true;
        }

        readFailed.ShouldBeTrue();

        Http2FrameCollector output = new(connection);
        IReadOnlyList<Http2WireFrame> frames = await output.ReadUntilAsync(
            written => written.Any(frame => frame.IsHeaders && frame.StreamId == 1),
            "the 413 response on stream 1");
        Http2WireFrame head = frames.First(frame => frame.IsHeaders && frame.StreamId == 1);
        head.EndStream.ShouldBeTrue();
        HttpProtocolPayloadFactory.DecodeLiteralHttp2Headers(head.Payload)[":status"].ShouldBe("413");
    }

    [Fact(DisplayName = "Cohesion Test [Http.Connections] - Http2 Interceptors: A raised cap should admit a body over the listener cap")]
    public async Task AfterRequestHead_RaisingCap_ShouldAdmitBody()
    {
        // The listener-wide cap (16) would reject the 64-octet body; the head hook raises the
        // per-request cap, and the frozen per-request value is what HTTP/2 enforces.
        byte[] payload = HttpProtocolPayloadFactory.CreateHttp2Request(
            1, "POST", "/upload", "http", "api.test", body: System.Text.Encoding.UTF8.GetBytes(new string('x', 64)));
        HttpConnectionListenerOptions options = new();
        options.Interceptors.Add(new CapSettingInterceptor(1024));
        TestConnection connection = new(payload);
        options.UseHttp2(new TestConnectionListener(connection), http2 => http2.Limits.MaxRequestBodySize = 16);

        await using HttpConnectionListener listener = new(options);
        await listener.BindAsync(CancellationToken.None);
        IHttpConnectionContext context = await (await listener.AcceptAsync()).OpenAsync();
        IHttpContext httpContext = await ReadSingleContextAsync(context);

        using StreamReader reader = new(httpContext.Request.Body);
        (await reader.ReadToEndAsync()).Length.ShouldBe(64);
    }

    [Fact(DisplayName = "Cohesion Test [Http.Connections] - Http2 Interceptors: Zero interceptors should dispatch a context with no attached features")]
    public async Task ZeroInterceptors_ShouldDispatchContextWithoutFeatures()
    {
        // The fast path: with no registered interceptors the transport allocates no parse context
        // or feature collection, and the request flows through exactly as before the seam existed.
        byte[] payload = HttpProtocolPayloadFactory.CreateHttp2Request(1, "GET", "/", "http", "api.test");
        HttpConnectionListenerOptions options = new();

        IHttpContext httpContext = await ReceiveFirstContextAsync(payload, options);

        httpContext.Features.Get<RecordingFeature>().ShouldBeNull();
    }

    // ------------------------------------------------------------------ helpers

    private static async Task<IHttpContext> ReceiveFirstContextAsync(byte[] payload, HttpConnectionListenerOptions options)
    {
        TestConnection connection = new(payload);
        options.UseHttp2(new TestConnectionListener(connection));

        HttpConnectionListener listener = new(options);
        await listener.BindAsync(CancellationToken.None);
        IHttpConnectionContext context = await (await listener.AcceptAsync()).OpenAsync();
        return await ReadSingleContextAsync(context);
    }

    private static async Task<IHttpContext> ReadSingleContextAsync(IHttpConnectionContext context)
    {
        await using IAsyncEnumerator<IHttpContext> enumerator = context.ReceiveAsync().GetAsyncEnumerator();
        (await enumerator.MoveNextAsync()).ShouldBeTrue();
        return enumerator.Current;
    }

    private static async Task<(bool Yielded, IReadOnlyList<(long FrameType, byte[] Payload)> Frames)> DriveAsync(
        byte[] payload,
        HttpConnectionListenerOptions options)
    {
        TestConnection connection = new(payload);
        options.UseHttp2(new TestConnectionListener(connection));

        await using HttpConnectionListener listener = new(options);
        await listener.BindAsync(CancellationToken.None);
        IHttpConnectionContext context = await (await listener.AcceptAsync()).OpenAsync();

        bool yielded;
        await using (IAsyncEnumerator<IHttpContext> enumerator = context.ReceiveAsync().GetAsyncEnumerator())
        {
            yielded = await enumerator.MoveNextAsync();
        }

        IReadOnlyList<(long FrameType, byte[] Payload)> frames =
            HttpProtocolPayloadFactory.ParseHttp2Frames(await connection.ReadOutputAsync());
        return (yielded, frames);
    }

    /// <summary>
    /// Asserts the first <c>RST_STREAM</c> on the wire carries <paramref name="expectedErrorCode"/>.
    /// Only the first is asserted because a rejection's reset removes the stream, so any DATA the
    /// peer already sent afterward legitimately draws a follow-up <c>RST_STREAM(STREAM_CLOSED)</c>
    /// (RFC 9113 §5.1).
    /// </summary>
    private static void AssertResetStream(
        IReadOnlyList<(long FrameType, byte[] Payload)> frames,
        Http2ErrorCode expectedErrorCode)
    {
        foreach ((long frameType, byte[] framePayload) in frames)
        {
            if (frameType == 3) // RST_STREAM
            {
                framePayload.Length.ShouldBe(4);
                uint code = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(framePayload);
                code.ShouldBe((uint)expectedErrorCode);
                return;
            }
        }

        throw new Shouldly.ShouldAssertException("Expected an RST_STREAM frame on the wire, but none was found.");
    }

    private static byte[] Combine(params byte[][] buffers)
    {
        using MemoryStream stream = new();

        foreach (byte[] buffer in buffers)
        {
            stream.Write(buffer, 0, buffer.Length);
        }

        return stream.ToArray();
    }
}
