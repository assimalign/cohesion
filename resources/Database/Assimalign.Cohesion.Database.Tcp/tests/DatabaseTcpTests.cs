using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Security.Claims;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using Assimalign.Cohesion.Connections;
using Assimalign.Cohesion.Connections.Security;
using Assimalign.Cohesion.Connections.Tcp;
using Assimalign.Cohesion.Database.Hosting;
using Assimalign.Cohesion.Database.Protocol;
using Assimalign.Cohesion.Database.Security;
using Assimalign.Cohesion.Database.Sql;
using Assimalign.Cohesion.Database.Sql.Protocol;
using Assimalign.Cohesion.Database.Graph;
using Assimalign.Cohesion.Database.Graph.Protocol;
using Assimalign.Cohesion.Database.Documents;
using Assimalign.Cohesion.Database.Documents.Protocol;
using Assimalign.Cohesion.Database.Blob;
using Assimalign.Cohesion.Database.Blob.Protocol;
using Assimalign.Cohesion.Database.KeyValuePair;
using Assimalign.Cohesion.Database.KeyValuePair.Protocol;
using Shouldly;
using Xunit;
using Assimalign.Cohesion.Database.Tcp.AotSample;

namespace Assimalign.Cohesion.Database.Tcp.Tests;

public sealed class DatabaseTcpTests
{
    public enum Authentication { Unset, AllowAll, Custom, Passwords, CustomAndPasswords }

    public static TheoryData<int, string, Authentication, string?> AuthenticationCases()
    {
        (string Host, bool Loopback)[] endpoints =
        [
            ("127.0.0.1", true), ("127.42.0.7", true), ("[::1]", true), ("localhost", true),
            ("0.0.0.0", false), ("[::]", false), ("192.0.2.10", false), ("[2001:db8::10]", false),
        ];
        var cases = new TheoryData<int, string, Authentication, string?>();
        for (int model = 0; model < TcpServerSmoke.Models.Length; model++)
        {
            foreach (var (host, loopback) in endpoints)
            {
                foreach (var authentication in Enum.GetValues<Authentication>())
                {
                    cases.Add(model, host, authentication, loopback ? null : GetRefusal(authentication));
                }
            }
        }
        return cases;
    }

    // The code that refuses these options off loopback without TLS.
    internal static string? GetRefusal(Authentication authentication) => authentication switch
    {
        Authentication.Unset => "CK07103",
        Authentication.Passwords or Authentication.CustomAndPasswords => "CK07109",
        _ => null,
    };

    [Theory(DisplayName = "Cohesion Test [Database.Tcp] - Create: Non-loopback listeners require an authenticator, and TLS for passwords, before bind")]
    [MemberData(nameof(AuthenticationCases))]
    public async Task Create_TcpAuthentication_ShouldValidateBeforeBind(int model, string host, Authentication authentication, string? refusal)
    {
        // Arrange a directly supplied listener. A bind would replace port zero with the assigned port.
        await using var engine = NewEngine(model);
        var address = host == "localhost" ? IPAddress.Loopback : IPAddress.Parse(host);
        var endpoint = new IPEndPoint(address, 0);
        await using var listener = TcpConnectionListener.Create(tcp => tcp.EndPoint = endpoint);
        DatabaseServer Create() => NewServer(model, engine, listener, 100, authentication: authentication);

        // Act and assert
        if (refusal is not null)
        {
            AssertRefusal(Should.Throw<DatabaseException>(() => Create()), model, endpoint, refusal);
        }
        else
        {
            await using var server = Create();
            server.EndPoint.ShouldBeNull();
        }
        listener.EndPoint.ShouldBeOfType<IPEndPoint>().Port.ShouldBe(0);
    }

