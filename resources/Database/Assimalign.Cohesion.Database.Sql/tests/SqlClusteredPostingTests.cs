using System;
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
public sealed class SqlClusteredPostingTests
{
    private const string spatial = " USING SPATIAL(g) WITH (xmin=-1,ymin=-1,xmax=101,ymax=101)";
    private const string words = "CREATE INDEX words ON t USING FULLTEXT(a,b)";
    private const string cat = "to_tsvector(a) @@ to_tsquery('cat')";
    private const string box = "g && ST_MakeEnvelope(0,0,10,10,0)";

    [Fact(DisplayName = "Cohesion Test [Sql] - Every full-text column has a distinct dense checked document number")]
    public void Document_ConsecutiveRows_ShouldRoundTripEveryOrdinal()
    {
        foreach (int columns in new[] { 1, 2, 3, 32 })
        {
            foreach (ulong number in new[] { 7UL, 2048UL, 65535UL, 65536UL })
            {
                var row = new SqlRowId(number);
                for (int i = 0; i < columns; i++)
                {
                    ulong document = row.Document(i, columns);
                    document.ShouldBe(number * (ulong)columns + (ulong)i);
                    SqlRowId.TryReadDocument(document, i, columns, out var decoded).ShouldBeTrue();
                    decoded.ShouldBe(row);
                    SqlRowId.TryReadDocument(document, i + 1, columns, out _).ShouldBeFalse();
                }
            }
        }
        Should.Throw<OverflowException>(() => new SqlRowId(long.MaxValue).Document(1, 3));
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - First posting builds all row number versions and sees a pinned reader")]
    public async Task CreateIndexAsync_HistoricalKeys_ShouldCopyAllStoredVersions()
    {
        await using var engine = SqlDatabaseEngine.Create("versions", new());
        var db = await engine.CreateDatabaseAsync("db");
        await using var editor = await db.CreateSessionAsync();
        await using var reader = await db.CreateSessionAsync();
        await Execute(editor, "CREATE TABLE t(k INT PRIMARY KEY CLUSTERED,a TEXT,b TEXT)");
        await Execute(editor, "INSERT INTO t VALUES(1,'cat','one')");
        await using var old = await reader.BeginTransactionAsync(IsolationLevel.Snapshot, CancellationToken.None);
        await Execute(editor, "BEGIN");
        await Execute(editor, "UPDATE t SET k=2,a='dog'");
        await Execute(editor, "UPDATE t SET k=3,a='bird'");
        await Execute(editor, "COMMIT");
        await Execute(editor, words);
        var table = db.Catalog.Tables.Single();
        db.IndexManager.TryGetIndex(table.ObjectId, "", out var numbers).ShouldBeTrue();
        db.IndexManager.TryGetIndex(table.ObjectId, table.ClusteredIndex!.Name, out var main).ShouldBeTrue();
        await using (var rows = main.OpenVersionCursor(IndexKeyRange.All))
        await using (var entries = numbers.OpenVersionCursor(IndexKeyRange.All))
        {
            var versions = new HashSet<(ulong, TransactionSequence, TransactionSequence, uint, string)>();
            while (await rows.MoveNextAsync())
            {
                versions.Add((rows.CurrentEntryReference, rows.CurrentVersion.Writer, rows.CurrentDeleter,
                    rows.CurrentVersion.Step, Convert.ToHexString(rows.CurrentKey.Encoded.Span))).ShouldBeTrue();
            }
            versions.Count.ShouldBe(3);
            while (await entries.MoveNextAsync())
            {
                entries.CurrentKey.Encoded.Span.SequenceEqual(IndexKey.FromUInt64(entries.CurrentEntryReference).Encoded.Span).ShouldBeTrue();
                versions.Remove((entries.CurrentEntryReference, entries.CurrentVersion.Writer, entries.CurrentDeleter,
                    entries.CurrentVersion.Step, Convert.ToHexString(SqlRowVersions.ReadClusteringKey(entries.CurrentPayload.Span)))).ShouldBeTrue();
            }
            versions.ShouldBeEmpty();
        }
        (await Rows(reader, $"SELECT k FROM t WHERE {cat}")).Single()[0].ShouldBe(1);
        (await Rows(editor, "SELECT k FROM t WHERE to_tsvector(a) @@ to_tsquery('bird')")).Single()[0].ShouldBe(3);
        await old.CommitAsync(CancellationToken.None);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Random writes agree on documents, ranks and distances across storage layouts")]
    [InlineData(false, 31209)]
    [InlineData(true, 45372)]
    public async Task ExecuteAsync_RandomChanges_ShouldAgreeWithRecordPages(bool geography, int seed)
    {
        await using var pair = await SqlTablePair.CreateAsync();
        var random = new Random(seed);
        string type = geography ? "GEOGRAPHY" : "GEOMETRY(GEOMETRY,0)";
        string origin = (geography ? "geography" : "geometry") + " 'POINT(5 5)'";
        string radius = geography ? "500000" : "5";
        await pair.RunAsync($"CREATE TABLE t(id INT PRIMARY KEY,k INT,a TEXT,b TEXT,c TEXT,g {type},n INT)");
        await pair.RunAsync("CREATE {storage} INDEX main ON t(k DESC)");
        await pair.CheckStorageAsync("t");
        await pair.ChangeAsync("INSERT INTO t VALUES " + string.Join(',', Enumerable.Range(1, 80).Select(Value)));
        await pair.RunAsync("CREATE INDEX single_text ON t USING FULLTEXT(a)");
        await pair.CompareAsync($"SELECT ts_rank(to_tsvector(a),to_tsquery('cat')) AS rank FROM t WHERE {cat} ORDER BY rank DESC LIMIT 5");
        await pair.RunAsync(words);
        await pair.RunAsync("CREATE INDEX triple_text ON t USING FULLTEXT(a,b,c)");
        await pair.RunAsync("CREATE INDEX near ON t" + (geography ? " USING SPATIAL(g)" : spatial));
        await Check();
        await pair.RunAsync("BEGIN");
        for (int i = 0; i < 80; i++)
        {
            int id = random.Next(1, 81);
            await pair.ChangeAsync((i % 8) switch
            {
                0 => $"UPDATE t SET n=n+1 WHERE id={id}",
                1 => $"UPDATE t SET k={random.Next(10)},b={Text()} WHERE id={id}",
                2 => $"UPDATE t SET a={Text()},g={Shape()} WHERE id={id}",
                3 => $"DELETE FROM t WHERE id={id}",
                4 => $"INSERT INTO t VALUES {Value(id)} ON CONFLICT(id) DO UPDATE SET a=excluded.a,k=excluded.k",
                5 => $"INSERT INTO t VALUES {Value(i + 81)}",
                6 => $"UPDATE t SET c={Text()} WHERE id={id}",
                _ => $"MERGE INTO t USING (SELECT {id} AS i) s ON t.id=s.i WHEN MATCHED THEN UPDATE SET n=t.n+1",
            });
        }
        await Check();
        await pair.RunAsync("COMMIT");
        await pair.ChangeAsync("INSERT INTO t VALUES(1000,123,'cat','cat','cat',NULL,9)");
        await pair.CompareAsync($"UPDATE t SET k=-k WHERE {cat} AND n=9 RETURNING id,k");
        await pair.CompareAsync($"DELETE FROM t WHERE {cat} AND n=9 RETURNING id,k");
        await pair.ChangeAsync($"UPDATE t SET n=n+1 WHERE ST_DWithin(g,{origin},{radius})");
        await pair.ChangeAsync("UPDATE t SET b='" + string.Concat(Enumerable.Repeat("cat tree ", 1600)) + "' WHERE id=85");
        await Check();
        await pair.RewriteAsync("t");
        await Check();

        string Value(int i) => $"({i},{random.Next(10)},{Text()},{Text()},{Text()},{Shape()},0)";
        string Text() => random.Next(5) switch { 0 => "NULL", 1 => "'cat dog'", 2 => "'cat cat'", 3 => "''", _ => "'dog tree'" };
        string Shape() => random.Next(6) == 0 ? "NULL" : $"'POINT({random.Next(15)} {random.Next(15)})'";

        async Task Check()
        {
            await pair.CompareAsync("SELECT id,k,a,b,c,n FROM t ORDER BY id");
            foreach (var column in new[] { "a", "b", "c" })
            {
                string v = $"to_tsvector({column})";
                foreach (var q in new[] { "cat", "cat & dog", "tree | dog", "cat & !dog", "cat <-> dog" })
                {
                    await pair.CompareAsync($"SELECT id,ts_rank({v},to_tsquery('{q}')),ts_rank_cd({v},to_tsquery('{q}')) " +
                        $"FROM t WHERE {v} @@ to_tsquery('{q}') ORDER BY id");
                }
            }
            await pair.CompareAsync($"SELECT id,ST_Distance(g,{origin}) FROM t WHERE ST_DWithin(g,{origin},{radius}) ORDER BY id");
            await pair.CompareAsync($"SELECT id,g <-> {origin} FROM t ORDER BY g <-> {origin},id LIMIT 12");
            if (!geography) { await pair.CompareAsync($"SELECT id FROM t WHERE {box} ORDER BY id"); }
        }
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Replacing an identical document after a wait and rolling back preserve old readers")]
    public async Task UpdateAsync_StableDocument_ShouldFollowTheLockedVersion()
    {
        await using var pair = await SqlTablePair.CreateAsync();
        await pair.RunAsync("CREATE TABLE t(k INT PRIMARY KEY {storage},a TEXT,b TEXT)");
        await pair.RunAsync(words);
        await pair.RunAsync("INSERT INTO t VALUES(1,'cat','tree')");
        await pair.RunAsync("BEGIN ISOLATION LEVEL REPEATABLE READ", reader: true);
        await Check(true);
        await pair.RunAsync("BEGIN");
        await pair.RunAsync("UPDATE t SET k=2,a='dog'");
        await pair.RunAsync("SAVEPOINT here");
        await pair.RunAsync("UPDATE t SET a='cat'");
        await Check(false);
        await pair.RunAsync("UPDATE t SET a='dog'");
        await pair.RunAsync("ROLLBACK TO here");
        await Check(false);
        await pair.RunAsync("UPDATE t SET a='cat'");
        await pair.RunAsync("COMMIT");
        await Check(true);
        await pair.RunAsync("DELETE FROM t WHERE k=2");
        await pair.RunAsync("INSERT INTO t VALUES(2,'dog','cat')");
        await Check(false);
        await Check(true);
        await pair.RunAsync("COMMIT", reader: true);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        await pair.RaceAsync("UPDATE t SET a='cat' WHERE k=2", "UPDATE t SET a='tree' WHERE k=2 RETURNING a",
            true, IsolationLevel.ReadCommitted, stop.Token);
        await Check(false);

        async Task Check(bool reader)
        {
            foreach (string term in new[] { "cat", "dog", "tree" })
            { await pair.CompareAsync($"SELECT k,a,b FROM t WHERE to_tsvector(a) @@ to_tsquery('{term}') ORDER BY k", reader); }
        }
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Cascading a key after a wait preserves the other text written under the row lock")]
    public async Task UpdateAsync_WaitingCascade_ShouldEndOnlyTheLiveDocument()
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        await using var pair = await SqlTablePair.CreateAsync();
        await pair.RunAsync("CREATE TABLE p(a VARCHAR(20) PRIMARY KEY)");
        await pair.RunAsync("CREATE TABLE t(a VARCHAR(20) PRIMARY KEY {storage} REFERENCES p(a) ON UPDATE CASCADE,b TEXT)");
        await pair.RunAsync(words);
        await pair.RunAsync("INSERT INTO p VALUES('cat')");
        await pair.RunAsync("INSERT INTO t VALUES('cat','tree')");
        await pair.RaceAsync("UPDATE t SET b='bird' WHERE a='cat'", "UPDATE p SET a='dog' WHERE a='cat'",
            true, IsolationLevel.ReadCommitted, stop.Token);
        await pair.CompareAsync($"SELECT a,b FROM t WHERE {cat}");
        await pair.CompareAsync("SELECT a,b FROM t WHERE to_tsvector(a) @@ to_tsquery('dog')");
        await pair.CompareAsync("SELECT a,b FROM t WHERE to_tsvector(b) @@ to_tsquery('bird')");
        await pair.CompareAsync("SELECT a,b FROM t WHERE to_tsvector(b) @@ to_tsquery('tree')");
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Only a changed cell or a changed clustering key writes its index")]
    public async Task UpdateAsync_ChangedCells_ShouldVersionOnlyTheirOwnDocuments()
    {
        await using var engine = SqlDatabaseEngine.Create("writes", new());
        var db = await engine.CreateDatabaseAsync("db");
        await using var session = await db.CreateSessionAsync();
        await Execute(session, "CREATE TABLE t(k INT PRIMARY KEY CLUSTERED,a TEXT,b TEXT,n INT,g GEOMETRY(POINT,0))");
        await Execute(session, words);
        await Execute(session, "CREATE INDEX near ON t" + spatial);
        await Execute(session, "INSERT INTO t VALUES(1,'cat','tree',0,'POINT(2 3)')");
        var table = db.Catalog.Tables.Single();
        db.IndexManager.TryGetIndex(table.ObjectId, "", out var numbers).ShouldBeTrue();
        db.IndexManager.TryGetPosting(table.ObjectId, "words", out var text).ShouldBeTrue();
        db.IndexManager.TryGetPosting(table.ObjectId, "near", out var places).ShouldBeTrue();
        await using var reader = await db.CreateSessionAsync();
        await using var pin = await reader.BeginTransactionAsync(IsolationLevel.Snapshot, CancellationToken.None);
        await Counts(1, 2, 1);
        await Execute(session, "UPDATE t SET n=1");
        await Counts(1, 2, 1);
        await Execute(session, "UPDATE t SET k=2");
        await Counts(2, 2, 1);
        await Execute(session, "UPDATE t SET a='dog'");
        await Counts(2, 3, 1);
        await Execute(session, "UPDATE t SET g='POINT(3 4)'");
        await Counts(2, 3, 2);
        (await Rows(reader, $"SELECT k FROM t WHERE {cat}")).Single()[0].ShouldBe(1);
        (await Rows(reader, $"SELECT k FROM t WHERE {box}")).Single()[0].ShouldBe(1);
        (await Rows(session, $"SELECT k FROM t WHERE {cat}")).ShouldBeEmpty();
        (await Rows(session, $"SELECT k FROM t WHERE {box}")).Single()[0].ShouldBe(2);
        await pin.CommitAsync(CancellationToken.None);

        async Task Counts(int versions, int documents, int shapes)
        {
            await using var cursor = numbers.OpenVersionCursor(IndexKeyRange.All);
            int count = 0;
            while (await cursor.MoveNextAsync()) { count++; }
            count.ShouldBe(versions);
            var counters = text.GetCounters(PostingTerm.EncodeKey("tree"));
            counters.EntryCount.ShouldBe(documents);
            counters.PostingCount.ShouldBe(1);
            places.GetCounters(SqlSpatialIndex.Overflow).EntryCount.ShouldBe(shapes);
        }
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Nearest orders complete ties as a scan and detects a tie across the limit")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SelectAsync_EqualDistances_ShouldKeepScanOrder(bool clustered)
    {
        await using var engine = SqlDatabaseEngine.Create("ties", new());
        var db = await engine.CreateDatabaseAsync("db");
        await using var session = await db.CreateSessionAsync();
        await Execute(session, "CREATE TABLE t(id INT,k INT,g GEOMETRY(POINT,0))");
        if (clustered) { await Execute(session, "CREATE CLUSTERED INDEX main ON t(k DESC)"); }
        await Execute(session, "INSERT INTO t VALUES(1,1,'POINT(5 5)'),(2,9,'POINT(5 5)'),(3,9,'POINT(5 5)')," +
            "(4,5,'POINT(5 6)'),(5,3,NULL),(6,4,'POINT EMPTY'),(7,4,NULL),(8,1,NULL)");
        await Execute(session, "INSERT INTO t SELECT 10+i,i,ST_Point(90,90,0) FROM GENERATE_SERIES(1,3000) AS s(i)");
        const string query = "SELECT id FROM t ORDER BY g <-> ST_Point(5,5,0) ";
        string[] pages = ["NULLS LAST LIMIT 3", "NULLS LAST LIMIT 2", "NULLS FIRST LIMIT 4", "NULLS FIRST LIMIT 2",
            "NULLS LAST LIMIT 2 OFFSET 1"];
        var expected = new int[pages.Length][];
        for (int i = 0; i < pages.Length; i++) { expected[i] = await Ids(pages[i]); }
        await Execute(session, "CREATE INDEX near ON t" + spatial);
        for (int i = 0; i < pages.Length; i++)
        {
            (await Ids(pages[i])).ShouldBe(expected[i], pages[i]);
            session.LastStatementMetrics!.AccessPath.ShouldBe(clustered && i is 1 or 3 ? "seek:main" : "spatial-nearest:near", pages[i]);
            // Three points at the origin, once to measure and once to return. No farther ring.
            if (i == 0) { session.LastStatementMetrics.RecordsExamined.ShouldBe(6); }
        }

        // Three spatial candidates cost six B-tree fetches in a main tree.
        await Execute(session, "CREATE INDEX by_id ON t(id)");
        var selected = await Rows(session, "SELECT id FROM t WHERE id BETWEEN 1 AND 5 AND ST_Intersects(g,ST_Point(5,5,0))");
        selected.Select(row => (int)row[0]!).Order().ShouldBe(new[] { 1, 2, 3 });
        session.LastStatementMetrics!.AccessPath.ShouldBe(clustered ? "seek:by_id" : "spatial:near");

        async Task<int[]> Ids(string page) => (await Rows(session, query + page)).Select(row => (int)row[0]!).ToArray();
    }
}
