using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Indexing;
using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Sql.Tests.TestObjects;
using Assimalign.Cohesion.Database.Transactions;

using Shouldly;
using Xunit;

using static Assimalign.Cohesion.Database.Sql.Tests.SqlPartialIndexTests;

namespace Assimalign.Cohesion.Database.Sql.Tests;

[Collection(SqlTimingCollection.Name)]
public sealed class SqlClusteredStorageTests
{
    [Fact(DisplayName = "Cohesion Test [Sql] - Repeated references recheck each distinct live parent key once")]
    public async Task InsertAsync_RepeatedParent_ShouldProbeOncePerKey()
    {
        await using var engine = SqlDatabaseEngine.Create("references", new() { StatementMemoryBudget = 1L << 28 });
        var db = await engine.CreateDatabaseAsync("db");
        await using var session = await db.CreateSessionAsync();
        await Execute(session, "CREATE TABLE p(id INT PRIMARY KEY CLUSTERED, other INT UNIQUE)");
        await Execute(session, "CREATE TABLE c(a INT REFERENCES p(id), b INT REFERENCES p(other))");
        await Execute(session, "INSERT INTO p VALUES(1,2)");
        int lookups = 0;
        var parent = db.Catalog.Tables.Single(table => table.Name == "p");
        SqlPlanExecutor.CheckingLiveParent = table => { if (ReferenceEquals(table, parent)) { lookups++; } };
        try
        {
            await Execute(session, "INSERT INTO c SELECT 1,2 FROM GENERATE_SERIES(1,1000) g(n)");
            lookups.ShouldBe(2);
        }
        finally { SqlPlanExecutor.CheckingLiveParent = null; }
    }

    private static BTreeIndex Tree(SqlDatabase db, string? name = null, string tableName = "t")
    {
        var table = db.Catalog.Tables.Single(item => item.Name == tableName);
        db.IndexManager.TryGetIndex(table.ObjectId, name ?? table.ClusteredIndex!.Name, out var tree).ShouldBeTrue();
        return tree;
    }