    [Theory(DisplayName = "Cohesion Test [Database.Tcp] - Build: Hosted listeners require an authenticator, and TLS for passwords, off loopback before bind")]
    [MemberData(nameof(AuthenticationCases))]
    public async Task Build_TcpAuthentication_ShouldValidateBeforeBind(int model, string host, Authentication authentication, string? refusal)
    {
        // Arrange. Set how clients log in after Listen, while the options are still being configured.
        var builder = DatabaseApplication.CreateBuilder();
        BindTrackingListener? listener = null;
        void Configure(DatabaseServerOptions options)
        {
            options.Listen(new Uri($"cohesion-db://{host}:5740"));
            listener = new BindTrackingListener(options.Listener!);
            options.Listener = listener;
            SetAuthentication(options, authentication);
        }
        switch (model)
        {
            case 0: builder.AddSqlEngine("orders", engine => engine.AddServer(Configure)); break;
            case 1: builder.AddGraphEngine("orders", engine => engine.AddServer(Configure)); break;
            case 2: builder.AddDocumentsEngine("orders", engine => engine.AddServer(Configure)); break;
            case 3: builder.AddBlobEngine("orders", engine => engine.AddServer(Configure)); break;
            case 4: builder.AddKeyValueEngine("orders", engine => engine.AddServer(Configure)); break;
            default: throw new ArgumentOutOfRangeException(nameof(model));
        }

        // Act and assert
        if (refusal is not null)
        {
            var failure = Should.Throw<DatabaseException>(() => builder.Build());
            AssertRefusal(failure, model, listener.ShouldNotBeNull().EndPoint, refusal);
        }
        else
        {
            await using var application = builder.Build();
            application.Context.Servers.ShouldHaveSingleItem().EndPoint.ShouldBeNull();
        }
        listener.ShouldNotBeNull().BindCount.ShouldBe(0);
    }

    [Theory(DisplayName = "Cohesion Test [Database.Tcp] - Start: Changing a loopback address after creation cannot enable an implicit wildcard bind")]
    [InlineData(0, Authentication.Unset)] [InlineData(1, Authentication.Unset)] [InlineData(2, Authentication.Unset)]
    [InlineData(3, Authentication.Unset)] [InlineData(4, Authentication.Unset)]
    [InlineData(0, Authentication.Passwords)] [InlineData(1, Authentication.Passwords)] [InlineData(2, Authentication.Passwords)]
    [InlineData(3, Authentication.Passwords)] [InlineData(4, Authentication.Passwords)]
    public async Task Start_TcpAddressChangedAfterCreation_ShouldRefuseBeforeBind(int model, Authentication authentication)
    {
        // Arrange
        await using var engine = NewEngine(model);
        var endpoint = new IPEndPoint(IPAddress.Loopback, 0);
        var listener = new BindTrackingListener(TcpConnectionListener.Create(tcp => tcp.EndPoint = endpoint));
        await using var server = NewServer(model, engine, listener, 100, authentication: authentication);
        endpoint.Address = IPAddress.Any;

        // Act
        var failure = await Should.ThrowAsync<DatabaseException>(() => server.StartAsync(CancellationToken.None));

        // Assert
        AssertRefusal(failure, model, endpoint, GetRefusal(authentication)!);
        listener.BindCount.ShouldBe(0);
        server.EndPoint.ShouldBeNull();
    }

    [Theory(DisplayName = "Cohesion Test [Database.Tcp] - Create: Passwords beside AllowAll are refused on every address, with or without TLS")]
    [InlineData(0)] [InlineData(1)] [InlineData(2)] [InlineData(3)] [InlineData(4)]
    public async Task Create_PasswordsBesideAllowAll_ShouldRefuse(int model)
    {
        // Arrange
        await using var engine = NewEngine(model);
        using var certificate = TcpTestCertificate.Create();
        foreach (var address in new[] { IPAddress.Loopback, IPAddress.Any })
        {
            foreach (bool tls in new[] { false, true })
            {
                await using var listener = NewListener(address, tls ? certificate : null);

                // Act
                var failure = Should.Throw<DatabaseException>(() => NewServer(model, engine, listener, 100,
                    authenticator: DatabaseAuthenticator.AllowAll, acceptPasswords: true));

                // Assert
                failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CK07108");
                failure.Message.ShouldBe($"The {TcpServerSmoke.Models[model]} server for engine '{engine.Name}' has AcceptPasswords and " +
                    "DatabaseAuthenticator.AllowAll. AllowAll makes every caller an owner without a password. Remove one of the two.");
            }
        }
    }

