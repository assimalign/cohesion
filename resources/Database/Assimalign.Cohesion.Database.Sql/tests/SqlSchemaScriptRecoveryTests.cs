using System;
using System.Collections.Generic;
using System.Diagnostics.Tracing;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Sql.Schema;
using Assimalign.Cohesion.Database.Sql.Schema.Migrations;
using Assimalign.Cohesion.Database.Sql.Tests.TestObjects;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Tests;

[Collection(nameof(SqlDatabaseEventSourceCollection))]
public sealed class SqlSchemaScriptRecoveryTests
{
    [Theory(DisplayName = "Cohesion Test [Sql] - Schema scripts recover every durable prefix including a visible final INSERT")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BuildAsync_CrashAtEveryWrite_ShouldRecoverExactlyOneRevision(bool upgrade)
    {
        // Arrange
        var storage = new CrashCaptureSqlStorageStrategy();
        var initial = SqlSchema.Create("app", db => db.Schema(s => s.Table("items", t =>
        {
            t.Column("Id").IntType().NotNull();
            t.Constraint("PK_items").PrimaryKey("Id");
        })));
        var desired = SqlSchema.Create("app", db => db.Schema(s => s.Table("items", t =>
        {
            t.Column("Id").IntType().NotNull();
            t.Constraint("PK_items").PrimaryKey("Id");
            t.Column("Text").TextType();
            t.Index("IX_items_Text").BTree("Text");
        })));
        string digest = desired.Compile().Hash;
        var seed = Builder(storage);
        if (upgrade) { seed.AddDatabase(initial); }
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
        SqlCatalogScript final;
        await using (var first = await Builder(storage).AddDatabase(desired).BuildAsync())
        {
            final = (await first.OpenDatabaseAsync("app")).Catalog.Scripts.Single(script => script.Name.StartsWith(upgrade ? "cs1.1." : "cs1.0.", StringComparison.Ordinal));
        }
        recording.Dispose();
        recording.Count.ShouldBeGreaterThan(10);
        SqlCatalog.ScriptReceiptCodec.Encode(final).Count.ShouldBeGreaterThan(1);
        var prefixes = new HashSet<int>();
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
                    var catalog = session.Database.Catalog;
                    var stored = catalog.Scripts.SingleOrDefault(receipt => receipt.Name == final.Name);
                    int prefix = stored?.CompletedStatements ?? 0;
                    if (stored is not null)
                    {
                        prefixes.Add(prefix);
                        stored.ContentHash.ShouldBe(final.ContentHash);
                        stored.StatementCount.ShouldBe(final.StatementCount);
                        stored.StatementObjects.ShouldBe(final.StatementObjects.Take(prefix));
                        stored.Objects.ShouldBe(final.Objects.Where(target => stored.StatementObjects.Contains(target)));
                        stored.StatementParameterTypes.Count.ShouldBe(prefix);
                        stored.StatementParameterTypes.ShouldAllBe(vector => vector.Count == 0);
                    }
                    // CREATE/ALTER TABLE and CREATE INDEX must cross the same boundary as their receipts.
                    bool items = catalog.TryGetTable("dbo", "items", out var table);
                    items.ShouldBe(upgrade || prefix >= 2);
                    if (items)
                    {
                        table!.Columns.Any(column => column.Name == "Text").ShouldBe(prefix >= (upgrade ? 1 : 2));
                        catalog.GetIndexes(table.ObjectId).Any(index => !index.IsPrimaryKey)
                            .ShouldBe(prefix >= final.StatementCount - 1);
                    }
                    bool history = (await ValuesAsync(session,
                        "SELECT TABLE_NAME FROM INFORMATION_SCHEMA.TABLES WHERE TABLE_NAME = '__cohesion_schema'", token)).Count != 0;
                    history.ShouldBe(upgrade || prefix >= 1);
                    if (history)
                    {
                        var digests = await ValuesAsync(session, "SELECT digest FROM dbo.__cohesion_schema WHERE part = 0", token);
                        visible = digests.Contains(digest);
                        digests.Count.ShouldBe((upgrade ? 1 : 0) + (visible ? 1 : 0));
                        if (prefix == final.StatementCount) { visible.ShouldBeTrue(); }
                        if (visible) { prefix.ShouldBeGreaterThanOrEqualTo(final.StatementCount - 1); }
                    }
                    if (receipts.FirstOrDefault(receipt => !receipt.IsComplete) is { } pending)
                    {
                        name ??= pending.Name;
                        pending.Name.ShouldBe(name);
                        interrupted = true;
                        if (visible) { prefix.ShouldBe(final.StatementCount - 1); }
                    }
                    return [];
                });
                database.Schema(desired);
            });
            await using var recovered = await builder.BuildAsync();
            var database = await recovered.OpenDatabaseAsync("app");
            await using var reader = await database.CreateSessionAsync();

            var complete = database.Catalog.Scripts.Single(receipt => receipt.Name == final.Name);
            complete.CompletedStatements.ShouldBe(final.StatementCount);
            complete.StatementObjects.ShouldBe(final.StatementObjects);
            // Assert: even where DML committed first, an identical receipt must finish without another INSERT.
            (await ValuesAsync(reader, "SELECT revision FROM dbo.__cohesion_schema ORDER BY revision"))
                .ShouldBe(upgrade ? new List<object?> { 1L, 2L } : new List<object?> { 1L }, $"crash point {point}");
            (await ValuesAsync(reader, "SELECT digest FROM dbo.__cohesion_schema ORDER BY revision"))[^1].ShouldBe(digest);
            if (upgrade) { (await ValuesAsync(reader, "SELECT Id FROM items")).ShouldBe([42]); }
            if (!interrupted || (visible ? sawLag : sawPrefix)) { continue; }
            if (visible) { sawLag = true; } else { sawPrefix = true; }

            var changed = Builder(recording.Open(point)).AddDatabase(initial);
            var refusal = await Should.ThrowAsync<SqlSchemaMigrationException>(async () => await changed.BuildAsync());
            refusal.Diagnostics[0].Code.ShouldBe("CS03202");
            refusal.Message.ShouldContain(name!);
            var verify = Builder(recording.Open(point)).AddDatabase("app", db =>
            {
                db.Schema(desired);
                db.Provisioning = SqlProvisioningMode.Verify;
            });
            (await Should.ThrowAsync<SqlSchemaMigrationException>(async () => await verify.BuildAsync())).Diagnostics[0].Code.ShouldBe("CS03202");

            // Reopen the recovered image and verify completion through the public receipt snapshot.
            var image = recording.Open(point);
            await using (var apply = await Builder(image).AddDatabase(desired).BuildAsync()) { }
            await using var verified = await Builder(image.CaptureDurableImages()).AddDatabase("app", db =>
            {
                db.Provisioning = SqlProvisioningMode.Verify;
                db.Scripts((_, receipts, _) =>
                {
                    receipts.Count.ShouldBe((int)expected);
                    receipts.ShouldAllBe(receipt => receipt.IsComplete);
                    return ValueTask.FromResult<IReadOnlyList<SqlScript>>([]);
                });
                db.Schema(desired);
            }).BuildAsync();
        }
        prefixes.Order().ShouldBe(Enumerable.Range(0, final.StatementCount + 1));
        sawPrefix.ShouldBeTrue();
        sawLag.ShouldBeTrue();
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - A crash during a schema receipt update never exposes uncommitted records")]
    public async Task BuildAsync_CrashBetweenReceiptRecords_ShouldRecoverThePreviousChain()
    {
        // Arrange. Start a real transition, then stop after the bootstrap DDL.
        var desired = SqlSchema.Create("app", db => db.Schema(s => s.Table("items", t =>
        {
            t.Column("Id").IntType().NotNull();
            t.Constraint("PK_items").PrimaryKey("Id");
        })));
        var storage = new CrashCaptureSqlStorageStrategy();
        using var listener = new EventSourceRecorder(SqlDatabaseEventSource.Log, EventLevel.Verbose);
        CrashCaptureSqlStorageStrategy? bootstrap = null;
        listener.EventWritten += (_, entry) =>
        {
            if (entry.EventId == 12 && entry.Payload?[0] is "app") { bootstrap ??= storage.CaptureDurableImages(); }
        };
        SqlCatalogScript complete;
        await using (var seed = await Builder(storage).AddDatabase(desired).BuildAsync())
        {
            complete = (await seed.OpenDatabaseAsync("app")).Catalog.Scripts.ShouldHaveSingleItem();
        }
        listener.DisableEvents(SqlDatabaseEventSource.Log);
        storage = bootstrap.ShouldNotBeNull();
        var images = new List<CrashCaptureSqlStorageStrategy>();
        await using (var open = await Builder(storage).BuildAsync())
        {
            var database = await open.OpenDatabaseAsync("app");
            var before = database.Catalog.Scripts.ShouldHaveSingleItem();
            before.CompletedStatements.ShouldBe(1);
            var catalog = SqlTestCatalog.Storage(database);
            var locations = new Dictionary<(int, int), (PageId Page, int Slot)>();
            using (var iterator = SqlTestCatalog.Scan(catalog))
            {
                while (iterator.MoveNext())
                {
                    var unit = iterator.Current;
                    if (unit.Kind != 12) { continue; }
                    locations.Add(SqlCatalog.ScriptReceiptCodec.Key(unit.Data.Span), (unit.PageId, unit.SlotIndex));
                }
            }
            var after = new SqlCatalogScript(complete.Name, complete.ContentHash, complete.StatementCount, 2,
                before.BaseGeneration, before.Generation + 1, complete.Objects, complete.StatementObjects.Take(2).ToArray());

            // Act. Force journal durability after the header and after each continuation,
            // while the transaction is still open. Normal commit can buffer all writes together.
            using var transaction = catalog.BeginTransaction();
            foreach (byte[] part in SqlCatalog.ScriptReceiptCodec.Encode(after))
            {
                var location = locations[SqlCatalog.ScriptReceiptCodec.Key(part)];
                SqlTestCatalog.Update(catalog, transaction, location.Page, location.Slot, part);
                catalog.WriteAheadJournal.Flush(forceDurable: true);
                images.Add(storage.CaptureDurableImages());
            }
        }

        // Assert. Every torn write must undo to the complete bootstrap receipt before retry.
        images.Count.ShouldBe(4);
        foreach (var image in images)
        {
            var builder = Builder(image).AddDatabase("app", db =>
            {
                db.Scripts((session, _, _) =>
                {
                    var catalog = session.Database.Catalog;
                    var receipt = catalog.Scripts.ShouldHaveSingleItem();
                    receipt.CompletedStatements.ShouldBe(1);
                    receipt.Objects.ShouldBe(complete.Objects.Take(1));
                    receipt.StatementObjects.ShouldBe(complete.StatementObjects.Take(1));
                    catalog.Tables.ShouldHaveSingleItem().Name.ShouldBe("__cohesion_schema");
                    return ValueTask.FromResult<IReadOnlyList<SqlScript>>([]);
                });
                db.Schema(desired);
            });
            await using var recovered = await builder.BuildAsync();
            var database = await recovered.OpenDatabaseAsync("app");
            database.Catalog.Scripts.ShouldHaveSingleItem().CompletedStatements.ShouldBe(complete.StatementCount);
            await using var reader = await database.CreateSessionAsync();
            (await ValuesAsync(reader, "SELECT digest FROM dbo.__cohesion_schema")).ShouldBe([desired.Compile().Hash]);
        }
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
}
