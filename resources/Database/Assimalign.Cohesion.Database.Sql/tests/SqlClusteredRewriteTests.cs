using System;
using System.Collections.Generic;
using System.IO;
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
public sealed class SqlClusteredRewriteTests
{
    private const string replace = " WITH (DROP_EXISTING = ON)";

    [Fact(DisplayName = "Cohesion Test [Sql] - A populated key moves between layouts with both sides of its references")]
    public async Task AlterAsync_ReferencedKey_ShouldKeepConstraintsAndSequences()
    {
        await using var pair = await SqlTablePair.CreateAsync();
        await pair.RunAsync("CREATE TABLE p(id INT PRIMARY KEY)");
        await pair.RunAsync("INSERT INTO p VALUES(1),(2)");
        await pair.RunAsync("CREATE TABLE t(id INT, gone INT, parent INT REFERENCES p(id), n INT DEFAULT 7 CHECK(n>0))");
        await pair.RunAsync("INSERT INTO t VALUES(1,0,2,4),(2,0,1,5)");
        await pair.RunAsync("ALTER TABLE t DROP COLUMN gone");
        await pair.RunAsync("ALTER TABLE t ADD CONSTRAINT pk PRIMARY KEY {storage}(id)");
        await pair.CheckStorageAsync("t");
        await pair.RunAsync("CREATE TABLE c(id INT REFERENCES t(id))");
        await pair.RunAsync("INSERT INTO c VALUES(1),(2)");
        await pair.RunAsync("CREATE INDEX extra ON t(parent) INCLUDE(n)");
        await pair.RunAsync("ALTER TABLE t ADD COLUMN seq BIGINT GENERATED ALWAYS AS IDENTITY UNIQUE");
        await pair.RunAsync("ALTER TABLE t ADD COLUMN twice INT GENERATED ALWAYS AS (n*2) STORED");
        await pair.RunAsync("ALTER TABLE t ALTER COLUMN parent TYPE BIGINT", "CS02055");
        await pair.RunAsync("ALTER TABLE t ALTER COLUMN id TYPE BIGINT", "CS02055");
        await pair.RunAsync("ALTER TABLE t ALTER COLUMN parent TYPE INT USING parent+0");
        await pair.RunAsync("ALTER TABLE t ALTER COLUMN id TYPE INT USING id+0");
        await pair.RewriteAsync("t");
        await pair.CheckLiveNumbersAsync("t", 2);
        foreach (var mode in new[] { "NONCLUSTERED", "{storage}" })
        {
            await pair.RunAsync($"CREATE UNIQUE {mode} INDEX pk ON t(id)" + replace);
            await pair.RunAsync("DELETE FROM p WHERE id=1", "CS03039");
            await pair.RunAsync("DELETE FROM t WHERE id=2", "CS03039");
            await pair.RunAsync("INSERT INTO c VALUES(99)", "CS03039");
            await pair.RunAsync("INSERT INTO t(id,parent) VALUES(99,99)", "CS03039");
            await pair.RunAsync("INSERT INTO t(id,parent,n) VALUES(3,1,0)", "CS03038");
            await pair.RunAsync("INSERT INTO t(id,parent) VALUES(NULL,1)", "CS03024");
            await pair.CompareAsync("SELECT * FROM t ORDER BY id");
            await pair.CompareAsync("SELECT id,n,seq,twice FROM t WHERE parent=1 ORDER BY seq");
            await pair.CompareAsync("SELECT id FROM t WHERE seq=2");
        }
        await pair.CheckStorageAsync("t");
        await pair.RunAsync("INSERT INTO t(id,parent) VALUES(3,2)");
        await pair.CompareAsync("SELECT * FROM t ORDER BY seq");
        await pair.CheckLiveNumbersAsync("t", 3);
        await pair.RunAsync("DROP TABLE c");
        await pair.RunAsync("ALTER TABLE t DROP CONSTRAINT pk");
        await pair.RunAsync("INSERT INTO t(id,parent) VALUES(NULL,1)", "CS03024");
        await pair.RunAsync("ALTER TABLE t ADD CONSTRAINT uq UNIQUE {storage}(id)");
        await pair.CheckStorageAsync("t");
        await pair.RunAsync("ALTER TABLE t DROP CONSTRAINT uq");
        await pair.RunAsync("CREATE {storage} INDEX ordered ON t(n DESC)");
        await pair.CheckStorageAsync("t");
        await pair.RunAsync("DROP INDEX ordered ON t");
        await pair.CompareAsync("SELECT * FROM t ORDER BY id");
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - DROP_EXISTING retains the constraint, registration order and old tree on failure")]
    public async Task CreateIndex_Replace_ShouldCheckRightsAndDefinition()
    {
        await using var engine = SqlDatabaseEngine.Create("exchange", new());
        var db = await engine.CreateDatabaseAsync("db");
        await using var s = await db.CreateSessionAsync();
        await Execute(s, "CREATE TABLE t(a INT,b INT,c INT,CONSTRAINT pk PRIMARY KEY(a,b))");
        await Execute(s, "INSERT INTO t VALUES(2,4,1),(1,3,1)");
        await Execute(s, "CREATE UNIQUE INDEX uq ON t(b) WITH (DROP_EXISTING = OFF)");
        await Execute(s, "CREATE TABLE child(x INT REFERENCES t(b))");
        await Execute(s, "INSERT INTO child VALUES(3)");
        await Execute(s, "CREATE INDEX other ON t(c)");
        await Refuses(s, "CREATE INDEX missing ON t(c)" + replace, "CS01052");
        await Refuses(s, "CREATE INDEX other ON t(b) WITH (DROP_EXISTING = OFF)", "CS03049");
        foreach (string definition in new[] { "INDEX pk ON t(a,b)", "UNIQUE INDEX pk ON t(b,a)",
            "UNIQUE INDEX pk ON t(a,b DESC)", "UNIQUE INDEX pk ON t(a,b) INCLUDE(c)",
            "UNIQUE INDEX pk ON t(a,b) WHERE c=1" })
        {
            var error = await Should.ThrowAsync<DatabaseException>(() => Execute(s, "CREATE " + definition + replace));
            error.Diagnostics[0].Code.ShouldBe("CS03099");
            error.Message.ShouldContain("pk");
        }
        foreach (string definition in new[] { "INDEX uq ON t(b)", "UNIQUE INDEX uq ON t(c)", "UNIQUE INDEX uq ON t(b) WHERE b>0" })
        { await Refuses(s, "CREATE " + definition + replace, "CS03056"); }
        var original = Table(db);
        await Execute(s, "CREATE UNIQUE INDEX uq ON t(b DESC) INCLUDE(c)" + replace);
        Table(db).ShouldBeSameAs(original);
        var first = Tree(db, "other");
        await Refuses(s, "CREATE UNIQUE INDEX other ON t(c)" + replace, "CS03037");
        Tree(db, "other").ShouldBeSameAs(first);
        await Execute(s, "CREATE NONCLUSTERED INDEX other ON t(a) INCLUDE(c) WHERE b>3" + replace);
        Tree(db, "other").ShouldNotBeSameAs(first);
        await Execute(s, "CREATE UNIQUE CLUSTERED INDEX pk ON t(a,b)" + replace);
        Table(db).ClusteredIndex!.IsPrimaryKey.ShouldBeTrue();
        await Refuses(s, "CREATE UNIQUE INDEX pk ON t(a,b)" + replace, "CS03100");
        await Refuses(s, "CREATE CLUSTERED INDEX other ON t(a)" + replace, "CS03098");
        await Execute(s, "CREATE UNIQUE NONCLUSTERED INDEX pk ON t(a,b)" + replace);
        Table(db).ClusteredIndex.ShouldBeNull();
        await Execute(s, "CREATE CLUSTERED INDEX other ON t(b DESC)" + replace);
        await Refuses(s, "CREATE INDEX other ON t(a)" + replace, "CS03100");
        await Execute(s, "CREATE CLUSTERED INDEX other ON t(a)" + replace);
        var owner = Table(db).ObjectId;
        await Execute(s, "CREATE CLUSTERED INDEX other ON t(a)" + replace);
        Table(db).ObjectId.ShouldNotBe(owner);
        await Execute(s, "CREATE NONCLUSTERED INDEX other ON t(c)" + replace);
        db.Catalog.GetIndexes(Table(db).ObjectId).Select(i => i.Name).ShouldBe(["pk", "uq", "other"]);
        var duplicate = await Should.ThrowAsync<DatabaseException>(() => Execute(s, "INSERT INTO t VALUES(1,3,9)"));
        duplicate.Message.ShouldContain("pk");
        await Refuses(s, "DELETE FROM t WHERE b=3", "CS03039");
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - A new column with a clustered key has its value in the rows that exist")]
    [InlineData(1, "INT DEFAULT 5 UNIQUE CLUSTERED", "1|v1|5 10|v10|10")]
    [InlineData(1, "INT NOT NULL DEFAULT 5 PRIMARY KEY CLUSTERED", "1|v1|5 10|v10|10")]
    [InlineData(1, "INT UNIQUE CLUSTERED", "1|v1|NULL 10|v10|10")]
    [InlineData(3, "INT GENERATED BY DEFAULT AS IDENTITY PRIMARY KEY CLUSTERED", "1|v1|1 2|v2|2 3|v3|3 10|v10|10")]
    public async Task AddColumn_ClusteredKey_ShouldFillTheRows(int rows, string column, string expected)
    {
        // Arrange
        var storage = new CrashCaptureSqlStorageStrategy();
        await using var engine = SqlDatabaseEngine.Create("tail", new() { StorageStrategy = storage });
        var db = await engine.CreateDatabaseAsync("db");
        await using var s = await db.CreateSessionAsync();
        await Execute(s, "CREATE TABLE t(k INT,v TEXT)");
        await Execute(s, $"INSERT INTO t SELECT n,'v'||n FROM GENERATE_SERIES(1,{rows}) AS g(n)");

        // Act
        await Execute(s, "ALTER TABLE t ADD COLUMN a " + column);
        await Execute(s, "INSERT INTO t VALUES(10,'v10',10)");

        // Assert
        await VerifyAsync(db, s);
        await using var reopened = SqlDatabaseEngine.Create("reopened", new() { StorageStrategy = storage.CaptureDurableImages() });
        var recovered = await reopened.OpenDatabaseAsync("db");
        await using var reader = await recovered.CreateSessionAsync();
        await VerifyAsync(recovered, reader);

        async Task VerifyAsync(SqlDatabase database, SqlDatabaseSession session)
        {
            Table(database).ClusteredIndex!.ColumnNames.ShouldBe(["a"]);
            var found = await Rows(session, "SELECT k,v,a FROM t ORDER BY k");
            string.Join(' ', found.Select(row => $"{row[0]}|{row[1]}|{row[2] ?? "NULL"}")).ShouldBe(expected);
            foreach (var row in found.Where(row => row[2] is not null))
            {
                (await Rows(session, $"SELECT k FROM t WHERE a={row[2]}")).Single()[0].ShouldBe(row[0]);
                session.LastStatementMetrics!.AccessPath.ShouldBe("seek:" + Table(database).ClusteredIndex!.Name);
            }
        }
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - DROP_EXISTING turns a full-text or spatial index into a B-tree index")]
    [InlineData("FULLTEXT(v)", false)]
    [InlineData("FULLTEXT(v)", true)]
    [InlineData("SPATIAL(g) WITH (xmin=0, ymin=0, xmax=10, ymax=10)", false)]
    [InlineData("SPATIAL(g) WITH (xmin=0, ymin=0, xmax=10, ymax=10)", true)]
    public async Task CreateIndex_ReplacePosting_ShouldExchangeTheKind(string method, bool clustered)
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        var storage = new CrashCaptureSqlStorageStrategy();
        await using var engine = SqlDatabaseEngine.Create("kinds", new() { StorageStrategy = storage });
        var db = await engine.CreateDatabaseAsync("db");
        await using var s = await db.CreateSessionAsync();
        await Execute(s, "CREATE TABLE t(k INT,v TEXT,g GEOMETRY(POINT,0))");
        await Execute(s, "INSERT INTO t VALUES(2,'two cats',ST_Point(3,4,0)),(1,'one dog',ST_Point(1,2,0))");
        await Execute(s, "CREATE INDEX ix ON t USING " + method);
        await Execute(s, $"CREATE {(clustered ? "CLUSTERED" : "NONCLUSTERED")} INDEX ix ON t(k)" + replace);
        await Execute(s, "INSERT INTO t VALUES(3,'three birds',ST_Point(5,6,0))");
        await VerifyAsync(db, s);
        await ReclamationWait.WaitDoneAsync(db, db.Catalog.GetPendingTableReclamations(), stop.Token);
        SqlTableReclamationTests.AssertPageAccounting(db);
        await using var reopened = SqlDatabaseEngine.Create("reopened", new() { StorageStrategy = storage.CaptureDurableImages() });
        var recovered = await reopened.OpenDatabaseAsync("db");
        await using var reader = await recovered.CreateSessionAsync();
        await VerifyAsync(recovered, reader);

        async Task VerifyAsync(SqlDatabase database, SqlDatabaseSession session)
        {
            var index = database.Catalog.GetIndexes(Table(database).ObjectId).Single();
            index.Posting.ShouldBeNull();
            index.IsClustered.ShouldBe(clustered);
            (await Rows(session, "SELECT v FROM t WHERE k=2")).Single()[0].ShouldBe("two cats");
            session.LastStatementMetrics!.AccessPath.ShouldBe("seek:ix");
            (await Rows(session, "SELECT k FROM t WHERE to_tsvector(v) @@ to_tsquery('cat | bird')"))
                .Select(row => row[0]).ShouldBe([2,3], ignoreOrder: true);
            session.LastStatementMetrics!.AccessPath.ShouldBe(clustered ? "seek:ix" : "scan");
        }
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Schema scripts exchange a declared index without creating a second name")]
    public async Task CreateIndex_DeclaredIndex_ShouldKeepReceiptOnReopen()
    {
        var storage = new CrashCaptureSqlStorageStrategy();
        ulong owner = 0;
        for (int pass = 0; pass < 2; pass++)
        {
            var builder = SqlDatabaseEngine.CreateBuilder("ownership");
            builder.Options.StorageStrategy = storage;
            builder.AddDatabase("app", database =>
            {
                database.Script("setup", """
                    CREATE TABLE t(id INT, k INT);
                    INSERT INTO t VALUES(1,42);
                    CREATE INDEX ix ON t(id);
                    """);
                database.Script("rebuild", """
                    CREATE INDEX ix ON t(k) WITH (DROP_EXISTING = ON);
                    CREATE CLUSTERED INDEX ix ON t(id) WITH (DROP_EXISTING = ON);
                    """);
            });
            await using (var engine = await builder.BuildAsync())
            {
                var db = await engine.OpenDatabaseAsync("app");
                await using var session = await db.CreateSessionAsync();
                var table = Table(db);
                if (pass == 0) { owner = table.ObjectId; }
                table.ObjectId.ShouldBe(owner);
                table.ClusteredIndex!.OwningSchema.ShouldBe("app");
                var receipt = db.Catalog.Scripts.Single(script => script.Name == "rebuild");
                receipt.CompletedStatements.ShouldBe(2);
                receipt.Objects.ShouldBeEmpty();
                receipt.StatementObjects.ShouldBe(Enumerable.Repeat(SqlObjectIdentity.Index("dbo", "t", "ix"), 2));
                (await Rows(session, "SELECT k FROM t WHERE id=1")).Single()[0].ShouldBe(42);
                await Refuses(session, "CREATE NONCLUSTERED INDEX ix ON t(id)" + replace, "CS03066");
                if (pass == 0)
                {
                    await Execute(session, "CREATE INDEX adhoc ON t(k)");
                    await Refuses(session, "CREATE CLUSTERED INDEX adhoc ON t(k)" + replace, "CS03066");
                    await Execute(session, "DROP INDEX adhoc ON t");
                }
            }
            storage = storage.CaptureDurableImages();
        }
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - A clustered rewrite moves values to each new owner and counts only source rows")]
    public async Task Rewrite_LargeValues_ShouldMoveOnlyWhenNeeded()
    {
        await using var engine = SqlDatabaseEngine.Create("external", new() { StatementMemoryBudget = 256 * 1024 });
        var db = await engine.CreateDatabaseAsync("db");
        await using var s = await db.CreateSessionAsync();
        await Execute(s, "CREATE TABLE t(id INT PRIMARY KEY,k INT,v TEXT)");
        await Execute(s, "CREATE INDEX ix ON t(k) WHERE k>0");
        string value = new('x', 4500);
        await Execute(s, $"INSERT INTO t VALUES(1,2,'{value}')");
        await Execute(s, "INSERT INTO t SELECT i,i%17,NULL FROM generate_series(2,150) g(i)");
        bool External() => db.DataStorage.GetOwnerPageCount(SqlStorage.LargeValueOwner(Table(db).ObjectId)) != 0;
        External().ShouldBeFalse();
        foreach (string sql in new[] { "CREATE CLUSTERED INDEX main ON t(k)",
            "CREATE CLUSTERED INDEX main ON t(id DESC)" + replace, "DROP INDEX main ON t" })
        {
            var reports = new List<(long Rows, long? Total)>();
            s.ProvisioningProgress = (current, total) => reports.Add((current, total));
            try { await Execute(s, sql); }
            finally { s.ProvisioningProgress = null; }
            reports.Select(x => x.Rows).ShouldBe([0L, 64L, 128L, 150L, 150L]);
            reports[^1].Total.ShouldBe(150L);
            External().ShouldBe(Table(db).ClusteredIndex is not null);
            (await Rows(s, "SELECT v FROM t WHERE id=1")).Single()[0].ShouldBe(value);
        }
    }

    /// <summary>
    /// Replaces single indexes, with and without a rewrite of the table. Once the pages of the old trees are free, the
    /// upkeep of the indexes knows only the new ones.
    /// </summary>
    /// <returns>A task representing the test.</returns>
    [Fact(DisplayName = "Cohesion Test [Sql] - A replaced index tree leaves the index upkeep")]
    public async Task ReplaceIndex_OldTrees_ShouldLeaveTheUpkeep()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        await using var engine = SqlDatabaseEngine.Create("upkeep", new());
        var db = await engine.CreateDatabaseAsync("db");
        await using var s = await db.CreateSessionAsync();
        await Execute(s, "CREATE TABLE t(id INT PRIMARY KEY,k INT)");
        await Execute(s, "CREATE INDEX ix ON t(k)");
        await Execute(s, "INSERT INTO t SELECT i,i%17 FROM generate_series(1,50) g(i)");
        ulong[] Owners() => db.IndexManager.ExportRegistrations().Select(db.IndexManager.PageOwner).ToArray();
        foreach (string sql in new[] { "CREATE INDEX ix ON t(k DESC)" + replace, "CREATE CLUSTERED INDEX main ON t(k)",
            "CREATE INDEX ix ON t(k)" + replace, "CREATE CLUSTERED INDEX main ON t(id DESC)" + replace,
            "DROP INDEX main ON t" })
        {
            ulong[] before = Owners();

            await Execute(s, sql);
            await ReclamationWait.DrainReclamationAsync(db, guard.Token);

            ulong[] now = Owners();
            ulong[] replaced = before.Except(now).ToArray();
            replaced.ShouldNotBeEmpty(sql);
            replaced.Where(owner => db.IndexManager.FindManager(owner) is not null).ShouldBeEmpty(sql);
            now.Where(owner => db.IndexManager.FindManager(owner) is null).ShouldBeEmpty(sql);
        }
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Rejected keys and unmovable leaf payloads leave only original storage")]
    public async Task CreateIndex_TooWide_ShouldMatchInsertAndIndexFailures()
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        await using var engine = SqlDatabaseEngine.Create("entry", new());
        var db = await engine.CreateDatabaseAsync("db");
        await using var s = await db.CreateSessionAsync();
        const int keyBytes = 5;
        int limit = BTreeIndex.MaxPayloadLength(keyBytes);
        int count = (limit - 1) / 36;
        string columns = string.Join(",", Enumerable.Range(0, count).Select(i => $"v{i} TEXT"));
        string fixedPart = string.Join(",", Enumerable.Repeat($"'{new string('f', 32)}'", count));
        string values = $"('k',{fixedPart},'{new string('x', limit - count * 36 - 4)}')";
        await Execute(s, $"CREATE TABLE t(k TEXT COLLATE binary,{columns},lastcol TEXT)");
        await Execute(s, "CREATE CLUSTERED INDEX ix ON t(k)");
        var expected = await Should.ThrowAsync<DatabaseException>(() => Execute(s, "INSERT INTO t VALUES" + values));
        await Execute(s, "DROP INDEX ix ON t");
        await Execute(s, "INSERT INTO t VALUES" + values);
        await Reject(expected);
        await Execute(s, "DELETE FROM t");
        await Execute(s, $"INSERT INTO t(k) VALUES('{new string('k', 1021)}')");
        expected = await Should.ThrowAsync<DatabaseException>(() => Execute(s, "CREATE INDEX ix ON t(k)"));
        await Reject(expected);
        await Execute(s, "DELETE FROM t");
        await Execute(s, "INSERT INTO t(k) VALUES('k')");
        await Execute(s, "CREATE CLUSTERED INDEX ix ON t(k)");

        async Task Reject(DatabaseException error)
        {
            var old = Table(db);
            var actual = await Should.ThrowAsync<DatabaseException>(() => Execute(s, "CREATE CLUSTERED INDEX ix ON t(k)"));
            actual.Diagnostics[0].Code.ShouldBe("CS05042");
            actual.Message.ShouldBe(error.Message);
            Table(db).ShouldBeSameAs(old);
            (await Rows(s, "SELECT COUNT(*) FROM t")).Single()[0].ShouldBe(1L);
            await ReclamationWait.WaitDoneAsync(db, db.Catalog.GetPendingTableReclamations(), stop.Token);
            SqlTableReclamationTests.AssertPageAccounting(db);
        }
    }

    private static SqlCatalogTable Table(SqlDatabase db) => db.Catalog.Tables.Single(table => table.Name == "t");

    private static BTreeIndex Tree(SqlDatabase db, string name)
    {
        db.IndexManager.TryGetIndex(Table(db).ObjectId, name, out var index).ShouldBeTrue();
        return index;
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Every budget and temporary quota yields the same ordered rows, numbers and writers")]
    [InlineData(256, -1)]
    [InlineData(256, 512)]
    [InlineData(256, 32768)]
    [InlineData(1024, -1)]
    [InlineData(1024, 1024)]
    [InlineData(1024, 32768)]
    public async Task CreateIndex_BoundedCollections_ShouldPreserveRows(int kib, int quota)
    {
        const int rows = 100000;
        var folder = Directory.CreateTempSubdirectory("main-sort-");
        try
        {
            var options = new SqlDatabaseEngineOptions { StatementMemoryBudget = kib * 1024 };
            if (quota >= 0)
            {
                options.TempDirectory = folder.FullName;
                options.StatementTempSpaceQuota = quota * 1024L;
            }
            await using var engine = SqlDatabaseEngine.Create("collections", options);
            var db = await engine.CreateDatabaseAsync("db");
            await using var s = await db.CreateSessionAsync();
            await Execute(s, "CREATE TABLE t(id INT,k INT)");
            for (int start = 1; start <= rows; start += 1000)
            {
                await Execute(s, $"INSERT INTO t SELECT i,i*7919%997 FROM generate_series({start},{start+999}) g(i)");
            }
            await Execute(s, "CREATE CLUSTERED INDEX ix ON t(k)");
            var metrics = s.LastStatementMetrics!;
            metrics.PeakHashMemoryBytes.ShouldBeLessThanOrEqualTo(kib * 1024L);
            metrics.HashMemoryBytes.ShouldBe(0);
            metrics.RecordsExamined.ShouldBe(rows);
            var sort = SqlSortSpillMetrics.For(metrics);
            if (quota < 0) { sort.ShouldBeNull(); }
            else
            {
                sort.ShouldNotBeNull();
                sort.PeakBytes.ShouldBeInRange(8192L, quota * 1024L);
                sort.Runs.ShouldBeGreaterThan(1);
            }
            Directory.EnumerateFiles(folder.FullName, "*", SearchOption.AllDirectories)
                .Where(file => new FileInfo(file).Length != 0).ShouldBeEmpty();
            var expected = Enumerable.Range(1, rows).OrderBy(i => i * 7919 % 997).ToArray();
            await using (var cursor = Tree(db, "ix").OpenVersionCursor(IndexKeyRange.All))
            {
                int position = 0;
                var writers = new TransactionSequence[rows / 1000];
                while (await cursor.MoveNextAsync())
                {
                    int id = expected[position++], insert = (id - 1) / 1000;
                    var writer = cursor.CurrentVersion.Writer;
                    cursor.CurrentEntryReference.ShouldBe((ulong)id);
                    cursor.CurrentVersion.Step.ShouldBe(0u);
                    if (writers[insert] == default) { writers[insert] = writer; }
                    writer.ShouldBe(writers[insert]);
                }
                position.ShouldBe(rows);
                writers.Distinct().Count().ShouldBe(writers.Length);
            }
            var result = await Rows(s, "SELECT COUNT(*),SUM(CAST(id AS BIGINT)) FROM t WHERE k=id*7919%997");
            result.Single().ShouldBe([100000L, 5000050000L]);
            await Execute(s, "INSERT INTO t VALUES(100001,1)");
            await using var check = Tree(db, "ix").OpenVersionCursor(IndexKeyRange.All);
            ulong highest = 0;
            while (await check.MoveNextAsync()) { highest = Math.Max(highest, check.CurrentEntryReference); }
            highest.ShouldBeGreaterThan((ulong)rows);
        }
        finally { folder.Delete(true); }
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - A shared quota exhausted after the first run cannot refuse a rewrite")]
    public async Task CreateIndex_SharedQuota_ShouldRetryWithoutDoubleProgress()
    {
        var folder = Directory.CreateTempSubdirectory("shared-sort-");
        try
        {
            const int quota = 512 * 1024;
            await using var engine = SqlDatabaseEngine.Create("shared", new()
            {
                StatementMemoryBudget = 256 * 1024, TempSpaceQuota = quota,
                StatementTempSpaceQuota = quota, TempDirectory = folder.FullName
            });
            var db = await engine.CreateDatabaseAsync("db");
            await using var s = await db.CreateSessionAsync();
            await Execute(s, "CREATE TABLE t(id INT)");
            await Execute(s, "INSERT INTO t SELECT 10001-i FROM generate_series(1,10000) g(i)");
            // Leave room for the sorted prefix but take the next run's space.
            using var other = engine.TempSpace!.CreateStatement(quota);
            using var run = other.CreateRun();
            run.Append(new byte[380 * 1024]);
            run.Seal();
            var reports = new List<(long Rows, long? Total)>();
            s.ProvisioningProgress = (current, total) => reports.Add((current, total));
            try { await Execute(s, "CREATE CLUSTERED INDEX main ON t(id)"); }
            finally { s.ProvisioningProgress = null; }
            reports[^1].ShouldBe((10000L, (long?)10000L));
            reports.Take(reports.Count - 1).Select(x => x.Rows)
                .ShouldBe(Enumerable.Range(0, 158).Select(i => Math.Min(i * 64L, 10000)));
            s.LastStatementMetrics!.HashMemoryBytes.ShouldBe(0);
            SqlSortSpillMetrics.For(s.LastStatementMetrics)!.Runs.ShouldBeGreaterThan(0);
            // Keep the competing file open. Even the verification query must fit the
            // remaining quota, so read every key through a bounded range.
            for (int first = 1; first <= 10000; first += 250)
            {
                var result = await Rows(s, $"SELECT id FROM t WHERE id BETWEEN {first} AND {first + 249}");
                result.Select(row => (int)row[0]!).ShouldBe(Enumerable.Range(first, 250));
            }
        }
        finally { folder.Delete(true); }
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Tree copies keep the writers, number the rows anew, reset steps and compact physical columns")]
    public async Task Rewrite_ChangedKey_ShouldNumberRowsInSourceOrder()
    {
        await using var engine = SqlDatabaseEngine.Create("numbers", new());
        var db = await engine.CreateDatabaseAsync("db");
        await using var s = await db.CreateSessionAsync();
        await Execute(s, "CREATE TABLE t(k INT,x INT,id INT UNIQUE)");
        await Execute(s, "INSERT INTO t VALUES(2,0,3),(1,0,4),(2,0,1),(1,0,2)");
        await Execute(s, "ALTER TABLE t DROP COLUMN x");
        await Execute(s, "CREATE CLUSTERED INDEX ix ON t(k)");
        Table(db).DroppedColumnOrdinals.ShouldBeEmpty();
        (await Rows(s, "SELECT id FROM t")).Select(row => row[0]).ShouldBe([4,2,3,1]);
        await Execute(s, "BEGIN");
        await Execute(s, "UPDATE t SET k=3 WHERE id=3");
        await Execute(s, "UPDATE t SET k=4 WHERE id=3");
        await Execute(s, "COMMIT");
        var before = await Live();
        before.Any(row => row.Step != 0).ShouldBeTrue();
        await Execute(s, "CREATE CLUSTERED INDEX ix ON t(id DESC)" + replace);
        // The old tree gave the ids 4, 2, 1 and 3. The new one holds 4, 3, 2 and 1.
        var after = await Live();
        ulong first = after[0].Number;
        first.ShouldBeGreaterThan(before.Max(row => row.Number));
        after.Select(row => row.Number - first).ShouldBe([0UL,3UL,1UL,2UL]);
        after.Select(row => row.Step).ShouldAllBe(step => step == 0);
        after.Select(row => row.Writer).ShouldBe(new[] { 0, 3, 1, 2 }.Select(i => before[i].Writer));
        await Execute(s, "ALTER TABLE t ALTER COLUMN id TYPE BIGINT");
        var converted = await Live();
        converted.Select(row => row.Number - converted[0].Number).ShouldBe([0UL,1UL,2UL,3UL]);
        converted.Select(row => row.Writer).ShouldBe(after.Select(row => row.Writer));
        await Execute(s, "DROP INDEX ix ON t");
        (await Rows(s, "SELECT * FROM t")).Select(row => row[1]).ShouldBe([1L,2L,3L,4L], ignoreOrder: true);

        async Task<List<(ulong Number, TransactionSequence Writer, uint Step)>> Live()
        {
            var live = new List<(ulong, TransactionSequence, uint)>();
            await using var cursor = Tree(db, "ix").OpenVersionCursor(IndexKeyRange.All);
            while (await cursor.MoveNextAsync())
            {
                if (cursor.CurrentDeleter == TransactionSequence.None)
                { live.Add((cursor.CurrentEntryReference, cursor.CurrentVersion.Writer, cursor.CurrentVersion.Step)); }
            }
            return live;
        }
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Failed clustered builds return every owner and the same scalar duplicate as CREATE UNIQUE INDEX")]
    [InlineData(2)]
    [InlineData(7999)]
    public async Task CreateIndex_Duplicate_ShouldReturnOriginalOwners(int duplicate)
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        await using var engine = SqlDatabaseEngine.Create("failure", new() { StatementMemoryBudget = 256 * 1024 });
        var db = await engine.CreateDatabaseAsync("db");
        await using var s = await db.CreateSessionAsync();
        await Execute(s, "CREATE TABLE t(id INT PRIMARY KEY,k INT)");
        await Execute(s, "INSERT INTO t SELECT i,8001-i FROM generate_series(1,8000) g(i)");
        await Execute(s, $"INSERT INTO t VALUES(8001,{duplicate})");
        var old = Table(db);
        var registrations = db.Catalog.GetIndexRegistrations().ToArray();
        var expected = await SqlConstraintAssertions.ThrowAsync(() => Execute(s, "CREATE UNIQUE INDEX ix ON t(k)"));
        var actual = await SqlConstraintAssertions.ThrowAsync(() => Execute(s, "CREATE UNIQUE CLUSTERED INDEX ix ON t(k)"));
        actual.Diagnostics[0].Code.ShouldBe("CS03037");
        actual.Message.ShouldBe(expected.Message);
        expected.OffendingValue.ShouldBe(duplicate);
        actual.OffendingValue.ShouldBe(expected.OffendingValue);
        Table(db).ShouldBeSameAs(old);
        db.Catalog.GetIndexRegistrations().ShouldBe(registrations);
        await ReclamationWait.WaitDoneAsync(db, db.Catalog.GetPendingTableReclamations(), stop.Token);
        SqlTableReclamationTests.AssertPageAccounting(db);
        await Execute(s, "DELETE FROM t WHERE id=8001");
        await Execute(s, "CREATE UNIQUE CLUSTERED INDEX ix ON t(k)");
        (await Rows(s, "SELECT COUNT(*) FROM t")).Single()[0].ShouldBe(8000L);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - A snapshot follows its old rows while a queued writer rebinds after publication")]
    [InlineData("CREATE CLUSTERED INDEX main ON t(k)", false)]
    [InlineData("DROP INDEX main ON t", true)]
    [InlineData("CREATE CLUSTERED INDEX main ON t(id DESC) WITH (DROP_EXISTING = ON)", true)]
    [InlineData("CREATE INDEX ix ON t(k) INCLUDE(id) WITH (DROP_EXISTING = ON)", true)]
    [InlineData("CREATE INDEX ix ON t(k) INCLUDE(id) WITH (DROP_EXISTING = ON)", false)]
    public async Task Rewrite_WaitingWriter_ShouldRebindWithoutChangingOlderRows(string sql, bool clustered)
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        var token = stop.Token;
        await using var engine = SqlDatabaseEngine.Create("snapshot", new());
        var db = await engine.CreateDatabaseAsync("db", token);
        await using var s = await db.CreateSessionAsync(token);
        await using var reader = await db.CreateSessionAsync(token);
        await using var writer = await db.CreateSessionAsync(token);
        await Execute(s, "CREATE TABLE t(id INT,k INT)");
        if (clustered) { await Execute(s, "CREATE CLUSTERED INDEX main ON t(k)"); }
        await Execute(s, "CREATE INDEX ix ON t(id)");
        await Execute(s, "INSERT INTO t VALUES(1,7),(2,8)");
        await using var pin = await reader.BeginTransactionAsync(IsolationLevel.Snapshot, token);
        await CheckOld();
        await Execute(s, "UPDATE t SET k=9 WHERE id=1");
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var waited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        using var listener = new LockWaitListener(db.Name);
        listener.Observed = item => { if (item.EventName == "LockWaitStart") { waited.TrySetResult(); } };
        SqlPlanExecutor.RewriteStage = (stage, _) =>
        {
            if (stage != "Prepared") { return; }
            ready.TrySetResult();
            release.Wait(token);
        };
        var change = Task.Run(() => Execute(s, sql), token);
        try
        {
            await Task.WhenAny(ready.Task, change).WaitAsync(token);
            if (change.IsCompleted) { await change; }
            ready.Task.IsCompleted.ShouldBeTrue();
            var pending = Task.Run(() => Execute(writer, "INSERT INTO t VALUES(3,10)"), token);
            await waited.Task.WaitAsync(token);
            pending.IsCompleted.ShouldBeFalse();
            await CheckOld();
            release.Set();
            await Task.WhenAll(change, pending).WaitAsync(token);
            await CheckOld();
            if (sql.StartsWith("CREATE INDEX", StringComparison.Ordinal))
            { reader.LastStatementMetrics!.AccessPath.ShouldContain("ix"); }
            (await Rows(s, "SELECT k FROM t ORDER BY id")).Select(row => row[0]).ShouldBe([9,8,10]);
        }
        finally
        {
            release.Set();
            SqlPlanExecutor.RewriteStage = null;
            await change;
        }

        async Task CheckOld()
        {
            (await Rows(reader, "SELECT k FROM t WHERE id=1")).Single()[0].ShouldBe(7);
            (await Rows(reader, "SELECT id FROM t WHERE k=7")).Single()[0].ShouldBe(1);
        }
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Cancellation and crash images at each build stage retain whole owners")]
    [InlineData("CREATE CLUSTERED INDEX main ON t(k)", false)]
    [InlineData("DROP INDEX main ON t", true)]
    [InlineData("CREATE CLUSTERED INDEX main ON t(id DESC) WITH (DROP_EXISTING = ON)", true)]
    [InlineData("CREATE INDEX ix ON t(k) WITH (DROP_EXISTING = ON)", false)]
    public async Task Rewrite_Interrupted_ShouldReclaimOrPublishAndRetry(string sql, bool clustered)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        foreach (string point in new[] { "Reserved", "RootsCommitted", "Copied", "Prepared", "Published" })
        {
            var storage = new CrashCaptureSqlStorageStrategy();
            await using var engine = SqlDatabaseEngine.Create("interrupt", new() { StorageStrategy = storage });
            var db = await engine.CreateDatabaseAsync("db");
            await using var s = await db.CreateSessionAsync();
            await Execute(s, "CREATE TABLE t(id INT,k INT)");
            if (clustered) { await Execute(s, "CREATE CLUSTERED INDEX main ON t(k)"); }
            await Execute(s, "CREATE INDEX ix ON t(id)");
            await Execute(s, "INSERT INTO t SELECT i,200-i FROM generate_series(1,150) g(i)");
            var before = Table(db).ObjectId;
            ulong oldTree = db.IndexManager.PageOwner(db.IndexManager.Registration(before, "ix"));
            bool published = point == "Published";
            bool exchange = sql.StartsWith("CREATE INDEX", StringComparison.Ordinal);
            using var cancel = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
            CrashCaptureSqlStorageStrategy? image = null;
            SqlPlanExecutor.RewriteStage = (stage, _) =>
            {
                if (stage != point || image is not null) { return; }
                image = storage.CaptureDurableImages();
                cancel.Cancel();
            };
            try
            {
                if (published) { await s.ExecuteAsync(sql, cancellationToken: cancel.Token); }
                else
                {
                    await Should.ThrowAsync<OperationCanceledException>(async () =>
                        await s.ExecuteAsync(sql, cancellationToken: cancel.Token));
                }
            }
            finally { SqlPlanExecutor.RewriteStage = null; }
            image.ShouldNotBeNull();
            await Check(db, s);
            await using var reopened = SqlDatabaseEngine.Create("reopen", new() { StorageStrategy = image });
            var recovered = await reopened.OpenDatabaseAsync("db", timeout.Token);
            await using var reader = await recovered.CreateSessionAsync(timeout.Token);
            await Check(recovered, reader);
            if (!published) { await Execute(s, sql); }

            async Task Check(SqlDatabase database, SqlDatabaseSession session)
            {
                var table = Table(database);
                (table.ObjectId != before).ShouldBe(published && !exchange);
                var ix = database.IndexManager.Registration(table.ObjectId, "ix");
                (database.IndexManager.PageOwner(ix) != oldTree).ShouldBe(published);
                (table.ClusteredIndex is not null).ShouldBe(published ? sql.StartsWith("CREATE CLUSTERED", StringComparison.Ordinal) : clustered);
                var indexes = database.Catalog.GetIndexes(table.ObjectId);
                indexes.Single(index => index.Name == "ix").ColumnNames.Single().ShouldBe(published && exchange ? "k" : "id");
                if (table.ClusteredIndex is { } main)
                { main.ColumnNames.Single().ShouldBe(published && clustered ? "id" : "k"); }
                (await Rows(session, "SELECT id FROM t WHERE k=199")).Single()[0].ShouldBe(1);
                (await Rows(session, "SELECT COUNT(*) FROM t WHERE k=200-id")).Single()[0].ShouldBe(150L);
                await ReclamationWait.WaitDoneAsync(database, database.Catalog.GetPendingTableReclamations(), timeout.Token);
                SqlTableReclamationTests.AssertPageAccounting(database);
            }
        }
    }
}
