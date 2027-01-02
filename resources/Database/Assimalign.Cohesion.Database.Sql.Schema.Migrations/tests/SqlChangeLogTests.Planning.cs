using System;
using System.Collections.Generic;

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
            ["again"] = new(1, 1, "again", "old", SqlChangeOutcome.Applied),
            ["restored"] = new(2, 2, "restored", "old", SqlChangeOutcome.RolledBack),
        }, 8, (8, "Again"));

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
            ["kept"] = new(2, 1, "kept", SqlChangeChecksum.Compute("SELECT 1"), SqlChangeOutcome.Adopted),
            ["missing"] = new(position, 1, "missing", "other", SqlChangeOutcome.Applied),
            ["undone"] = new(4, 2, "undone", "old", SqlChangeOutcome.RolledBack),
        }, 2, null);

        // Act and assert
        if (refused)
        {
            var error = Should.Throw<SqlSchemaMigrationException>(() => SqlChangeLogPlanner.Plan(builder.Build(), history));
            error.Diagnostics[0].Code.ShouldBe("CS03201");
            error.Message.ShouldContain("missing");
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
            ["unchanged"] = new(1, 1, "unchanged", SqlChangeChecksum.Compute("SELECT 1"), SqlChangeOutcome.Applied),
            ["changed"] = new(2, 1, "changed", "old", SqlChangeOutcome.Reapplied),
        }, 1, null);

        // Act
        var steps = SqlChangeLogPlanner.Plan(log, history);

        // Assert
        steps.ShouldBe([new SqlChangeStep(2, SqlChangeOutcome.Reapplied, log.ChangeSets[1])]);
    }
}
