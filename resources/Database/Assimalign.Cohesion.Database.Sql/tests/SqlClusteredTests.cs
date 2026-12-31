using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Indexing;
using Assimalign.Cohesion.Database.Sql.Tests.TestObjects;
using Assimalign.Cohesion.Database.Transactions;

using Shouldly;
using Xunit;

using static Assimalign.Cohesion.Database.Sql.Tests.SqlPartialIndexTests;

namespace Assimalign.Cohesion.Database.Sql.Tests;

[Collection(SqlTimingCollection.Name)]
public sealed class SqlClusteredTests
{
    private static (string Type, string Value, string Other)[] KeySamples() =>
        [
            ("BOOLEAN", "TRUE", "FALSE"), ("TINYINT", "12", "-111"), ("SMALLINT", "-23", "1"),
            ("INT", "1", "-12"), ("BIGINT", "12345", "-10000000000"),
            ("NUMERIC(12,2)", "1.20", "-2.34"), ("NUMERIC", "1.2300", "-43.19"),
            ("BYTEA", "CAST('\\x0102' AS BYTEA)", "CAST('\\x01FF' AS BYTEA)"),
            ("UUID", "CAST('43e42fa0-97e7-4699-a84f-ef090831f992' AS UUID)",
                "CAST('970cca4a-638f-4da7-99d9-9c0042925585' AS UUID)"),
            ("DATE", "DATE '2026-06-02'", "DATE '1970-02-01'"),
            ("TIME", "TIME '11:22:33'", "TIME '00:59:00'"),
            ("INTERVAL", "INTERVAL '2' DAY", "INTERVAL '4' DAY"),
            ("JSONB", "JSONB '{\"x\":1.0}'", "JSONB '{\"x\":2}'"),
            ("JSON", "CAST('{\"x\": 1}' AS JSON)", "CAST('{\"x\": 2}' AS JSON)"),
            ("TEXT COLLATE binary", "'Écho'", "'frog'"),
            ("TEXT COLLATE case_insensitive", "'ÉchO'", "'delta'"),
            ("CHAR(8)", "'a  '", "'bc'"), ("REAL", "1.25", "-0.5"), ("DOUBLE PRECISION", "-3.75", "2.5"),
            ("TIMESTAMP", "TIMESTAMP '2024-01-02 03:04:05'", "TIMESTAMP '2025-02-03 01:00:00'"),
            ("TIMESTAMPTZ", "TIMESTAMPTZ '2024-01-02 03:04:05+03:00'", "TIMESTAMPTZ '2024-01-02 02:00:00+01:00'"),
            ("INT[]", "ARRAY[2,1]", "ARRAY[2,3]"), ("mood", "'good'", "'bad'"),
        ];

