using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Sql.Catalog;
using Assimalign.Cohesion.Database.Sql.Tests.TestObjects;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Tests;

/// <summary>
/// Crash witnesses for the current independent catalog and data publications.
/// </summary>
[Collection(SqlTimingCollection.Name)]
public sealed class SqlDdlCrashOutcomeTests
{
    /// <summary>
    /// Isolate the nonempty-table guard by leaving the format version at zero.
    /// </summary>
    /// <returns>The asynchronous test.</returns>
    [Fact(DisplayName = "Cohesion Test [Database.Sql] - Create: An unmarked catalog with a table is never stamped")]
    public async Task Create_UnmarkedCatalogWithTable_ShouldRefuseBeforeStampingAsync()
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var storage = new CrashCaptureSqlStorageStrategy();
        await using var engine = CreateEngine(storage);
        using var data = storage.CreateStorage("db", catalog: false);
        using var metadata = storage.CreateStorage("db", catalog: true);
        var catalog = SqlCatalog.Open(metadata);
        await catalog.CreateTableAsync("dbo", "items", [new SqlCatalogColumn("id", new DatabaseTypeInfo(DatabaseType.Int32))],
            cancellationToken: timeout.Token);
        catalog.RecordSpaceFormatVersion.ShouldBe(0);
        var before = storage.GetDurableImage("db", catalog: true);
        long last = metadata.WriteAheadJournal.LastLsn;

        // Act
        var failure = Should.Throw<DatabaseException>(() =>
        {
            using var database = new SqlDatabase("db", engine, data, metadata, catalog, recover: false, timeout.Token);
        });

