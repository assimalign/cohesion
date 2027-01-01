using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Assimalign.Cohesion.Connections;
using Assimalign.Cohesion.Connections.InMemory;
using Assimalign.Cohesion.Database.Protocol;
using Assimalign.Cohesion.Database.Sql.Protocol;
using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Database.Client.Tests;

public sealed class DatabaseTransactionResetTests
{
    [Theory(DisplayName = "Cohesion Test [Database.Client] - Pool reset discards uncertified transaction sessions (#1540)")]
    [InlineData("invalid-status")]
    [InlineData("wrong-frame")]
    [InlineData("primary-error")]
    [InlineData("rollback-error")]
    [InlineData("rollback-still-active")]
    public async Task DisposeAsync_UncertifiedReset_ShouldRequireNewHandshake(string scenario)
    {
        // A 30-second hang guard bounds a broken scripted-peer protocol; duration decides nothing.
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var listener = new InMemoryConnectionListener();
        await using var client = TestClient.Create(new()
        {
            Family = SqlProtocol.Family,
            Settings = new() { Database = "sql", EndPoint = listener.EndPoint, MaxPoolSize = 1 },
            ConnectionFactory = listener.CreateFactory(),
        });
        Task peer = ServeAsync(listener, scenario, timeout.Token);
        try
        {
            await using var first = await client.ConnectAsync(timeout.Token);
            if (scenario == "primary-error")
            {
                var expected = new InvalidOperationException("Original complete statement failure.");
                (await Should.ThrowAsync<InvalidOperationException>(async () =>
                    await first.ExecuteAsync(new StatementExchange("BEGIN", expected), timeout.Token)))
                    .ShouldBeSameAs(expected);
                first.IsOpen.ShouldBeFalse();
            }
            else if (scenario is "invalid-status" or "wrong-frame")
            {
                (await Should.ThrowAsync<TestClientException>(async () =>
                    await first.ExecuteAsync(new StatementExchange("BEGIN"), timeout.Token)))
                    .Code.ShouldBe(ProtocolErrorCode.ProtocolViolation);
                first.IsOpen.ShouldBeFalse();
            }
            else { await first.ExecuteAsync(new StatementExchange("BEGIN"), timeout.Token); }
            await first.DisposeAsync();
            await using var next = await client.ConnectAsync(timeout.Token);
            (await next.ExecuteAsync(new StatementExchange("SELECT clean"), timeout.Token)).ShouldBe(0);
        }
        finally
        {
            await client.DisposeAsync();
            timeout.Cancel();
            await peer;
        }
    }

    private static async Task ServeAsync(InMemoryConnectionListener listener, string scenario, CancellationToken token)
    {
        try
        {
            for (int accepted = 0; accepted < 2; accepted++)
            {
                await using var transport = await listener.AcceptAsync(token);
                await using var channel = new ProtocolChannel(transport.AsStream(), SqlProtocol.Family);
                try
                {
                    var startup = ProtocolStartupMessage.Decode((await ReadAsync(channel, token)).Payload.Span);
                    await WriteAsync(channel, ProtocolMessageType.Authenticate, [], token);
                    (await ReadAsync(channel, token)).Type.ShouldBe(ProtocolMessageType.AuthenticateResponse);
                    byte[] ready = channel.Negotiate(startup.Version, startup.Capabilities).Encode();
                    await WriteAsync(channel, ProtocolMessageType.Ready, ready, token);
                    (await ReadAsync(channel, token)).Type.ShouldBe((ProtocolMessageType)64);
                    await WriteAsync(channel, (ProtocolMessageType)67, new ProtocolResultCompleteMessage(0).Encode(), token);
                    var type = scenario == "wrong-frame" && accepted == 0 ? ProtocolMessageType.Pong : ProtocolMessageType.Ready;
                    byte[] status = accepted == 1 ? [(byte)'I', 0] : scenario is "invalid-status" or "primary-error" ? [0] : [(byte)'T', 0];
                    await WriteAsync(channel, type, status, token);
                    if (accepted == 0 && scenario.StartsWith("rollback-", StringComparison.Ordinal))
                    {
                        var rollback = await ReadAsync(channel, token);
                        rollback.Type.ShouldBe((ProtocolMessageType)64);
                        ProtocolExecuteMessage.Decode(rollback.Payload.Span).Statement.ShouldBe("ROLLBACK");
                        if (scenario == "rollback-error")
                        { await WriteAsync(channel, ProtocolMessageType.Error, new ProtocolErrorMessage(ProtocolErrorCode.ExecutionFailure, "Reset refused.").Encode(), token); }
                        else
                        {
                            await WriteAsync(channel, (ProtocolMessageType)67, new ProtocolResultCompleteMessage(0).Encode(), token);
                            await WriteAsync(channel, ProtocolMessageType.Ready, [(byte)'T', 0], token);
                        }
                    }
                    while (await channel.Reader.ReadFrameAsync(token) is { } frame)
                    { if (frame.Type == ProtocolMessageType.Terminate) { break; } }
                }
                catch (IOException) { /* The client discards the deliberately malformed peer. */ }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    private static async ValueTask<ProtocolFrame> ReadAsync(ProtocolChannel channel, CancellationToken token)
        => await channel.Reader.ReadFrameAsync(token) ?? throw new ProtocolException("Scripted peer closed early.");

    private static async ValueTask WriteAsync(ProtocolChannel channel, ProtocolMessageType type, byte[] payload, CancellationToken token)
    {
        await channel.Writer.WriteFrameAsync(new(type, payload), token);
        await channel.Writer.FlushAsync(token);
    }

    private sealed class StatementExchange : DatabaseProtocolExchange<long>
    {
        private readonly string _statement;
        private readonly Exception? _failure;

        internal StatementExchange(string statement, Exception? failure = null)
            : base(SqlProtocol.Family, transactionStatus: true)
        {
            _statement = statement;
            _failure = failure;
        }

        protected override async ValueTask<long> ExecuteCoreAsync(ProtocolFrameReader reader,
            ProtocolFrameWriter writer, CancellationToken token)
        {
            await writer.WriteFrameAsync(new((ProtocolMessageType)64,
                ProtocolExecuteMessage.Create(_statement).Encode()), token);
            await writer.FlushAsync(token);
            var complete = (await reader.ReadFrameAsync(token)).ShouldNotBeNull();
            complete.Type.ShouldBe((ProtocolMessageType)67);
            long count = ProtocolResultCompleteMessage.Decode(complete.Payload.Span).AffectedCount;
            if (_failure is null) { return count; }
            MarkResponseComplete();
            throw _failure;
        }
    }
}
