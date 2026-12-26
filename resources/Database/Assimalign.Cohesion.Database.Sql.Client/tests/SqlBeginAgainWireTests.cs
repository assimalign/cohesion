using System;
using System.Diagnostics.Tracing;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Database.Sql.Client.Tests;

[Collection(nameof(SqlClientEventSourceCollection))]
public sealed class SqlBeginAgainWireTests
{
    [Theory(DisplayName = "Cohesion Test [Sql.Client] - Begin again: Should send the rows and the count of the last run only")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task QueryAsync_ChangedMeanwhile_ShouldSendTheLastRunAsync(bool tcp)
    {
        // Arrange: another connection has changed one of the rows and not committed yet.
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var harness = await SqlClientTestHarness.StartAsync(tcp: tcp);
        await using var holder = await harness.Client.ConnectAsync(timeout.Token);
        await using var contender = await harness.Client.ConnectAsync(timeout.Token);
        await holder.ExecuteAsync("CREATE TABLE t (id INT PRIMARY KEY, v INT)", cancellationToken: timeout.Token);
        await holder.ExecuteAsync("INSERT INTO t VALUES (1, 10), (2, 20)", cancellationToken: timeout.Token);
        await holder.ExecuteAsync("BEGIN", cancellationToken: timeout.Token);
        await holder.ExecuteAsync("UPDATE t SET v = 200 WHERE id = 2", cancellationToken: timeout.Token);
        using var waits = new WaitListener();
        var pending = contender.QueryAsync("UPDATE t SET v = v + 1 RETURNING id, v", cancellationToken: timeout.Token).AsTask();
        await waits.Waited.Task.WaitAsync(timeout.Token);

        // Act
        await holder.ExecuteAsync("COMMIT", cancellationToken: timeout.Token);
        var rows = await pending;

        // Assert
        rows.Count.ShouldBe(2);
        foreach (var row in rows) { row[1].ShouldBe(row[0] is 1 ? 11 : 201); }
        (await contender.ExecuteAsync("UPDATE t SET v = 0", cancellationToken: timeout.Token)).ShouldBe(2);
    }

    private sealed class WaitListener : EventListener
    {
        public TaskCompletionSource Waited { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override void OnEventSourceCreated(EventSource eventSource)
        {
            if (eventSource.Name == "Assimalign.Cohesion.Database.Transactions")
            { EnableEvents(eventSource, EventLevel.Verbose, (EventKeywords)0x2); }
        }

        protected override void OnEventWritten(EventWrittenEventArgs eventData)
        {
            if (eventData.EventName == "LockWaitStart" && eventData.Payload is { Count: > 0 } payload && Equals(payload[0], "app"))
            { Waited.TrySetResult(); }
        }
    }
}
