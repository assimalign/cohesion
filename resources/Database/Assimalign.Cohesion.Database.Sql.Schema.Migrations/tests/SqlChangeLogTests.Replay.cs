using System.Collections.Generic;
using System.Diagnostics.Tracing;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Testing;

namespace Assimalign.Cohesion.Database.Sql.Schema.Migrations.Tests;

public sealed partial class SqlChangeLogTests
{
    [Fact(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - BuildAsync: Should try a middle change after the recorded column drop")]
    public async Task BuildAsync_MiddleChangeNeedsDroppedColumn_ShouldAllowCorrectionBeforeAnyStatementRuns()
    {
        // Arrange
        static void Declare(SqlChangeLogBuilder log, string? middle = null)
        {
            log.ChangeSet("items").Sql("CREATE TABLE items (Id INT, Legacy INT); INSERT INTO items VALUES (1, 3)");
            if (middle is not null) { log.ChangeSet("middle").Sql(middle); }
            log.ChangeSet("drop").Sql("ALTER TABLE items DROP COLUMN Legacy");
        }
        List<object?> history;
        await using (var first = await ApplyAsync(log => Declare(log))) { history = await ValuesAsync(first, allRows); }

        // Act
        var error = await Should.ThrowAsync<SqlSchemaMigrationException>(() => ApplyAsync(log =>
            Declare(log, "UPDATE items SET Id = 2; UPDATE items SET Id = Id + Legacy")));

        // Assert
        error.Diagnostics[0].Code.ShouldBe("CS01015");
        error.Message.ShouldBe(logFailure + "Change set 'middle' failed in execution order before anything was changed. " +
            "CS01015: Script 'cl1.2.apply.middle', statement 2 failed. Unknown column 'Legacy'.");
        await using (var reopened = await Builder().BuildAsync(CancellationToken.None))
        {
            (await ValuesAsync(reopened, allRows)).ShouldBe(history);
            (await ValuesAsync(reopened, "SELECT Id FROM items")).ShouldBe([1]);
        }
        var source = EventSource.GetSources().Single(s => s.Name == "Assimalign.Cohesion.Database.Sql");
        using var scripts = new EventSourceRecorder(source, EventLevel.Informational);
        await using var corrected = await ApplyAsync(log =>
        {
            Declare(log, "UPDATE items SET Id = 2");
            log.ChangeSet("end").Sql("UPDATE items SET Id = Id + 1");
        });
        scripts.Events.Where(e => e.EventName == "ScriptApplied" && e.Payload is ["replay", "app", _, _])
            .Select(e => e.Payload![2]).ShouldBe(["history.1", "history.2", "cl1.2.apply.middle", "cl1.2.apply.end"]);
        (await ValuesAsync(corrected, recordedIds)).ShouldBe(["items", "drop", "middle", "end"]);
        (await ValuesAsync(corrected, "SELECT Id FROM items")).ShouldBe([3]);
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - BuildAsync: Should try a narrower view against the recorded definition")]
    public async Task BuildAsync_ViewLosesColumn_ShouldAllowCorrectionWithoutAnInterruptedRerun()
    {
        // Arrange
        static void Declare(SqlChangeLogBuilder log, string view)
        {
            log.ChangeSet("items").Sql("CREATE TABLE items (Id INT, A INT)");
            log.ChangeSet("v").RunOnChange().Sql(view);
        }
        List<object?> history;
        await using (var first = await ApplyAsync(log => Declare(log, "CREATE OR REPLACE VIEW V AS SELECT Id, A FROM items")))
        { history = await ValuesAsync(first, allRows); }

        // Act
        var error = await Should.ThrowAsync<SqlSchemaMigrationException>(() =>
            ApplyAsync(log => Declare(log, "CREATE OR REPLACE VIEW V AS SELECT Id FROM items")));

        // Assert
        error.Diagnostics[0].Code.ShouldBe("CS03033");
        error.Message.ShouldBe(logFailure + "Change set 'v' failed in execution order before anything was changed. " +
            "CS03033: Script 'cl1.2.apply.v', statement 1 failed. CREATE OR REPLACE VIEW must retain existing column " +
            "names, order, types, type modifiers, domains and collations; only appended columns are allowed.");
        await using (var reopened = await Builder().BuildAsync(CancellationToken.None))
        {
            (await ValuesAsync(reopened, allRows)).ShouldBe(history);
            (await ValuesAsync(reopened, viewColumns)).ShouldBe(["Id", "A"]);
        }
        await using var corrected = await ApplyAsync(log => Declare(log, "DROP VIEW IF EXISTS V; CREATE VIEW V AS SELECT Id FROM items"));
        (await ValuesAsync(corrected, viewColumns)).ShouldBe(["Id"]);
        (await ValuesAsync(corrected, outcomes)).ShouldBe(["Applied", "Applied", "Reapplied"]);
    }

    [Theory(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - BuildAsync: Should require replayable history only for rollback")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task BuildAsync_ApplicationFunctionNoLongerRegistered_ShouldRefuseOnlyRollback(bool rollback)
    {
        // Arrange
        static void Items(SqlChangeLogBuilder log) => log.ChangeSet("items").Sql("CREATE TABLE items (Id INT)");
        var builder = Builder();
        builder.Functions.Add(SqlScalarFunction.Create("legacy_id", static (int value) => value));
        builder.AddDatabase("app", db => db.ChangeLog(log =>
        {
            Items(log);
            log.ChangeSet("load").RunOnChange().Sql("INSERT INTO items VALUES (legacy_id(1))").Rollback("DELETE FROM items");
        }));
        List<object?> history;
        await using (var first = await builder.BuildAsync(CancellationToken.None)) { history = await ValuesAsync(first, allRows); }
        var source = EventSource.GetSources().Single(s => s.Name == "Assimalign.Cohesion.Database.Sql");
        using var scripts = new EventSourceRecorder(source, EventLevel.Informational);

        // Act and assert
        if (rollback)
        {
            var error = await Should.ThrowAsync<SqlSchemaMigrationException>(() => ApplyAsync(log =>
            {
                Items(log);
                log.AllowRollback();
            }));
            error.Diagnostics[0].Code.ShouldBe("CS01016");
            error.Message.ShouldBe(logFailure + "Cannot replay recorded change set 'load' before rollback. " +
                "CS01016: Script 'history.2', statement 1 failed. Unknown function 'legacy_id'.");
            await using var reopened = await Builder().BuildAsync(CancellationToken.None);
            (await ValuesAsync(reopened, allRows)).ShouldBe(history);
            (await ValuesAsync(reopened, "SELECT Id FROM items")).ShouldBe([1]);
        }
        else
        {
            await using var current = await ApplyAsync(log =>
            {
                Items(log);
                log.ChangeSet("load").RunOnChange().Sql("INSERT INTO items VALUES (2)");
            });
            (await ValuesAsync(current, outcomes)).ShouldBe(["Applied", "Applied", "Reapplied"]);
            (await ValuesAsync(current, "SELECT Id FROM items ORDER BY Id")).ShouldBe([1, 2]);
        }
        scripts.Events.Where(e => e.EventName == "ScriptApplied" && e.Payload is ["replay", "app", _, _])
            .Select(e => e.Payload![2]).ShouldBe(["history.1"]);
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - BuildAsync: Should skip replay when only the end of the log is pending")]
    public async Task BuildAsync_OnlyAppendedChanges_ShouldRehearseThenRunTheNewScriptsOnce()
    {
        // Arrange
        await using (var first = await ApplyAsync(CreateItems)) { }
        var source = EventSource.GetSources().Single(s => s.Name == "Assimalign.Cohesion.Database.Sql");
        using var scripts = new EventSourceRecorder(source, EventLevel.Informational);

        // Act
        await using var current = await ApplyAsync(log =>
        {
            CreateItems(log);
            log.ChangeSet("seed").Sql("INSERT INTO items VALUES (1)");
            log.ChangeSet("more").Sql("INSERT INTO items VALUES (2)");
        });

        // Assert
        scripts.Events.Where(e => e.EventName == "ScriptApplied").Select(e => e.Payload![2])
            .ShouldBe(["items", "seed", "more", "cl1.2.apply.seed", "cl1.2.apply.more"]);
        (await ValuesAsync(current, "SELECT Id FROM items ORDER BY Id")).ShouldBe([1, 2]);
    }
}
