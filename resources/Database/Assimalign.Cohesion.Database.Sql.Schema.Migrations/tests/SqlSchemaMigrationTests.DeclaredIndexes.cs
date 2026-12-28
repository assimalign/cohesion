using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Sql.Schema.Migrations.Internal;

namespace Assimalign.Cohesion.Database.Sql.Schema.Migrations.Tests;

public sealed partial class SqlSchemaMigrationTests
{
    [Fact(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - Declared indexes: Should replace each changed part and supply no script on restart")]
    public async Task BuildAsync_IndexChanges_ShouldMatchCatalogOnEveryBuild()
    {
        // Arrange
        static SqlSchema Declare(int version) => SqlSchema.Create("app", db => db.Schema(s => s.Table("items", t =>
        {
            t.Column("Title").TextType();
            t.Column("Body").TextType();
            t.Column("Id").IntType();
            var index = t.Index("IX");
            if (version == 0) { index.FullText("simple", ["Title", "Body"]); return; }
            if (version == 1) { index.FullText("simple", ["Title"]); return; }
            if (version == 2) { index.FullText("Title"); return; }
            var tree = index.BTree("Title");
            if (version >= 4) { tree.Descending(); }
            if (version >= 5) { tree.NullsFirst(); }
            if (version >= 6) { tree.Include("Id"); }
            if (version >= 7) { tree.Unique(); }
            if (version >= 8) { tree.Where(version == 8 ? "Id IS NULL" : "Id IS NOT NULL"); }
        })));

        // Act / Assert
        var hashes = new List<object?>();
        for (int version = 0; version <= 9; version++)
        {
            var declaration = Declare(version);
            hashes.Add(declaration.Compile().Hash);
            await using var engine = await ApplyAsync(declaration);
            string? direction = version switch
            {
                0 or 1 => "FULLTEXT (simple)",
                2 => "FULLTEXT (english)",
                3 => null,
                _ => "DESC",
            };
            var rows = await IndexRowsAsync(engine);
            rows.Select(r => r.Column).ShouldBe(version switch
            {
                0 => new[] { "Title", "Body" },
                >= 6 => ["Title", "Id"],
                _ => ["Title"],
            });
            rows[0].Direction.ShouldBe(direction);
            rows[0].Placement.ShouldBe(version >= 5 ? "FIRST" : null);
            if (rows.Count == 2)
            {
                rows[1].Direction.ShouldBe(version == 0 ? direction : "INCLUDE");
                rows[1].Placement.ShouldBeNull();
            }
            foreach (var row in rows)
            {
                row.Unique.ShouldBe(version >= 7 ? "YES" : "NO");
                row.Predicate.ShouldBe(version switch { 8 => "Id IS NULL", 9 => "Id IS NOT NULL", _ => null });
            }
            (await ValuesAsync(engine, revisions)).ShouldBe(hashes);
        }

        // Observe the real supplier with the engine's receipts, before execution.
        int? count = null;
        var builder = Builder().AddDatabase("app", db => db.Scripts(async (session, receipts, token) =>
        {
            var scripts = await SqlSchemaSupplier.SupplyAsync(session, receipts, Declare(9), SqlProvisioningMode.Apply, token);
            count = scripts.Count;
            return scripts;
        }));
        await using var reopened = await builder.BuildAsync();
        count.ShouldBe(0);
        (await ValuesAsync(reopened, revisions)).ShouldBe(hashes);
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - Plain B-tree: Should admit 33 keys when there are no included columns")]
    public async Task BuildAsync_WidePlainIndex_ShouldMatchEngine()
    {
        string[] names = Enumerable.Range(1, 33).Select(i => $"C{i}").ToArray();
        var declaration = SqlSchema.Create("app", db => db.Schema(s => s.Table("items", t =>
        {
            foreach (string column in names) { t.Column(column).IntType(); }
            t.Index("IX").BTree(names);
        })));

        await using (var engine = await ApplyAsync(declaration))
        {
            (await IndexRowsAsync(engine)).Select(row => row.Column).ShouldBe(names);
        }
        await using var reopened = await ApplyAsync(declaration, SqlProvisioningMode.Verify);
        (await IndexRowsAsync(reopened)).Select(row => row.Column).ShouldBe(names);
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - Filtered uniqueness: Should admit duplicates outside the filter and reject them inside")]
    public async Task BuildAsync_FilteredUnique_ShouldEnforceOnlyMatchingRows()
    {
        var schema = SqlSchema.Create("app", db => db.Schema(s => s.Table("items", t =>
        {
            t.Column("Email").VarcharType(100);
            t.Column("DeletedAt").TimestampType();
            t.Column("Id").IntType();
            t.Index("IX").BTree("Email").Include("Id").Where("DeletedAt IS NULL").Unique();
        })));
        await using var engine = await ApplyAsync(schema);
        await ExecuteAsync(engine, """
            INSERT INTO items VALUES ('same', TIMESTAMP '2025-01-01 00:00:00', 1),
                ('same', TIMESTAMP '2025-01-02 00:00:00', 2), ('same', NULL, 3)
            """);

        var failure = await Should.ThrowAsync<SqlConstraintViolationException>(() =>
            ExecuteAsync(engine, "INSERT INTO items VALUES ('same', NULL, 4)"));

        failure.ConstraintName.ShouldBe("IX");
        (await ValuesAsync(engine, "SELECT Id FROM items ORDER BY Id")).ShouldBe([1, 2, 3]);
    }

    [Theory(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - Index dependencies: Should drop or retype a column in one build and keep the desired index")]
    [InlineData("include", true)]
    [InlineData("fulltext", true)]
    [InlineData("include", false)]
    [InlineData("fulltext", false)]
    [InlineData("predicate", false)]
    public async Task BuildAsync_IndexDependency_ShouldApplyInOneBuild(string part, bool drop)
    {
        // Arrange
        SqlSchema Declare(bool after) => SqlSchema.Create("app", db =>
        {
            db.AllowDestructiveChanges();
            db.Schema(s => s.Table("items", t =>
            {
                t.Column("Id").IntType();
                t.Column("Title").TextType();
                if (!after)
                {
                    if (part == "fulltext") { t.Column("Extra").VarcharType(40); }
                    else { t.Column("Extra").IntType(); }
                }
                else if (!drop)
                {
                    if (part == "fulltext") { t.Column("Extra").TextType(); }
                    else { t.Column("Extra").BigintType(); }
                }

                var index = t.Index("IX");
                if (part == "fulltext") { index.FullText(after && drop ? ["Title"] : ["Title", "Extra"]); }
                else if (part == "predicate") { index.BTree("Title").Where("Extra IS NOT NULL"); }
                else if (after && drop) { index.BTree("Id").Include("Title"); }
                else { index.BTree("Id").Include("Title", "Extra"); }
            }));
        });
        var source = Declare(false);
        var desired = Declare(true);
        await using (var seed = await ApplyAsync(source))
        {
            await ExecuteAsync(seed, part == "fulltext"
                ? "INSERT INTO items VALUES (1, 'small cats', 'large dogs'), (2, 'fish', 'bird')"
                : "INSERT INTO items VALUES (1, 'small cats', 42)");
        }

        // Act
        await using (var engine = await ApplyAsync(desired))
        {
            (await ValuesAsync(engine, revisions)).ShouldBe([source.Compile().Hash, desired.Compile().Hash]);
            (await ValuesAsync(engine, columns)).Contains("Extra").ShouldBe(!drop);
            await CheckIndexAsync(engine);
        }

        // Assert
        await using var reopened = await ApplyAsync(desired, SqlProvisioningMode.Verify);
        await CheckIndexAsync(reopened);

        async Task CheckIndexAsync(SqlDatabaseEngine engine)
        {
            var rows = await IndexRowsAsync(engine);
            if (part == "fulltext")
            {
                rows.Select(r => r.Column).ShouldBe(drop ? new[] { "Title" } : ["Title", "Extra"]);
                rows.ShouldAllBe(r => r.Direction == "FULLTEXT (english)");
                (await ValuesAsync(engine, "SELECT Id FROM items WHERE to_tsvector(Title) @@ plainto_tsquery('cat')")).ShouldBe([1]);
                if (!drop)
                {
                    (await ValuesAsync(engine, "SELECT Id FROM items WHERE to_tsvector(Extra) @@ plainto_tsquery('dog')")).ShouldBe([1]);
                }
            }
            else
            {
                if (part == "predicate")
                {
                    var row = rows.ShouldHaveSingleItem();
                    row.Column.ShouldBe("Title");
                    row.Predicate.ShouldBe("Extra IS NOT NULL");
                }
                else
                {
                    rows.Select(r => r.Column).ShouldBe(drop ? new[] { "Id", "Title" } : ["Id", "Title", "Extra"]);
                    rows.Skip(1).ShouldAllBe(r => r.Direction == "INCLUDE");
                }
                if (!drop) { (await ValuesAsync(engine, "SELECT Extra FROM items")).ShouldBe([42L]); }
            }
        }
    }

    [Theory(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - Invalid index: Should leave the same folder ready for a corrected declaration")]
    [InlineData("include", "includedColumns.Missing")]
    [InlineData("predicate", "predicate")]
    [InlineData("fulltext", "columns.Id")]
    [InlineData("configuration", "fullTextConfiguration")]
    public async Task BuildAsync_IndexRefusal_ShouldAllowCorrection(string part, string path)
    {
        SqlSchema Declare(bool valid) => SqlSchema.Create("app", db => db.Schema(s => s.Table("items", t =>
        {
            t.Column("Id").IntType();
            t.Column("Title").TextType();
            var index = t.Index("IX");
            switch (part)
            {
                case "include": index.BTree("Id").Include(valid ? "Title" : "Missing"); break;
                case "predicate": index.BTree("Title").Where(valid ? "Id > 0" : "Missing > 0"); break;
                case "fulltext": index.FullText(valid ? "Title" : "Id"); break;
                case "configuration": index.FullText(valid ? "simple" : "unknown", ["Title"]); break;
            }
        })));
        var builder = Builder().AddDatabase("app", db =>
        {
            db.Script("first", "CREATE TABLE earlier (Id INT)");
            db.Schema(Declare(false));
        });

        var failure = await Should.ThrowAsync<SqlSchemaMigrationException>(async () => await builder.BuildAsync());
        failure.Diagnostics[0].Code.ShouldBe("CS03101");
        failure.Message.ShouldContain($"tables.items.indexes.IX.{path}");

        var corrected = Declare(true);
        await using var engine = await ApplyAsync(corrected);
        (await ValuesAsync(engine, tables)).ShouldNotContain("earlier");
        (await ValuesAsync(engine, revisions)).ShouldBe([corrected.Compile().Hash]);
        var rows = await IndexRowsAsync(engine);
        rows.Select(row => row.Column).ShouldBe(part == "include" ? new[] { "Id", "Title" } : ["Title"]);
        if (part == "include") { rows[1].Direction.ShouldBe("INCLUDE"); }
    }

    private static async Task<List<(string Column, string? Direction, string? Placement, string Unique, string? Predicate)>>
        IndexRowsAsync(SqlDatabaseEngine engine)
    {
        var database = await engine.OpenDatabaseAsync("app");
        await using var session = await database.CreateSessionAsync();
        await using var result = (DatabaseResultSet)await session.ExecuteAsync("""
            SELECT COLUMN_NAME, DIRECTION, NULL_PLACEMENT, IS_UNIQUE, PREDICATE
            FROM COHESION_SCHEMA.INDEXES WHERE TABLE_NAME = 'items' AND INDEX_NAME = 'IX' ORDER BY ORDINAL_POSITION
            """);
        var rows = new List<(string, string?, string?, string, string?)>();
        await foreach (var row in result.GetRowsAsync())
        {
            rows.Add(((string)row.GetValue(0)!, (string?)row.GetValue(1), (string?)row.GetValue(2),
                (string)row.GetValue(3)!, (string?)row.GetValue(4)));
        }
        return rows;
    }
}
