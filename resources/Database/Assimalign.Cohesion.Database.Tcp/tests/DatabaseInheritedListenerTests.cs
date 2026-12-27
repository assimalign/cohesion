using System;
using System.Diagnostics.Tracing;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Connections;
using Assimalign.Cohesion.Connections.Security;
using Assimalign.Cohesion.Connections.Tcp;
using Assimalign.Cohesion.Database.Protocol;
using Assimalign.Cohesion.Database.Security;
using Assimalign.Cohesion.Database.Tcp.AotSample;
using Assimalign.Cohesion.Testing;
using static Assimalign.Cohesion.Database.Tcp.Tests.DatabaseTcpTests;

namespace Assimalign.Cohesion.Database.Tcp.Tests;

[Collection(nameof(DatabaseProcessEnvironmentCollection))]
public sealed class DatabaseInheritedListenerTests
{
    public static TheoryData<int, string, Authentication, string?> BoundAddresses()
    {
        var cases = new TheoryData<int, string, Authentication, string?>();
        for (int model = 0; model < TcpServerSmoke.Models.Length; model++)
        {
            foreach (string address in new[] { "127.0.0.1", "127.42.0.7", "::1", "0.0.0.0", "::", "192.0.2.10", "server.sock" })
            {
                foreach (var authentication in Enum.GetValues<Authentication>())
                {
                    cases.Add(model, address, authentication,
                        address is "0.0.0.0" or "::" or "192.0.2.10" ? GetRefusal(authentication) : null);
                }
            }
        }
        return cases;
    }

    [Theory(DisplayName = "Cohesion Test [Database.Tcp] - Start: The adopted address determines whether an authenticator, or TLS for passwords, is required")]
    [MemberData(nameof(BoundAddresses))]
    public async Task StartAsync_AdoptedAddress_ShouldCheckAuthentication(int model, string address, Authentication authentication, string? refusal)
    {
        // Arrange
        await using var engine = NewEngine(model);
        EndPoint endpoint = address == "server.sock"
            ? new UnixDomainSocketEndPoint(address)
            : new IPEndPoint(IPAddress.Parse(address), 5740);
        var listener = new AdoptingListener(endpoint);
        await using var server = NewServer(model, engine, listener, 100, authentication: authentication);

        // Act
        var error = await Record.ExceptionAsync(() => server.StartAsync(CancellationToken.None));

        // Assert
        if (refusal is not null)
        {
            var failure = error.ShouldBeOfType<DatabaseException>();
            failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe(refusal);
            failure.Message.ShouldContain(endpoint.ToString()!, Case.Sensitive);
            await AssertFailedStartAsync(server, listener);
        }
        else
        {
            error.ShouldBeNull();
            listener.Binds.ShouldBe(1);
            server.EndPoint.ShouldBe(endpoint);
            listener.Disposals.ShouldBe(0);
        }
    }

    public static TheoryData<int, Authentication> UnresolvedHandles()
    {
        var cases = new TheoryData<int, Authentication>();
        for (int model = 0; model < TcpServerSmoke.Models.Length; model++)
        {
            foreach (var authentication in Enum.GetValues<Authentication>()) { cases.Add(model, authentication); }
        }
        return cases;
    }

    [Theory(DisplayName = "Cohesion Test [Database.Tcp] - Start: An inherited handle without an address cannot accept connections")]
    [MemberData(nameof(UnresolvedHandles))]
    public async Task StartAsync_UnresolvedHandle_ShouldRefuseWithOrWithoutAuthentication(int model, Authentication authentication)
    {
        // Arrange
        await using var engine = NewEngine(model);
        var listener = new AdoptingListener(new FileHandleEndPoint(42, FileHandleType.Tcp));
        await using var server = NewServer(model, engine, listener, 100, authentication: authentication);
        using var events = new EventSourceRecorder(
            EventSource.GetSources().Single(source => source.Name == "Assimalign.Cohesion.Database"), EventLevel.Error);

        // Act
        var failure = await Should.ThrowAsync<DatabaseException>(() => server.StartAsync(CancellationToken.None));

        // Assert
        failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CK07105");
        failure.Message.ShouldStartWith($"The {TcpServerSmoke.Models[model]} server for engine '{engine.Name}'", Case.Sensitive);
        failure.Message.ShouldContain("listening TCP or Unix domain socket", Case.Sensitive);
        events.Events.Where(item => item.EventId == 19).ShouldHaveSingleItem().EventName.ShouldBe("ServerStartFailed");
        await AssertFailedStartAsync(server, listener);
    }

