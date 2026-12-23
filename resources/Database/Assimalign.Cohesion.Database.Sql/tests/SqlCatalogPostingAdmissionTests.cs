using System;
using System.Diagnostics.Tracing;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Storage.Tests.TestObjects;
using Assimalign.Cohesion.Database.Transactions;
using Recorder = Assimalign.Cohesion.Testing.EventSourceRecorder;

namespace Assimalign.Cohesion.Database.Sql.Tests;

/// <summary>
/// Exercises the posting builder's raw index brackets under checkpoint pressure.
/// </summary>
[Collection(nameof(SqlDatabaseEventSourceCollection))]
public sealed class SqlCatalogPostingAdmissionTests
{
    /// <summary>
    /// Checkpoint admission must precede both a posting batch and the final dictionary install.
    /// </summary>
    /// <param name="pauseAt">The index bracket that meets a pause.</param>
    /// <returns>The asynchronous test.</returns>
    [Theory(DisplayName = "Cohesion Test [Database.Sql] - A posting build waits before writing each batch and installing its dictionary")]
    [InlineData(1)]
    [InlineData(2)]
    public async Task ExecuteAsync_PostingBuildPaused_ShouldWaitBeforeWritingAsync(int pauseAt)
    {
        // Arrange
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = guard.Token;
        await using var engine = SqlDatabaseEngine.Create("posting-admission", new() { CheckpointJournalSize = 0 });
        var database = await engine.CreateDatabaseAsync("db", token);
        await using var session = await database.CreateSessionAsync(token);
        await session.ExecuteAsync("CREATE TABLE t(id INT,body TEXT)", cancellationToken: token);
        await session.ExecuteAsync("INSERT INTO t VALUES(1,'cat')", cancellationToken: token);
        var data = database.DataStorage;
        var gate = TransactionCheckpointInterlock.ForStorage(data);
        using var events = new Recorder(EventSource.GetSources().Single(source =>
            source.Name == "Assimalign.Cohesion.Database.Transactions"), EventLevel.Verbose);
        using var blocker = data.BeginTransaction("HoldPostingCheckpoint");
        int started = 0, batches = 0, installs = 0;
        SqlPlanExecutor.IndexBuildBoundary = (stage, _, _) =>
        {
            if (stage == "chunk-start" && ++started == pauseAt)
            {
                gate.JournalSizeLimit = 2;
                gate.ObserveAdmissionPause().ShouldBeTrue();
            }
            if (stage == "chunk-committed") { Interlocked.Increment(ref batches); }
            if (stage == "posting-installed") { Interlocked.Increment(ref installs); }
        };

        try
        {
            // Act
            var building = DedicatedTestTask.Run(async () =>
                await session.ExecuteAsync("CREATE INDEX words ON t USING FULLTEXT(body)", cancellationToken: token), token);
            while (!building.IsCompleted && !events.Events.Any(item => item.EventId == 25 &&
                Equals(item.Payload![0], data.Name.ToString()) && Equals(item.Payload[1], "SqlIndexBuild")))
            { await Task.Delay(1, token); }

            // Assert
            if (building.IsCompleted) { await building; }
            building.IsCompleted.ShouldBeFalse();
            Volatile.Read(ref batches).ShouldBe(pauseAt - 1);
            Volatile.Read(ref installs).ShouldBe(0);
            gate.JournalSizeLimit = long.MaxValue;
            blocker.Dispose();
            database.Coordinator.Checkpoint(token);
            (await building.WaitAsync(token)).Diagnostics.ShouldBeEmpty();
            started.ShouldBe(2);
            batches.ShouldBe(1);
            installs.ShouldBe(1);
        }
        finally
        {
            SqlPlanExecutor.IndexBuildBoundary = null;
            gate.JournalSizeLimit = 0;
        }
        await JournalAdmissionPauseTests.ReadRowsAsync(session,
            "SELECT id FROM t WHERE to_tsvector(body) @@ to_tsquery('cat')", 1, token);
        session.LastStatementMetrics!.AccessPath.ShouldBe("fulltext:words");
    }
}
