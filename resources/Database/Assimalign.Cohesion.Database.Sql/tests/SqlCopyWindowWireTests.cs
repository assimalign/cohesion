using System;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Connections;
using Assimalign.Cohesion.Connections.InMemory;
using Assimalign.Cohesion.Connections.Tcp;
using Assimalign.Cohesion.Database.Protocol;
using Assimalign.Cohesion.Database.Sql.Client.Tests;
using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Sql.Protocol;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Tests;

public sealed class SqlCopyWindowWireTests
{
    private const int window = 8;
    private const int chunk = 16 * 1024;
    private const ProtocolMessageType copyTo = (ProtocolMessageType)SqlProtocolMessageType.CopyTo;
    private const ProtocolMessageType data = (ProtocolMessageType)SqlProtocolMessageType.CopyData;
    private const ProtocolMessageType complete = (ProtocolMessageType)SqlProtocolMessageType.CopyComplete;
    private const ProtocolMessageType acknowledged = (ProtocolMessageType)SqlProtocolMessageType.CopyAcknowledged;

    [Theory(DisplayName = "Cohesion Test [Sql] - COPY bounds unacknowledged frames and bytes at every window")]
    [InlineData(false, 7)]
    [InlineData(true, 7)]
    [InlineData(false, 8)]
    [InlineData(true, 8)]
    [InlineData(false, 9)]
    [InlineData(true, 9)]
    [InlineData(false, 16)]
    [InlineData(true, 16)]
    [InlineData(false, 129)]
    [InlineData(true, 129)]
    public async Task CopyToAsync_WithheldCredit_ShouldBoundFramesAndBytes(bool tcp, int frames)
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var harness = await StartAsync(tcp, frames, timeout.Token);
        await using var client = await ConnectAsync(harness, tcp, timeout.Token);
        await NegotiateAsync(client, ["sql.outbound-window"]);
        var clock = new SqlCopyClock();
        var pump = (SqlDatabaseServerSession)harness.Server.Sessions.ShouldHaveSingleItem();
        pump.CopyTimeProvider = clock;
        var writer = new SqlCopyTestWriter(pump);

        // Act and assert at each delivery, before extending credit.
        await RequestAsync(client);
        int received = 0, bytes = 0, confirmed = 0;
        var next = client.ExpectAsync(data);
        while (received < frames)
        {
            var frame = await next;
            frame.Payload.Length.ShouldBe(chunk);
            frame.Payload.Span.SequenceEqual(Encoding.UTF8.GetBytes(Render(received) + "\n")).ShouldBeTrue();
            received++;
            bytes += frame.Payload.Length;
            (received - confirmed).ShouldBeInRange(1, window);
            (bytes - confirmed * chunk).ShouldBeInRange(1, window * chunk);
            next = client.ExpectAsync(received == frames ? complete : data);
            if (received % window == 0)
            {
                if (received < frames)
                {
                    // Keep a read pending. The server must enter its full-window wait
                    // before another frame can arrive, independent of transport buffering.
                    var waiting = clock.WaitForWindowAsync(timeout.Token);
                    await Task.WhenAny(next, waiting);
                    next.IsCompleted.ShouldBeFalse();
                    await waiting;
                    (writer.FramesWritten - confirmed).ShouldBe(window);
                    (writer.BytesWritten - confirmed * chunk).ShouldBe((long)window * chunk);
                }
                await AcknowledgeAsync(client, received);
                confirmed = received;
            }
        }

        ProtocolCopyCompleteMessage.Decode((await next).Payload.Span).ShouldBe(new ProtocolCopyCompleteMessage(frames, frames * chunk));
        await AssertQueryAsync(client);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - COPY completes an exact final window and accepts its one late acknowledgment")]
    [InlineData(false, 8)]
    [InlineData(true, 8)]
    [InlineData(false, 16)]
    [InlineData(true, 16)]
    public async Task CopyToAsync_ExactWindow_ShouldCompleteBeforeFinalAcknowledgment(bool tcp, int frames)
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var harness = await StartAsync(tcp, frames, timeout.Token);
        await using var client = await ConnectAsync(harness, tcp, timeout.Token);
        await NegotiateAsync(client, ["sql.outbound-window"]);
        var clock = new SqlCopyClock();
        ((SqlDatabaseServerSession)harness.Server.Sessions.ShouldHaveSingleItem()).CopyTimeProvider = clock;
        await RequestAsync(client);
        for (int i = 1; i <= frames; i++)
        {
            await client.ExpectAsync(data);
            if (i % window == 0 && i < frames)
            {
                await clock.WaitForWindowAsync(timeout.Token);
                await AcknowledgeAsync(client, i);
            }
        }