    [Theory(DisplayName = "Cohesion Test [Sql] - Rewriting each directed key agrees with an ordered insert")]
    [InlineData(715)]
    [InlineData(1891)]
    public async Task CreateIndex_PopulatedKeys_ShouldMatchOrderedInsert(int seed)
    {
        await using var pair = await SqlTablePair.CreateAsync();
        await pair.RunAsync("CREATE TYPE mood AS ENUM ('bad','good')");
        var random = new Random(seed);
        foreach (var (type, value, other) in KeySamples())
        {
            await pair.RunAsync($"CREATE TABLE src(id INT,v {type})");
            string[] samples = ["NULL", value, other];
            var input = Enumerable.Range(1, 39).OrderBy(_ => random.Next())
                .Select(i => $"({i},{samples[random.Next(samples.Length)]})");
            await pair.RunAsync("INSERT INTO src VALUES " + string.Join(",", input));
            foreach (string order in new[] { "ASC NULLS LAST", "DESC NULLS FIRST" })
            {
                await pair.RunAsync($"CREATE TABLE t(id INT,v {type})");
                bool unique = seed == 715;
                await pair.ClusterAsync("v " + order + (unique ? ",id DESC" : ""), unique ? "UNIQUE " : "");
                await pair.CheckLiveNumbersAsync("t", 39);
                await pair.RunAsync("DROP TABLE t");
            }
            await pair.RunAsync("DROP TABLE src");
        }
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Directed clustered keys and mixed physical layouts agree with indexed records")]
    [InlineData(751)]
    [InlineData(1981)]
    public async Task ExecuteAsync_RandomLayouts_ShouldMatchRecords(int seed)
    {
        await using var pair = await SqlTablePair.CreateAsync();
        var random = new Random(seed);
        await pair.RunAsync("CREATE TYPE mood AS ENUM ('bad','good')");
        var cases = KeySamples();
        for (int i = 0; i < cases.Length; i++)
        {
            int width = i == 0 ? 2 : i == 1 ? 40 : random.Next(3, 41);
            var (type, sample, _) = cases[i];
            var mixed = Enumerable.Range(2, width - 2).Select(k =>
            {
                var cell = cases[random.Next(cases.Length)];
                return (Name: $"x{k}", cell.Type, cell.Value);
            }).ToArray();
            string extra = string.Concat(mixed.Select(cell => $",{cell.Name} {cell.Type}"));
            await pair.RunAsync($"CREATE TABLE t (id INT, v {type}{extra})");
            bool descending = seed == 751;
            string order = descending ? "DESC NULLS FIRST" : "ASC NULLS LAST";
            string columns = descending ? "v " + order : "v " + order + ",id DESC";
            await pair.RunAsync($"CREATE {(descending ? "" : "UNIQUE ")}{{storage}} INDEX main ON t ({columns})");
            await pair.CheckStorageAsync("t");
            await pair.RunAsync("CREATE INDEX by_id ON t(id)");
            var ids = Enumerable.Range(1, 12).OrderBy(_ => random.Next()).ToArray();
            string tuples = string.Join(",", ids.Select(n => $"({n},{(n % 3 == 0 ? "NULL" : sample)})"));
            await pair.RunAsync($"INSERT INTO t(id,v) VALUES {tuples}");
            string samples = string.Concat(mixed.Select(cell => "," + cell.Value));
            await pair.RunAsync($"INSERT INTO t VALUES(13,{sample}{samples})");
            await pair.CompareAsync("SELECT * FROM t ORDER BY id");
            if (width > 2) { await pair.RunAsync("ALTER TABLE t DROP COLUMN x2"); }
            await pair.RunAsync("ALTER TABLE t ADD COLUMN note TEXT DEFAULT 'frozen'");
            await pair.RunAsync("CREATE INDEX cover ON t(id DESC) INCLUDE (v) WHERE id>0");
            await pair.RunAsync("INSERT INTO t(id,v,note) SELECT id+20,v,'tail' FROM t WHERE id BETWEEN 2 AND 10");
            if (i % 4 == 0)
            {
                await pair.RunAsync($"INSERT INTO t(id,v,note) VALUES(41,NULL,'{new string('z', random.Next(4200, 9500))}')");
            }
            await pair.CompareAsync("SELECT * FROM t WHERE id >= 5 ORDER BY id DESC");
            await pair.CompareAsync("SELECT id,v FROM t WHERE id=3");
            await pair.CompareAsync("SELECT id,v,note FROM t WHERE v IS NULL ORDER BY id");
            await pair.CompareAsync("SELECT COUNT(*),SUM(id) FROM t");
            await pair.CompareAsync("SELECT a.v,b.note FROM t a JOIN t b ON b.id=a.id+20 ORDER BY a.id");
            await pair.CompareAsync("SELECT SUM(c.id) FROM t a JOIN t b ON b.id=a.id+20 JOIN t c ON c.id=b.id");
            await pair.RunAsync("BEGIN");
            await pair.RunAsync("SAVEPOINT stage");
            await pair.ChangeAsync($"UPDATE t SET v={sample} WHERE id%3=0");
            await pair.ChangeAsync("UPDATE t SET id=id+100 WHERE id%2=1");
            await pair.ChangeAsync("DELETE FROM t WHERE id<5");
            await pair.CompareAsync("SELECT * FROM t ORDER BY id");
            await pair.CompareAsync("SELECT id,v FROM t WHERE id>0 ORDER BY id DESC");
            await pair.CompareAsync("SELECT * FROM t ORDER BY id", reader: true);
            await pair.RunAsync("ROLLBACK TO SAVEPOINT stage");
            await pair.RunAsync("COMMIT");
            await pair.CompareAsync("SELECT * FROM t ORDER BY id");
            await pair.RunAsync("DROP TABLE t");
        }

        // Spatial values have row codecs but no ordered B-tree comparison.
        await pair.RunAsync("CREATE TABLE t(id INT PRIMARY KEY {storage},g GEOMETRY,h GEOGRAPHY)");
        await pair.RunAsync("INSERT INTO t VALUES(1,'POINT(0 0)','POINT(1 1)'),(2,NULL,NULL)");
        await pair.CompareAsync("SELECT * FROM t ORDER BY id");
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Rollback, a self insert, overflow and unique errors agree across sessions")]
    public async Task InsertAsync_OwnAndConcurrentRows_ShouldMatchRecords()
    {
        await using var pair = await SqlTablePair.CreateAsync();
        await pair.RunAsync("CREATE TABLE t (id INT PRIMARY KEY {storage}, v INT UNIQUE, a TEXT)");
        await pair.CheckStorageAsync("t");
        await pair.RunAsync("INSERT INTO t SELECT n,n+10,'v' FROM GENERATE_SERIES(1,500) g(n)");
        await pair.RunAsync("BEGIN");
        await pair.RunAsync("INSERT INTO t SELECT id+500,v+500,a FROM t");
        await pair.RunAsync("SAVEPOINT mark");
        await pair.RunAsync($"INSERT INTO t VALUES(1100,9999,'{new string('x', 6000)}')");
        await pair.CompareAsync("SELECT * FROM t WHERE id>=999 ORDER BY id");
        await pair.CompareAsync("SELECT COUNT(*),SUM(v) FROM t", reader: true);
        await pair.RunAsync("ROLLBACK TO mark");
        await pair.CompareAsync("SELECT COUNT(*),SUM(v) FROM t");
        await pair.RunAsync("COMMIT");
        await pair.RunAsync("INSERT INTO t VALUES(2000,5000,'ok'),(1,12,'bad')", "CS03037");
        await pair.RunAsync("INSERT INTO t VALUES(1,11,'both')", "CS03037");
        await pair.CompareAsync("SELECT * FROM t WHERE id>990 ORDER BY id", reader: true);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Main scan and seek count rows and a secondary tree can supply the clustering key")]
    public async Task ExplainAsync_DifferentAccessPaths_ShouldCountFetches()
    {
        await using var engine = SqlDatabaseEngine.Create("plans", new());
        var db = await engine.CreateDatabaseAsync("db");
        await using var session = await db.CreateSessionAsync();
        await Execute(session, "CREATE TABLE t(k INT PRIMARY KEY CLUSTERED,v INT,extra TEXT)");
        await Execute(session, "INSERT INTO t VALUES(3,7,'c'),(1,5,'a'),(2,6,'b')");
        await Check("SELECT * FROM t", "ClusteredIndexScan", 3, 0, 0);
        await Check("SELECT * FROM t ORDER BY k DESC", "ClusteredIndexScan", 3, 0, 0);
        await Check("SELECT * FROM t WHERE k=2", "ClusteredIndexSeek", 1, 0, 0);
        await Check("SELECT extra FROM t WHERE k BETWEEN 1 AND 2", "ClusteredIndexSeek", 2, 0, 0);
        await Execute(session, "CREATE UNIQUE INDEX other ON t(v)");
        await Check("SELECT k FROM t WHERE v=7", "IndexOnlyScan", 1, 1, 0);
        await Check("SELECT extra FROM t WHERE v=7", "IndexSeek", 1, 1, 1);

        async Task Check(string sql, string name, int count, int entries, int fetches)
        {
            foreach (string prefix in new[] { "EXPLAIN ", "EXPLAIN ANALYZE " })
            {
                var plan = await Rows(session, prefix + sql);
                var node = plan.Single(row => Equals(row[2], name));
                node[4].ShouldNotBeNull();
                if (prefix == "EXPLAIN ") { continue; }
                Convert.ToInt32(node[7]).ShouldBe(count);
                session.LastStatementMetrics!.IndexEntriesRead.ShouldBe(entries);
                session.LastStatementMetrics.BaseRowsFetched.ShouldBe(fetches);
            }
        }
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Snapshot follows a deleted heap, a newly built secondary and a retired main tree")]
    public async Task SelectAsync_ReplacementAndIndexBuild_ShouldKeepSnapshotOwners()
    {
        await using var engine = SqlDatabaseEngine.Create("owners", new());
        var db = await engine.CreateDatabaseAsync("db");
        await using var session = await db.CreateSessionAsync();
        await using var old = await db.CreateSessionAsync();
        await using var middle = await db.CreateSessionAsync();
        await Execute(session, "CREATE TABLE t (k INT,v INT,x TEXT)");
        await Execute(session, "INSERT INTO t VALUES(1,1,'old')");
        await using var first = await old.BeginTransactionAsync(IsolationLevel.Snapshot);
        await Execute(session, "DELETE FROM t");
        await Execute(session, "CREATE CLUSTERED INDEX main ON t(k)");
        await Execute(session, "INSERT INTO t VALUES(2,2,'middle')");
        await using var second = await middle.BeginTransactionAsync(IsolationLevel.Snapshot);
        await Execute(session, "INSERT INTO t VALUES(3,2,'newer')");
        await Execute(session, "CREATE INDEX by_v ON t(v)");
        (await Rows(middle, "SELECT x FROM t WHERE v=2")).ShouldHaveSingleItem()[0].ShouldBe("middle");
        middle.LastStatementMetrics!.BaseRowsFetched.ShouldBe(1);
        await Execute(session, "TRUNCATE TABLE t");
        await Execute(session, "ALTER TABLE t RENAME COLUMN k TO id");
        await Execute(session, "INSERT INTO t VALUES(4,4,'new')");
        (await Rows(middle, "SELECT id,x FROM t")).ShouldHaveSingleItem().ShouldBe([2, "middle"]);
        (await Rows(old, "SELECT id,x FROM t")).ShouldHaveSingleItem().ShouldBe([1, "old"]);
        (await Rows(session, "SELECT id,x FROM t")).ShouldHaveSingleItem().ShouldBe([4, "new"]);
        // The column is hidden in the new image, but the old rows still live in its tree.
        await Execute(session, "TRUNCATE TABLE t");
        await Execute(session, "DROP INDEX main ON t");
        await Execute(session, "ALTER TABLE t DROP COLUMN id");
        (await Rows(middle, "SELECT x FROM t")).ShouldHaveSingleItem()[0].ShouldBe("middle");
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Changing storage replaces every tree and respects the clustered DDL boundaries")]
    public async Task AlterAsync_StorageChanges_ShouldPublishTogether()
    {
        var storage = new CrashCaptureSqlStorageStrategy();
        await using var engine = SqlDatabaseEngine.Create("ddl", new() { StorageStrategy = storage });
        var db = await engine.CreateDatabaseAsync("db");
        await using var session = await db.CreateSessionAsync();
        await Execute(session, "CREATE TABLE t(k INT,v INT UNIQUE)");
        await CheckPublished(null);
        await Execute(session, "INSERT INTO t VALUES (1,2)");
        await Execute(session, "CREATE CLUSTERED INDEX ix ON t(k)");
        await CheckPublished("ix");
        await Execute(session, "DROP INDEX ix ON t");
        await Execute(session, "ALTER TABLE t ADD CONSTRAINT uq UNIQUE CLUSTERED(k)");
        await CheckPublished("uq");
        (await Rows(session, "SELECT * FROM t")).Single().ShouldBe([1,2]);
        await Execute(session, "ALTER TABLE t DROP CONSTRAINT uq");
        await CheckPublished(null);
        await Execute(session, "TRUNCATE TABLE t");
        await CheckPublished(null);
        var old = db.Catalog.Tables.Single();
        await Execute(session, "ALTER TABLE t ADD CONSTRAINT pk PRIMARY KEY CLUSTERED(k)");
        db.Catalog.Tables.Single().ObjectId.ShouldNotBe(old.ObjectId);
        await CheckPublished("pk");
        await Execute(session, "ALTER TABLE t DROP CONSTRAINT pk");
        await CheckPublished(null);
        await Execute(session, "CREATE CLUSTERED INDEX ix ON t(k DESC)");
        await CheckPublished("ix");
        await Execute(session, "TRUNCATE TABLE t");
        await CheckPublished("ix");
        await Execute(session, "DROP INDEX ix ON t");
        await CheckPublished(null);
        await Execute(session, "ALTER TABLE t ADD COLUMN a INT UNIQUE CLUSTERED");
        await Execute(session, "ALTER TABLE t RENAME COLUMN a TO b");
        await Execute(session, "ALTER TABLE t RENAME TO u");
        await Execute(session, "INSERT INTO u VALUES(1,2,3)");
        var table = db.Catalog.Tables.Single();
        db.DataStorage.HasOwnerPages(table.ObjectId).ShouldBeFalse();
        string name = table.ClusteredIndex!.Name;
        await CheckPublished(name);
        await Refuses(session, "CREATE CLUSTERED INDEX other ON u(k)", "CS03098");
        await Execute(session, $"DROP INDEX {name} ON u");
        await CheckPublished(null);
        await Execute(session, $"CREATE UNIQUE CLUSTERED INDEX {name} ON u(b)");
        await Refuses(session, "ALTER TABLE u DROP COLUMN b", "CS03056");
        await Execute(session, "ALTER TABLE u ALTER COLUMN k TYPE BIGINT");
        await Execute(session, "ALTER TABLE u ADD COLUMN x INT GENERATED ALWAYS AS (k+1) STORED");
        await Execute(session, "ALTER TABLE u ADD CONSTRAINT positive CHECK(k>0)");
        await Execute(session, "ALTER TABLE u ALTER COLUMN k SET NOT NULL");
        var image = storage.CaptureDurableImages();
        await using var reopened = SqlDatabaseEngine.Create("ddl-reopened", new() { StorageStrategy = image });
        var recovered = await reopened.OpenDatabaseAsync("db");
        await using var reader = await recovered.CreateSessionAsync();
        await CheckView(reader, name);
        (await Rows(reader, "SELECT * FROM u")).Single().ShouldBe([1L,2,3,2]);
        await Execute(reader, "DROP TABLE u");
        await CheckView(reader, null);
        await using var dropped = SqlDatabaseEngine.Create("ddl-dropped", new() { StorageStrategy = image.CaptureDurableImages() });
        var afterDrop = await dropped.OpenDatabaseAsync("db");
        await using var observer = await afterDrop.CreateSessionAsync();
        await CheckView(observer, null);
        afterDrop.Catalog.Tables.ShouldBeEmpty();

        async Task CheckPublished(string? expected)
        {
            await CheckView(session, expected);
            await using var copy = SqlDatabaseEngine.Create("ddl-copy", new() { StorageStrategy = storage.CaptureDurableImages() });
            var opened = await copy.OpenDatabaseAsync("db");
            await using var check = await opened.CreateSessionAsync();
            await CheckView(check, expected);
            opened.Catalog.Tables.Single().ObjectId.ShouldBe(db.Catalog.Tables.Single().ObjectId);
        }

        static async Task CheckView(SqlDatabaseSession owner, string? expected)
        {
            var keys = await Rows(owner, "SELECT INDEX_NAME FROM COHESION_SCHEMA.INDEXES WHERE IS_CLUSTERED='YES'");
            if (expected is null) { keys.ShouldBeEmpty(); }
            else { keys.ShouldHaveSingleItem()[0].ShouldBe(expected); }
        }
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Posting trees share a row number index with main trees in either order")]
    [InlineData("FULLTEXT(v)")]
    [InlineData("SPATIAL(g)")]
    public async Task CreateIndex_Posting_ShouldSupportEitherOrder(string method)
    {
        await using var engine = SqlDatabaseEngine.Create("posting", new());
        var db = await engine.CreateDatabaseAsync("db");
        await using var session = await db.CreateSessionAsync();
        await Execute(session, "CREATE TABLE t(k INT,v TEXT,g GEOGRAPHY)");
        string other = $"CREATE INDEX other ON t USING {method}";
        string main = "CREATE CLUSTERED INDEX main ON t(k)";
        await Execute(session, other);
        await Execute(session, main);
        db.Catalog.Tables.Single().RowNumberIndex.ShouldNotBeNull();
        await Execute(session, "DROP INDEX other ON t");
        db.Catalog.Tables.Single().RowNumberIndex.ShouldBeNull();
        await Execute(session, other);
        db.Catalog.Tables.Single().RowNumberIndex.ShouldNotBeNull();
        var previous = db.Catalog.Tables.Single().ObjectId;
        await db.RewriteTableAsync("dbo", "t", CancellationToken.None);
        db.Catalog.Tables.Single().ObjectId.ShouldNotBe(previous);
        db.Catalog.Tables.Single().ClusteredIndex!.Name.ShouldBe("main");
        db.Catalog.Tables.Single().RowNumberIndex.ShouldNotBeNull();
        await Execute(session, "ALTER TABLE t ALTER COLUMN k TYPE BIGINT");
        db.Catalog.Tables.Single().RowNumberIndex.ShouldNotBeNull();
        await Execute(session, "INSERT INTO t(k) VALUES(42)");
        (await Rows(session, "SELECT k FROM t")).Single()[0].ShouldBe(42L);
        db.DataStorage.HasOwnerPages(db.Catalog.Tables.Single().ObjectId).ShouldBeFalse();
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Clustered parent keys and child rows enforce foreign keys for stored rows")]
    public async Task InsertAsync_References_ShouldLockAndCheckKeys()
    {
        await using var engine = SqlDatabaseEngine.Create("references", new());
        var db = await engine.CreateDatabaseAsync("db");
        await using var session = await db.CreateSessionAsync();
        await Execute(session, "CREATE TABLE p(k INT PRIMARY KEY,v INT UNIQUE CLUSTERED)");
        await Execute(session, "CREATE TABLE q(k INT PRIMARY KEY)");
        await Execute(session, "CREATE TABLE c(k INT PRIMARY KEY CLUSTERED,pid INT REFERENCES p(k),v INT REFERENCES p(v)," +
            "qid INT REFERENCES q(k) ON DELETE CASCADE ON UPDATE CASCADE)");
        await Execute(session, "INSERT INTO p VALUES(1,2)");
        await Execute(session, "INSERT INTO q VALUES(1),(2)");
        await using (var write = await session.BeginTransactionAsync())
        {
            await Execute(session, "INSERT INTO c VALUES(4,1,2,1)");
            var parent = db.Catalog.Tables.Single(table => table.Name == "p");
            db.IndexManager.TryGetIndex(parent.ObjectId, parent.ClusteredIndex!.Name, out var tree).ShouldBeTrue();
            await using var cursor = tree.OpenVersionCursor(IndexKeyRange.All);
            (await cursor.MoveNextAsync()).ShouldBeTrue();
            var row = LockResource.Entry(parent.ObjectId, cursor.CurrentEntryReference);
            var probe = await db.Coordinator.BeginAsync(IsolationLevel.ReadCommitted, CancellationToken.None);
            try
            {
                db.Coordinator.LockManager.TryAcquire(probe.Sequence, row, LockMode.Shared).ShouldBeTrue();
                db.Coordinator.LockManager.TryAcquire(probe.Sequence, row, LockMode.Exclusive).ShouldBeFalse();
            }
            finally { await db.Coordinator.RollbackAsync(probe, CancellationToken.None); }
            await write.CommitAsync();
        }
        await Refuses(session, "INSERT INTO c VALUES(5,2,2,1)", "CS03039");
        await Refuses(session, "INSERT INTO c VALUES(5,1,3,1)", "CS03039");
        await Execute(session, "DELETE FROM q WHERE k=2");
        (await Rows(session, "SELECT * FROM c")).Single().ShouldBe([4,1,2,1]);
    }
}
