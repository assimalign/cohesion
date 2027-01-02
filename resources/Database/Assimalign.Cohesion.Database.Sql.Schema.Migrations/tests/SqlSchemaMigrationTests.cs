using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Schema.Migrations.Tests;

public sealed partial class SqlSchemaMigrationTests : IDisposable
{
    private readonly string _path = Directory.CreateTempSubdirectory("cohesion-schema-").FullName;

    public void Dispose() => Directory.Delete(_path, true);

    private SqlDatabaseEngineBuilder Builder()
    {
        var builder = SqlDatabaseEngine.CreateBuilder("migrations");
        builder.Options.RootPath = _path;
        return builder;
    }

    private async Task<SqlDatabaseEngine> ApplyAsync(SqlSchema schema, SqlProvisioningMode mode = SqlProvisioningMode.Apply)
    {
        var builder = Builder().AddDatabase("app", database =>
        {
            database.Schema(schema).ShouldBeSameAs(database);
            database.Provisioning = mode;
        });
        return await builder.BuildAsync();
    }

    private static async Task<List<object?>> ValuesAsync(SqlDatabaseEngine engine, string sql, string name = "app")
    {
        var database = await engine.OpenDatabaseAsync(name);
        await using var session = await database.CreateSessionAsync();
        await using var result = (DatabaseResultSet)await session.ExecuteAsync(sql);
        var values = new List<object?>();
        await foreach (var row in result.GetRowsAsync()) { values.Add(row.GetValue(0)); }
        return values;
    }

    private static async Task ExecuteAsync(SqlDatabaseEngine engine, string sql)
    {
        var database = await engine.OpenDatabaseAsync("app");
        await using var session = await database.CreateSessionAsync();
        await session.ExecuteAsync(sql);
    }

    private const string revisions = "SELECT digest FROM dbo.__cohesion_schema WHERE part = 0 ORDER BY revision";
    private const string tables = "SELECT TABLE_NAME FROM INFORMATION_SCHEMA.TABLES WHERE TABLE_SCHEMA = 'dbo' ORDER BY TABLE_NAME";
    private const string columns = "SELECT COLUMN_NAME FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_NAME = 'items' ORDER BY ORDINAL_POSITION";
    private const string indexes = "SELECT INDEX_NAME FROM COHESION_SCHEMA.INDEXES WHERE TABLE_NAME = 'items' ORDER BY INDEX_NAME";