        // Act. A server demanding the last acknowledgment would arm another deadline.
        var waiting = clock.WaitForWindowAsync(timeout.Token);
        var finished = client.ExpectAsync(complete);
        await Task.WhenAny(finished, waiting);

        // Assert
        waiting.IsCompleted.ShouldBeFalse();
        await timeout.CancelAsync();
        ProtocolCopyCompleteMessage.Decode((await finished).Payload.Span).RowCount.ShouldBe(frames);
        await AcknowledgeAsync(client, frames);
        await AssertQueryAsync(client);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - A failed COPY accepts only the exact acknowledgment for a full final window")]
    [InlineData(false, window, window, true)]
    [InlineData(true, window, window, true)]
    [InlineData(false, window, window - 1, false)]
    [InlineData(true, window, window - 1, false)]
    [InlineData(false, 3, 3, false)]
    [InlineData(true, 3, 3, false)]
    public async Task CopyToAsync_FailedExport_ShouldValidateLateAcknowledgment(bool tcp, int frames, int count, bool accepted)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var harness = await StartAsync(tcp, frames, timeout.Token, failAfterFrames: true);
        await using var client = await ConnectAsync(harness, tcp, timeout.Token);
        await NegotiateAsync(client, ["sql.outbound-window"]);
        await RequestAsync(client);
        for (int i = 0; i < frames; i++)
        {
            (await client.ExpectAsync(data)).Payload.Length.ShouldBe(chunk);
        }

        // The acknowledgment can already be in flight when the peer reads the statement error.
        await AcknowledgeAsync(client, count);
        var failure = ProtocolErrorMessage.Decode((await client.ExpectAsync(ProtocolMessageType.Error)).Payload.Span);
        failure.Code.ShouldBe(ProtocolErrorCode.ExecutionFailure);
        failure.Message.ShouldStartWith("CS05045:", Case.Sensitive);

        if (accepted)
        {
            await AssertQueryAsync(client);
        }
        else
        {
            var error = ProtocolErrorMessage.Decode((await client.ExpectAsync(ProtocolMessageType.Error)).Payload.Span);
            error.Code.ShouldBe(ProtocolErrorCode.ProtocolViolation);
            error.Message.ShouldContain("CS07002", Case.Sensitive);
            (await client.ReadAsync()).ShouldBeNull();
        }
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - COPY rejects invalid cumulative counts and closes the session")]
    [InlineData(false, "ahead")]
    [InlineData(true, "ahead")]
    [InlineData(false, "backwards")]
    [InlineData(true, "backwards")]
    [InlineData(false, "outside")]
    [InlineData(true, "outside")]
    [InlineData(false, "wrong-tail")]
    [InlineData(true, "wrong-tail")]
    [InlineData(false, "duplicate-tail")]
    [InlineData(true, "duplicate-tail")]
    [InlineData(false, "after-query")]
    [InlineData(true, "after-query")]
    public async Task CopyToAsync_InvalidCount_ShouldEndSession(bool tcp, string scenario)
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        int frames = scenario is "ahead" or "backwards" ? 2 * window : window;
        await using var harness = await StartAsync(tcp, frames, timeout.Token);
        await using var client = await ConnectAsync(harness, tcp, timeout.Token);
        await NegotiateAsync(client, ["sql.outbound-window"]);
        var session = (SqlDatabaseServerSession)harness.Server.Sessions.ShouldHaveSingleItem();
        long invalid = window;
        if (scenario != "outside")
        {
            await RequestAsync(client);
            for (int i = 0; i < window; i++) { await client.ExpectAsync(data); }
            if (scenario == "ahead") { invalid = window + 1; }
            else if (scenario == "backwards")
            {
                // Returning only three credits permits exactly three more frames.
                await AcknowledgeAsync(client, 3);
                for (int i = 0; i < 3; i++) { await client.ExpectAsync(data); }
                invalid = 2;
            }
            else
            {
                await client.ExpectAsync(complete);
                if (scenario == "wrong-tail") { invalid = window - 1; }
                if (scenario == "duplicate-tail") { await AcknowledgeAsync(client, window); }
                if (scenario == "after-query") { await AssertQueryAsync(client); }
            }
        }

        // Act
        await AcknowledgeAsync(client, invalid);

        // Assert
        var error = ProtocolErrorMessage.Decode((await client.ExpectAsync(ProtocolMessageType.Error)).Payload.Span);
        error.Code.ShouldBe(ProtocolErrorCode.ProtocolViolation);
        error.Message.ShouldContain("CS07002", Case.Sensitive);
        (await client.ReadAsync()).ShouldBeNull();
        await session.Completion.WaitAsync(timeout.Token);
        session.DatabaseSession.ShouldNotBeNull().Database.Coordinator.GetOpenContexts().ShouldBeEmpty();
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Missing COPY window capability refuses export and keeps SELECT working")]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task ExecuteAsync_WithoutWindow_ShouldRefuseCopyBeforeStartAndKeepSession(bool tcp, bool legacy)
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var harness = await SqlClientTestHarness.StartAsync(tcp: tcp);
        await using var client = await ConnectAsync(harness, tcp, timeout.Token);
        await NegotiateAsync(client, legacy ? ["sql.outbound-stream"] : []);

