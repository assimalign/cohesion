using System;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Protocol;
using Assimalign.Cohesion.Database.Sql.Client;
using Assimalign.Cohesion.Database.Sql.Protocol;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Client.Tests;

/// <summary>Pool reuse follows the exchange's completion evidence rather than its error code.</summary>
public sealed class DatabaseExchangeHealthTests
{
    [Theory(DisplayName = "Cohesion Test [Database.Client] - Exchange health: complete statement failures preserve the next pool rental")]
    [InlineData("MERGE INTO users;", ProtocolErrorCode.ParseFailure)]
    [InlineData("SELECT id FROM missing_table", ProtocolErrorCode.ExecutionFailure)]
    public async Task ExecuteAsync_CompleteStatementFailure_ShouldReuseSameSession(string statement, ProtocolErrorCode code)
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var harness = await ClientTestHarness.StartAsync(configureSettings: settings => settings.MaxPoolSize = 1);
        var first = await harness.Client.ConnectAsync(timeout.Token);
        Guid sessionId = harness.Server.Sessions.ShouldHaveSingleItem().Id;

        // Act
        var exception = await Should.ThrowAsync<SqlClientException>(async () =>
            await first.ExecuteAsync(statement, cancellationToken: timeout.Token));
        await first.DisposeAsync();
        await using var next = await harness.Client.ConnectAsync(timeout.Token);
        var result = await next.QueryAsync("SELECT id FROM users WHERE id = 1",
            cancellationToken: timeout.Token);