    internal static IDuplexConnectionListener NewListener(IPAddress address, X509Certificate2? certificate)
    {
        IDuplexConnectionListener listener = TcpConnectionListener.Create(tcp => tcp.EndPoint = new IPEndPoint(address, 0));
        return certificate is null
            ? listener
            : listener.UseTls(new TlsServerOptions { AuthenticationOptions = { ServerCertificate = certificate } });
    }

    private static void AssertRefusal(DatabaseException failure, int model, EndPoint endpoint, string code)
    {
        var diagnostic = failure.Diagnostics.ShouldHaveSingleItem();
        diagnostic.Code.ShouldBe(code);
        diagnostic.Message.ShouldBe(failure.Message);
        failure.Message.ShouldContain(TcpServerSmoke.Models[model], Case.Sensitive);
        failure.Message.ShouldContain(endpoint.ToString()!, Case.Sensitive);
        failure.Message.ShouldContain("listen on loopback");
        if (code == "CK07109")
        {
            failure.Message.ShouldContain("cannot accept passwords");
            failure.Message.ShouldContain("without TLS", Case.Sensitive);
            return;
        }

        failure.Message.ShouldContain("set an authenticator");
        failure.Message.ShouldContain("AcceptPasswords", Case.Sensitive);
        failure.Message.ShouldContain("accept every caller");
        failure.Message.ShouldContain("DatabaseAuthenticator.AllowAll", Case.Sensitive);
    }

    private static void SetAuthentication(DatabaseServerOptions options, Authentication authentication)
    {
        options.AcceptPasswords = authentication is Authentication.Passwords or Authentication.CustomAndPasswords;
        options.Authenticator = authentication switch
        {
            Authentication.Unset or Authentication.Passwords => null,
            Authentication.AllowAll => DatabaseAuthenticator.AllowAll,
            Authentication.Custom or Authentication.CustomAndPasswords => new RejectingAuthenticator(),
            _ => throw new ArgumentOutOfRangeException(nameof(authentication)),
        };
    }

    private sealed class RejectingAuthenticator : DatabaseAuthenticator
    {
        protected override ValueTask<ClaimsPrincipal?> AuthenticateCoreAsync(string database, string principal,
            ReadOnlyMemory<byte> evidence, CancellationToken cancellationToken) => ValueTask.FromResult<ClaimsPrincipal?>(null);
    }

    private sealed class BindTrackingListener : DuplexConnectionListener
    {
        private readonly IDuplexConnectionListener _inner;

        internal BindTrackingListener(IDuplexConnectionListener inner) => _inner = inner;

        internal int BindCount { get; private set; }
        public override ListenerId Id => _inner.Id;
        public override EndPoint EndPoint => _inner.EndPoint;
        public override ConnectionCapabilities Capabilities => _inner.Capabilities;

        public override ValueTask BindAsync(CancellationToken cancellationToken = default)
        {
            BindCount++;
            throw new InvalidOperationException("Unexpected attempt to bind the listener.");
        }

        protected override ValueTask<IDuplexConnection> AcceptCoreAsync(CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("Unexpected attempt to accept a connection.");

        public override ValueTask DisposeAsync() => _inner.DisposeAsync();
    }

    [Theory(DisplayName = "Cohesion Test [Database.Tcp] - Invalid limits are reported before a missing listener")]
    [InlineData(0, true)] [InlineData(1, true)] [InlineData(2, true)] [InlineData(3, true)] [InlineData(4, true)]
    [InlineData(0, false)] [InlineData(1, false)] [InlineData(2, false)] [InlineData(3, false)] [InlineData(4, false)]
    public async Task Create_InvalidLimitsAndMissingListener_ShouldReportLimit(int model, bool invalidSessions)
    {
        // Arrange
        await using var engine = NewEngine(model);

        // Act
        var failure = Should.Throw<ArgumentException>(() => NewServer(model, engine, null,
            invalidSessions ? 0 : 100, invalidSessions ? null : TimeSpan.Zero));

        // Assert
        failure.ParamName.ShouldBe(invalidSessions ? "MaxSessions" : "ShutdownDrainTimeout");
        failure.Message.ShouldStartWith(invalidSessions ? "CK08002:" : "CK08003:", Case.Sensitive);
    }

