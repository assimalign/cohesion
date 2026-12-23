using System;
using System.Diagnostics.Tracing;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;
using Xunit.Abstractions;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Sql.Tests.TestObjects;
using Assimalign.Cohesion.Database.Storage.Tests.TestObjects;
using Assimalign.Cohesion.Database.Transactions;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Tests;

/// <summary>
/// Exercises checkpoint admission through a session and verifies the durable result.
/// </summary>
[Collection(nameof(SqlDatabaseEventSourceCollection))]
public sealed partial class SqlDdlAdmissionTests
{
    private readonly ITestOutputHelper _output;

    /// <summary>
    /// Records the diagnostic if a statement exits before its checkpoint.
    /// </summary>
    /// <param name="output">The current test's output.</param>
    public SqlDdlAdmissionTests(ITestOutputHelper output) => _output = output;

    /// <summary>
    /// A pause already in effect must be observed before taking even the first table grant.
    /// </summary>
    /// <param name="operation">The catalog mutation to verify after recovery.</param>
    /// <param name="sql">One self-committing statement.</param>
    /// <param name="setup">An optional prerequisite.</param>
    /// <returns>The asynchronous test.</returns>
    [Theory(DisplayName = "Cohesion Test [Database.Sql] - DDL waits once before locking and survives reopen")]
    [InlineData("table", "CREATE TABLE created(v INT)", null)]
    [InlineData("drop", "DROP TABLE t", null)]
    [InlineData("column", "ALTER TABLE t ADD COLUMN v INT", null)]
    [InlineData("constraint", "ALTER TABLE t ADD CONSTRAINT uq UNIQUE(id)", null)]
    [InlineData("rename", "ALTER TABLE t RENAME TO renamed", null)]
    [InlineData("rewrite", "ALTER TABLE t ALTER id TYPE BIGINT", null)]
    [InlineData("truncate", "TRUNCATE TABLE t", null)]
    [InlineData("copy", "CREATE TABLE copied AS SELECT * FROM t", null)]
    [InlineData("index", "CREATE INDEX ix ON t(id)", null)]
    [InlineData("dropIndex", "DROP INDEX ix ON t", "CREATE INDEX ix ON t(id)")]
    [InlineData("identity", "ALTER TABLE t ALTER id ADD GENERATED ALWAYS AS IDENTITY", null)]
    [InlineData("sequence", "CREATE SEQUENCE s", null)]
    [InlineData("alterSequence", "ALTER SEQUENCE s INCREMENT BY 3", "CREATE SEQUENCE s")]
    [InlineData("dropSequence", "DROP SEQUENCE s", "CREATE SEQUENCE s")]
    [InlineData("schema", "CREATE SCHEMA sales", null)]
    [InlineData("dropSchema", "DROP SCHEMA sales", "CREATE SCHEMA sales")]
    [InlineData("view", "CREATE VIEW v AS SELECT id FROM t", null)]
    [InlineData("dropView", "DROP VIEW v", "CREATE VIEW v AS SELECT id FROM t")]
    [InlineData("domain", "CREATE DOMAIN d AS INT", null)]
    [InlineData("dropDomain", "DROP DOMAIN d", "CREATE DOMAIN d AS INT")]
    [InlineData("function", "CREATE FUNCTION f() RETURNS INT RETURN 1", null)]
    [InlineData("replace", "CREATE OR REPLACE FUNCTION f() RETURNS INT RETURN 1", "CREATE FUNCTION f() RETURNS INT RETURN 2")]
    [InlineData("dropFunction", "DROP FUNCTION f()", "CREATE FUNCTION f() RETURNS INT RETURN 1")]
    [InlineData("enum", "ALTER TYPE mood ADD VALUE 'green'", "CREATE TYPE mood AS ENUM ('red')")]
    [InlineData("dropEnum", "DROP TYPE mood", "CREATE TYPE mood AS ENUM ('red')")]
    public async Task ExecuteAsync_PausedBeforeDdl_ShouldWaitOnceBeforeTakingGrantsAsync(string operation, string sql, string? setup)
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var token = timeout.Token;
        var strategy = new CrashCaptureSqlStorageStrategy();
        await using var engine = CreateEngine(strategy);
        var database = await engine.CreateDatabaseAsync("db", token);
        await using var writer = await database.CreateSessionAsync(token);
        await using var reader = await database.CreateSessionAsync(token);
        await SeedAsync(writer, token);
        if (setup is not null) { await ExecuteAsync(writer, setup, token); }
        using var events = RecordAdmissions();
        var gate = Pause(engine, database, token);
        if (operation == "column") { writer.LockTimeout = TimeSpan.FromMilliseconds(20); }
        try
        {
            // Act
            var writing = DedicatedTestTask.Run(() => ExecuteAsync(writer, sql, token), token);
            await WaitForPauseAsync(database, events, writing, token);
            if (operation == "column")
            {
                await JournalAdmissionPauseTests.ReadRowsAsync(reader, "SELECT id FROM t", 1, token);
                await Task.Delay(TimeSpan.FromMilliseconds(60), token);
            }
            writing.IsCompleted.ShouldBeFalse();
            Resume(gate, token);
            await writing.WaitAsync(token);

            // Assert
            WaitCount(database, events).ShouldBe(1);
        }
        finally { Release(engine, gate); }

