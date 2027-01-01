using System;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Connections;
using Assimalign.Cohesion.Connections.InMemory;
using Assimalign.Cohesion.Database.Blob.Client;
using Assimalign.Cohesion.Database.Blob.Protocol;
using Assimalign.Cohesion.Database.Documents.Client;
using Assimalign.Cohesion.Database.Documents.Protocol;
using Assimalign.Cohesion.Database.Graph.Client;
using Assimalign.Cohesion.Database.Graph.Protocol;
using Assimalign.Cohesion.Database.KeyValuePair.Client;
using Assimalign.Cohesion.Database.KeyValuePair.Protocol;
using Assimalign.Cohesion.Database.Protocol;
using Assimalign.Cohesion.Database.Security;
using Assimalign.Cohesion.Database.Sql;
using Assimalign.Cohesion.Database.Sql.Client;
using Assimalign.Cohesion.Database.Sql.Protocol;
using Assimalign.Cohesion.Database.Storage.Tests.TestObjects;
using Assimalign.Cohesion.Database.Types;

using static Assimalign.Cohesion.Database.Client.Tests.ScriptedClientPeer;

namespace Assimalign.Cohesion.Database.Client.Tests;

/// <summary>
/// Exercises the same base-typed caller against every model, including each model's own exchange.
/// </summary>
public sealed class ModelClientTests
{
    public enum Model { Sql, KeyValue, Graph, Documents, Blob }

    public static TheoryData<Model> Models => new()
    {
        Model.Sql, Model.KeyValue, Model.Graph, Model.Documents, Model.Blob,
    };

    [Theory(DisplayName = "Cohesion Test [Database.Client] - A refused dial keeps the cause")]
    [MemberData(nameof(Models))]
    public async Task ConnectAsync_RefusedDial_ShouldPreserveCause(Model model)
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var refused = new SocketException((int)SocketError.ConnectionRefused);
        var factory = ScriptedConnectionFactory.Failing(() => refused);
        await using var client = CreateClient(model, factory);

        // Act
        var error = await FailureAsync(model, () => client.ConnectAsync(timeout.Token).AsTask());

