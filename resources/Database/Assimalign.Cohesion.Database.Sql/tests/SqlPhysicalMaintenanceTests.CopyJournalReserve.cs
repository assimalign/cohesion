using System;
using System.Collections.Generic;
using System.Diagnostics.Tracing;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Sql.Tests.TestObjects;
using Assimalign.Cohesion.Database.Storage.Units;
using Assimalign.Cohesion.Database.Transactions;
using Assimalign.Cohesion.Database.Types;
using Assimalign.Cohesion.Testing;

namespace Assimalign.Cohesion.Database.Sql.Tests;

public sealed partial class SqlPhysicalMaintenanceTests
{
    [Fact(DisplayName = "Cohesion Test [Sql] - Copy checkpoint: hundreds of buffered Begin frames count exact journal growth (#1778)")]
    public async Task ExecuteAsync_CheckpointFixBracketDeltas_ShouldEqualJournalGrowth()
    {
        // Arrange: exercise the ordinary index builder with an inspectable context.
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var builder = Builder(new());
        builder.Options.CheckpointJournalSize = 0;
        builder.Options.CheckpointInterval = TimeSpan.FromDays(1);
        await using var engine = await builder.BuildAsync(guard.Token);
        var database = await engine.CreateDatabaseAsync("typed", guard.Token);
        await ExecuteOwnedDdlAsync(database, guard.Token, "CREATE TABLE items (Value INT NOT NULL)");
        SeedRaw(database, [1], 32768);
        database.Coordinator.Checkpoint(guard.Token);
        await WithPausedMaintenanceAsync(engine, guard.Token, async () =>
        {
            var transaction = await database.Coordinator.BeginAsync(IsolationLevel.ReadCommitted, guard.Token);
            // Enroll the logical writer before measuring physical copy brackets.
            // Its lazy Begin is emitted by EnterWriter outside the first bracket.
            await database.Coordinator.ApplyStatementAsync(transaction, _ => new ValueTask<bool>(true), durable: true, cancellationToken: guard.Token);
            var statement = new SqlStatementContext(transaction, database.Coordinator, provisioningSchema: "typed",
                provisioningProgress: (_, _) => { }, checkpointCopy: true);
            var executor = new SqlPlanExecutor(database.DataStorage, database.Catalog, database.IndexManager, database.Definitions);
            long start = -1;
            // The owner reservation precedes the measured copy brackets.
            SqlPlanExecutor.IndexBuildBoundary = (stage, _, length) =>
            {
                if (stage == "owner-reserved") { start = length; }
            };
            var samples = new List<(long Counter, long Growth)>();
            int observed = 0;
            SqlPlanExecutor.RewriteStage = (stage, length) =>
            {
                if (stage == "CopyCommitted") { samples.Add((statement.AddCopyJournalBytes(0), length - start)); }
                if (stage == "CopyCheckpointObserved") { observed++; }
            };
            try
            {
                // Act
                var plan = new SqlPlanner(database.Catalog, null).Plan(SqlQueryRequest.FromSql("CREATE INDEX ix ON items(Value)").Statement.SqlExpression);
                await executor.ExecuteAsync(plan, statement, guard.Token);

                // Assert: root plus 512 row brackets; every delta includes Begin exactly once.
                samples.Count.ShouldBe(513);
                _output.WriteLine($"Exact deltas: brackets={samples.Count}; counter={samples[^1].Counter}; growth={samples[^1].Growth}; observed={observed}");
                samples.Count(sample => sample.Counter != sample.Growth).ShouldBe(0);
            }
            finally
            {
                SqlPlanExecutor.IndexBuildBoundary = null;
                SqlPlanExecutor.RewriteStage = null;
                await database.Coordinator.RollbackAsync(transaction, CancellationToken.None);
            }
        });
    }
}
