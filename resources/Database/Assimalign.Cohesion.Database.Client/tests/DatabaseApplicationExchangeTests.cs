using System;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Connections;
using Assimalign.Cohesion.Connections.InMemory;
using Assimalign.Cohesion.Database.Graph.Protocol;
using Assimalign.Cohesion.Database.Protocol;
using Assimalign.Cohesion.Database.Sql.Protocol;

using static Assimalign.Cohesion.Database.Client.Tests.ScriptedClientPeer;

namespace Assimalign.Cohesion.Database.Client.Tests;

public sealed class DatabaseApplicationExchangeTests
{
    [Fact(DisplayName = "Cohesion Test [Database.Client] - The negotiated subset survives close")]
    public async Task ConnectAsync_ApplicationCapabilities_ShouldRetainOnlyNegotiatedNames()
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var peer = new ScriptedClientPeer(async channel =>
        {
            var frame = (await channel.Reader.ReadFrameAsync(timeout.Token)).ShouldNotBeNull();
            frame.Type.ShouldBe(ProtocolMessageType.Startup);
            var startup = ProtocolStartupMessage.Decode(frame.Payload.Span);
            startup.Capabilities.ShouldBe(["app.a", "app.b"]);
            await SendAsync(channel, ProtocolMessageType.Authenticate, timeout.Token);
            await ExpectAsync(channel, ProtocolMessageType.AuthenticateResponse, timeout.Token);
            var ready = new ProtocolReadyMessage(ProtocolVersion.Current, ["app.b"]);
            await SendAsync(channel, ProtocolMessageType.Ready, timeout.Token, ready.Encode());
            await ExpectAsync(channel, ProtocolMessageType.Terminate, timeout.Token);
        });
        await using var client = TestClient.Create(new()
        {
            Settings = new() { Database = "app", EndPoint = InMemoryEndPoint.CreateEphemeral() },
            Family = new ProtocolMessageFamily("app", [new("app.a"), new("app.b")], null, 64),
            ConnectionFactory = peer,
        });

        // Act
        await using var connection = await client.ConnectAsync(timeout.Token);
        connection.Capabilities.ShouldBe(["app.b"]);
        await connection.DisposeAsync();
        await client.DisposeAsync();
        await peer.Session;

        // Assert
        connection.Capabilities.ShouldBe(["app.b"]);
    }

    [Theory(DisplayName = "Cohesion Test [Database.Client] - Application Execute exchanges drain transaction status before the next exchange")]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(false, false, true)]
    [InlineData(false, true, true)]
    public async Task ExecuteAsync_ApplicationExchange_ShouldConsumeStatusDespiteDefaultConstructor(bool cancelAfterResult, bool failAfterResult, bool paths)
    {
        // Arrange: the exchange cancels at the exact result/status boundary, without a timing race.
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var caller = new CancellationTokenSource();
        await using var listener = new InMemoryConnectionListener();
        await using var client = TestClient.Create(new()
        {
            Family = paths ? GraphProtocol.Family : SqlProtocol.Family,
            Settings = new() { Database = "sql", EndPoint = listener.EndPoint, MaxPoolSize = 1 },
            ConnectionFactory = listener.CreateFactory(),
        });
        Task peer = ServeAsync();
        try
        {
            await using var connection = await client.ConnectAsync(timeout.Token);
            var exchange = cancelAfterResult ? new ApplicationExchange(caller) : new ApplicationExchange(failAfterResult, paths);

            // Act
            if (failAfterResult)
            {
                await Should.ThrowAsync<InvalidOperationException>(async () => await connection.ExecuteAsync(exchange, caller.Token));
            }
            else { (await connection.ExecuteAsync(exchange, caller.Token)).ShouldBe(0); }

            // Assert: a completed COMMIT remains successful even if cancellation fires before Ready.
            connection.IsOpen.ShouldBeTrue();
            (await connection.ExecuteAsync(new ApplicationExchange(false, paths), timeout.Token)).ShouldBe(0);
        }
        finally
        {
            await client.DisposeAsync();
            timeout.Cancel();
            await peer;
        }

        async Task ServeAsync()
        {
            try
            {
                await using var transport = await listener.AcceptAsync(timeout.Token);
                await using var channel = new ProtocolChannel(transport.AsStream(), paths ? GraphProtocol.Family : SqlProtocol.Family);
                var startup = ProtocolStartupMessage.Decode((await channel.Reader.ReadFrameAsync(timeout.Token))!.Value.Payload.Span);
                await SendAsync(ProtocolMessageType.Authenticate, []);
                (await channel.Reader.ReadFrameAsync(timeout.Token))!.Value.Type.ShouldBe(ProtocolMessageType.AuthenticateResponse);
                await SendAsync(ProtocolMessageType.Ready, channel.Negotiate(startup.Version, startup.Capabilities).Encode());
                for (int i = 0; i < 2; i++)
                {
                    var next = await channel.Reader.ReadFrameAsync(timeout.Token);
                    if (next is null || next.Value.Type == ProtocolMessageType.Terminate) { return; }
                    var request = next.Value;
                    request.Type.ShouldBe((ProtocolMessageType)(paths ? 68 : 64));
                    ProtocolExecuteMessage.Decode(request.Payload.Span).Statement.ShouldBe(paths ? "MATCH (n) RETURN n" : "COMMIT");
                    await SendAsync((ProtocolMessageType)(paths ? 70 : 67), new ProtocolResultCompleteMessage(0).Encode());
                    await SendAsync(ProtocolMessageType.Ready, [(byte)'I', 0]);
                }
                (await channel.Reader.ReadFrameAsync(timeout.Token))!.Value.Type.ShouldBe(ProtocolMessageType.Terminate);

                async Task SendAsync(ProtocolMessageType type, byte[] payload)
                {
                    await channel.Writer.WriteFrameAsync(new(type, payload), timeout.Token);
                    await channel.Writer.FlushAsync(timeout.Token);
                }
            }
            catch (OperationCanceledException) when (timeout.IsCancellationRequested) { }
        }
    }

    private sealed class ApplicationExchange : DatabaseProtocolExchange<long>
    {
        private readonly CancellationTokenSource? _caller;
        private readonly bool _fail;
        private readonly bool _paths;

        internal ApplicationExchange(bool fail, bool paths) : base(paths ? GraphProtocol.Family : SqlProtocol.Family)
        {
            _fail = fail;
            _paths = paths;
        }

        internal ApplicationExchange(CancellationTokenSource caller) : base(SqlProtocol.Family, transactionStatus: true)
        {
            _caller = caller;
        }

        protected override async ValueTask<long> ExecuteCoreAsync(ProtocolFrameReader reader, ProtocolFrameWriter writer, CancellationToken token)
        {
            await writer.WriteFrameAsync(new((ProtocolMessageType)(_paths ? 68 : 64),
                ProtocolExecuteMessage.Create(_paths ? "MATCH (n) RETURN n" : "COMMIT").Encode()), token);
            await writer.FlushAsync(token);
            var result = (await reader.ReadFrameAsync(token))!.Value;
            result.Type.ShouldBe((ProtocolMessageType)(_paths ? 70 : 67));
            long count = ProtocolResultCompleteMessage.Decode(result.Payload.Span).AffectedCount;
            _caller?.Cancel();
            if (_fail)
            {
                MarkResponseComplete();
                throw new InvalidOperationException("Completed application statement.");
            }
            return count;
        }
    }
}
