using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Connections.InMemory;
using Assimalign.Cohesion.DependencyInjection;
using Assimalign.Cohesion.Hosting;
using Assimalign.Cohesion.Http;
using Assimalign.Cohesion.Http.Connections;
using Assimalign.Cohesion.Web;
using Assimalign.Cohesion.Web.Hosting.Tests.TestObjects;

using HttpStatusCode = Assimalign.Cohesion.Http.HttpStatusCode;
using HttpVersion = Assimalign.Cohesion.Http.HttpVersion;

namespace Assimalign.Cohesion.Web.Hosting.Tests;

public class WebApplicationServerDefaultsTests
{
    [Fact(DisplayName = "Cohesion Test [Web.Hosting] - Build: The server builder rejects every change before host start")]
    public async Task Build_WithRetainedServerBuilder_ShouldRejectAllServerChanges()
    {
        // Arrange
        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        WebApplicationServerBuilder server = builder.Server;
        TrackingApplicationServer custom = new();

        // Act
        await using WebApplication application = builder.Build();

        // Assert
        Should.Throw<InvalidOperationException>(() => server.LimitConcurrentConnections(1))
            .Message.ShouldBe(ErrorMessages.ApplicationAlreadyBuilt);
        Should.Throw<InvalidOperationException>(() => server.AllowQueryValuesInTelemetry("page"))
            .Message.ShouldBe(ErrorMessages.ApplicationAlreadyBuilt);
        Should.Throw<InvalidOperationException>(() => server.UseServer(custom))
            .Message.ShouldBe(ErrorMessages.ApplicationAlreadyBuilt);
        Should.Throw<InvalidOperationException>(() => server.UseServer<TrackingApplicationServer>(_ => custom))
            .Message.ShouldBe(ErrorMessages.ApplicationAlreadyBuilt);
        Should.Throw<InvalidOperationException>(() => server.UseServer(_ => { }))
            .Message.ShouldBe(ErrorMessages.ApplicationAlreadyBuilt);
        Should.Throw<InvalidOperationException>(() => server.UseServer((_, _) => { }))
            .Message.ShouldBe(ErrorMessages.ApplicationAlreadyBuilt);
        Should.Throw<InvalidOperationException>(() => server.UseConfiguration(application.Configuration))
            .Message.ShouldBe(ErrorMessages.ApplicationAlreadyBuilt);
    }

    [Fact(DisplayName = "Cohesion Test [Web.Hosting] - Server defaults: Root AddServer overloads adapt lifecycle in registration order")]
    public async Task AddServer_WithRootOverloads_ShouldAdaptLifecycleInRegistrationOrder()
    {
        // Arrange
        List<string> events = new();
        RootApplicationServer first = new("first", events);
        RootApplicationServer second = new("second", events);
        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        IWebApplicationContext? factoryContext = null;
        int factoryCount = 0;

        ((IWebApplicationBuilder)builder)
            .AddServer(first)
            .AddServer(context =>
            {
                factoryCount++;
                factoryContext = context;
                return second;
            });

        await using WebApplication application = builder.Build();

        // Act
        await ((IWebApplication)application).StartAsync();
        await ((IWebApplication)application).StopAsync();

        // Assert
        factoryCount.ShouldBe(1);
        factoryContext.ShouldBeSameAs(application.Context);
        application.Context.Servers.ToArray().ShouldBe(new IWebApplicationServer[] { first, second });
        events.ShouldBe(new[]
        {
            "first:start",
            "second:start",
            "second:stop",
            "first:stop",
        });
    }

    [Fact(DisplayName = "Cohesion Test [Web.Hosting] - Server defaults: Concurrent lifecycle options are rejected")]
    public void Build_WithConcurrentLifecycleOptions_ShouldRejectConfiguration()
    {
        WebApplicationOptions startOptions = new() { StartServicesConcurrently = true };
        WebApplicationOptions stopOptions = new() { StopServicesConcurrently = true };

        InvalidOperationException startException = Should.Throw<InvalidOperationException>(
            () => WebApplication.CreateBuilder(startOptions).Build());
        InvalidOperationException stopException = Should.Throw<InvalidOperationException>(
            () => WebApplication.CreateBuilder(stopOptions).Build());

        startException.Message.ShouldContain("serial", Case.Insensitive);
        stopException.Message.ShouldContain("serial", Case.Insensitive);
    }

