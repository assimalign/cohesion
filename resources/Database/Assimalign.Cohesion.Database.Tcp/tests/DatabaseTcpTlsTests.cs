using System;
using System.Diagnostics.Tracing;
using System.Linq;
using System.Net;
using System.Net.Security;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;
using Xunit.Abstractions;

using Assimalign.Cohesion.Connections;
using Assimalign.Cohesion.Connections.Security;
using Assimalign.Cohesion.Connections.Tcp;
using Assimalign.Cohesion.Database.Documents;
using Assimalign.Cohesion.Database.Protocol;
using Assimalign.Cohesion.Database.Sql;
using Assimalign.Cohesion.Database.Sql.Protocol;
using Assimalign.Cohesion.Database.Tcp.AotSample;
using Assimalign.Cohesion.Testing;

namespace Assimalign.Cohesion.Database.Tcp.Tests;

[Collection(nameof(DatabaseProcessEnvironmentCollection))]
public sealed class DatabaseTcpTlsTests
{
    private readonly ITestOutputHelper _output;

    public DatabaseTcpTlsTests(ITestOutputHelper output)
    {
        _output = output;
    }

    [Theory(DisplayName = "Cohesion Test [Database.Tcp] - Every model authenticates and answers Ping over TLS")]
    [InlineData(0)] [InlineData(1)] [InlineData(2)] [InlineData(3)] [InlineData(4)]
    public async Task Listen_ModelOverTls_ShouldServeHandshakeAndPing(int model)
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var certificate = TcpTestCertificate.Create();

        // Act
        var result = await TcpServerSmoke.RunAsync(model, timeout.Token, certificate: certificate);

