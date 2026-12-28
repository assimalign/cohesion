using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Connections.InMemory;
using Assimalign.Cohesion.Database.Protocol;
using Assimalign.Cohesion.Database.Security;

// Deviates from RootNamespace because each model supplies its own requests and server.
namespace Assimalign.Cohesion.Database.Tests;

public sealed partial class DatabaseContractTests
{
    // A model that admits lower roles specifies the requests it grants them.
    static partial void RequiredRole(ProtocolFrame request, ref DatabaseRole required);

    [Theory(DisplayName = "Cohesion Test [Database] - Each request requires the role its model specifies")]
    [InlineData(DatabaseRole.Reader)]
    [InlineData(DatabaseRole.Writer)]
    public async Task Request_LowerRole_ShouldNeedTheRoleOfItsModel(DatabaseRole role)
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = timeout.Token;
        // The claims call the caller an owner. Only the role that the database gives counts.
        var caller = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim("sub", "svc-app", null, issuer), new Claim(ClaimTypes.Role, nameof(DatabaseRole.Owner), null, issuer)], "Test"));
        await using var listener = new InMemoryConnectionListener();
        await using var engine = await CreateBuilder()
            .AddDatabase("Sales", database => AddPrincipals(database, [new("app", role, Subject: "svc-app")]))
            .AddServer(options =>
            {
                options.Listener = listener;
                options.Authenticator = new AcceptingAuthenticator(caller);
            }).BuildAsync(token);
        var database = await engine.OpenDatabaseAsync("Sales", token);
        await WriteDataAsync(database);
        await engine.Servers.Single().StartAsync(token);

        foreach (var request in Requests)
        {
            await TestWire.ConnectAsync(listener, "Sales", async channel =>
            {
                var required = DatabaseRole.Owner;
                RequiredRole(request[0], ref required);

                // Act: a refusal answers the first frame.
                var failure = FindFailure(await SendRequestAsync(channel, role >= required ? request : [request[0]], token));

                // Assert
                if (role >= required)
                {
                    failure.ShouldBeNull();
                    return;
                }
                failure.ShouldBe((ProtocolErrorCode.ExecutionFailure, "CK07106",
                    $"The request needs the role {required}, and principal 'tester' has the role {role}."));
                if (EndsAfterFailure)
                {
                    (await channel.Reader.ReadFrameAsync(token)).ShouldBeNull();
                }
                else
                {
                    await TestWire.SendAsync(channel, ProtocolMessageType.Ping, ReadOnlyMemory<byte>.Empty, token);
                    await TestWire.ReadAsync(channel, ProtocolMessageType.Pong, token);
                }
            }, token);
        }

        // Assert: the data is unchanged, and a session in this process reads it without a role.
        (await ReadDataAsync(database)).ShouldBe(7);
    }

    [Fact(DisplayName = "Cohesion Test [Database] - The session of an owner may send every request")]
    public async Task Request_Owner_ShouldBeExecuted()
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = timeout.Token;
        await using var listener = new InMemoryConnectionListener();
        await using var engine = await CreateBuilder()
            .AddDatabase("Sales", database => AddPrincipals(database, [new("app", DatabaseRole.Owner, Subject: "svc-app")]))
            .AddServer(options =>
            {
                options.Listener = listener;
                options.Authenticator = new AcceptingAuthenticator(CreateCaller("svc-app"));
            }).BuildAsync(token);
        await WriteDataAsync(await engine.OpenDatabaseAsync("Sales", token));
        await engine.Servers.Single().StartAsync(token);

        await TestWire.ConnectAsync(listener, "Sales", async channel =>
        {
            foreach (var request in Requests)
            {
                // Act
                var response = await SendRequestAsync(channel, request, token);

                // Assert
                FindFailure(response).ShouldBeNull();
                EndsResponse(response[^1].Type).ShouldBeTrue();
            }
        }, token);
    }

    [Fact(DisplayName = "Cohesion Test [Database] - A session refuses every frame that is not in the list of requests")]
    public async Task Frame_NotARequest_ShouldBeUnexpected()
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = timeout.Token;
        await using var listener = new InMemoryConnectionListener();
        await using var engine = await CreateBuilder().AddDatabase("Sales").AddServer(options => options.Listener = listener).BuildAsync(token);
        await engine.Servers.Single().StartAsync(token);
        var types = Enumerable.Range(64, 192).Select(number => (ProtocolMessageType)number).Where(Family.Supports)
            .Except(Requests.Select(request => request[0].Type)).ToArray();

        foreach (var type in types)
        {
            await TestWire.ConnectAsync(listener, "Sales", async channel =>
            {
                // Act
                var failure = FindFailure(await SendRequestAsync(channel, [new(type, ReadOnlyMemory<byte>.Empty)], token)).ShouldNotBeNull();

                // Assert
                failure.Code.ShouldBe(ProtocolErrorCode.ProtocolViolation);
                if (failure.Diagnostic != "CS07002") // SQL's code for an acknowledgment without a COPY.
                {
                    failure.Message.ShouldBe($"Unexpected {type} frame in the ready state.");
                }
            }, token);
        }
    }

    private static async Task<List<ProtocolFrame>> SendRequestAsync(ProtocolChannel channel, ProtocolFrame[] request, CancellationToken token)
    {
        foreach (var frame in request)
        {
            await TestWire.SendAsync(channel, frame.Type, frame.Payload, token);
        }

        var response = new List<ProtocolFrame>();
        while (await channel.Reader.ReadFrameAsync(token) is { } frame)
        {
            response.Add(frame);
            if (EndsResponse(frame.Type)) { break; }
        }
        return response;
    }

    private static (ProtocolErrorCode Code, string? Diagnostic, string Message)? FindFailure(List<ProtocolFrame> response)
    {
        string? diagnostic = null;
        foreach (var frame in response)
        {
            if (frame.Type == ProtocolMessageType.Diagnostics)
            {
                diagnostic = ProtocolDiagnosticsMessage.Decode(frame.Payload.Span).Entries[0].Code;
            }
            else if (frame.Type == ProtocolMessageType.Error)
            {
                var error = ProtocolErrorMessage.Decode(frame.Payload.Span);
                return (error.Code, diagnostic, error.Message);
            }
            else if (DecodeFailure(frame) is { } failure)
            {
                return failure;
            }
        }
        return null;
    }

    private sealed class AcceptingAuthenticator : DatabaseAuthenticator
    {
        private readonly ClaimsPrincipal _caller;

        internal AcceptingAuthenticator(ClaimsPrincipal caller)
        {
            _caller = caller;
        }

        protected override ValueTask<ClaimsPrincipal?> AuthenticateCoreAsync(string database, string principal,
            ReadOnlyMemory<byte> evidence, CancellationToken cancellationToken) => ValueTask.FromResult<ClaimsPrincipal?>(_caller);
    }
}