        // Assert
        error.Code.ShouldBe(ProtocolErrorCode.ConnectionFailure);
        error.Diagnostics.ShouldBeEmpty();
        error.InnerException.ShouldBeSameAs(refused);
    }

    [Theory(DisplayName = "Cohesion Test [Database.Client] - Wrong password gives a model error")]
    [MemberData(nameof(Models))]
    public async Task ConnectAsync_WrongPassword_ShouldReportRefusal(Model model)
    {
        // The five clients use the same login frames. No model request can precede authentication.
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var listener = new InMemoryConnectionListener();
        await using var engine = await SqlDatabaseEngine.CreateBuilder("login")
            .AddDatabase("app", database => database.AddPrincipal("ada", DatabaseRole.Owner,
                principal => principal.FromPassword("correct password")))
            .AddServer(options =>
            {
                options.Listener = listener;
                options.AcceptPasswords = true;
            }).BuildAsync(timeout.Token);
        await engine.Servers.Single().StartAsync(timeout.Token);
        await using var client = CreateClient(model, listener.CreateFactory(), listener.EndPoint);
        client.Settings.Password = "wrong password";

        // Act
        var error = await FailureAsync(model, () => client.ConnectAsync(timeout.Token).AsTask());

        // Assert
        error.Code.ShouldBe(ProtocolErrorCode.AuthenticationFailed);
        error.Message.ShouldBe("Authentication failed for principal 'ada'.");
        error.Diagnostics.ShouldBeEmpty();
        error.InnerException.ShouldBeNull();
    }

    [Theory(DisplayName = "Cohesion Test [Database.Client] - A refusal keeps diagnostics")]
    [MemberData(nameof(Models))]
    public async Task ExecuteAsync_ServerError_ShouldPreserveDiagnostics(Model model)
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var listener = new InMemoryConnectionListener();
        Task peer = ReplyAsync(listener, model, truncate: false, timeout.Token);
        await using var client = CreateClient(model, listener.CreateFactory(), listener.EndPoint);
        await using var connection = await client.ConnectAsync(timeout.Token);

        // Act
        var error = await FailureAsync(model, () => RequestAsync(connection, timeout.Token));
        await peer;

        // Assert
        error.Code.ShouldBe(ProtocolErrorCode.ExecutionFailure);
        error.Message.ShouldBe("Operation failed.");
        error.InnerException.ShouldBeNull();
        var entry = error.Diagnostics.ShouldHaveSingleItem();
        entry.Code.ShouldBe("CK06008");
        entry.Message.ShouldBe("In use.");
        entry.Severity.ShouldBe(DiagnosticSeverity.Error);
        entry.Start.ShouldBe(2);
        entry.End.ShouldBe(5);
        entry.Line.ShouldBe(1);
        entry.Location.ShouldBe(DiagnosticLocation.Absolute);
    }

    [Theory(DisplayName = "Cohesion Test [Database.Client] - A broken reply keeps its cause")]
    [MemberData(nameof(Models))]
    public async Task ExecuteAsync_TruncatedFrame_ShouldPreserveCause(Model model)
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var listener = new InMemoryConnectionListener();
        Task peer = ReplyAsync(listener, model, truncate: true, timeout.Token);
        await using var client = CreateClient(model, listener.CreateFactory(), listener.EndPoint);
        await using var connection = await client.ConnectAsync(timeout.Token);

        // Act
        var error = await FailureAsync(model, () => RequestAsync(connection, timeout.Token));
        await peer;

        // Assert
        error.Code.ShouldBe(ProtocolErrorCode.ProtocolViolation);
        error.Message.ShouldBe("The connection ended inside a frame payload.");
        error.Diagnostics.ShouldBeEmpty();
        error.InnerException.ShouldBeOfType<ProtocolException>().Message.ShouldBe(error.Message);
        connection.IsOpen.ShouldBeFalse();
    }

    [Theory(DisplayName = "Cohesion Test [Database.Client] - Handshake metadata survives close")]
    [MemberData(nameof(Models))]
    public async Task DisposeAsync_ClosedConnection_ShouldKeepAgreement(Model model)
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ready = new ProtocolReadyMessage(ProtocolVersion.Current, []);
        var peer = new ScriptedClientPeer(async channel =>
        {
            var frame = (await channel.Reader.ReadFrameAsync(timeout.Token)).ShouldNotBeNull();
            frame.Type.ShouldBe(ProtocolMessageType.Startup);
            var startup = ProtocolStartupMessage.Decode(frame.Payload.Span);
            startup.Database.ShouldBe("app");
            startup.Principal.ShouldBe("ada");
            await SendAsync(channel, ProtocolMessageType.Authenticate, timeout.Token);
            await ExpectAsync(channel, ProtocolMessageType.AuthenticateResponse, timeout.Token);
            await SendAsync(channel, ProtocolMessageType.Ready, timeout.Token, ready.Encode());
            await ExpectAsync(channel, ProtocolMessageType.Terminate, timeout.Token);
        });
        await using var client = CreateClient(model, peer);
        await using var connection = await client.ConnectAsync(timeout.Token);
        client.Settings.Database = "elsewhere";
        client.Settings.Principal = "grace";
        connection.IsOpen.ShouldBeTrue();
        CheckAgreement();

        // Act
        await connection.DisposeAsync();
        await client.DisposeAsync();
        await peer.Session;

        // Assert
        connection.IsOpen.ShouldBeFalse();
        CheckAgreement();
        var closed = await Should.ThrowAsync<ObjectDisposedException>(
            () => RequestAsync(connection, timeout.Token));
        closed.ObjectName.ShouldBe(connection.GetType().FullName);
        var disposed = await Should.ThrowAsync<ObjectDisposedException>(
            () => client.ConnectAsync(timeout.Token).AsTask());
        disposed.ObjectName.ShouldBe(client.GetType().FullName);

        void CheckAgreement()
        {
            connection.Database.ShouldBe("app");
            connection.Principal.ShouldBe("ada");
            connection.ServerVersion.ShouldBe(ready.Version);
            connection.Capabilities.ToArray().ShouldBe(ready.Capabilities.ToArray());
        }
    }

    [Theory(DisplayName = "Cohesion Test [Database.Client] - Repeat closes join one return")]
    [MemberData(nameof(Models))]
    public async Task DisposeAsync_TerminatePending_ShouldShareTask(Model model)
    {
        // Dispose the pool first. The last connection must close its transport, and the third
        // flush (Terminate) waits for the server script to finish after both handshake writes.
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var closing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var peer = new ScriptedClientPeer(async channel =>
        {
            await HandshakeAsync(channel, timeout.Token);
            await ExpectAsync(channel, ProtocolMessageType.Terminate, timeout.Token);
            closing.SetResult();
            await release.Task.WaitAsync(timeout.Token);
        }, failFlush: 3);
        await using var client = CreateClient(model, peer);
        await using var connection = await client.ConnectAsync(timeout.Token);
        await client.DisposeAsync();

        // Act
        var first = connection.DisposeAsync().AsTask();
        try
        {
            await closing.Task.WaitAsync(timeout.Token);
            var second = connection.DisposeAsync().AsTask();
            var abort = connection.AbortAsync().AsTask();

            // Assert
            first.IsCompleted.ShouldBeFalse();
            second.IsCompleted.ShouldBeFalse();
            second.ShouldBeSameAs(first);
            abort.ShouldBeSameAs(first);
        }
        finally
        {
            release.TrySetResult();
            await first.WaitAsync(timeout.Token);
            await peer.Session;
        }
    }

    [Theory(DisplayName = "Cohesion Test [Database.Client] - Abort closes and replaces a session")]
    [MemberData(nameof(Models))]
    public async Task AbortAsync_HealthySession_ShouldForceNewDial(Model model)
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var peer = new ScriptedClientPeer(async channel =>
        {
            await HandshakeAsync(channel, timeout.Token);
            (await channel.Reader.ReadFrameAsync(timeout.Token)).ShouldBeNull();
        });
        await using var client = CreateClient(model, peer);
        await using var connection = await client.ConnectAsync(timeout.Token);
        var closed = peer.Transport.ShouldNotBeNull().ConnectionClosed;

        // Act
        await connection.AbortAsync();

        // Assert
        connection.IsOpen.ShouldBeFalse();
        closed.IsCancellationRequested.ShouldBeTrue();
        await peer.Session;
        await using var next = await client.ConnectAsync(timeout.Token);
        next.IsOpen.ShouldBeTrue();
        peer.Dials.ShouldBe(2);
        await next.AbortAsync();
        await peer.Session;
    }

    private static DatabaseClient CreateClient(Model model, IDuplexConnectionFactory factory,
        EndPoint? endPoint = null)
    {
        var settings = new DatabaseConnectionSettings
        {
            Database = "app",
            Principal = "ada",
            MaxPoolSize = 1,
            EndPoint = endPoint ?? InMemoryEndPoint.CreateEphemeral(),
        };
        return model switch
        {
            Model.Sql => SqlClient.Create(
                new() { Settings = settings, ConnectionFactory = factory }),
            Model.KeyValue => KeyValueClient.Create(
                new() { Settings = settings, ConnectionFactory = factory }),
            Model.Graph => GraphClient.Create(
                new() { Settings = settings, ConnectionFactory = factory }),
            Model.Documents => DocumentClient.Create(
                new() { Settings = settings, ConnectionFactory = factory }),
            Model.Blob => BlobClient.Create(
                new() { Settings = settings, ConnectionFactory = factory }),
            _ => throw new ArgumentOutOfRangeException(nameof(model)),
        };
    }

    private static async Task<DatabaseClientException> FailureAsync(Model model, Func<Task> action)
    {
        try
        {
            await action();
        }
        catch (DatabaseClientException error)
        {
            switch (model)
            {
                case Model.Sql: error.ShouldBeOfType<SqlClientException>(); break;
                case Model.KeyValue: error.ShouldBeOfType<KeyValueClientException>(); break;
                case Model.Graph: error.ShouldBeOfType<GraphClientException>(); break;
                case Model.Documents: error.ShouldBeOfType<DocumentClientException>(); break;
                case Model.Blob: error.ShouldBeOfType<BlobClientException>(); break;
                default: throw new ArgumentOutOfRangeException(nameof(model));
            }
            return error;
        }
        throw new InvalidOperationException("The client accepted the failed operation.");
    }

    private static Task RequestAsync(DatabaseConnection connection, CancellationToken token)
        => connection switch
        {
            SqlConnection sql => sql.ExecuteAsync("SELECT 1", cancellationToken: token).AsTask(),
            KeyValueConnection kv => kv.GetAsync("key"u8.ToArray(), token).AsTask(),
            GraphConnection graph =>
                graph.ExecuteAsync("RETURN 1", cancellationToken: token).AsTask(),
            DocumentConnection docs =>
                docs.ExecuteAsync("SELECT 1", cancellationToken: token).AsTask(),
            BlobConnection blob => blob.DeleteAsync("files", "photo", token).AsTask(),
            _ => throw new ArgumentOutOfRangeException(nameof(connection)),
        };

    private static Task ReplyAsync(InMemoryConnectionListener listener, Model model, bool truncate,
        CancellationToken token) => DedicatedTestTask.Run(async () =>
    {
        var family = model switch
        {
            Model.Sql => SqlProtocol.Family,
            Model.KeyValue => KeyValueProtocol.Family,
            Model.Graph => GraphProtocol.Family,
            Model.Documents => DocumentProtocol.Family,
            Model.Blob => BlobProtocol.Family,
            _ => throw new ArgumentOutOfRangeException(nameof(model)),
        };
        await using var server = await listener.AcceptAsync(token);
        await using var channel = new ProtocolChannel(server.AsStream(), family, leaveOpen: true);
        await HandshakeAsync(channel, token);
        // Execute is 64 in all four statement families.
        byte request = model == Model.Blob ? (byte)BlobProtocolMessageType.Delete : (byte)64;
        await ExpectAsync(channel, (ProtocolMessageType)request, token);
        if (truncate)
        {
            // Send just one byte of the promised payload, then close the transport.
            var partial = new byte[ProtocolFrameHeader.Size + 1];
            new ProtocolFrameHeader(ProtocolMessageType.Error, 8).WriteTo(partial);
            await server.Output.WriteAsync(partial, token);
            return;
        }

        const ProtocolErrorCode code = ProtocolErrorCode.ExecutionFailure;
        const string message = "Operation failed.";
        if (model == Model.Documents)
        {
            var failure = new DocumentProtocolFailureMessage(code, message,
                [new("CK06008", "In use.", 2, 5, DiagnosticSeverity.Error)
                    { Location = DiagnosticLocation.Absolute }]);
            await SendAsync(channel, (ProtocolMessageType)DocumentProtocolMessageType.Failure,
                token, failure.Encode());
        }
        else
        {
            var diagnostics = new ProtocolDiagnosticsMessage(
                [new(ProtocolDiagnosticSeverity.Error, "CK06008", "In use.", 2, 5, 1)]);
            await SendAsync(channel, ProtocolMessageType.Diagnostics, token, diagnostics.Encode());
            await SendAsync(channel, ProtocolMessageType.Error, token,
                new ProtocolErrorMessage(code, message).Encode());
        }
        if (model is Model.Sql or Model.Graph or Model.Documents)
        {
            var ready = new ProtocolTransactionStatusMessage(ProtocolTransactionStatus.Idle, false);
            await SendAsync(channel, ProtocolMessageType.Ready, token, ready.Encode());
        }
    });
}
