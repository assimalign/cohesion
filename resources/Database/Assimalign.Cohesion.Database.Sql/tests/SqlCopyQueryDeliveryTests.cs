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
        AssertReleased(session);
        await probe.SendAsync((ProtocolMessageType)SqlProtocolMessageType.CopyTo, new ProtocolCopyToMessage("COPY (SELECT 42 AS answer) TO STDOUT").Encode(), token);
        (await probe.ReadAsync(token)).Type.ShouldBe((ProtocolMessageType)SqlProtocolMessageType.CopyStart);
        var data = await probe.ReadAsync(token);
        data.Type.ShouldBe((ProtocolMessageType)SqlProtocolMessageType.CopyData);
        data.Payload.ToArray().ShouldBe("42\n"u8.ToArray());
        await probe.SendAsync((ProtocolMessageType)SqlProtocolMessageType.CopyAcknowledged, ReadOnlyMemory<byte>.Empty, token);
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
        var harness = await SqlClientTestHarness.StartAsync(tcp: tcp, engine: builder.Build());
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
