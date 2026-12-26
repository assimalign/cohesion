using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Documents.Tests.TestObjects;

namespace Assimalign.Cohesion.Database.Documents.Tests;

/// <summary>
/// The page of the nearest documents comes from its index wherever the select stands. The same statements
/// run before the indexes exist, and give the same rows.
/// </summary>
public sealed class DocumentNestedPageTests
{
    private const int count = 600;
    private const string vector = "ANN_DISTANCE(d.v, [3, 4], 'L2')";
    private const string planar = "PLANAR_DISTANCE(d.p, [3, 4])";
    private const string geo = "GEO_DISTANCE(d.g, {'type':'Point','coordinates':[3, 4]})";

    [Theory(DisplayName = "Cohesion Test [Documents] - Nested pages: a select inside a statement reads the nearest documents from the index")]
    [InlineData("SELECT x.i AS i FROM (SELECT META(d).id AS i FROM items d ORDER BY {0} LIMIT 5) AS x ORDER BY x.i DESC")]
    [InlineData("SELECT RAW (SELECT RAW META(d).id FROM items d ORDER BY {0} LIMIT 3 OFFSET 1) FROM owners o")]
    [InlineData("SELECT o.n, (SELECT RAW META(d).id FROM items d WHERE d.tens != o.n ORDER BY {0} LIMIT 3) AS near FROM owners o")]
    [InlineData("SELECT RAW META(d).id FROM items d WHERE d.tens NOT IN (SELECT RAW o.n FROM owners o) ORDER BY {0} LIMIT 4")]
    [InlineData("SELECT META(d).id, (SELECT RAW o.n FROM owners o WHERE o.n <= d.tens) AS o FROM items d ORDER BY {0} LIMIT 4 OFFSET 2")]
    [InlineData("SELECT RAW o.n FROM owners o WHERE '0103' IN (SELECT RAW META(d).id FROM items d ORDER BY {0} LIMIT 5)")]
    [InlineData("SELECT RAW META(e).id FROM items e WHERE META(e).id IN (SELECT RAW META(d).id FROM items d ORDER BY {0} LIMIT 5)")]
    [InlineData("SELECT RAW x.i FROM (SELECT META(d).id AS i FROM items d ORDER BY {0} LIMIT 2) AS x UNION SELECT RAW x.i FROM (SELECT META(d).id AS i FROM items d ORDER BY {0} LIMIT 2 OFFSET 2) AS x")]
    [InlineData("SELECT META(d).id, ROW_NUMBER() OVER (ORDER BY META(d).id) AS r FROM items d WHERE META(d).id IN (SELECT RAW META(d).id FROM items d ORDER BY {0} LIMIT 3)")]
    public async Task Execute_NestedPage_ShouldComeFromTheIndexAsync(string statement)
    {
        await using var fixture = await CreateAsync();
        foreach (string distance in new[] { vector, planar, geo })
        {
            string query = statement.Replace("{0}", distance);
            await DropIndexesAsync(fixture);
            var expected = await fixture.RowsAsync(query);
            fixture.Session.LastQueryDocumentsRead.ShouldBeGreaterThanOrEqualTo(count);
            await CreateIndexesAsync(fixture);

            var rows = await fixture.RowsAsync(query);

            rows.ShouldBe(expected, customMessage: query);
            rows.ShouldNotBeEmpty();
            // One search for each owner. A cell of the geography holds many documents here.
            fixture.Session.LastQueryDocumentsRead.ShouldBeLessThan(count * 2 / 3, customMessage: query);
        }
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - Nested pages: a write takes its documents from the page")]
    [InlineData("INSERT INTO owners (KEY k, VALUE v) SELECT META(d).id AS k, d.n AS v FROM items d ORDER BY {0} LIMIT 5")]
    [InlineData("UPSERT INTO owners (KEY k, VALUE v) SELECT META(d).id AS k, d AS v FROM items d ORDER BY {0} LIMIT 5")]
    [InlineData("MERGE INTO owners AS o USING (SELECT META(d).id AS k, d.n FROM items d ORDER BY {0} LIMIT 5) AS s ON META(o).id = s.k WHEN NOT MATCHED THEN INSERT (KEY s.k, VALUE {'n':s.n})")]
    [InlineData("DELETE FROM owners AS o WHERE o.n IN (SELECT RAW d.odd FROM items d ORDER BY {0} LIMIT 1)")]
    public async Task Execute_WriteFromPage_ShouldWriteTheSameAsync(string statement)
    {
        await using var fixture = await CreateAsync();
        foreach (string distance in new[] { vector, planar, geo })
        {
            var results = new List<List<string>>();
            foreach (bool indexed in new[] { false, true })
            {
                await DropIndexesAsync(fixture);
                if (indexed) { await CreateIndexesAsync(fixture); }
                await using var transaction = await fixture.Session.BeginTransactionAsync(cancellationToken: CancellationToken.None);
                (await fixture.ExecuteAsync(statement.Replace("{0}", distance))).ShouldBeGreaterThan(0);
                (fixture.Session.LastQueryDocumentsRead < count / 2).ShouldBe(indexed, customMessage: distance);
                results.Add(await fixture.RowsAsync("SELECT META(o).id AS i, o AS o FROM owners o"));
                await transaction.RollbackAsync(CancellationToken.None);
            }

            results[1].ShouldBe(results[0]);
        }
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - Nested pages: a condition on a place uses its index inside a statement")]
    [InlineData("PLANAR_WITHIN_CIRCLE(d.p, [3, 4], 2)")]
    [InlineData("PLANAR_WITHIN_CIRCLE(d.p, [3, 4], 2) AND d.tens != o.n")]
    [InlineData("GEO_WITHIN_DISTANCE(d.g, {'type':'Point','coordinates':[3, 4]}, 250000)")]
    public async Task Execute_NestedPlace_ShouldUseItsIndexAsync(string predicate)
    {
        await using var fixture = await CreateAsync();
        string query = $"SELECT o.n, (SELECT RAW META(d).id FROM items d WHERE {predicate}) AS near FROM owners o";
        var expected = await fixture.RowsAsync(query);
        await CreateIndexesAsync(fixture);

        var rows = await fixture.RowsAsync(query);

        rows.ShouldBe(expected);
        expected[0].ShouldContain("0103");
        fixture.Session.LastQueryDocumentsRead.ShouldBeLessThan(count / 2);
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - Nested pages: a field of the outer document is no field of the collection")]
    [InlineData("SELECT RAW (SELECT RAW META(d).id FROM items d ORDER BY PLANAR_DISTANCE(o.p, [0, 0]) LIMIT 4) FROM owners o WHERE o.n = 1", "[\"0000\",\"0001\",\"0002\",\"0003\"]")]
    [InlineData("SELECT RAW (SELECT RAW COUNT(*) FROM items d WHERE PLANAR_WITHIN_CIRCLE(o.p, [0, 0], 1)) FROM owners o WHERE o.n = 1", "[600]")]
    [InlineData("SELECT RAW (SELECT RAW META(d).id FROM items d ORDER BY PLANAR_DISTANCE(d.o.p, [3, 4]) LIMIT 2) FROM owners o WHERE o.n = 1", "[\"0103\",\"0078\"]")]
    public async Task Execute_OuterField_ShouldNotUseTheIndexAsync(string query, string expected)
    {
        await using var fixture = await CreateAsync();
        await fixture.ExecuteAsync("CREATE INDEX by_outer ON items (o.p) USING PLANAR");

        (await fixture.RowsAsync(query)).ShouldBe([expected]);
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - Nested pages: a page whose rows are no documents needs all of them")]
    [InlineData("SELECT DISTINCT {0} AS x FROM items d ORDER BY {0} LIMIT 5")]
    [InlineData("SELECT {0} AS x, COUNT(*) AS c FROM items d GROUP BY {0} ORDER BY {0} LIMIT 3")]
    [InlineData("SELECT META(d).id AS i, COUNT(*) OVER () AS c FROM items d ORDER BY {0} LIMIT 3")]
    [InlineData("SELECT META(d).id AS i, u FROM items d UNNEST [1, 2] AS u ORDER BY {0} LIMIT 5")]
    public async Task Execute_RowsThatAreNoDocuments_ShouldReadTheCollectionAsync(string statement)
    {
        await using var fixture = await CreateAsync();
        foreach (string distance in new[] { vector, planar, geo })
        {
            string page = statement.Replace("{0}", distance);
            await DropIndexesAsync(fixture);
            var expected = await fixture.RowsAsync(page);
            await CreateIndexesAsync(fixture);
            foreach (string query in new[] { page, $"SELECT RAW x FROM ({page}) AS x" })
            {
                (await fixture.RowsAsync(query)).Count.ShouldBe(expected.Count, customMessage: query);
                fixture.Session.LastQueryDocumentsRead.ShouldBe(count, customMessage: query);
            }

            (await fixture.RowsAsync(page)).ShouldBe(expected, customMessage: page);
        }
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - Nested pages: a few known documents are read and sorted instead")]
    [InlineData("d.tens = 7", "10", "few_documents", 10)]
    [InlineData("META(d).id IN ('0007', '0300', '0599')", "2", "few_documents", 3)]
    [InlineData("META(d).id < '0030'", "2", "few_documents", 30)]
    [InlineData("META(d).id < '0030'", "1 OFFSET 1", "few_documents", 30)]
    [InlineData("META(d).id < '0030'", "1", null, 60)]
    [InlineData("d.odd = 1", "5", null, 150)]
    [InlineData("META(d).id < '0300'", "5", null, 150)]
    public async Task Execute_FewDocuments_ShouldReadThemAsync(string predicate, string limit, string? reason, int documentsRead)
    {
        await using var fixture = await CreateAsync();
        foreach (string distance in new[] { vector, planar, geo })
        {
            string page = $"SELECT RAW META(d).id FROM items d WHERE {predicate} ORDER BY {distance} LIMIT {limit}";
            await DropIndexesAsync(fixture);
            var expected = await fixture.RowsAsync(page);
            await CreateIndexesAsync(fixture);
            foreach (string query in new[] { page, $"SELECT RAW x FROM ({page}) AS x" })
            {
                (await fixture.RowsAsync(query)).ShouldBe(expected, customMessage: query);
                fixture.Session.LastQueryDocumentsRead.ShouldBeLessThanOrEqualTo(documentsRead, customMessage: query);
                var nodes = await fixture.ExplainAsync(query);
                string shown = string.Join('\n', nodes.Select(node => $"{node.Operator} {node.Index} {node.Detail}"));
                shown.Contains("reason=few_documents", StringComparison.Ordinal).ShouldBe(reason is not null, customMessage: shown);
                nodes.Any(node => node.Operator is "HnswScan" or "PlanarNearest" or "GeoNearest").ShouldBe(reason is null, customMessage: shown);
            }
        }
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - Nested pages: a page that the graph does not fill reads the documents of the condition")]
    public async Task Execute_ShortPage_ShouldReadThroughTheConditionAsync()
    {
        await using var fixture = await CreateAsync();
        await CreateIndexesAsync(fixture);
        const string page = "SELECT RAW META(d).id FROM items d WHERE d.odd = 1 AND d.n > 596 ORDER BY " + vector + " LIMIT 5";
        foreach (string query in new[] { page, $"SELECT RAW x FROM ({page}) AS x" })
        {
            (await fixture.RowsAsync(query)).ShouldBe(["0597", "0599"]);

            // The graph offers every document, and the index on odd supplies half of them.
            fixture.Session.LastQueryDocumentsRead.ShouldBeInRange(count / 2, count + count / 2);
        }
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - Nested pages: lists of a subquery decide about the page when they are known")]
    public async Task Execute_ListOfASubquery_ShouldChooseWhenItIsReadAsync()
    {
        await using var fixture = await CreateAsync();
        await CreateIndexesAsync(fixture);
        const string few = "SELECT RAW META(d).id FROM items d WHERE d.tens IN (SELECT RAW o.n FROM owners o) ORDER BY {0} LIMIT 3";
        const string many = "SELECT RAW META(d).id FROM items d WHERE d.odd IN (SELECT RAW o.n FROM owners o) ORDER BY {0} LIMIT 3";
        foreach (string distance in new[] { vector, planar, geo })
        {
            (await fixture.RowsAsync(few.Replace("{0}", distance))).Count.ShouldBe(3);
            fixture.Session.LastQueryDocumentsRead.ShouldBe(30 + 3);

            var rows = await fixture.RowsAsync(many.Replace("{0}", distance));
            rows.ShouldAllBe(id => int.Parse(id, CultureInfo.InvariantCulture) % 2 == 1);
            fixture.Session.LastQueryDocumentsRead.ShouldBeLessThan(150);
        }
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - Nested pages: a search that has no room gives way to the plain read")]
    public async Task Execute_SmallMemory_ShouldReadWithoutTheGraphAsync()
    {
        // The visits of the graph need more than a megabyte.
        await using var fixture = await CreateAsync(new() { StatementMemoryBudget = 512 * 1024 });
        const string page = "SELECT RAW META(d).id FROM items d ORDER BY " + vector + " LIMIT 5";
        var expected = await fixture.RowsAsync(page);
        await CreateIndexesAsync(fixture);
        foreach (string query in new[] { page, $"SELECT RAW x FROM ({page}) AS x" })
        {
            (await fixture.RowsAsync(query)).ShouldBe(expected);
            fixture.Session.LastQueryDocumentsRead.ShouldBe(count);
        }
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - Nested pages: the work of a search in vain does not count")]
    public async Task Execute_SmallWork_ShouldNotCountTheSearchAsync()
    {
        const string query = "SELECT RAW x FROM (SELECT RAW META(d).id FROM items d WHERE d.n > 596 ORDER BY " + vector + " LIMIT 5) AS x";
        int budget = 1024;
        while (!await WorksAsync(budget, indexed: false)) { budget += 256; }

        (await WorksAsync(budget, indexed: true)).ShouldBeTrue();

        async Task<bool> WorksAsync(int budget, bool indexed)
        {
            await using var fixture = await CreateAsync(new() { StatementWorkBudget = budget });
            if (indexed) { await CreateIndexesAsync(fixture); }
            try { return (await fixture.RowsAsync(query)).Count == 3; }
            catch (DatabaseException error) when (error.Diagnostics[0].Code == "CD05020") { return false; }
        }
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - Nested pages: the window rows of a search in vain do not count")]
    public async Task Execute_WindowInTheCondition_ShouldNotCountTheSearchAsync()
    {
        // Arrange: the frames of 52 rows restart 2,704 times for each document. The 300 odd documents stay below
        // the limit of a million, and the search tests about 150 of them before it ends.
        var builder = DocumentDatabaseEngine.CreateBuilder("windows");
        builder.Functions.Add(DocumentAggregateFunction.Create<long, long, long>("count_frame", () => 0L, (n, _) => n + 1, n => n));
        await using var fixture = await FillAsync(await DocumentAccessFixture.OpenAsync(builder.Build()));
        using var input = JsonDocument.Parse("[" + string.Join(",", Enumerable.Range(1_000, 52)) + "]");
        var parameters = new Dictionary<string, object?> { ["rows"] = input.RootElement };
        const string counts = "d.n - 545 IN (SELECT RAW count_frame(x) OVER (ORDER BY x ROWS BETWEEN 99 PRECEDING AND 99 FOLLOWING) FROM @rows AS x WHERE x != d.n)";
        string query = $"SELECT RAW META(d).id FROM items d WHERE d.odd = 1 AND ({counts}) ORDER BY {planar} LIMIT 5";
        var expected = await fixture.RowsAsync(query, parameters);
        await fixture.ExecuteAsync("CREATE INDEX by_p ON items (p) USING PLANAR");
        await fixture.ExecuteAsync("CREATE INDEX by_odd ON items (odd)");

        var rows = await fixture.RowsAsync(query, parameters);

        rows.ShouldBe(expected);
        rows.ShouldBe(["0597"]);
        fixture.Session.LastQueryDocumentsRead.ShouldBeGreaterThan(count - 10);
        (await Should.ThrowAsync<DatabaseException>(() => fixture.RowsAsync(query.Replace(counts, $"{counts} OR {counts.Replace("d.n", "d.n + 1")}"), parameters)))
            .Diagnostics[0].Code.ShouldBe("CD05024");
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - Nested pages: a condition that fails on a near document is no error where no other row needs it")]
    [InlineData("SELECT RAW META(d).id FROM items d WHERE 10 / (d.n - 103) < 100 AND d.odd = 0 ORDER BY {0} LIMIT 5")]
    [InlineData("SELECT RAW x FROM (SELECT RAW META(d).id FROM items d WHERE 10 / (d.n - 103) < 100 AND d.odd = 0 ORDER BY {0} LIMIT 5) AS x")]
    [InlineData("SELECT RAW (SELECT RAW META(d).id FROM items d WHERE 10 / (d.n - 103) < o.n + 100 AND d.odd = 0 ORDER BY {0} LIMIT 5) FROM owners o")]
    public async Task Execute_FailingCondition_ShouldReadWithoutTheDistanceAsync(string statement)
    {
        // Arrange: the index on odd leaves out document 103, which is an odd one and stands at the place.
        await using var fixture = await CreateAsync();
        foreach (string distance in new[] { vector, planar, geo })
        {
            string query = statement.Replace("{0}", distance);
            await DropIndexesAsync(fixture);
            await fixture.ExecuteAsync("CREATE INDEX by_odd ON items (odd)");
            var expected = await fixture.RowsAsync(query);
            await fixture.ExecuteAsync("DROP INDEX by_odd ON items");
            await CreateIndexesAsync(fixture);

            (await fixture.RowsAsync(query)).ShouldBe(expected, customMessage: query);
        }

        (await Should.ThrowAsync<DatabaseException>(() => fixture.RowsAsync(statement.Replace("{0}", planar).Replace("d.odd = 0", "TRUE"))))
            .Diagnostics[0].Code.ShouldBe("CD02006");
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - Nested pages: a search far from the matching documents ends where the plain read costs less")]
    [InlineData("SELECT RAW (SELECT RAW META(d).id FROM items d WHERE d.n >= 480 AND d.tens = o.n ORDER BY {0} LIMIT 5) FROM owners o", 3)]
    [InlineData("SELECT RAW META(d).id FROM items d WHERE d.n >= 480 AND d.n % 60 = 3 ORDER BY {0} LIMIT 5", 1)]
    public async Task Execute_SearchInVain_ShouldEndAsync(string statement, int runs)
    {
        // Arrange: the index names 120 documents, all of them far away, and two of these match.
        await using var fixture = await CreateAsync();
        foreach (string distance in new[] { vector, planar, geo })
        {
            string query = statement.Replace("{0}", distance);
            await DropIndexesAsync(fixture);
            var expected = await fixture.RowsAsync(query);
            await CreateIndexesAsync(fixture);
            await fixture.ExecuteAsync("DROP INDEX by_tens ON items");
            await fixture.ExecuteAsync("CREATE INDEX IF NOT EXISTS by_n ON items (n)");

            (await fixture.RowsAsync(query)).ShouldBe(expected, customMessage: query);

            // At most as many documents again as without the search.
            fixture.Session.LastQueryDocumentsRead.ShouldBeInRange(runs * 200, runs * 2 * 120 + 3, customMessage: query);
        }
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - Nested pages: a place without room for its search is read without its index")]
    [InlineData("SELECT RAW (SELECT RAW META(d).id FROM items d WHERE {1}) FROM owners o")]
    [InlineData("SELECT RAW x FROM (SELECT RAW META(d).id FROM items d WHERE {1} ORDER BY {0} LIMIT 5) AS x")]
    [InlineData("SELECT RAW x FROM (SELECT RAW META(d).id FROM items d WHERE {1} ORDER BY d.n LIMIT 5) AS x")]
    public async Task Execute_PlaceInSmallMemory_ShouldReadTheCollectionAsync(string statement)
    {
        await using var fixture = await CreateAsync(new() { StatementMemoryBudget = 64 * 1024 }, count / 2);
        string[] queries =
        [
            statement.Replace("{0}", planar).Replace("{1}", "PLANAR_WITHIN_CIRCLE(d.p, [3, 4], 2)"),
            statement.Replace("{0}", geo).Replace("{1}", "GEO_WITHIN_DISTANCE(d.g, {'type':'Point','coordinates':[3, 4]}, 250000)"),
        ];
        var expected = new List<List<string>>();
        foreach (string query in queries) { expected.Add(await fixture.RowsAsync(query)); }
        await fixture.ExecuteAsync("CREATE INDEX by_p ON items (p) USING PLANAR");
        await fixture.ExecuteAsync("CREATE INDEX by_g ON items (g) USING GEO");

        for (int i = 0; i < queries.Length; i++) { (await fixture.RowsAsync(queries[i])).ShouldBe(expected[i], customMessage: queries[i]); }
        expected[0].ShouldNotBeEmpty();
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - Nested pages: ids and an index that name a few documents go before the index of a place")]
    [InlineData("META(d).id = '0103' AND {0}", 1)]
    [InlineData("META(d).id IN ('0103', '0104') AND {0}", 2)]
    [InlineData("d.tens = 43 AND {0}", 10)]
    [InlineData("d.tens IN (SELECT RAW z.n FROM owners z WHERE z.n < 4) AND {0}", 20)]
    [InlineData("d.odd = 1 AND {0}", count)]
    [InlineData("d.tens IN (SELECT RAW z.odd FROM items z) AND d.odd IN (SELECT RAW z.odd FROM items z) AND {0}", 20)]
    [InlineData("d.odd IN (SELECT RAW z.odd FROM items z) AND {0}", count)]
    public async Task Execute_FewDocumentsAtAPlace_ShouldReadThemAsync(string predicate, long documentsRead)
    {
        await using var fixture = await CreateAsync();
        foreach (string place in new[] { "PLANAR_WITHIN_CIRCLE(d.p, [3, 4], 100)", "GEO_WITHIN_DISTANCE(d.g, {'type':'Point','coordinates':[3, 4]}, 20000000)" })
        {
            string query = "SELECT RAW META(d).id FROM items d WHERE " + predicate.Replace("{0}", place);
            await DropIndexesAsync(fixture);
            var expected = await fixture.RowsAsync(query);
            await CreateIndexesAsync(fixture);
            long lists = predicate.Contains("FROM owners", StringComparison.Ordinal) ? 3 :
                count * predicate.Split("FROM items").Skip(1).Count();

            (await fixture.RowsAsync(query)).ShouldBe(expected, customMessage: query);
            fixture.Session.LastQueryDocumentsRead.ShouldBe(documentsRead + lists, customMessage: query);
            (await fixture.RowsAsync($"SELECT o.n, (SELECT RAW d.n FROM items d WHERE {predicate.Replace("{0}", place)}) AS x FROM owners o")).Count.ShouldBe(3);
            fixture.Session.LastQueryDocumentsRead.ShouldBe(documentsRead + lists + 3, customMessage: query);

            var plan = await fixture.ExplainAsync(query);
            bool isFew = documentsRead < count && lists == 0;
            plan.Any(node => node.Detail?.Contains("reason=few_documents", StringComparison.Ordinal) == true).ShouldBe(isFew, customMessage: query);
        }
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - Nested pages: a full-text search that finds no room during a page is read again as a whole")]
    [InlineData("SEARCH(t.w, 'red') AND t.n < 100")]
    [InlineData("SEARCH(t.u, 'k7') AND SEARCH(t.w, 'red')")]
    [InlineData("(SEARCH(t.u, 'k7') OR SEARCH(t.w, 'red')) AND t.n < 100")]
    public async Task Execute_SearchInsideAPage_ShouldKeepAllOrNothingAsync(string predicate)
    {
        // Arrange: the hits of red and the visits of the graph do not fit together.
        await using var fixture = await CreateAsync(new() { StatementMemoryBudget = 2 * 1024 * 1024 });
        var texts = await fixture.Session.CreateCollectionAsync("texts", CancellationToken.None);
        await fixture.ExecuteAsync("CREATE INDEX by_w ON texts (w) USING FTS");
        await fixture.ExecuteAsync("CREATE INDEX by_u ON texts (u) USING FTS");
        await fixture.FillAsync(texts, 2_700, n => $"{{\"n\":{n},\"w\":\"red\",\"u\":\"k{n % 1_000}\"}}");
        string query = $"SELECT RAW META(d).id FROM items d WHERE d.n IN (SELECT RAW t.n FROM texts t WHERE {predicate}) ORDER BY {vector} LIMIT 5";
        var expected = await fixture.RowsAsync(query);
        await fixture.ExecuteAsync("CREATE VECTOR INDEX by_v ON items (v VECTOR) WITH {\"dimension\":2,\"similarity\":\"L2\"}");

        var rows = await fixture.RowsAsync(query);

        rows.ShouldBe(expected);
        rows.ShouldNotBeEmpty();
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - Nested pages: a page sees the writes of its transaction and nobody else's")]
    public async Task Execute_OpenTransaction_ShouldSeeItsSnapshotAsync()
    {
        await using var fixture = await CreateAsync();
        await CreateIndexesAsync(fixture);
        await using var other = await fixture.Database.CreateSessionAsync(CancellationToken.None);
        await using var transaction = await fixture.Session.BeginTransactionAsync(cancellationToken: CancellationToken.None);
        await fixture.PutAsync("near", Document(103));
        await fixture.ExecuteAsync("DELETE FROM items AS d WHERE META(d).id = '0103'");
        foreach (string distance in new[] { vector, planar, geo })
        {
            string query = $"SELECT RAW x FROM (SELECT RAW META(d).id FROM items d ORDER BY {distance} LIMIT 1) AS x";

            (await fixture.RowsAsync(query)).ShouldBe(["near"]);
            (await fixture.RowsAsync(query, session: other)).ShouldBe(["0103"]);
        }
        await transaction.RollbackAsync(CancellationToken.None);
    }

    // The document 103 stands at the place of the queries.
    private static string Document(int n)
        => $"{{\"n\":{n},\"tens\":{n % 60},\"odd\":{n % 2},\"v\":[{n % 25},{n / 25}],\"p\":[{n % 25},{n / 25}]," +
            $"\"g\":{{\"type\":\"Point\",\"coordinates\":[{n % 25},{n / 25}]}},\"o\":{{\"p\":[{n % 25},{n / 25}]}}}}";

    private static async Task<DocumentAccessFixture> CreateAsync(DocumentDatabaseEngineOptions? options = null, int documents = count)
    {
        return await FillAsync(await DocumentAccessFixture.CreateAsync(options), documents);
    }

    private static async Task<DocumentAccessFixture> FillAsync(DocumentAccessFixture fixture, int documents = count)
    {
        await fixture.FillAsync(documents, Document);
        var owners = await fixture.Session.CreateCollectionAsync("owners", CancellationToken.None);
        await fixture.FillAsync(owners, 3, n => $"{{\"n\":{n * 2 + 1},\"p\":[0,0]}}");
        return fixture;
    }

    private static async Task CreateIndexesAsync(DocumentAccessFixture fixture)
    {
        await fixture.ExecuteAsync("CREATE VECTOR INDEX by_v ON items (v VECTOR) WITH {\"dimension\":2,\"similarity\":\"L2\"}");
        await fixture.ExecuteAsync("CREATE INDEX by_p ON items (p) USING PLANAR");
        await fixture.ExecuteAsync("CREATE INDEX by_g ON items (g) USING GEO");
        await fixture.ExecuteAsync("CREATE INDEX by_tens ON items (tens)");
        await fixture.ExecuteAsync("CREATE INDEX by_odd ON items (odd)");
    }

    private static async Task DropIndexesAsync(DocumentAccessFixture fixture)
    {
        foreach (string name in new[] { "by_v", "by_p", "by_g", "by_tens", "by_odd", "by_n" })
        {
            await fixture.ExecuteAsync($"DROP INDEX IF EXISTS {name} ON items");
        }
    }
}