        // Act and assert for ordinary Execute and a peer sending the gated request directly.
        foreach (var type in new[] { (ProtocolMessageType)SqlProtocolMessageType.Execute, copyTo })
        {
            await client.SendAsync(type, new ProtocolCopyToMessage("COPY users TO STDOUT").Encode());
            var error = ProtocolErrorMessage.Decode((await client.ExpectAsync(ProtocolMessageType.Error)).Payload.Span);
            error.Code.ShouldBe(ProtocolErrorCode.ExecutionFailure);
            error.Message.ShouldContain("CS05096", Case.Sensitive);
            await AssertQueryAsync(client);
        }
    }

    private static async Task<SqlClientTestHarness> StartAsync(bool tcp, int frames, CancellationToken cancellationToken = default,
        bool failAfterFrames = false)
    {
        // One small stored integer casts to exactly one 16 KiB frame including LF.
        var builder = SqlDatabaseEngine.CreateBuilder("copy-window");
        var type = SqlType.CreateDomain("export_value", SqlType.Integer);
        builder.Types.Add(type).AddCast(SqlCast.Create<int, string>(type, SqlType.Text,
            value => failAfterFrames && value == frames ? "\ud800" : Render(value), SqlCastContext.Assignment));
        var harness = await SqlClientTestHarness.StartAsync(tcp: tcp, engine: builder.Build());
        try
        {
            harness.Engine.TryGetDatabase("app", out var database).ShouldBeTrue();
            await using var seed = await database!.CreateSessionAsync(cancellationToken);
            await seed.ExecuteAsync("CREATE TABLE payload(v export_value)", cancellationToken: cancellationToken);
            await seed.ExecuteAsync("INSERT INTO payload VALUES " + string.Join(',', Enumerable.Range(0, failAfterFrames ? frames + 1 : frames)
                .Select(i => $"({i})")), cancellationToken: cancellationToken);
            return harness;
        }
        catch { await harness.DisposeAsync(); throw; }
    }

    private static string Render(int i) => new((char)('a' + i % 26), chunk - 1);

    private static async Task<ProtocolTestClient> ConnectAsync(SqlClientTestHarness harness, bool tcp, CancellationToken cancellationToken = default)
    {
        IDuplexConnectionFactory factory = tcp ? new TcpConnectionFactory() : ((InMemoryConnectionListener)harness.Listener).CreateFactory();
        return new ProtocolTestClient(await factory.ConnectAsync(harness.Listener.EndPoint, cancellationToken));
    }

    private static async Task NegotiateAsync(ProtocolTestClient client, string[] capabilities)
    {
        await client.SendAsync(ProtocolMessageType.Startup,
            new ProtocolStartupMessage(ProtocolVersion.Current, "app", "probe") { Capabilities = capabilities }.Encode());
        await client.ExpectAsync(ProtocolMessageType.Authenticate);
        await client.SendAsync(ProtocolMessageType.AuthenticateResponse);
        var ready = await client.ExpectAsync(ProtocolMessageType.Ready);
        ProtocolReadyMessage.Decode(ready.Payload.Span).Capabilities.ShouldBe(capabilities.Where(name => name == "sql.outbound-window"));
    }

    private static async Task RequestAsync(ProtocolTestClient client)
    {
        await client.SendAsync(copyTo, new ProtocolCopyToMessage("COPY payload TO STDOUT").Encode());
        var start = await client.ExpectAsync((ProtocolMessageType)SqlProtocolMessageType.CopyStart);
        ProtocolCopyStartMessage.Decode(start.Payload.Span).WindowSize.ShouldBe(window);
    }

    private static Task AcknowledgeAsync(ProtocolTestClient client, long frames)
        => client.SendAsync(acknowledged, new ProtocolCopyAcknowledgedMessage(frames).Encode());

    private static async Task AssertQueryAsync(ProtocolTestClient client)
    {
        await client.SendAsync((ProtocolMessageType)SqlProtocolMessageType.Execute, ProtocolExecuteMessage.Create("SELECT 1").Encode());
        await client.ExpectAsync((ProtocolMessageType)SqlProtocolMessageType.ResultHeader);
        await client.ExpectAsync((ProtocolMessageType)SqlProtocolMessageType.ResultRow);
        await client.ExpectAsync((ProtocolMessageType)SqlProtocolMessageType.ResultComplete);
    }
}
