using System;
using System.Collections.Generic;
using System.Net;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Connections;
using Assimalign.Cohesion.Http.Connections.Tests.TestObjects;

using Shouldly;

using Xunit;

namespace Assimalign.Cohesion.Http.Connections.Tests;

public class HttpConnectionListenerTests
{
    [Fact(DisplayName = "Cohesion Test [Http.Connections] - HttpConnectionListener: BindAsync should bind every transport before completing")]
    public async Task BindAsync_WithStreamAndMultiplexedListeners_ShouldBindEveryTransportOnce()
    {
        // Arrange
        TestConnectionListener streamListener = new();
        TestMultiplexedConnectionListener multiplexedListener = new(TestConnection.DefaultCapabilities with { IsMultiplexed = true });
        HttpConnectionListenerOptions options = new();
        options.UseHttp3(multiplexedListener).UseHttp1(streamListener);

        await using IHttpConnectionListener listener = new HttpConnectionListener(options);

        // Act
        await listener.BindAsync();
        await listener.BindAsync();

        // Assert
        streamListener.BindCount.ShouldBe(1);
        multiplexedListener.BindCount.ShouldBe(1);
        streamListener.AcceptCount.ShouldBe(0);
        listener.EndPoints.ShouldBe([
            (streamListener.EndPoint, HttpScheme.Http), (multiplexedListener.EndPoint, HttpScheme.Https)]);
    }

    [Fact(DisplayName = "Cohesion Test [Http.Connections] - HttpConnectionListener: BindAsync should release listeners after a partial bind failure")]
    public async Task BindAsync_WhenLaterListenerFails_ShouldReleaseEveryListenerAndPreserveFailure()
    {
        // Arrange
        InvalidOperationException failure = new("bind failed");
        TestConnectionListener firstListener = new();
        FailingBindConnectionListener failingListener = new(failure);
        HttpConnectionListenerOptions options = new();
        options.UseHttp1(firstListener).UseHttp1(failingListener);

        HttpConnectionListener listener = new(options);

        // Act
        InvalidOperationException observed = await Should.ThrowAsync<InvalidOperationException>(
            () => listener.BindAsync().AsTask());

        // Assert
        observed.ShouldBeSameAs(failure);
        firstListener.BindCount.ShouldBe(1);
        firstListener.IsDisposed.ShouldBeTrue();
        failingListener.DisposeCount.ShouldBe(1);
    }

    [Fact(DisplayName = "Cohesion Test [Http.Connections] - AcceptAsync: An unbound listener should reject the accept without starting transports")]
    public async Task AcceptAsync_BeforeBind_ShouldThrowInvalidOperationException()
    {
        // Arrange
        TestConnection connection = new(HttpProtocolPayloadFactory.CreateHttp1Request("GET / HTTP/1.1\r\nHost: localhost\r\n\r\n"));
        TestConnectionListener transportListener = new(connection);
        HttpConnectionListenerOptions options = new();
        options.UseHttp1(transportListener);

        await using HttpConnectionListener listener = new(options);

        // Act / Assert
        await Should.ThrowAsync<InvalidOperationException>(() => listener.AcceptAsync(CancellationToken.None).AsTask());
        await Should.ThrowAsync<InvalidOperationException>(() => ((IConnectionListener)listener).AcceptAsync(CancellationToken.None).AsTask());
        transportListener.BindCount.ShouldBe(0);
        transportListener.AcceptCount.ShouldBe(0);

        // The queued connection is still available after a successful bind.
        await listener.BindAsync(CancellationToken.None);
        await using IHttpConnection accepted = await listener.AcceptAsync(CancellationToken.None);
        accepted.Id.ShouldBe(connection.Id);
        transportListener.BindCount.ShouldBe(1);
    }

    [Fact(DisplayName = "Cohesion Test [Http.Connections] - HttpConnectionListener: Should accept and adapt an HTTP/1.1 transport connection")]
    public async Task AcceptAsync_OnQueuedHttp1Connection_ShouldAdaptConnection()
    {
        // Arrange
        TestConnection connection = new(HttpProtocolPayloadFactory.CreateHttp1Request("GET / HTTP/1.1\r\nHost: localhost\r\n\r\n"));
        TestConnectionListener transportListener = new(connection);
        HttpConnectionListenerOptions options = new();
        options.UseHttp1(transportListener);

        await using HttpConnectionListener listener = new(options);
        await listener.BindAsync(CancellationToken.None);

        // Act
        IHttpConnection httpConnection = await listener.AcceptAsync();
        IHttpConnectionContext httpConnectionContext = await httpConnection.OpenAsync();

        // Assert — the HTTP connection projects the transport connection's identity.
        httpConnection.Id.ShouldBe(connection.Id);
        httpConnectionContext.LocalEndPoint.ShouldBe(connection.LocalEndPoint);
        httpConnectionContext.RemoteEndPoint.ShouldBe(connection.RemoteEndPoint);
    }

