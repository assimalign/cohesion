using System;
using System.Diagnostics.Tracing;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Sql.Catalog;
using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Sql.Tests.TestObjects;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Storage.Tests.TestObjects;
using Assimalign.Cohesion.Database.Transactions;
using Recorder = Assimalign.Cohesion.Testing.EventSourceRecorder;

namespace Assimalign.Cohesion.Database.Sql.Tests;

/// <summary>
/// Exercises the engine's checkpoint worker before startup provisioning returns.
/// </summary>
[Collection(nameof(SqlDatabaseEventSourceCollection))]
public sealed class SqlScriptAdmissionTests
{
    private const string script = "INSERT INTO items VALUES (1)";

    /// <summary>
    /// Resume the corresponding durable script prefix and park the next write until the
    /// engine's own checkpoint worker completes or exhausts its failure window.
    /// </summary>
    /// <param name="step">The write at which the build must wait.</param>
    /// <param name="fail">Whether every checkpoint attempt fails.</param>
    /// <returns>The asynchronous test.</returns>
    [Theory(DisplayName = "Cohesion Test [Database.Sql] - Startup script waits for its checkpoint worker at each write")]
    [InlineData("checksum", false)]
    [InlineData("insert", false)]
    [InlineData("data-receipt", false)]
    [InlineData("catalog-progress", false)]
    [InlineData("script-state", false)]
    [InlineData("checksum", true)]
    public async Task BuildAsync_ScriptWritePaused_ShouldResumeOnceOrReportOfflineAsync(string step, bool fail)
    {
        // Arrange
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = guard.Token;
        var strategy = await SeedAsync(step, token);
        var builder = Declare(strategy);
        builder.Options.WorkerFailureWindow = TimeSpan.FromMilliseconds(1);
        builder.Options.WorkerFailureMinimumPasses = 2;
        using var provision = new ManualResetEventSlim();
        using var checkpoint = new ManualResetEventSlim();
        var composing = new TaskCompletionSource<SqlDatabaseEngine>(TaskCreationOptions.RunContinuationsAsynchronously);
        builder.AddWorker(engine =>
        {
            // Built-in workers are running. Open and arm the database before the
            // builder starts provisioning its declarations.
            composing.SetResult(engine);
            provision.Wait(token);
            return new RecordingWorker(engine);
        });
        using var events = new Recorder(EventSource.GetSources().Single(source =>
            source.Name == "Assimalign.Cohesion.Database.Transactions"), EventLevel.Verbose);
        var starting = DedicatedTestTask.Run(async () => await builder.BuildAsync(token), token);
        var engine = await composing.Task.WaitAsync(token);
        var database = await engine.OpenDatabaseAsync("db", token);
        var worker = engine.Workers.OfType<SqlCheckpointWorker>().Single();
        int attempts = 0;
        worker.BeforeCheckpoint = _ =>
        {
            Interlocked.Increment(ref attempts);
            checkpoint.Wait(token);
            if (fail) { throw new IOException("Checkpoint unavailable"); }
        };
        bool data = step is "insert" or "data-receipt";
        var storage = data ? database.DataStorage : SqlTestCatalog.Storage(database);
        var gate = TransactionCheckpointInterlock.ForStorage(storage);
        // The raw bracket prevents an inline checkpoint when INSERT crosses the threshold.
        using var blocker = storage.BeginTransaction("HoldScriptCheckpoint");
        gate.JournalSizeLimit = step == "data-receipt" ? 2 * (storage.JournalBytesSinceCheckpoint + 1) : 2;
        try
        {
            gate.ObserveAdmissionPause().ShouldBe(step != "data-receipt");

            // Act
            provision.Set();
            while (!starting.IsCompleted && (!events.Events.Any(IsWait) || Volatile.Read(ref attempts) == 0))
            { await Task.Delay(1, token); }
            if (starting.IsCompleted) { await starting; }
            starting.IsCompleted.ShouldBeFalse();
            gate.IsAdmissionPaused.ShouldBeTrue();
            events.Events.Single(IsWait).Payload![1].ShouldBe(data ? "Statement" : "SqlCatalog");
            database.Catalog.ScriptState.ShouldBeNull();
            if (step == "checksum") { database.Catalog.Scripts.ShouldBeEmpty(); }
            else { database.Catalog.Scripts.ShouldHaveSingleItem().CompletedStatements.ShouldBe(step == "script-state" ? 1 : 0); }
            if (data)
            {
                // The physical INSERT precedes the data receipt in one logical transaction.
                using var rows = database.DataStorage.GetUnitIterator(database.Catalog.Tables.ShouldHaveSingleItem().ObjectId);
                rows.MoveNext().ShouldBe(step == "data-receipt");
            }
        }
        finally
        {
            // Keep this pause pending until checkpoint and avoid a new one on the next write.
            gate.JournalSizeLimit = long.MaxValue;
            blocker.Dispose();
            checkpoint.Set();
            provision.Set();
        }

        // Assert
        if (fail)
        {
            var failure = await Should.ThrowAsync<StorageOfflineException>(() => starting.WaitAsync(token));
            failure.Cause.ShouldBe(StorageOfflineCause.CheckpointFailures);
            Volatile.Read(ref attempts).ShouldBeGreaterThanOrEqualTo(2);
            return;
        }
        await using (var built = await starting.WaitAsync(token))
        {
            gate.IsAdmissionPaused.ShouldBeFalse();
            events.Events.Count(IsWait).ShouldBe(1);
            events.Events.ShouldContain(item => item.EventId == 24 && Equals(item.Payload![0], storage.Name.ToString())
                && Equals(item.Payload[1], "CheckpointCompleted"));
            await CheckResultAsync(database, token);
        }

        using var applied = new Recorder(SqlDatabaseEventSource.Log, EventLevel.Informational);
        await using var restarted = await Declare(strategy.CaptureDurableImages()).BuildAsync(token);
        await CheckResultAsync(await restarted.OpenDatabaseAsync("db", token), token);
        applied.Events.ShouldNotContain(item => item.EventId == 14);

        bool IsWait(EventWrittenEventArgs item) => item.EventId == 25 && Equals(item.Payload![0], storage.Name.ToString());
    }

