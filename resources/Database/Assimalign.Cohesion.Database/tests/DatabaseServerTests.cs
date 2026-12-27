using System;
using System.Net;
using System.Security.Claims;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Connections;
using Assimalign.Cohesion.Database.Protocol;
using Assimalign.Cohesion.Database.Security;

namespace Assimalign.Cohesion.Database.Tests;

/// <summary>
/// The root <see cref="DatabaseServer"/> and <see cref="DatabaseServerSession"/> bases
/// (concrete-types plan rows 9 and 11, phase 3, #1259): the server's one lifecycle state machine
/// the four model servers each carried, and the server session's identity, handshake values and
/// disposal.
/// </summary>
public class DatabaseServerTests
{
    [Fact(DisplayName = "Cohesion Test [Database] - Server: the engine is the constructor's and is required")]
    public void Constructor_Engine_ShouldBeFixedAndRequired()
    {
        // Arrange
        var engine = new TestEngine();

        // Act
        var server = new TestServer(engine);

        // Assert
        server.Engine.ShouldBeSameAs(engine);
        server.Running.ShouldBeFalse();
        Should.Throw<ArgumentNullException>(() => new TestServer(null!));
    }

    [Fact(DisplayName = "Cohesion Test [Database] - Server: the bound address is required and set only once")]
    public void SetEndPoint_SecondBind_ShouldPreserveTheFirstAddress()
    {
        // Arrange
        using var engine = new TestEngine();
        var server = new TestServer(engine);
        var address = new IPEndPoint(IPAddress.Loopback, 5740);

        // Act
        var before = server.EndPoint;
        Should.Throw<ArgumentNullException>(() => server.Bind(null!));
        server.Bind(address);

        // Assert
        before.ShouldBeNull();
        server.EndPoint.ShouldBeSameAs(address);
        Should.Throw<InvalidOperationException>(() => server.Bind(new IPEndPoint(IPAddress.Loopback, 5741)));
        server.EndPoint.ShouldBeSameAs(address);
    }

    [Fact(DisplayName = "Cohesion Test [Database] - Server: an unresolved handle leaves the bound address unset")]
    public void SetEndPoint_UnresolvedHandle_ShouldStillAcceptAnAddress()
    {
        // Arrange
        using var engine = new TestEngine();
        var server = new TestServer(engine);
        var handle = new FileHandleEndPoint(42, FileHandleType.Tcp);
        var address = new IPEndPoint(IPAddress.Loopback, 5740);

        // Act
        var failure = Should.Throw<DatabaseException>(() => server.Bind(handle));

        // Assert
        failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CK07105");
        server.EndPoint.ShouldBeNull();
        server.Bind(address);
        server.EndPoint.ShouldBeSameAs(address);
    }

    [Fact(DisplayName = "Cohesion Test [Database] - Server: a start starts once, and a second start while running returns")]
    public async Task StartAsync_Twice_ShouldStartOnce()
    {
        // Arrange
        var server = new TestServer(new TestEngine());

        // Act
        await server.StartAsync();
        await server.StartAsync();

        // Assert
        server.Starts.ShouldBe(1);
        server.Running.ShouldBeTrue();
    }

    [Fact(DisplayName = "Cohesion Test [Database] - Server: a stop is terminal and idempotent, and a start after it is refused")]
    public async Task StopAsync_AfterStart_ShouldBeTerminal()
    {
        // Arrange
        var server = new TestServer(new TestEngine());
        await server.StartAsync();

        // Act
        await server.StopAsync();
        await server.StopAsync();
        await server.DisposeAsync();

        // Assert
        server.Stops.ShouldBe(1);
        server.Running.ShouldBeFalse();
        await Should.ThrowAsync<ObjectDisposedException>(async () => await server.StartAsync());
        server.Starts.ShouldBe(1);
    }

    [Fact(DisplayName = "Cohesion Test [Database] - Server: a server that never started still stops, so the leaf releases what it owns")]
    public async Task StopAsync_NeverStarted_ShouldCallTheStopCore()
    {
        // Arrange
        var server = new TestServer(new TestEngine());

        // Act
        await server.DisposeAsync();

        // Assert
        server.Stops.ShouldBe(1);
        server.Starts.ShouldBe(0);
    }