    [Fact(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - Independent schemas use the database and engine extension forms")]
    public async Task AddDatabase_TwoSchemas_ShouldApplyIndependentScripts()
    {
        // Arrange
        var builder = Builder();
        var schema = SqlSchema.Create("app", db => db.Schema(s => s.Table("items", t =>
        {
            t.Column("Id").IntType().NotNull();
            t.Constraint("PK_items").PrimaryKey("Id");
        })));
        builder.AddDatabase(schema).ShouldBeSameAs(builder);
        builder.AddDatabase("other", db => db.Schema(s => s.Table("other_items", t =>
        {
            t.Column("Id").IntType().NotNull();
            t.Constraint("PK_other_items").PrimaryKey("Id");
        })));

        // Act
        await using var engine = await builder.BuildAsync();

        // Assert
        (await ValuesAsync(engine, revisions)).ShouldBe([schema.Compile().Hash]);
        (await ValuesAsync(engine, indexes)).ShouldBe(["PK_items"]);
        (await ValuesAsync(engine, tables)).ShouldBe(["__cohesion_schema", "__cohesion_changes", "items"], ignoreOrder: true);
        (await ValuesAsync(engine, tables, "other")).ShouldBe(["__cohesion_schema", "__cohesion_changes", "other_items"], ignoreOrder: true);
        (await ValuesAsync(engine, "SELECT OWNER FROM COHESION_SCHEMA.OBJECT_OWNERSHIP WHERE OBJECT_NAME='__cohesion_schema' AND OBJECT_TYPE='TABLE'"))
            .ShouldBe(["Schema"]);
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - Add and drop columns, indexes and tables on repeated transitions")]
    public async Task BuildAsync_RepeatedTransition_ShouldUseDifferentReceiptsAndKeepOldRows()
    {
        // Arrange
        var first = SqlSchema.Create("app", db =>
        {
            db.AllowDestructiveChanges();
            db.Schema(schema =>
            {
                schema.Table("items", t =>
                {
                    t.Column("Id").IntType().NotNull();
                    t.Constraint("PK_items").PrimaryKey("Id");
                });
            });
        });
        var second = SqlSchema.Create("app", db =>
        {
            db.AllowDestructiveChanges();
            db.Schema(schema =>
            {
                schema.Table("items", t =>
                {
                    t.Column("Id").IntType().NotNull();
                    t.Constraint("PK_items").PrimaryKey("Id");
                    t.Column("Note").TextType();
                    t.Index("IX_items_Note").BTree("Note");
                    t.Column("Count").IntType().NotNull().Default(7);
                    t.Constraint("positive").Check("Count > 0");
                });
                schema.Table("extras", t =>
                {
                    t.Column("Id").IntType().NotNull();
                    t.Constraint("PK_extras").PrimaryKey("Id");
                });
            });
        });
        await using (var engine = await ApplyAsync(first))
        { await ExecuteAsync(engine, "INSERT INTO items (Id) VALUES (9)"); }

        // Act
        await using (var engine = await ApplyAsync(second))
        {
            (await ValuesAsync(engine, "SELECT Count FROM items")).ShouldBe([7]);
            (await ValuesAsync(engine, indexes)).ShouldContain("IX_items_Note");
            (await ValuesAsync(engine, tables)).ShouldContain("extras");
        }
        await using (var engine = await ApplyAsync(first))
        {
            (await ValuesAsync(engine, columns)).ShouldBe(["Id"]);
            (await ValuesAsync(engine, indexes)).ShouldBe(["PK_items"]);
            (await ValuesAsync(engine, tables)).ShouldNotContain("extras");
        }
        await using (var engine = await ApplyAsync(second)) { }

        // Assert
        await using var verified = await ApplyAsync(second, SqlProvisioningMode.Verify);
        (await ValuesAsync(verified, revisions)).ShouldBe([first.Compile().Hash, second.Compile().Hash, first.Compile().Hash, second.Compile().Hash]);
        (await ValuesAsync(verified, "SELECT Id FROM items")).ShouldBe([9]);
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - Reordering records a revision while a middle addition appends")]
    public async Task BuildAsync_DeclarationOrder_ShouldKeepPhysicalOrder()
    {
        // Arrange
        var first = SqlSchema.Create("app", db => db.Schema(s => s.Table("items", t =>
        {
            t.Column("Id").IntType().NotNull();
            t.Constraint("PK_items").PrimaryKey("Id");
            t.Column("Note").TextType();
        })));
        var reordered = SqlSchema.Create("app", db => db.Schema(s => s.Table("items", t =>
        {
            t.Column("Note").TextType();
            t.Column("Id").IntType().NotNull();
            t.Constraint("PK_items").PrimaryKey("Id");
        })));
        var middle = SqlSchema.Create("app", db => db.Schema(s => s.Table("items", t =>
        {
            t.Column("Note").TextType();
            t.Column("Detail").TextType();
            t.Column("Id").IntType().NotNull();
            t.Constraint("PK_items").PrimaryKey("Id");
        })));
        await using (var engine = await ApplyAsync(first))
        { await ExecuteAsync(engine, "INSERT INTO items VALUES (1, 'original')"); }

        // Act
        await using (var engine = await ApplyAsync(reordered))
        { (await ValuesAsync(engine, columns)).ShouldBe(["Id", "Note"]); }
        await using var upgraded = await ApplyAsync(middle);
        await ExecuteAsync(upgraded, "INSERT INTO items VALUES (2, 'second', 'appended')");

        // Assert
        (await ValuesAsync(upgraded, columns)).ShouldBe(["Id", "Note", "Detail"]);
        (await ValuesAsync(upgraded, "SELECT Detail FROM items ORDER BY Id")).ShouldBe([null, "appended"]);
        (await ValuesAsync(upgraded, revisions)).ShouldBe([first.Compile().Hash, reordered.Compile().Hash, middle.Compile().Hash]);
        (await ValuesAsync(upgraded, "SELECT id FROM dbo.__cohesion_changes ORDER BY position")).ShouldBe(["schema:1", "schema:3"]);
        (await ValuesAsync(upgraded, "SELECT run FROM dbo.__cohesion_changes ORDER BY position")).ShouldBe([1L, 2L]);
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - Named ADD PRIMARY KEY validates existing rows")]
    public async Task BuildAsync_AddPrimaryKey_ShouldPreserveName()
    {
        // Arrange
        await using (var initial = await ApplyAsync(SqlSchema.Create("app", db => db.Schema(s => s.Table("items", t => t.Column("Id").IntType().NotNull())))))
        { await ExecuteAsync(initial, "INSERT INTO items VALUES (4)"); }

        // Act
        await using var engine = await ApplyAsync(SqlSchema.Create("app", db =>
        {
            db.AllowDestructiveChanges();
            db.Schema(s =>
            {
                s.Table("items", t =>
                {
                    t.Column("Id").IntType().NotNull();
                    t.Constraint("PK_items").PrimaryKey("Id");
                });
            });
        }));

        // Assert
        (await ValuesAsync(engine, indexes)).ShouldBe(["PK_items"]);
        await Should.ThrowAsync<SqlConstraintViolationException>(() => ExecuteAsync(engine, "INSERT INTO items VALUES (4)"));
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - Types persist as database-local domains and drop after tables")]
    public async Task BuildAsync_Domain_ShouldCreateUseAndDrop()
    {
        // Arrange
        var model = MoneySchema(10);
        const string domains = "SELECT DOMAIN_NAME FROM COHESION_SCHEMA.DOMAINS WHERE IS_SQL_DEFINED = 'YES'";
        await using (var engine = await ApplyAsync(model))
        { await ExecuteAsync(engine, "INSERT INTO ledger VALUES (1.25)"); }

        // Act
        await using (var reopened = await ApplyAsync(model))
        {
            (await ValuesAsync(reopened, domains)).ShouldBe(["Money"]);
            (await ValuesAsync(reopened, "SELECT Amount FROM ledger")).ShouldBe([1.25m]);
        }
        await using var removed = await ApplyAsync(SqlSchema.Create("app", s => s.AllowDestructiveChanges()));

        // Assert
        (await ValuesAsync(removed, domains)).ShouldBeEmpty();
        (await ValuesAsync(removed, tables)).ShouldBe(["__cohesion_schema", "__cohesion_changes"], ignoreOrder: true);
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - Both columns of an unchanged FK can widen on populated tables")]
    public async Task BuildAsync_RetypeForeignKey_ShouldPreserveRowsAndEnforceReference()
    {
        // Arrange
        var initial = SqlSchema.Create("app", db => db.Schema(s =>
        {
            s.Table("parents", t =>
            {
                t.Column("Id").IntType().NotNull();
                t.Constraint("PK_parents").PrimaryKey("Id");
            });
            s.Table("children", t =>
            {
                t.Column("Id").IntType().NotNull();
                t.Constraint("FK_children_parents_Id").ForeignKey("Id").References("parents", "Id");
            });
        }));
        var desired = SqlSchema.Create("app", db => db.Schema(s =>
        {
            s.Table("parents", t =>
            {
                t.Column("Id").BigintType().NotNull();
                t.Constraint("PK_parents").PrimaryKey("Id");
            });
            s.Table("children", t =>
            {
                t.Column("Id").BigintType().NotNull();
                t.Constraint("FK_children_parents_Id").ForeignKey("Id").References("parents", "Id");
            });
        }));
        await using (var first = await ApplyAsync(initial))
        {
            await ExecuteAsync(first, "INSERT INTO parents VALUES (1)");
            await ExecuteAsync(first, "INSERT INTO children VALUES (1)");
        }

        // Act
        await using var engine = await ApplyAsync(desired);

        // Assert
        (await ValuesAsync(engine, "SELECT Id FROM children")).ShouldBe([1L]);
        (await ValuesAsync(engine, "SELECT Id FROM parents")).ShouldBe([1L]);
        await Should.ThrowAsync<SqlConstraintViolationException>(() => ExecuteAsync(engine, "INSERT INTO children VALUES (99)"));
    }

    private static SqlSchema MoneySchema(int precision) => SqlSchema.Create("app", db =>
    {
        db.Domain("Money").DecimalType(precision, 2);
        db.Schema(s =>
        {
            s.Table("ledger", t => t.Column("Amount").CustomType("Money").NotNull());
        });
    });
}
