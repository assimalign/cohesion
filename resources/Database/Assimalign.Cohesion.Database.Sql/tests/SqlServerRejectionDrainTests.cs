using System;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Protocol;
using Assimalign.Cohesion.Database.Sql.Protocol;

namespace Assimalign.Cohesion.Database.Sql.Tests;

[Collection(nameof(SqlDatabaseEventSourceCollection))]
public sealed class SqlServerRejectionDrainTests
{
    [Theory(DisplayName = "Cohesion Test [Database.Sql] - Capacity refusal bounds blocked terminal I/O and joins cleanup")]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(0)]
    [InlineData(-1)]
    public async Task RejectAsync_BlockedOutput_ShouldAbortAndJoinBeforeStop(int blockedFlush)
    {
        // Arrange: the first unauthenticated peer occupies the only session slot.
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var listener = new BlockingOutputListener(blockedFlush);
        await using var engine = SqlDatabaseEngine.Create("rejection-drain", new());
        await using var server = SqlDatabaseServer.Create(engine, new()
        {
            Listener = listener, MaxSessions = 1, ShutdownDrainTimeout = TimeSpan.FromMilliseconds(100),
        });
        await server.StartAsync(timeout.Token);
        await using var holder = await listener.Factory.ConnectAsync(listener.EndPoint, timeout.Token);
        await listener.Accepted.WaitAsync(timeout.Token);
        // Registry insertion follows AcceptCoreAsync's return; wait for actual admission.
        while (server.Sessions.Count != 1) { await Task.Delay(1, timeout.Token); }
        await using var peer = await listener.Factory.ConnectAsync(listener.EndPoint, timeout.Token);
        var rejected = await listener.SecondAccepted.WaitAsync(timeout.Token);

        try
        {
            // Act: no Startup is required for the admission refusal.
            await rejected.Blocked.WaitAsync(timeout.Token);
            await rejected.Aborted.WaitAsync(timeout.Token);
            await server.StopAsync(timeout.Token);

            // Assert: rejection owns no session, and shutdown joins its pending I/O/disposal.
            rejected.Aborts.ShouldBe(1);
            rejected.PendingOperations.ShouldBe(0);
            rejected.Disposals.ShouldBe(1);
            rejected.Completions.ShouldBe(blockedFlush == 0 ? 1 : 0);
            rejected.Flushes.ShouldBe(blockedFlush == 0 ? 2 : Math.Abs(blockedFlush));
            server.Sessions.ShouldBeEmpty();
        }
        finally
        {
            rejected.ReleaseOutput();
            rejected.Abort();
            await server.StopAsync(timeout.Token);
        }
    }

    [Fact(DisplayName = "Cohesion Test [Database.Sql] - A stop that may not wait ends a blocked capacity refusal at once (#2316)")]
    public async Task StopAsync_CanceledDuringARefusal_ShouldAbortTheRefusedConnection()
    {
        // Arrange: neither the refusal nor the stop may end through its own drain time.
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var listener = new BlockingOutputListener(1);
        await using var engine = SqlDatabaseEngine.Create("rejection-stop", new());
        await using var server = SqlDatabaseServer.Create(engine, new()
        {
            Listener = listener, MaxSessions = 1, ShutdownDrainTimeout = TimeSpan.FromHours(1),
        });
        await server.StartAsync(timeout.Token);
        await using var holder = await listener.Factory.ConnectAsync(listener.EndPoint, timeout.Token);
        while (server.Sessions.Count != 1) { await Task.Delay(1, timeout.Token); }
        await using var peer = await listener.Factory.ConnectAsync(listener.EndPoint, timeout.Token);
        var rejected = await listener.SecondAccepted.WaitAsync(timeout.Token);
        await rejected.Blocked.WaitAsync(timeout.Token);
        using var patience = new CancellationTokenSource();

        // Act
        var stop = server.StopAsync(patience.Token);
        patience.Cancel();

        // Assert
        try
        {
            await stop.WaitAsync(timeout.Token);
            rejected.Aborts.ShouldBe(1);
            rejected.Disposals.ShouldBe(1);
            rejected.PendingOperations.ShouldBe(0);
        }
        finally
        {
            rejected.Abort();
        }
    }
}
