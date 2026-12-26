using System;
using System.Net;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;

using Assimalign.Cohesion.Connections;
using Assimalign.Cohesion.Connections.InMemory;
using Assimalign.Cohesion.Database.Protocol;
using Assimalign.Cohesion.Database.Storage.Tests.TestObjects;

namespace Assimalign.Cohesion.Database.Client.Tests;

/// <summary>
/// Runs a script on a fresh in-memory connection for each dial. A test can make a client flush
/// fail after the script ends, or while a silent peer is still connected.
/// </summary>
internal sealed class ScriptedClientPeer : DuplexConnectionFactory
{
    private readonly Func<ProtocolChannel, Task> _respond;
    private readonly int _failFlush;
    private readonly bool _silent;

    internal ScriptedClientPeer(Func<ProtocolChannel, Task> respond, int failFlush = 0, bool silent = false)
    {
        _respond = respond;
        _failFlush = failFlush;
        _silent = silent;
    }

    public override ConnectionCapabilities Capabilities => InMemoryConnectionPair.DefaultCapabilities;

    internal string Database { get; } = "test" + Guid.NewGuid().ToString("N");
    internal int Dials { get; private set; }
    internal Task Session { get; private set; } = Task.CompletedTask;
    internal IDuplexConnection? Transport { get; private set; }

    internal DatabaseClient CreateClient(string? password = null) => DatabaseClient.Create(new()
    {
        Settings = new() { Database = Database, EndPoint = InMemoryEndPoint.CreateEphemeral(), MaxPoolSize = 1, Password = password },
        Family = StreamingClientTestHarness.Family,
        ConnectionFactory = this,
    });

    protected override ValueTask<IDuplexConnection> ConnectCoreAsync(EndPoint endPoint, CancellationToken cancellationToken)
    {
        var (client, server) = InMemoryConnectionPair.Create(serverEndPoint: endPoint);
        Dials++;
        Session = DedicatedTestTask.Run(async () =>
        {
            await using (server)
            await using (var channel = new ProtocolChannel(server.AsStream(), StreamingClientTestHarness.Family, leaveOpen: true))
            {
                await _respond(channel);
            }
        });
        Transport = _failFlush == 0
            ? client
            : new FailingFlushConnection(client, _failFlush, _silent ? Task.CompletedTask : Session);
        return ValueTask.FromResult(Transport);
    }

    internal static async Task HandshakeAsync(ProtocolChannel channel, CancellationToken token)
    {
        await ExpectAsync(channel, ProtocolMessageType.Startup, token);
        await SendAsync(channel, ProtocolMessageType.Authenticate, token);
        await ExpectAsync(channel, ProtocolMessageType.AuthenticateResponse, token);
        await SendAsync(channel, ProtocolMessageType.Ready, token, new ProtocolReadyMessage(ProtocolVersion.Current, []).Encode());
    }

    internal static async Task ExpectAsync(ProtocolChannel channel, ProtocolMessageType type, CancellationToken token)
    {
        (await channel.Reader.ReadFrameAsync(token)).ShouldNotBeNull().Type.ShouldBe(type);
    }

    internal static async Task SendAsync(ProtocolChannel channel, ProtocolMessageType type, CancellationToken token,
        ReadOnlyMemory<byte> payload = default)
    {
        await channel.Writer.WriteFrameAsync(new ProtocolFrame(type, payload), token);
        await channel.Writer.FlushAsync(token);
    }
}