    [Fact(DisplayName = "Cohesion Test [Database] - Server: a failed start leaves the server stopped for good")]
    public async Task StartAsync_Fails_ShouldBeTerminal()
    {
        // Arrange
        var failure = new InvalidOperationException("bind failed");
        var server = new TestServer(new TestEngine()) { StartFailure = failure };

        // Act
        var error = await Should.ThrowAsync<InvalidOperationException>(async () => await server.StartAsync());
        server.StartFailure = null;
        await Should.ThrowAsync<ObjectDisposedException>(async () => await server.StartAsync());
        await server.StopAsync();

        // Assert
        error.ShouldBeSameAs(failure);
        server.Starts.ShouldBe(1);
        server.Stops.ShouldBe(0);
        server.Running.ShouldBeFalse();
    }

    [Fact(DisplayName = "Cohesion Test [Database] - Server: a canceled start never reaches the core and leaves the server startable")]
    public async Task StartAsync_Canceled_ShouldNotCallTheCore()
    {
        // Arrange
        var server = new TestServer(new TestEngine());
        using var source = new CancellationTokenSource();
        source.Cancel();

        // Act
        await Should.ThrowAsync<OperationCanceledException>(async () => await server.StartAsync(source.Token));
        await server.StartAsync();

        // Assert
        server.Starts.ShouldBe(1);
        server.Running.ShouldBeTrue();
    }

    [Fact(DisplayName = "Cohesion Test [Database] - Server: the first listener failure is kept, and the stop throws it once after the stop core ran (#2316)")]
    public async Task ReportListenerFailure_WhileRunning_ShouldBeThrownByTheStop()
    {
        // Arrange
        var failure = new TimeoutException("The socket can no longer accept.");
        var server = new TestServer(new TestEngine());
        await server.StartAsync();
        var before = server.Fault;

        // Act
        server.EndListener(failure);
        server.EndListener(new InvalidOperationException("A later failure."));
        bool runningAfterFailure = server.Running;
        var thrown = await Record.ExceptionAsync(() => server.StopAsync());
        await server.StopAsync();
        await server.DisposeAsync();

        // Assert
        before.ShouldBeNull();
        runningAfterFailure.ShouldBeTrue();
        thrown.ShouldBeSameAs(failure);
        server.Fault.ShouldBeSameAs(failure);
        server.Stops.ShouldBe(1);
        Should.Throw<ArgumentNullException>(() => server.EndListener(null!)).ParamName.ShouldBe("exception");
    }

    [Fact(DisplayName = "Cohesion Test [Database] - Server: a cancellation nobody asked for is no canceled stop (#2316)")]
    public async Task ReportListenerFailure_Cancellation_ShouldBecomeAnAbortedConnection()
    {
        // Arrange
        var released = new OperationCanceledException();
        var server = new TestServer(new TestEngine());
        await server.StartAsync();

        // Act
        server.EndListener(released);
        var thrown = await Record.ExceptionAsync(() => server.StopAsync());

        // Assert
        var fault = server.Fault.ShouldBeOfType<ConnectionAbortedException>();
        fault.Message.ShouldBe("The listener was released while its server was running.");
        fault.InnerException.ShouldBeSameAs(released);
        thrown.ShouldBeSameAs(fault);
    }

