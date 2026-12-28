using System;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Database.Sql.Schema.Migrations.Tests;

public sealed partial class SqlSchemaMigrationTests
{
    [Theory(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - Declared table and index retain script ownership after restart")]
    [InlineData("DROP TABLE items", "items", "DROP TABLE")]
    [InlineData("DROP TABLE IF EXISTS items", "items", "DROP TABLE")]
    [InlineData("ALTER TABLE items ADD COLUMN extra TEXT", "items", "ALTER TABLE ADD COLUMN")]
    [InlineData("ALTER TABLE items DROP COLUMN Note", "items", "ALTER TABLE DROP COLUMN")]
    [InlineData("DROP INDEX IX_items_Id ON items", "IX_items_Id", "DROP INDEX")]
    [InlineData("DROP INDEX IF EXISTS IX_items_Id ON items", "IX_items_Id", "DROP INDEX")]
    public async Task SchemaOwnedObjects_ShouldRejectSessionDdl(string statement, string objectName, string operation)
    {
        // Arrange
        var schema = IndexedItems();
        await using (var first = await ApplyAsync(schema)) { }
        await using var engine = await ApplyAsync(schema);

        // Act
        var locked = await Should.ThrowAsync<DatabaseObjectLockedException>(() => ExecuteAsync(engine, statement));

        // Assert
        locked.ObjectName.ShouldBe(objectName);
        locked.OwningSchema.ShouldBe("app");
        locked.Operation.ShouldBe(operation);
        locked.Message.ShouldContain(objectName);
        locked.Message.ShouldContain("app");
        locked.Message.ShouldContain(operation);
        await AssertIndexedItemsAsync(engine, schema);
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - Physical rewrite retains ownership and verifies the same document")]
    public async Task RewriteTableAsync_SchemaOwnedTable_ShouldPreserveAppliedState()
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var schema = IndexedItems();
        await using (var engine = await ApplyAsync(schema))
        {
            await ExecuteAsync(engine, "INSERT INTO items VALUES (1, 'kept')");
            var database = await engine.OpenDatabaseAsync("app", timeout.Token);

            // Act
            await database.RewriteTableAsync("dbo", "items", timeout.Token);
        }

        // Assert
        await using var reopened = await ApplyAsync(schema, SqlProvisioningMode.Verify);
        await AssertIndexedItemsAsync(reopened, schema);
        (await ValuesAsync(reopened, "SELECT Note FROM items WHERE Id = 1")).ShouldBe(["kept"]);
    }

    private static SqlSchema IndexedItems() => SqlSchema.Create("app", db => db.Schema(declaration =>
        declaration.Table("items", table =>
        {
            table.Column("Id").IntType().NotNull();
            table.Column("Note").TextType();
            table.Index("IX_items_Id").BTree("Id");
        })));

    private static async Task AssertIndexedItemsAsync(SqlDatabaseEngine engine, SqlSchema schema)
    {
        (await ValuesAsync(engine, columns)).ShouldBe(["Id", "Note"]);
        (await ValuesAsync(engine, indexes)).ShouldBe(["IX_items_Id"]);
        (await ValuesAsync(engine, """
            SELECT OBJECT_NAME FROM COHESION_SCHEMA.OBJECT_OWNERSHIP
            WHERE TABLE_NAME = 'items' AND OWNER = 'Schema' AND OWNING_SCHEMA = 'app'
            """)).ShouldBe(["items", "IX_items_Id"], ignoreOrder: true);
        (await ValuesAsync(engine, revisions)).ShouldBe([schema.Compile().Hash]);
    }
}
