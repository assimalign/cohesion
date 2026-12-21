using System;
using System.Diagnostics;
using System.Diagnostics.Tracing;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Sql.Tests.TestObjects;

namespace Assimalign.Cohesion.Database.Sql.Tests;

public sealed partial class SqlDatabaseEventSourceTests
{
    [Fact(DisplayName = "Cohesion Test [Database.Sql] - Dropped table reclamation emits one start and completion per physical owner with bounded identity payloads")]
    public async Task DropTable_Reclamation_ShouldReportLifecycleOncePerOwner()
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        using var recorder = new Assimalign.Cohesion.Testing.EventSourceRecorder(SqlDatabaseEventSource.Log, EventLevel.Informational);
        await using var engine = SqlDatabaseEngine.Create(UniqueEngineName(), new());
        var database = await engine.CreateDatabaseAsync("traced", timeout.Token);
        await using var session = await database.CreateSessionAsync(timeout.Token);
        await session.ExecuteAsync("CREATE TABLE retired (id INT PRIMARY KEY)", cancellationToken: timeout.Token);
        await session.ExecuteAsync("INSERT INTO retired VALUES (1)", cancellationToken: timeout.Token);
        database.Catalog.TryGetTable("dbo", "retired", out var table).ShouldBeTrue();
        var registration = database.IndexManager.ExportRegistrations().Single();
        ulong treeOwner = database.IndexManager.PageOwner(registration);
        treeOwner.ShouldNotBe(table.ObjectId);
        (ulong Owner, long Pages)[] owners =
        [
            (table.ObjectId, database.DataStorage.GetOwnerPages(table.ObjectId).LongCount()),
            (treeOwner, database.DataStorage.GetOwnerIndexPageCount(treeOwner)),
        ];

        // Act
        await session.ExecuteAsync("DROP TABLE retired", cancellationToken: timeout.Token);
        await ReclamationWait.WaitDoneAsync(database, owners.Select(item => item.Owner), timeout.Token);

        // Assert
        foreach (var (owner, pages) in owners)
        {
            pages.ShouldBe(1);
            var started = recorder.Events.Single(entry => entry.EventId == 22 && Equals(entry.Payload![2], owner));
            var completed = recorder.Events.Single(entry => entry.EventId == 23 && Equals(entry.Payload![2], owner));
            started.EventName.ShouldBe("TableReclamationStarted");
            completed.EventName.ShouldBe("TableReclamationCompleted");
            started.PayloadNames.ShouldBe(["engineName", "database", "objectId"]);
            completed.PayloadNames.ShouldBe(["engineName", "database", "objectId", "pages"]);
            started.Payload!.ShouldBe([engine.Name, "traced", owner]);
            completed.Payload!.Take(3).ShouldBe(started.Payload);
            ((long)completed.Payload![3]!).ShouldBe(pages);
        }
        recorder.Events.Count(entry => entry.EventId == 22).ShouldBe(owners.Length);
        recorder.Events.Count(entry => entry.EventId == 23).ShouldBe(owners.Length);
        recorder.Events.Where(entry => entry.EventId == 29).Sum(entry => (int)entry.Payload![3]!).ShouldBe(2);
        recorder.Events.ShouldNotContain(entry => entry.EventId == 0);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Sql] - A declared script reports its checksum once and never its SQL body")]
    public async Task Provisioning_Script_ShouldReportAppliedOnce()
    {
        // Arrange
        using var recorder = new EventSourceRecorder(SqlDatabaseEventSource.Log, EventLevel.Informational);
        var builder = SqlDatabaseEngine.CreateBuilder(UniqueEngineName());
        builder.AddDatabase("traced", database => database.Script("001", "CREATE FUNCTION answer() RETURNS INT RETURN 42"));
        // Act
        await using var engine = await builder.BuildAsync();
        await engine.DeclaredDatabases.Single().ProvisionAsync(engine, CancellationToken.None);
        // Assert
        var applied = NewEvent(recorder, 21, "ScriptApplied", ["engineName", "database", "script", "hash"]);
        applied.Payload!.Take(3).ShouldBe([engine.Name, "traced", "001"]);
        ((string)applied.Payload![3]!).Length.ShouldBe(64);
        recorder.Events.Count(entry => entry.EventId == 21).ShouldBe(1);
    }
}
