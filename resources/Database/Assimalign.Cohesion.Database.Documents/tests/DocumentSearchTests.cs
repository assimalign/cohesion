using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Transactions;
using Assimalign.Cohesion.Database.Types.Text;

namespace Assimalign.Cohesion.Database.Documents.Tests;

[Collection("Document index concurrency")]
public sealed class DocumentSearchTests
{
    internal static async Task CheckAsync(DocumentDatabaseSession session, DocumentSearchOracle oracle, string text,
        string? path = null, string? index = null, string? residual = null, Func<string, bool>? keep = null,
        Stopwatch? execution = null)
    {
        string receiver = path is null ? "d" : "d." + path;
        string option = index is null ? "" : ", {\"index\":\"" + index + "\"}";
        string query = $"SELECT META(d).id AS id, SEARCH_SCORE(d) AS score FROM items d WHERE SEARCH({receiver}, @q{option})" + residual;
        var expected = oracle.Evaluate(text, path);
        if (keep is not null) { expected = expected.Where(pair => keep(pair.Key)).ToDictionary(); }
        execution?.Start();
        await using var result = (DatabaseResultSet)await session.ExecuteAsync(query,
            new Dictionary<string, object?> { ["q"] = text }, CancellationToken.None);
        await foreach (var row in result.GetRowsAsync(CancellationToken.None))
        {
            string id = row.GetString(0)!;
            if (!expected.Remove(id, out double score)) { throw new ShouldAssertException($"Unexpected {id} for {text}"); }
            double actual = (double)(decimal)row.GetValue(1)!;
            if (Math.Abs(actual - score) > DocumentSearchOracle.Tolerance)
            { throw new ShouldAssertException($"Score for {id} and {text} was {actual}, expected {score}"); }
        }
        execution?.Stop();
        expected.Count.ShouldBe(0, $"Missing results for {text} including {expected.Keys.FirstOrDefault()}");
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - Full-text predicates use the indexed fields, analyzer and correct ranked page")]
    public async Task Execute_Search_ShouldChooseCoveringIndexAndRank()
    {
        await using var engine = DocumentDatabaseEngine.Create("search", new());
        var database = await engine.CreateDatabaseAsync("library");
        await using var session = await database.CreateSessionAsync();
        var collection = await session.CreateCollectionAsync("items");
        var words = new DocumentSearchOracle(TextAnalyzer.Simple, "title", "tags", "data.body");
        var english = new DocumentSearchOracle(TextAnalyzer.English, "title");
        foreach (var (id, json) in new (string, string)[]
        {
            ("a", """{"title":"Blue sky running","tags":["red",null,2,"ÁRBOL"],"data":{"body":"cloud"},"ok":true}"""),
            ("b", """{"title":"blue gray sky runs","tags":["blue","sky"],"ok":false}"""),
            ("c", """{"title":"blue blue blue","tags":[false,["red"],"sky"],"ok":true}"""),
            ("d", """{"title":null,"tags":{},"ok":false}"""),
            ("e", """{"title":"blue and sky","tags":"black","ok":false}"""),
        })
        {
            words.Put(id, json);
            english.Put(id, json);
            await collection.PutAsync(session, id, Encoding.UTF8.GetBytes(json));
        }
        await session.ExecuteAsync("CREATE INDEX z ON items(title,tags,data.body) USING FTS");
        await session.ExecuteAsync("CREATE INDEX a ON items(title) USING FTS WITH {\"analyzer\":\"english\"}");
        await session.ExecuteAsync("CREATE INDEX ordinary ON items(ok)");
        await session.ExecuteAsync("CREATE INDEX IF NOT EXISTS z ON items(ok) USING FTS");

        await CheckAsync(session, english, "run");
        await CheckAsync(session, english, "\"blue and sky\"");
        await CheckAsync(session, words, "run", index: "z");
        await CheckAsync(session, words, "tags:árbol");
        await CheckAsync(session, words, "data.body:cl*");
        await CheckAsync(session, words, "sky", "tags");
        await CheckAsync(session, words, "\"blue sky\"", index: "z");
        await CheckAsync(session, words, "blue -gray", index: "z");
        await CheckAsync(session, words, "tags:sky OR +title:blue -tags:black");
        await CheckAsync(session, words, "sky tags:red", "title");
        await CheckAsync(session, words, "+blue", index: "z", residual: " AND d.ok = true", keep: id => id is "a" or "c");
        // The search finds four documents, and the index on ok two.
        words.Evaluate("blue").Count.ShouldBe(4);
        session.LastQueryDocumentsRead.ShouldBe(2);

        var rows = await DocumentSubqueryTests.RowsAsync(session,
            "SELECT META().id AS id, SEARCH_SCORE() AS s FROM items d WHERE SEARCH(d,'blue') ORDER BY s DESC LIMIT 1");
        string top = english.Evaluate("blue").MaxBy(pair => pair.Value).Key;
        rows.ShouldHaveSingleItem().GetString(0).ShouldBe(top);
        ((double)(decimal)rows[0].GetValue(1)!).ShouldBe(english.Evaluate("blue")[top], DocumentSearchOracle.Tolerance);
        session.LastQueryDocumentsRead.ShouldBe(1);

        var description = (DatabasePlanDescription)await session.ExecuteAsync(
            "EXPLAIN SELECT SEARCH_SCORE() AS s FROM items d WHERE SEARCH(d,'tags:sky') ORDER BY SEARCH_SCORE() DESC LIMIT 2");
        await using (description)
        {
            var operators = new List<(object?, object?)>();
            await foreach (var row in description.GetRowsAsync(CancellationToken.None)) { operators.Add((row.GetValue(2), row.GetValue(4))); }
            operators.ShouldContain(("FullTextSearch", "z"));
        }
        var catalog = await DocumentSubqueryTests.RowsAsync(session,
            "SELECT INDEX_NAME, INDEX_KIND, ANALYZER, PATH, PATHS FROM COHESION_SCHEMA.INDEXES ORDER BY INDEX_NAME");
        catalog.Select(row => row.GetString(1)).ShouldBe(["FTS", "BTREE", "FTS"]);
        catalog.Select(row => row.GetValue(2)).ShouldBe(new object?[] { "english", null, "simple" });
        catalog[2].GetString(3).ShouldBe("title");
        catalog[2].GetValue(4).ShouldBeOfType<JsonElement>().EnumerateArray().Select(p => p.GetString())
            .ShouldBe(["title", "tags", "data.body"]);
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - OR and NOT use membership and scores stay with the source binding")]
    public async Task Execute_BooleanAndJoin_ShouldKeepIndependentScores()
    {
        await using var engine = DocumentDatabaseEngine.Create("membership", new());
        var database = await engine.CreateDatabaseAsync("library");
        await using var session = await database.CreateSessionAsync();
        var items = await session.CreateCollectionAsync("items");
        var oracle = new DocumentSearchOracle(TextAnalyzer.Simple, "t");
        foreach (var (id, json) in new (string, string)[]
        {
            ("a", """{"t":"red red","k":"b"}"""), ("b", """{"t":"sky","k":"a"}"""), ("c", """{"n":1}""")
        })
        { oracle.Put(id, json); await items.PutAsync(session, id, Encoding.UTF8.GetBytes(json)); }
        await session.ExecuteAsync("CREATE INDEX words ON items(t) USING FTS");
        var red = oracle.Evaluate("red");
        var sky = oracle.Evaluate("sky");

        var rows = await DocumentSubqueryTests.RowsAsync(session,
            "SELECT META().id AS id, SEARCH_SCORE() AS s FROM items d WHERE SEARCH(d,'red') OR d.n=1 ORDER BY id");
        rows.Select(row => row.GetString(0)).ShouldBe(red.Keys.Append("c"));
        ((double)(decimal)rows[0].GetValue(1)!).ShouldBe(red["a"], DocumentSearchOracle.Tolerance);
        rows[1].GetValue(1).ShouldBeNull();
        rows = await DocumentSubqueryTests.RowsAsync(session,
            "SELECT META().id AS id FROM items d WHERE NOT SEARCH(d,'red') ORDER BY id");
        rows.Select(row => row.GetString(0)).ShouldBe(new[] { "a", "b", "c" }.Except(red.Keys));
        rows = await DocumentSubqueryTests.RowsAsync(session,
            "SELECT SEARCH_SCORE(x) AS r, SEARCH_SCORE(y) AS s FROM items x JOIN items y ON META(y).id=x.k " +
            "WHERE SEARCH(x,'red') AND SEARCH(y,'sky')");
        var pair = rows.ShouldHaveSingleItem();
        ((double)(decimal)pair.GetValue(0)!).ShouldBe(red["a"], DocumentSearchOracle.Tolerance);
        ((double)(decimal)pair.GetValue(1)!).ShouldBe(sky["b"], DocumentSearchOracle.Tolerance);
        await RefuseAsync(session, "SELECT SEARCH_SCORE() FROM items x WHERE SEARCH(x,'red') OR SEARCH(x,'sky')", "CD01060");
        await RefuseAsync(session, "SELECT SEARCH_SCORE(y) FROM items x JOIN items y ON META(y).id=x.k WHERE SEARCH(x,'red')", "CD01060");
        await RefuseAsync(session, "SELECT SEARCH_SCORE() FROM items x WHERE EXISTS(SELECT RAW 1 FROM items y WHERE SEARCH(y,'red'))", "CD01060");
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - Invalid queries, uncovered paths and unavailable indexes fail before scanning")]
    public async Task Execute_UnsupportedSearch_ShouldRefuseWithLocation()
    {
        await using var engine = DocumentDatabaseEngine.Create("errors", new());
        var database = await engine.CreateDatabaseAsync("library");
        await using var session = await database.CreateSessionAsync();
        await session.CreateCollectionAsync("items");
        const string start = "SELECT * FROM items d WHERE SEARCH(d,";
        await RefuseAsync(session, start + "'red')", "CD01058");
        await session.ExecuteAsync("CREATE INDEX i ON items(t) USING FTS");
        await RefuseAsync(session, start + "'red', {\"index\":\"no\"})", "CD01058");
        await RefuseAsync(session, start + "'other:red')", "CD01058");
        await RefuseAsync(session, "SELECT * FROM items d WHERE SEARCH(t,'red')", "CD01059");
        await RefuseAsync(session, "SELECT SEARCH_SCORE(d) FROM items d", "CD01060");
        await RefuseAsync(session, "SELECT SEARCH(d,'red') FROM items d", "CD01059");
        foreach (string query in new[] { "red OR", "\"open", "red -", "red OR -x", "a:b:c", "ab*cd", "*", "-only", "", "x~2", "t:", "red OR OR green" })
        {
            string statement = start + "'" + query + "')";
            var failure = await RefuseAsync(session, statement, "CD02030");
            failure.Diagnostics[0].Start!.Value.ShouldBeInRange(start.Length + 1, start.Length + query.Length + 1);
        }
        await session.ExecuteAsync("DROP INDEX i ON items");
        await RefuseAsync(session, start + "'red')", "CD01058");
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - Search score binding is local to each query block and pagination follows residual predicates")]
    public async Task Execute_MultiplePredicates_ShouldFilterBeforeOrderingAndPaging()
    {
        await using var engine = DocumentDatabaseEngine.Create("pages", new());
        var database = await engine.CreateDatabaseAsync("library");
        await using var session = await database.CreateSessionAsync();
        var items = await session.CreateCollectionAsync("items");
        var oracle = new DocumentSearchOracle(TextAnalyzer.Simple, "t");
        foreach (var (id, json) in new (string, string)[]
        {
            ("a", """{"t":"red red red","k":0}"""), ("b", """{"t":"red red","k":1}"""),
            ("c", """{"t":"blue blue blue blue","k":1}"""), ("d", """{"t":"red blue","k":1}""")
        })
        { oracle.Put(id, json); await items.PutAsync(session, id, Encoding.UTF8.GetBytes(json)); }
        await session.ExecuteAsync("CREATE INDEX words ON items(t) USING FTS");
        var red = oracle.Evaluate("red");
        var blue = oracle.Evaluate("blue");
        var rows = await DocumentSubqueryTests.RowsAsync(session,
            "SELECT META().id AS id, SEARCH_SCORE() AS s FROM items d WHERE SEARCH(d,'red') AND d.k=1 " +
            "ORDER BY SEARCH_SCORE(d) DESC LIMIT 1");
        var expected = red.Where(hit => hit.Key != "a").MaxBy(hit => hit.Value);
        rows.ShouldHaveSingleItem().GetString(0).ShouldBe(expected.Key);
        ((double)(decimal)rows[0].GetValue(1)!).ShouldBe(expected.Value, DocumentSearchOracle.Tolerance);

        await session.ExecuteAsync("CREATE INDEX by_k ON items(k INCLUDE MISSING)");
        rows = await DocumentSubqueryTests.RowsAsync(session,
            "SELECT META().id AS id, SEARCH_SCORE() AS s FROM items d WHERE SEARCH(d,'red') ORDER BY d.k DESC LIMIT 1");
        rows.ShouldHaveSingleItem().GetString(0).ShouldBe("b");
        ((double)(decimal)rows[0].GetValue(1)!).ShouldBe(red["b"], DocumentSearchOracle.Tolerance);

        rows = await DocumentSubqueryTests.RowsAsync(session,
            "SELECT META().id AS id, SEARCH_SCORE(d) AS s FROM items d WHERE SEARCH(d,'red') OR SEARCH(d,'blue') " +
            "ORDER BY SEARCH_SCORE(d) DESC, id");
        var both = red.Concat(blue).GroupBy(hit => hit.Key).Select(g => (g.Key, Score: g.Max(hit => hit.Value)))
            .OrderByDescending(hit => hit.Score).ThenBy(hit => hit.Key, StringComparer.Ordinal).ToArray();
        rows.Select(row => row.GetString(0)).ShouldBe(both.Select(hit => hit.Key));
        for (int i = 0; i < rows.Count; i++)
        { ((double)(decimal)rows[i].GetValue(1)!).ShouldBe(both[i].Score, DocumentSearchOracle.Tolerance); }

        rows = await DocumentSubqueryTests.RowsAsync(session,
            "SELECT META().id AS id, SEARCH_SCORE() AS s FROM items d WHERE SEARCH(d,'red') " +
            "AND EXISTS(SELECT RAW SEARCH_SCORE() FROM items d WHERE SEARCH(d,'blue')) ORDER BY SEARCH_SCORE() DESC LIMIT 1 OFFSET 1");
        expected = red.OrderByDescending(hit => hit.Value).ElementAt(1);
        blue.ShouldNotBeEmpty();
        rows.ShouldHaveSingleItem().GetString(0).ShouldBe(expected.Key);
        ((double)(decimal)rows[0].GetValue(1)!).ShouldBe(expected.Value, DocumentSearchOracle.Tolerance);
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - Ranked pages keep the same tie order at every offset")]
    public async Task Execute_ScoreTies_ShouldPartitionTheUnpagedResult()
    {
        await using var engine = DocumentDatabaseEngine.Create("ties", new());
        var database = await engine.CreateDatabaseAsync("library");
        await using var session = await database.CreateSessionAsync();
        var items = await session.CreateCollectionAsync("items");
        var oracle = new DocumentSearchOracle(TextAnalyzer.Simple, "t");
        const string document = """{"t":"red"}""";
        foreach (string id in new[] { "z", "a", "m", "b" })
        {
            await items.PutAsync(session, id, Encoding.UTF8.GetBytes(document));
            oracle.Put(id, document);
        }
        await session.ExecuteAsync("CREATE INDEX words ON items(t) USING FTS");
        const string query = "SELECT META().id AS id, SEARCH_SCORE() AS s FROM items d WHERE SEARCH(d,'red') ORDER BY SEARCH_SCORE() DESC";
        var expected = oracle.Evaluate("red");
        var all = await DocumentSubqueryTests.RowsAsync(session, query);
        all.Count.ShouldBe(expected.Count);
        for (int offset = 0; offset < all.Count; offset++)
        {
            var page = await DocumentSubqueryTests.RowsAsync(session, query + $" LIMIT 1 OFFSET {offset}");
            string id = page.ShouldHaveSingleItem().GetString(0)!;
            id.ShouldBe(all[offset].GetString(0));
            expected.Remove(id, out double score).ShouldBeTrue();
            ((double)(decimal)page[0].GetValue(1)!).ShouldBe(score, DocumentSearchOracle.Tolerance);
            ((double)(decimal)all[offset].GetValue(1)!).ShouldBe(score, DocumentSearchOracle.Tolerance);
        }
        expected.ShouldBeEmpty();
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - A quoted path can contain whitespace and query operators")]
    public async Task Execute_QuotedPath_ShouldResolveTheCatalogSpelling()
    {
        await using var engine = DocumentDatabaseEngine.Create("paths", new());
        var database = await engine.CreateDatabaseAsync("library");
        await using var session = await database.CreateSessionAsync();
        await session.CreateCollectionAsync("items");
        await session.ExecuteAsync("INSERT INTO items (KEY, VALUE) VALUES ('a',{'part-name: 1':'red'}),('b',{other:'red'})");
        await session.ExecuteAsync("CREATE INDEX words ON items (['part-name: 1'], other) USING FTS");
        var oracle = new DocumentSearchOracle(TextAnalyzer.Simple, "part-name: 1", "other");
        oracle.Put("a", """{"part-name: 1":"red"}""");
        oracle.Put("b", """{"other":"red"}""");
        var expected = oracle.Evaluate("red", "part-name: 1").Single();
        var rows = await DocumentSubqueryTests.RowsAsync(session,
            "SELECT META().id AS id, SEARCH_SCORE() AS s FROM items d WHERE SEARCH(d,'[''part-name: 1'']:red')");
        rows.ShouldHaveSingleItem().GetString(0).ShouldBe(expected.Key);
        ((double)(decimal)rows[0].GetValue(1)!).ShouldBe(expected.Value, DocumentSearchOracle.Tolerance);
    }

    internal static async Task<DatabaseException> RefuseAsync(DocumentDatabaseSession session, string query, string code)
    {
        var error = await Should.ThrowAsync<DatabaseException>(async () =>
            await session.ExecuteAsync(query, cancellationToken: CancellationToken.None));
        error.Diagnostics.First().Code.ShouldBe(code, query + " " + error.Message);
        return error;
    }
}
