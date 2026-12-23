using System;
using System.Collections.Generic;
using System.Diagnostics.Tracing;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Connections;
using Assimalign.Cohesion.Connections.InMemory;
using Assimalign.Cohesion.Connections.Tcp;
using Assimalign.Cohesion.Database.Sql.Catalog;
using Assimalign.Cohesion.Database.Sql.Client;
using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Sql.Tests.TestObjects;
using Assimalign.Cohesion.Database.Transactions;
using Assimalign.Cohesion.Testing;

namespace Assimalign.Cohesion.Database.Sql.Tests;

public sealed partial class SqlPhysicalMaintenanceTests
{
    [Fact(DisplayName = "Cohesion Test [Sql] - Ordinary index build decodes each source row once (#1808)")]
    public async Task ExecuteAsync_OrdinaryIndexBuild_ShouldScanHeapOnce()
    {
        // Arrange.
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        await using var engine = SqlDatabaseEngine.Create("one-index-scan", new());
        var database = await engine.CreateDatabaseAsync("test", guard.Token);
        await using var session = await database.CreateSessionAsync(guard.Token);
        await session.ExecuteAsync("CREATE TABLE items(id INT)", cancellationToken: guard.Token);
        for (int row = 0; row < 257; row++)
        { await session.ExecuteAsync($"INSERT INTO items VALUES({row})", cancellationToken: guard.Token); }
        int decoded = 0;
        SqlPlanExecutor.RowDecoded = _ => decoded++;

        // Act.
        try { await session.ExecuteAsync("CREATE INDEX ix ON items(id)", cancellationToken: guard.Token); }
        finally { SqlPlanExecutor.RowDecoded = null; }

        // Assert.
        decoded.ShouldBe(257);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - InMemory catalog DROP keeps the name on rollback and releases it before reclamation")]
    public async Task PruneAsync_CatalogOnlyDrop_ShouldSkipRetiringOwner()
        => await VerifyCatalogDropAsync(tcp: false);

    [Fact(DisplayName = "Cohesion Test [Sql] - TCP catalog DROP keeps the name on rollback and releases it before reclamation")]
    public Task DropIndexAsync_CatalogOnlyDrop_ShouldAllowTcpRecreation()
        => VerifyCatalogDropAsync(tcp: true);

    private static async Task VerifyCatalogDropAsync(bool tcp, CancellationToken cancellationToken = default)
    {
        // Arrange.
        using var guard = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        guard.CancelAfter(TimeSpan.FromSeconds(90));
        await using var engine = SqlDatabaseEngine.Create("catalog-drop-prune", new() { MaintenanceInterval = TimeSpan.FromHours(1) });
        var database = await engine.CreateDatabaseAsync("typed", guard.Token);
        await using IDuplexConnectionListener listener = tcp
            ? TcpConnectionListener.Create(options => options.EndPoint = new IPEndPoint(IPAddress.Loopback, 0))
            : new InMemoryConnectionListener();
        await using var server = SqlDatabaseServer.Create(engine, new() { Listener = listener });
        await server.StartAsync(guard.Token);
        await using var client = SqlClient.Create(new()
        {
            Settings = new() { Database = "typed", Principal = "indexes", EndPoint = listener.EndPoint },
            ConnectionFactory = tcp ? new TcpConnectionFactory() : ((InMemoryConnectionListener)listener).CreateFactory(),
        });
        await using var connection = await client.ConnectAsync(guard.Token);
        await WithPausedMaintenanceAsync(engine, guard.Token, async () =>
        {
            await using var writer = await database.CreateSessionAsync(guard.Token);
            await writer.ExecuteAsync("CREATE TABLE items(v VARCHAR(400))", cancellationToken: guard.Token);
            SeedRaw(database, [new string('x', 300)], 2047);
            await connection.ExecuteAsync("INSERT INTO items VALUES ('needle')", cancellationToken: guard.Token);
            const string create = "CREATE INDEX lost ON items(v)";
            await connection.ExecuteAsync(create, cancellationToken: guard.Token);

            // The catalog checks the script target after staging the deletions and retirement
            // in its storage transaction. A mismatched receipt rolls that transaction back.
            var catalog = database.Catalog;
            ulong table = Table(database).ObjectId;
            var original = catalog.GetIndexRegistrations().ShouldHaveSingleItem();
            var wrongTarget = new SqlCatalogScriptPublication("drop", new string('A', 64), 1, null,
                catalog.DdlGeneration, "I:\"dbo\".\"items\".\"other\"");
            var refusal = await Should.ThrowAsync<SqlCatalogException>(async () =>
                await catalog.DropIndexAsync(table, "lost", [], wrongTarget, guard.Token));
            refusal.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS03201");
            catalog.GetPendingTableReclamations().ShouldBeEmpty();
            catalog.GetIndexRegistrations().ShouldHaveSingleItem().ShouldBe(original);
            var restored = database.IndexManager.ExportRegistrations().ShouldHaveSingleItem();
            restored.ShouldBe(original);
            ulong owner = database.IndexManager.PageOwner(restored);
            int before = database.DataStorage.GetOwnerIndexPageCount(owner);
            before.ShouldBeGreaterThan(64);
            const string query = "SELECT v FROM items WHERE v='needle'";
            var plan = await connection.QueryAsync("EXPLAIN ANALYZE " + query, cancellationToken: guard.Token);
            plan.ShouldContain(row => Equals(row[4], "lost") && (Equals(row[2], "IndexSeek") || Equals(row[2], "IndexOnlyScan")));
            (await connection.QueryAsync(query, cancellationToken: guard.Token)).ShouldHaveSingleItem()[0].ShouldBe("needle");

            // DROP is a server-side catalog call. Recreate on the same open connection
            // while the entire old tree is still waiting for its first retirement batch.
            await writer.ExecuteAsync("CREATE INDEX kept ON items(v)", cancellationToken: guard.Token);
            await catalog.DropIndexAsync(table, "LOST", [], guard.Token);
            catalog.GetPendingTableReclamations().ShouldHaveSingleItem().ShouldBe(owner);
            await connection.ExecuteAsync(create, cancellationToken: guard.Token);
            catalog.GetIndexRegistrations().Single(item => item.Definition.Name == "lost").RootPageId.ShouldNotBe(original.RootPageId);
            database.TableReclamation.RunBatch(guard.Token);
            database.DataStorage.GetOwnerIndexPageCount(owner).ShouldBe(before - SqlTableReclamation.BatchSize);
            using (var lease = TransactionCheckpointInterlock.ForStorage(database.DataStorage).Enter("PruneAfterCatalogDrop", cancellationToken: guard.Token))
            {
                await database.IndexManager.PruneAsync(database.Coordinator.PruneBound, guard.Token);
                await database.IndexManager.PruneAsync(database.Coordinator.PruneBound, guard.Token);
            }

            // Assert.
            database.IsOffline.ShouldBeFalse();
            (await connection.QueryAsync(query, cancellationToken: guard.Token)).ShouldHaveSingleItem()[0].ShouldBe("needle");
            (await RowsAsync(writer, "SELECT COUNT(*) FROM items", guard.Token)).Single()[0].ShouldBe(2048L);
        });
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - An index owner yields to a due or pending checkpoint (#1808)")]
    [InlineData(false)] [InlineData(true)]
    public async Task RunBatch_IndexOwnerCheckpoint_ShouldYieldThenReclaim(bool pending)
    {
        // Arrange.
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        await using var engine = SqlDatabaseEngine.Create("index-yield", new()
        { CheckpointJournalSize = 0, MaintenanceInterval = TimeSpan.FromHours(1), CheckpointInterval = TimeSpan.FromHours(1) });
        var database = await engine.CreateDatabaseAsync("typed", guard.Token);
        await WithPausedMaintenanceAsync(engine, guard.Token, async () =>
        {
            await using var writer = await database.CreateSessionAsync(guard.Token);
            await writer.ExecuteAsync("CREATE TABLE items(v INT)", cancellationToken: guard.Token);
            SeedRaw(database, [1], 130);
            await writer.ExecuteAsync("CREATE INDEX ix ON items(v)", cancellationToken: guard.Token);
            ulong owner = database.IndexManager.PageOwner(database.IndexManager.ExportRegistrations().Single());
            await writer.ExecuteAsync("DROP INDEX ix ON items", cancellationToken: guard.Token);
            var pages = database.DataStorage.GetOwnerIndexPages(owner).ToArray();
            using var events = new EventSourceRecorder(SqlDatabaseEventSource.Log, EventLevel.Verbose);
            using (var holder = database.DataStorage.BeginTransaction("HoldIndexCheckpoint"))
            {
                database.DataStorage.CheckpointJournalSize = pending ? 0 : 1;
                if (pending) { engine.CheckpointNeededSignal.Set(); }

                // Act.
                database.TableReclamation.RunBatch(guard.Token);

                // Assert.
                database.DataStorage.GetOwnerIndexPages(owner).ShouldBe(pages);
                events.Events.ShouldContain(item => item.EventId == 19 && Equals(item.Payload![2], owner));
            }
            engine.CheckpointNeededSignal.Reset(); database.DataStorage.CheckpointJournalSize = 0;
            database.Coordinator.Checkpoint(guard.Token);
            await ReclamationWait.DrainReclamationAsync(database, guard.Token);
            database.DataStorage.GetOwnerIndexPages(owner).ShouldBeEmpty();
            database.Catalog.GetPendingTableReclamations().ShouldBeEmpty();
        });
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Every build checkpoint peak fits the trigger plus one measured chunk (#1808)")]
    public async Task ExecuteAsync_IndexChunks_ShouldBoundEveryCheckpointPeak()
    {
        // Arrange.
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        const long trigger = 64 * 1024;
        var strategy = new CrashCaptureSqlStorageStrategy();
        var builder = SqlDatabaseEngine.CreateBuilder("sql-journal-chunks");
        builder.Options.StorageStrategy = strategy; builder.Options.CheckpointJournalSize = trigger;
        builder.Options.MaintenanceInterval = TimeSpan.FromHours(1); builder.Options.CheckpointInterval = TimeSpan.FromHours(1);
        await using var engine = await builder.BuildAsync(guard.Token);
        var database = await engine.CreateDatabaseAsync("typed", guard.Token);
        await using var writer = await database.CreateSessionAsync(guard.Token);
        await writer.ExecuteAsync("CREATE TABLE items(v INT)", cancellationToken: guard.Token);
        SeedRaw(database, [1], 8192); database.Coordinator.Checkpoint(guard.Token);
        using var events = new EventSourceRecorder(EventSource.GetSources().Single(source => source.Name == "Assimalign.Cohesion.Database.Storage"), EventLevel.Informational);
        bool inChunk = false;
        long start = 0, committedLength = 0;
        var commits = new List<long>(); var deltas = new List<long>();
        // Most chunks only append. A size checkpoint may flush and truncate at gate
        // release, so also sample the journal during that flush before it shrinks.
        strategy.DataDurableChanged = () =>
        { if (inChunk) { committedLength = Math.Max(committedLength, database.DataStorage.JournalLength); } };
        SqlPlanExecutor.IndexBuildBoundary = (stage, _, length) =>
        {
            if (stage == "chunk-start") { start = length; committedLength = length; inChunk = true; }
            if (stage == "chunk-committed")
            {
                inChunk = false;
                committedLength = Math.Max(committedLength, length);
                commits.Add(committedLength);
                deltas.Add(committedLength - start);
            }
        };

        // Act.
        try { await writer.ExecuteAsync("CREATE INDEX ix ON items(v)", cancellationToken: guard.Token); }
        finally { SqlPlanExecutor.IndexBuildBoundary = null; strategy.DataDurableChanged = null; }
        database.Coordinator.Checkpoint(guard.Token);

        // Assert: all data-file checkpoint starts, including creator lifecycle records.
        // Catalog publication has its own file and journal.
        commits.Count.ShouldBe(128);
        var peaks = events.Events.Where(item => item.EventId == 5 && Equals(item.Payload![0], database.DataStorage.Name.ToString()))
            .Select(item => (long)item.Payload![2]!).ToArray();
        peaks.ShouldNotBeEmpty();
        foreach (long peak in peaks) { peak.ShouldBeLessThanOrEqualTo(trigger + deltas.Max()); }
        _output.WriteLine($"SQL chunks={commits.Count}; largest delta={deltas.Max()}; checkpoint peak={peaks.Max()}; commits={string.Join(',', commits)}");
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - CREATE INDEX waits between chunks with size checkpoints disabled (#1808)")]
    public async Task ExecuteAsync_IndexAdmissionPause_ShouldRetryOutsideGate()
    {
        // Arrange.
        using var guard = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        await using var engine = SqlDatabaseEngine.Create("index-admission", new()
        { CheckpointJournalSize = 0, JournalSizeLimit = 8 * 1024 * 1024, MaintenanceInterval = TimeSpan.FromHours(1) });
        var database = await engine.CreateDatabaseAsync("typed", guard.Token);
        await using var writer = await database.CreateSessionAsync(guard.Token);
        await writer.ExecuteAsync("CREATE TABLE items(v VARCHAR(1000))", cancellationToken: guard.Token);
        SeedRaw(database, [new string('x', 980)], 80000);
        database.Coordinator.Checkpoint(guard.Token);
        using var recorder = new EventSourceRecorder(EventSource.GetSources().Single(source => source.Name == "Assimalign.Cohesion.Database.Transactions"), EventLevel.Verbose);

        // Act.
        await writer.ExecuteAsync("CREATE INDEX ix ON items(v)", cancellationToken: guard.Token);

        // Assert.
        database.Catalog.GetIndexes(Table(database).ObjectId).ShouldHaveSingleItem().Name.ShouldBe("ix");
        (await RowsAsync(writer, "SELECT COUNT(*) FROM items", guard.Token)).Single()[0].ShouldBe(80000L);
        recorder.Events.ShouldContain(item => item.EventId == 23 && Equals(item.Payload![0], database.DataStorage.Name.ToString()));
        database.IsOffline.ShouldBeFalse();
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - A held checkpoint makes the next ordinary index chunk wait before entry (#1808)")]
    public async Task ExecuteAsync_HeldCheckpointBetweenChunks_ShouldRetryWithoutAbandoningOwner()
    {
        // Arrange: keep the pause open so the checkpoint worker cannot win the race.
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        await using var engine = SqlDatabaseEngine.Create("held-index-admission", new()
        { CheckpointJournalSize = 0, MaintenanceInterval = TimeSpan.FromHours(1), CheckpointInterval = TimeSpan.FromHours(1) });
        var database = await engine.CreateDatabaseAsync("typed", guard.Token);
        await using var writer = await database.CreateSessionAsync(guard.Token);
        await writer.ExecuteAsync("CREATE TABLE items(v INT)", cancellationToken: guard.Token);
        SeedRaw(database, [1], 130);
        database.Coordinator.Checkpoint(guard.Token);
        var gate = TransactionCheckpointInterlock.ForStorage(database.DataStorage);
        using var holder = database.DataStorage.BeginTransaction("HoldIndexChunkCheckpoint");
        using var events = new EventSourceRecorder(EventSource.GetSources().Single(source => source.Name == "Assimalign.Cohesion.Database.Transactions"), EventLevel.Verbose);
        int committed = 0;
        bool armed = false;
        SqlPlanExecutor.IndexBuildBoundary = (stage, _, _) =>
        {
            if (stage == "chunk-committed") { Interlocked.Increment(ref committed); }
            if (stage != "chunk-before-commit" || armed) { return; }
            armed = true;
            database.DataStorage.CheckpointJournalSize = 1;
            gate.JournalSizeLimit = 2;
            gate.ObserveAdmissionPause().ShouldBeTrue();
        };
        var building = Task.Run(async () => await writer.ExecuteAsync("CREATE INDEX ix ON items(v)", cancellationToken: guard.Token), guard.Token);
        try
        {
            // Act: observe the actual admission wait, rather than a duration.
            while (!events.Events.Any(item => item.EventId == 25 && Equals(item.Payload![0], database.DataStorage.Name.ToString())))
            {
                if (building.IsCompleted) { await building; }
                await Task.Delay(1, guard.Token);
            }
            building.IsCompleted.ShouldBeFalse();
            Volatile.Read(ref committed).ShouldBe(1);
            gate.IsAdmissionPaused.ShouldBeTrue();
            gate.JournalSizeLimit = long.MaxValue;
            holder.Rollback();
            database.DataStorage.CheckpointJournalSize = 0;
            database.Coordinator.Checkpoint(guard.Token);
            await building.WaitAsync(guard.Token);

            // Assert: the resumed chunk contributes each row once, and publication succeeds.
            committed.ShouldBe(3);
            var registration = database.Catalog.GetIndexRegistrations().ShouldHaveSingleItem();
            database.Catalog.GetPendingTableReclamations().ShouldBeEmpty();
            await ReclamationWait.ReadSurvivingTreeAsync(database, registration, 130, guard.Token);
            database.IsOffline.ShouldBeFalse();
        }
        finally
        {
            SqlPlanExecutor.IndexBuildBoundary = null;
            gate.JournalSizeLimit = 0; database.DataStorage.CheckpointJournalSize = 0; holder.Dispose();
            await building.WaitAsync(guard.Token);
        }
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - A cancelled multi-chunk build reclaims without reopening (#1808)")]
    public async Task ExecuteAsync_AbandonedBuild_ShouldReclaimCommittedChunksLive()
    {
        // Arrange.
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        await using var engine = SqlDatabaseEngine.Create("abandon-live", new() { MaintenanceInterval = TimeSpan.FromHours(1) });
        var database = await engine.CreateDatabaseAsync("typed", guard.Token);
        await using var writer = await database.CreateSessionAsync(guard.Token);
        await writer.ExecuteAsync("CREATE TABLE items(v INT)", cancellationToken: guard.Token);
        SeedRaw(database, [1], 256);
        using var buildCancellation = CancellationTokenSource.CreateLinkedTokenSource(guard.Token);
        ulong owner = 0; int chunks = 0;
        SqlPlanExecutor.IndexBuildBoundary = (stage, _, _) =>
        {
            if (stage != "chunk-committed") { return; }
            chunks++;
            if (chunks == 1)
            {
                // Exercise a full maintenance discovery while publication is pending.
                database.TableReclamation.Request();
                database.TableReclamation.RunBatch(guard.Token);
                database.TableReclamation.HasWork.ShouldBeFalse("prepared owners must not keep maintenance polling");
                return;
            }
            if (chunks != 2) { return; }
            owner = database.IndexManager.PageOwner(database.IndexManager.ExportRegistrations().Single());
            buildCancellation.Cancel();
        };

        // Act.
        try { await Should.ThrowAsync<OperationCanceledException>(async () => await writer.ExecuteAsync("CREATE INDEX ix ON items(v)", cancellationToken: buildCancellation.Token)); }
        finally { SqlPlanExecutor.IndexBuildBoundary = null; }
        await DrainRequestedReclamationAsync(database, [owner], guard.Token);

        // Assert.
        chunks.ShouldBe(2); owner.ShouldBeGreaterThan(0UL);
        database.DataStorage.GetOwnerIndexPages(owner).ShouldBeEmpty();
        SqlTableReclamationTests.AssertPageAccounting(database, owner);
        database.Catalog.GetIndexRegistrations().ShouldBeEmpty();
        database.Catalog.GetPendingTableReclamations().ShouldBeEmpty();
        (await RowsAsync(writer, "SELECT COUNT(*) FROM items", guard.Token)).Single()[0].ShouldBe(256L);
    }
}