    [Theory(DisplayName = "Cohesion Test [Database.Tcp] - Create: A DNS name requires explicit authentication even for localhost")]
    [InlineData(0)] [InlineData(1)] [InlineData(2)] [InlineData(3)] [InlineData(4)]
    public async Task Create_DnsEndPoint_ShouldRequireExplicitAuthenticator(int model)
    {
        // Arrange
        await using var engine = NewEngine(model);
        var endpoint = new DnsEndPoint("localhost", 5740);
        var listener = new AdoptingListener(endpoint, endpoint);

        // Act
        var failure = Should.Throw<DatabaseException>(() => NewServer(model, engine, listener, 100));
        await using var server = NewServer(model, engine, listener, 100, authenticator: DatabaseAuthenticator.AllowAll);

        // Assert
        failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CK07103");
        failure.Message.ShouldContain(endpoint.ToString(), Case.Sensitive);
        listener.Binds.ShouldBe(0);
        server.EndPoint.ShouldBeNull();
    }

    [Theory(DisplayName = "Cohesion Test [Database.Tcp] - Start: An inherited loopback socket serves the handshake and Ping")]
    [InlineData(0)] [InlineData(1)] [InlineData(2)] [InlineData(3)] [InlineData(4)]
    public async Task StartAsync_LoopbackSocket_ShouldServeHandshakeAndPing(int model)
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var engine = NewEngine(model);
        await engine.CreateDatabaseAsync("app", timeout.Token);
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        socket.Listen(16);
        var endpoint = socket.LocalEndPoint.ShouldBeOfType<IPEndPoint>();
        await using var server = NewServer(model, engine, HandOver(socket), 100);

        // Act
        await server.StartAsync(timeout.Token);
        await using var client = await new TcpConnectionFactory().ConnectAsync(endpoint, timeout.Token);
        var replies = await TcpServerSmoke.PingAsync(model, client.AsStream(), timeout.Token);

