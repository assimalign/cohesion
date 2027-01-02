using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Sql.Schema.Migrations.Internal;

namespace Assimalign.Cohesion.Database.Sql.Schema.Migrations.Tests;

public sealed partial class SqlChangeLogTests
{
    [Fact(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - Plan: Should resume the interrupted run before new changes")]
    public void Plan_InterruptedReapplication_ShouldKeepItsRunSpellingAndOutcome()
    {
        // Arrange
        var builder = new SqlChangeLogBuilder();
        builder.ChangeSet("new").Sql("SELECT 1");
        builder.ChangeSet("again").Sql("SELECT 2");
        builder.ChangeSet("restored").Sql("SELECT 3");
        var log = builder.Build();
        var history = new SqlChangeLogHistory(new Dictionary<string, SqlChangeRecord>(StringComparer.OrdinalIgnoreCase)
        {
            ["again"] = new(1, 1, "again", "old", SqlChangeOutcome.Applied, "SELECT 1"),
        }, 8, new(8, "apply", "Again"));

        // Act
        var steps = SqlChangeLogPlanner.Plan(log, history);

        // Assert
        steps.ShouldBe([
            new SqlChangeStep(8, SqlChangeOutcome.Reapplied, log.ChangeSets[1] with { Id = "Again" }),
            new SqlChangeStep(9, SqlChangeOutcome.Applied, log.ChangeSets[0]),
            new SqlChangeStep(9, SqlChangeOutcome.Applied, log.ChangeSets[2]),
        ]);
    }

    [Theory(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - Plan: Should refuse only missing changes before a later recorded change")]
    [InlineData(1, true)]
    [InlineData(3, false)]
    public void Plan_UndeclaredChange_ShouldRefuseOnlyAnOlderPosition(int position, bool refused)
    {
        // Arrange
        var builder = new SqlChangeLogBuilder();
        builder.ChangeSet("KEPT").Sql("SELECT 1");
        var history = new SqlChangeLogHistory(new Dictionary<string, SqlChangeRecord>(StringComparer.OrdinalIgnoreCase)
        {
            ["kept"] = new(2, 1, "kept", SqlChangeChecksum.Compute("SELECT 1"), SqlChangeOutcome.Adopted, "SELECT 1"),
            ["missing"] = new(position, 1, "missing", "other", SqlChangeOutcome.Applied, "SELECT 1"),
        }, 2, null);

        // Act and assert
        if (refused)
        {
            var error = Should.Throw<SqlSchemaMigrationException>(() => SqlChangeLogPlanner.Plan(builder.Build(), history));
            error.Diagnostics[0].Code.ShouldBe("CS03201");
            error.Message.ShouldBe("Change set 'missing' ran on this database, but this log does not have it, " +
                "and change set 'KEPT' comes after it. Restore 'missing' to the log before 'KEPT'.");
        }
        else { SqlChangeLogPlanner.Plan(builder.Build(), history).ShouldBeEmpty(); }
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - Plan: Should reapply only changed SQL marked RunOnChange")]
    public void Plan_RunOnChange_ShouldReapplyOnlyChangedSql()
    {
        // Arrange
        var builder = new SqlChangeLogBuilder();
        builder.ChangeSet("unchanged").Sql("SELECT 1;").RunOnChange();
        builder.ChangeSet("changed").Sql("SELECT 2").RunOnChange();
        var log = builder.Build();
        var history = new SqlChangeLogHistory(new Dictionary<string, SqlChangeRecord>(StringComparer.OrdinalIgnoreCase)
        {
            ["unchanged"] = new(1, 1, "unchanged", SqlChangeChecksum.Compute("SELECT 1"), SqlChangeOutcome.Applied, "SELECT 1"),
            ["changed"] = new(2, 1, "changed", "old", SqlChangeOutcome.Reapplied, "SELECT 1"),
        }, 1, null);

        // Act
        var steps = SqlChangeLogPlanner.Plan(log, history);

        // Assert
        steps.ShouldBe([new SqlChangeStep(2, SqlChangeOutcome.Reapplied, log.ChangeSets[1])]);
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - Minimum: Should include the last change with a completed script name")]
    public void Minimum_CompleteScripts_ShouldSetTheEarliestEligiblePoint()
    {
        // Arrange
        var builder = new SqlChangeLogBuilder();
        foreach (string id in new[] { "create", "seed", "update", "more" }) { builder.ChangeSet(id).Sql("SELECT 1"); }
        var log = builder.Build();
        var complete = new HashSet<string>(StringComparer.Ordinal) { "other", "UPDATE" };

        // Act and assert
        SqlChangeAdoption.Minimum(log, complete).ShouldBe(0);
        complete.UnionWith(["seed", "update"]);
        SqlChangeAdoption.Minimum(log, complete).ShouldBe(3);
    }

    [Theory(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - Plan: Should refuse a missing middle change even after a rerun")]
    [InlineData("a")]
    [InlineData("b")]
    [InlineData("c")]
    public async Task Plan_MissingMiddleAfterRerun_ShouldRefuseTheGap(string rerun)
    {
        // Arrange
        var builder = new SqlChangeLogBuilder();
        builder.ChangeSet("a").Sql("SELECT 1");
        builder.ChangeSet("d").Sql("SELECT 1");
        builder.ChangeSet("c").Sql("SELECT 1");
        var history = await ReadHistoryAsync([
            ("a", SqlChangeOutcome.Applied), ("b", SqlChangeOutcome.Applied), ("c", SqlChangeOutcome.Applied),
            ("d", SqlChangeOutcome.Applied), (rerun, SqlChangeOutcome.Reapplied),
        ]);

        // Act
        var error = Should.Throw<SqlSchemaMigrationException>(() => SqlChangeLogPlanner.Plan(builder.Build(), history));

        // Assert
        error.Diagnostics[0].Code.ShouldBe("CS03201");
        error.Message.ShouldBe("Change set 'b' ran on this database, but this log does not have it, " +
            "and change set 'c' comes after it. Restore 'b' to the log before 'c'.");
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - Plan: Should count the first run after rollback as a new position")]
    public async Task Plan_AppliedAfterRollback_ShouldLeaveTheNewerChangeInPlace()
    {
        // Arrange
        var builder = new SqlChangeLogBuilder();
        builder.ChangeSet("b").Sql("SELECT 1");
        var history = await ReadHistoryAsync([
            ("a", SqlChangeOutcome.Applied), ("a", SqlChangeOutcome.RolledBack),
            ("b", SqlChangeOutcome.Applied), ("a", SqlChangeOutcome.Applied), ("a", SqlChangeOutcome.Reapplied),
        ]);

        // Act and assert
        SqlChangeLogPlanner.Plan(builder.Build(), history).ShouldBeEmpty();
    }

    [Theory(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - Plan: Should resume an interrupted change despite a newer omitted change")]
    [InlineData(false)]
    [InlineData(true)]
    public void Plan_OlderProgramInterrupted_ShouldResumeWithOriginalOutcome(bool reapply)
    {
        // Arrange
        var builder = new SqlChangeLogBuilder();
        builder.ChangeSet("a").Sql("SELECT 1");
        builder.ChangeSet("v").Sql("SELECT 2").RunOnChange();
        var log = builder.Build();
        var records = new Dictionary<string, SqlChangeRecord>(StringComparer.OrdinalIgnoreCase)
        {
            ["a"] = new(1, 1, "a", SqlChangeChecksum.Compute("SELECT 1"), SqlChangeOutcome.Applied, "SELECT 1"),
            ["later"] = new(3, 2, "later", "other", SqlChangeOutcome.Applied, "SELECT 1"),
        };
        if (reapply) { records["v"] = new(2, 1, "v", "old", SqlChangeOutcome.Applied, "SELECT 1"); }
        var history = new SqlChangeLogHistory(records, 3, new(3, "apply", "V"));

        // Act
        var steps = SqlChangeLogPlanner.Plan(log, history);

        // Assert
        var outcome = reapply ? SqlChangeOutcome.Reapplied : SqlChangeOutcome.Applied;
        steps.ShouldBe([new SqlChangeStep(3, outcome, log.ChangeSets[1] with { Id = "V" })]);
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - Plan: Should refuse an older program's edit without RunOnChange")]
    public void Plan_OlderProgramChangedSql_ShouldRefuseTheEdit()
    {
        // Arrange
        var builder = new SqlChangeLogBuilder();
        builder.ChangeSet("a").Sql("SELECT 2");
        var history = new SqlChangeLogHistory(new Dictionary<string, SqlChangeRecord>(StringComparer.OrdinalIgnoreCase)
        {
            ["a"] = new(1, 1, "a", "old", SqlChangeOutcome.Applied, "SELECT 1"),
            ["later"] = new(2, 2, "later", "other", SqlChangeOutcome.Applied, "SELECT 1"),
        }, 2, null);

        // Act
        var error = Should.Throw<SqlSchemaMigrationException>(() => SqlChangeLogPlanner.Plan(builder.Build(), history));

        // Assert
        error.Diagnostics[0].Code.ShouldBe("CS03201");
        error.Message.ShouldBe("Change set 'a' has changed. Restore its original SQL and add a new change set, or mark it RunOnChange.");
    }

    private async Task<SqlChangeLogHistory> ReadHistoryAsync((string Id, SqlChangeOutcome Outcome)[] rows,
        CancellationToken token = default)
    {
        // Supply the matching receipts, including the position of the execution being undone.
        await using (var seed = await Builder().AddDatabase("app", db =>
        {
            db.Script(SqlChangeLogHistory.CreateTableScript, SqlChangeLogHistory.CreateTable);
            for (int i = 0; i < rows.Length; i++)
            {
                var change = new SqlChangeSet(rows[i].Id, null, null, "SELECT 1", null, true);
                var step = new SqlChangeStep(i + 1, rows[i].Outcome, change);
                if (rows[i].Outcome == SqlChangeOutcome.RolledBack)
                { step = step with { Rollback = new SqlChangeRollback(i, null, null) }; }
                var script = SqlChangeLogHistory.Render(step);
                db.Script(script.Name, script.Sql);
            }
        }).BuildAsync(token)) { }
        SqlChangeLogHistory history = default;
        await using var engine = await Builder().AddDatabase("app", db => db.Scripts(async (session, receipts, cancellationToken) =>
        {
            history = await SqlChangeLogHistory.ReadAsync(session, receipts, true, cancellationToken);
            return [];
        })).BuildAsync(token);
        return history;
    }
}
