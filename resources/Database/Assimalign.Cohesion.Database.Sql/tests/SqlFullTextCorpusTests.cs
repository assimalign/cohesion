using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;
using Xunit.Abstractions;

using Assimalign.Cohesion.Database.Sql.Tests.TestObjects;

using static Assimalign.Cohesion.Database.Sql.Tests.SqlPredicateExecutionTests;

namespace Assimalign.Cohesion.Database.Sql.Tests;

[Collection(SqlTimingCollection.Name)]
public sealed class SqlFullTextCorpusTests
{
    private readonly ITestOutputHelper _output;

    public SqlFullTextCorpusTests(ITestOutputHelper output)
    {
        _output = output;
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Seeded searches agree before build, through row changes and after recovery")]
    public async Task ExecuteAsync_GeneratedCorpus_ShouldMatchScansAndRanks()
    {
        var random = new Random(73501);
        var storage = new CrashCaptureSqlStorageStrategy();
        await using var engine = SqlDatabaseEngine.Create("corpus", new() { StorageStrategy = storage });
        var db = await engine.CreateDatabaseAsync("texts", CancellationToken.None);
        await using var session = await db.CreateSessionAsync(CancellationToken.None);
        await ExecuteAsync(session, "CREATE TABLE docs(id INT PRIMARY KEY,body TEXT)");
        for (int start = 0; start < 2000; start += 50)
        {
            await ExecuteAsync(session, "INSERT INTO docs VALUES " + string.Join(',', Enumerable.Range(start, 50).Select(i =>
                $"({i},{Document(i)})")));
        }

        string[] queries = Enumerable.Range(0, 300).Select(Query).ToArray();
        queries.Distinct().Count().ShouldBe(300);
        var expected = new List<object?[]>[queries.Length];
        var watch = Stopwatch.StartNew();
        for (int i = 0; i < queries.Length; i++)
        { expected[i] = await RowsAsync(session, Search(queries[i], false)); }
        var scan = watch.Elapsed;
        watch.Restart();
        await ExecuteAsync(session, "CREATE INDEX words ON docs USING FULLTEXT(body)");
        var build = watch.Elapsed;
        watch.Restart();
        for (int i = 0; i < queries.Length; i++)
        {
            var rows = await RowsAsync(session, Search(queries[i], false));
            session.LastStatementMetrics!.AccessPath.ShouldBe("fulltext:words");
            rows.SelectMany(row => row).ShouldBe(expected[i].SelectMany(row => row), queries[i]);
        }
        _output.WriteLine($"Build {build.TotalMilliseconds:F1} ms, 300 scans {scan.TotalMilliseconds:F1} ms, 300 posting searches {watch.Elapsed.TotalMilliseconds:F1} ms");

        await using var peer = await db.CreateSessionAsync(CancellationToken.None);
        int changes = 0;
        for (int group = 0; group < 30; group++)
        {
            int start = random.Next(0, 1899);
            int end = start + 100;
            string range = $"id >= {start} AND id < {end}";
            string term = "seed" + random.Next(80);
            int first = 2000 + group * 100;
            string values = string.Join(',', Enumerable.Range(start, 100).Select(i => $"({i},'{term} cat')"));
            string sql = (group % 6) switch
            {
                0 => $"UPDATE docs SET body='{term} cats' WHERE {range}",
                1 => $"UPDATE docs SET body=NULL WHERE {range}",
                2 => $"INSERT INTO docs VALUES {values} ON CONFLICT(id) DO UPDATE SET body=excluded.body",
                3 => $"MERGE INTO docs USING (SELECT id FROM docs WHERE {range}) s ON docs.id=s.id WHEN MATCHED THEN UPDATE SET body='{term} birds'",
                4 => $"INSERT INTO docs SELECT id+{first-start},body FROM docs WHERE {range}",
                _ => $"DELETE FROM docs WHERE id >= {first-100} AND id < {first}",
            };
            var result = await ExecuteAsync(session, sql);
            result.AffectedCount.ShouldBe(100);
            changes += (int)result.AffectedCount;
            if (group % 5 == 0)
            {
                await ExecuteAsync(session, "BEGIN");
                await ExecuteAsync(session, "UPDATE docs SET body=body WHERE " + range);
                await ExecuteAsync(session, "SAVEPOINT mark");
                await ExecuteAsync(session, "UPDATE docs SET body='rollback' WHERE " + range);
                await Compare(session, "to_tsquery('rollback')");
                await Compare(peer, "to_tsquery('rollback')");
                (await RowsAsync(peer, Search("to_tsquery('rollback')", false))).ShouldBeEmpty();
                await ExecuteAsync(session, "ROLLBACK TO SAVEPOINT mark");
                await Compare(session, "to_tsquery('rollback')");
                await ExecuteAsync(session, "DELETE FROM docs WHERE " + range);
                await ExecuteAsync(session, "ROLLBACK");
            }
            await Compare(session, $"to_tsquery('{term}')");
            await Compare(session, queries[random.Next(queries.Length)]);
        }
        changes.ShouldBe(3000);

        // Exercise row identity changes even when the text itself is untouched.
        string probe = queries[random.Next(queries.Length)];
        const string extra = "to_tsquery('fresh')";
        await ExecuteAsync(session, "CREATE TABLE parent(k INT PRIMARY KEY)");
        await ExecuteAsync(session, "INSERT INTO parent VALUES (1),(2)");
        await ExecuteAsync(session, "ALTER TABLE docs ADD COLUMN link INT");
        await ExecuteAsync(session, "ALTER TABLE docs ADD CONSTRAINT fk FOREIGN KEY(link) REFERENCES parent(k) ON UPDATE CASCADE ON DELETE SET NULL");
        await ExecuteAsync(session, "INSERT INTO docs VALUES(2000,'fresh',1)");
        await Compare(session, extra);
        await ExecuteAsync(session, "INSERT INTO docs VALUES(2001,'fresh fresh',2),(2002,'fresh bird',2)");
        await Compare(session, extra);
        await ExecuteAsync(session, "UPDATE parent SET k=3 WHERE k=1");
        await Compare(session, extra);
        await ExecuteAsync(session, "DELETE FROM parent WHERE k=3");
        await Compare(session, extra);
        await ExecuteAsync(session, "ALTER TABLE docs DROP CONSTRAINT fk");
        await ExecuteAsync(session, "ALTER TABLE docs ADD CONSTRAINT fk FOREIGN KEY(link) REFERENCES parent(k) ON DELETE CASCADE");
        await ExecuteAsync(session, "DELETE FROM parent WHERE k=2");
        await Compare(session, extra);
        (await RowsAsync(session, Search(extra, false))).Single()[0].ShouldBe(2000);
        await ExecuteAsync(session, "ALTER TABLE docs DROP CONSTRAINT fk");
        await ExecuteAsync(session, "ALTER TABLE docs DROP COLUMN link");
        await Compare(session, probe);
        await ExecuteAsync(session, "DELETE FROM docs WHERE id=2000");
        await Compare(session, extra);
        await ExecuteAsync(session, "ALTER TABLE docs ALTER COLUMN body TYPE VARCHAR(2000)");
        await Compare(session, probe);
        var retained = await RowsAsync(session, Search(probe, true));
        await ExecuteAsync(session, "CREATE TABLE saved AS SELECT id,body FROM docs");
        await ExecuteAsync(session, "TRUNCATE TABLE docs");
        await Compare(session, probe);
        (await RowsAsync(session, Search(probe, false))).ShouldBeEmpty();
        await ExecuteAsync(session, "INSERT INTO docs SELECT id,body FROM saved");
        await Compare(session, probe);
        (await RowsAsync(session, Search(probe, false))).SelectMany(row => row).ShouldBe(retained.SelectMany(row => row));
        await using var reopened = SqlDatabaseEngine.Create("reopened", new() { StorageStrategy = storage.CaptureDurableImages() });
        var recovered = await reopened.OpenDatabaseAsync("texts", CancellationToken.None);
        await using var reader = await recovered.CreateSessionAsync(CancellationToken.None);
        foreach (string query in queries.Take(12)) { await Compare(reader, query); }

        string Document(int id)
        {
            if (id % 37 == 0) { return "NULL"; }
            if (id % 31 == 0) { return "''"; }
            string tail = id % 41 == 0 ? new string(' ', 2) + string.Concat(Enumerable.Repeat("fox cat running ", 80)) : "";
            return $"'Seed{random.Next(80)} seed{random.Next(80)}! café (CAT) cat, 東京 seed{random.Next(80)}{tail}'";
        }

        string Query(int number)
        {
            string a = "seed" + (number / 8 * 37 + 17) % 80, b = "seed" + random.Next(80);
            return (number % 8) switch
            {
                0 => $"to_tsquery('{a} & !{b}')",
                1 => $"plainto_tsquery('{a} cat')",
                2 => $"phraseto_tsquery('{a} café')",
                3 => $"websearch_to_tsquery('{a} OR {b}')",
                4 => $"to_tsquery('simple','{a}:D | {b}')",
                5 => $"plainto_tsquery('simple','{a}')",
                6 => $"phraseto_tsquery('english','東京 {a}')",
                _ => $"websearch_to_tsquery('english','{a} -{b}')",
            };
        }
    }

    private static string Search(string query, bool scan)
    {
        string vector = scan ? "to_tsvector(body || '')" : "to_tsvector(body)";
        return $"SELECT id,ts_rank({vector},{query}),ts_rank_cd({vector},{query},33) FROM docs WHERE {vector} @@ {query} ORDER BY id";
    }

    private static async Task Compare(SqlDatabaseSession session, string query)
    {
        var expected = await RowsAsync(session, Search(query, true));
        var actual = await RowsAsync(session, Search(query, false));
        session.LastStatementMetrics!.AccessPath.ShouldBe("fulltext:words");
        actual.SelectMany(row => row).ShouldBe(expected.SelectMany(row => row), query);
    }
}