    [Fact(DisplayName = "Cohesion Test [Web.Hosting] - Server defaults: Root AddServer should not replace or double-start a configured default server")]
    public async Task AddServer_WithConfiguredDefaultServer_ShouldNotDoubleStartCustomServer()
    {
        // Arrange
        RootApplicationServer customServer = new("custom", new List<string>());
        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        builder.Server.UseServer(options => options.UseHttp1(
            tcp => tcp.EndPoint = new IPEndPoint(IPAddress.Loopback, 0)));
        ((IWebApplicationBuilder)builder).AddServer(customServer);
        await using WebApplication application = builder.Build();

        // Act
        await ((IWebApplication)application).StartAsync();

        // Assert
        customServer.StartCount.ShouldBe(1);
        application.Context.Servers.Count().ShouldBe(2);
        application.Context.Servers.ShouldContain(customServer);

        await ((IWebApplication)application).StopAsync();
        customServer.StopCount.ShouldBe(1);
    }

    [Fact(DisplayName = "Cohesion Test [Web.Hosting] - Server defaults: A custom-only server should not start the empty default server")]
    public async Task UseServer_WithCustomServerOnly_ShouldRunOnlyTheCustomServer()
    {
        // Arrange
        TrackingApplicationServer customServer = new();
        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        int interceptorFactoryCalls = 0;
        builder.Services.AddSingleton<IHttpExchangeInterceptor>(_ =>
        {
            interceptorFactoryCalls++;
            return new RequestHookInterceptor();
        });
        builder.Server.UseServer(customServer);
        await using WebApplication application = builder.Build();

        // Act
        await ((IWebApplication)application).StartAsync();

        // Assert
        customServer.StartCount.ShouldBe(1);
        application.Context.Servers.Single().ShouldBeSameAs(customServer);
        interceptorFactoryCalls.ShouldBe(0);

        await ((IWebApplication)application).StopAsync();
        customServer.StopCount.ShouldBe(1);
    }

    [Theory(DisplayName = "Cohesion Test [Web.Hosting] - Server defaults: HTTP/3 request hooks should run inline with every default interceptor")]
    [InlineData("GET", true)]
    [InlineData("POST", false)]
    public async Task UseServer_OnBufferedHttp3Head_ShouldRunRequestHooksInline(string method, bool endStream)
    {
        // Arrange — queue the complete head before ReceiveAsync starts, so accepting the stream and
        // parsing its head require no asynchronous I/O. Use the real hosting composition, including
        // client-fault and response-starting hooks, rather than a copy of its interceptor list.
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(10));
        CancellationToken cancellationToken = timeout.Token;
        await using InMemoryMultiplexedConnectionListener transport = new();
        HttpConnectionListenerOptions options = new();
        options.UseHttp3(transport);
        await WebServerTestInterceptors.InstallAsync(options);
        InlineRequestProbe probe = new();
        options.Interceptors.Add(probe);
        await using HttpConnectionListener listener = new(options);
        await listener.BindAsync(cancellationToken);
        await using Http3RawClient client = await Http3RawClient.ConnectAsync(transport, cancellationToken);
        await client.OpenControlStreamAsync(cancellationToken);
        await client.SendRequestAsync(method, "/inline", [], [], endStream, cancellationToken);
        IHttpConnectionContext connection = await (await listener.AcceptAsync(cancellationToken)).OpenAsync(cancellationToken);
        await using IAsyncEnumerator<IHttpContext> requests = connection.ReceiveAsync(cancellationToken).GetAsyncEnumerator();

        // Act — record both the calling thread and this synchronous call's lifetime. A queued hook
        // cannot satisfy both, even if the pool happens to finish it before MoveNextAsync returns.
        ValueTask<bool> receive;
        probe.EnterReceive();
        try
        {
            receive = requests.MoveNextAsync();
        }
        finally
        {
            probe.ExitReceive();
        }

        (await receive).ShouldBeTrue();
        await using IHttpContext context = requests.Current;