    private static async Task<ulong[]> NumbersAsync(SqlDatabase db, string? name = null, string tableName = "t")
    {
        var numbers = new List<ulong>();
        await using var cursor = Tree(db, name, tableName).OpenVersionCursor(IndexKeyRange.All);
        while (await cursor.MoveNextAsync()) { numbers.Add(cursor.CurrentEntryReference); }
        return numbers.ToArray();
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - A secondary build copies historical entries and nonzero writer steps")]
    public async Task CreateIndex_SeveralSteps_ShouldCopyEveryVersion()
    {
        await using var engine = SqlDatabaseEngine.Create("steps", new());
        using var maintenance = new SqlIndexMaintenanceHold(engine);
        var db = await engine.CreateDatabaseAsync("db");
        await using var session = await db.CreateSessionAsync();
        await Execute(session, "CREATE TABLE t(k INT PRIMARY KEY CLUSTERED,v INT)");
        await Execute(session, "INSERT INTO t VALUES(1,2)");
        var tree = Tree(db);
        TransactionSequence writer;
        ulong number;
        // Supply two versions by one writer directly at the tree boundary.
        await using (var cursor = tree.OpenVersionCursor(IndexKeyRange.All))
        {
            (await cursor.MoveNextAsync()).ShouldBeTrue();
            number = cursor.CurrentEntryReference;
            writer = cursor.CurrentVersion.Writer;
            var key = cursor.CurrentKey;
            using var bracket = db.DataStorage.BeginTransaction();
            await tree.EraseAsync(bracket, key, number, cursor.CurrentVersion);
            await tree.InsertVersionAsync(bracket, key, number, writer, writer, 0, cursor.CurrentPayload);
            await tree.InsertVersionAsync(bracket, key, number, writer, TransactionSequence.None, 7, cursor.CurrentPayload);
            bracket.Commit();
        }
        await Execute(session, "CREATE INDEX ix ON t(v)");
        await using var entries = Tree(db, "ix").OpenVersionCursor(IndexKeyRange.All);
        var versions = new Dictionary<uint, TransactionSequence>();
        while (await entries.MoveNextAsync())
        {
            entries.CurrentEntryReference.ShouldBe(number);
            entries.CurrentVersion.Writer.ShouldBe(writer);
            versions.Add(entries.CurrentVersion.Step, entries.CurrentDeleter);
        }
        versions.Count.ShouldBe(2);
        versions[0].ShouldBe(writer);
        versions[7].ShouldBe(TransactionSequence.None);
        (await Rows(session, "SELECT k FROM t WHERE v=2")).Single()[0].ShouldBe(1);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Only a declaring script can change a declared table's storage")]
    public async Task CreateIndex_DeclaredTable_ShouldCheckTableOwnership()
    {
        var builder = SqlDatabaseEngine.CreateBuilder("script-owners");
        builder.Options.StorageStrategy = new CrashCaptureSqlStorageStrategy();
        builder.AddDatabase("app", database => database.Script("001",
            "CREATE TABLE t(k INT); CREATE TABLE u(k INT); CREATE CLUSTERED INDEX main ON u(k)"));
        await using var engine = await builder.BuildAsync(CancellationToken.None);
        var db = await engine.OpenDatabaseAsync("app");
        await using var session = await db.CreateSessionAsync();
        await Refuses(session, "CREATE CLUSTERED INDEX ck ON t(k)", "CS03066");
        await Refuses(session, "DROP INDEX main ON u", "CS03066");
        await Execute(session, "CREATE INDEX other ON u(k)");
        (await Rows(session, "SELECT IS_CLUSTERED FROM COHESION_SCHEMA.INDEXES ORDER BY INDEX_NAME"))
            .Select(row => row[0]).ShouldBe(["YES", "NO"]);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Row numbers survive rollback, truncate, more than one block, crash and reopen")]
    public async Task ReserveAsync_SeveralOwners_ShouldNeverReuseNumbers()
    {
        var storage = new CrashCaptureSqlStorageStrategy();
        await using var engine = SqlDatabaseEngine.Create("numbers", new() { StorageStrategy = storage });
        var db = await engine.CreateDatabaseAsync("db");
        await using var session = await db.CreateSessionAsync();
        await using var other = await db.CreateSessionAsync();
        await Execute(session, "CREATE TABLE t(k INT PRIMARY KEY CLUSTERED,v INT)");
        await Execute(session, "CREATE INDEX ix ON t(v)");
        await using (var tx = await session.BeginTransactionAsync())
        {
            await Execute(session, "INSERT INTO t VALUES(1,10)");
            (await NumbersAsync(db)).ShouldBe([1UL]);
            await tx.RollbackAsync();
        }
        (await NumbersAsync(db)).ShouldBeEmpty();
        (await NumbersAsync(db, "ix")).ShouldBeEmpty();
        await Execute(other, "INSERT INTO t SELECT -n,n FROM GENERATE_SERIES(1,4200) g(n)");
        var ids = await NumbersAsync(db);
        ids.ShouldBe(Enumerable.Range(2, 4200).Reverse().Select(x => (ulong)x));
        (await NumbersAsync(db, "ix")).ShouldBe(ids.Reverse());
        await Execute(session, "TRUNCATE TABLE t");
        await Execute(session, "INSERT INTO t VALUES(42,42)");
        (await NumbersAsync(db)).ShouldBe([4202UL]);
        await using var writer = await other.BeginTransactionAsync();
        await Execute(other, "INSERT INTO t VALUES(43,43)");
        db.CheckpointDataStorage(CancellationToken.None);
        await using var restart = SqlDatabaseEngine.Create("restart", new() { StorageStrategy = storage.CaptureDurableImages() });
        var restored = await restart.OpenDatabaseAsync("db");
        await using var reader = await restored.CreateSessionAsync();
        (await NumbersAsync(restored)).ShouldBe([4202UL]);
        (await NumbersAsync(restored, "ix")).ShouldBe([4202UL]);
        await Execute(reader, "INSERT INTO t VALUES(43,43)");
        (await NumbersAsync(restored)).ShouldBe([4202UL, 8193UL]);

        await Execute(reader, "CREATE TABLE u(k INT PRIMARY KEY CLUSTERED)");
        await using var concurrent = await restored.CreateSessionAsync();
        await Task.WhenAll(Execute(reader, "INSERT INTO t VALUES(44,44)"),
            Execute(concurrent, "INSERT INTO u VALUES(44)"));
        ulong fromT = (await NumbersAsync(restored)).Last();
        ulong fromU = (await NumbersAsync(restored, tableName: "u")).Single();
        new[] { fromT, fromU }.Order().ShouldBe([8194UL, 8195UL]);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - The main leaf admits exactly its limit and one byte more must move or fail")]
    [InlineData(5)]
    [InlineData(1024)]
    public async Task InsertAsync_MaximumPayload_ShouldHonorActualKeyLength(int keyBytes)
    {
        await using var engine = SqlDatabaseEngine.Create("limits", new());
        var db = await engine.CreateDatabaseAsync("db");
        await using var session = await db.CreateSessionAsync();
        string key = new('k', keyBytes - 4);
        int limit = BTreeIndex.MaxPayloadLength(keyBytes);
        limit.ShouldBe(3982 - keyBytes);
        // One exact key placeholder and TEXT components no longer than a pointer.
        int count = (limit - 1) / 36;
        int tail = limit - 1 - count * 36;
        string columns = string.Join(",", Enumerable.Range(0, count).Select(n => $"x{n} TEXT"));
        string fixedPart = string.Join(",", Enumerable.Repeat($"'{new string('f', 32)}'", count));
        await Execute(session, $"CREATE TABLE t(k TEXT COLLATE binary PRIMARY KEY CLUSTERED,{columns},lastcol TEXT)");
        await Execute(session, $"INSERT INTO t VALUES ('{key}',{fixedPart},'{new string('x', tail - 4)}')");
        await using (var cursor = Tree(db).OpenVersionCursor(IndexKeyRange.All))
        {
            (await cursor.MoveNextAsync()).ShouldBeTrue();
            cursor.CurrentKey.Length.ShouldBe(keyBytes);
            cursor.CurrentPayload.Length.ShouldBe(limit);
            cursor.CurrentPayload.Span[0].ShouldBe((byte)0);
        }
        var error = await Should.ThrowAsync<DatabaseException>(() =>
            Execute(session, $"INSERT INTO t VALUES ('{key}',{fixedPart},'{new string('y', tail - 3)}')"));
        error.Diagnostics.ShouldContain(item => item.Code == "CS05042");
        error.Message.ShouldContain($"size {limit + 1} bytes, maximum size {limit} bytes");
        await Execute(session, $"INSERT INTO t (k,lastcol) VALUES ('{key.Replace('k','a')}','{new string('v', limit - 4)}')");
        db.DataStorage.GetOwnerPageCount(SqlStorage.LargeValueOwner(db.Catalog.Tables.Single().ObjectId)).ShouldBeGreaterThan(0);
        (await Rows(session, "SELECT lastcol FROM t ORDER BY k")).First()[0].ShouldBe(new string('v', limit - 4));
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Two maximum keys and an included value fit in a secondary leaf")]
    public async Task InsertAsync_TwoMaximumKeys_ShouldRetainBoth()
    {
        await using var engine = SqlDatabaseEngine.Create("two-keys", new());
        var db = await engine.CreateDatabaseAsync("db");
        await using var session = await db.CreateSessionAsync();
        string a = new('a', 1020), b = new('b', 1020), c = new('c', 1020);
        await Execute(session, "CREATE TABLE t(a TEXT COLLATE binary PRIMARY KEY CLUSTERED,b TEXT COLLATE binary,c TEXT)");
        await Execute(session, "CREATE INDEX ix ON t(b) INCLUDE(c)");
        await Execute(session, $"INSERT INTO t VALUES('{a}','{b}','{c}')");
        await Refuses(session, $"INSERT INTO t VALUES('{a}x','{b}',NULL)", "CS05042");
        await Refuses(session, $"INSERT INTO t VALUES('d','{b}x',NULL)", "CS05042");
        await Refuses(session, $"INSERT INTO t VALUES('d','{b}','{c}x')", "CS05042");
        await using var main = Tree(db).OpenVersionCursor(IndexKeyRange.All);
        await using var secondary = Tree(db, "ix").OpenVersionCursor(IndexKeyRange.All);
        (await main.MoveNextAsync()).ShouldBeTrue();
        (await secondary.MoveNextAsync()).ShouldBeTrue();
        main.CurrentKey.Length.ShouldBe(BTreeIndex.MaxKeyLength);
        secondary.CurrentKey.Length.ShouldBe(BTreeIndex.MaxKeyLength);
        secondary.CurrentPayload.Length.ShouldBe(2050);
        BinaryPrimitives.ReadUInt16LittleEndian(secondary.CurrentPayload.Span).ShouldBe((ushort)1024);
        secondary.CurrentPayload.Span.Slice(2,1024).SequenceEqual(main.CurrentKey.Encoded.Span).ShouldBeTrue();
        secondary.CurrentVersion.ShouldBe(main.CurrentVersion);
        secondary.CurrentEntryReference.ShouldBe(main.CurrentEntryReference);
        (await Rows(session, $"SELECT a,c FROM t WHERE b='{b}'")).Single().ShouldBe([a,c]);
        session.LastStatementMetrics!.BaseRowsFetched.ShouldBe(0);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - A missing main tree or missing visible row is corruption")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SelectAsync_BrokenRegistrationOrReference_ShouldReportDamage(bool detach)
    {
        await using var engine = SqlDatabaseEngine.Create("damage", new());
        var db = await engine.CreateDatabaseAsync("db");
        await using var session = await db.CreateSessionAsync();
        await Execute(session, "CREATE TABLE t(k INT PRIMARY KEY CLUSTERED,v INT,a TEXT)");
        await Execute(session, "INSERT INTO t VALUES(1,3,'a')");
        await Execute(session, "CREATE UNIQUE INDEX ix ON t(v)");
        var tree = Tree(db);
        if (detach)
        {
            db.IndexManager.DetachIndex(db.Catalog.GetIndexRegistrations().Single(r => r.Definition.Name == tree.Name));
        }
        else
        {
            await using var cursor = tree.OpenVersionCursor(IndexKeyRange.All);
            (await cursor.MoveNextAsync()).ShouldBeTrue();
            using var bracket = db.DataStorage.BeginTransaction();
            await tree.EraseAsync(bracket, cursor.CurrentKey, cursor.CurrentEntryReference, cursor.CurrentVersion);
            bracket.Commit();
        }
        await Should.ThrowAsync<DatabaseCorruptionException>(() => Rows(session,
            detach ? "SELECT * FROM t" : "SELECT a FROM t WHERE v=3"));
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Crash images retain an atomic definition, all committed rows and all owners")]
    [InlineData("CREATE TABLE t(k INT PRIMARY KEY CLUSTERED,v INT)")]
    [InlineData("TRUNCATE TABLE t")]
    [InlineData("DROP TABLE t")]
    [InlineData("INSERT INTO t SELECT n,n FROM GENERATE_SERIES(2,301) g(n)")]
    public async Task OpenAsync_CrashAtEveryBoundary_ShouldRecoverWholeOwners(string sql)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var token = timeout.Token;
        var storage = new CrashCaptureSqlStorageStrategy();
        CrashCaptureSqlStorageStrategy.CrashPointRecorder cuts;
        await using (var engine = SqlDatabaseEngine.Create("crash", new() { StorageStrategy = storage }))
        {
            var db = await engine.CreateDatabaseAsync("db", token);
            await using var session = await db.CreateSessionAsync(token);
            if (!sql.StartsWith("CREATE", StringComparison.Ordinal))
            {
                await Execute(session, "CREATE TABLE t(k INT PRIMARY KEY CLUSTERED,v INT)");
                await Execute(session, "CREATE INDEX ix ON t(v)");
                await Execute(session, "INSERT INTO t VALUES(1,1)");
            }
            db.CheckpointDataStorage(token);
            using (cuts = storage.RecordCrashPoints())
            {
                cuts.Capture();
                await Execute(session, sql);
                db.CheckpointDataStorage(token);
            }
        }
        var states = new HashSet<int>();
        for (int point = 0; point < cuts.Count; point++)
        {
            await using var engine = SqlDatabaseEngine.Create("reopen", new() { StorageStrategy = cuts.Open(point) });
            var db = await engine.OpenDatabaseAsync("db", token);
            await using var session = await db.CreateSessionAsync(token);
            if (db.Catalog.Tables.Count == 0) { states.Add(-1); }
            else
            {
                var table = db.Catalog.Tables.Single();
                table.ClusteredIndex.ShouldNotBeNull();
                db.DataStorage.GetOwnerPageCount(table.ObjectId).ShouldBe(0);
                int count = (await Rows(session, "SELECT * FROM t ORDER BY k")).Length;
                states.Add(count);
                (await NumbersAsync(db)).Length.ShouldBe(count);
                if (!sql.StartsWith("CREATE", StringComparison.Ordinal))
                { (await NumbersAsync(db, "ix")).Length.ShouldBe(count); }
            }
            await ReclamationWait.WaitDoneAsync(db, db.Catalog.GetPendingTableReclamations(), token);
            SqlTableReclamationTests.AssertPageAccounting(db);
        }
        int[] expected = sql.Split(' ')[0] switch
        {
            "CREATE" => [-1,0], "DROP" => [-1,1], "TRUNCATE" => [0,1], _ => [1,301],
        };
        states.Order().ShouldBe(expected);
    }
}
