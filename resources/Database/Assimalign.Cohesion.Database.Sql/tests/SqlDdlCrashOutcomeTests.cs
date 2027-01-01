using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Sql.Tests.TestObjects;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Tests;

/// <summary>
/// Crash witnesses for the catalog publication and statement commit.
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
        using var files = storage.CreateStorage("db");
        var catalog = SqlTestCatalog.Open(files);
        await catalog.CreateTableAsync("dbo", "items", [new SqlCatalogColumn("id", new DatabaseTypeInfo(DatabaseType.Int32))],
            cancellationToken: timeout.Token);
        catalog.RecordSpaceFormatVersion.ShouldBe(0);
        var before = storage.GetDurableImage("db");
        long last = files.WriteAheadJournal.LastLsn;

        // Act
        var failure = Should.Throw<DatabaseException>(() =>
        {
            SqlDatabase.ConstructionState state = default;
            try
            {
                using var database = new SqlDatabase("db", engine, files, recover: false, resume: false,
                    Collation.Binary, ref state, timeout.Token);
            }
            finally { state.Coordinator?.DisposeAsync().AsTask().GetAwaiter().GetResult(); }
        });

        // Assert
        failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS06041");
        files.IsOffline.ShouldBeTrue();
        var copy = storage.GetDurableImage("db");
        using var recovered = SqlTestCatalog.OpenStorage(Buffer(copy.Data), Buffer(copy.Journal), Buffer(copy.Backup));
        var persisted = SqlTestCatalog.Open(recovered);
        persisted.RecordSpaceFormatVersion.ShouldBe(0);
        persisted.Tables.ShouldHaveSingleItem().Name.ShouldBe("items");
        files.WriteAheadJournal.LastLsn.ShouldBe(last);
        var after = storage.GetDurableImage("db");
        after.Data.ShouldBe(before.Data);
        after.Journal.ShouldBe(before.Journal);
        after.Backup.ShouldBe(before.Backup);

        static MemoryStream Buffer(byte[] bytes)
        {
            var stream = new MemoryStream();
            stream.Write(bytes);
            stream.Position = 0;
            return stream;
        }
    }

    /// <summary>
    /// A sequence definition, its identity and the generation share one catalog commit.
    /// </summary>
    /// <param name="durability">The crash model used by the captured journal images.</param>
    /// <returns>The asynchronous test.</returns>
    [Theory(DisplayName = "Cohesion Test [Database.Sql] - CreateSequence: Publication consumes its identity with the sequence")]
    [InlineData(StorageCommitDurability.Synchronous)]
    [InlineData(StorageCommitDurability.Grouped)]
    [InlineData(StorageCommitDurability.None)]
    public async Task CreateSequenceAsync_CatalogWrite_ShouldPublishOneGenerationWithItsIdentityAsync(StorageCommitDurability durability)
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
        await catalog.CreateSequenceAsync("dbo", "items", new(), token);
        points.Dispose();

        // Assert
        var observed = new HashSet<bool>();
        for (int point = 0; point < points.Count; point++)
        {
            await using var reopened = CreateEngine(points.Open(point));
            var recovered = (await reopened.OpenDatabaseAsync("db", token)).Catalog;
            var sequence = recovered.FindSequence("dbo", "items");
            bool present = sequence is not null;
            observed.Add(present);
            if (sequence is not null) { sequence.ObjectId.ShouldBe(next); }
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
        using var points = storage.RecordCrashPoints();
        await ExecuteAsync(session, "COMMIT", token);
        points.Dispose();
        var ended = storage.CaptureDurableImages();

        // Assert
        (await ReadFunctionAsync(staged)).ShouldBe(2);
        (await ReadFunctionAsync(published.ShouldNotBeNull())).ShouldBe(3);
        (await ReadFunctionAsync(ended)).ShouldBe(3);
        int last = 2;
        for (int point = 0; point < points.Count; ++point)
        {
            var image = points.Open(point);
            int value = await ReadFunctionAsync(image);
            value.ShouldBeInRange(last, 3);
            (await ReadFunctionAsync(image.CaptureDurableImages())).ShouldBe(value);
            last = value;
        }
        last.ShouldBe(3);

        async Task<int> ReadFunctionAsync(CrashCaptureSqlStorageStrategy image)
        {
            await using var reopened = CreateEngine(image);
            var current = await reopened.OpenDatabaseAsync("db", token);
            current.Catalog.GetPendingTableReclamations().ShouldBeEmpty();
            await using var reader = await current.CreateSessionAsync(token);
            await using var result = (DatabaseResultSet)await reader.ExecuteAsync("SELECT advance(1)", cancellationToken: token);
            var values = new List<object?>();
            await foreach (var row in result.GetRowsAsync(token)) { values.Add(row.GetValue(0)); }
            int value = values.ShouldHaveSingleItem().ShouldBeOfType<int>();
            current.Catalog.DdlGeneration.ShouldBe(value == 2 ? generation : generation + 1);
            return value;
        }
    }

    /// <summary>
    /// Recovers at each write and drain, then opens the recovered files again.
    /// </summary>
    /// <param name="step">The heap or index mutation to interrupt.</param>
    /// <returns>The asynchronous test.</returns>
    [Theory(DisplayName = "Cohesion Test [Database.Sql] - Open: Each journal prefix keeps rows, trees and reclamation consistent")]
    [InlineData("create")]
    [InlineData("insert")]
    [InlineData("index")]
    [InlineData("truncate")]
    [InlineData("rewrite")]
    [InlineData("drop")]
    public async Task OpenDatabaseAsync_InterruptedStatement_ShouldConvergeAtEveryDrainAsync(string step)
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var token = timeout.Token;
        var storage = new CrashCaptureSqlStorageStrategy();
        await using var engine = CreateEngine(storage);
        var database = await engine.CreateDatabaseAsync("db", token);
        await using var session = await database.CreateSessionAsync(token);
        const string create = "CREATE TABLE items(id INT PRIMARY KEY, v INT)";
        const string insert = "INSERT INTO items VALUES (1, 11)";
        if (step != "create") { await ExecuteAsync(session, create, token); }
        if (step is not ("insert" or "create")) { await ExecuteAsync(session, insert, token); }
        ulong initial = database.Catalog.Tables.SingleOrDefault()?.ObjectId ?? database.Catalog.NextReservedIdentity;
        bool freedWithIntent = false;
        database.TableReclamation.AfterBatch = (owner, _) =>
        {
            if (owner == initial && database.DataStorage.GetOwnerPageCount(owner) == 0)
            {
                freedWithIntent = SqlTestCatalog.HasIntent(database, owner);
                database.DataStorage.EnsureCommitDurable(database.DataStorage.WriteAheadJournal.LastLsn);
            }
        };

        // Act
        using var points = storage.RecordCrashPoints();
        int prepared = 0;
        void CapturePreparation()
        {
            var journal = database.DataStorage.WriteAheadJournal;
            journal.LastLsn.ShouldBeGreaterThan(journal.DurableLsn);
            points.Capture();
            database.DataStorage.EnsureCommitDurable(journal.LastLsn);
            journal.DurableLsn.ShouldBe(journal.LastLsn);
            points.Capture();
            prepared++;
        }
        SqlPlanExecutor.TruncatePrepared = CapturePreparation;
        SqlPlanExecutor.RewriteStage = (stage, _) => { if (stage == "Prepared") { CapturePreparation(); } };
        try
        {
            await ExecuteAsync(session, step switch
            {
                "create" => create,
                "insert" => insert,
                "index" => "CREATE INDEX ix ON items(v)",
                "truncate" => "TRUNCATE TABLE items",
                "rewrite" => "ALTER TABLE items ALTER COLUMN v TYPE BIGINT",
                "drop" => "DROP TABLE items",
                _ => throw new ArgumentOutOfRangeException(nameof(step))
            }, token);
        }
        finally
        {
            SqlPlanExecutor.TruncatePrepared = null;
            SqlPlanExecutor.RewriteStage = null;
        }
        prepared.ShouldBe(step is "truncate" or "rewrite" ? 1 : 0);
        await ReclamationWait.WaitDoneAsync(database, [], token);
        database.DataStorage.EnsureCommitDurable(database.DataStorage.WriteAheadJournal.LastLsn);
        points.Dispose();

        // Assert
        if (step == "drop") { freedWithIntent.ShouldBeTrue(); }
        var outcomes = new HashSet<bool>();
        for (int point = 0; point < points.Count; ++point)
        {
            var image = points.Open(point);
            bool? first = null;
            for (int pass = 0; pass < 2; ++pass)
            {
                await using var reopened = CreateEngine(image);
                if (pass == 1)
                {
                    reopened.BeforeProvisioning = current => current.Catalog.GetPendingTableReclamations().ShouldBeEmpty();
                }
                var current = await reopened.OpenDatabaseAsync("db", token);
                await ReclamationWait.WaitDoneAsync(current, [], token);
                SqlTableReclamationTests.AssertPageAccounting(current);
                var trees = current.Catalog.GetIndexRegistrations();
                bool exists = current.Catalog.TryGetTable("dbo", "items", out var table);
                int rows = 0;
                if (exists)
                {
                    await using var reader = await current.CreateSessionAsync(token);
                    await using var result = (DatabaseResultSet)await reader.ExecuteAsync("SELECT id, v FROM items", cancellationToken: token);
                    await foreach (var row in result.GetRowsAsync(token))
                    {
                        row.GetValue(0).ShouldBe(1);
                        Convert.ToInt64(row.GetValue(1)).ShouldBe(11);
                        rows++;
                    }
                    rows.ShouldBeInRange(0, 1);
                    if (step == "create") { rows.ShouldBe(0); }
                    if (step is "index" or "rewrite" or "drop") { rows.ShouldBe(1); }
                    if (step == "truncate") { rows.ShouldBe(table!.ObjectId == initial ? 1 : 0); }
                    trees.Count.ShouldBe(current.Catalog.GetIndexes(table!.ObjectId).Count);
                    trees.Count.ShouldBeInRange(1, step == "index" ? 2 : 1);
                    foreach (var tree in trees)
                    {
                        tree.ObjectId.ShouldBe(table.ObjectId);
                        await ReclamationWait.ReadSurvivingTreeAsync(current, tree, rows, token);
                    }
                }
                else
                {
                    (step is "drop" or "create").ShouldBeTrue();
                    trees.ShouldBeEmpty();
                }
                if (table?.ObjectId != initial) { current.DataStorage.GetOwnerPages(initial).ShouldBeEmpty(); }
                bool applied = step switch
                {
                    "create" => exists,
                    "insert" => rows != 0,
                    "index" => trees.Count == 2,
                    "drop" => !exists,
                    _ => table!.ObjectId != initial
                };
                if (first is not null) { applied.ShouldBe(first.Value); }
                outcomes.Add(applied);
                first = applied;
                current.DataStorage.EnsureCommitDurable(current.DataStorage.WriteAheadJournal.LastLsn);
                image = image.CaptureDurableImages();
            }
        }
        outcomes.ShouldBe([false, true], ignoreOrder: true);
    }

    /// <summary>
    /// Recovery scrub and version purge see neither a writer nor a deleter on catalog slots.
    /// </summary>
    /// <returns>The asynchronous test.</returns>
    [Fact(DisplayName = "Cohesion Test [Database.Sql] - Recovery: Scrub and purge preserve every catalog slot")]
    public async Task OpenDatabaseAsync_AbortedWriterAndCommittedDelete_ShouldPreserveCatalogBytesAsync()
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        var strategy = new CrashCaptureSqlStorageStrategy();
        await using var engine = CreateEngine(strategy);
        var database = await engine.CreateDatabaseAsync("db", token);
        await using var session = await database.CreateSessionAsync(token);
        await ExecuteAsync(session, "CREATE TABLE items(id INT PRIMARY KEY)", token);
        await ExecuteAsync(session, "INSERT INTO items VALUES (1), (2)", token);
        await ExecuteAsync(session, "DELETE FROM items WHERE id = 1", token);
        await ExecuteAsync(session, "BEGIN", token);
        await ExecuteAsync(session, "INSERT INTO items VALUES (3)", token);
        database.DataStorage.EnsureCommitDurable(database.DataStorage.WriteAheadJournal.LastLsn);
        string[] before = Capture(database);
        before.Length.ShouldBeGreaterThan(3);

        // Act
        await using var reopened = CreateEngine(strategy.CaptureDurableImages());
        var recovered = await reopened.OpenDatabaseAsync("db", token);
        Capture(recovered).ShouldBe(before);
        recovered.Coordinator.RunVersionPurgePass(token);

        // Assert
        Capture(recovered).ShouldBe(before);
        await using var reader = await recovered.CreateSessionAsync(token);
        await using var result = (DatabaseResultSet)await reader.ExecuteAsync("SELECT id FROM items", cancellationToken: token);
        var values = new List<object?>();
        await foreach (var row in result.GetRowsAsync(token)) { values.Add(row.GetValue(0)); }
        values.ShouldHaveSingleItem().ShouldBe(2);
        await ReclamationWait.ReadSurvivingTreeAsync(recovered, recovered.Catalog.GetIndexRegistrations().Single(), 1, token);

        static string[] Capture(SqlDatabase current)
        {
            using var iterator = SqlTestCatalog.Scan(current);
            var slots = new List<string>();
            while (iterator.MoveNext())
            {
                var slot = iterator.Current;
                slots.Add($"{slot.PageId}/{slot.SlotIndex}/{Convert.ToHexString(slot.Bytes.Span)}");
            }
            return slots.ToArray();
        }
    }

    /// <summary>
    /// DROP CONSTRAINT on a primary key removes the key and its index in one catalog commit.
    /// </summary>
    /// <param name="durability">The crash model used by the captured journal images.</param>
    /// <returns>The asynchronous test.</returns>
    [Theory(DisplayName = "Cohesion Test [Database.Sql] - DropConstraint: A crash leaves the old primary key or none (#2266)")]
    [InlineData(StorageCommitDurability.Synchronous)]
    [InlineData(StorageCommitDurability.Grouped)]
    [InlineData(StorageCommitDurability.None)]
    public async Task ExecuteAsync_DropPrimaryKey_ShouldRecoverOldKeyOrNoneAsync(StorageCommitDurability durability)
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var token = timeout.Token;
        var storage = new CrashCaptureSqlStorageStrategy(durability);
        await using var engine = CreateEngine(storage);
        var database = await engine.CreateDatabaseAsync("db", token);
        await using var session = await database.CreateSessionAsync(token);
        await ExecuteAsync(session, "CREATE TABLE items(id INT, b INT, v INT, CONSTRAINT pk PRIMARY KEY (id, b))", token);
        await ExecuteAsync(session, "INSERT INTO items VALUES(1, 1, 11), (2, 2, 22)", token);
        ulong generation = database.Catalog.DdlGeneration;

        // Act
        using var points = storage.RecordCrashPoints();
        await ExecuteAsync(session, "ALTER TABLE items DROP CONSTRAINT pk", token);
        points.Dispose();

        // Assert
        var observed = new HashSet<bool>();
        for (int point = 0; point < points.Count; point++)
        {
            await using var reopened = CreateEngine(points.Open(point));
            var current = await reopened.OpenDatabaseAsync("db", token);
            var catalog = current.Catalog;
            catalog.TryGetTable("dbo", "items", out var table).ShouldBeTrue();
            var indexes = catalog.GetIndexes(table.ObjectId);
            bool keyed = table.PrimaryKeyColumns.Count != 0;
            observed.Add(keyed);
            table.PrimaryKeyColumns.ShouldBe(keyed ? ["id", "b"] : []);
            indexes.Select(index => $"{index.Name}:{index.IsPrimaryKey}").ShouldBe(keyed ? ["pk:True"] : []);
            catalog.GetIndexRegistrations().Count.ShouldBe(keyed ? 1 : 0);
            catalog.DdlGeneration.ShouldBe(keyed ? generation : generation + 1);
            table.Columns.Select(column => column.IsNullable).ShouldBe([false, false, true]);
            await using var reader = await current.CreateSessionAsync(token);
            bool refused;
            try { refused = (await reader.ExecuteAsync("INSERT INTO items VALUES(1, 1, 33)", cancellationToken: token)).Diagnostics.Count != 0; }
            catch (DatabaseException) { refused = true; }
            refused.ShouldBe(keyed);
            await using var rows = (DatabaseResultSet)await reader.ExecuteAsync("SELECT count(*) FROM items WHERE id = 1", cancellationToken: token);
            await foreach (var row in rows.GetRowsAsync(token)) { row.GetValue(0).ShouldBe(keyed ? 1L : 2L); }
        }
        observed.Count.ShouldBe(2);
    }

    private static SqlDatabaseEngine CreateEngine(CrashCaptureSqlStorageStrategy storage)
        => SqlDatabaseEngine.Create("ddl", new() { StorageStrategy = storage, Durability = storage.Durability });

    private static async Task ExecuteAsync(SqlDatabaseSession session, string sql, CancellationToken token)
        => (await session.ExecuteAsync(sql, cancellationToken: token)).Diagnostics.ShouldBeEmpty();
}
