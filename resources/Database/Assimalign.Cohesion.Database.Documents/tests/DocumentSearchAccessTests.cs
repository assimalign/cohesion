using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Documents.Tests.TestObjects;
using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Documents.Tests;

/// <summary>
/// A full-text search beside another condition reads the documents that both name. A search that a row can do
/// without does not keep the statement from an index.
/// </summary>
public sealed class DocumentSearchAccessTests
{
    private const string query = "SELECT RAW META(d).id FROM items d WHERE ";
    private const int count = 400;

    [Theory(DisplayName = "Cohesion Test [Documents] - Search access: a search that a row can do without leaves the choice to the other conditions")]
    [InlineData("d.a = 5 AND (SEARCH(d.w, 'even') OR d.b = 1)", "search beside by_a: =5", 10)]
    [InlineData("d.a = 5 AND NOT SEARCH(d.w, 'even')", "search beside by_a: =5", 10)]
    [InlineData("d.a IN (5, 7) AND (SEARCH(d.w, 'rare') OR d.b = 1)", "search beside by_a: IN(5,7)", 20)]
    [InlineData("d.a >= 5 AND d.a < 7 AND (SEARCH(d.w, 'rare') OR SEARCH(d.w, 'even'))", "search beside by_a: >=5 <7", 20)]
    [InlineData("d.ten = 3 AND d.eight = 3 AND NOT SEARCH(d.w, 'rare')", "search beside by_ten: =3 + by_eight: =3", 10)]
    [InlineData("META(d).id IN ('0003', '0004') AND (SEARCH(d.w, 'even') OR d.b = 7)", "search beside ids 0003,0004", 2)]
    [InlineData("META(d).id < '0030' AND NOT SEARCH(d.w, 'even')", "search beside scan in <'0030'", 30)]
    [InlineData("META(d).id < '0052' AND d.a = 5 AND NOT SEARCH(d.w, 'even')", "search beside by_a: =5 in <'0052'", 2)]
    [InlineData("SEARCH(d.w, 'rare') OR d.a = 5", "search beside scan", count)]
    [InlineData("NOT SEARCH(d.w, 'even')", "search beside scan", count)]
    public async Task Execute_OptionalSearch_ShouldReadThroughTheOtherConditionAsync(string predicate, string access, long documentsRead)
    {
        await CheckAsync(predicate, access, documentsRead);
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - Search access: beside a search that every row has to pass only the hits of the other conditions are read")]
    [InlineData("SEARCH(d.w, 'even') AND d.a = 5", "search beside by_a: =5", 5)]
    [InlineData("SEARCH(d.w, 'even') AND d.a IN (5, 7)", "search beside by_a: IN(5,7)", 10)]
    [InlineData("SEARCH(d.w, 'even') AND META(d).id = '0004'", "search beside ids 0004", 1)]
    [InlineData("SEARCH(d.w, 'even') AND META(d).id = '9999'", "search beside ids 9999", 0)]
    [InlineData("SEARCH(d.w, 'even') AND META(d).id IN ('0004', '0005', '0006')", "search beside ids 0004,0005,0006", 2)]
    [InlineData("SEARCH(d.w, 'even') AND META(d).id < '0056' AND d.a = 5", "search beside by_a: =5 in <'0056'", 3)]
    [InlineData("SEARCH(d.w, 'even') AND d.ten = 4 AND d.eight = 4", "search beside by_ten: =4 + by_eight: =4", 10)]
    [InlineData("SEARCH(d.w, 'rare') AND d.ten = 0", "search beside by_ten: =0", 4)]
    [InlineData("SEARCH(d.w, 'rare') AND d.b = 7", "search beside scan", 4)]
    [InlineData("SEARCH(d.w, 'rare') AND SEARCH(d.w, 'even') AND d.ten = 0", "search beside by_ten: =0", 4)]
    [InlineData("SEARCH(d.w, 'even') AND META(d).id < '0030'", "search beside scan in <'0030'", 15)]
    [InlineData("SEARCH(d.w, 'missing') AND d.a = 5", "search beside by_a: =5", 0)]
    public async Task Execute_RequiredSearch_ShouldReadTheCommonHitsAsync(string predicate, string access, long documentsRead)
    {
        await CheckAsync(predicate, access, documentsRead);
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - Search access: a short page beside a search that a row can do without stops early")]
    [InlineData("LIMIT 5", "search beside scan", 10)]
    [InlineData("LIMIT 600", "search beside by_n: >=0", 1_200)]
    [InlineData("ORDER BY d.n DESC LIMIT 5", "search beside by_n: >=0", 1_200)]
    public async Task Execute_ShortPageOfABroadRange_ShouldStopEarlyAsync(string rest, string access, long documentsRead)
    {
        // Arrange: the range holds all documents, and every second one has the word.
        await using var fixture = await DocumentAccessFixture.CreateAsync();
        await fixture.FillAsync(1_200, i => $"{{\"n\":{i},\"w\":\"{(i % 2 == 0 ? "even" : "odd")}\"}}");
        await fixture.ExecuteAsync("CREATE INDEX by_n ON items (n)");
        await fixture.ExecuteAsync("CREATE INDEX by_w ON items (w) USING FTS");

        // Act
        var rows = await fixture.RowsAsync($"{query}d.n >= 0 AND NOT SEARCH(d.w, 'even') {rest}");
        long read = fixture.Session.LastQueryDocumentsRead;

        // Assert
        rows.ShouldBe(await fixture.RowsAsync($"{query}(d.n >= 0 OR FALSE) AND NOT SEARCH(d.w, 'even') {rest}"));
        read.ShouldBe(documentsRead);
        (await fixture.AccessAsync($"{query}d.n >= 0 AND NOT SEARCH(d.w, 'even') {rest}")).ShouldBe(access);
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - Search access: scores and their order are the same when an index supplies the documents")]
    public async Task Execute_ScoresBesideAnIndex_ShouldMatchTheSearchAsync()
    {
        // Arrange
        await using var fixture = await CreateAsync();
        const string select = "SELECT META(d).id AS id, SEARCH_SCORE(d) AS score FROM items d WHERE ";
        const string order = " ORDER BY SEARCH_SCORE(d) DESC, META(d).id";
        var complete = await fixture.RowsAsync(select + "SEARCH(d.w, 'word')" + order);
        fixture.Session.LastQueryDocumentsRead.ShouldBe(count);

        // Act
        var required = await fixture.RowsAsync(select + "SEARCH(d.w, 'word') AND d.a = 5" + order);
        long requiredRead = fixture.Session.LastQueryDocumentsRead;
        var optional = await fixture.RowsAsync(select + "(SEARCH(d.w, 'word') OR d.b = 1) AND d.a = 5" + order + " LIMIT 3");
        long optionalRead = fixture.Session.LastQueryDocumentsRead;

        // Assert: documents 50 to 59 have a = 5.
        var expected = complete.Where(row => string.CompareOrdinal(row, "0050") >= 0 && string.CompareOrdinal(row, "0060") < 0).ToList();
        expected.Select(row => row[5..]).Distinct().Count().ShouldBe(2);
        required.ShouldBe(expected);
        requiredRead.ShouldBe(10);
        optional.ShouldBe(expected.Take(3));
        optionalRead.ShouldBe(10);
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - Search access: UPDATE, DELETE and a JOIN read through the index of the other condition")]
    public async Task Execute_OtherStatements_ShouldReadThroughTheIndexAsync()
    {
        // Arrange
        await using var fixture = await CreateAsync();

        // Act
        long updated = await fixture.ExecuteAsync("UPDATE items AS d SET b = 9 WHERE d.a = 5 AND NOT SEARCH(d.w, 'even')");
        long updateRead = fixture.Session.LastQueryDocumentsRead;
        long deleted = await fixture.ExecuteAsync("DELETE FROM items AS d WHERE d.a = 5 AND SEARCH(d.w, 'even')");
        long deleteRead = fixture.Session.LastQueryDocumentsRead;
        var joined = await fixture.RowsAsync("SELECT META(d).id AS i, META(e).id AS j FROM items d JOIN items e ON META(e).id = d.next " +
            "WHERE d.a = 5 AND SEARCH(e.w, 'even')");
        long joinRead = fixture.Session.LastQueryDocumentsRead;

        // Assert
        updated.ShouldBe(5);
        updateRead.ShouldBe(10);
        deleted.ShouldBe(5);
        deleteRead.ShouldBe(5);
        joined.ShouldBe(["0059 0060"]);
        joinRead.ShouldBe(6);
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - Search access: a transaction finds its own changes through the search and through the index")]
    public async Task Execute_SearchInATransaction_ShouldSeeItsSnapshotAsync()
    {
        // Arrange
        await using var fixture = await CreateAsync();
        await using var other = await fixture.Database.CreateSessionAsync(CancellationToken.None);
        const string optional = query + "d.a = 5 AND (SEARCH(d.w, 'rare') OR d.b = 7)";
        const string required = query + "d.a = 5 AND SEARCH(d.w, 'even')";
        await using var transaction = await fixture.Session.BeginTransactionAsync(IsolationLevel.Snapshot, CancellationToken.None);
        await fixture.PutAsync("0051", "{\"a\":5,\"b\":0,\"w\":\"rare even\"}");
        await fixture.PutAsync("0052", "{\"a\":6,\"b\":7,\"w\":\"rare even\"}");
        await fixture.Items.DeleteAsync(fixture.Session, "0050", cancellationToken: CancellationToken.None);

        // Act
        var own = (await fixture.RowsAsync(optional), await fixture.RowsAsync(required));
        var others = (await fixture.RowsAsync(optional, session: other), await fixture.RowsAsync(required, session: other));

        // Assert
        own.Item1.ShouldBe(["0051"]);
        own.Item2.ShouldBe(["0051", "0054", "0056", "0058"]);
        others.Item1.ShouldBeEmpty();
        others.Item2.ShouldBe(["0050", "0052", "0054", "0056", "0058"]);
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - Search access: EXPLAIN shows the search and the access beside it")]
    public async Task Explain_SearchBesideAnIndex_ShouldShowBothAsync()
    {
        // Arrange
        await using var fixture = await CreateAsync();

        // Act
        var optional = await fixture.ExplainAsync(query + "d.a = 5 AND NOT SEARCH(d.w, 'even')");
        var required = await fixture.ExplainAsync(query + "d.a = 5 AND SEARCH(d.w, 'even')");
        var alone = await fixture.ExplainAsync(query + "SEARCH(d.w, 'even')");
        var range = await fixture.ExplainAsync(query + "META(d).id < '0010' AND NOT SEARCH(d.w, 'even')");

        // Assert
        Access(optional).ShouldBe(["FullTextSearch by_w", "IndexSeek by_a"]);
        Access(required).ShouldBe(["FullTextSearch by_w", "IndexSeek by_a"]);
        required.Single(node => node.Operator == "IndexSeek").EstimatedRows.ShouldBe(10);
        Detail(required).ShouldEndWith("; narrowed_by=index_with_fewer_entries");
        Detail(await fixture.ExplainAsync(query + "META(d).id IN ('0001', '0002') AND SEARCH(d.w, 'even')")).ShouldEndWith("; narrowed_by=ids");
        Access(alone).ShouldBe(["FullTextSearch by_w"]);
        Access(range).ShouldBe(["FullTextSearch by_w", "KeyRangeScan "]);
        Access(await fixture.ExplainAsync(query + "META(d).id < '0010' AND SEARCH(d.w, 'even')")).ShouldBe(["FullTextSearch by_w"]);
        foreach (var plan in new[] { optional, alone, range }) { Detail(plan).ShouldNotContain("narrowed_by"); }

        static string Detail(IEnumerable<DatabasePlanNode> plan)
            => plan.Single(node => node.Operator == "FullTextSearch").Detail.ShouldNotBeNull();
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - Search access: a condition that fails on a document without the words is not asked there")]
    [InlineData("d.a = 5 AND 10 / d.zero > 1 AND SEARCH(d.w, 'even')", 5)]
    [InlineData("10 / d.zero > 1 AND META(d).id IN ('0050', '0051', '0052') AND SEARCH(d.w, 'even')", 2)]
    [InlineData("d.w LIKE d.pattern AND d.a IN (5, 6) AND SEARCH(d.w, 'even')", 10)]
    public async Task Execute_FailingConditionBesideASearch_ShouldReadOnlyTheHitsAsync(string predicate, int rows)
    {
        // Arrange: document 51 is odd, a number over its zero is an error and its pattern ends too soon.
        await using var fixture = await CreateAsync();
        await fixture.ExecuteAsync("UPDATE items AS d SET zero = 1, pattern = '%'");
        await fixture.ExecuteAsync("UPDATE items AS d SET zero = 0, pattern = 'x\\' WHERE META(d).id = '0051'");

        // Act
        var found = await fixture.RowsAsync(query + predicate);

        // Assert
        found.Count.ShouldBe(rows);
        fixture.Session.LastQueryDocumentsRead.ShouldBe(rows);
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - Search access: an index with more entries than expected gives way to the hits")]
    public async Task Execute_LongerListThanExpected_ShouldReadTheHitsAsync()
    {
        // Arrange: the probe looks at some values of a long list, and not at the one that every document has.
        await using var fixture = await DocumentAccessFixture.CreateAsync();
        await fixture.FillAsync(2_000, i => $"{{\"a\":{(i < 1_990 ? 1 : 51)},\"w\":\"{(i % 400 == 0 ? "rare" : "word")}\"}}");
        await fixture.ExecuteAsync("CREATE INDEX by_a ON items (a)");
        await fixture.ExecuteAsync("CREATE INDEX by_w ON items (w) USING FTS");
        string values = string.Join(',', Enumerable.Range(0, 100));

        // Act
        var rows = await fixture.RowsAsync($"{query}SEARCH(d.w, 'rare') AND d.a IN ({values})");

        // Assert
        rows.ShouldBe(["0000", "0400", "0800", "1200", "1600"]);
        fixture.Session.LastQueryDocumentsRead.ShouldBe(5);
        var plan = await fixture.ExplainAsync($"{query}SEARCH(d.w, 'rare') AND d.a IN ({values})");
        var seek = plan.Single(node => node.Operator == "IndexSeek");
        seek.Detail.ShouldNotBeNull().ShouldContain("estimate_kind=sampled");
        seek.EstimatedRows.ShouldNotBeNull().ShouldBeLessThan(5);
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - Search access: an index list without room in the statement gives way to the hits")]
    public async Task Execute_ListWithoutRoom_ShouldReadTheHitsAsync()
    {
        // Arrange: the smallest memory with which the search alone works.
        const string statement = "SELECT RAW COUNT(*) FROM items d WHERE SEARCH(d.w, 'even') AND d.a = 1";
        int budget = 200_000;
        while (await ReadAsync(isIndexed: false) is null) { budget += 20_000; }

        // Act
        long? read = await ReadAsync(isIndexed: true);
        budget *= 4;
        long? readWithRoom = await ReadAsync(isIndexed: true);

        // Assert
        read.ShouldBe(500);
        readWithRoom.ShouldBe(72);

        async Task<long?> ReadAsync(bool isIndexed)
        {
            await using var fixture = await DocumentAccessFixture.CreateAsync(new() { StatementMemoryBudget = budget });
            await fixture.ExecuteAsync("CREATE INDEX by_w ON items (w) USING FTS");
            if (isIndexed) { await fixture.ExecuteAsync("CREATE INDEX by_a ON items (a)"); }
            await fixture.FillAsync(3_000, i => $"{{\"a\":{(i % 7 == 0 ? 1 : 2)},\"w\":\"{(i % 6 == 0 ? "even" : "odd")}\"}}");
            try
            {
                (await fixture.RowsAsync(statement)).ShouldBe(["72"]);
                return fixture.Session.LastQueryDocumentsRead;
            }
            catch (DatabaseException error) when (error.Diagnostics[0].Code == "CD05018") { return null; }
        }
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - Search access: a spatial index without room for its workspace gives way to the collection")]
    [InlineData("PLANAR_WITHIN_CIRCLE(d.p, [15, 20], 8)")]
    [InlineData("GEO_WITHIN_DISTANCE(d.g, {'type': 'Point', 'coordinates': [15, 20]}, 800000)")]
    public async Task Execute_SpatialConditionWithoutRoom_ShouldReadTheCollectionAsync(string predicate)
    {
        var results = new List<List<string>>();
        var reads = new List<long>();
        foreach (int budget in new[] { 200_000, 1_000_000 })
        {
            // Arrange
            await using var fixture = await DocumentAccessFixture.CreateAsync(new() { StatementMemoryBudget = budget });
            await fixture.ExecuteAsync("CREATE INDEX by_p ON items (p) USING PLANAR");
            await fixture.ExecuteAsync("CREATE INDEX by_g ON items (g) USING GEO");
            await fixture.ExecuteAsync("CREATE INDEX by_w ON items (w) USING FTS");
            await fixture.FillAsync(300, i => $"{{\"n\":{i},\"p\":[{i % 20 * 5},{i / 20 * 5}],\"g\":{{\"type\":\"Point\",\"coordinates\":[{i % 20 * 5},{i / 20 * 5}]}}," +
                $"\"w\":\"{(i >= 280 ? "" : i % 2 == 0 ? "most half" : "most")}\"}}");

            // Act: the hits of the searches leave less than 64 KiB of the smaller budget.
            results.Add(await fixture.RowsAsync($"{query}(d.n = 0 OR SEARCH(d.w, 'most') OR SEARCH(d.w, 'half')) AND {predicate}"));
            reads.Add(fixture.Session.LastQueryDocumentsRead);
        }

        // Assert
        results[0].ShouldNotBeEmpty();
        results[0].ShouldBe(results[1]);
        reads[0].ShouldBe(300);
        reads[1].ShouldBeLessThan(100);
    }

    private static List<string> Access(IEnumerable<DatabasePlanNode> plan)
        => plan.Where(node => node.Operator is "FullTextSearch" or "IndexSeek" or "KeyRangeScan" or "CollectionScan")
            .Select(node => node.Operator + " " + node.Index).ToList();

    private static async Task CheckAsync(string predicate, string access, long documentsRead)
    {
        // Arrange: below an OR no index can help.
        await using var fixture = await CreateAsync();
        var expected = await fixture.RowsAsync($"{query}({predicate}) OR FALSE");
        fixture.Session.LastQueryDocumentsRead.ShouldBe(count);

        // Act
        var rows = await fixture.RowsAsync(query + predicate);

        // Assert
        rows.ShouldBe(expected);
        fixture.Session.LastQueryDocumentsRead.ShouldBe(documentsRead);
        (await fixture.AccessAsync(query + predicate)).ShouldBe(access);
    }

    // Four documents hold the word rare and every second one the word even.
    private static async Task<DocumentAccessFixture> CreateAsync()
    {
        var fixture = await DocumentAccessFixture.CreateAsync();
        await fixture.FillAsync(count, i => $"{{\"a\":{i / 10},\"b\":{i % 3},\"ten\":{i % 10},\"eight\":{i % 8},\"next\":\"{i + 1:D4}\"," +
            $"\"w\":\"word{(i % 2 == 0 ? " even" : " word odd")}{(i % 100 == 0 ? " rare" : "")}\"}}");
        await fixture.ExecuteAsync("CREATE INDEX by_a ON items (a)");
        await fixture.ExecuteAsync("CREATE INDEX by_ten ON items (ten)");
        await fixture.ExecuteAsync("CREATE INDEX by_eight ON items (eight)");
        await fixture.ExecuteAsync("CREATE INDEX by_w ON items (w) USING FTS");
        return fixture;
    }
}
