using System;
using System.Collections.Generic;
using System.Linq;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Sql.Schema.Migrations.Internal;

namespace Assimalign.Cohesion.Database.Sql.Schema.Migrations.Tests;

public sealed partial class SqlChangeLogTests
{
    [Fact(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - Plan: Should include both view edits just before the first omitted change")]
    public void Plan_TwoTrailingViews_ShouldUndoBothAfterTheOmittedChange()
    {
        // Arrange
        const string v = "CREATE VIEW V AS SELECT 1 AS x";
        const string w = "CREATE VIEW W AS SELECT 1 AS y";
        var builder = new SqlChangeLogBuilder();
        builder.ChangeSet("V").RunOnChange().Sql(v + ";");
        builder.ChangeSet("w").RunOnChange().Sql(w);
        builder.AllowRollback();
        var history = new SqlChangeLogHistory(new Dictionary<string, SqlChangeRecord>
        {
            ["v"] = new(3, 2, "v", "edited", SqlChangeOutcome.Reapplied, "CREATE VIEW V AS SELECT 2 AS x",
                Previous: new(1, 1, "v", SqlChangeChecksum.Compute(v), SqlChangeOutcome.Applied, v)),
            ["w"] = new(4, 2, "w", "edited", SqlChangeOutcome.Reapplied, "CREATE VIEW W AS SELECT 2 AS y",
                Previous: new(2, 1, "w", SqlChangeChecksum.Compute(w), SqlChangeOutcome.Applied, w)),
            ["orders"] = new(5, 2, "orders", "orders", SqlChangeOutcome.Applied, "CREATE TABLE Orders (Id INT)", "DROP TABLE Orders")
        }, 2, null);

        // Act
        var plan = SqlChangeLogPlanner.Plan(builder.Build(), history);

        // Assert
        plan.Select(s => s.Name).ShouldBe(["cl1.3.undo.5.orders", "cl1.3.revert.4.w", "cl1.3.revert.3.v"]);
        plan.Select(s => s.ChangeSet.Sql).ShouldBe(["DROP TABLE Orders", w, v]);
    }

    [Theory(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - Plan: Should run an older text forward past a declared change or without rollback enabled")]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public void Plan_ReturnToOlderText_ShouldApplyForward(bool laterDeclaredChange, bool rollback)
    {
        // Arrange
        const string original = "DROP VIEW IF EXISTS V; CREATE VIEW V AS SELECT 1 AS x";
        var builder = new SqlChangeLogBuilder();
        builder.ChangeSet("v").RunOnChange().Sql(original);
        var records = new Dictionary<string, SqlChangeRecord>
        {
            ["v"] = new(2, 2, "v", "edited", SqlChangeOutcome.Reapplied, "DROP VIEW V; CREATE VIEW V AS SELECT 2 AS x",
                Previous: new(1, 1, "v", SqlChangeChecksum.Compute(original), SqlChangeOutcome.Applied, original))
        };
        if (laterDeclaredChange)
        {
            const string orders = "CREATE TABLE Orders (Id INT)";
            builder.ChangeSet("orders").Sql(orders);
            records["orders"] = new(3, 2, "orders", SqlChangeChecksum.Compute(orders), SqlChangeOutcome.Applied, orders);
        }
        if (rollback) { builder.AllowRollback(); }

        // Act
        var plan = SqlChangeLogPlanner.Plan(builder.Build(), new SqlChangeLogHistory(records, 2, null));

        // Assert
        plan.Select(s => s.Name).ShouldBe(["cl1.3.apply.v"]);
        plan[0].Outcome.ShouldBe(SqlChangeOutcome.Reapplied);
        plan[0].ChangeSet.Sql.ShouldBe(original);
    }

    [Theory(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - Render: Should keep the exact bytes for either way back to an earlier view")]
    [InlineData(true, "cl1.1234.revert.23.v.1", "CREATE VIEW V AS SELECT 1 AS x",
        "1:a71c5a43272cc544ef52733f5f336e5bf60fe5c12f8bbbc280b9e2dd8237139c")]
    [InlineData(false, "cl1.1234.undo.23.v.1", "DROP VIEW V\n;\nCREATE VIEW V AS SELECT 1 AS x",
        "1:6e173f20f2c29e6bec950db747b63eec48b51c6adcf73bbc83df30abea4a7360")]
    public void Render_RollbackOfRerun_ShouldPinTheNameAndSql(bool revert, string name, string sql, string checksum)
    {
        // Arrange
        var original = new SqlChangeRecord(1, 1, "v.1", "first", SqlChangeOutcome.Applied,
            "CREATE VIEW V AS SELECT 1 AS x", "DROP VIEW V", "Ada", "The first view");
        var latest = new SqlChangeRecord(23, 2, "v.1", "next", SqlChangeOutcome.Reapplied,
            "CREATE VIEW V AS SELECT 2 AS x", Previous: original);
        var undo = SqlChangeRollback.From(latest, 23);

        // Act
        var script = SqlChangeLogHistory.Render(undo.Step(1234, "v.1", revert));

        // Assert
        script.Name.ShouldBe(name);
        script.Sql.ShouldBe(sql + "\n;\n" +
            "INSERT INTO dbo.__cohesion_changes (position, run, id, author, comment, checksum, outcome, applied_at, body, rollback_body)\n" +
            $"SELECT COALESCE(MAX(position), 0) + 1, 1234, 'v.1', NULL, NULL, '{checksum}', 'RolledBack', CURRENT_TIMESTAMP, " +
            $"'{sql}', NULL\nFROM dbo.__cohesion_changes;\n");
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - Plan: Should coalesce only adjacent reruns and plan new work against the restored checksum")]
    public void Plan_InterleavedExecutions_ShouldUseFirstPositionOfEachGroup()
    {
        // Arrange
        var original = new SqlChangeRecord(1, 1, "v", "original", SqlChangeOutcome.Adopted, "SELECT 1");
        var second = new SqlChangeRecord(3, 2, "v", "second", SqlChangeOutcome.Reapplied, "SELECT 2", Previous: original);
        var third = new SqlChangeRecord(4, 3, "V", "third", SqlChangeOutcome.Reapplied, "SELECT 3", Previous: second);
        var builder = new SqlChangeLogBuilder();
        builder.ChangeSet("new").Sql("SELECT 4");
        builder.ChangeSet("v").Sql("SELECT 5").RunOnChange();
        builder.AllowRollback();
        var history = new SqlChangeLogHistory(new Dictionary<string, SqlChangeRecord>(StringComparer.OrdinalIgnoreCase)
        {
            ["v"] = new(6, 4, "v", SqlChangeChecksum.Compute("SELECT 5"), SqlChangeOutcome.Reapplied, "SELECT 5", Previous: third),
            ["a"] = new(2, 2, "a", "a", SqlChangeOutcome.Applied, "SELECT 6", "-- A"),
            ["b"] = new(5, 4, "b", "b", SqlChangeOutcome.Applied, "SELECT 7", "-- B")
        }, 4, null);

        // Act
        var plan = SqlChangeLogPlanner.Plan(builder.Build(), history);

        // Assert
        plan.Select(s => s.Name).ShouldBe(["cl1.5.revert.6.v", "cl1.5.undo.5.b", "cl1.5.revert.3.V",
            "cl1.5.undo.2.a", "cl1.5.apply.new", "cl1.5.apply.v"]);
        plan.Select(s => s.ChangeSet.Sql).ShouldBe(["SELECT 3", "-- B", "SELECT 1", "-- A", "SELECT 4", "SELECT 5"]);
        plan[^1].Outcome.ShouldBe(SqlChangeOutcome.Reapplied);
    }
}
