using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;
using Xunit.Abstractions;

using Assimalign.Cohesion.Database.Execution;

using Assimalign.Cohesion.Database.Documents.Internal;
using Assimalign.Cohesion.Database.Documents.Tests.TestObjects;

namespace Assimalign.Cohesion.Database.Documents.Tests;

/// <summary>
/// A statement parses each document it reads once, and a read of one document parses nothing (#1528).
/// </summary>
public sealed class DocumentSingleParseTests
{
    private readonly ITestOutputHelper _output;

    public DocumentSingleParseTests(ITestOutputHelper output)
    {
        _output = output;
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - One parse: a statement parses each document it reads once")]
    [InlineData("SELECT d.n, d.tag FROM items d WHERE META(d).id = '0007'", 1)]
    [InlineData("SELECT d.n FROM items d WHERE d.n > 5 AND d.tag = 't1' AND d.n < 30", 40)]
    [InlineData("SELECT d.n, d.items FROM items d WHERE d.status = 2", 10)]
    [InlineData("SELECT * FROM items d WHERE d.status = 2", 10)]
    [InlineData("SELECT RAW d FROM items d", 40)]
    [InlineData("SELECT d.n FROM items d ORDER BY d.tag DESC, d.n LIMIT 3 OFFSET 2", 40)]
    [InlineData("SELECT d.n + 1 AS m, d.pad FROM items d ORDER BY d.tag, d.n LIMIT 3", 40)]
    [InlineData("SELECT d.n + 1 AS m FROM items d ORDER BY d.n", 40)]
    [InlineData("SELECT d.n FROM items d WHERE d.status > 0 ORDER BY d.status LIMIT 4", 4)]
    [InlineData("SELECT DISTINCT d.tag FROM items d", 40)]
    [InlineData("SELECT d.tag, COUNT(*) AS c, MAX(d.n) AS m FROM items d GROUP BY d.tag ORDER BY c, d.tag", 40)]
    [InlineData("SELECT d.n, ROW_NUMBER() OVER (PARTITION BY d.tag ORDER BY d.n) AS r FROM items d", 40)]
    [InlineData("SELECT d.n, i AS i FROM items d UNNEST d.items AS i WHERE i > 3 ORDER BY i DESC LIMIT 5", 40)]
    [InlineData("SELECT d.n, o.n AS m FROM items d JOIN items o ON META(o).id = d.next WHERE d.status = 2", 20)]
    [InlineData("SELECT d.n FROM items d WHERE d.n IN (SELECT RAW o.n FROM items o WHERE o.status = 1)", 50)]
    [InlineData("SELECT d.n FROM items d ORDER BY PLANAR_DISTANCE(d.at, [3,3]) LIMIT 40", 80)]
    [InlineData("SELECT d.n FROM items d WHERE SEARCH(d.text, 'even') ORDER BY SEARCH_SCORE(d) DESC", 20)]
    [InlineData("SELECT d.n FROM items d ORDER BY APPROX_VECTOR_DISTANCE(d.at, [3,3], 'EUCLIDEAN') LIMIT 40", 40)]
    [InlineData("UPDATE items d SET d.n = 0 WHERE d.status = 2", 10)]
    [InlineData("UPDATE items d SET d.n = 0 WHERE d.status = 2 RETURNING d.pad", 10, 20)]
    [InlineData("DELETE FROM items d WHERE d.status = 2", 10)]
    [InlineData("DELETE FROM items d WHERE d.status = 2 RETURNING *", 10)]
    [InlineData("DELETE FROM items d WHERE d.status = 2 RETURNING d.n, d.items", 10)]
    [InlineData("MERGE INTO items t USING ['0001','0002','0003'] AS s ON KEY s WHEN MATCHED THEN DELETE RETURNING t.n, t.pad", 3)]
    public async Task ExecuteAsync_ReadsDocuments_ShouldParseEachOnce(string statement, int reads, int? parses = null)
    {
        // Arrange
        await using var fixture = await CreateAsync();

        // Act: a statement that returns the documents it wrote parses what it wrote as well. A nearest search
        // in a spatial index reads the documents of its page again.
        var result = await fixture.Session.ExecuteAsync(statement, cancellationToken: CancellationToken.None);
        if (result is DatabaseResultSet rows) { await rows.DisposeAsync(); }

        // Assert
        _output.WriteLine($"{fixture.Session.LastQueryDocumentsRead} read, {fixture.Session.LastQueryDocumentsParsed} parsed: {statement}");
        fixture.Session.LastQueryDocumentsRead.ShouldBe(reads);
        fixture.Session.LastQueryDocumentsParsed.ShouldBe(parses ?? reads);
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - One parse: content that is not JSON under a right checksum is reported as damage")]
    [InlineData("SELECT d.n FROM items d", "{\"n\":")]
    [InlineData("SELECT * FROM items d WHERE META(d).id = 'raw'", "{\"n\":1} x")]
    [InlineData("SELECT d.n + 1 AS m FROM items d ORDER BY d.n LIMIT 1", "not json")]
    [InlineData("SELECT o.n AS m FROM ['raw'] AS k JOIN items o ON META(o).id = k", "{\"n\":")]
    [InlineData("SELECT d.n FROM items d WHERE META(d).id = 'raw'", "{\"n\":1e100}")]
    [InlineData("UPDATE items d SET d.n = 0 WHERE META(d).id = 'raw'", "{\"n\":")]
    [InlineData("DELETE FROM items d WHERE META(d).id = 'raw'", "{\"n\":")]
    [InlineData("MERGE INTO items t USING ['raw'] AS s ON KEY s WHEN MATCHED THEN DELETE", "{\"n\":")]
    public async Task ExecuteAsync_StoredContentIsNotJson_ShouldReportCorruption(string statement, string content)
    {
        // Arrange
        await using var fixture = await DocumentAccessFixture.CreateAsync();
        await fixture.PutAsync("good", "{\"n\":1}");
        await WriteRawAsync(fixture, "raw", content);

        // Act
        var failure = await Should.ThrowAsync<DatabaseException>(async () => await fixture.Session.ExecuteAsync(statement, cancellationToken: CancellationToken.None));

        // Assert
        _output.WriteLine(failure.Message);
        failure.Diagnostics.ShouldContain(diagnostic => diagnostic.Code == "CK06003");
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - One parse: the bytes of a read belong to the caller")]
    [InlineData(16)]
    [InlineData(1024)]
    [InlineData(8064)]
    [InlineData(8065)]
    [InlineData(40000)]
    public async Task GetAsync_DocumentChangesLater_ShouldKeepTheReturnedBytes(int length)
    {
        // Arrange: up to 8,064 bytes are one chunk.
        await using var fixture = await DocumentAccessFixture.CreateAsync();
        string json = "{\"v\":\"" + new string('x', length - 8) + "\"}";
        await fixture.PutAsync("one", json);

        // Act
        var first = (await fixture.Items.GetAsync(fixture.Session, "one", CancellationToken.None)).ShouldNotBeNull();
        var second = (await fixture.Items.GetAsync(fixture.Session, "one", CancellationToken.None)).ShouldNotBeNull();
        await fixture.PutAsync("one", "{\"v\":\"" + new string('y', length - 8) + "\"}");
        await fixture.FillAsync(50, i => $"{{\"n\":{i}}}");
        await fixture.ExecuteAsync("DELETE FROM items d");

        // Assert
        json.Length.ShouldBe(length);
        Encoding.UTF8.GetString(first.Content.Span).ShouldBe(json);
        Encoding.UTF8.GetString(second.Content.Span).ShouldBe(json);
        first.Content.Span.Overlaps(second.Content.Span).ShouldBeFalse();
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - One parse: a page of nearest vectors keeps the order of the ids for equal keys")]
    public async Task ExecuteAsync_NearestVectorsWithTies_ShouldEqualTheExactPage()
    {
        // Arrange: nine distances for 60 documents, and some documents without a vector.
        await using var fixture = await DocumentAccessFixture.CreateAsync();
        await fixture.FillAsync(60, i => $"{{\"n\":{i * 37 % 60},\"g\":{i % 4},\"v\":{(i % 11 == 0 ? "null" : $"[{i * 7 % 3},{i * 5 % 3}]")}}}");
        await fixture.ExecuteAsync("CREATE VECTOR INDEX near ON items (v VECTOR) WITH {\"dimension\":2,\"similarity\":\"euclidean\"}");

        foreach (string tail in new[] { "", " NULLS LAST", ", d.g DESC", ", d.n" })
        {
            foreach (string page in new[] { " LIMIT 1", " LIMIT 5 OFFSET 3", " LIMIT 20 OFFSET 20", " LIMIT 60", " LIMIT 10 OFFSET 55" })
            {
                foreach (string columns in new[] { "META(d).id, d.n", "d.n * 2 AS m, META(d).id", "RAW d" })
                {
                    // Act
                    string statement = $"SELECT {columns} FROM items d WHERE d.g != 3 ORDER BY {{0}}VECTOR_DISTANCE(d.v, [1,2], 'EUCLIDEAN'){tail}{page}";
                    var nearest = await fixture.RowsAsync(string.Format(CultureInfo.InvariantCulture, statement, "APPROX_"));
                    var exact = await fixture.RowsAsync(string.Format(CultureInfo.InvariantCulture, statement, ""));

                    // Assert
                    nearest.ShouldBe(exact, statement);
                }
            }
        }
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - One parse: a MERGE pays for the parsed documents that it deletes and returns")]
    public async Task ExecuteAsync_MergeReturnsDeletedDocuments_ShouldChargeThemParsed()
    {
        // Arrange: 20 documents of 2 KB with 1,000 numbers each, which take much more memory parsed than as text.
        await using var fixture = await DocumentAccessFixture.CreateAsync(new() { StatementMemoryBudget = 100_000 });
        await fixture.FillAsync(20, i => $"{{\"n\":{i},\"a\":[{string.Join(',', Enumerable.Repeat(1, 1000))}]}}");
        string keys = string.Join(',', Enumerable.Range(0, 20).Select(i => $"'{i:D4}'"));
        string statement = $"MERGE INTO items t USING [{keys}] AS s ON KEY s WHEN MATCHED THEN DELETE";

        // Act
        var refused = await Should.ThrowAsync<DatabaseException>(() => fixture.ExecuteAsync(statement + " RETURNING t.n"));
        var kept = await fixture.RowsAsync("SELECT COUNT(*) AS c FROM items d");
        await fixture.ExecuteAsync(statement);

        // Assert
        refused.Diagnostics.ShouldContain(diagnostic => diagnostic.Code == "CD05018");
        kept.ShouldBe(["20"]);
        (await fixture.RowsAsync("SELECT COUNT(*) AS c FROM items d")).ShouldBe(["0"]);
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - Ordered rows: rows with equal keys have the order of their ids when they are added with one")]
    [InlineData(null)]
    [InlineData(1)]
    [InlineData(6)]
    public void Add_RowsWithIds_ShouldOrderEqualKeysById(int? capacity)
    {
        // Arrange
        var rows = new DocumentOrderedRows<string>([new(new Language.OqlLiteralExpression(1), false)], capacity);
        string[] ids = ["d", "b", "a", "B", "c", "aa", "e", "A"];

        // Act: the rows of an attempt that was given up are not part of the page.
        Add("0", 0m);
        rows.Clear();
        foreach (string id in ids) { Add(id, id == "e" ? 0m : 1m); }

        // Assert
        rows.ToOrderedList().ShouldBe(new[] { "e", "A", "B", "a", "aa", "b", "c", "d" }.Take(capacity ?? int.MaxValue));

        void Add(string id, decimal key)
        {
            if (!rows.Admits([key], id)) { return; }
            rows.TryRemoveLast(out _);
            rows.Add(id, [key], id);
        }
    }

#if !DEBUG
    [Fact(DisplayName = "Cohesion Test [Documents] - One parse: a read of 1 KB allocates its bytes once")]
    public async Task GetAsync_SmallDocument_ShouldAllocateTheContentOnce()
    {
        // Arrange
        await using var fixture = await DocumentAccessFixture.CreateAsync();
        await fixture.PutAsync("one", "{\"v\":\"" + new string('x', 1016) + "\"}");

        // Act
        long allocated = await MeasureAsync(async () => (await fixture.Items.GetAsync(fixture.Session, "one", CancellationToken.None)).ShouldNotBeNull());

        // Assert: it was 6,784 bytes with a second copy, a parse and a set of the property names.
        _output.WriteLine($"{allocated:N0} bytes");
        allocated.ShouldBeLessThanOrEqualTo(1792);
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - One parse: what a query allocates for a document that it does not keep")]
    [InlineData("SELECT RAW COUNT(*) FROM items d")]
    [InlineData("SELECT d.n FROM items d WHERE d.n = 3 AND d.status = 3")]
    [InlineData("SELECT d.pad FROM items d ORDER BY d.n LIMIT 1")]
    public async Task ExecuteAsync_DocumentsAreNotKept_ShouldAllocateLittleMoreThanTheirBytes(string statement)
    {
        // Arrange: 1,000 documents of about 1,100 bytes.
        await using var fixture = await DocumentAccessFixture.CreateAsync();
        await fixture.FillAsync(1000, i => Json(i, 1000));
        long length = Json(500, 1000).Length;

        // Act
        long allocated = await MeasureAsync(async () => await fixture.RowsAsync(statement)) / 1000;

        // Assert: the bytes of the document, its record and what a comparison creates.
        _output.WriteLine($"{allocated:N0} bytes for each document of {length:N0} bytes: {statement}");
        allocated.ShouldBeLessThanOrEqualTo(length + 384);
    }

    private static async Task<long> MeasureAsync(Func<Task> action)
    {
        long least = long.MaxValue;
        for (int round = 0; round < 6; round++)
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            var run = action();
            run.IsCompletedSuccessfully.ShouldBeTrue("the work of another thread is not counted");
            least = Math.Min(least, GC.GetAllocatedBytesForCurrentThread() - before);
            await run;
        }
        return least;
    }
#endif

    private static async Task<DocumentAccessFixture> CreateAsync()
    {
        var fixture = await DocumentAccessFixture.CreateAsync();
        await fixture.FillAsync(40, i => Json(i, 40));
        await fixture.ExecuteAsync("CREATE INDEX by_status ON items (status)");
        await fixture.ExecuteAsync("CREATE INDEX by_text ON items (text) USING FTS");
        await fixture.ExecuteAsync("CREATE INDEX by_place ON items (at) USING PLANAR");
        await fixture.ExecuteAsync("CREATE VECTOR INDEX by_vector ON items (at VECTOR) WITH {\"dimension\":2,\"similarity\":\"euclidean\"}");
        return fixture;
    }

    // The next document of one with status 2 has status 3, so a join reads another ten.
    private static string Json(int i, int padding)
        => $"{{\"n\":{i},\"status\":{i % 4},\"tag\":\"t{i % 5}\",\"items\":[{i % 6},{i % 7}],\"next\":\"{(i + 1) % 40:D4}\",\"at\":[{i % 8},{i / 8}],\"text\":\"{(i % 2 == 0 ? "even" : "odd")}\",\"pad\":\"{new string('p', padding)}\"}}";

    // The write stream takes any bytes, as a program that damaged the file would.
    private static async Task WriteRawAsync(DocumentAccessFixture fixture, string id, string content)
    {
        var database = fixture.Database;
        await database.RunAsync(fixture.Session, async operation =>
        {
            DocumentContentReference reference = default;
            await using (var stream = database.DataStorage.OpenWrite(database.Coordinator, operation.Context, value =>
                { reference = value; return ValueTask.CompletedTask; }, static () => ValueTask.CompletedTask, CancellationToken.None))
            {
                await stream.WriteAsync(Encoding.UTF8.GetBytes(content), CancellationToken.None);
            }
            var collection = database.Catalog.FindCollection("items", operation.Context.Snapshot).ShouldNotBeNull();
            await database.Catalog.SaveDocumentAsync(new(collection.Id, id, 1, reference.Head, reference.Length, reference.Checksum), operation.Context, CancellationToken.None);
            return true;
        }, CancellationToken.None);
    }
}