    [Fact(DisplayName = "Cohesion Test [Database] - Server session: the id is fixed and the handshake values are set once")]
    public void ServerSession_HandshakeValues_ShouldBeSetOnce()
    {
        // Arrange
        var session = new TestServerSession();
        var other = new TestServerSession();
        var principal = new ClaimsPrincipal(new GenericIdentity("svc-user"));
        var id = session.Id;

        // Act
        var versionBefore = session.ProtocolVersion;
        var callerBefore = (session.Principal, session.Role);
        session.Negotiate(new ProtocolVersion(1, 0));
        session.Authenticate("svc-user", principal, DatabaseRole.Writer);

        // Assert
        id.ShouldNotBe(Guid.Empty);
        session.Id.ShouldBe(id);
        other.Id.ShouldNotBe(id);
        versionBefore.ShouldBe(default(ProtocolVersion));
        callerBefore.ShouldBe((null, DatabaseRole.None));
        session.ProtocolVersion.ShouldBe(new ProtocolVersion(1, 0));
        Should.Throw<InvalidOperationException>(() => session.Negotiate(new ProtocolVersion(1, 0)));
        Should.Throw<InvalidOperationException>(() => session.Authenticate("other-user", new ClaimsPrincipal(new GenericIdentity("other")), DatabaseRole.Owner));
        Should.Throw<ArgumentNullException>(() => other.Authenticate(null!, principal, DatabaseRole.Owner)).ParamName.ShouldBe("claimedName");
        Should.Throw<ArgumentNullException>(() => other.Authenticate("svc-user", null!, DatabaseRole.Owner)).ParamName.ShouldBe("principal");
        session.Principal.ShouldBeSameAs(principal);
        session.Role.ShouldBe(DatabaseRole.Writer);
        other.Role.ShouldBe(DatabaseRole.None);
    }

    [Theory(DisplayName = "Cohesion Test [Database] - Server session: a request needs the required role or a higher one")]
    [InlineData(DatabaseRole.None, DatabaseRole.Reader, false)]
    [InlineData(DatabaseRole.Reader, DatabaseRole.Reader, true)]
    [InlineData(DatabaseRole.Reader, DatabaseRole.Writer, false)]
    [InlineData(DatabaseRole.Writer, DatabaseRole.Reader, true)]
    [InlineData(DatabaseRole.Writer, DatabaseRole.Owner, false)]
    [InlineData(DatabaseRole.Owner, DatabaseRole.Reader, true)]
    [InlineData(DatabaseRole.Owner, DatabaseRole.Owner, true)]
    public void ThrowIfNotPermitted_Role_ShouldRefuseALowerOne(DatabaseRole role, DatabaseRole required, bool admitted)
    {
        // Arrange: a role claim says that the caller is an owner, which is for the database to say.
        var session = new TestServerSession();
        var identity = new ClaimsIdentity([new Claim(ClaimTypes.Role, nameof(DatabaseRole.Owner))], "Test");
        session.Authenticate("svc-user", new ClaimsPrincipal(identity), role);

        // Act
        var refused = Record.Exception(() => session.Require(required));

        // Assert
        if (admitted)
        {
            refused.ShouldBeNull();
            return;
        }

        var diagnostic = refused.ShouldBeOfType<DatabaseException>().Diagnostics.ShouldHaveSingleItem();
        diagnostic.Code.ShouldBe("CK07106");
        diagnostic.Message.ShouldBe($"The request needs the role {required}, and principal 'svc-user' has the role {role}.");
    }

    [Fact(DisplayName = "Cohesion Test [Database] - Server session: a session is refused every request until it is authenticated")]
    public void ThrowIfNotPermitted_NotAuthenticated_ShouldRefuse()
    {
        // Arrange
        var session = new TestServerSession();

        // Act
        var refused = Should.Throw<DatabaseException>(() => session.Require(DatabaseRole.Reader));

        // Assert
        refused.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CK07106");
    }

    [Fact(DisplayName = "Cohesion Test [Database] - Server session: the engine session is the leaf's, and disposal reaches the core")]
    public async Task ServerSession_EngineSessionAndDisposal_ShouldBeTheLeafs()
    {
        // Arrange
        var engineSession = new TestSession(new TestDatabase("appdb", new TestEngine()));
        var session = new TestServerSession();
        var before = session.DatabaseSession;

        // Act
        session.Session = engineSession;
        await session.DisposeAsync();

        // Assert
        before.ShouldBeNull();
        session.DatabaseSession.ShouldBeSameAs(engineSession);
        session.DisposeCores.ShouldBe(1);
    }
}