    [Theory(DisplayName = "Cohesion Test [Database.Tcp] - Explicit listeners serve every model with a platform assignment present")]
    [InlineData(0)] [InlineData(1)] [InlineData(2)] [InlineData(3)] [InlineData(4)]
    public async Task Create_ExplicitListenerAndPlatformAssignment_ShouldServeHandshakeAndPing(int model)
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        // Act
        var result = await TcpServerSmoke.RunAsync(model, timeout.Token, withPlatformAssignment: true);

        // Assert
        result.Responses.ShouldBe([ProtocolMessageType.Authenticate, ProtocolMessageType.Ready, ProtocolMessageType.Pong]);
    }

    [Theory(DisplayName = "Cohesion Test [Database.Tcp] - Scoped endpoint assignments do not supply a listener")]
    [InlineData(0, "")] [InlineData(1, "")] [InlineData(2, "")] [InlineData(3, "")] [InlineData(4, "")]
    [InlineData(0, "5740")] [InlineData(1, "5740")] [InlineData(2, "5740")] [InlineData(3, "5740")] [InlineData(4, "5740")]
    public async Task Create_ScopedPlatformAssignment_ShouldRequireExplicitListener(int model, string port)
    {
        // Arrange: supply both a wire endpoint and an HTTP endpoint to the current scope.
        using var environment = AppEnvironment.Enter(AppEnvironmentScope.Create(new Dictionary<string, string>
        {
            [AppEnvironment.Variables.Platform] = "test",
            [AppEnvironment.Variables.ControlPlaneEndpoint] = "https://control.test:443",
            [AppEnvironment.Variables.Endpoint("http", "HOST")] = "127.0.0.1",
            [AppEnvironment.Variables.Endpoint("http", "PORT")] = "5741",
            [AppEnvironment.Variables.Endpoint("http", "SCHEME")] = "http",
            [AppEnvironment.Variables.Endpoint(TcpServerSmoke.Endpoints[model], "HOST")] = "127.0.0.1",
            [AppEnvironment.Variables.Endpoint(TcpServerSmoke.Endpoints[model], "PORT")] = port,
            [AppEnvironment.Variables.Endpoint(TcpServerSmoke.Endpoints[model], "SCHEME")] = "cohesion-db",
        }, CancellationToken.None));
        await using var engine = NewEngine(model);

        AppEnvironment.TryGetEndpoint(TcpServerSmoke.Endpoints[model], out _).ShouldBe(port.Length > 0);

        // Act
        var failure = Should.Throw<ArgumentException>(() => NewServer(model, engine, null, 100));

        // Assert
        failure.ParamName.ShouldBe("Listener");
        failure.Message.ShouldStartWith("CK08001:", Case.Sensitive);
    }

    [Theory(DisplayName = "Cohesion Test [Database.Tcp] - Concrete builder options bind and serve every model over TCP (#1391)")]
    [InlineData(0)] [InlineData(1)] [InlineData(2)] [InlineData(3)] [InlineData(4)]
    public async Task Listen_ModelBuilder_ShouldServeHandshakeAndPing(int model)
    {
        // Thirty-second hang guard; no elapsed-time assertion decides the outcome.
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var result = await TcpServerSmoke.RunAsync(model, timeout.Token);
        result.Endpoint.Address.ShouldBe(IPAddress.Loopback);
        result.Endpoint.Port.ShouldBeGreaterThan(0);
        result.Responses.ShouldBe([ProtocolMessageType.Authenticate, ProtocolMessageType.Ready, ProtocolMessageType.Pong]);
    }

