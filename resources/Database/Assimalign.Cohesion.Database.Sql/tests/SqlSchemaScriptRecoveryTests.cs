using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Sql.Schema;
using Assimalign.Cohesion.Database.Sql.Schema.Migrations;
using Assimalign.Cohesion.Database.Sql.Tests.TestObjects;

namespace Assimalign.Cohesion.Database.Sql.Tests;

public sealed class SqlSchemaScriptRecoveryTests
{
    [Theory(DisplayName = "Cohesion Test [Sql] - Schema scripts recover every durable prefix including a visible final INSERT")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BuildAsync_CrashAtEveryWrite_ShouldRecoverExactlyOneRevision(bool upgrade)
    {
        // Arrange
        var storage = new CrashCaptureSqlStorageStrategy();
        var initial = SqlSchema.Create("app", s => s.Table<Row>("items", t => t.Key(row => row.Id)));
        var desired = SqlSchema.Create("app", s => s.Table<Row>("items", t =>
        {
            t.Key(row => row.Id);
            t.Column(row => row.Text);
            t.Index(row => row.Text);
        }));
        var seed = Builder(storage);
        if (upgrade) { SqlSchemaExtensions.AddDatabase(seed, initial); }
        else { seed.AddDatabase("app"); }
        await using (var engine = await seed.BuildAsync())
        {
            if (upgrade)
            {
                var database = await engine.OpenDatabaseAsync("app");
                await using var writer = await database.CreateSessionAsync();
                await writer.ExecuteAsync("INSERT INTO items (Id) VALUES (42)");
            }
        }

        storage = storage.CaptureDurableImages();
        using var recording = storage.RecordCrashPoints();
        await using (var first = await SqlSchemaExtensions.AddDatabase(Builder(storage), desired).BuildAsync()) { }
        recording.Dispose();
        recording.Count.ShouldBeGreaterThan(10);
        bool sawPrefix = false, sawLag = false;
        long expected = upgrade ? 2 : 1;
        string? name = null;

        // Act
        for (int point = 0; point < recording.Count; point++)
        {
            bool interrupted = false, visible = false;
            var builder = Builder(recording.Open(point)).AddDatabase("app", database =>
            {
                database.Scripts(async (session, receipts, token) =>
                {
                    if (receipts.FirstOrDefault(receipt => !receipt.IsComplete) is { } pending)
                    {
                        name ??= pending.Name;
                        pending.Name.ShouldBe(name);
                        interrupted = true;
                        if ((await ValuesAsync(session,
                            "SELECT TABLE_NAME FROM INFORMATION_SCHEMA.TABLES WHERE TABLE_NAME = '__cohesion_schema'", token)).Count != 0)
                        {
                            visible = (await ValuesAsync(session, "SELECT digest FROM dbo.__cohesion_schema WHERE part = 0", token))
                                .Contains(desired.Compile().Hash);
                        }
                    }
                    return [];
                });
                SqlSchemaExtensions.Schema(database, desired);
            });
            await using var recovered = await builder.BuildAsync();
            var database = await recovered.OpenDatabaseAsync("app");
            await using var reader = await database.CreateSessionAsync();

            // Assert: even where DML committed first, an identical receipt must finish without another INSERT.
            (await ValuesAsync(reader, "SELECT revision FROM dbo.__cohesion_schema ORDER BY revision"))
                .ShouldBe(upgrade ? new List<object?> { 1L, 2L } : new List<object?> { 1L }, $"crash point {point}");
            (await ValuesAsync(reader, "SELECT digest FROM dbo.__cohesion_schema ORDER BY revision"))[^1].ShouldBe(desired.Compile().Hash);
            if (upgrade) { (await ValuesAsync(reader, "SELECT Id FROM items")).ShouldBe([42]); }
            if (!interrupted || (visible ? sawLag : sawPrefix)) { continue; }
            if (visible) { sawLag = true; } else { sawPrefix = true; }

            var changed = SqlSchemaExtensions.AddDatabase(Builder(recording.Open(point)), initial);
            var refusal = await Should.ThrowAsync<SqlSchemaMigrationException>(async () => await changed.BuildAsync());
            refusal.Diagnostics[0].Code.ShouldBe("CS03202");
            refusal.Message.ShouldContain(name!);
            var verify = Builder(recording.Open(point)).AddDatabase("app", db =>
            {
                SqlSchemaExtensions.Schema(db, desired);
                db.Provisioning = SqlProvisioningMode.Verify;
            });
            (await Should.ThrowAsync<SqlSchemaMigrationException>(async () => await verify.BuildAsync())).Diagnostics[0].Code.ShouldBe("CS03202");

            // Reopen the recovered image and verify completion through the public receipt snapshot.
            var image = recording.Open(point);
            await using (var apply = await SqlSchemaExtensions.AddDatabase(Builder(image), desired).BuildAsync()) { }
            await using var verified = await Builder(image.CaptureDurableImages()).AddDatabase("app", db =>
            {
                db.Provisioning = SqlProvisioningMode.Verify;
                db.Scripts((_, receipts, _) =>
                {
                    receipts.Count.ShouldBe((int)expected);
                    receipts.ShouldAllBe(receipt => receipt.IsComplete);
                    return ValueTask.FromResult<IReadOnlyList<SqlScript>>([]);
                });
                SqlSchemaExtensions.Schema(db, desired);
            }).BuildAsync();
        }
        sawPrefix.ShouldBeTrue();
        sawLag.ShouldBeTrue();
    }

    private static SqlDatabaseEngineBuilder Builder(CrashCaptureSqlStorageStrategy storage)
    {
        var builder = SqlDatabaseEngine.CreateBuilder("schema-crash");
        builder.Options.StorageStrategy = storage;
        return builder;
    }

    private static async Task<List<object?>> ValuesAsync(SqlDatabaseSession session, string sql, CancellationToken token = default)
    {
        await using var rows = (DatabaseResultSet)await session.ExecuteAsync(sql, cancellationToken: token);
        var values = new List<object?>();
        await foreach (var row in rows.GetRowsAsync(token)) { values.Add(row.GetValue(0)); }
        return values;
    }

    private sealed record Row(int Id, string? Text);
}
