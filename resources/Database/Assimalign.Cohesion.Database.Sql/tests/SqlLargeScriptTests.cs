using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Sql.Benchmarks;
using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Sql.Schema.Migrations;
using Assimalign.Cohesion.Database.Sql.Tests.TestObjects;

namespace Assimalign.Cohesion.Database.Sql.Tests;

[Collection(nameof(SqlDatabaseEventSourceCollection))]
public sealed class SqlLargeScriptTests
{
    [Fact(DisplayName = "Cohesion Test [Sql] - One static declaration spans pages and retains every statement and ownership claim")]
    public async Task BuildAsync_LargeStaticScript_ShouldVerifyEveryTargetOnReopen()
    {
        // Arrange
        var storage = new CrashCaptureSqlStorageStrategy();
        var sql = new StringBuilder();
        var targets = new List<string>();
        for (int i = 0; i < 200; i++)
        {
            string name = $"long_table_name_for_continuation_{i}";
            sql.Append("CREATE TABLE ").Append(name).AppendLine(" (id INT);");
            targets.Add(SqlObjectIdentity.Table("dbo", name));
        }

        // Act
        await using (var first = await Builder(storage).AddDatabase("app", db => db.Script("tables", sql.ToString())).BuildAsync()) { }
        await using var verified = await Builder(storage.CaptureDurableImages()).AddDatabase("app", db =>
        {
            db.Provisioning = SqlProvisioningMode.Verify;
            db.Script("tables", sql.ToString());
        }).BuildAsync();

        // Assert
        var database = await verified.OpenDatabaseAsync("app");
        database.Catalog.Tables.Count.ShouldBe(200);
        var script = database.Catalog.Scripts.ShouldHaveSingleItem();
        script.CompletedStatements.ShouldBe(200);
        script.StatementObjects.ShouldBe(targets);
        script.Objects.ShouldBe(targets);
        SqlCatalog.ScriptReceiptCodec.Encode(script).Count.ShouldBeGreaterThan(5);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Q8 and Q8C publish fifty tables as one verified transition")]
    [InlineData(false, 152)]
    [InlineData(true, 202)]
    public async Task BuildAsync_BenchmarkSchema_ShouldVerifyOneTransition(bool checks, int statements)
    {
        // Arrange
        var storage = new CrashCaptureSqlStorageStrategy();
        var schema = Q8Schema.CreateSchema(checks);

        // Act
        await using (var first = await Builder(storage, checks).AddDatabase(schema).BuildAsync()) { }
        await using var verified = await Builder(storage.CaptureDurableImages(), checks).AddDatabase("q8", db =>
        {
            db.Provisioning = SqlProvisioningMode.Verify;
            db.Schema(schema);
        }).BuildAsync();

        // Assert
        var database = await verified.OpenDatabaseAsync("q8");
        var receipt = Transition(database);
        receipt.StatementCount.ShouldBe(statements);
        receipt.CompletedStatements.ShouldBe(statements);
        SqlCatalog.ScriptReceiptCodec.Encode(receipt).Sum(record => record.Length).ShouldBeGreaterThan(SqlTestCatalog.PayloadLimit);
        await AssertRevisionAsync(database, schema.Compile().Hash);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Reopen Q8 from every prefix with the same identity and exactly one schema revision")]
    public async Task BuildAsync_EachLargeSchemaPrefix_ShouldResumeOneTransition()
    {
        // Arrange. Keep just the next crash image while the current recovery runs to completion.
        var schema = Q8Schema.CreateSchema(false);
        string digest = schema.Compile().Hash;
        var storage = new CrashCaptureSqlStorageStrategy();
        SqlCatalogScript bootstrap, original;
        await using (var reference = await Builder(new()).AddDatabase(schema).BuildAsync())
        {
            var database = await reference.OpenDatabaseAsync("q8");
            original = Transition(database);
            bootstrap = database.Catalog.Scripts.Single(script => script.Name == "cl1.log");
        }
        original.StatementCount.ShouldBe(152);
        await using (var seed = await Builder(storage).AddDatabase("q8").BuildAsync())
        {
            var database = await seed.OpenDatabaseAsync("q8");
            await database.Catalog.BeginScriptAsync(bootstrap.Name, bootstrap.ContentHash, bootstrap.StatementCount);
        }
        storage = storage.CaptureDurableImages();

        // Act
        var prefixes = new[] { (bootstrap, 0), (bootstrap, 1) }
            .Concat(Enumerable.Range(0, original.StatementCount).Select(prefix => (original, prefix)));
        foreach (var (script, prefix) in prefixes)
        {
            int observed = -1;
            CrashCaptureSqlStorageStrategy? next = null;
            var builder = Builder(storage).AddDatabase("q8", db =>
            {
                db.Scripts((session, _, _) =>
                {
                    var catalog = session.Database.Catalog;
                    var previous = script == bootstrap ? catalog.Scripts.ShouldHaveSingleItem() : Transition(session.Database);
                    previous.Name.ShouldBe(script.Name);
                    previous.ContentHash.ShouldBe(script.ContentHash);
                    observed = previous.CompletedStatements;
                    previous.StatementObjects.ShouldBe(script.StatementObjects.Take(observed));

                    // Capture before the first write after a receipt advances. This also
                    // visits the empty cs1 prefix and the gap between the two INSERTs.
                    storage.WriteStarting = () =>
                    {
                        var current = catalog.Scripts;
                        if (current.Count == (script == bootstrap ? 1 : 2) &&
                            current.Single(item => item.Name == script.Name).CompletedStatements == prefix) { return; }
                        storage.WriteStarting = null;
                        next = storage.CaptureDurableImages();
                    };
                    return ValueTask.FromResult<IReadOnlyList<SqlScript>>([]);
                });
                db.Schema(schema);
            });
            await using var recovered = await builder.BuildAsync();
            storage.WriteStarting = null;

            // Assert
            observed.ShouldBe(prefix);
            var database = await recovered.OpenDatabaseAsync("q8");
            var receipt = Transition(database);
            receipt.Name.ShouldBe(original.Name);
            receipt.ContentHash.ShouldBe(original.ContentHash);
            receipt.CompletedStatements.ShouldBe(original.StatementCount);
            receipt.StatementObjects.ShouldBe(original.StatementObjects);
            receipt.Objects.ShouldBe(original.Objects);
            await AssertRevisionAsync(database, digest);
            if (prefix < original.StatementCount - 1) { storage = next.ShouldNotBeNull(); }
        }
    }

    private static SqlCatalogScript Transition(SqlDatabase database)
    {
        var scripts = database.Catalog.Scripts;
        scripts.Count.ShouldBe(2);
        var bootstrap = scripts.Single(script => script.Name == "cl1.log");
        bootstrap.StatementCount.ShouldBe(1);
        bootstrap.CompletedStatements.ShouldBe(1);
        return scripts.Single(script => script.Name.StartsWith("cs1.0.", StringComparison.Ordinal));
    }

    private static async Task AssertRevisionAsync(SqlDatabase database, string digest)
    {
        database.Catalog.Tables.Count.ShouldBe(52);
        await using var session = await database.CreateSessionAsync();
        await using (var changes = (DatabaseResultSet)await session.ExecuteAsync(
            "SELECT id, outcome, schema_digest FROM dbo.__cohesion_changes"))
        {
            int rows = 0;
            await foreach (var change in changes.GetRowsAsync())
            {
                change.GetValue(0).ShouldBe("schema:1");
                change.GetValue(1).ShouldBe("Migrated");
                change.GetValue(2).ShouldBe(digest);
                rows++;
            }
            rows.ShouldBe(1);
        }
        await using var result = (DatabaseResultSet)await session.ExecuteAsync(
            "SELECT revision, part, parts, digest FROM dbo.__cohesion_schema ORDER BY part");
        int count = 0, parts = 0;
        await foreach (var row in result.GetRowsAsync())
        {
            row.GetValue(0).ShouldBe(1L);
            row.GetValue(1).ShouldBe(count++);
            parts = (int)row.GetValue(2)!;
            row.GetValue(3).ShouldBe(digest);
        }
        parts.ShouldBeGreaterThan(0);
        count.ShouldBe(parts);
    }

    private static SqlDatabaseEngineBuilder Builder(CrashCaptureSqlStorageStrategy storage, bool checks = false)
    {
        var builder = SqlDatabaseEngine.CreateBuilder("large-script");
        builder.Options.StorageStrategy = storage;
        if (checks)
        {
            builder.Functions.Add(SqlScalarFunction.Create("has_text", static (string text) => text.Length > 0,
                SqlFunctionVolatility.Immutable));
        }
        return builder;
    }
}