        // Assert
        failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS06041");
        catalog.RecordSpaceFormatVersion.ShouldBe(0);
        catalog.Tables.ShouldHaveSingleItem().Name.ShouldBe("items");
        metadata.WriteAheadJournal.LastLsn.ShouldBe(last);
        var after = storage.GetDurableImage("db", catalog: true);
        after.Data.ShouldBe(before.Data);
        after.Journal.ShouldBe(before.Journal);
        after.Backup.ShouldBe(before.Backup);
    }

    /// <summary>
    /// Trace direct publication independently of the executor's two-step table creation.
    /// </summary>
    /// <param name="durability">The crash model used by the captured journal images.</param>
    /// <returns>The asynchronous test.</returns>
    [Theory(DisplayName = "Cohesion Test [Database.Sql] - CreateTable: Direct catalog creation consumes its identity with the table")]
    [InlineData(StorageCommitDurability.Synchronous)]
    [InlineData(StorageCommitDurability.Grouped)]
    [InlineData(StorageCommitDurability.None)]
    public async Task CreateTableAsync_DirectCatalogWrite_ShouldPublishOneGenerationWithItsIdentityAsync(StorageCommitDurability durability)
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        var token = timeout.Token;
        var storage = new CrashCaptureSqlStorageStrategy(durability);
        await using var engine = CreateEngine(storage);
        var catalog = (await engine.CreateDatabaseAsync("db", token)).Catalog;
        ulong next = catalog.NextReservedIdentity;
        ulong generation = catalog.DdlGeneration;

        // Act
        using var points = storage.RecordCrashPoints();
        await catalog.CreateTableAsync("dbo", "items", [new SqlCatalogColumn("id", new DatabaseTypeInfo(DatabaseType.Int32))],
            cancellationToken: token);
        points.Dispose();

        // Assert
        var observed = new HashSet<bool>();
        for (int point = 0; point < points.Count; point++)
        {
            await using var reopened = CreateEngine(points.Open(point));
            var recovered = (await reopened.OpenDatabaseAsync("db", token)).Catalog;
            bool present = recovered.TryGetTable("dbo", "items", out var table);
            observed.Add(present);
            if (present) { table.ObjectId.ShouldBe(next); }
            recovered.NextReservedIdentity.ShouldBe(present ? next + 1 : next);
            recovered.DdlGeneration.ShouldBe(present ? generation + 1 : generation);
            recovered.GetPendingTableReclamations().ShouldBeEmpty();
        }
        observed.Count.ShouldBe(2);
    }

    /// <summary>
    /// Track each separate tree reservation until publication or reclamation.
    /// </summary>
    /// <param name="alter">Whether to backfill an existing heap or build both keys of a new table.</param>
    /// <returns>The asynchronous test.</returns>
    [Theory(DisplayName = "Cohesion Test [Database.Sql] - Execute: Unique trees are either pending owners or fully published constraints")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExecuteAsync_ConstraintBuild_ShouldRecoverEveryReservedOwnerAsync(bool alter)
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var token = timeout.Token;
        var storage = new CrashCaptureSqlStorageStrategy();
        await using var engine = CreateEngine(storage);
        var database = await engine.CreateDatabaseAsync("db", token);
        await using var session = await database.CreateSessionAsync(token);
        if (alter)
        {
            await ExecuteAsync(session, "CREATE TABLE items(id INT, v INT)", token);
            await ExecuteAsync(session, "INSERT INTO items VALUES(1, 11), (2, 22)", token);
        }
        ulong generation = database.Catalog.DdlGeneration;
        ulong next = database.Catalog.NextReservedIdentity;
        ulong firstTree = alter ? next : next + 1;
        int trees = alter ? 1 : 2;
        string sql = alter ? "ALTER TABLE items ADD CONSTRAINT uq UNIQUE(v)"
            : "CREATE TABLE items(id INT PRIMARY KEY, v INT UNIQUE)";

        // Act
        using var points = storage.RecordCrashPoints();
        await ExecuteAsync(session, sql, token);
        points.Dispose();

        // Assert. Capture the intents before the worker can consume them on reopen.
        var sizes = new HashSet<int>();
        bool sawPublication = false;
        for (int point = 0; point < points.Count; point++)
        {
            await using var reopened = CreateEngine(points.Open(point));
            IReadOnlyList<ulong> pending = [];
            reopened.BeforeProvisioning = db => pending = db.Catalog.GetPendingTableReclamations();
            var current = await reopened.OpenDatabaseAsync("db", token);
            var catalog = current.Catalog;
            var registrations = catalog.GetIndexRegistrations();
            bool published = registrations.Count != 0;
            catalog.TryGetTable("dbo", "items", out var table).ShouldBe(alter || published);
            if (table is not null)
            {
                var indexes = catalog.GetIndexes(table.ObjectId);
                indexes.Count.ShouldBe(published ? trees : 0);
                indexes.ShouldAllBe(index => index.IsUnique);
            }
            if (published)
            {
                sawPublication = true;
                pending.ShouldBeEmpty();
                catalog.DdlGeneration.ShouldBe(generation + (alter ? 1UL : 2UL));
                catalog.NextReservedIdentity.ShouldBe(firstTree + (ulong)trees);
                registrations.Count.ShouldBe(trees);
                foreach (var registration in registrations)
                {
                    await ReclamationWait.ReadSurvivingTreeAsync(current, registration, alter ? 2 : 0, token);
                }
            }
            else
            {
                sizes.Add(pending.Count);
                pending.ShouldBe(Enumerable.Range(0, pending.Count).Select(i => firstTree + (ulong)i), ignoreOrder: true);
                bool reservedTable = !alter && catalog.NextReservedIdentity != next;
                catalog.DdlGeneration.ShouldBe(reservedTable ? generation + 1 : generation);
                catalog.NextReservedIdentity.ShouldBe(next + (reservedTable ? 1UL : 0UL) + (ulong)pending.Count);
                await ReclamationWait.WaitDoneAsync(current, pending, token);
            }
        }
        sizes.ShouldBe(Enumerable.Range(0, trees + 1), ignoreOrder: true);
        sawPublication.ShouldBeTrue();
    }

    /// <summary>
    /// Compare the definition at staging, binding invalidation and transaction end.
    /// </summary>
    /// <param name="durability">The crash model used by the captured journal images.</param>
    /// <returns>The asynchronous test.</returns>
    [Theory(DisplayName = "Cohesion Test [Database.Sql] - Commit: Staged replacement becomes durable before the logical end")]
    [InlineData(StorageCommitDurability.Synchronous)]
    [InlineData(StorageCommitDurability.Grouped)]
    [InlineData(StorageCommitDurability.None)]
    public async Task CommitAsync_StagedFunction_ShouldSurviveFromCatalogPublicationAsync(StorageCommitDurability durability)
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        var token = timeout.Token;
        var storage = new CrashCaptureSqlStorageStrategy(durability);
        await using var engine = CreateEngine(storage);
        var database = await engine.CreateDatabaseAsync("db", token);
        await using var session = await database.CreateSessionAsync(token);
        await ExecuteAsync(session, "CREATE FUNCTION advance(p INT) RETURNS INT RETURN p + 1", token);
        ulong generation = database.Catalog.DdlGeneration;
        await ExecuteAsync(session, "BEGIN", token);
        await ExecuteAsync(session, "CREATE OR REPLACE FUNCTION advance(p INT) RETURNS INT RETURN p + 2", token);
        var staged = storage.CaptureDurableImages();
        CrashCaptureSqlStorageStrategy? published = null;
        // ReplaceFunctionAsync invalidates the binding after its own commit, before
        // SqlFunctionReplacement returns to the coordinator to end the transaction.
        database.Catalog.FunctionInvalidated += _ => published = storage.CaptureDurableImages();

        // Act
        await ExecuteAsync(session, "COMMIT", token);
        var ended = storage.CaptureDurableImages();

        // Assert
        foreach (var (image, value) in new[] { (staged, 2), (published.ShouldNotBeNull(), 3), (ended, 3) })
        {
            await using var reopened = CreateEngine(image);
            var current = await reopened.OpenDatabaseAsync("db", token);
            current.Catalog.DdlGeneration.ShouldBe(value == 2 ? generation : generation + 1);
            await using var reader = await current.CreateSessionAsync(token);
            await using var result = (DatabaseResultSet)await reader.ExecuteAsync("SELECT advance(1)", cancellationToken: token);
            var values = new List<object?>();
            await foreach (var row in result.GetRowsAsync(token)) { values.Add(row.GetValue(0)); }
            values.ShouldHaveSingleItem().ShouldBe(value);
        }
    }

    private static SqlDatabaseEngine CreateEngine(CrashCaptureSqlStorageStrategy storage)
        => SqlDatabaseEngine.Create("ddl", new() { StorageStrategy = storage, Durability = storage.Durability });

    private static async Task ExecuteAsync(SqlDatabaseSession session, string sql, CancellationToken token)
        => (await session.ExecuteAsync(sql, cancellationToken: token)).Diagnostics.ShouldBeEmpty();
}