    private static SqlDatabaseEngineBuilder Declare(CrashCaptureSqlStorageStrategy storage)
    {
        var builder = SqlDatabaseEngine.CreateBuilder("script-admission");
        builder.Options.StorageStrategy = storage;
        builder.Options.Durability = storage.Durability;
        builder.Options.CheckpointInterval = TimeSpan.FromHours(1);
        builder.Options.CheckpointJournalSize = 0;
        return builder.AddDatabase("db", database => database.Script("populate", script));
    }

    private static async Task<CrashCaptureSqlStorageStrategy> SeedAsync(string step, CancellationToken token)
    {
        var strategy = new CrashCaptureSqlStorageStrategy();
        await using (var engine = SqlDatabaseEngine.Create("script-prefix", new() { StorageStrategy = strategy, Durability = strategy.Durability }))
        {
            var database = await engine.CreateDatabaseAsync("db", token);
            await using var session = database.CreateSchemaSession("db", token);
            (await session.ExecuteAsync("CREATE TABLE items(v INT)", cancellationToken: token)).Diagnostics.ShouldBeEmpty();
            if (step != "checksum")
            {
                var declared = new SqlDeclaredScript("populate", script, engine.ParserOptions);
                var prefix = await database.Catalog.BeginScriptAsync(declared.Name, declared.ContentHash, 1, token);
                if (step is "catalog-progress" or "script-state")
                {
                    var receipt = new SqlCatalogScriptPublication(prefix.Name, prefix.ContentHash, 1, prefix, prefix.Generation, string.Empty);
                    (await session.ExecuteScriptAsync(declared.Statements.Single(), receipt, token)).Diagnostics.ShouldBeEmpty();
                    if (step == "script-state") { await database.Catalog.CompleteScriptStatementAsync(receipt, token); }
                }
            }
        }
        return strategy.CaptureDurableImages();
    }

    private static async Task CheckResultAsync(SqlDatabase database, CancellationToken token)
    {
        var scriptReceipt = database.Catalog.Scripts.ShouldHaveSingleItem();
        scriptReceipt.CompletedStatements.ShouldBe(1);
        database.Catalog.ScriptState.ShouldNotBeNull().Generation.ShouldBe(database.Catalog.DdlGeneration);
        (await SqlScriptDataReceipt.ReadAsync(database, token)).ShouldHaveSingleItem()
            .ShouldBe((scriptReceipt.Name, scriptReceipt.ContentHash, 1));
        await using var session = await database.CreateSessionAsync(token);
        await JournalAdmissionPauseTests.ReadRowsAsync(session, "SELECT v FROM items", 1, token);
    }
}