        // Assert
        probe.RanInline.ShouldBeTrue();
        context.Request.Path.Value.ShouldBe("/inline");
        await connection.SendAsync(context, cancellationToken);
    }

    /// <summary>
    /// Checks that the first default interceptor exposes the body cap and both rates on one feature.
    /// </summary>
    /// <returns>A task that completes after verifying the default registrations.</returns>
    [Fact(DisplayName = "Cohesion Test [Web.Hosting] - Server defaults: Should install the request-limits interceptor first")]
    public async Task Build_DefaultInterceptors_ShouldInstallRequestLimitsFirst()
    {
        // Arrange — the registered defaults precede application registrations and listener callbacks,
        // so RequestLimits occupies aggregate slot 0 — guaranteeing
        // every request carries the typed feature and later head hooks can observe it.
        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        await using WebApplication application = builder.Build();
        IHttpExchangeInterceptor[] interceptors = application.Context.ServiceProvider
            .GetRequiredService<IEnumerable<IHttpExchangeInterceptor>>().ToArray();

        interceptors.Length.ShouldBe(3);

        // Prove slot 0 is the RequestLimits interceptor by behavior: its head hook attaches the
        // typed feature as a write-through view over the context knob.
        HttpMinDataRate requestRate = new(240, TimeSpan.FromSeconds(5));
        HttpMinDataRate responseRate = new(512, TimeSpan.FromSeconds(3));
        HttpExchangeInterceptorRequestContext context = new()
        {
            Version = HttpVersion.Http11,
            Method = HttpMethod.Post,
            Path = new HttpPath("/upload"),
            Scheme = HttpScheme.Http,
            Host = new HttpHost("api.test"),
            CanHaveBody = true,
            Headers = new HttpHeaderCollection().AsReadOnly(),
            Features = new HttpFeatureCollection(),
            ConnectionInfo = HttpConnectionInfo.Empty,
            MaxRequestBodySize = 2048,
            MinRequestBodyDataRate = requestRate,
            MinResponseDataRate = responseRate,
        };

        // Act
        interceptors[0].AfterRequestHead(context);

        // Assert
        IHttpMaxRequestBodySizeFeature? feature = context.Features.Get<IHttpMaxRequestBodySizeFeature>();
        feature.ShouldNotBeNull();
        feature!.MaxRequestBodySize.ShouldBe(2048);

        // The same interceptor surfaces the per-request data rates (#1383, #1384), on the same feature object,
        // so the host's feature count does not grow.
        IHttpMinRequestBodyDataRateFeature request = context.Features.Get<IHttpMinRequestBodyDataRateFeature>().ShouldNotBeNull();
        IHttpMinResponseDataRateFeature response = context.Features.Get<IHttpMinResponseDataRateFeature>().ShouldNotBeNull();
        request.ShouldBeSameAs(feature);
        response.ShouldBeSameAs(feature);
        request.MinDataRate.ShouldBeSameAs(requestRate);
        response.MinDataRate.ShouldBeSameAs(responseRate);
    }

    /// <summary>
    /// Checks that the second default interceptor recognizes an HTTP/1.1 WebSocket upgrade.
    /// </summary>
    /// <returns>A task that completes after checking the upgrade feature.</returns>
    [Fact(DisplayName = "Cohesion Test [Web.Hosting] - Server defaults: Should install the HTTP/1.1 protocol-upgrade interceptor after request limits")]
    public async Task Build_DefaultInterceptors_ShouldInstallProtocolUpgradeSecond()
    {
        // Arrange — Decision 16 (Http ADR 1): the upgrade interceptor is on by default, so a WebSocket
        // handshake reaches context.Upgrade without any listener configuration.
        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        await using WebApplication application = builder.Build();
        IHttpExchangeInterceptor[] interceptors = application.Context.ServiceProvider
            .GetRequiredService<IEnumerable<IHttpExchangeInterceptor>>().ToArray();

        HttpHeaderCollection requestHeaders = new();
        requestHeaders[HttpHeaderKey.Connection] = "Upgrade";
        requestHeaders[HttpHeaderKey.Upgrade] = "websocket";
        HttpFeatureCollection features = new();

        // Act — prove slot 1 is the upgrade interceptor by behavior: its head hook records the upgrade
        // signal and its response hook installs the feature context.Upgrade reads.
        interceptors[1].AfterRequestHead(new HttpExchangeInterceptorRequestContext
        {
            Version = HttpVersion.Http11,
            Method = HttpMethod.Get,
            Path = new HttpPath("/socket"),
            Scheme = HttpScheme.Http,
            Host = new HttpHost("api.test"),
            CanHaveBody = false,
            Headers = requestHeaders.AsReadOnly(),
            Features = features,
            ConnectionInfo = HttpConnectionInfo.Empty,
            MaxRequestBodySize = null,
            MinRequestBodyDataRate = null,
            MinResponseDataRate = null,
        });
        interceptors[1].BeforeResponse(new HttpExchangeInterceptorResponseContext
        {
            Version = HttpVersion.Http11,
            Headers = new HttpHeaderCollection(),
            Features = features,
            ConnectionInfo = HttpConnectionInfo.Empty,
            ResponseBody = System.IO.Stream.Null,
            Control = new TakeoverOnlyControl(),
        });

        // Assert
        IHttpProtocolUpgrade? upgrade = features.Get<IHttpProtocolUpgradeFeature>()?.Upgrade;
        upgrade.ShouldNotBeNull();
        upgrade!.Kind.ShouldBe(HttpProtocolUpgradeKind.Upgrade);
        upgrade.Protocol.ShouldBe("websocket");
    }

    /// <summary>
    /// Checks that the third default interceptor binds extended CONNECT to the exchange control.
    /// </summary>
    /// <returns>A task that completes after accepting the test tunnel.</returns>
    [Fact(DisplayName = "Cohesion Test [Web.Hosting] - Server defaults: Should install the extended CONNECT interceptor after the protocol-upgrade interceptor")]
    public async Task Build_DefaultInterceptors_ShouldInstallExtendedConnectThird()
    {
        // Arrange — #1368: the extended CONNECT feature is installed by an interceptor, so a WebSocket
        // over HTTP/2 or HTTP/3 reaches context.ExtendedConnect only because the host registers it.
        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        await using WebApplication application = builder.Build();
        IHttpExchangeInterceptor[] interceptors = application.Context.ServiceProvider
            .GetRequiredService<IEnumerable<IHttpExchangeInterceptor>>().ToArray();
        HttpFeatureCollection features = new();
        TunnelOnlyControl control = new();

        // Act — prove slot 2 is the extended CONNECT interceptor by behavior: its head hook installs the
        // feature for a validated :protocol, and its response hook binds it to the exchange control.
        interceptors[2].AfterRequestHead(new HttpExchangeInterceptorRequestContext
        {
            Version = HttpVersion.Http20,
            Method = HttpMethod.Connect,
            Path = new HttpPath("/socket"),
            Scheme = HttpScheme.Https,
            Host = new HttpHost("api.test"),
            Protocol = "websocket",
            CanHaveBody = false,
            Headers = new HttpHeaderCollection().AsReadOnly(),
            Features = features,
            ConnectionInfo = HttpConnectionInfo.Empty,
            MaxRequestBodySize = null,
            MinRequestBodyDataRate = null,
            MinResponseDataRate = null,
        });
        interceptors[2].BeforeResponse(new HttpExchangeInterceptorResponseContext
        {
            Version = HttpVersion.Http20,
            Headers = new HttpHeaderCollection(),
            Features = features,
            ConnectionInfo = HttpConnectionInfo.Empty,
            ResponseBody = System.IO.Stream.Null,
            Control = control,
        });

        IHttpExtendedConnectFeature? extendedConnect = features.Get<IHttpExtendedConnectFeature>();
        System.IO.Stream? tunnel = extendedConnect is null ? null : await extendedConnect.AcceptAsync();

        // Assert
        extendedConnect.ShouldNotBeNull();
        extendedConnect!.Protocol.ShouldBe("websocket");
        tunnel.ShouldBeSameAs(System.IO.Stream.Null);
        control.AcceptCount.ShouldBe(1);
    }

    private static HttpVersion ToVersion(string version) => version switch
    {
        "2" => HttpVersion.Http20,
        "3" => HttpVersion.Http30,
        _ => HttpVersion.Http11,
    };

    /// <summary>
    /// Records whether a request hook ran on the active receive call's synchronous stack.
    /// </summary>
    private sealed class InlineRequestProbe : HttpExchangeInterceptor
    {
        private int _receiveThread;
        private bool _isReceiving;

        public override HttpInterceptorScopes Scopes => HttpInterceptorScopes.Request;

        public bool RanInline { get; private set; }

        public void EnterReceive()
        {
            _receiveThread = Environment.CurrentManagedThreadId;
            _isReceiving = true;
        }

        public void ExitReceive() => _isReceiving = false;

        public override void AfterRequestHead(HttpExchangeInterceptorRequestContext context)
        {
            RanInline = Environment.CurrentManagedThreadId == _receiveThread && _isReceiving;
        }
    }

    /// <summary>
    /// An exchange control that reports a client fault and offers no wire mechanism.
    /// </summary>
    private sealed class ClientFaultControl : IHttpExchangeControl
    {
        public HttpStatusCode? ClientFaultStatusCode { get; set; }

        public bool HasResponseStarted => false;

        /// <inheritdoc />
        public bool ResponseAbortedByClient => false;

        public bool CanWriteInterimResponse => false;

        public ValueTask WriteInterimResponseAsync(HttpStatusCode statusCode, IHttpHeaderCollection? headers = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public bool CanTakeOver => false;

        public System.IO.Stream TakeOver() => throw new NotSupportedException();

        public bool CanAcceptTunnel => false;

        public ValueTask<System.IO.Stream> AcceptTunnelAsync(CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
    }

    /// <summary>
    /// An exchange control whose only capability is a takeover that was never exercised.
    /// </summary>
    private sealed class TakeoverOnlyControl : IHttpExchangeControl
    {
        public bool HasResponseStarted => false;

        /// <inheritdoc />
        public HttpStatusCode? ClientFaultStatusCode => null;

        /// <inheritdoc />
        public bool ResponseAbortedByClient => false;

        public bool CanWriteInterimResponse => false;

        public ValueTask WriteInterimResponseAsync(Assimalign.Cohesion.Http.HttpStatusCode statusCode, IHttpHeaderCollection? headers = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public bool CanTakeOver => true;

        public System.IO.Stream TakeOver() => throw new NotSupportedException();

        public bool CanAcceptTunnel => false;

        public ValueTask<System.IO.Stream> AcceptTunnelAsync(CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
    }

    /// <summary>
    /// An exchange control whose only capability is an extended CONNECT tunnel accept, counted.
    /// </summary>
    private sealed class TunnelOnlyControl : IHttpExchangeControl
    {
        public int AcceptCount { get; private set; }

        public bool HasResponseStarted => false;

        /// <inheritdoc />
        public HttpStatusCode? ClientFaultStatusCode => null;

        /// <inheritdoc />
        public bool ResponseAbortedByClient => false;

        public bool CanWriteInterimResponse => false;

        public ValueTask WriteInterimResponseAsync(Assimalign.Cohesion.Http.HttpStatusCode statusCode, IHttpHeaderCollection? headers = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public bool CanTakeOver => false;

        public System.IO.Stream TakeOver() => throw new NotSupportedException();

        public bool CanAcceptTunnel => AcceptCount == 0;

        public ValueTask<System.IO.Stream> AcceptTunnelAsync(CancellationToken cancellationToken = default)
        {
            AcceptCount++;
            return ValueTask.FromResult(System.IO.Stream.Null);
        }
    }

    private sealed class TrackingApplicationServer : IWebApplicationServer, IHostService
    {
        public ServiceId Id { get; } = ServiceId.New();

        public int StartCount { get; private set; }

        public int StopCount { get; private set; }

        public Task StartAsync(CancellationToken cancellationToken = default)
        {
            StartCount++;
            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken = default)
        {
            StopCount++;
            return Task.CompletedTask;
        }
    }

    private sealed class RootApplicationServer : IWebApplicationServer
    {
        private readonly string _name;
        private readonly ICollection<string> _events;

        /// <summary>
        /// Initializes a new instance of the <see cref="RootApplicationServer"/> class.
        /// </summary>
        /// <param name="name">The name that prefixes each recorded lifecycle event.</param>
        /// <param name="events">The collection that receives the recorded lifecycle events.</param>
        public RootApplicationServer(
            string name,
            ICollection<string> events)
        {
            _name = name;
            _events = events;
        }

        public int StartCount { get; private set; }

        public int StopCount { get; private set; }

        public Task StartAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            StartCount++;
            _events.Add($"{_name}:start");
            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken = default)
        {
            StopCount++;
            _events.Add($"{_name}:stop");
            return Task.CompletedTask;
        }
    }
}
