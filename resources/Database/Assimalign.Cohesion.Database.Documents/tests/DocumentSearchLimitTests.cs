using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Documents.Internal;
using Assimalign.Cohesion.Database.Types.Text;

namespace Assimalign.Cohesion.Database.Documents.Tests;

[Collection("Document index concurrency")]
public sealed class DocumentSearchLimitTests
{
    [Fact(DisplayName = "Cohesion Test [Documents] - All 32 field tags are addressable and the definition still fits one catalog record")]
    public async Task Execute_MaximumPaths_ShouldCoverLastFieldAndRejectLongDefinition()
    {
        await using var engine = DocumentDatabaseEngine.Create("paths", new());
        var database = await engine.CreateDatabaseAsync("library");
        await using var session = await database.CreateSessionAsync();
        var items = await session.CreateCollectionAsync("items");
        string[] paths = Enumerable.Range(0, 32).Select(i => "p" + i).ToArray();
        string longPaths = string.Join(",", paths.Select(p => new string('p', 260) + p));
        await DocumentSearchTests.RefuseAsync(session, $"CREATE INDEX words ON items({longPaths}) USING FTS", "CD03026");
        database.DataStorage.GetIndexOwners(0).ShouldBeEmpty();
        const string document = """{"p0":"red","p31":"blue"}""";
        await items.PutAsync(session, "x", Encoding.UTF8.GetBytes(document));
        await session.ExecuteAsync($"CREATE INDEX words ON items({string.Join(",", paths)}) USING FTS");
        var oracle = new DocumentSearchOracle(TextAnalyzer.Simple, paths);
        oracle.Put("x", document);
        await DocumentSearchTests.CheckAsync(session, oracle, "p31:blue");
        await DocumentSearchTests.CheckAsync(session, oracle, "p0:blue");
        await DocumentSearchTests.CheckAsync(session, oracle, "blue");
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - UTF-8 term length includes the field tag")]
    [InlineData(false, 1024)]
    [InlineData(true, 1023)]
    public async Task Execute_TermLimit_ShouldCountBytes(bool multi, int length)
    {
        await using var engine = DocumentDatabaseEngine.Create("term", new());
        var database = await engine.CreateDatabaseAsync("library");
        await using var session = await database.CreateSessionAsync();
        var items = await session.CreateCollectionAsync("items");
        string[] paths = multi ? ["t", "u"] : ["t"];
        string term = new string('é', 511) + new string('b', length - 1022);
        string document = "{\"t\":\"" + term + " " + new string('x', 2047) + "\"}";
        await items.PutAsync(session, "x", Encoding.UTF8.GetBytes(document));
        await session.ExecuteAsync($"CREATE INDEX words ON items({string.Join(",", paths)}) USING FTS");
        var oracle = new DocumentSearchOracle(TextAnalyzer.Simple, paths);
        oracle.Put("x", document);
        await DocumentSearchTests.CheckAsync(session, oracle, term);
        await DocumentSearchTests.CheckAsync(session, oracle, "xx*");
        await DocumentSearchTests.RefuseAsync(session, $"UPDATE items SET t='{term}b'", "CD02026");
        await DocumentSearchTests.CheckAsync(session, oracle, term);
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - Per-document vector capacity includes aligned position arrays")]
    public void Analyze_VectorLimit_ShouldRefuseCrossingTheLastByte()
    {
        var index = new DocumentIndexMetadata(Guid.NewGuid(), "words", [DocumentIndexKey.Scalar("t")], false, false, 1) { AnalyzerId = 1 };
        string stem = new string('a', 1020);
        DocumentText Analyze(int count)
        {
            string value = string.Join(" ", Enumerable.Range(0, count).Select(n => stem + n.ToString("D4")));
            using var document = JsonDocument.Parse("{\"t\":\"" + value + "\"}");
            return DocumentTextAnalysis.Read(document.RootElement, index, CancellationToken.None, null);
        }

        // Each distinct term uses 1,024 bytes plus a position count and one position.
        Analyze(1020).Terms.Length.ShouldBe(1020);
        Should.Throw<DocumentCatalogException>(() => Analyze(1021)).Code.ShouldBe("CD02031");
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - Both build and retained hits draw from the statement grant")]
    public async Task Execute_SmallGrant_ShouldFailClosedAndKeepTheIndexUsable()
    {
        await using var engine = DocumentDatabaseEngine.Create("grant", new()
        { StatementMemoryBudget = 256 * 1024, MaintenanceInterval = TimeSpan.FromHours(1) });
        var database = await engine.CreateDatabaseAsync("library");
        await using var session = await database.CreateSessionAsync();
        var items = await session.CreateCollectionAsync("items");
        await session.ExecuteAsync("CREATE INDEX words ON items(t) USING FTS");
        var oracle = new DocumentSearchOracle(TextAnalyzer.Simple, "t");
        for (int i = 0; i < 1000; i++)
        {
            string id = i.ToString();
            string document = "{\"t\":\"common word" + id + "\"}";
            await items.PutAsync(session, id, Encoding.UTF8.GetBytes(document));
            oracle.Put(id, document);
        }
        await DocumentSearchTests.RefuseAsync(session, "CREATE INDEX other ON items(t) USING FTS", "CD05018");
        await DocumentSearchTests.RefuseAsync(session, "SELECT * FROM items d WHERE SEARCH(d,'common')", "CD05018");
        await DocumentSearchTests.RefuseAsync(session, "SELECT * FROM items d WHERE SEARCH(d,'common',{\"index\":\"other\"})", "CD01058");
        await DocumentSearchTests.CheckAsync(session, oracle, "word4");
        for (int i = 0; i < 8; i++) { database.Coordinator.RunVersionPurgePass(CancellationToken.None); }
        database.DataStorage.GetIndexOwners(0).ShouldHaveSingleItem();
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - Expansion bounds and query parameter type are checked before returning results")]
    public async Task Execute_QueryLimits_ShouldRejectWidePrefixAndWrongParameterType()
    {
        await using var engine = DocumentDatabaseEngine.Create("expansion", new());
        var database = await engine.CreateDatabaseAsync("library");
        await using var session = await database.CreateSessionAsync();
        var items = await session.CreateCollectionAsync("items");
        string document = "{\"t\":\"" + string.Join(' ', Enumerable.Range(0, 129).Select(i => "word" + i)) + "\"}";
        await items.PutAsync(session, "x", Encoding.UTF8.GetBytes(document));
        await session.ExecuteAsync("CREATE INDEX words ON items(t) USING FTS");
        var oracle = new DocumentSearchOracle(TextAnalyzer.Simple, "t");
        oracle.Put("x", document);
        await DocumentSearchTests.CheckAsync(session, oracle, "word12*");
        await DocumentSearchTests.RefuseAsync(session, "SELECT * FROM items d WHERE SEARCH(d,'word*')", "CD02030");
        var error = await Should.ThrowAsync<DatabaseException>(async () =>
            await session.ExecuteAsync("SELECT * FROM items d WHERE SEARCH(d,@q)",
                new Dictionary<string, object?> { ["q"] = 4 }, CancellationToken.None));
        error.Diagnostics.First().Code.ShouldBe("CD02029");
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - Full-text suffix words remain unquoted collection, field and alias names")]
    [InlineData("using", "fts")]
    [InlineData("fts", "using")]
    public async Task Execute_ContextualIdentifiers_ShouldRemainOrdinaryNames(string collection, string alias)
    {
        await using var engine = DocumentDatabaseEngine.Create("names", new());
        var database = await engine.CreateDatabaseAsync("library");
        await using var session = await database.CreateSessionAsync();
        var items = await session.CreateCollectionAsync(collection);
        string json = "{\"" + collection + "\":\"red\"}";
        await items.PutAsync(session, "x", Encoding.UTF8.GetBytes(json));
        await session.ExecuteAsync($"CREATE INDEX {alias} ON {collection} ({collection}) USING FTS");
        var oracle = new DocumentSearchOracle(TextAnalyzer.Simple, collection);
        oracle.Put("x", json);
        var rows = await DocumentSubqueryTests.RowsAsync(session,
            $"SELECT META({alias}).id AS id, SEARCH_SCORE({alias}) AS s FROM {collection} {alias} WHERE SEARCH({alias}.{collection},'red')");
        var expected = oracle.Evaluate("red", collection).Single();
        var row = rows.ShouldHaveSingleItem();
        row.GetString(0).ShouldBe(expected.Key);
        ((double)(decimal)row.GetValue(1)!).ShouldBe(expected.Value, DocumentSearchOracle.Tolerance);
    }
}