    [Theory(DisplayName = "Cohesion Test [Database.Tcp] - Resource hosts preserve IP, localhost and wildcard binding (#1391)")]
    [InlineData("127.0.0.1", "127.0.0.1")]
    [InlineData("localhost", "127.0.0.1")]
    [InlineData("0.0.0.0", "0.0.0.0")]
    [InlineData("[::1]", "::1")]
    [InlineData("[::]", "::")]
    public async Task Listen_LiteralHost_ShouldConfigureExpectedAddress(string host, string address)
    {
        var options = new GraphDatabaseServerOptions();
        GraphDatabaseServerOptions result = options.Listen(new Uri($"cohesion-db://{host}:5740"));
        result.ShouldBeSameAs(options);
        result.Listener.ShouldNotBeNull().EndPoint.ShouldBe(new IPEndPoint(IPAddress.Parse(address), 5740));
        await result.Listener.DisposeAsync();
    }

    [Fact(DisplayName = "Cohesion Test [Database.Tcp] - Invalid endpoints and DNS hosts are refused before listener creation (#1391)")]
    public void Listen_InvalidEndpoint_ShouldPreserveArgumentsAndRefuseDns()
    {
        var options = new BlobDatabaseServerOptions();
        Should.Throw<ArgumentNullException>(() => options.Listen(null!)).ParamName.ShouldBe("endpoint");
        Should.Throw<ArgumentNullException>(() => ((GraphDatabaseServerOptions)null!).Listen(new Uri("cohesion-db://127.0.0.1:1"))).ParamName.ShouldBe("options");
        Should.Throw<ArgumentException>(() => options.Listen(new Uri("relative", UriKind.Relative)));
        Should.Throw<ArgumentException>(() => options.Listen(new Uri("cohesion-db://127.0.0.1:0")));
        var dns = Should.Throw<InvalidOperationException>(() => options.Listen(new Uri("cohesion-db://example.test:5740")));
        dns.Message.ShouldStartWith("CK07101:", Case.Sensitive);
        options.Listener.ShouldBeNull();
    }

    [Theory(DisplayName = "Cohesion Test [Database.Tcp] - Server option refusals identify model, engine and parameter (#1391)")]
    [InlineData(0, true)] [InlineData(1, true)] [InlineData(2, true)] [InlineData(3, true)] [InlineData(4, true)]
    [InlineData(0, false)] [InlineData(1, false)] [InlineData(2, false)] [InlineData(3, false)] [InlineData(4, false)]
    public async Task Create_InvalidOptions_ShouldNameModelEngineAndOption(int model, bool missingListener)
    {
        await using var engine = NewEngine(model);
        await using var listener = TcpConnectionListener.Create(o => o.EndPoint = new IPEndPoint(IPAddress.Loopback, 0));
        var failure = Should.Throw<ArgumentException>(() => NewServer(model, engine, missingListener ? null : listener, missingListener ? 100 : 0));
        failure.ParamName.ShouldBe(missingListener ? "Listener" : "MaxSessions");
        failure.Message.ShouldContain(TcpServerSmoke.Models[model], Case.Sensitive);
        failure.Message.ShouldContain(engine.Name.ToString(), Case.Sensitive);
        failure.Message.ShouldStartWith(missingListener ? "CK08001:" : "CK08002:", Case.Sensitive);
    }

