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
            SqlSchemaExtensions.Schema(database, schema).ShouldBeSameAs(database);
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
        var schema = SqlSchema.Create("app", s => s.Table<Item>("items", t => t.Key(x => x.Id)));
        SqlSchemaExtensions.AddDatabase(builder, schema).ShouldBeSameAs(builder);
        builder.AddDatabase("other", db => SqlSchemaExtensions.Schema(db,
            s => s.Table<Item>("other_items", t => t.Key(x => x.Id))));

        // Act
        await using var engine = await builder.BuildAsync();

        // Assert
        (await ValuesAsync(engine, revisions)).ShouldBe([schema.Compile().Hash]);
        (await ValuesAsync(engine, indexes)).ShouldBe(["PK_items"]);
        (await ValuesAsync(engine, tables)).ShouldBe(["__cohesion_schema", "items"], ignoreOrder: true);
        (await ValuesAsync(engine, tables, "other")).ShouldBe(["__cohesion_schema", "other_items"], ignoreOrder: true);
        (await ValuesAsync(engine, "SELECT OWNER FROM COHESION_SCHEMA.OBJECT_OWNERSHIP WHERE OBJECT_NAME='__cohesion_schema' AND OBJECT_TYPE='TABLE'"))
            .ShouldBe(["Schema"]);
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - Add and drop columns, indexes and tables on repeated transitions")]
    public async Task BuildAsync_RepeatedTransition_ShouldUseDifferentReceiptsAndKeepOldRows()
    {
        // Arrange
        var first = SqlSchema.Create("app", schema =>
        {
            schema.AllowDestructiveChanges();
            schema.Table<Item>("items", t => t.Key(x => x.Id));
        });
        var second = SqlSchema.Create("app", schema =>
        {
            schema.AllowDestructiveChanges();
            schema.Table<Item>("items", t =>
            {
                t.Key(x => x.Id);
                t.Index(x => x.Note);
                t.Default(x => x.Count, 7);
                t.Check("positive", "Count > 0");
            });
            schema.Table<Extra>("extras", t => t.Key(x => x.Id));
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
        var first = SqlSchema.Create("app", s => s.Table<Item>("items", t => { t.Key(x => x.Id); t.Column(x => x.Note); }));
        var reordered = SqlSchema.Create("app", s => s.Table<Item>("items", t => { t.Column(x => x.Note); t.Key(x => x.Id); }));
        var middle = SqlSchema.Create("app", s => s.Table<Item>("items", t =>
        {
            t.Column(x => x.Note);
            t.Column(x => x.Detail);
            t.Key(x => x.Id);
        }));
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
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - Named ADD PRIMARY KEY validates existing rows")]
    public async Task BuildAsync_AddPrimaryKey_ShouldPreserveName()
    {
        // Arrange
        await using (var initial = await ApplyAsync(SqlSchema.Create("app", s => s.Table<Item>("items", t => t.Column(x => x.Id)))))
        { await ExecuteAsync(initial, "INSERT INTO items VALUES (4)"); }

        // Act
        await using var engine = await ApplyAsync(SqlSchema.Create("app", s =>
        {
            s.AllowDestructiveChanges();
            s.Table<Item>("items", t => t.Key(x => x.Id));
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
        (await ValuesAsync(removed, tables)).ShouldBe(["__cohesion_schema"]);
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - Both columns of an unchanged FK can widen on populated tables")]
    public async Task BuildAsync_RetypeForeignKey_ShouldPreserveRowsAndEnforceReference()
    {
        // Arrange
        var initial = SqlSchema.Create("app", s =>
        {
            s.Table<Item>("parents", t => t.Key(x => x.Id));
            s.Table<Extra>("children", t => t.References<Item>(x => x.Id));
        });
        var desired = SqlSchema.Create("app", s =>
        {
            s.Table<Wide>("parents", t => t.Key(x => x.Id));
            s.Table<WideChild>("children", t => t.References<Wide>(x => x.Id));
        });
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

    private static SqlSchema MoneySchema(int precision) => SqlSchema.Create("app", s =>
    {
        s.Type<Money>(t => t.Decimal(precision, 2));
        s.Table<Ledger>("ledger", t => t.Column(x => x.Amount));
    });

    private sealed record Item(int Id, string? Note, string? Detail, int Count);
    private sealed record Extra(int Id);
    private sealed record Wide(long Id);
    private sealed record WideChild(long Id);
    private readonly record struct Money(decimal Value);
    private sealed record Ledger(Money Amount);
}
