using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Sql.Schema.Migrations.Tests.TestObjects;

namespace Assimalign.Cohesion.Database.Sql.Schema.Migrations.Tests;

public sealed partial class SqlChangeLogTests
{
    private const string beforeUndo = "before-undo";
    private const string revertRepeat = "cl1.3.revert.4.repeat";
    private const string undoPatch = "cl1.3.undo.3.patch";

    public static IEnumerable<object[]> UndoStops()
    {
        // Stop before each receipt, after each of two statements, or after
        // the history INSERT commits but before the receipt is complete.
        foreach (string marker in new[] { beforeUndo, revertRepeat })
        {
            for (int commits = 0; commits <= 3; commits++)
            {
                foreach (string program in new[] { "older", "rollback", "newer", "verify" })
                { yield return [marker, commits, program]; }
            }
        }
    }

    [Theory(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - BuildAsync: Should finish an interrupted revert or undo exactly once before planning for either release")]
    [MemberData(nameof(UndoStops))]
    public async Task BuildAsync_InterruptedUndo_ShouldFinishOnceBeforePlanning(string marker, int commits, string program)
    {
        // Arrange. Each INSERT leaves a trace, even if a later change runs again.
        static void Older(SqlChangeLogBuilder log)
        {
            log.ChangeSet("items").Sql(initialItems);
            log.ChangeSet("repeat").RunOnChange().Sql("INSERT INTO items VALUES (1); INSERT INTO items VALUES (2)");
        }
        static void Rollback(SqlChangeLogBuilder log)
        {
            Older(log);
            log.AllowRollback();
        }
        static void Newer(SqlChangeLogBuilder log)
        {
            log.ChangeSet("items").Sql(initialItems);
            log.ChangeSet("patch").Sql("INSERT INTO items VALUES (3)")
                .Rollback("INSERT INTO items VALUES (6); INSERT INTO items VALUES (7)");
            log.ChangeSet("repeat").RunOnChange().Sql("INSERT INTO items VALUES (4); INSERT INTO items VALUES (5)");
        }
        await using (var old = await ApplyAsync(Older)) { }
        await using (var current = await ApplyAsync(Newer)) { }
        var rollback = Builder().AddDatabase("app", db => db.Script(beforeUndo, "SELECT 1").ChangeLog(Rollback));
        using var cancellation = new CancellationTokenSource();
        using (new CancelAfterScript(marker, cancellation, commits))
        {
            await Should.ThrowAsync<OperationCanceledException>(async () => await rollback.BuildAsync(cancellation.Token));
        }
        cancellation.IsCancellationRequested.ShouldBeTrue();

        const string audit = "SELECT run, id, outcome FROM dbo.__cohesion_changes ORDER BY position";
        object?[] original = [1L, "items", "Applied", 1L, "repeat", "Applied", 2L, "patch", "Applied", 2L, "repeat", "Reapplied"];
        bool second = marker == revertRepeat;
        bool interrupted = commits > 0;
        IReadOnlyList<SqlScriptReceipt> saved = [];
        List<object?> rows;
        List<object?> items;
        await using (var stopped = await Builder().AddDatabase("app", db => db.Scripts((_, receipts, _) =>
        {
            saved = receipts;
            return new([]);
        })).BuildAsync())
        {
            saved.Single(r => r.Name == marker).IsComplete.ShouldBeTrue();
            string next = second ? undoPatch : revertRepeat;
            if (interrupted) { saved.Where(r => !r.IsComplete).ShouldHaveSingleItem().Name.ShouldBe(next); }
            else { saved.Any(r => r.Name == next).ShouldBeFalse(); }

            rows = await ValuesAsync(stopped, allRows);
            items = await ValuesAsync(stopped, itemIds);
            List<object?> prefix = [1, 2, 3, 4, 5];
            if (second) { prefix.AddRange([1, 2]); }
            prefix.AddRange((second ? new object?[] { 6, 7 } : new object?[] { 1, 2 }).Take(commits));
            items.ShouldBe(prefix.Order());
            List<object?> history = [.. original];
            if (second || commits == 3) { history.AddRange([3L, "repeat", "RolledBack"]); }
            if (second && commits == 3) { history.AddRange([3L, "patch", "RolledBack"]); }
            (await ValuesAsync(stopped, audit)).ShouldBe(history);
        }

        // Act. Verify must leave the exact prefix for the next Apply.
        if (program == "verify")
        {
            var failure = await Should.ThrowAsync<SqlSchemaMigrationException>(() => ApplyAsync(Rollback, SqlProvisioningMode.Verify));
            failure.Diagnostics[0].Code.ShouldBe(interrupted ? "CS03202" : "CS03103");
            failure.Message.ShouldBe("SQL engine 'changelog', database 'app', change log. " + (interrupted
                ? $"Rollback of change set '{(second ? "patch" : "repeat")}' was interrupted. Start in Apply mode to finish it."
                : $"Verify found pending changes. Apply would undo {(second ? "patch" : "repeat, patch")}."));
            await using var unchanged = await Builder().AddDatabase("app", db => db.Scripts((_, receipts, _) =>
            {
                receipts.Select(r => (r.Name, r.IsComplete)).ShouldBe(saved.Select(r => (r.Name, r.IsComplete)));
                return new([]);
            })).BuildAsync();
            (await ValuesAsync(unchanged, allRows)).ShouldBe(rows);
            (await ValuesAsync(unchanged, itemIds)).ShouldBe(items);
        }
        Action<SqlChangeLogBuilder> restart = program switch { "older" => Older, "newer" => Newer, _ => Rollback };
        await using (var resumed = await ApplyAsync(restart)) { }
        await using var verified = await ApplyAsync(restart, SqlProvisioningMode.Verify);

        // Assert. An older release without permission finishes only the step
        // already started. The newer release then reinstalls what it lost.
        bool allow = program is "rollback" or "verify";
        bool startedRevert = second || interrupted;
        bool startedUndo = second && interrupted;
        List<object?> expected = [.. original];
        List<object?> inserts = [1, 2, 3, 4, 5];
        if (startedRevert || allow)
        {
            expected.AddRange([3L, "repeat", "RolledBack"]);
            inserts.AddRange([1, 2]);
        }
        if (startedUndo || allow)
        {
            // Only a new step after a previous run's revert needs another run.
            long run = startedRevert && !startedUndo ? 4L : 3L;
            expected.AddRange([run, "patch", "RolledBack"]);
            inserts.AddRange([6, 7]);
        }
        if (program == "newer" && startedRevert)
        {
            if (startedUndo)
            {
                expected.AddRange([4L, "patch", "Applied"]);
                inserts.Add(3);
            }
            expected.AddRange([4L, "repeat", "Reapplied"]);
            inserts.AddRange([4, 5]);
        }
        (await ValuesAsync(verified, audit)).ShouldBe(expected);
        (await ValuesAsync(verified, itemIds)).ShouldBe(inserts.Order());
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - BuildAsync: Should accept a repair script before a rollback that failed on live rows")]
    public async Task BuildAsync_NullInRestoredRequiredColumn_ShouldResumeAfterDataRepair()
    {
        // Arrange
        static void Older(SqlChangeLogBuilder log) => log.ChangeSet("items").Sql("CREATE TABLE items (Id INT NOT NULL)");
        await using (var current = await ApplyAsync(log =>
        {
            Older(log);
            log.ChangeSet("optional").Sql("ALTER TABLE items ALTER COLUMN Id DROP NOT NULL")
                .Rollback("INSERT INTO items VALUES (1); ALTER TABLE items ALTER COLUMN Id SET NOT NULL");
        }))
        { await ExecuteAsync(current, "INSERT INTO items VALUES (NULL)"); }
        var failure = await Should.ThrowAsync<SqlScriptException>(() => ApplyAsync(log =>
        {
            Older(log);
            log.AllowRollback();
        }));
        failure.Diagnostics[0].Code.ShouldBe("CS03024");
        failure.Message.ShouldBe("CS03024: Script 'cl1.2.undo.2.optional', statement 2 failed. Column 'Id' does not allow NULL.");
        await using (var stopped = await Builder().BuildAsync())
        {
            (await ValuesAsync(stopped, recordedIds)).ShouldBe(["items", "optional"]);
            (await ValuesAsync(stopped, "SELECT Id FROM items WHERE Id IS NOT NULL")).ShouldBe([1]);
        }

        // Act. The rollback is already in progress. No new opt-in is needed.
        await using (var repaired = await Builder().AddDatabase("app", db => db
            .Script("repair", "UPDATE items SET Id = 2 WHERE Id IS NULL")
            .ChangeLog(Older)).BuildAsync()) { }
        await using var verified = await ApplyAsync(Older, SqlProvisioningMode.Verify);

        // Assert
        (await ValuesAsync(verified, itemIds)).ShouldBe([1, 2]);
        (await ValuesAsync(verified, "SELECT IS_NULLABLE FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_NAME = 'items'")).ShouldBe(["NO"]);
        (await ValuesAsync(verified, "SELECT id, outcome FROM dbo.__cohesion_changes WHERE run = 2")).ShouldBe(["optional", "RolledBack"]);
    }
}