    [Fact(DisplayName = "Cohesion Test [Http.Connections] - HttpConnectionListener: Should re-arm transport accepts and backlog connections")]
    public async Task AcceptAsync_OnSequentialAccepts_ShouldBacklogConnections()
    {
        // Arrange
        TestConnection firstConnection = new(HttpProtocolPayloadFactory.CreateHttp1Request("GET /first HTTP/1.1\r\nHost: localhost\r\n\r\n"));
        TestConnection secondConnection = new(HttpProtocolPayloadFactory.CreateHttp1Request("GET /second HTTP/1.1\r\nHost: localhost\r\n\r\n"));
        TestConnectionListener transportListener = new();
        HttpConnectionListenerOptions options = new();
        options.UseHttp1(transportListener);
        transportListener.Enqueue(firstConnection);

        await using HttpConnectionListener listener = new(options);
        await listener.BindAsync(CancellationToken.None);

        // Act
        IHttpConnection acceptedFirstConnection = await listener.AcceptAsync();
        await transportListener.WaitingForConnection.WaitAsync(TimeSpan.FromSeconds(1));
        transportListener.Enqueue(secondConnection);
        IHttpConnection acceptedSecondConnection = await listener.AcceptAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(1));

        // Assert
        acceptedFirstConnection.Id.ShouldBe(firstConnection.Id);
        acceptedSecondConnection.Id.ShouldBe(secondConnection.Id);
        transportListener.AcceptCount.ShouldBeGreaterThanOrEqualTo(2);
    }

    [Fact(DisplayName = "Cohesion Test [Http.Connections] - HttpConnectionListener: Should map an HTTP/1.1 registration to HTTP/1.1 connections")]
    public async Task AcceptAsync_OnHttp1Registration_ShouldYieldHttp11Contexts()
    {
        // Arrange
        TestConnection connection = new(HttpProtocolPayloadFactory.CreateHttp1Request("GET / HTTP/1.1\r\nHost: api.test\r\nConnection: close\r\n\r\n"));
        HttpConnectionListenerOptions options = new();
        options.UseHttp1(new TestConnectionListener(connection));

        await using HttpConnectionListener listener = new(options);
        await listener.BindAsync(CancellationToken.None);

        // Act
        IHttpConnectionContext httpConnectionContext = await (await listener.AcceptAsync()).OpenAsync();
        IHttpContext httpContext = await ReadSingleContextAsync(httpConnectionContext);

        // Assert — the registration's protocol, not the payload, selects the parser.
        httpContext.Version.ShouldBe(HttpVersion.Http11);
    }

    [Fact(DisplayName = "Cohesion Test [Http.Connections] - HttpConnectionListener: Should map an HTTP/2 registration to HTTP/2 connections")]
    public async Task AcceptAsync_OnHttp2Registration_ShouldYieldHttp20Contexts()
    {
        // Arrange
        TestConnection connection = new(HttpProtocolPayloadFactory.CreateHttp2Request(1, "GET", "/", "http", "api.test"));
        HttpConnectionListenerOptions options = new();
        options.UseHttp2(new TestConnectionListener(connection));

        await using HttpConnectionListener listener = new(options);
        await listener.BindAsync(CancellationToken.None);

        // Act
        IHttpConnectionContext httpConnectionContext = await (await listener.AcceptAsync()).OpenAsync();
        IHttpContext httpContext = await ReadSingleContextAsync(httpConnectionContext);

        // Assert
        httpContext.Version.ShouldBe(HttpVersion.Http20);
    }

    [Fact(DisplayName = "Cohesion Test [Http.Connections] - HttpConnectionListener: Should aggregate the configured protocols")]
    public void Protocols_OnMultipleRegistrations_ShouldAggregateConfiguredProtocols()
    {
        // Arrange
        HttpConnectionListenerOptions options = new();
        options
            .UseHttp1(new TestConnectionListener())
            .UseHttp2(new TestConnectionListener())
            .UseHttp3(new TestMultiplexedConnectionListener());

        // Act
        HttpConnectionListener listener = new(options);

        // Assert
        listener.Protocols.ShouldBe(HttpProtocol.Http11 | HttpProtocol.Http20 | HttpProtocol.Http30);
    }

    [Fact(DisplayName = "Cohesion Test [Http.Connections] - BindAsync: Should reject binding when no listener is configured")]
    public async Task BindAsync_OnNoConfiguredListeners_ShouldThrowInvalidOperationException()
    {
        // Arrange
        await using HttpConnectionListener listener = new(new HttpConnectionListenerOptions());

        // Act + Assert
        await Should.ThrowAsync<InvalidOperationException>(() => listener.BindAsync(CancellationToken.None).AsTask());
    }

    [Fact(DisplayName = "Cohesion Test [Http.Connections] - HttpConnectionListener: Should throw ObjectDisposedException for accepts after disposal")]
    public async Task AcceptAsync_AfterDispose_ShouldThrowObjectDisposedException()
    {
        // Arrange
        HttpConnectionListenerOptions options = new();
        options.UseHttp1(new TestConnectionListener());
        HttpConnectionListener listener = new(options);

        // Act
        await listener.DisposeAsync();

        // Assert
        await Should.ThrowAsync<ObjectDisposedException>(() => listener.AcceptAsync().AsTask());
    }

    [Fact(DisplayName = "Cohesion Test [Http.Connections] - HttpConnectionListener: Should fault a pending accept with ObjectDisposedException on disposal")]
    public async Task AcceptAsync_OnDisposeWhilePending_ShouldThrowObjectDisposedException()
    {
        // Arrange — no queued connections, so the accept parks on the backlog.
        HttpConnectionListenerOptions options = new();
        options.UseHttp1(new TestConnectionListener());
        HttpConnectionListener listener = new(options);
        await listener.BindAsync(CancellationToken.None);

        Task<IHttpConnection> pendingAccept = listener.AcceptAsync().AsTask();

        // Act
        await listener.DisposeAsync();

        // Assert
        await Should.ThrowAsync<ObjectDisposedException>(() => pendingAccept.WaitAsync(TimeSpan.FromSeconds(2)));
    }

    [Fact(DisplayName = "Cohesion Test [Http.Connections] - HttpConnectionListener: Should observe caller cancellation on a pending accept")]
    public async Task AcceptAsync_OnCallerCancellation_ShouldThrowOperationCanceledException()
    {
        // Arrange
        HttpConnectionListenerOptions options = new();
        options.UseHttp1(new TestConnectionListener());
        await using HttpConnectionListener listener = new(options);
        await listener.BindAsync(CancellationToken.None);
        using CancellationTokenSource cancellationTokenSource = new();

        Task<IHttpConnection> pendingAccept = listener.AcceptAsync(cancellationTokenSource.Token).AsTask();

        // Act
        cancellationTokenSource.Cancel();

        // Assert
        await Should.ThrowAsync<OperationCanceledException>(() => pendingAccept.WaitAsync(TimeSpan.FromSeconds(2)));
    }

    [Fact(DisplayName = "Cohesion Test [Http.Connections] - HttpConnectionListener: Should dispose the registered connection listeners on disposal")]
    public async Task DisposeAsync_OnRegisteredListeners_ShouldDisposeEveryListener()
    {
        // Arrange
        TestConnectionListener streamListener = new();
        TestMultiplexedConnectionListener multiplexedListener = new();
        HttpConnectionListenerOptions options = new();
        options.UseHttp1(streamListener);
        options.UseHttp3(multiplexedListener);
        HttpConnectionListener listener = new(options);

        // Act
        await listener.DisposeAsync();

        // Assert
        streamListener.IsDisposed.ShouldBeTrue();
        multiplexedListener.IsDisposed.ShouldBeTrue();
    }

    [Fact(DisplayName = "Cohesion Test [Http.Connections] - HttpConnectionListener: Disposal should release HTTP/3 connections queued or waiting on the backlog")]
    public async Task DisposeAsync_WithBackloggedHttp3Connections_ShouldDisposeOwnedConnections()
    {
        // Arrange
        TestMultiplexedConnection acceptedTransport = new();
        TestMultiplexedConnection queuedTransport = new();
        TestMultiplexedConnection pendingTransport = new();
        TestMultiplexedConnectionListener transportListener = new(acceptedTransport, queuedTransport, pendingTransport);
        HttpConnectionListenerOptions options = new()
        {
            BacklogCapacity = 1
        };
        options.UseHttp3(transportListener);
        HttpConnectionListener listener = new(options);
        await listener.BindAsync(CancellationToken.None);

        IHttpConnection acceptedConnection = await listener.AcceptAsync();
        await WaitForAsync(() => transportListener.AcceptCount >= 3, TimeSpan.FromSeconds(1));

        // Act
        await listener.DisposeAsync();

        // Assert
        acceptedTransport.IsDisposed.ShouldBeFalse();
        queuedTransport.IsDisposed.ShouldBeTrue();
        pendingTransport.IsDisposed.ShouldBeTrue();

        await acceptedConnection.DisposeAsync();
    }

    [Fact(DisplayName = "Cohesion Test [Http.Connections] - HttpConnectionListener: Should surface an accept-loop failure to the caller")]
    public async Task AcceptAsync_OnAcceptLoopFailure_ShouldRethrowListenerException()
    {
        // Arrange — the transport listener fails its accept outright; the
        // accept loop completes the backlog channel with that exception and
        // the next AcceptAsync surfaces it instead of hanging.
        InvalidOperationException failure = new("listener exploded");
        HttpConnectionListenerOptions options = new();
        options.UseHttp1(new FailingConnectionListener(failure));

        await using HttpConnectionListener listener = new(options);
        await listener.BindAsync(CancellationToken.None);

        // Act + Assert
        InvalidOperationException observed = await Should.ThrowAsync<InvalidOperationException>(
            () => listener.AcceptAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2)));
        observed.Message.ShouldBe(failure.Message);
    }

    [Fact(DisplayName = "Cohesion Test [Http.Connections] - HttpConnectionListener: Create should reject a null configuration callback")]
    public void Create_OnNullConfigure_ShouldThrowArgumentNullException()
    {
        Should.Throw<ArgumentNullException>(() => HttpConnectionListener.Create(null!));
    }

    [Fact(DisplayName = "Cohesion Test [Http.Connections] - HttpConnectionListener: Constructor should reject null options")]
    public void Constructor_OnNullOptions_ShouldThrowArgumentNullException()
    {
        Should.Throw<ArgumentNullException>(() => new HttpConnectionListener(null!));
    }

    private static async Task<IHttpContext> ReadSingleContextAsync(IHttpConnectionContext context)
    {
        await using IAsyncEnumerator<IHttpContext> enumerator = context.ReceiveAsync().GetAsyncEnumerator();
        (await enumerator.MoveNextAsync()).ShouldBeTrue();
        return enumerator.Current;
    }

    private static async Task WaitForAsync(Func<bool> condition, TimeSpan timeout)
    {
        using CancellationTokenSource cancellationTokenSource = new(timeout);

        while (!condition())
        {
            await Task.Delay(TimeSpan.FromMilliseconds(10), cancellationTokenSource.Token);
        }
    }

    /// <summary>
    /// A listener whose accept always faults, for exercising the accept
    /// loop's failure propagation path.
    /// </summary>
    private sealed class FailingConnectionListener : DuplexConnectionListener
    {
        private readonly Exception _exception;

        public FailingConnectionListener(Exception exception)
        {
            _exception = exception;
        }

        public override ListenerId Id { get; } = ListenerId.New();

        public override EndPoint EndPoint { get; } = new IPEndPoint(IPAddress.Loopback, 17000);

        public override ConnectionCapabilities Capabilities => TestConnection.DefaultCapabilities;

        protected override ValueTask<IDuplexConnection> AcceptCoreAsync(CancellationToken cancellationToken)
            => ValueTask.FromException<IDuplexConnection>(_exception);

        public override ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class FailingBindConnectionListener : DuplexConnectionListener
    {
        private readonly Exception _exception;

        public FailingBindConnectionListener(Exception exception)
        {
            _exception = exception;
        }

        public int DisposeCount { get; private set; }

        public override ListenerId Id { get; } = ListenerId.New();

        public override EndPoint EndPoint { get; } = new IPEndPoint(IPAddress.Loopback, 17001);

        public override ConnectionCapabilities Capabilities => TestConnection.DefaultCapabilities;

        public override ValueTask BindAsync(CancellationToken cancellationToken = default)
            => ValueTask.FromException(_exception);

        protected override ValueTask<IDuplexConnection> AcceptCoreAsync(CancellationToken cancellationToken)
            => throw new InvalidOperationException("Accept must not run after binding fails.");

        public override ValueTask DisposeAsync()
        {
            DisposeCount++;
            return ValueTask.CompletedTask;
        }
    }
}
