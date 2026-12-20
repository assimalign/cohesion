using System;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;
using Xunit.Abstractions;

using Assimalign.Cohesion.Database.Protocol;
using Assimalign.Cohesion.Database.Sql.Client;
using Assimalign.Cohesion.Database.Sql.Client.Tests;
using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Sql.Protocol;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Tests;

[Collection(nameof(SqlDatabaseEventSourceCollection))]
public sealed class SqlCopyQueryDeliveryTests : IDisposable
{
    private const int Budget = 65536;
    private const int RowCount = 512;
    private const string Copy = "COPY (SELECT id AS number, note FROM payload) TO STDOUT WITH (FORMAT csv, HEADER)";
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "sql-copy-query-" + Guid.NewGuid().ToString("N"));
    private readonly ITestOutputHelper _output;

    public SqlCopyQueryDeliveryTests(ITestOutputHelper output) { _output = output; }
    public void Dispose() { if (Directory.Exists(_directory)) { Directory.Delete(_directory, true); } }

    [Theory(DisplayName = "Cohesion Test [Sql] - COPY query with exhausted temp quota sends diagnostics before CopyStart")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CopyToAsync_NoSpillHeadroom_ShouldRefuseBeforeStart(bool tcp)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        await using var harness = await StartAsync(tcp, 0, token);
        await using var probe = await SqlCopyWireProbe.OpenAsync(harness, tcp, token);
        var session = (SqlDatabaseSession)harness.Server.Sessions.ShouldHaveSingleItem().DatabaseSession!;

        await probe.SendAsync((ProtocolMessageType)SqlProtocolMessageType.CopyTo, new ProtocolCopyToMessage(Copy).Encode(), token);

        var first = await probe.ReadAsync(token);
        first.Type.ShouldBe(ProtocolMessageType.Diagnostics);
        ProtocolDiagnosticsMessage.Decode(first.Payload.Span).Entries.ShouldContain(d => d.Code == "CS05067");
        (await probe.ReadAsync(token)).Type.ShouldBe(ProtocolMessageType.Error);
        (await probe.ReadAsync(token)).Type.ShouldBe(ProtocolMessageType.Ready);
        AssertReleased(session);
        await probe.SendAsync((ProtocolMessageType)SqlProtocolMessageType.CopyTo, new ProtocolCopyToMessage("COPY (SELECT 42 AS answer) TO STDOUT").Encode(), token);
        (await probe.ReadAsync(token)).Type.ShouldBe((ProtocolMessageType)SqlProtocolMessageType.CopyStart);
        var data = await probe.ReadAsync(token);
        data.Type.ShouldBe((ProtocolMessageType)SqlProtocolMessageType.CopyData);
        data.Payload.ToArray().ShouldBe("42\n"u8.ToArray());
        (await probe.ReadAsync(token)).Type.ShouldBe((ProtocolMessageType)SqlProtocolMessageType.CopyComplete);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - COPY query disposes active spool, grant, snapshot and admission after delivery")]
    [InlineData(false, "complete")]
    [InlineData(true, "complete")]
    [InlineData(false, "cancel")]
    [InlineData(true, "cancel")]
    [InlineData(false, "disconnect")]
    [InlineData(true, "disconnect")]
    [InlineData(false, "encoder")]
    [InlineData(true, "encoder")]
    public async Task CopyToAsync_SpooledDelivery_ShouldReleaseOwners(bool tcp, string outcome)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
        await using var harness = await StartAsync(tcp, 4194304, timeout.Token);
        await using var connection = await harness.Client.ConnectAsync(timeout.Token);
        var session = (SqlDatabaseSession)harness.Server.Sessions.ShouldHaveSingleItem().DatabaseSession!;
        using var destination = new SqlCopyWireGate();
        string sql = outcome == "encoder" ? "COPY (SELECT id, note, marker FROM payload) TO STDOUT" : Copy;
        var copying = connection.CopyToAsync(sql, destination, cancellation.Token).AsTask();
        try
        {
            if (await Task.WhenAny(copying, destination.Entered.Task).WaitAsync(timeout.Token) == copying)
            { await copying; }
            destination.Entered.Task.IsCompletedSuccessfully.ShouldBeTrue();
            AssertHeld(session);
            if (outcome == "cancel") { cancellation.Cancel(); }
            if (outcome == "disconnect") { await connection.AbortAsync(); }
        }
        finally { destination.Release.TrySetResult(); }

        if (outcome == "complete")
        {
            (await copying).ShouldBe(RowCount);
            destination.Length.ShouldBeGreaterThan(8L * Budget);
        }
        else if (outcome == "encoder")
        {
            var error = await Should.ThrowAsync<SqlClientException>(async () => await copying);
            error.Diagnostics.ShouldContain(d => d.Code == "CS05045");
            destination.Length.ShouldBeGreaterThan(0);
        }
        else if (outcome == "cancel") { await Should.ThrowAsync<OperationCanceledException>(async () => await copying); }
        else { await Should.ThrowAsync<Exception>(async () => await copying); }

        if (outcome != "complete")
        {
            while (harness.Server.Sessions.Count != 0) { await Task.Delay(1, timeout.Token); }
        }
        AssertReleased(session);
        var peak = session.LastStatementMetrics!.PeakHashMemoryBytes;
        peak.ShouldBeInRange(1L, (long)Budget);
        _output.WriteLine($"outcome={outcome}, tcp={tcp}, bytes delivered={destination.Length}, ledger peak={peak}, budget={Budget}");
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - COPY query releases its spool when the peer closes without acknowledging data")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CopyToAsync_NoAcknowledgment_ShouldReleaseOnPeerClose(bool tcp)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var harness = await StartAsync(tcp, 4194304, timeout.Token);
        await using var probe = await SqlCopyWireProbe.OpenAsync(harness, tcp, timeout.Token);
        var session = (SqlDatabaseSession)harness.Server.Sessions.ShouldHaveSingleItem().DatabaseSession!;

        await probe.SendAsync((ProtocolMessageType)SqlProtocolMessageType.CopyTo, new ProtocolCopyToMessage(Copy).Encode(), timeout.Token);
        (await probe.ReadAsync(timeout.Token)).Type.ShouldBe((ProtocolMessageType)SqlProtocolMessageType.CopyStart);
        (await probe.ReadAsync(timeout.Token)).Type.ShouldBe((ProtocolMessageType)SqlProtocolMessageType.CopyData);
        AssertHeld(session);
        await probe.CloseOutputAsync();

        while (harness.Server.Sessions.Count != 0) { await Task.Delay(1, timeout.Token); }
        AssertReleased(session);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Windowed table and query exports preserve text and CSV bytes")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CopyToAsync_FastClient_ShouldMatchEmbeddedBytes(bool tcp)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        await using var harness = await StartAsync(tcp, 4194304, token);
        await using var connection = await harness.Client.ConnectAsync(token);
        harness.Engine.TryGetDatabase("app", out var database).ShouldBeTrue();
        await using var embedded = await database!.CreateSessionAsync(cancellationToken: token);
        foreach (string source in new[] { "payload(id, note)", "(SELECT id, note FROM payload)" })
        {
            foreach (string format in new[] { "", " (FORMAT csv)", " (FORMAT text, HEADER, DELIMITER '|')",
                " (FORMAT csv, HEADER, DELIMITER '|', QUOTE '~', ESCAPE '!', FORCE_QUOTE *)" })
            {
                string sql = $"COPY {source} TO STDOUT{format}";
                using var expected = new MemoryStream();
                using var actual = new MemoryStream();
                (await embedded.CopyToAsync(sql, expected, token)).ShouldBe(RowCount);
                (await connection.CopyToAsync(sql, actual, token)).ShouldBe(RowCount);
                actual.Length.ShouldBeGreaterThan(16L * 16384);
                actual.GetBuffer().AsSpan(0, (int)actual.Length)
                    .SequenceEqual(expected.GetBuffer().AsSpan(0, (int)expected.Length)).ShouldBeTrue(sql);
            }
        }
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - A full COPY window expires with its spool and session released")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CopyToAsync_StalledWindow_ShouldExpireAndReleaseOwners(bool tcp)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = timeout.Token;
        await using var harness = await StartAsync(tcp, 4194304, token);
        await using var probe = await SqlCopyWireProbe.OpenAsync(harness, tcp, token);
        var pump = (SqlDatabaseServerSession)harness.Server.Sessions.ShouldHaveSingleItem();
        var session = pump.DatabaseSession!;
        var clock = new SqlCopyClock();
        pump.CopyTimeProvider = clock;

        var writer = new SqlCopyTestWriter(pump);
        // Stop reading as well as withholding credit. The transport can buffer a window.
        await probe.SendAsync((ProtocolMessageType)SqlProtocolMessageType.CopyTo, new ProtocolCopyToMessage(Copy).Encode(), token);
        await clock.WaitForWindowAsync(token);
        AssertHeld(session);
        writer.FramesWritten.ShouldBe(8);
        writer.BytesWritten.ShouldBe(8L * 16384);
        clock.Advance(TimeSpan.FromSeconds(30));

        (await probe.ReadAsync(token)).Type.ShouldBe((ProtocolMessageType)SqlProtocolMessageType.CopyStart);
        for (int i = 0; i < 8; i++)
        {
            var data = await probe.ReadAsync(token);
            data.Type.ShouldBe((ProtocolMessageType)SqlProtocolMessageType.CopyData);
            data.Payload.Length.ShouldBe(16384);
        }
        var diagnostics = await probe.ReadAsync(token);
        diagnostics.Type.ShouldBe(ProtocolMessageType.Diagnostics);
        ProtocolDiagnosticsMessage.Decode(diagnostics.Payload.Span).Entries.ShouldHaveSingleItem().Code.ShouldBe("CS07001");
        var terminal = await probe.ReadAsync(token);
        terminal.Type.ShouldBe(ProtocolMessageType.Error);
        var error = ProtocolErrorMessage.Decode(terminal.Payload.Span);
        error.Code.ShouldBe(ProtocolErrorCode.ProtocolViolation);
        error.Message.ShouldNotContain("CS07001");
        AssertReleased(session);
        await probe.CloseOutputAsync();
        await pump.Completion.WaitAsync(token);
        harness.Server.Sessions.ShouldBeEmpty();
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - COPY credit just before each deadline keeps the export alive")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CopyToAsync_ProgressBeforeDeadline_ShouldRestartOnlyTheNextWait(bool tcp)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = timeout.Token;
        await using var harness = await StartAsync(tcp, 4194304, token);
        await using var probe = await SqlCopyWireProbe.OpenAsync(harness, tcp, token);
        var pump = (SqlDatabaseServerSession)harness.Server.Sessions.ShouldHaveSingleItem();
        var session = pump.DatabaseSession!;
        var clock = new SqlCopyClock();
        pump.CopyTimeProvider = clock;

        await probe.SendAsync((ProtocolMessageType)SqlProtocolMessageType.CopyTo, new ProtocolCopyToMessage(Copy).Encode(), token);
        (await probe.ReadAsync(token)).Type.ShouldBe((ProtocolMessageType)SqlProtocolMessageType.CopyStart);
        long frames = 0, bytes = 0;
        while (true)
        {
            var frame = await probe.ReadAsync(token);
            if (frame.Type == (ProtocolMessageType)SqlProtocolMessageType.CopyComplete)
            {
                ProtocolCopyCompleteMessage.Decode(frame.Payload.Span).ShouldBe(new ProtocolCopyCompleteMessage(RowCount, bytes));
                break;
            }
            frame.Type.ShouldBe((ProtocolMessageType)SqlProtocolMessageType.CopyData);
            bytes += frame.Payload.Length;
            if (++frames % 8 != 0) { continue; }
            await clock.WaitForWindowAsync(token);
            clock.Advance(TimeSpan.FromMilliseconds(29999));
            // The spool reader can release its workspace at EOF before the encoder
            // flushes its final partial buffer. Admission still spans that last wait.
            if (frames == 8) { AssertHeld(session); }
            Operating(session).ShouldBeTrue();
            await probe.SendAsync((ProtocolMessageType)SqlProtocolMessageType.CopyAcknowledged,
                new ProtocolCopyAcknowledgedMessage(frames).Encode(), token);
        }

        frames.ShouldBe(33);
        AssertReleased(session);
        (await probe.ReadAsync(token)).Type.ShouldBe(ProtocolMessageType.Ready);
        await probe.SendAsync(ProtocolMessageType.Ping, ReadOnlyMemory<byte>.Empty, token);
        (await probe.ReadAsync(token)).Type.ShouldBe(ProtocolMessageType.Pong);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Cancel and disconnect release COPY owners at every window boundary")]
    [InlineData(false, false, 0)] [InlineData(true, false, 0)]
    [InlineData(false, true, 0)] [InlineData(true, true, 0)]
    [InlineData(false, false, 3)] [InlineData(true, false, 3)]
    [InlineData(false, true, 3)] [InlineData(true, true, 3)]
    [InlineData(false, false, 8)] [InlineData(true, false, 8)]
    [InlineData(false, true, 8)] [InlineData(true, true, 8)]
    [InlineData(false, false, -1)] [InlineData(true, false, -1)]
    [InlineData(false, true, -1)] [InlineData(true, true, -1)]
    public async Task CopyToAsync_InterruptedWindow_ShouldReleaseOwners(bool tcp, bool disconnect, int pauseAfter)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
        var token = timeout.Token;
        await using var harness = await StartAsync(tcp, 4194304, token);
        await using var connection = await harness.Client.ConnectAsync(token);
        var pump = (SqlDatabaseServerSession)harness.Server.Sessions.ShouldHaveSingleItem();
        var session = pump.DatabaseSession!;
        var clock = new SqlCopyClock();
        pump.CopyTimeProvider = clock;
        // Pause on the opening flush, a partial window, or the last flush of a
        // full window. With no flush paused (-1), let COPY start its credit read.
        Task paused = pauseAfter < 0 ? clock.WaitForWindowAsync(token) : new SqlCopyTestWriter(pump, pauseAfter).Paused;
        using var destination = new SqlCopyWireGate();
        var copying = connection.CopyToAsync(Copy, destination, cancellation.Token).AsTask();
        try
        {
            await paused.WaitAsync(token);
            AssertHeld(session);
            if (disconnect) { await connection.AbortAsync(); }
            else { cancellation.Cancel(); }
        }
        finally { destination.Release.TrySetResult(); }

        if (disconnect) { await Should.ThrowAsync<Exception>(async () => await copying); }
        else { await Should.ThrowAsync<OperationCanceledException>(async () => await copying); }
        await pump.Completion.WaitAsync(token);
        harness.Server.Sessions.ShouldBeEmpty();
        AssertReleased(session);
    }

    private async Task<SqlClientTestHarness> StartAsync(bool tcp, long quota, CancellationToken token)
    {
        var builder = SqlDatabaseEngine.CreateBuilder("query-export");
        builder.Options.TempDirectory = _directory;
        builder.Options.StatementMemoryBudget = Budget;
        builder.Options.StatementTempSpaceQuota = quota;
        var domain = SqlType.CreateDomain("export_marker", SqlType.Integer);
        int castCount = 0;
        builder.Types.Add(domain).AddCast(SqlCast.Create<int, string>(domain, SqlType.Text,
            _ => ++castCount == RowCount ? "\ud800" : "ok", SqlCastContext.Assignment));
        var engine = builder.Build();
        TestObjects.SqlExecutionBudget.UseDefaultParseLimit(engine);
        var harness = await SqlClientTestHarness.StartAsync(tcp: tcp, engine: engine);
        try
        {
            harness.Engine.TryGetDatabase("app", out var database).ShouldBeTrue();
            await using var seed = await database!.CreateSessionAsync(cancellationToken: token);
            await seed.ExecuteAsync("CREATE TABLE payload(id INT PRIMARY KEY, note TEXT, marker export_marker)", cancellationToken: token);
            string value = new('x', 1024);
            for (int start = 0; start < RowCount; start += 16)
            {
                await seed.ExecuteAsync("INSERT INTO payload VALUES " + string.Join(',', Enumerable.Range(start, 16)
                    .Select(i => $"({i},'{value}',{i})")), cancellationToken: token);
            }
            return harness;
        }
        catch { await harness.DisposeAsync(); throw; }
    }

    private static void AssertHeld(SqlDatabaseSession session)
    {
        var space = session.Database.Engine.TempSpace!;
        Directory.GetFiles(space.DirectoryPath, "*.ctmp").ShouldNotBeEmpty();
        TempBytes(space).ShouldBeGreaterThan(0);
        session.Database.Coordinator.GetOpenContexts().ShouldHaveSingleItem();
        var metrics = session.LastStatementMetrics.ShouldNotBeNull();
        metrics.PlainSelectMemoryBytes.ShouldBeInRange(1L, (long)Budget);
        metrics.PeakHashMemoryBytes.ShouldBeInRange(metrics.HashMemoryBytes, (long)Budget);
        Operating(session).ShouldBeTrue();
    }

    private static void AssertReleased(SqlDatabaseSession session)
    {
        var space = session.Database.Engine.TempSpace!;
        Directory.GetFiles(space.DirectoryPath, "*.ctmp").ShouldBeEmpty();
        TempBytes(space).ShouldBe(0);
        var metrics = session.LastStatementMetrics.ShouldNotBeNull();
        metrics.HashMemoryBytes.ShouldBe(0);
        metrics.PlainSelectMemoryBytes.ShouldBe(0);
        session.Database.Coordinator.GetOpenContexts().ShouldBeEmpty();
        Operating(session).ShouldBeFalse();
    }

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_bytes")]
    private static extern ref long TempBytes(StorageTempSpace space);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_operating")]
    private static extern ref bool Operating(DatabaseSession session);
}
