using System.Collections.Generic;
using System.Linq;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Types;

using Kind = Assimalign.Cohesion.Database.Sql.Schema.SqlSchemaMigrationOperationKind;

namespace Assimalign.Cohesion.Database.Sql.Schema.Tests;

public sealed class SqlSchemaKeyMigrationTests
{
    [Fact(DisplayName = "Cohesion Test [Sql.Schema] - A replaced key drops its foreign keys, then the key, then changes columns before the new key (#2266)")]
    public void PlanForScript_ReplaceKey_ShouldOrderForeignKeysKeyAndColumns()
    {
        // Arrange
        var current = Schema(true,
            Items(new("pk_items", ["id"]), idNullable: false, unique: false),
            Lines("id"), Notes());
        var desired = Schema(true,
            Items(new("pk_code", ["code"]), idNullable: true, unique: true),
            Lines("code"), Notes());
        var sql = new List<string>();

        // Act
        var plan = SqlSchemaMigrationPlanner.PlanForScript(current, desired, (_, text) => sql.Add(text));

        // Assert
        int At(string text)
        {
            int index = sql.IndexOf(text);
            index.ShouldBeGreaterThanOrEqualTo(0, text);
            return index;
        }
        int dropKey = At("ALTER TABLE dbo.items DROP CONSTRAINT pk_items;");
        int addKey = At("ALTER TABLE dbo.items ADD CONSTRAINT pk_code PRIMARY KEY (code);");
        int dropLine = At("ALTER TABLE dbo.lines DROP CONSTRAINT fk_item;");
        int dropNote = At("ALTER TABLE dbo.notes DROP CONSTRAINT fk_note;");
        int leaves = At("ALTER TABLE dbo.items ALTER COLUMN id INT NULL;");
        int joins = At("ALTER TABLE dbo.items ALTER COLUMN code INT NOT NULL;");
        int unique = At("CREATE UNIQUE INDEX ux_id ON dbo.items (id);");
        int addLine = sql.FindIndex(text => text.StartsWith("ALTER TABLE dbo.lines ADD CONSTRAINT fk_item FOREIGN KEY (item) REFERENCES dbo.items (code)"));
        int addNote = sql.FindIndex(text => text.StartsWith("ALTER TABLE dbo.notes ADD CONSTRAINT fk_note FOREIGN KEY (item) REFERENCES dbo.items (id)"));
        dropLine.ShouldBeLessThan(dropKey);
        dropNote.ShouldBeLessThan(dropKey);
        dropKey.ShouldBeLessThan(leaves);
        leaves.ShouldBeLessThan(addKey);
        joins.ShouldBeLessThan(addKey);
        addKey.ShouldBeLessThan(addLine);
        addKey.ShouldBeLessThan(addNote);
        unique.ShouldBeLessThan(addNote);
        sql.Count.ShouldBe(9);
        var drop = plan.Operations.Single(op => op.ObjectName == "pk_items");
        drop.Kind.ShouldBe(Kind.DropIndex);
        drop.ParentName.ShouldBe("items");
        drop.Safety.ShouldBe(SqlSchemaMigrationSafety.Destructive);
        plan.Operations.Single(op => op.Kind == Kind.AlterTable).Safety.ShouldBe(SqlSchemaMigrationSafety.Destructive);
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Schema] - A key renamed over the same columns is dropped and added again (#2266)")]
    public void PlanForScript_RenameKey_ShouldDropThenAdd()
    {
        // Arrange
        var current = Schema(true, Single(new("pk_old", ["id"])));
        var desired = Schema(true, Single(new("pk_new", ["id"])));
        var sql = new List<string>();

        // Act
        SqlSchemaMigrationPlanner.PlanForScript(current, desired, (_, text) => sql.Add(text));

        // Assert
        sql.ShouldBe(["ALTER TABLE dbo.items DROP CONSTRAINT pk_old;", "ALTER TABLE dbo.items ADD CONSTRAINT pk_new PRIMARY KEY (id);"]);
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Schema] - A key that goes away completely is one DROP CONSTRAINT (#2266)")]
    public void PlanForScript_RemoveKey_ShouldDropConstraintOnly()
    {
        // Arrange
        var current = Schema(true, Single(new("pk_items", ["id"])));
        var desired = Schema(true, Single(null));
        var sql = new List<string>();

        // Act
        var plan = SqlSchemaMigrationPlanner.PlanForScript(current, desired, (_, text) => sql.Add(text));

        // Assert
        sql.ShouldBe(["ALTER TABLE dbo.items DROP CONSTRAINT pk_items;"]);
        plan.Operations.ShouldHaveSingleItem().Kind.ShouldBe(Kind.DropIndex);
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Schema] - A key that goes away and leaves a nullable column is dropped before the column changes (#2266)")]
    public void PlanForScript_RemoveKeyAndRelaxColumn_ShouldDropKeyFirst()
    {
        // Arrange
        var current = Schema(true, Single(new("pk_items", ["id"])));
        var desired = Schema(true, new CompiledSchemaTable("items", "dbo",
            [new("id", DatabaseType.Int32, true), new("code", DatabaseType.Int32, true)], null, [], []));
        var sql = new List<string>();

        // Act
        SqlSchemaMigrationPlanner.PlanForScript(current, desired, (_, text) => sql.Add(text));

        // Assert
        sql.ShouldBe(["ALTER TABLE dbo.items DROP CONSTRAINT pk_items;", "ALTER TABLE dbo.items ALTER COLUMN id INT NULL;"]);
    }

    [Theory(DisplayName = "Cohesion Test [Sql.Schema] - Without the destructive opt-in a key change is refused and the text names the table and the key (#2266)")]
    [InlineData("replace", true)]
    [InlineData("replace", false)]
    [InlineData("remove", true)]
    [InlineData("remove", false)]
    [InlineData("add", true)]
    [InlineData("add", false)]
    public void Plan_KeyChangeWithoutOptIn_ShouldNameTableAndKey(string change, bool forScript)
    {
        // Arrange
        CompiledSchemaKey? before = change == "add" ? null : new("pk_items", ["id"]);
        CompiledSchemaKey? after = change switch { "replace" => new("pk_items", ["code"]), "remove" => null, _ => new("pk_items", ["id"]) };
        var current = Schema(false, Single(before));
        var desired = Schema(false, Single(after));

        // Act
        var failure = Should.Throw<SqlSchemaMigrationException>(() => forScript
            ? SqlSchemaMigrationPlanner.PlanForScript(current, desired)
            : SqlSchemaMigrationPlanner.Plan(current, desired));

        // Assert
        failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS03105");
        failure.Message.ShouldStartWith("Changing primary key 'pk_items' of table 'items' is a destructive migration step and was refused.");
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Schema] - A nullable column in an unchanged key needs no step when the document marks it NOT NULL (#2266)")]
    public void PlanForScript_KeyColumnDeclaredNotNull_ShouldBeEmpty()
    {
        // Arrange
        static CompiledSchemaTable Table(bool nullable) => new("items", "dbo",
            [new("id", DatabaseType.Int32, nullable), new("code", DatabaseType.Int32, true)], new("pk_items", ["id"]), [], []);

        // Act
        var plan = SqlSchemaMigrationPlanner.PlanForScript(Schema(false, Table(true)), Schema(false, Table(false)));

        // Assert
        plan.Operations.ShouldBeEmpty();
    }

    private static CompiledSchemaTable Single(CompiledSchemaKey? key)
        => new("items", "dbo", [new("id", DatabaseType.Int32, false), new("code", DatabaseType.Int32, true)], key, [], []);

    private static CompiledSchemaTable Items(CompiledSchemaKey key, bool idNullable, bool unique)
        => new("items", "dbo", [new("id", DatabaseType.Int32, idNullable), new("code", DatabaseType.Int32, true)], key,
            unique ? [new("ux_id", ["id"], true)] : [], []);

    private static CompiledSchemaTable Lines(string target)
        => new("lines", "dbo", [new("n", DatabaseType.Int32, false), new("item", DatabaseType.Int32, true)], new("pk_lines", ["n"]), [],
            [new("fk_item", CompiledSchemaConstraintKind.Reference, ["item"], "items", [target], ReferencedSchema: "dbo")]);

    private static CompiledSchemaTable Notes()
        => new("notes", "dbo", [new("n", DatabaseType.Int32, false), new("item", DatabaseType.Int32, true)], new("pk_notes", ["n"]), [],
            [new("fk_note", CompiledSchemaConstraintKind.Reference, ["item"], "items", ["id"], ReferencedSchema: "dbo")]);

    private static SqlCompiledSchema Schema(bool destructive, params CompiledSchemaTable[] tables)
        => new(SqlCompiledSchema.CurrentFormat, "app", destructive, [], tables, []);
}