    [Theory(DisplayName = "Cohesion Test [Database.Tcp] - Drain refusals retain timer bounds and identify their option (#1391)")]
    [InlineData(0)] [InlineData(1)] [InlineData(2)] [InlineData(3)] [InlineData(4)]
    public async Task Create_InvalidDrain_ShouldNameTimeoutAndEngine(int model)
    {
        await using var engine = NewEngine(model);
        await using var listener = TcpConnectionListener.Create(o => o.EndPoint = new IPEndPoint(IPAddress.Loopback, 0));
        var failure = Should.Throw<ArgumentOutOfRangeException>(() => NewServer(model, engine, listener, 100, TimeSpan.Zero));
        failure.ParamName.ShouldBe("ShutdownDrainTimeout");
        failure.Message.ShouldContain(engine.Name.ToString(), Case.Sensitive);
        failure.Message.ShouldContain(TcpServerSmoke.Models[model], Case.Sensitive);
        failure.Message.ShouldStartWith("CK08003:", Case.Sensitive);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Tcp] - Shared options preserve model-specific zero and infinite timer policies (#1391)")]
    public async Task Create_ModelTimerPolicies_ShouldRemainUnchanged()
    {
        await using var documents = DocumentDatabaseEngine.Create("zero-document", new());
        await using var documentListener = TcpConnectionListener.Create(o => o.EndPoint = new IPEndPoint(IPAddress.Loopback, 0));
        await using var documentServer = DocumentDatabaseServer.Create(documents, new()
        { Listener = documentListener, AuthenticationTimeout = TimeSpan.Zero, IdleTimeout = TimeSpan.Zero });
        await using var blobs = BlobDatabaseEngine.Create("zero-blob", new());
        await using var blobListener = TcpConnectionListener.Create(o => o.EndPoint = new IPEndPoint(IPAddress.Loopback, 0));
        Should.Throw<ArgumentOutOfRangeException>(() => BlobDatabaseServer.Create(blobs, new()
        { Listener = blobListener, AuthenticationTimeout = TimeSpan.Zero })).ParamName.ShouldBe("AuthenticationTimeout");
        await using var blobServer = BlobDatabaseServer.Create(blobs, new()
        { Listener = blobListener, AuthenticationTimeout = Timeout.InfiniteTimeSpan, IdleTimeout = Timeout.InfiniteTimeSpan });
    }

    internal static DatabaseEngine NewEngine(int model) => model switch
    {
        0 => SqlDatabaseEngine.Create("guard-" + TcpServerSmoke.Models[model], new()),
        1 => GraphDatabaseEngine.Create("guard-" + TcpServerSmoke.Models[model], new()),
        2 => DocumentDatabaseEngine.Create("guard-" + TcpServerSmoke.Models[model], new()),
        3 => BlobDatabaseEngine.Create("guard-" + TcpServerSmoke.Models[model], new()),
        4 => KeyValueDatabaseEngine.Create("guard-" + TcpServerSmoke.Models[model], new()),
        _ => throw new ArgumentOutOfRangeException(nameof(model)),
    };

    internal static DatabaseServer NewServer(int model, DatabaseEngine engine, IDuplexConnectionListener? listener,
        int max, TimeSpan? drain = null, DatabaseAuthenticator? authenticator = null, bool acceptPasswords = false)
        => NewServer(model, engine, options =>
        {
            options.Listener = listener;
            options.Authenticator = authenticator;
            options.AcceptPasswords = acceptPasswords;
            options.MaxSessions = max;
            options.ShutdownDrainTimeout = drain ?? TimeSpan.FromSeconds(30);
        });

    internal static DatabaseServer NewServer(int model, DatabaseEngine engine, IDuplexConnectionListener listener,
        int max, Authentication authentication)
        => NewServer(model, engine, options =>
        {
            options.Listener = listener;
            options.MaxSessions = max;
            SetAuthentication(options, authentication);
        });

    private static DatabaseServer NewServer(int model, DatabaseEngine engine, Action<DatabaseServerOptions> configure)
    {
        T Options<T>() where T : DatabaseServerOptions, new()
        {
            var options = new T();
            configure(options);
            return options;
        }
        return model switch
        {
            0 => SqlDatabaseServer.Create((SqlDatabaseEngine)engine, Options<SqlDatabaseServerOptions>()),
            1 => GraphDatabaseServer.Create((GraphDatabaseEngine)engine, Options<GraphDatabaseServerOptions>()),
            2 => DocumentDatabaseServer.Create((DocumentDatabaseEngine)engine, Options<DocumentDatabaseServerOptions>()),
            3 => BlobDatabaseServer.Create((BlobDatabaseEngine)engine, Options<BlobDatabaseServerOptions>()),
            4 => KeyValueDatabaseServer.Create((KeyValueDatabaseEngine)engine, Options<KeyValueDatabaseServerOptions>()),
            _ => throw new ArgumentOutOfRangeException(nameof(model)),
        };
    }
}
