using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Sql.Schema;
using Assimalign.Cohesion.Database.Types;

using static Assimalign.Cohesion.Database.Sql.Tests.SqlPredicateExecutionTests;

namespace Assimalign.Cohesion.Database.Sql.Tests;

public sealed partial class SqlStoredGenerationTests
{
    private static SqlCompiledSchema MigrationTarget(string change)
    {
        var columns = new List<CompiledSchemaColumn>();
        if (change != "drop input")
        {
            columns.Add(new("n", change == "input type" ? DatabaseType.Int64 : DatabaseType.Int32, true));
        }
        columns.Add(new("spare", change == "rewrite" ? DatabaseType.Int64 : DatabaseType.Int32, true));
        if (change is not ("initial" or "omit generated"))
        {
            columns.Add(new("g", change == "generated type" ? DatabaseType.Int64 : DatabaseType.Int32, true,
                DefaultLiteral: change == "generated default" ? "1" : null));
        }
        var table = new CompiledSchemaTable("items", "Item", columns, null,
            change == "initial" ? [] : [new("ix_spare", ["spare"], false)], []);
        return new SqlCompiledSchema(SqlCompiledSchema.CurrentFormat, "typed", true, [], change == "drop table" ? [] : [table], []);
    }

    private static async Task SeedGeneratedAsync(SqlDatabase database, bool isVirtual)
    {
        await database.ApplySchemaAsync(MigrationTarget("initial"));
        await using var session = await database.CreateSessionAsync();
        await ExecuteAsync(session, "CREATE FUNCTION bump(x INT) RETURNS INT IMMUTABLE RETURN x+1");
        await ExecuteAsync(session, "INSERT INTO items(n,spare) VALUES (4,9)");
        // Session and deployment-script DDL cannot modify a typed table. Use the
        // provisioner's existing owner session to exercise a live generated column.
        await using var owner = database.CreateSchemaSession("typed", default);
        await ExecuteAsync(owner, isVirtual ? "ALTER TABLE items ADD g INT GENERATED ALWAYS AS (n+1) VIRTUAL"
            : "ALTER TABLE items ADD g INT GENERATED ALWAYS AS (bump(n)) STORED");
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Joint migration preserves generation or refuses before reservation")]
    [InlineData("index only", null)]
    [InlineData("input type", "n")]
    [InlineData("generated type", "g")]
    [InlineData("generated default", "g")]
    [InlineData("drop input", "n")]
    [InlineData("omit generated", "g")]
    [InlineData("rewrite", "g")]
    [InlineData("drop table", "g")]
    [InlineData("index only", null, true)]
    [InlineData("input type", "n", true)]
    [InlineData("generated type", "g", true)]
    [InlineData("generated default", "g", true)]
    [InlineData("drop input", "n", true)]
    [InlineData("omit generated", "g", true)]
    [InlineData("rewrite", "g", true)]
    [InlineData("drop table", "g", true)]
    public async Task ApplySchemaAsync_GeneratedDependency_ShouldSurviveReopen(string change, string? blocked, bool isVirtual = false)
    {
        string root = Path.Combine(Path.GetTempPath(), "generated-migration-" + Guid.NewGuid().ToString("N"));
        try
        {
            // Arrange a SQL expression with a pinned function and an existing stored row.
            string text;
            string[] calls;
            ulong owner;
            await using (var engine = SqlDatabaseEngine.Create("write", new() { RootPath = root }))
            {
                var database = await engine.CreateDatabaseAsync("typed");
                await SeedGeneratedAsync(database, isVirtual);
                var catalog = database.Catalog;
                var previous = catalog.Tables.Single();
                owner = previous.ObjectId;
                var generated = previous.FindColumn("g")!.Generation.ShouldNotBeNull();
                text = generated.Text;
                calls = generated.Calls.ToArray();
                if (!isVirtual) { calls.ShouldHaveSingleItem(); }
                ulong next = catalog.NextReservedIdentity;
                ulong generation = catalog.DdlGeneration;
                var phases = new List<string>();
                database.SchemaProvisioner.JointStage = phases.Add;
                var target = MigrationTarget(change);

                // Act and assert the planning boundary for refused changes.
                if (blocked is null)
                {
                    await database.ApplySchemaAsync(target);
                    phases.ShouldContain("KeepPrepared");
                    catalog.SchemaState!.ContentHash.ShouldBe(target.Hash);
                }
                else
                {
                    var failure = await Should.ThrowAsync<SqlSchemaMigrationException>(async () => await database.ApplySchemaAsync(target));
                    failure.Diagnostics.ShouldContain(diagnostic => diagnostic.Code == "CS03105");
                    failure.Message.ShouldContain("dbo.items." + blocked);
                    phases.ShouldBe(new[] { "Planning" });
                    catalog.NextReservedIdentity.ShouldBe(next);
                    catalog.DdlGeneration.ShouldBe(generation);
                    catalog.Tables.Single().ShouldBeSameAs(previous);
                }
                catalog.PendingMigration.ShouldBeNull();
                await VerifyAsync(database, 4, 8);
            }

            // Assert both metadata and subsequent computation on the reopened catalog.
            await using var reopened = SqlDatabaseEngine.Create("read", new() { RootPath = root });
            await VerifyAsync(await reopened.OpenDatabaseAsync("typed"), 8, 11);

            async Task VerifyAsync(SqlDatabase database, int before, int after)
            {
                var table = database.Catalog.Tables.Single();
                table.ObjectId.ShouldBe(owner);
                database.Catalog.GetIndexes(owner).Count.ShouldBe(blocked is null ? 1 : 0);
                var generated = table.FindColumn("g")!.Generation.ShouldNotBeNull();
                table.FindColumn("g")!.IsVirtual.ShouldBe(isVirtual);
                generated.Text.ShouldBe(text);
                generated.Calls.ToArray().ShouldBe(calls);
                await using var session = await database.CreateSessionAsync();
                (await RowsAsync(session, "SELECT g FROM items")).Single()[0].ShouldBe(before + 1);
                await ExecuteAsync(session, $"UPDATE items SET n={after}");
                (await RowsAsync(session, "SELECT g FROM items")).Single()[0].ShouldBe(after + 1);
                if (!isVirtual) { await RefuseAsync(session, "DROP FUNCTION bump(INT)", "CS03302"); }
            }
        }
        finally { if (Directory.Exists(root)) { Directory.Delete(root, true); } }
    }
}
