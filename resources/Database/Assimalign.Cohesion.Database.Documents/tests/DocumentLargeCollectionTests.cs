using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;

using Shouldly;
using Xunit;
using Xunit.Abstractions;

using Assimalign.Cohesion.Database.Documents.Tests.TestObjects;

namespace Assimalign.Cohesion.Database.Documents.Tests;

/// <summary>
/// A statement works on a collection that does not fit in its memory, as long as its result does.
/// </summary>
public sealed class DocumentLargeCollectionTests
{
    private const int count = 2000;

    // The list of the documents alone, without what is in them, would take seven times as much.
    private const long budget = 64 * 1024;

    private readonly ITestOutputHelper _output;

    /// <summary>
    /// Initializes a new instance of the <see cref="DocumentLargeCollectionTests"/> class.
    /// </summary>
    /// <param name="output">Receives the output of a test that runs in a process of its own.</param>
    public DocumentLargeCollectionTests(ITestOutputHelper output)
    {
        _output = output;
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - Large collection: a select needs memory for its result and not for the documents it reads")]
    [InlineData("SELECT * FROM items d WHERE d.n = -1", new string[0])]
    [InlineData("SELECT RAW d.n FROM items d LIMIT 1", new[] { "0" })]
    [InlineData("SELECT d.n AS n, d.g AS g FROM items d OFFSET 1500 LIMIT 2", new[] { "1500 0", "1501 1" })]
    [InlineData("SELECT RAW d.n FROM items d ORDER BY META(d).id DESC LIMIT 2", new[] { "1999", "1998" })]
    [InlineData("SELECT RAW d.n FROM items d ORDER BY d.n DESC LIMIT 3", new[] { "1999", "1998", "1997" })]
    [InlineData("SELECT RAW d.n + 1 FROM items d ORDER BY d.g, d.n DESC OFFSET 1 LIMIT 2", new[] { "1991", "1986" })]
    [InlineData("SELECT DISTINCT RAW d.g FROM items d", new[] { "0", "1", "2", "3", "4" })]
    [InlineData("SELECT DISTINCT RAW d.g FROM items d ORDER BY d.g DESC LIMIT 2", new[] { "4", "3" })]
    [InlineData("SELECT RAW t FROM items d UNNEST d.tags AS t WHERE t = 2000", new[] { "2000" })]
    [InlineData("SELECT RAW t FROM items d UNNEST d.tags AS t ORDER BY t DESC LIMIT 3", new[] { "2000", "1999", "1999" })]
    [InlineData("SELECT RAW t + 1 FROM items d UNNEST d.tags AS t ORDER BY t DESC LIMIT 3", new[] { "2001", "2000", "2000" })]
    [InlineData("SELECT RAW o.n FROM items d JOIN items o ON META(o).id = d.next WHERE d.n = 1500", new[] { "7" })]
    [InlineData("SELECT RAW x.n FROM (SELECT d.n FROM items d) AS x WHERE x.n > 1998", new[] { "1999" })]
    [InlineData("SELECT RAW 1 FROM items d WHERE d.n = -1 UNION ALL SELECT RAW d.n FROM items d WHERE d.n = 3", new[] { "3" })]
    [InlineData("SELECT RAW d.n FROM items d WHERE EXISTS (SELECT RAW 1 FROM items s WHERE s.n = 1999) LIMIT 1", new[] { "0" })]
    [InlineData("SELECT RAW COUNT(*) FROM items", new[] { "2000" })]
    [InlineData("SELECT SUM(d.n) AS s, MIN(d.n) AS a, MAX(d.n) AS b, AVG(d.n) AS m, COUNT(DISTINCT d.g) AS c FROM items d", new[] { "1999000 0 1999 999.5 5" })]
    [InlineData("SELECT d.g AS g, COUNT(*) AS c, SUM(d.n) AS s FROM items d GROUP BY d.g", new[] { "0 400 399000", "1 400 399400", "2 400 399800", "3 400 400200", "4 400 400600" })]
    [InlineData("SELECT RAW d.g FROM items d GROUP BY d.g HAVING MAX(d.n) > 1997 ORDER BY MIN(d.n) DESC", new[] { "4", "3" })]
    [InlineData("SELECT RAW COUNT(*) FROM items d UNNEST d.tags AS t WHERE t > 0", new[] { "3999" })]
    [InlineData("SELECT COUNT(*) AS c, MAX(o.n) AS n FROM items d JOIN items o ON META(o).id = d.next", new[] { "2000 7" })]
    [InlineData("SELECT RAW x.c FROM (SELECT d.g, COUNT(*) AS c FROM items d GROUP BY d.g) AS x WHERE x.g = 2", new[] { "400" })]
    [InlineData("SELECT RAW SUM(x.n) FROM (SELECT d.n FROM items d) AS x", new[] { "1999000" })]
    [InlineData("SELECT RAW d.g FROM items d WHERE d.n IN (SELECT RAW MAX(s.n) FROM items s)", new[] { "4" })]
    [InlineData("SELECT d.g AS g, SUM(COUNT(*)) OVER (ORDER BY d.g) AS s FROM items d GROUP BY d.g", new[] { "0 400", "1 800", "2 1200", "3 1600", "4 2000" })]
    public async Task Execute_SmallResult_ShouldNotNeedMemoryForTheCollectionAsync(string statement, string[] expected)
    {
        // Arrange
        await using var fixture = await CreateAsync();

        // Act
        var rows = await fixture.RowsAsync(statement);

        // Assert
        rows.ShouldBe(expected);
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - Large collection: a result that does not fit is refused, and the session goes on")]
    [InlineData("SELECT * FROM items")]
    [InlineData("SELECT RAW d.n FROM items d ORDER BY d.n")]
    [InlineData("SELECT DISTINCT RAW d.n FROM items d")]
    [InlineData("SELECT RAW d.n FROM items d ORDER BY d.n LIMIT 1500")]
    [InlineData("SELECT RAW COUNT(*) FROM items d GROUP BY d.n")]
    [InlineData("SELECT RAW COUNT(DISTINCT d.n) FROM items d")]
    [InlineData("SELECT RAW CASE WHEN COUNT(*) > 0 THEN 1 ELSE ARRAY_AGG(d.n) END FROM items d")]
    [InlineData("SELECT RAW COUNT(*) FROM items d GROUP BY d.g GROUP AS members")]
    public async Task Execute_LargeResult_ShouldBeRefusedAsync(string statement)
    {
        // Arrange
        await using var fixture = await CreateAsync();

        // Act
        var refused = await Should.ThrowAsync<DatabaseException>(async () => await fixture.RowsAsync(statement));

        // Assert
        refused.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CD05018");
        (await fixture.RowsAsync("SELECT RAW d.n FROM items d WHERE d.n = 5")).ShouldBe(["5"]);
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - Large collection: a document that does not fit is refused when it is read")]
    public async Task Execute_DocumentLargerThanTheMemory_ShouldBeRefusedAsync()
    {
        // Arrange
        await using var fixture = await CreateAsync();
        await fixture.PutAsync("large", $"{{\"n\":-2,\"text\":\"{new string('x', 100_000)}\"}}");

        // Act
        var refused = await Should.ThrowAsync<DatabaseException>(async () => await fixture.RowsAsync("SELECT RAW d.n FROM items d WHERE d.n = -1"));

        // Assert
        refused.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CD05018");
        (await fixture.RowsAsync("SELECT RAW d.n FROM items d WHERE d.n = -1 AND META(d).id < 'large'")).ShouldBeEmpty();
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - Large collection: writes that change few documents need no memory for the others")]
    public async Task Execute_WriteToFewDocuments_ShouldNotNeedMemoryForTheCollectionAsync()
    {
        // Arrange
        await using var fixture = await CreateAsync();
        await fixture.ExecuteAsync("CREATE COLLECTION copies");

        // Act
        long updated = await fixture.ExecuteAsync("UPDATE items SET n = -5 WHERE n = 1234");
        long deleted = await fixture.ExecuteAsync("DELETE FROM items WHERE n = 1235");
        long inserted = await fixture.ExecuteAsync("INSERT INTO copies (KEY k, VALUE v) SELECT META(d).id AS k, d.n AS v FROM items d WHERE d.n < 2");

        // Assert
        (updated, deleted, inserted).ShouldBe((1, 1, 3));
        (await fixture.RowsAsync("SELECT RAW c FROM copies c")).ShouldBe(["0", "1", "-5"]);
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - Large collection: an index that finds too many documents for the memory gives way to the collection")]
    [InlineData(budget, count)]
    [InlineData(1024 * 1024, count / 5)]
    public async Task Execute_IndexFindsTooMany_ShouldReadTheCollectionAsync(long memory, long documentsRead)
    {
        // Arrange
        await using var fixture = await CreateAsync(memory);
        await fixture.ExecuteAsync("CREATE INDEX by_g ON items (g)");
        const string statement = "SELECT RAW d.n FROM items d WHERE d.g = 1 AND d.n > 1990";

        // Act
        var rows = await fixture.RowsAsync(statement);

        // Assert
        rows.ShouldBe(["1991", "1996"]);
        fixture.Session.LastQueryDocumentsRead.ShouldBe(documentsRead);
        (await fixture.AccessAsync(statement)).ShouldBe("by_g: =1");
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - Large collection: a write whose index finds too many documents reads the collection")]
    [InlineData("UPDATE items AS d SET d.z = 1 WHERE d.g IN [1, 2] AND d.n > 1990", "by_g: IN(1,2)", 4)]
    [InlineData("DELETE FROM items d WHERE d.g IN [1, 2] AND d.n > 1990", "by_g: IN(1,2)", 4)]
    [InlineData("UPDATE items AS d SET d.z = 1 WHERE d.g = 1 AND d.n > 1990", "by_g: =1", 2)]
    [InlineData("DELETE FROM items d WHERE d.g = 1 AND d.n > 1990", "by_g: =1", 2)]
    public async Task Execute_IndexOfAWriteFindsTooMany_ShouldReadTheCollectionAsync(string statement, string access, long expected)
    {
        // Arrange: the list of the 400 or 800 documents that the index finds does not fit in the memory.
        await using var fixture = await CreateAsync();
        await fixture.ExecuteAsync("CREATE INDEX by_g ON items (g)");

        // Act
        long changed = await fixture.ExecuteAsync(statement);

        // Assert
        changed.ShouldBe(expected);
        fixture.Session.LastQueryDocumentsRead.ShouldBe(count);
        (await fixture.AccessAsync(statement)).ShouldBe(access);
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - Large collection: an index that finds too many documents gives way to the range of the ids")]
    public async Task Execute_IndexFindsTooManyWithinARange_ShouldReadTheRangeAsync()
    {
        // Arrange: the range has more documents than the index finds.
        await using var fixture = await CreateAsync();
        await fixture.ExecuteAsync("CREATE INDEX by_g ON items (g)");
        const string statement = "SELECT RAW d.n FROM items d WHERE d.g = 1 AND META(d).id >= '0500' AND d.n > 1990 ORDER BY META(d).id DESC";

        // Act
        var rows = await fixture.RowsAsync(statement);

        // Assert
        rows.ShouldBe(["1996", "1991"]);
        fixture.Session.LastQueryDocumentsRead.ShouldBe(1500);
        (await fixture.AccessAsync(statement)).ShouldBe("by_g: =1 in >='0500'");
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - Large collection: a read in the order of an index needs memory for the documents of one key at a time")]
    public async Task Execute_OrderedIndexWithManyKeys_ShouldGiveMemoryBackAsync()
    {
        // Arrange
        await using var fixture = await CreateAsync();
        await fixture.ExecuteAsync("CREATE INDEX by_n ON items (n)");
        const string statement = "SELECT RAW d.n FROM items d WHERE d.n >= 0 AND d.n % 2000 = 1999 ORDER BY d.n LIMIT 1";

        // Act
        var rows = await fixture.RowsAsync(statement);

        // Assert
        rows.ShouldBe(["1999"]);
        fixture.Session.LastQueryDocumentsRead.ShouldBe(count);
        (await fixture.AccessAsync(statement)).ShouldBe("ordered by_n: >=0");
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - Large collection: a long list of ids needs no memory for the documents it names")]
    public async Task Execute_LongListOfIds_ShouldNotNeedMemoryForTheDocumentsAsync()
    {
        // Arrange: each value of the list takes 136 bytes. A list of the documents would add 88 bytes for each.
        await using var fixture = await CreateAsync(300 * 1024);
        var ids = Enumerable.Range(0, count).Select(i => i.ToString("D4"));
        var parameters = new Dictionary<string, object?> { ["ids"] = JsonSerializer.SerializeToElement(ids) };

        // Act
        var rows = await fixture.RowsAsync("SELECT RAW d.n FROM items d WHERE META(d).id IN $ids AND d.n > 1997", parameters);
        long lookups = fixture.Session.LastQueryKeyLookups;
        long deleted = await fixture.ExecuteAsync("DELETE FROM items WHERE META(items).id IN $ids AND items.n = 3", parameters);

        // Assert
        rows.ShouldBe(["1998", "1999"]);
        lookups.ShouldBe(count);
        deleted.ShouldBe(1);
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - Large collection: an intersection leaves out the index that finds too many documents")]
    [InlineData(1024 * 1024, 50)]
    [InlineData(150_000, 250)]
    [InlineData(100_000, count)]
    public async Task Execute_OneIndexOfTwoFindsTooMany_ShouldUseTheOtherAsync(long memory, long documentsRead)
    {
        // Arrange: g = 1 has 400 documents, h = 3 has 250, and 50 have both.
        await using var fixture = await DocumentAccessFixture.CreateAsync(new() { StatementMemoryBudget = memory });
        await fixture.FillAsync(count, i => $"{{\"n\":{i},\"g\":{i % 5},\"h\":{i % 8}}}");
        await fixture.ExecuteAsync("CREATE INDEX by_g ON items (g)");
        await fixture.ExecuteAsync("CREATE INDEX by_h ON items (h)");
        const string statement = "SELECT RAW d.n FROM items d WHERE d.g = 1 AND d.h = 3 AND d.n > 1900";

        // Act
        var rows = await fixture.RowsAsync(statement);

        // Assert
        rows.ShouldBe(["1931", "1971"]);
        fixture.Session.LastQueryDocumentsRead.ShouldBe(documentsRead);
        (await fixture.AccessAsync(statement)).ShouldBe("by_h: =3 + by_g: =1");
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - Large collection: the list of an index gives its memory back to the rows while it is read")]
    [InlineData("SELECT d.n AS n, d.text AS text FROM items d WHERE d.g = 1", 700_000, false)]
    [InlineData("SELECT d.n AS n, d.text AS text FROM items d WHERE d.g = 1 ORDER BY META(d).id DESC", 700_000, true)]
    [InlineData("DELETE FROM items d WHERE d.g = 1 RETURNING d.n AS n, d.text AS text", 900_000, false)]
    public async Task Execute_ListAndRowsDoNotFitTogether_ShouldFreeTheListAsync(string statement, long memory, bool descending)
    {
        // Arrange: the ids of the 400 documents take 272,000 bytes in the list, and their rows more than 400,000.
        await using var fixture = await DocumentAccessFixture.CreateAsync(new() { StatementMemoryBudget = memory });
        await fixture.ExecuteAsync("CREATE INDEX by_g ON items (g)");
        await fixture.FillAsync(600, _ => "{\"g\":0}");
        string id = new('i', 296);
        string text = new('x', 500);
        for (int i = 0; i < 400; i++)
        {
            await fixture.PutAsync($"{id}{i:D4}", $"{{\"n\":{i},\"g\":1,\"text\":\"{text}\"}}");
        }

        // Act
        var rows = await fixture.RowsAsync(statement);

        // Assert
        var expected = Enumerable.Range(0, 400).Select(i => $"{i} {text}");
        rows.ShouldBe(descending ? expected.Reverse() : expected);
        fixture.Session.LastQueryDocumentsRead.ShouldBe(400);
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - Large collection: the list of an index gives way to a row that needs its memory")]
    [InlineData("ASC", 1_000_000, 400)]
    [InlineData("ASC", 700_000, 1 + 699)]
    [InlineData("DESC", 1_000_000, 400)]
    [InlineData("DESC", 700_000, 1 + 699)]
    public async Task Execute_FirstRowIsLarge_ShouldReadTheRestOfTheCollectionAsync(string order, long memory, long documentsRead)
    {
        // Arrange: the list takes 272,000 bytes, and its first document takes 600,000 together with its row.
        await using var fixture = await CreateLongIdsAsync(memory, order == "ASC" ? 300 : 699, 200_000);
        string statement = $"SELECT d.n, d.text FROM items d WHERE d.g = 1 ORDER BY META(d).id {order}";

        // Act
        var rows = await fixture.RowsAsync(statement);

        // Assert
        var expected = Enumerable.Range(300, 400).Select(n => n.ToString());
        rows.Select(row => row.Split(' ')[0]).ShouldBe(order == "ASC" ? expected : expected.Reverse());
        fixture.Session.LastQueryDocumentsRead.ShouldBe(documentsRead);
        (await fixture.AccessAsync(statement)).ShouldBe("by_g: =1");
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - Large collection: the list of an index gives way to the documents that a write keeps")]
    public async Task Execute_UpdateOfLargeDocuments_ShouldReadTheRestOfTheCollectionAsync()
    {
        // Arrange: the list takes 272,000 bytes, and the new content of its first 25 documents that change 470,000.
        await using var fixture = await CreateLongIdsAsync(660_000, 0, 1);
        await fixture.ExecuteAsync($"UPDATE items AS d SET d.text = '{new string('x', 18_000)}' WHERE d.n >= 300 AND d.n < 400 AND d.n % 4 = 0");

        // Act
        long changed = await fixture.ExecuteAsync("UPDATE items AS d SET d.g = 2 WHERE d.g = 1 AND d.n % 4 = 0");

        // Assert
        changed.ShouldBe(100);
        fixture.Session.LastQueryDocumentsRead.ShouldBe(1 + 699);
        (await fixture.RowsAsync("SELECT COUNT(*), MIN(d.n), MAX(d.n) FROM items d WHERE d.g = 2")).ShouldBe(["100 300 696"]);
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - Large collection: the list of an index gives its memory once when a subquery needs it")]
    public async Task Execute_SubqueryNeedsTheMemoryOfTheList_ShouldReadTheRestOfTheCollectionAsync()
    {
        // Arrange: the list takes 272,000 bytes, and each run of the subquery 600,000 to sort the large document.
        await using var fixture = await CreateLongIdsAsync(800_000, 0, 200_000);
        string large = new string('i', 296) + "0000";

        // Act
        var rows = await fixture.RowsAsync($$"""
            SELECT RAW (SELECT RAW b.n + d.n FROM items b WHERE META(b).id = '{{large}}' AND b.n < d.n ORDER BY b.text)[0]
            FROM items d WHERE d.g = 1
            """);

        // Assert: the second run would be refused if the memory of the list were counted again after the first.
        rows.ShouldBe(Enumerable.Range(300, 400).Select(n => n.ToString()));
        fixture.Session.LastQueryDocumentsRead.ShouldBe(1 + 699 + 400);
    }

    // 1,000 documents with ids of 300 characters. Those from 300 to 699 have g = 1, and one document is large.
    private static async Task<DocumentAccessFixture> CreateLongIdsAsync(long memory, int large, int length)
    {
        var fixture = await DocumentAccessFixture.CreateAsync(new() { StatementMemoryBudget = memory });
        await fixture.ExecuteAsync("CREATE INDEX by_g ON items (g)");
        string id = new('i', 296);
        for (int i = 0; i < 1000; i++)
        {
            string text = new('x', i == large ? length : 1);
            await fixture.PutAsync($"{id}{i:D4}", $"{{\"n\":{i},\"g\":{(i is >= 300 and < 700 ? 1 : 0)},\"text\":\"{text}\"}}");
        }
        return fixture;
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - Large collection: a search for a common word needs memory only for the ids of the range")]
    public async Task Execute_SearchWithinARange_ShouldNotNeedMemoryForOtherIdsAsync()
    {
        // Arrange
        await using var fixture = await DocumentAccessFixture.CreateAsync(new() { StatementMemoryBudget = 256 * 1024 });
        await fixture.ExecuteAsync("CREATE INDEX by_words ON items (words) USING FTS");
        await fixture.FillAsync(count, i => $"{{\"n\":{i},\"words\":\"red\"}}");
        const string statement = "SELECT RAW d.n FROM items d WHERE SEARCH(d.words, 'red')";
        var refused = await Should.ThrowAsync<DatabaseException>(async () => await fixture.RowsAsync(statement));
        refused.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CD05018");

        // Act
        var rows = await fixture.RowsAsync(statement + " AND META(d).id BETWEEN '0010' AND '0012'");

        // Assert
        rows.ShouldBe(["10", "11", "12"]);
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - Large collection: a spatial index that finds too many documents gives way to the collection")]
    [InlineData("GEO", "GEO_WITHIN_DISTANCE(d.p, {type:'Point',coordinates:[0,0]}, 1000000)", 256 * 1024, count)]
    [InlineData("GEO", "GEO_WITHIN_DISTANCE(d.p, {type:'Point',coordinates:[0,0]}, 1000000)", 8 * 1024 * 1024, 1000)]
    [InlineData("PLANAR", "PLANAR_WITHIN_CIRCLE(d.p, [0,0], 2)", 256 * 1024, count)]
    [InlineData("PLANAR", "PLANAR_WITHIN_CIRCLE(d.p, [0,0], 2)", 8 * 1024 * 1024, 1000)]
    public async Task Execute_SpatialIndexFindsTooMany_ShouldReadTheCollectionAsync(string kind, string predicate, long memory, long documentsRead)
    {
        // Arrange: every second document is near the center.
        await using var fixture = await DocumentAccessFixture.CreateAsync(new() { StatementMemoryBudget = memory });
        await fixture.FillAsync(count, i => kind == "GEO"
            ? $"{{\"n\":{i},\"p\":{{\"type\":\"Point\",\"coordinates\":[{(i % 2 == 0 ? 1 : 90)},1]}}}}"
            : $"{{\"n\":{i},\"p\":[{(i % 2 == 0 ? 1 : 90)},1]}}");
        await fixture.ExecuteAsync($"CREATE INDEX by_p ON items (p) USING {kind}");

        // Act
        var rows = await fixture.RowsAsync($"SELECT RAW d.n FROM items d WHERE {predicate} AND d.n > 1995");

        // Assert
        rows.ShouldBe(["1996", "1998"]);
        fixture.Session.LastQueryDocumentsRead.ShouldBe(documentsRead);
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - Large collection: the rows of a page that come from one document share it")]
    public async Task Execute_PageOfOneDocument_ShouldKeepTheDocumentOnceAsync()
    {
        // Arrange: fifty copies of the document would take four times the memory.
        await using var fixture = await DocumentAccessFixture.CreateAsync(new() { StatementMemoryBudget = 256 * 1024 });
        await fixture.PutAsync("a", $"{{\"tags\":[{string.Join(',', Enumerable.Range(0, 60))}],\"text\":\"{new string('x', 20_000)}\"}}");

        // Act
        var rows = await fixture.RowsAsync("SELECT t AS t, LENGTH(d.text) AS size FROM items d UNNEST d.tags AS t ORDER BY t DESC LIMIT 50");

        // Assert
        rows.ShouldBe(Enumerable.Range(0, 50).Select(i => $"{59 - i} 20000"));
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - Large collection: a row that leaves the page gives its memory back")]
    [InlineData("SELECT d.n AS n, LENGTH(d.text) AS size FROM items d ORDER BY d.n DESC LIMIT 3", new[] { "59 10000", "58 10000", "57 10000" })]
    [InlineData("SELECT d.n AS n, d.text = '' AS isEmpty FROM items d ORDER BY d.text, d.n DESC LIMIT 2", new[] { "59 False", "58 False" })]
    [InlineData("SELECT t AS t, LENGTH(d.text) AS size FROM items d UNNEST d.tags AS t ORDER BY t DESC LIMIT 3", new[] { "119 10000", "118 10000", "117 10000" })]
    [InlineData("SELECT d.text AS text FROM items d ORDER BY d.n DESC LIMIT 0", new string[0])]
    public async Task Execute_BetterRowsArriveLater_ShouldGiveMemoryBackAsync(string statement, string[] expected)
    {
        // Arrange: each document enters the page, and all of them together do not fit in the memory.
        await using var fixture = await DocumentAccessFixture.CreateAsync(new() { StatementMemoryBudget = 192 * 1024 });
        string text = new('x', 10_000);
        await fixture.FillAsync(60, i => $"{{\"n\":{i},\"tags\":[{i * 2},{i * 2 + 1}],\"text\":\"{text}\"}}");

        // Act
        var rows = await fixture.RowsAsync(statement);

        // Assert
        rows.ShouldBe(expected);
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - Large collection: a row of a compound statement that leaves the page gives its memory back")]
    public async Task Execute_BetterRowsOfACompoundArriveLater_ShouldGiveMemoryBackAsync()
    {
        // Arrange: each row enters the page, and all of them together do not fit in the memory.
        await using var fixture = await DocumentAccessFixture.CreateAsync(new() { StatementMemoryBudget = 192 * 1024 });
        string text = new('x', 10_000);
        await fixture.FillAsync(60, i => $"{{\"n\":{i},\"text\":\"{text}\"}}");

        // Act
        var rows = await fixture.RowsAsync("SELECT d.n AS n, d.text AS text FROM items d " +
            "UNION ALL SELECT d.n + 60 AS n, d.text AS text FROM items d ORDER BY n DESC LIMIT 2");

        // Assert
        rows.ShouldBe([$"119 {text}", $"118 {text}"]);
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - Large collection: the page of a subquery that runs many times keeps only its rows")]
    [InlineData("SELECT RAW d.n FROM items d WHERE d.n - 1 IN (SELECT RAW s.n FROM items s WHERE META(s).id < '0010' AND s.g <= d.g ORDER BY s.n DESC LIMIT 5)",
        new[] { "1", "2", "6", "7", "8", "9" })]
    [InlineData("SELECT RAW d.n FROM items d WHERE d.n = 3 AND EVERY t IN $numbers SATISFIES t NOT IN (SELECT RAW s.n FROM items s WHERE META(s).id < '0010' AND s.n > t ORDER BY s.n LIMIT 5) END",
        new[] { "3" })]
    public async Task Execute_PageOfASubquery_ShouldGiveMemoryBackAsync(string statement, string[] expected)
    {
        // Arrange
        await using var fixture = await CreateAsync();
        var parameters = new Dictionary<string, object?> { ["numbers"] = JsonSerializer.SerializeToElement(Enumerable.Repeat(0, 1000)) };

        // Act
        var rows = await fixture.RowsAsync(statement, parameters);

        // Assert
        rows.ShouldBe(expected);
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - Large collection: a document counts as long as one of its rows is in the page")]
    public async Task Execute_OneRowOfADocumentLeaves_ShouldStillCountTheDocumentAsync()
    {
        // Arrange: the first tag of each document stays in the page, and the second one leaves it.
        const string statement = "SELECT t AS t, LENGTH(d.text) AS size FROM items d UNNEST d.tags AS t ORDER BY t LIMIT 40";
        string text = new('x', 10_000);
        await using var small = await DocumentAccessFixture.CreateAsync(new() { StatementMemoryBudget = 350_000 });
        await small.FillAsync(40, i => $"{{\"tags\":[{i},{1000 - i}],\"text\":\"{text}\"}}");
        await using var large = await DocumentAccessFixture.CreateAsync(new() { StatementMemoryBudget = 600_000 });
        await large.FillAsync(40, i => $"{{\"tags\":[{i},{1000 - i}],\"text\":\"{text}\"}}");

        // Act
        var refused = await Should.ThrowAsync<DatabaseException>(async () => await small.RowsAsync(statement));
        var rows = await large.RowsAsync(statement);

        // Assert
        refused.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CD05018");
        rows.ShouldBe(Enumerable.Range(0, 40).Select(i => $"{i} 10000"));
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - Large collection: a distinct row that leaves the page leaves the process as well")]
    public async Task Execute_DistinctRowLeavesThePage_ShouldFreeItsValuesAsync()
    {
        // Arrange: the values of all rows take 160 MB.
        if (!HeapProcess.IsChild)
        {
            await HeapProcess.RunAsync(_output, 96 * 1024 * 1024, Execute_DistinctRowLeavesThePage_ShouldFreeItsValuesAsync);
            return;
        }
        await using var fixture = await DocumentAccessFixture.CreateAsync();
        await fixture.FillAsync(4000, i => $"{{\"n\":{i}}}");
        string text = new('x', 20_000);
        var parameters = new Dictionary<string, object?> { ["text"] = text };

        // Act
        var rows = await fixture.RowsAsync(
            "SELECT DISTINCT d.n AS n, CONCAT($text, META(d).id) AS text FROM items d ORDER BY d.n DESC LIMIT 2", parameters);

        // Assert
        rows.ShouldBe([$"3999 {text}3999", $"3998 {text}3998"]);
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - Large collection: a page of groups or windows counts together with the rows it is made from")]
    [InlineData("SELECT d.g AS g, ARRAY_LENGTH(ARRAY_AGG(UPPER(d.text))) AS size FROM items d GROUP BY d.g ORDER BY d.g LIMIT 1", 1_500_000)]
    [InlineData("SELECT ROW_NUMBER() OVER (ORDER BY d.n) AS r, UPPER(d.text) AS text FROM items d ORDER BY d.n LIMIT 50", 1_500_000)]
    public async Task Execute_PageOfKeptRows_ShouldCountTheRowsAsWellAsync(string statement, long memory)
    {
        // Arrange: the 60 documents take 600,000 bytes, and what the page computes from them more than 1,000,000.
        string text = new('x', 10_000);
        await using var small = await DocumentAccessFixture.CreateAsync(new() { StatementMemoryBudget = memory });
        await small.FillAsync(60, i => $"{{\"n\":{i},\"g\":1,\"text\":\"{text}\"}}");
        await using var large = await DocumentAccessFixture.CreateAsync(new() { StatementMemoryBudget = 2 * memory });
        await large.FillAsync(60, i => $"{{\"n\":{i},\"g\":1,\"text\":\"{text}\"}}");

        // Act
        var refused = await Should.ThrowAsync<DatabaseException>(async () => await small.RowsAsync(statement));
        var rows = await large.RowsAsync(statement);

        // Assert
        refused.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CD05018");
        rows.Count.ShouldBeGreaterThan(0);
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - Large collection: a row that waits for its window counts the documents that a join found for it")]
    [InlineData("JOIN")]
    [InlineData("NEST")]
    public async Task Execute_WindowOverAJoin_ShouldCountTheJoinedDocumentsAsync(string join)
    {
        // Arrange: the documents take 600,000 bytes, and those that the join finds for them as much again.
        string statement = $"SELECT COUNT(*) OVER () AS c FROM items d {join} items o ON META(o).id = META(d).id";
        string text = new('x', 10_000);
        await using var small = await DocumentAccessFixture.CreateAsync(new() { StatementMemoryBudget = 900_000 });
        await small.FillAsync(60, _ => $"{{\"g\":1,\"text\":\"{text}\"}}");
        await using var large = await DocumentAccessFixture.CreateAsync(new() { StatementMemoryBudget = 2_000_000 });
        await large.FillAsync(60, _ => $"{{\"g\":1,\"text\":\"{text}\"}}");

        // Act
        var refused = await Should.ThrowAsync<DatabaseException>(async () => await small.RowsAsync(statement));
        var rows = await large.RowsAsync(statement);

        // Assert
        refused.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CD05018");
        rows.ShouldBe(Enumerable.Repeat("60", 60));
    }

    private static async Task<DocumentAccessFixture> CreateAsync(long memory = budget)
    {
        var fixture = await DocumentAccessFixture.CreateAsync(new() { StatementMemoryBudget = memory });
        await fixture.FillAsync(count, i => $"{{\"n\":{i},\"g\":{i % 5},\"tags\":[{i},{i + 1}],\"next\":\"0007\"}}");
        return fixture;
    }
}
