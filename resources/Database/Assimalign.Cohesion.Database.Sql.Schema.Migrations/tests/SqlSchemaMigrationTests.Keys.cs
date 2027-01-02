using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Schema.Migrations.Tests;

public sealed partial class SqlSchemaMigrationTests
{
    private const string keys = "SELECT DISTINCT INDEX_NAME FROM COHESION_SCHEMA.INDEXES WHERE IS_PRIMARY_KEY = 'YES' " +
        "AND TABLE_NAME <> '__cohesion_schema' AND TABLE_NAME <> '__cohesion_changes' ORDER BY INDEX_NAME";

    [Fact(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - A key renamed over the same columns is dropped and added again across reopen (#2266)")]
    public async Task BuildAsync_RenameKey_ShouldPublishTheNewName()
    {
        // Arrange
        var first = KeyDocument(new("pk_old", ["id"]));
        var second = KeyDocument(new("pk_new", ["id"]));
        await using (var seed = await ApplyDocumentAsync(first))
        { await ExecuteAsync(seed, "INSERT INTO items VALUES (1, 10), (2, 20)"); }

        // Act
        await using (var migrated = await ApplyDocumentAsync(second, first)) { }
        await using var current = await ApplyDocumentAsync(second, first);

        // Assert
        (await ValuesAsync(current, keys)).ShouldBe(["pk_new"]);
        var duplicate = await Should.ThrowAsync<SqlConstraintViolationException>(() => ExecuteAsync(current, "INSERT INTO items VALUES (1, 30)"));
        duplicate.ConstraintName.ShouldBe("pk_new");
        (await ValuesAsync(current, "SELECT code FROM items ORDER BY id")).ShouldBe([10, 20]);
        (await ValuesAsync(current, revisions)).ShouldBe([first.Hash, second.Hash]);
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - A key that goes away completely leaves its columns NOT NULL as declared (#2266)")]
    public async Task BuildAsync_RemoveKey_ShouldAllowDuplicates()
    {
        // Arrange
        var first = KeyDocument(new("pk_items", ["id"]));
        var second = KeyDocument(null);
        await using (var seed = await ApplyDocumentAsync(first))
        { await ExecuteAsync(seed, "INSERT INTO items VALUES (1, 10)"); }

        // Act
        await using var current = await ApplyDocumentAsync(second, first);

        // Assert
        (await ValuesAsync(current, keys)).ShouldBeEmpty();
        await ExecuteAsync(current, "INSERT INTO items VALUES (1, 11)");
        await Should.ThrowAsync<DatabaseException>(() => ExecuteAsync(current, "INSERT INTO items VALUES (NULL, 12)"));
        (await ValuesAsync(current, "SELECT code FROM items ORDER BY code")).ShouldBe([10, 11]);
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - A replaced key makes its old column nullable only after the old key is gone (#2266)")]
    public async Task BuildAsync_ReplaceKeyAndRelaxOldColumn_ShouldMoveTheKey()
    {
        // Arrange
        var first = KeyDocument(new("pk_items", ["id"]));
        var second = KeyDocument(new("pk_code", ["code"]), idNullable: true);
        await using (var seed = await ApplyDocumentAsync(first))
        { await ExecuteAsync(seed, "INSERT INTO items VALUES (1, 10), (2, 20)"); }

        // Act
        await using var current = await ApplyDocumentAsync(second, first);

        // Assert
        (await ValuesAsync(current, keys)).ShouldBe(["pk_code"]);
        await ExecuteAsync(current, "INSERT INTO items VALUES (NULL, 30), (1, 40)");
        var duplicate = await Should.ThrowAsync<SqlConstraintViolationException>(() => ExecuteAsync(current, "INSERT INTO items VALUES (5, 10)"));
        duplicate.ConstraintName.ShouldBe("pk_code");
        await Should.ThrowAsync<DatabaseException>(() => ExecuteAsync(current, "INSERT INTO items VALUES (6, NULL)"));
        (await ValuesAsync(current, "SELECT IS_NULLABLE FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_NAME = 'items' ORDER BY ORDINAL_POSITION"))
            .ShouldBe(["YES", "NO"]);
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - A key a self-reference uses is replaced and the reference is enforced again (#2266)")]
    public async Task BuildAsync_ReplaceSelfReferencedKey_ShouldRebindTheReference()
    {
        // Arrange
        static SqlCompiledSchema Declare(string key) => new(SqlCompiledSchema.CurrentFormat, "app", true, [],
            [new("items", "dbo", [new("id", DatabaseType.Int32, false), new("parent", DatabaseType.Int32, true)],
                new(key, ["id"]), [], [new("fk_parent", CompiledSchemaConstraintKind.Reference, ["parent"], "items", ["id"], ReferencedSchema: "dbo")])], []);
        var first = Declare("pk_old");
        var second = Declare("pk_new");
        await using (var seed = await ApplyDocumentAsync(first))
        { await ExecuteAsync(seed, "INSERT INTO items VALUES (1, NULL), (2, 1)"); }

        // Act
        await using var current = await ApplyDocumentAsync(second, first);

        // Assert
        (await ValuesAsync(current, keys)).ShouldBe(["pk_new"]);
        var orphan = await Should.ThrowAsync<SqlConstraintViolationException>(() => ExecuteAsync(current, "INSERT INTO items VALUES (3, 99)"));
        orphan.ConstraintName.ShouldBe("fk_parent");
        await Should.ThrowAsync<SqlConstraintViolationException>(() => ExecuteAsync(current, "DELETE FROM items WHERE id = 1"));
        (await ValuesAsync(current, revisions)).ShouldBe([first.Hash, second.Hash]);
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - Two tables whose foreign keys reference each other's keys replace both keys (#2266)")]
    public async Task BuildAsync_ReplaceKeysOfReferenceCycle_ShouldRebindBothReferences()
    {
        // Arrange
        static SqlCompiledSchema Declare(string suffix) => new(SqlCompiledSchema.CurrentFormat, "app", true, [],
        [
            new("a", "dbo", [new("id", DatabaseType.Int32, false), new("b_id", DatabaseType.Int32, true)], new("pk_a" + suffix, ["id"]), [],
                [new("fk_ab", CompiledSchemaConstraintKind.Reference, ["b_id"], "b", ["id"], ReferencedSchema: "dbo")]),
            new("b", "dbo", [new("id", DatabaseType.Int32, false), new("a_id", DatabaseType.Int32, true)], new("pk_b" + suffix, ["id"]), [],
                [new("fk_ba", CompiledSchemaConstraintKind.Reference, ["a_id"], "a", ["id"], ReferencedSchema: "dbo")]),
        ], []);
        var first = Declare("");
        var second = Declare("_new");
        await using (var seed = await ApplyDocumentAsync(first))
        {
            await ExecuteAsync(seed, "INSERT INTO a VALUES (1, NULL)");
            await ExecuteAsync(seed, "INSERT INTO b VALUES (1, 1)");
            await ExecuteAsync(seed, "UPDATE a SET b_id = 1");
        }

        // Act
        await using var current = await ApplyDocumentAsync(second, first);

        // Assert
        (await ValuesAsync(current, keys)).ShouldBe(["pk_a_new", "pk_b_new"]);
        (await Should.ThrowAsync<SqlConstraintViolationException>(() => ExecuteAsync(current, "INSERT INTO a VALUES (2, 99)")))
            .ConstraintName.ShouldBe("fk_ab");
        (await Should.ThrowAsync<SqlConstraintViolationException>(() => ExecuteAsync(current, "INSERT INTO b VALUES (2, 99)")))
            .ConstraintName.ShouldBe("fk_ba");
        (await ValuesAsync(current, revisions)).ShouldBe([first.Hash, second.Hash]);
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - A new key that meets NULL and duplicate values runs to the end after the data is corrected (#2266)")]
    public async Task BuildAsync_ReplaceKeyOverBadData_ShouldResumeAfterRepair()
    {
        // Arrange
        var source = SqlSchema.Create("app", db => db.Schema(s => s.Table("items", t =>
        {
            t.Column("Id").IntType().NotNull();
            t.Constraint("PK_items").PrimaryKey("Id");
            t.Column("Note").TextType();
        })));
        var target = SqlSchema.Create("app", db =>
        {
            db.AllowDestructiveChanges();
            db.Schema(s =>
            {
                s.Table("items", t =>
                {
                    t.Column("Id").IntType().NotNull();
                    t.Column("Note").TextType();
                    t.Constraint("PK_items").PrimaryKey("Note");
                });
            });
        });
        await using (var initial = await ApplyAsync(source))
        { await ExecuteAsync(initial, "INSERT INTO items VALUES (1, 'a'), (2, 'a'), (3, NULL)"); }
        const string nullable = "SELECT IS_NULLABLE FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_NAME = 'items' ORDER BY ORDINAL_POSITION";

        // Act
        await Should.ThrowAsync<DatabaseException>(() => ApplyAsync(target));
        await using (var repair = await Builder().BuildAsync())
        {
            // The old key is gone and the NULL stopped the column change.
            (await ValuesAsync(repair, keys)).ShouldBeEmpty();
            (await ValuesAsync(repair, nullable)).ShouldBe(["NO", "YES"]);
            await ExecuteAsync(repair, "UPDATE items SET Note = 'c' WHERE Id = 3");
        }
        var duplicate = await Should.ThrowAsync<SqlScriptException>(() => ApplyAsync(target));
        duplicate.InnerException.ShouldBeOfType<SqlConstraintViolationException>().ConstraintName.ShouldBe("PK_items");
        await using (var repair = await Builder().BuildAsync())
        {
            // The column change committed and the duplicate stopped the new key.
            (await ValuesAsync(repair, keys)).ShouldBeEmpty();
            (await ValuesAsync(repair, nullable)).ShouldBe(["NO", "NO"]);
            (await ValuesAsync(repair, revisions)).ShouldBe([source.Compile().Hash]);
            await ExecuteAsync(repair, "UPDATE items SET Note = 'b' WHERE Id = 2");
        }
        await using var resumed = await ApplyAsync(target);

        // Assert
        (await ValuesAsync(resumed, keys)).ShouldBe(["PK_items"]);
        (await ValuesAsync(resumed, revisions)).ShouldBe([source.Compile().Hash, target.Compile().Hash]);
        await Should.ThrowAsync<SqlConstraintViolationException>(() => ExecuteAsync(resumed, "INSERT INTO items VALUES (4, 'a')"));
        await ExecuteAsync(resumed, "INSERT INTO items VALUES (1, 'z')");
        (await ValuesAsync(resumed, "SELECT Note FROM items ORDER BY Note")).ShouldBe(["a", "b", "c", "z"]);
    }

    private static SqlCompiledSchema KeyDocument(CompiledSchemaKey? key, bool idNullable = false)
        => new(SqlCompiledSchema.CurrentFormat, "app", true, [],
            [new("items", "dbo", [new("id", DatabaseType.Int32, idNullable), new("code", DatabaseType.Int32, true)], key, [], [])], []);
}