        // Assert
        exception.Code.ShouldBe(code);
        next.ShouldNotBeSameAs(first);
        harness.Server.Sessions.ShouldHaveSingleItem().Id.ShouldBe(sessionId);
        var row = result.ShouldHaveSingleItem();
        row.FieldCount.ShouldBe(1);
        row[0].ShouldBe(1);
        harness.Server.Sessions.ShouldHaveSingleItem();
    }

    [Theory(DisplayName = "Cohesion Test [Database.Client] - Exchange health: statement-like codes cannot make an unread response reusable")]
    [InlineData(ProtocolErrorCode.ParseFailure)]
    [InlineData(ProtocolErrorCode.ExecutionFailure)]
    public async Task ExecuteAsync_UnreadResponseWithStatementCode_ShouldDiscardSession(ProtocolErrorCode code)
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var harness = await ClientTestHarness.StartAsync(configureSettings: settings => settings.MaxPoolSize = 1);
        await using var client = harness.CreateProtocolClient();
        var first = await client.ConnectAsync(timeout.Token);
        Guid sessionId = harness.Server.Sessions.ShouldHaveSingleItem().Id;

        // Act
        var exception = await Should.ThrowAsync<TestClientException>(async () =>
            await first.ExecuteAsync(new UnreadResponseExchange(code), timeout.Token));
        await first.DisposeAsync();
        await using var next = await client.ConnectAsync(timeout.Token);
        var id = await next.ExecuteAsync(new SelectIdExchange(2), timeout.Token);

        // Assert
        exception.Code.ShouldBe(code);
        harness.Server.Sessions.ShouldContain(session => session.Id != sessionId);
        id.ShouldBe(2);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Client] - Exchange health: completion evidence preserves a session independently of the diagnostic code")]
    public async Task ExecuteAsync_CompleteNonStatementFailure_ShouldReuseSameSession()
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var harness = await ClientTestHarness.StartAsync(configureSettings: settings => settings.MaxPoolSize = 1);
        await using var client = harness.CreateProtocolClient();
        var first = await client.ConnectAsync(timeout.Token);
        Guid sessionId = harness.Server.Sessions.ShouldHaveSingleItem().Id;

        // Act
        var exception = await Should.ThrowAsync<TestClientException>(async () =>
            await first.ExecuteAsync(new CompleteResponseExchange(throwAfterResponse: true), timeout.Token));
        await first.DisposeAsync();
        await using var next = await client.ConnectAsync(timeout.Token);
        var id = await next.ExecuteAsync(new SelectIdExchange(1), timeout.Token);

        // Assert
        exception.Code.ShouldBe(ProtocolErrorCode.Unavailable);
        next.ShouldNotBeSameAs(first);
        harness.Server.Sessions.ShouldHaveSingleItem().Id.ShouldBe(sessionId);
        id.ShouldBe(1);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Client] - Exchange health: each run starts without the previous run's completion evidence")]
    public async Task ExecuteAsync_ReusedExchangeWithoutNewEvidence_ShouldDiscardSession()
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var harness = await ClientTestHarness.StartAsync(configureSettings: settings => settings.MaxPoolSize = 1);
        await using var client = harness.CreateProtocolClient();
        var exchange = new CompleteOnceExchange();
        var first = await client.ConnectAsync(timeout.Token);
        Guid sessionId = harness.Server.Sessions.ShouldHaveSingleItem().Id;
        await Should.ThrowAsync<TestClientException>(async () =>
            await first.ExecuteAsync(exchange, timeout.Token));
        first.IsOpen.ShouldBeTrue();

        // Act: the same exchange runs again and this time leaves its response unread.
        await Should.ThrowAsync<TestClientException>(async () =>
            await first.ExecuteAsync(exchange, timeout.Token));
        bool openAfterSecondRun = first.IsOpen;
        await first.DisposeAsync();
        await using var next = await client.ConnectAsync(timeout.Token);
        var id = await next.ExecuteAsync(new SelectIdExchange(1), timeout.Token);

        // Assert
        openAfterSecondRun.ShouldBeFalse();
        harness.Server.Sessions.ShouldContain(session => session.Id != sessionId);
        id.ShouldBe(1);
    }

    // Probe the very same pool with a real single-row SELECT after a custom exchange.
    private sealed class SelectIdExchange : DatabaseProtocolExchange<int>
    {
        private readonly int _id;

        internal SelectIdExchange(int id) : base(SqlProtocol.Family, transactionStatus: true)
        {
            _id = id;
        }

        protected override async ValueTask<int> ExecuteCoreAsync(ProtocolFrameReader reader,
            ProtocolFrameWriter writer, CancellationToken token)
        {
            var query = ProtocolExecuteMessage.Create($"SELECT id FROM users WHERE id = {_id}");
            await writer.WriteFrameAsync(new((ProtocolMessageType)SqlProtocolMessageType.Execute,
                query.Encode()), token);
            await writer.FlushAsync(token);

            var header = (await reader.ReadFrameAsync(token)).ShouldNotBeNull();
            header.Type.ShouldBe((ProtocolMessageType)SqlProtocolMessageType.ResultHeader);
            ProtocolResultHeaderMessage.Decode(header.Payload.Span).Columns.ShouldHaveSingleItem();
            var row = (await reader.ReadFrameAsync(token)).ShouldNotBeNull();
            row.Type.ShouldBe((ProtocolMessageType)SqlProtocolMessageType.ResultRow);
            int id = DatabaseValueCodec.DecodeComponent(row.Payload.Span).ShouldBeOfType<int>();
            var complete = (await reader.ReadFrameAsync(token)).ShouldNotBeNull();
            complete.Type.ShouldBe((ProtocolMessageType)SqlProtocolMessageType.ResultComplete);
            ProtocolResultCompleteMessage.Decode(complete.Payload.Span).AffectedCount.ShouldBe(-1);
            return id;
        }
    }

    private sealed class UnreadResponseExchange : DatabaseProtocolExchange<bool>
    {
        private readonly ProtocolErrorCode _code;

        /// <summary>Initializes a new instance of the <see cref="UnreadResponseExchange"/> class.</summary>
        /// <param name="code">The error code the exchange reports after leaving its response unread.</param>
        public UnreadResponseExchange(ProtocolErrorCode code)
            : base(SqlProtocol.Family)
        {
            _code = code;
        }

        protected override async ValueTask<bool> ExecuteCoreAsync(ProtocolFrameReader reader, ProtocolFrameWriter writer, CancellationToken cancellationToken)
        {
            await writer.WriteFrameAsync(new ProtocolFrame(ProtocolMessageType.Ping, ReadOnlyMemory<byte>.Empty), cancellationToken);
            await writer.FlushAsync(cancellationToken);
            // Pong remains unread. A familiar statement code is no proof of a clean session.
            throw new TestClientException(_code, "Transfer stopped with its response unread.");
        }
    }

    private sealed class CompleteResponseExchange : DatabaseProtocolExchange<bool>
    {
        private readonly bool _throwAfterResponse;

        /// <summary>Initializes a new instance of the <see cref="CompleteResponseExchange"/> class.</summary>
        public CompleteResponseExchange(bool throwAfterResponse = false)
            : base(SqlProtocol.Family)
        {
            _throwAfterResponse = throwAfterResponse;
        }

        protected override async ValueTask<bool> ExecuteCoreAsync(ProtocolFrameReader reader, ProtocolFrameWriter writer, CancellationToken cancellationToken)
        {
            await writer.WriteFrameAsync(new ProtocolFrame(ProtocolMessageType.Ping, ReadOnlyMemory<byte>.Empty), cancellationToken);
            await writer.FlushAsync(cancellationToken);
            (await reader.ReadFrameAsync(cancellationToken))?.Type.ShouldBe(ProtocolMessageType.Pong);
            if (_throwAfterResponse)
            {
                MarkResponseComplete();
                throw new TestClientException(ProtocolErrorCode.Unavailable, "Completed model response rejected by the caller.");
            }
            return true;
        }
    }

    // Certifies its complete response on the first run only. The second run leaves Pong unread, so
    // only the base's reset before each run keeps the first run's evidence from reaching it.
    private sealed class CompleteOnceExchange : DatabaseProtocolExchange<bool>
    {
        private int _runs;

        /// <summary>Initializes a new instance of the <see cref="CompleteOnceExchange"/> class.</summary>
        public CompleteOnceExchange()
            : base(SqlProtocol.Family)
        {
        }

        protected override async ValueTask<bool> ExecuteCoreAsync(ProtocolFrameReader reader, ProtocolFrameWriter writer, CancellationToken cancellationToken)
        {
            await writer.WriteFrameAsync(new ProtocolFrame(ProtocolMessageType.Ping, ReadOnlyMemory<byte>.Empty), cancellationToken);
            await writer.FlushAsync(cancellationToken);
            if (++_runs == 1)
            {
                (await reader.ReadFrameAsync(cancellationToken))?.Type.ShouldBe(ProtocolMessageType.Pong);
                MarkResponseComplete();
            }
            throw new TestClientException(ProtocolErrorCode.Unavailable, $"Run {_runs} rejected by the caller.");
        }
    }
}
