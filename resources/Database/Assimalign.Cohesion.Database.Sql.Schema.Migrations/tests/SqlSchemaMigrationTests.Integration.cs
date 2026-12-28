using System;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Database.Sql.Schema.Migrations.Tests;

public sealed partial class SqlSchemaMigrationTests
{
    [Fact(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - Script definitions and data survive schema changes and a separate Verify build")]
    public async Task BuildAsync_MixedDeclarations_ShouldKeepScriptObjectsAndOwnership()
    {
        // Arrange
        var first = SqlSchema.Create("app", db => db.Schema(s => s.Table("items", t =>
        {
            t.Column("Id").IntType().NotNull();
            t.Constraint("PK_items").PrimaryKey("Id");
        })));
        var next = SqlSchema.Create("app", db => db.Schema(s => s.Table("items", t =>
        {
            t.Column("Id").IntType().NotNull();
            t.Constraint("PK_items").PrimaryKey("Id");
            t.Column("Note").TextType();
            t.Index("IX_items_Note").BTree("Note");
        })));
        SqlDatabaseEngineBuilder Deploy(SqlSchema schema, bool upgrade)
            => Builder().AddDatabase("app", db =>
            {
                db.Script("prepare", """
                    CREATE DOMAIN positive AS INT CHECK (VALUE > 0);
                    CREATE FUNCTION inc(p INT) RETURNS INT IMMUTABLE RETURN p + 1;
                    CREATE TABLE "script.rows:one" (id positive);
                    """);
                db.Schema(schema);
                db.Script("seed", """
                    INSERT INTO items (Id) VALUES (inc(1));
                    CREATE INDEX script_ix ON items(Id);
                    INSERT INTO "script.rows:one" VALUES (3);
                    """);
                if (upgrade)
                {
                    db.Script("extend", """
                        ALTER TABLE "script.rows:one" ADD COLUMN other INT DEFAULT 5;
                        UPDATE items SET Note = 'upgraded';
                        """);
                }
            });
        await using (var seed = await Deploy(first, false).BuildAsync())
        { await ExecuteAsync(seed, "CREATE TABLE unrelated (id INT)"); }

        // Act
        await using (var upgrade = await Deploy(next, true).BuildAsync()) { }
        await using (var repeat = await Deploy(next, true).BuildAsync()) { }
        await using var current = await ApplyAsync(next, SqlProvisioningMode.Verify);

        // Assert
        (await ValuesAsync(current, revisions)).ShouldBe([first.Compile().Hash, next.Compile().Hash]);
        (await ValuesAsync(current, "SELECT Note FROM items WHERE Id = 2")).ShouldBe(["upgraded"]);
        (await ValuesAsync(current, """SELECT inc(id) + other FROM "script.rows:one" """)).ShouldBe([9]);
        (await ValuesAsync(current, tables)).ShouldContain("unrelated");
        (await ValuesAsync(current, indexes)).ShouldBe(["PK_items", "IX_items_Note", "script_ix"], ignoreOrder: true);
        foreach (string sql in new[] { "DROP TABLE items", "ALTER TABLE items DROP COLUMN Note",
            "DROP INDEX IX_items_Note ON items", "DROP INDEX script_ix ON items", "DROP FUNCTION inc(INT)" })
        {
            var locked = await Should.ThrowAsync<DatabaseObjectLockedException>(() => ExecuteAsync(current, sql));
            locked.OwningSchema.ShouldBe("app");
        }
        await ExecuteAsync(current, "DROP TABLE unrelated");
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - Immutable native CHECK calls rebind at startup")]
    public async Task BuildAsync_NativeCheck_ShouldEnforceAndRequireTheRegisteredSignature()
    {
        // Arrange
        var schema = SqlSchema.Create("app", db => db.Schema(s => s.Table("items", t =>
        {
            t.Column("Id").IntType().NotNull();
            t.Constraint("PK_items").PrimaryKey("Id");
            t.Constraint("ck_positive").Check("is_positive(Id)");
        })));
        SqlDatabaseEngineBuilder Registered()
        {
            var builder = Builder();
            builder.Functions.Add(SqlScalarFunction.Create("is_positive", static (int value) => value > 0,
                SqlFunctionVolatility.Immutable));
            return builder.AddDatabase(schema);
        }
        await using (var engine = await Registered().BuildAsync())
        { await ExecuteAsync(engine, "INSERT INTO items VALUES (1)"); }

        // Act
        var missing = await Should.ThrowAsync<DatabaseException>(() => ApplyAsync(schema));
        await using var reopened = await Registered().BuildAsync();
        var invalid = await Should.ThrowAsync<SqlConstraintViolationException>(() => ExecuteAsync(reopened, "INSERT INTO items VALUES (-1)"));

        // Assert
        missing.Diagnostics.ShouldContain(diagnostic => diagnostic.Code == "CS01009");
        missing.Message.ShouldContain("is_positive");
        invalid.ConstraintName.ShouldBe("ck_positive");
        (await ValuesAsync(reopened, "SELECT Id FROM items")).ShouldBe([1]);
        (await ValuesAsync(reopened, revisions)).ShouldBe([schema.Compile().Hash]);
    }

    [Theory(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - An application index survives unrelated schema evolution and reopen")]
    [InlineData("CREATE INDEX local_ix ON items(Id)")]
    [InlineData("CREATE UNIQUE INDEX local_ix ON items(Id)")]
    [InlineData("CREATE INDEX local_ix ON items(Id) INCLUDE (Note)")]
    [InlineData("CREATE INDEX local_ix ON items(Id) WHERE Id > 0")]
    public async Task BuildAsync_AdhocIndex_ShouldKeepItsDefinitionAndOwner(string ddl)
    {
        // Arrange
        static SqlSchema Declare(bool extra) => SqlSchema.Create("app", db =>
        {
            db.AllowDestructiveChanges();
            db.Schema(s =>
            {
                s.Table("items", t =>
                {
                    t.Column("Id").IntType().NotNull();
                    t.Column("Note").TextType();
                    if (extra) { t.Column("Count").IntType().NotNull().Default(5); }
                });
            });
        });
        var first = Declare(false);
        var next = Declare(true);
        await using (var seed = await ApplyAsync(first))
        {
            await ExecuteAsync(seed, "INSERT INTO items VALUES (1, 'kept')");
            await ExecuteAsync(seed, ddl);
        }

        // Act
        await using (var upgraded = await ApplyAsync(next)) { }
        await using var current = await ApplyAsync(next, SqlProvisioningMode.Verify);

        // Assert
        (await ValuesAsync(current, "SELECT Count FROM items WHERE Id = 1")).ShouldBe([5]);
        (await ValuesAsync(current, "SELECT Note FROM items WHERE Id = 1")).ShouldBe(["kept"]);
        (await ValuesAsync(current, "SELECT OWNER FROM COHESION_SCHEMA.OBJECT_OWNERSHIP WHERE OBJECT_NAME = 'local_ix'"))
            .ShouldBe(["Adhoc"]);
        await ExecuteAsync(current, "DROP INDEX local_ix ON items");
        (await ValuesAsync(current, indexes)).ShouldBeEmpty();
        (await ValuesAsync(current, revisions)).ShouldBe([first.Compile().Hash, next.Compile().Hash]);
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - Identifier case and nullable key declarations converge across builds")]
    public async Task BuildAsync_CaseOnlyChange_ShouldKeepTheNonnullableKeyAndOneRecordPerDocument()
    {
        // Arrange
        static SqlSchema Declare(string name) => SqlSchema.Create("app", db => db.Schema(s =>
            s.Table(name, t => { t.Column("Id").IntType(); t.Constraint($"PK_{name}").PrimaryKey("Id"); })));
        var first = Declare("items");
        var next = Declare("ITEMS");
        await using (var seed = await ApplyAsync(first))
        { await ExecuteAsync(seed, "INSERT INTO items VALUES (1)"); }

        // Act
        await using (var upgrade = await ApplyAsync(next)) { }
        await using var repeated = await ApplyAsync(next);

        // Assert
        first.Compile().Hash.ShouldNotBe(next.Compile().Hash);
        (await ValuesAsync(repeated, revisions)).ShouldBe([first.Compile().Hash, next.Compile().Hash]);
        (await ValuesAsync(repeated, "SELECT Id FROM items")).ShouldBe([1]);
        (await ValuesAsync(repeated, "SELECT IS_NULLABLE FROM INFORMATION_SCHEMA.COLUMNS WHERE LOWER(TABLE_NAME) = 'items'"))
            .ShouldBe(["NO"]);
    }

    [Theory(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - A dependent view blocks a drop until the same transition can resume")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BuildAsync_DependentView_ShouldKeepTheSourceUntilRepair(bool dropTable)
    {
        // Arrange
        var source = SqlSchema.Create("app", db => db.Schema(s => s.Table("items", t =>
        {
            t.Column("Id").IntType().NotNull();
            t.Column("Val").IntType().NotNull();
        })));
        var target = SqlSchema.Create("app", db =>
        {
            db.AllowDestructiveChanges();
            db.Schema(s =>
            {
                if (!dropTable) { s.Table("items", t => t.Column("Id").IntType().NotNull()); }
            });
        });
        await using (var seed = await ApplyAsync(source))
        {
            await ExecuteAsync(seed, "INSERT INTO items VALUES (1, 4)");
            await ExecuteAsync(seed, "CREATE VIEW dependent AS SELECT Val FROM items");
        }

        // Act
        var failure = await Should.ThrowAsync<DatabaseException>(() => ApplyAsync(target));

        // Assert
        failure.Message.ShouldContain("dependent");
        await using (var repair = await Builder().BuildAsync())
        {
            (await ValuesAsync(repair, revisions)).ShouldBe([source.Compile().Hash]);
            (await ValuesAsync(repair, "SELECT Val FROM dependent")).ShouldBe([4]);
            await ExecuteAsync(repair, "DROP VIEW dependent");
        }
        await using var current = await ApplyAsync(target);
        (await ValuesAsync(current, revisions)).ShouldBe([source.Compile().Hash, target.Compile().Hash]);
        if (dropTable) { (await ValuesAsync(current, tables)).ShouldNotContain("items"); }
        else { (await ValuesAsync(current, columns)).ShouldBe(["Id"]); }
    }

    [Theory(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - A generated column added by a script still computes after index publication")]
    [InlineData("STORED")]
    [InlineData("VIRTUAL")]
    public async Task BuildAsync_ScriptGeneratedColumn_ShouldSurviveAddingAnIndex(string storage)
    {
        // Arrange
        static SqlSchema Declare(bool indexed) => SqlSchema.Create("app", db => db.Schema(s => s.Table("items", t =>
        {
            t.Column("Id").IntType().NotNull();
            t.Column("Val").IntType().NotNull();
            if (indexed) { t.Index("IX_items_Val").BTree("Val"); }
        })));
        var source = Declare(false);
        var target = Declare(true);
        await using (var initial = await ApplyAsync(source))
        { await ExecuteAsync(initial, "INSERT INTO items VALUES (1, 4)"); }
        string expression = storage == "VIRTUAL" ? "Val + 1" : "bump(Val)";
        var builder = Builder().AddDatabase("app", db => db.Script("generate", $"""
            CREATE FUNCTION bump(x INT) RETURNS INT IMMUTABLE RETURN x + 1;
            ALTER TABLE items ADD g INT GENERATED ALWAYS AS ({expression}) {storage};
            """));
        await using (var extend = await builder.BuildAsync())
        { (await ValuesAsync(extend, "SELECT g FROM items")).ShouldBe([5]); }

        // Act
        await using (var upgraded = await ApplyAsync(target)) { }
        await using var current = await ApplyAsync(target, SqlProvisioningMode.Verify);
        await ExecuteAsync(current, "INSERT INTO items (Id, Val) VALUES (2, 7)");

        // Assert
        (await ValuesAsync(current, "SELECT g FROM items ORDER BY Id")).ShouldBe([5, 8]);
        (await ValuesAsync(current, indexes)).ShouldBe(["IX_items_Val"]);
        (await ValuesAsync(current, revisions)).ShouldBe([source.Compile().Hash, target.Compile().Hash]);
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - Cancelling a real check allows a fresh build to finish the same transition")]
    public async Task BuildAsync_CancelDuringCheck_ShouldResumeWithoutDuplicatingHistory()
    {
        // Arrange
        var initial = SqlSchema.Create("app", db => db.Schema(s => s.Table("items", t =>
        {
            t.Column("Id").IntType().NotNull();
            t.Constraint("PK_items").PrimaryKey("Id");
        })));
        var target = SqlSchema.Create("app", db => db.Schema(s => s.Table("items", t =>
        {
            t.Column("Id").IntType().NotNull();
            t.Constraint("PK_items").PrimaryKey("Id");
            t.Column("Note").TextType();
            t.Constraint("positive").Check("probe(Id)");
        })));
        await using (var seed = await ApplyAsync(initial))
        { await ExecuteAsync(seed, "INSERT INTO items VALUES (1), (2), (3)"); }
        using var cancellation = new CancellationTokenSource();
        SqlDatabaseEngineBuilder Deploy(bool cancel)
        {
            var builder = Builder();
            builder.Functions.Add(SqlScalarFunction.Create("probe", (int value) =>
            {
                if (cancel) { cancellation.Cancel(); }
                return value > 0;
            }, SqlFunctionVolatility.Immutable));
            return builder.AddDatabase(target);
        }

        // Act
        await Should.ThrowAsync<OperationCanceledException>(async () => await Deploy(true).BuildAsync(cancellation.Token));
        await using (var inspected = await Builder().BuildAsync())
        {
            (await ValuesAsync(inspected, columns)).ShouldBe(["Id", "Note"]);
            (await ValuesAsync(inspected, revisions)).ShouldBe([initial.Compile().Hash]);
        }
        await using var resumed = await Deploy(false).BuildAsync();

        // Assert
        (await ValuesAsync(resumed, revisions)).ShouldBe([initial.Compile().Hash, target.Compile().Hash]);
        (await ValuesAsync(resumed, "SELECT Id FROM items ORDER BY Id")).ShouldBe([1, 2, 3]);
        var refused = await Should.ThrowAsync<SqlConstraintViolationException>(() =>
            ExecuteAsync(resumed, "INSERT INTO items (Id) VALUES (-1)"));
        refused.ConstraintName.ShouldBe("positive");
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - TRUNCATE replaces data without changing ownership or the verified record")]
    public async Task BuildAsync_TruncatedTable_ShouldKeepTheDeclaredDefinition()
    {
        // Arrange
        var schema = SqlSchema.Create("app", db => db.Schema(s => s.Table("items", t => t.Column("Id").IntType())));
        await using (var engine = await ApplyAsync(schema))
        {
            await ExecuteAsync(engine, "INSERT INTO items VALUES (1)");
            await ExecuteAsync(engine, "TRUNCATE items");
        }

        // Act
        await using var verified = await ApplyAsync(schema, SqlProvisioningMode.Verify);

        // Assert
        (await ValuesAsync(verified, revisions)).ShouldBe([schema.Compile().Hash]);
        (await ValuesAsync(verified, columns)).ShouldBe(["Id"]);
        (await ValuesAsync(verified, "SELECT Id FROM items")).ShouldBeEmpty();
        var blocked = await Should.ThrowAsync<DatabaseObjectLockedException>(() => ExecuteAsync(verified, "DROP TABLE items"));
        blocked.OwningSchema.ShouldBe("app");
    }
}