        await using var reopened = CreateEngine(strategy.CaptureDurableImages());
        var recovered = await reopened.OpenDatabaseAsync("db", token);
        var image = recovered.Catalog.CaptureSnapshot();
        var table = image.Tables.FirstOrDefault(t => t.Name == "t");
        await using var check = await recovered.CreateSessionAsync(token);
        switch (operation)
        {
            case "table": image.Tables.ShouldContain(t => t.Name == "created"); break;
            case "drop": image.Tables.ShouldBeEmpty(); break;
            case "column": table!.Columns.Last().Name.ShouldBe("v"); break;
            case "constraint":
                var unique = image.GetIndexes(table!.ObjectId).ShouldHaveSingleItem();
                unique.Name.ShouldBe("uq");
                unique.IsUnique.ShouldBeTrue();
                break;
            case "rename": image.Tables.Single().Name.ShouldBe("renamed"); break;
            case "rewrite": table!.Columns.Single().Type.Type.ShouldBe(DatabaseType.Int64); break;
            case "truncate": await JournalAdmissionPauseTests.ReadRowsAsync(check, "SELECT id FROM t", 0, token); break;
            case "copy": await JournalAdmissionPauseTests.ReadRowsAsync(check, "SELECT id FROM copied", 1, token); break;
            case "index": image.GetIndexes(table!.ObjectId).Single().Name.ShouldBe("ix"); break;
            case "dropIndex": image.GetIndexes(table!.ObjectId).ShouldBeEmpty(); break;
            case "identity": table!.Columns.Single().Identity.ShouldNotBeNull(); break;
            case "sequence": image.Sequences.Single().Name.ShouldBe("s"); break;
            case "alterSequence": image.Sequences.Single().Options.Increment.ShouldBe(3L); break;
            case "dropSequence": image.Sequences.ShouldBeEmpty(); break;
            case "schema": image.Namespaces.ShouldContain(s => s.Name == "sales"); break;
            case "dropSchema": image.Namespaces.ShouldNotContain(s => s.Name == "sales"); break;
            case "view": await JournalAdmissionPauseTests.ReadRowsAsync(check, "SELECT id FROM v", 1, token); break;
            case "dropView": image.Views.ShouldBeEmpty(); break;
            case "domain": image.Domains.Single().Name.ShouldBe("d"); break;
            case "dropDomain": case "dropEnum": image.Domains.ShouldBeEmpty(); break;
            case "function": case "replace": await JournalAdmissionPauseTests.ReadRowsAsync(check, "SELECT f()", 1, token); break;
            case "dropFunction": image.Functions.ShouldBeEmpty(); break;
            case "enum": image.Domains.Single().Enum!.Labels.Last().Text.ShouldBe("green"); break;
            default: throw new ArgumentOutOfRangeException(nameof(operation));
        }
    }

    private static SqlDatabaseEngine CreateEngine(CrashCaptureSqlStorageStrategy strategy)
        => SqlDatabaseEngine.Create("admission", new()
        {
            StorageStrategy = strategy, CheckpointJournalSize = 0,
            CheckpointInterval = TimeSpan.FromHours(1), MaintenanceInterval = TimeSpan.FromHours(1)
        });

    private static async Task SeedAsync(SqlDatabaseSession session, CancellationToken token)
    {
        await ExecuteAsync(session, "CREATE TABLE t(id INT NOT NULL)", token);
        await ExecuteAsync(session, "INSERT INTO t VALUES(1)", token);
    }

    private static async Task ExecuteAsync(SqlDatabaseSession session, string sql, CancellationToken token)
        => (await session.ExecuteAsync(sql, cancellationToken: token)).Status.ShouldBe(DatabaseResultStatus.Success);

    private static EventSourceRecorder RecordAdmissions()
        => new(EventSource.GetSources().Single(source =>
            source.Name == "Assimalign.Cohesion.Database.Transactions"), EventLevel.Verbose);

    private static int WaitCount(SqlDatabase database, EventSourceRecorder events)
        => events.Events.Count(e => e.EventId == 25 && Equals(e.Payload![0], SqlTestCatalog.Storage(database).Name.ToString()));

    private async Task WaitForPauseAsync(SqlDatabase database, EventSourceRecorder events, Task writing, CancellationToken token)
    {
        while (WaitCount(database, events) == 0 && !writing.IsCompleted) { await Task.Delay(1, token); }
        if (writing.IsCompleted)
        {
            try { await writing; }
            catch (DatabaseException failure)
            {
                _output.WriteLine(string.Join(", ", failure.Diagnostics.Select(d => d.Code)));
                throw;
            }
        }
        WaitCount(database, events).ShouldBe(1);
        writing.IsCompleted.ShouldBeFalse();
    }

    private static TransactionCheckpointInterlock Pause(SqlDatabaseEngine engine, SqlDatabase database, CancellationToken token)
    {
        var storage = SqlTestCatalog.Storage(database);
        var gate = TransactionCheckpointInterlock.ForStorage(storage);
        engine.Workers.OfType<SqlCheckpointWorker>().Single().BeforeCheckpoint = _ =>
        {
            while (gate.IsAdmissionPaused) { Task.Delay(1, token).GetAwaiter().GetResult(); }
        };
        gate.JournalSizeLimit = 2;
        gate.ObserveAdmissionPause().ShouldBeTrue();
        // Leave this episode active, without admitting a second one after the checkpoint.
        gate.JournalSizeLimit = long.MaxValue;
        return gate;
    }

    private static void Resume(TransactionCheckpointInterlock gate, CancellationToken token)
        => gate.TryCheckpoint(TimeSpan.FromSeconds(10), token).ShouldBeTrue();

    private static void Release(SqlDatabaseEngine engine, TransactionCheckpointInterlock gate)
    {
        gate.JournalSizeLimit = 0;
        engine.Workers.OfType<SqlCheckpointWorker>().Single().BeforeCheckpoint = null;
    }
}
