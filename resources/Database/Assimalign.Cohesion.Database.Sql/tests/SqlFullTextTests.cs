using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Sql.Internal;
using Shouldly;
using Xunit;

using static Assimalign.Cohesion.Database.Sql.Tests.SqlPredicateExecutionTests;

namespace Assimalign.Cohesion.Database.Sql.Tests;

public sealed class SqlFullTextTests
{
    [Fact(DisplayName = "Cohesion Test [Sql] - FULLTEXT plans and maintenance follow the visible row versions")]
    public async Task ExecuteAsync_PostingIndex_ShouldFollowDml()
    {
        await using var engine = CreateEngine();
        var database = await engine.CreateDatabaseAsync("search", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await ExecuteAsync(session, "CREATE TABLE fulltext (id INT PRIMARY KEY, config TEXT, title TEXT)");
        await ExecuteAsync(session, "INSERT INTO fulltext VALUES (1,'cats run','dog'),(2,'Dogs','cat'),(3,'cat cat',NULL)");
        const string match = "to_tsvector(config)@@plainto_tsquery('cat')";
        const string sql = "SELECT id,ts_rank(to_tsvector(config),plainto_tsquery('cat')) AS score FROM fulltext WHERE " + match + " ORDER BY score DESC LIMIT 2";
        var expected = await RowsAsync(session, sql);
        expected.Select(row => row[0]).ShouldBe(new object?[] { 3, 1 });
        await ExecuteAsync(session, "CREATE INDEX IF NOT EXISTS words ON fulltext USING FULLTEXT (config) WITH (config = 'english')");
        (await RowsAsync(session, sql)).SelectMany(row => row).ShouldBe(expected.SelectMany(row => row));
        session.LastStatementMetrics!.AccessPath.ShouldBe("fulltext-top:words");
        (await RowsAsync(session, "EXPLAIN " + sql)).SelectMany(row => row).ShouldContain("FullTextTopK");
        await ExecuteAsync(session, "UPDATE fulltext SET config='cat' WHERE id=2");
        await ExecuteAsync(session, "DELETE FROM fulltext WHERE id=3");
        await ExecuteAsync(session, "INSERT INTO fulltext VALUES(4, 'cats', 'dog')");
        (await RowsAsync(session, "SELECT id FROM fulltext WHERE " + match + " ORDER BY id")).Select(row => row[0]).ShouldBe(new object?[] { 1, 2, 4 });
        session.LastStatementMetrics!.AccessPath.ShouldBe("fulltext:words");
        (await RowsAsync(session, "SELECT id FROM fulltext WHERE to_tsvector('simple',config) @@ to_tsquery('cat')")).Count.ShouldBe(1);
        session.LastStatementMetrics!.AccessPath.ShouldNotBe("fulltext:words");
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Exact rank pages and ordinary sorting match PostgreSQL")]
    [InlineData("ts_rank", "", 0.08654518f, 0.082745634f, true)]
    [InlineData("ts_rank_cd", "", 0.4f, 0.3f, true)]
    [InlineData("ts_rank", ",32", 0.0796517f, 0.07642204f, false)]
    public async Task ExecuteAsync_OrderedRanks_ShouldMatchPostgres(string rank, string flags, float first, float second, bool top)
    {
        await using var engine = CreateEngine();
        var db = await engine.CreateDatabaseAsync("ordered", CancellationToken.None);
        await using var session = await db.CreateSessionAsync(CancellationToken.None);
        await ExecuteAsync(session, "CREATE TABLE t(id INT,body TEXT)");
        await ExecuteAsync(session, "INSERT INTO t VALUES(1,'cats'),(4,'cat cat cat cat'),(2,'cat cat'),(3,'cat cat cat'),(5,NULL)");
        const string predicate = "to_tsquery('cat') @@ to_tsvector('english',body)";
        string sql = $"SELECT id,{rank}(to_tsvector(body),to_tsquery('cat'){flags}) AS r FROM t WHERE {predicate} ORDER BY r DESC LIMIT 2";
        var expected = await RowsAsync(session, sql);
        expected.Count.ShouldBe(2);
        expected[0][1].ShouldBeOfType<float>().ShouldBe(first, 0.000001f);
        expected[1][1].ShouldBeOfType<float>().ShouldBe(second, 0.000001f);
        await ExecuteAsync(session, "CREATE INDEX words ON t USING FULLTEXT(body)");
        (await RowsAsync(session, sql)).SelectMany(row => row).ShouldBe(expected.SelectMany(row => row));
        session.LastStatementMetrics!.AccessPath.ShouldBe(top ? "fulltext-top:words" : "fulltext:words");
        string direct = $"SELECT id FROM t WHERE {predicate} ORDER BY {rank}(to_tsvector(body),to_tsquery('cat'){flags}) DESC LIMIT 2";
        (await RowsAsync(session, direct)).Select(row => row[0]).ShouldBe(new object?[] { 4, 3 });
        session.LastStatementMetrics!.AccessPath.ShouldBe(top ? "fulltext-top:words" : "fulltext:words");
        var limited = await RowsAsync(session, sql.Replace("ORDER BY", "AND id<=2 ORDER BY"));
        limited.Select(row => row[0]).ShouldBe(new object?[] { 2, 1 });
        session.LastStatementMetrics!.AccessPath.ShouldBe("fulltext:words");
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Multi-column simple search respects each key and excludes row-dependent queries")]
    public async Task ExecuteAsync_ColumnAndConfig_ShouldMatchResidual()
    {
        await using var engine = CreateEngine();
        var database = await engine.CreateDatabaseAsync("config", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await ExecuteAsync(session, "CREATE TABLE t(id INT, title TEXT, body TEXT)");
        await ExecuteAsync(session, "INSERT INTO t VALUES(1,'dogs','dog'),(2,'dog','dogs'),(3,'dog dog','dog'),(4,'the',NULL)");
        string[] where =
        [
            "to_tsvector('simple', title) @@ 'dogs'::tsquery",
            "to_tsvector('simple', body) @@ to_tsquery('simple','dogs')",
            "to_tsvector('simple', title||' '||body) @@ phraseto_tsquery('simple','dogs dog')",
            "to_tsvector('simple', body) @@ plainto_tsquery('simple',title)",
            "to_tsvector(title) @@ to_tsquery('dog')",
            "to_tsvector('simple', title) @@ to_tsquery('simple','dogs') OR id=4",
            "NOT (to_tsvector('simple', title) @@ to_tsquery('simple','dogs'))",
            "to_tsvector('simple', title) @@ (tsquery 'the' || tsquery 'dogs')",
        ];
        var expected = new List<object?[]>();
        foreach (string predicate in where) { expected.Add(await Query(predicate)); }
        await ExecuteAsync(session, "CREATE INDEX words ON t USING FULLTEXT(title,body) WITH(config='simple')");
        for (int i = 0; i < where.Length; i++)
        {
            (await Query(where[i])).ShouldBe(expected[i], where[i]);
            session.LastStatementMetrics!.AccessPath.ShouldBe(i is 0 or 1 or 7 ? "fulltext:words" : "scan");
        }

        async Task<object?[]> Query(string predicate)
            => (await RowsAsync(session, "SELECT id FROM t WHERE " + predicate + " ORDER BY id")).Select(row => row[0]).ToArray();
    }

    // Keep differences separate from the exact replay. The second column is
    // PostgreSQL 16.15 to_tsvector('english', input) at the default settings.
    [Theory(DisplayName = "Cohesion Test [Sql] - English token boundaries have explicit PostgreSQL differences")]
    [InlineData("state-of-the-art", "'art':5 'state':2 'state-of-the-art':1", "'art':4 'state':1")]
    [InlineData("cat-dog", "'cat':2 'cat-dog':1 'dog':3", "'cat':1 'dog':2")]
    [InlineData("co-operate", "'co':2 'co-oper':1 'oper':3", "'co':1 'oper':2")]
    [InlineData("e-mail", "'e':2 'e-mail':1 'mail':3", "'e':1 'mail':2")]
    [InlineData("cats@example.com", "'cats@example.com':1", "'cat':1 'com':3 'exampl':2")]
    [InlineData("3.14", "'3.14':1", "'14':2 '3':1")]
    public async Task ExecuteAsync_EnglishTokenBoundaries_ShouldFollowSharedAnalyzer(string input, string postgres, string expected)
    {
        await using var engine = CreateEngine();
        var database = await engine.CreateDatabaseAsync("words", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        var actual = (await RowsAsync(session, $"SELECT to_tsvector('english','{input}')")).Single().Single();
        actual.ShouldBe(expected);
        actual.ShouldNotBe(postgres);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Text search matches recorded PostgreSQL results and SQLSTATE classes")]
    public async Task ExecuteAsync_ReferenceExpressions_ShouldMatchPostgres()
    {
        await using var engine = CreateEngine();
        var database = await engine.CreateDatabaseAsync("oracle", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        var failures = new List<string>();
        int cases = 0;
        foreach (string line in File.ReadLines(Fixture()))
        {
            string[] fields = line.Split('\t');
            string sql = fields[0], expected = fields[1];
            cases++;
            try
            {
                var actual = (await RowsAsync(session, sql)).Single().Single();
                if (actual is float number && float.TryParse(expected, CultureInfo.InvariantCulture, out float target) && Math.Abs(number - target) <= 0.000001f) { continue; }
                string value = actual switch { null => "NULL", true => "true", false => "false", _ => actual.ToString()! };
                if (expected != value) { failures.Add(sql + " expected " + expected + " got " + value); }
            }
            catch (DatabaseException error)
            {
                var state = error.Diagnostics.FirstOrDefault()?.Code switch
                {
                    "CS05101" => "42704", "CS05104" => "42601", "CS05105" => "22023", "CS05106" => "54000",
                    "CS05108" => "2202E", "CS05109" => "22004", "CS01006" => "42883",
                    _ => null,
                };
                if ("!" + state != expected) { failures.Add(sql + " expected " + expected + " got " + error.Diagnostics.FirstOrDefault()?.Code + " " + error.Message); }
            }
        }
        failures.ShouldBeEmpty();
        cases.ShouldBeGreaterThanOrEqualTo(600);

        static string Fixture([CallerFilePath] string file = "")
            => Path.Combine(Path.GetDirectoryName(file)!, "TestObjects", "FullTextPostgres16_15.tsv");
    }
}