        // Assert
        result.Endpoint.Address.ShouldBe(IPAddress.Loopback);
        result.Endpoint.Port.ShouldBeGreaterThan(0);
        result.Responses.ShouldBe([ProtocolMessageType.Authenticate, ProtocolMessageType.Ready, ProtocolMessageType.Pong]);
    }

    [Theory(DisplayName = "Cohesion Test [Database.Tcp] - Listen accepts each source of a TLS server certificate")]
    [InlineData("certificate")]
    [InlineData("context")]
    [InlineData("selection")]
    public async Task Listen_CertificateSource_ShouldPreserveOptionsAndEndpoint(string source)
    {
        // Arrange
        using var certificate = TcpTestCertificate.Create();
        var authentication = source switch
        {
            "certificate" => new SslServerAuthenticationOptions { ServerCertificate = certificate },
            "context" => new SslServerAuthenticationOptions
            {
                ServerCertificateContext = SslStreamCertificateContext.Create(certificate, null, offline: true),
            },
            _ => new SslServerAuthenticationOptions { ServerCertificateSelectionCallback = (_, _) => certificate },
        };
        var tls = new TlsServerOptions { AuthenticationOptions = authentication };
        var options = new SqlDatabaseServerOptions();

        // Act
        SqlDatabaseServerOptions result = options.Listen(new Uri("cohesion-db://localhost:5740"), tls);

        // Assert
        await using var listener = result.Listener.ShouldNotBeNull();
        result.ShouldBeSameAs(options);
        listener.EndPoint.ShouldBe(new IPEndPoint(IPAddress.Loopback, 5740));
        listener.Capabilities.Security.ShouldBe(ConnectionSecurity.Tls);
        tls.AuthenticationOptions.ShouldBeSameAs(authentication);
        authentication.ApplicationProtocols.ShouldBeNull();
    }

    [Fact(DisplayName = "Cohesion Test [Database.Tcp] - Invalid TLS listener arguments leave the configured listener in place")]
    public async Task Listen_InvalidTlsArguments_ShouldKeepListener()
    {
        // Arrange
        using var certificate = TcpTestCertificate.Create();
        var tls = new TlsServerOptions { AuthenticationOptions = { ServerCertificate = certificate } };
        var endpoint = new Uri("cohesion-db://127.0.0.1:5740");
        var options = new SqlDatabaseServerOptions().Listen(endpoint);
        await using var original = options.Listener.ShouldNotBeNull();

        // Act and assert
        Should.Throw<ArgumentNullException>(() => ((SqlDatabaseServerOptions)null!).Listen(endpoint, tls))
            .ParamName.ShouldBe("options");
        Should.Throw<ArgumentNullException>(() => options.Listen(null!, tls)).ParamName.ShouldBe("endpoint");
        options.Listener.ShouldBeSameAs(original);
        Should.Throw<ArgumentNullException>(() => options.Listen(endpoint, null!)).ParamName.ShouldBe("tlsOptions");
        options.Listener.ShouldBeSameAs(original);
        Should.Throw<ArgumentException>(() => options.Listen(new Uri("relative", UriKind.Relative), tls))
            .ParamName.ShouldBe("endpoint");
        options.Listener.ShouldBeSameAs(original);
        Should.Throw<InvalidOperationException>(() => options.Listen(new Uri("cohesion-db://example.test:5740"), tls))
            .Message.ShouldStartWith("CK07101:", Case.Sensitive);
        options.Listener.ShouldBeSameAs(original);

        foreach (var missing in new[] { new TlsServerOptions(), new TlsServerOptions { AuthenticationOptions = null! } })
        {
            var failure = Should.Throw<ArgumentException>(() => options.Listen(endpoint, missing));
            failure.ParamName.ShouldBe("tlsOptions");
            failure.Message.ShouldStartWith("CK07104:", Case.Sensitive);
            failure.Message.ShouldContain("ServerCertificate,", Case.Sensitive);
            failure.Message.ShouldContain("ServerCertificateContext", Case.Sensitive);
            failure.Message.ShouldContain("ServerCertificateSelectionCallback", Case.Sensitive);
            options.Listener.ShouldBeSameAs(original);
        }
    }

    [Theory(DisplayName = "Cohesion Test [Database.Tcp] - A wildcard TLS listener needs an authenticator before bind")]
    [InlineData(0)] [InlineData(1)] [InlineData(2)] [InlineData(3)] [InlineData(4)]
    public void Create_WildcardTlsWithoutAuthenticator_ShouldRefuseBeforeBind(int model)
    {
        // Arrange
        using var certificate = TcpTestCertificate.Create();
        var tls = new TlsServerOptions { AuthenticationOptions = { ServerCertificate = certificate } };
        var endpoint = new Uri("cohesion-db://0.0.0.0:5740");

        // Act: creation must fail before StartAsync can bind the server.
        var failure = Should.Throw<DatabaseException>(() => TcpServerSmoke.Create(model, endpoint, tlsOptions: tls));

        // Assert
        failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CK07103");
        failure.Message.ShouldContain(TcpServerSmoke.Models[model], Case.Sensitive);
    }

    [Theory(DisplayName = "Cohesion Test [Database.Tcp] - A wildcard TLS listener accepts passwords with and without an authenticator")]
    [InlineData(0)] [InlineData(1)] [InlineData(2)] [InlineData(3)] [InlineData(4)]
    public async Task Create_WildcardTlsWithPasswords_ShouldAccept(int model)
    {
        // Arrange
        await using var engine = DatabaseTcpTests.NewEngine(model);
        using var certificate = TcpTestCertificate.Create();
        foreach (var authentication in new[] { DatabaseTcpTests.Authentication.Passwords, DatabaseTcpTests.Authentication.CustomAndPasswords })
        {
            var listener = DatabaseTcpTests.NewListener(IPAddress.Any, certificate);

            // Act
            await using var server = DatabaseTcpTests.NewServer(model, engine, listener, 100, authentication: authentication);

            // Assert
            listener.Capabilities.Security.ShouldBe(ConnectionSecurity.Tls);
            server.EndPoint.ShouldBeNull();
        }
    }

    [Fact(DisplayName = "Cohesion Test [Database.Tcp] - Silent and plaintext peers leave the only session for a TLS client")]
    public async Task Listen_StalledAndFailedHandshakes_ShouldLeaveSessionAvailable()
    {
        // Arrange: two handshake slots force the plaintext peer to give up its slot.
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var certificate = TcpTestCertificate.Create();
        var tls = new TlsServerOptions
        {
            AuthenticationOptions = { ServerCertificate = certificate },
            MaxConcurrentHandshakes = 2,
            HandshakeTimeout = Timeout.InfiniteTimeSpan,
        };
        var (engine, endpoint) = await TcpServerSmoke.StartAsync(0, timeout.Token, tls, maxSessions: 1);
        await using var owned = engine;
        var tcp = new TcpConnectionFactory();
        await using var silent = await tcp.ConnectAsync(endpoint, timeout.Token);
        await using var plain = await tcp.ConnectAsync(endpoint, timeout.Token);
        await using var channel = new ProtocolChannel(plain.AsStream(), SqlProtocol.Family, leaveOpen: true);
        var startup = new ProtocolStartupMessage(ProtocolVersion.Current, "app", "plain");
        await channel.Writer.WriteFrameAsync(new(ProtocolMessageType.Startup, startup.Encode()), timeout.Token);
        await channel.Writer.FlushAsync(timeout.Token);

        // Act
        var factory = tcp.UseTls(TcpTestCertificate.ClientOptions(certificate));
        await using var client = await factory.ConnectAsync(endpoint, timeout.Token);
        var replies = await TcpServerSmoke.PingAsync(0, client.AsStream(), timeout.Token);

        // Assert
        replies.ShouldBe([ProtocolMessageType.Authenticate, ProtocolMessageType.Ready, ProtocolMessageType.Pong]);
        while (!plain.ConnectionClosed.IsCancellationRequested) { await Task.Delay(10, timeout.Token); }
        silent.ConnectionClosed.IsCancellationRequested.ShouldBeFalse();
        _output.WriteLine($"MaxSessions=1, silent peer still open, plaintext peer closed, replies {string.Join(", ", replies)}");
    }

    [Theory(DisplayName = "Cohesion Test [Database.Tcp] - A TLS peer that disconnects without Terminate closes its session without a fault")]
    [InlineData(0)] [InlineData(1)] [InlineData(2)] [InlineData(3)] [InlineData(4)]
    public async Task Listen_TlsClientDisposesWithoutTerminate_ShouldCloseWithoutFault(int model)
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var certificate = TcpTestCertificate.Create();
        var tls = new TlsServerOptions { AuthenticationOptions = { ServerCertificate = certificate } };
        var (engine, endpoint) = await TcpServerSmoke.StartAsync(model, timeout.Token, tls);
        await using var owned = engine;
        var factory = new TcpConnectionFactory().UseTls(TcpTestCertificate.ClientOptions(certificate));

        // Act
        EventSourceRecorder recorder;
        await using (var client = await factory.ConnectAsync(endpoint, timeout.Token))
        {
            var replies = await TcpServerSmoke.PingAsync(model, client.AsStream(), timeout.Token, terminate: false);
            replies.Last().ShouldBe(ProtocolMessageType.Pong);
            recorder = RecordSession(model);
        }

        // Assert: TCP completes the pipe and queues ConnectionClosed. Cancellation can reach the
        // session before the pending TLS read returns EOF. Neither outcome is a server fault.
        using (recorder)
        {
            string reason = await CloseReasonAsync(engine, recorder, timeout.Token);
            reason.ShouldBeOneOf("PeerClosed", "TransportFailed");
        }
    }

    [Theory(DisplayName = "Cohesion Test [Database.Tcp] - TLS end of input before TCP closes reports PeerClosed without Terminate")]
    [InlineData(0)] [InlineData(1)] [InlineData(2)] [InlineData(3)] [InlineData(4)]
    public async Task Listen_TlsEndBeforeSocketClose_ShouldReportPeerClosed(int model)
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var certificate = TcpTestCertificate.Create();
        var tls = new TlsServerOptions { AuthenticationOptions = { ServerCertificate = certificate } };
        var (engine, endpoint) = await TcpServerSmoke.StartAsync(model, timeout.Token, tls);
        await using var owned = engine;
        await using var tcp = await new TcpConnectionFactory().ConnectAsync(endpoint, timeout.Token);
        await using var stream = new SslStream(tcp.AsStream(), leaveInnerStreamOpen: true);
        await stream.AuthenticateAsClientAsync(TcpTestCertificate.ClientOptions(certificate).AuthenticationOptions, timeout.Token);
        var replies = await TcpServerSmoke.PingAsync(model, stream, timeout.Token, terminate: false);
        replies.Last().ShouldBe(ProtocolMessageType.Pong);
        using var recorder = RecordSession(model);

        // Act: send close_notify and keep the socket open until the server reports the session end.
        await stream.ShutdownAsync().WaitAsync(timeout.Token);

        // Assert
        (await CloseReasonAsync(engine, recorder, timeout.Token)).ShouldBe("PeerClosed");
    }

    private static EventSourceRecorder RecordSession(int model)
    {
        string suffix = model == 0 ? "Sql" : TcpServerSmoke.Models[model];
        string name = $"Assimalign.Cohesion.Database.{suffix}";
        return new EventSourceRecorder(EventSource.GetSources().Single(source => source.Name == name), EventLevel.Verbose);
    }

    private async Task<string> CloseReasonAsync(DatabaseEngine engine, EventSourceRecorder recorder, CancellationToken token)
    {
        var (closedId, faultedId, cleanupFailedId) = engine is DocumentDatabaseEngine ? (7, 9, 10) : (5, 7, 8);
        while (!recorder.Events.Any(item => item.EventId == closedId)) { await Task.Delay(10, token); }
        var events = recorder.Events;
        var closed = events.Where(item => item.EventId == closedId).ShouldHaveSingleItem();
        closed.EventName.ShouldBe("SessionClosed");
        events.Where(item => item.EventId == faultedId || item.EventId == cleanupFailedId).ShouldBeEmpty();
        string reason = closed.Payload![1].ShouldBeOfType<string>();
        _output.WriteLine($"{engine.Name} closed as {reason}, no SessionFaulted or SessionCleanupFailed");
        return reason;
    }
}
