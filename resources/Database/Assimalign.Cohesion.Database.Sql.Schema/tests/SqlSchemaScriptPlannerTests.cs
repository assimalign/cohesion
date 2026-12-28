using System;
using System.Collections.Generic;
using System.Linq;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Types;

using Kind = Assimalign.Cohesion.Database.Sql.Schema.SqlSchemaMigrationOperationKind;

namespace Assimalign.Cohesion.Database.Sql.Schema.Tests;

public sealed class SqlSchemaScriptPlannerTests
{
    [Fact(DisplayName = "Cohesion Test [Sql.Schema] - Runtime ordering preserves physical columns and relative append order")]
    public void PlanForScript_InsertedColumns_ShouldKeepRequiredAndNullableAdditionsInOrder()
    {
        // Arrange
        CompiledSchemaColumn id = new("id", DatabaseType.Int32, false);
        CompiledSchemaColumn note = new("note", DatabaseType.String, true);
        var source = Schema(Table([id, note]));
        var orderOnly = Schema(Table([note, id]));
        var desired = Schema(Table([note, new("first_added", DatabaseType.Int32, false, DefaultLiteral: "7"),
            new("second_added", DatabaseType.String, true), id]));

        // Act
        var plan = SqlSchemaMigrationPlanner.PlanForScript(source, desired);

        // Assert
        plan.Operations.Select(op => op.ObjectName).ShouldBe(["first_added", "second_added"]);
        SqlSchemaMigrationPlanner.PlanForScript(source, orderOnly).IsEmpty.ShouldBeTrue();
        SqlSchemaMigrationPlanner.Plan(source, orderOnly).Operations.ShouldHaveSingleItem().Kind.ShouldBe(Kind.AlterTable);
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Schema] - Named keys, domain DDL and directed indexes have stable SQL")]
    public void PlanForScript_InitialCreate_ShouldRenderPortableDdl()
    {
        // Arrange
        var desired = new SqlCompiledSchema(SqlCompiledSchema.CurrentFormat, "app", true,
            [new("amount_type", DatabaseType.Decimal, 9, 2)],
            [new("items", "dbo", [new("a", DatabaseType.Int32, false), new("b", DatabaseType.Int32, false)],
                new("pk_items", ["a", "b"]),
                [new("ordered", ["b", "a"], true, "b > 0",
                    [CompiledSchemaIndexKeyOrder.DescendingNullsFirst, CompiledSchemaIndexKeyOrder.AscendingNullsLast])], [])], []);
        var statements = new List<string>();

        // Act
        SqlSchemaMigrationPlanner.PlanForScript(null, desired, (_, sql) => statements.Add(sql));

        // Assert
        statements[0].ShouldBe("CREATE DOMAIN amount_type AS DECIMAL(9,2);");
        statements[1].ShouldBe("CREATE TABLE dbo.items (a INT NOT NULL, b INT NOT NULL, CONSTRAINT pk_items PRIMARY KEY (a, b));");
        statements[2].ShouldContain("b DESC NULLS FIRST, a NULLS LAST");
        statements[2].ShouldContain(" WHERE ");
        var drop = new List<string>();
        SqlSchemaMigrationPlanner.PlanForScript(desired, Schema(), (_, sql) => drop.Add(sql));
        drop.ShouldBe(["DROP TABLE dbo.items;", "DROP DOMAIN amount_type;"]);
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Schema] - Independent additions precede retype dependencies and intentional removals")]
    public void PlanForScript_ForeignKey_ShouldOrderDropsAndRebuildDependencies()
    {
        // Arrange
        var old = Model(DatabaseType.Int32, false);
        var desired = Model(DatabaseType.Int64, true);
        var sql = new List<string>();

        // Act
        var plan = SqlSchemaMigrationPlanner.PlanForScript(old, desired, (_, text) => sql.Add(text));

        // Assert
        plan.Operations.Select(op => op.Kind).ShouldBe([Kind.AddTable, Kind.AddColumn, Kind.AddConstraint,
            Kind.DropConstraint, Kind.AlterColumn, Kind.AlterColumn, Kind.AddConstraint, Kind.DropIndex, Kind.DropColumn, Kind.DropTable]);
        sql[3].ShouldContain("DROP CONSTRAINT fk_child");
        sql[4].ShouldContain("TYPE BIGINT");
        sql[5].ShouldContain("TYPE BIGINT");
        sql[6].ShouldContain("ADD CONSTRAINT fk_child FOREIGN KEY");
        sql[6].ShouldContain("ON DELETE CASCADE ON UPDATE RESTRICT");

        static SqlCompiledSchema Model(DatabaseType type, bool next)
        {
            var parent = new CompiledSchemaTable("parent", "dbo", [new("id", type, false)], new("pk", ["id"]), [], []);
            var child = new CompiledSchemaTable("child", "dbo", [new("pid", type, false),
                new(next ? "new_column" : "obsolete", DatabaseType.String, true)], null,
                next ? [] : [new("obsolete_ix", ["obsolete"])],
                [new("fk_child", CompiledSchemaConstraintKind.Reference, ["pid"], "parent", ["id"],
                    OnDelete: CompiledSchemaReferentialAction.Cascade, OnUpdate: CompiledSchemaReferentialAction.Restrict, ReferencedSchema: "dbo")]);
            var other = new CompiledSchemaTable(next ? "fresh" : "obsolete_table", "dbo", [new("n", DatabaseType.Int32, false)],
                null, [], next ? [new("positive", CompiledSchemaConstraintKind.Check, [], null, [], new("n > 0"))] : []);
            return Schema(parent, child, other);
        }
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Schema] - An unchanged FK is suspended across unique index replacement")]
    public void PlanForScript_ReplaceUniqueIndex_ShouldRebindForeignKey()
    {
        // Arrange
        var child = new CompiledSchemaTable("child", "dbo", [new("pid", DatabaseType.Int32, false)], null, [],
            [new("fk_child", CompiledSchemaConstraintKind.Reference, ["pid"], "parent", ["id"], ReferencedSchema: "dbo")]);
        static CompiledSchemaTable Parent(CompiledSchemaIndexKeyOrder order) =>
            new("parent", "dbo", [new("id", DatabaseType.Int32, false)], null, [new("ux", ["id"], true, KeyOrders: [order])], []);

        // Act
        var plan = SqlSchemaMigrationPlanner.PlanForScript(Schema(Parent(default), child),
            Schema(Parent(CompiledSchemaIndexKeyOrder.DescendingNullsLast), child));

        // Assert
        plan.Operations.Select(op => op.Kind).ShouldBe([Kind.DropConstraint, Kind.DropIndex, Kind.AddIndex, Kind.AddConstraint]);
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Schema] - A late rendering refusal exposes no partial output")]
    public void PlanForScript_MissingCast_ShouldNotEmitValidEarlierSteps()
    {
        // Arrange
        var source = Schema(Table([new("day", DatabaseType.Int32, true)]));
        var desired = Schema(Table([new("day", DatabaseType.Date, true), new("note", DatabaseType.String, true)]));
        int emitted = 0;

        // Act
        var failure = Should.Throw<SqlSchemaMigrationException>(() =>
            SqlSchemaMigrationPlanner.PlanForScript(source, desired, (_, _) => emitted++));

        // Assert
        emitted.ShouldBe(0);
        failure.Diagnostics[0].Code.ShouldBe("CS02064");
        failure.Message.ShouldContain("items.day");
    }

    private static CompiledSchemaTable Table(CompiledSchemaColumn[] columns) => new("items", "dbo", columns, null, [], []);
    private static SqlCompiledSchema Schema(params CompiledSchemaTable[] tables)
        => new(SqlCompiledSchema.CurrentFormat, "app", true, [], tables, []);
}