        // Assert
        server.EndPoint.ShouldBe(endpoint);
        replies.ShouldBe([ProtocolMessageType.Authenticate, ProtocolMessageType.Ready, ProtocolMessageType.Pong]);
    }

    [Theory(DisplayName = "Cohesion Test [Database.Tcp] - Start: An inherited wildcard socket is refused and closed with or without TLS")]
    [InlineData(0, false)] [InlineData(1, false)] [InlineData(2, false)] [InlineData(3, false)] [InlineData(4, false)]
    [InlineData(0, true)] [InlineData(1, true)] [InlineData(2, true)] [InlineData(3, true)] [InlineData(4, true)]
    public async Task StartAsync_WildcardSocket_ShouldRefuseAndCloseDescriptor(int model, bool tls)
    {
        // Arrange
        await using var engine = NewEngine(model);
        using var certificate = tls ? TcpTestCertificate.Create() : null;
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        // Bind only. Listening on all interfaces can prompt for firewall access on Windows.
        socket.Bind(new IPEndPoint(IPAddress.Any, 0));
        var endpoint = socket.LocalEndPoint.ShouldBeOfType<IPEndPoint>();
        IDuplexConnectionListener listener = HandOver(socket);
        if (tls)
        {
            listener = listener.UseTls(new TlsServerOptions { AuthenticationOptions = { ServerCertificate = certificate } });
        }
        await using var server = NewServer(model, engine, listener, 100);

        // Act
        var failure = await Should.ThrowAsync<DatabaseException>(() => server.StartAsync(CancellationToken.None));

        // Assert
        failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CK07103");
        failure.Message.ShouldContain(endpoint.ToString(), Case.Sensitive);
        server.EndPoint.ShouldBeNull();
        using var replacement = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { ExclusiveAddressUse = true };
        replacement.Bind(endpoint);
    }

    [Theory(DisplayName = "Cohesion Test [Database.Tcp] - Start: An inherited wildcard socket accepts passwords only with TLS")]
    [InlineData(0)] [InlineData(1)] [InlineData(2)] [InlineData(3)] [InlineData(4)]
    public async Task StartAsync_WildcardAddressWithPasswords_ShouldRequireTls(int model)
    {
        // Arrange
        await using var engine = NewEngine(model);
        using var certificate = TcpTestCertificate.Create();
        var endpoint = new IPEndPoint(IPAddress.Any, 5740);
        var plain = new AdoptingListener(endpoint);
        var inner = new AdoptingListener(endpoint);
        var encrypted = inner.UseTls(new TlsServerOptions { AuthenticationOptions = { ServerCertificate = certificate } });
        await using var refused = NewServer(model, engine, plain, 100, authentication: Authentication.Passwords);
        await using var accepted = NewServer(model, engine, encrypted, 100, authentication: Authentication.Passwords);

        // Act
        var failure = await Should.ThrowAsync<DatabaseException>(() => refused.StartAsync(CancellationToken.None));
        await accepted.StartAsync(CancellationToken.None);

        // Assert
        failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CK07109");
        await AssertFailedStartAsync(refused, plain);
        accepted.EndPoint.ShouldBe(endpoint);
        (inner.Binds, inner.Disposals).ShouldBe((1, 0));
    }

    private static TcpConnectionListener HandOver(Socket socket)
    {
        var handle = new FileHandleEndPoint((ulong)socket.SafeHandle.DangerousGetHandle(), FileHandleType.Tcp);
        var listener = TcpConnectionListener.Create(options => options.EndPoint = handle);
        // The adopting listener owns the descriptor. The parent must not close it a second time.
        socket.SafeHandle.SetHandleAsInvalid();
        return listener;
    }

    private static async Task AssertFailedStartAsync(DatabaseServer server, AdoptingListener listener)
    {
        server.EndPoint.ShouldBeNull();
        await Should.ThrowAsync<ObjectDisposedException>(() => server.StartAsync(CancellationToken.None));
        listener.Binds.ShouldBe(1);
        listener.Accepts.ShouldBe(0);
        listener.Disposals.ShouldBe(1);
    }

    private sealed class AdoptingListener : DuplexConnectionListener
    {
        private readonly EndPoint _address;
        private readonly EndPoint _initial;
        private readonly TaskCompletionSource<IDuplexConnection> _pending = new();

        internal AdoptingListener(EndPoint address, EndPoint? initial = null)
        {
            _address = address;
            _initial = initial ?? new FileHandleEndPoint(42, FileHandleType.Tcp);
        }

        internal int Binds { get; private set; }
        internal int Accepts { get; private set; }
        internal int Disposals { get; private set; }
        public override ListenerId Id { get; } = ListenerId.New();
        public override EndPoint EndPoint => Binds == 0 ? _initial : _address;
        public override ConnectionCapabilities Capabilities => default;

        public override ValueTask BindAsync(CancellationToken cancellationToken = default)
        {
            Binds++;
            return ValueTask.CompletedTask;
        }

        protected override ValueTask<IDuplexConnection> AcceptCoreAsync(CancellationToken cancellationToken = default)
        {
            Accepts++;
            return new(_pending.Task.WaitAsync(cancellationToken));
        }

        public override ValueTask DisposeAsync()
        {
            Disposals++;
            return ValueTask.CompletedTask;
        }
    }
}
