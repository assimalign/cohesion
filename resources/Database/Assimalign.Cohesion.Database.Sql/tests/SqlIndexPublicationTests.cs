using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Indexing;
using Assimalign.Cohesion.Database.Sql.Catalog;
using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Sql.Tests.TestObjects;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Transactions;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Tests;

public sealed class SqlIndexPublicationTests
{
    [Theory(DisplayName = "Cohesion Test [Database.Sql] - Index publication: disjoint snapshots retain both trees after a crash")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CreateIndex_DisjointPublicationSnapshots_ShouldRetainBothRegistrationsAfterCrash(bool publishTable)
    {
        // Arrange: complete both real trees before either catalog description exists.
        // The explicit ordering exercises the publication race without scheduling threads.
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var storage = new CrashCaptureSqlStorageStrategy();
        await using var engine = await Builder(storage).BuildAsync(timeout.Token);
        var database = await engine.CreateDatabaseAsync("publication", timeout.Token);
        await using var session = await database.CreateSessionAsync(timeout.Token);
        await session.ExecuteAsync("CREATE TABLE a (Value INT)", cancellationToken: timeout.Token);
        await session.ExecuteAsync("CREATE TABLE b (Value INT)", cancellationToken: timeout.Token);
        database.Catalog.TryGetTable("dbo", "a", out var first).ShouldBeTrue();
        database.Catalog.TryGetTable("dbo", "b", out var second).ShouldBeTrue();
        var w = new SqlCatalogIndex(first.ObjectId, "W", ["Value"], true);
        var j = new SqlCatalogIndex(second.ObjectId, "J", ["Value"], true);
        await BuildTreeAsync(database, w, timeout.Token);
        await BuildTreeAsync(database, j, timeout.Token);
        var wSnapshot = Snapshot(database, w);
        var jSnapshot = Snapshot(database, j);
        wSnapshot.Length.ShouldBe(1);
        jSnapshot.Length.ShouldBe(1);
        var owners = wSnapshot.Concat(jSnapshot).Select(database.IndexManager.PageOwner).ToArray();
        var pages = owners.Select(owner => database.DataStorage.GetOwnerIndexPages(owner).ToArray()).ToArray();
        for (int pass = 0; pass < 3; pass++)
        {
            database.TableReclamation.Request();
            database.TableReclamation.RunBatch(timeout.Token);
            for (int tree = 0; tree < owners.Length; tree++)
            { database.DataStorage.GetOwnerIndexPages(owners[tree]).ShouldBe(pages[tree]); }
        }

        // Act: the second publisher's snapshot cannot contain the first publication.
        await database.Catalog.CreateIndexAsync(w, wSnapshot, timeout.Token);
        database.TableReclamation.RunBatch(timeout.Token);
        database.DataStorage.GetOwnerIndexPages(owners[1]).ShouldBe(pages[1]);
        if (publishTable)
        {
            await database.Catalog.PublishTableAsync(second, [j], jSnapshot, replaceExisting: true, timeout.Token);
        }
        else
        {
            await database.Catalog.CreateIndexAsync(j, jSnapshot, timeout.Token);
        }
        var crash = storage.CaptureDurableImages();

        // Assert: recovery must attach both trees before any checkpoint can repair them.
        await using var restarted = await Builder(crash).BuildAsync(timeout.Token);
        var recovered = await restarted.OpenDatabaseAsync("publication", timeout.Token);
        await using var writer = await recovered.CreateSessionAsync(timeout.Token);
        await writer.ExecuteAsync("INSERT INTO a VALUES (1)", cancellationToken: timeout.Token);
        await writer.ExecuteAsync("INSERT INTO b VALUES (1)", cancellationToken: timeout.Token);
        await SqlConstraintAssertions.ThrowAsync(async () =>
            await writer.ExecuteAsync("INSERT INTO a VALUES (1)", cancellationToken: timeout.Token));
        await SqlConstraintAssertions.ThrowAsync(async () =>
            await writer.ExecuteAsync("INSERT INTO b VALUES (1)", cancellationToken: timeout.Token));
        recovered.Catalog.GetIndexRegistrations().Count.ShouldBe(2);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Sql] - Index publication and retirement survive every write boundary")]
    public async Task Checkpoint_AfterPublication_ShouldRetainNewRegistrationAfterCrash()
    {
        await VerifyRegistrationCrashPointsAsync("CREATE INDEX extra ON a(id, v)", 5);
        await VerifyRegistrationCrashPointsAsync("DROP INDEX ix ON a", 3);
        await VerifyRegistrationCrashPointsAsync("DROP TABLE a", 2);
        await VerifyRegistrationCrashPointsAsync("rewrite", 4);

        // Arrange: both trees publish before checkpointing their file sets.
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var storage = new CrashCaptureSqlStorageStrategy();
        await using var engine = await Builder(storage).BuildAsync(timeout.Token);
        var database = await engine.CreateDatabaseAsync("publication", timeout.Token);
        await using var session = await database.CreateSessionAsync(timeout.Token);
        await session.ExecuteAsync("CREATE TABLE a (Value INT)", cancellationToken: timeout.Token);
        await session.ExecuteAsync("CREATE UNIQUE INDEX W ON a (Value)", cancellationToken: timeout.Token);
        await session.ExecuteAsync("CREATE TABLE b (Value INT)", cancellationToken: timeout.Token);
        await session.ExecuteAsync("CREATE UNIQUE INDEX J ON b (Value)", cancellationToken: timeout.Token);
        ulong generation = database.Catalog.DdlGeneration;

        // Act: checkpointing cannot republish the in-memory index directory.
        database.Coordinator.Checkpoint();
        SqlTestCatalog.Checkpoint(database);
        var crash = storage.CaptureDurableImages();

        // Assert
        await using var restarted = await Builder(crash).BuildAsync(timeout.Token);
        var recovered = await restarted.OpenDatabaseAsync("publication", timeout.Token);
        await using var writer = await recovered.CreateSessionAsync(timeout.Token);
        await writer.ExecuteAsync("INSERT INTO b VALUES (1)", cancellationToken: timeout.Token);
        recovered.Catalog.GetIndexRegistrations().Count.ShouldBe(2);
        recovered.Catalog.DdlGeneration.ShouldBe(generation);
    }

    [Theory(DisplayName = "Cohesion Test [Database.Sql] - Index checkpoint: checkpointing cannot resurrect a dropped or replaced tree")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Checkpoint_AfterDrop_ShouldKeepCurrentDirectoryAfterCrash(bool recreate)
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var storage = new CrashCaptureSqlStorageStrategy();
        await using var engine = await Builder(storage).BuildAsync(timeout.Token);
        var database = await engine.CreateDatabaseAsync("publication", timeout.Token);
        await using var session = await database.CreateSessionAsync(timeout.Token);
        await session.ExecuteAsync("CREATE TABLE a (Value INT)", cancellationToken: timeout.Token);
        await session.ExecuteAsync("CREATE UNIQUE INDEX W ON a (Value)", cancellationToken: timeout.Token);
        await session.ExecuteAsync("DROP INDEX W ON a", cancellationToken: timeout.Token);
        if (recreate)
        {
            await session.ExecuteAsync("INSERT INTO a VALUES (1)", cancellationToken: timeout.Token);
            await session.ExecuteAsync("CREATE UNIQUE INDEX W ON a (Value)", cancellationToken: timeout.Token);
        }
        var current = database.Catalog.GetIndexRegistrations();
        ulong generation = database.Catalog.DdlGeneration;

        // Act
        CheckpointAfterIndexDrop(database, timeout.Token);
        var crash = storage.CaptureDurableImages();

        // Assert
        await using var restarted = await Builder(crash).BuildAsync(timeout.Token);
        var recovered = await restarted.OpenDatabaseAsync("publication", timeout.Token);
        recovered.Catalog.GetIndexRegistrations().ShouldBe(current);
        recovered.Catalog.DdlGeneration.ShouldBe(generation);
        if (recreate)
        {
            await using var writer = await recovered.CreateSessionAsync(timeout.Token);
            await SqlConstraintAssertions.ThrowAsync(async () =>
                await writer.ExecuteAsync("INSERT INTO a VALUES (1)", cancellationToken: timeout.Token));
        }
    }

    [Theory(DisplayName = "Cohesion Test [Database.Sql] - Index publication: a replacement cannot attach its predecessor's tree")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CreateIndex_ReplacementDescriptionFirst_ShouldKeepReplacementTreeAfterCrash(bool publishTable)
    {
        // Arrange: the dropped and replacement indexes share table, name and uniqueness,
        // but index different values in different real trees.
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var storage = new CrashCaptureSqlStorageStrategy();
        await using var engine = await Builder(storage).BuildAsync(timeout.Token);
        var database = await engine.CreateDatabaseAsync("publication", timeout.Token);
        await using var session = await database.CreateSessionAsync(timeout.Token);
        await session.ExecuteAsync("CREATE TABLE a (OldValue INT, NewValue INT)", cancellationToken: timeout.Token);
        await session.ExecuteAsync("INSERT INTO a VALUES (10, 20)", cancellationToken: timeout.Token);
        await session.ExecuteAsync("CREATE UNIQUE INDEX W ON a (OldValue)", cancellationToken: timeout.Token);
        var stale = database.IndexManager.ExportRegistrations();
        database.Catalog.TryGetTable("dbo", "a", out var table).ShouldBeTrue();
        var replacement = new SqlCatalogIndex(table.ObjectId, "W", ["NewValue"], true);
        ulong retiredOwner = database.IndexManager.PageOwner(stale.Single());
        BTreeIndexRegistration[] current;
        // Keep the predecessor live until both trees exist: reclamation may otherwise
        // return its page to the allocator before the replacement reserves a root.
        var pin = await database.Coordinator.BeginSnapshotPinAsync(timeout.Token);
        try
        {
            await session.ExecuteAsync("DROP INDEX W ON a", cancellationToken: timeout.Token);
            database.TableReclamation.RunBatch(timeout.Token);
            database.DataStorage.GetOwnerIndexPageCount(retiredOwner).ShouldBeGreaterThan(0);
            var transaction = await database.Coordinator.BeginAsync(IsolationLevel.ReadCommitted, timeout.Token);
            ulong owner = await database.Catalog.ReserveIndexTreeOwnerAsync(table.ObjectId, timeout.Token);
            await database.Coordinator.ApplyStatementAsync(transaction, async bracket =>
            {
                var tree = await database.IndexManager.CreateIndexAsync(transaction, table.ObjectId, owner,
                    new IndexDefinition("W", IndexKind.BTree, IsUnique: true), timeout.Token);
                using var rows = database.DataStorage.GetUnitIterator(table.ObjectId);
                rows.MoveNext().ShouldBeTrue();
                var row = rows.Current;
                var stamps = SqlRowCodec.ReadStamps(row.Data.Span);
                await tree.InsertVersionAsync(bracket, IndexKey.From(new DatabaseKeyWriter().AppendInt32(20)),
                    SqlRecordLocation.Pack(row.PageId, row.SlotIndex), stamps.Writer, stamps.Deleter, timeout.Token);
                rows.MoveNext().ShouldBeFalse();
                return true;
            }, durable: true, timeout.Token);
            await database.Coordinator.CommitAsync(transaction, timeout.Token);
            current = database.IndexManager.ExportRegistrations().ToArray();
            stale.Single().RootPageId.ShouldBeGreaterThan(0);
            current.Single().RootPageId.ShouldNotBe(stale.Single().RootPageId);
            database.IndexManager.PageOwner(current.Single()).ShouldNotBe(retiredOwner);
            database.DataStorage.GetOwnerIndexPageCount(retiredOwner).ShouldBeGreaterThan(0);
        }
        finally { await database.Coordinator.RollbackAsync(pin, timeout.Token); }

        // Act: description-first publication must fail before it can expose the replacement.
        ulong generation = database.Catalog.DdlGeneration;
        await Should.ThrowAsync<SqlCatalogException>(async () =>
        {
            if (publishTable)
            {
                await database.Catalog.PublishTableAsync(table, [replacement], [], replaceExisting: true, timeout.Token);
            }
            else
            {
                await database.Catalog.CreateIndexAsync(replacement, [], timeout.Token);
            }
        });
        database.Catalog.TryGetIndex(table.ObjectId, "W", out _).ShouldBeFalse();
        database.Catalog.GetIndexRegistrations().ShouldBeEmpty();
        database.Catalog.DdlGeneration.ShouldBe(generation);
        var rejectedCrash = storage.CaptureDurableImages();
        await using (var rejectedEngine = await Builder(rejectedCrash).BuildAsync(timeout.Token))
        {
            var rejected = await rejectedEngine.OpenDatabaseAsync("publication", timeout.Token);
            rejected.Catalog.TryGetIndex(table.ObjectId, "W", out _).ShouldBeFalse();
            rejected.Catalog.GetIndexRegistrations().ShouldBeEmpty();
            rejected.Catalog.DdlGeneration.ShouldBe(generation);
        }
        if (publishTable)
        {
            await database.Catalog.PublishTableAsync(table, [replacement], current, replaceExisting: true, timeout.Token);
        }
        else
        {
            await database.Catalog.CreateIndexAsync(replacement, current, timeout.Token);
        }
        // An unrelated publication may still carry the stale root in its snapshot.
        // It must retain W's current registration, not replace it by snapshot order.
        await database.Catalog.PublishTableAsync(table, [], stale, replaceExisting: true, timeout.Token);
        CheckpointAfterIndexDrop(database, timeout.Token);
        var crash = storage.CaptureDurableImages();

        // Assert: recovery must seek and enforce the replacement's key, never the old key.
        await using var restarted = await Builder(crash).BuildAsync(timeout.Token);
        var recovered = await restarted.OpenDatabaseAsync("publication", timeout.Token);
        await using var writer = await recovered.CreateSessionAsync(timeout.Token);
        int newMatches = await CountRowsAsync(writer, "SELECT NewValue FROM a WHERE NewValue = 20", timeout.Token);
        int oldMatches = await CountRowsAsync(writer, "SELECT NewValue FROM a WHERE NewValue = 10", timeout.Token);
        newMatches.ShouldBe(1);
        oldMatches.ShouldBe(0);
        recovered.Catalog.GetIndexRegistrations().ShouldBe(current);
        await SqlConstraintAssertions.ThrowAsync(async () =>
            await writer.ExecuteAsync("INSERT INTO a VALUES (30, 20)", cancellationToken: timeout.Token));
    }

    private static void CheckpointAfterIndexDrop(SqlDatabase database, CancellationToken cancellationToken)
    {
        // Finish reclaiming the one-page tree so removing its catalog intent cannot race the raw checkpoint.
        database.TableReclamation.RunBatch(cancellationToken);
        database.Catalog.GetPendingTableReclamations().ShouldBeEmpty();
        database.Coordinator.Checkpoint();
        SqlTestCatalog.Checkpoint(database);
    }

    private static async Task VerifyRegistrationCrashPointsAsync(string operation, int expectedCount)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var token = timeout.Token;
        var storage = new CrashCaptureSqlStorageStrategy();
        await using var engine = SqlDatabaseEngine.Create("indexes", new() { StorageStrategy = storage });
        var database = await engine.CreateDatabaseAsync("db", token);
        await using var session = await database.CreateSessionAsync(token);
        foreach (string table in new[] { "a", "b" })
        {
            await session.ExecuteAsync($"CREATE TABLE {table} (id INT PRIMARY KEY, v INT)", cancellationToken: token);
            await session.ExecuteAsync($"CREATE INDEX ix ON {table}(v)", cancellationToken: token);
            await session.ExecuteAsync($"INSERT INTO {table} VALUES (1, 2)", cancellationToken: token);
        }
        database.Coordinator.Checkpoint(token);
        SqlTestCatalog.Checkpoint(database);
        var before = database.Catalog.GetIndexRegistrations();
        before.Count.ShouldBe(4);
        database.Catalog.TryGetTable("dbo", "a", out var original).ShouldBeTrue();
        var slots = RegistrationRecords(database);
        slots.Count.ShouldBe(before.Count);

        using var points = storage.RecordCrashPoints();
        if (operation == "rewrite") { await database.RewriteTableAsync(original, token); }
        else { await session.ExecuteAsync(operation, cancellationToken: token); }
        points.Dispose();

        var after = database.Catalog.GetIndexRegistrations();
        after.Count.ShouldBe(expectedCount);
        after.SequenceEqual(before).ShouldBeFalse();
        var current = RegistrationRecords(database);
        current.Count.ShouldBe(after.Count);
        foreach (var tree in before.Intersect(after))
        {
            // In particular, neither a relocated description nor slot reuse
            // should require moving any surviving registration.
            current[tree.RootPageId].ShouldBe(slots[tree.RootPageId]);
        }

        int oldImages = 0, newImages = 0;
        for (int i = 0; i < points.Count; i++)
        {
            await using var restart = SqlDatabaseEngine.Create("restart", new() { StorageStrategy = points.Open(i) });
            var recovered = await restart.OpenDatabaseAsync("db", token);
            var actual = recovered.Catalog.GetIndexRegistrations();
            bool previous = actual.SequenceEqual(before);
            if (previous) { oldImages++; }
            else
            {
                actual.ShouldBe(after, $"{operation} at write {i}");
                newImages++;
            }
            recovered.Catalog.TryGetTable("dbo", "a", out var target).ShouldBe(previous || operation != "DROP TABLE a");
            if (target is not null)
            {
                (target.ObjectId != original.ObjectId).ShouldBe(!previous && operation == "rewrite");
            }
            recovered.Catalog.Tables.Sum(table => recovered.Catalog.GetIndexes(table.ObjectId).Count).ShouldBe(actual.Count);
            var pin = await recovered.Coordinator.BeginSnapshotPinAsync(token);
            try
            {
                foreach (var tree in actual)
                {
                    recovered.Catalog.TryGetIndex(tree.ObjectId, tree.Definition.Name, out var description).ShouldBeTrue();
                    description.IsUnique.ShouldBe(tree.Definition.IsUnique);
                    using (var root = recovered.DataStorage.PageManager.GetPage((PageId)tree.RootPageId))
                    {
                        root.Page.OwnerId.ShouldBe(recovered.Catalog.PhysicalIndexOwner(tree));
                    }
                    recovered.IndexManager.TryGetIndex(tree.ObjectId, tree.Definition.Name, out var index).ShouldBeTrue();
                    await using var cursor = index.OpenCursor(pin.Snapshot, IndexKeyRange.All, cancellationToken: token);
                    (await cursor.MoveNextAsync(token)).ShouldBeTrue();
                    (await cursor.MoveNextAsync(token)).ShouldBeFalse();
                }
            }
            finally { await recovered.Coordinator.RollbackAsync(pin, token); }
        }
        oldImages.ShouldBeGreaterThan(0);
        newImages.ShouldBeGreaterThan(0);
    }

    private static Dictionary<long, (PageId Page, int Slot)> RegistrationRecords(SqlDatabase database)
    {
        var records = new Dictionary<long, (PageId, int)>();
        using var iterator = SqlTestCatalog.Scan(database);
        while (iterator.MoveNext())
        {
            var unit = iterator.Current;
            var reader = new DatabaseKeyReader(unit.Data.Span);
            if (reader.ReadInt32() != 3) { continue; }
            _ = reader.ReadInt64();
            _ = reader.ReadInt64();
            _ = reader.ReadString(out _);
            _ = reader.ReadInt8();
            _ = reader.ReadBoolean();
            records.Add(reader.ReadInt64(), (unit.PageId, unit.SlotIndex));
        }
        return records;
    }

    private static async Task<int> CountRowsAsync(SqlDatabaseSession session, string sql, CancellationToken cancellationToken)
    {
        await using var result = (DatabaseResultSet)await session.ExecuteAsync(sql, cancellationToken: cancellationToken);
        int count = 0;
        await foreach (var row in result.GetRowsAsync(cancellationToken))
        {
            count++;
        }
        return count;
    }

    private static BTreeIndexRegistration[] Snapshot(SqlDatabase database, SqlCatalogIndex added)
        => database.IndexManager.ExportRegistrations().Where(registration =>
            database.Catalog.TryGetIndex(registration.ObjectId, registration.Definition.Name, out _) ||
            registration.ObjectId == added.TableObjectId && registration.Definition.Name == added.Name).ToArray();

    private static async Task BuildTreeAsync(SqlDatabase database, SqlCatalogIndex index, CancellationToken cancellationToken)
    {
        var transaction = await database.Coordinator.BeginAsync(IsolationLevel.ReadCommitted, cancellationToken);
        ulong owner = await database.Catalog.ReserveIndexTreeOwnerAsync(index.TableObjectId, cancellationToken);
        await database.Coordinator.ApplyStatementAsync(transaction, async _ =>
            await database.IndexManager.CreateIndexAsync(transaction, index.TableObjectId, owner,
                new IndexDefinition(index.Name, IndexKind.BTree, index.IsUnique), cancellationToken),
            durable: true, cancellationToken);
        await database.Coordinator.CommitAsync(transaction, cancellationToken);
    }

    private static SqlDatabaseEngineBuilder Builder(CrashCaptureSqlStorageStrategy storage)
    {
        var builder = SqlDatabaseEngine.CreateBuilder("publication");
        builder.Options.StorageStrategy = storage;
        return builder;
    }
}
