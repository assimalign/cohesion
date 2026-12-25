using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Documents.Tests.TestObjects;

namespace Assimalign.Cohesion.Database.Documents.Tests;

/// <summary>
/// A sorted page either reads an index in its order until the page is full, or reads the few documents
/// that another index or their ids supply and sorts them.
/// </summary>
public sealed class DocumentOrderedDriverTests
{
    private const string select = "SELECT RAW META(d).id FROM items d WHERE ";

    [Theory(DisplayName = "Cohesion Test [Documents] - Ordered driver: a page reads the few known documents and sorts them")]
    [InlineData("d.owner = 5 ORDER BY d.n LIMIT 2", 3, "by_owner: =5")]
    [InlineData("d.owner = 5 ORDER BY d.n DESC LIMIT 2", 3, "by_owner: =5")]
    [InlineData("d.owner IN (5, 7) ORDER BY d.n LIMIT 2", 6, "by_owner: IN(5,7)")]
    [InlineData("d.owner IN (5, 7) ORDER BY d.owner DESC, d.n LIMIT 4", 6, "by_owner: IN(5,7)")]
    [InlineData("d.owner IN (5, 7) ORDER BY d.owner LIMIT 4", 6, "by_owner: IN(5,7)")]
    [InlineData("META(d).id IN ('0007', '0008', 'none') ORDER BY d.n LIMIT 1", 2, "ids 0007,0008,none")]
    [InlineData("d.tenth = 3 ORDER BY d.n LIMIT 6", 60, "by_tenth: =3")]
    [InlineData("d.tenth = 3 ORDER BY d.n LIMIT 2 OFFSET 4", 60, "by_tenth: =3")]
    [InlineData("d.tenth = 3 AND d.n >= 300 ORDER BY d.n LIMIT 6", 60, "by_tenth: =3")]
    [InlineData("d.half = 1 ORDER BY d.n", 300, "by_half: =1")]
    [InlineData("d.half = 1 ORDER BY d.n OFFSET 290", 300, "by_half: =1")]
    public async Task Execute_FewKnownDocuments_ShouldSortThemAsync(string condition, int documents, string access)
    {
        // Arrange
        await using var fixture = await CreateAsync();
        var expected = await fixture.RowsAsync(Unordered(select + condition));

        // Act
        var rows = await fixture.RowsAsync(select + condition);

        // Assert
        rows.ShouldBe(expected);
        rows.ShouldNotBeEmpty();
        fixture.Session.LastQueryDocumentsRead.ShouldBe(documents);
        (await fixture.AccessAsync(select + condition)).ShouldBe(access);
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - Ordered driver: an index in the order of the page is read when it finds the page sooner")]
    [InlineData("d.tenth = 3 ORDER BY d.n LIMIT 5", "ordered by_n:")]
    [InlineData("d.tenth = 3 ORDER BY d.n LIMIT 1 OFFSET 4", "ordered by_n:")]
    [InlineData("d.tenth = 3 AND d.n >= 300 ORDER BY d.n LIMIT 5", "ordered by_n: >=300")]
    [InlineData("d.half = 1 ORDER BY d.n DESC LIMIT 3", "ordered by_n:")]
    [InlineData("d.half IN (1, 2) ORDER BY d.n LIMIT 3", "ordered by_n:")]
    [InlineData("d.same = 1 ORDER BY d.n LIMIT 500", "ordered by_n:")]
    [InlineData("d.same IN (0, 1) ORDER BY d.n LIMIT 1", "ordered by_n:")]
    public async Task Execute_ManyKnownDocuments_ShouldReadInOrderAsync(string condition, string access)
    {
        // Arrange
        await using var fixture = await CreateAsync();
        var expected = await fixture.RowsAsync(Unordered(select + condition));
        long sorted = fixture.Session.LastQueryDocumentsRead;

        // Act
        var rows = await fixture.RowsAsync(select + condition);

        // Assert
        rows.ShouldBe(expected);
        rows.ShouldNotBeEmpty();
        fixture.Session.LastQueryDocumentsRead.ShouldBeLessThan(sorted);
        (await fixture.AccessAsync(select + condition)).ShouldBe(access);
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - Ordered driver: at most 512 documents are sorted in place of an index")]
    [InlineData(512, "ids ")]
    [InlineData(513, "ordered by_n:")]
    public async Task Execute_ManyNamedDocuments_ShouldSortUpTo512Async(int ids, string access)
    {
        // Arrange
        await using var fixture = await CreateAsync();
        const string page = select + "META(d).id IN $ids ORDER BY d.n LIMIT 600";
        var parameters = new Dictionary<string, object?>
        {
            ["ids"] = JsonSerializer.SerializeToElement(Enumerable.Range(0, ids).Select(i => i.ToString("D4"))),
        };
        var expected = await fixture.RowsAsync(Unordered(page), parameters);

        // Act
        var rows = await fixture.RowsAsync(page, parameters);

        // Assert
        rows.ShouldBe(expected);
        rows.Count.ShouldBe(ids);
        (await fixture.AccessAsync(page, parameters)).ShouldStartWith(access);
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - Ordered driver: one index supplies the condition and the order")]
    [InlineData("d.tenth = 3 ORDER BY d.n LIMIT 50", "ordered by_both: =3")]
    [InlineData("d.tenth = 3 AND d.n > 10 ORDER BY d.n LIMIT 50", "ordered by_both: =3 >10")]
    [InlineData("d.tenth = 3 ORDER BY d.n", "ordered by_both: =3")]
    [InlineData("d.tenth IN (3, 4) ORDER BY d.n LIMIT 50", "by_both: IN(3,4)")]
    [InlineData("d.tenth IN (3, 4) ORDER BY d.tenth, d.n LIMIT 50", "by_both: IN(3,4)")]
    [InlineData("d.tenth IN (3, 4) AND d.n >= 0 ORDER BY d.tenth, d.n LIMIT 5", "ordered by_both:")]
    public async Task Execute_OneIndexForBoth_ShouldReadItOnceAsync(string condition, string access)
    {
        // Arrange
        await using var fixture = await CreateAsync();
        await fixture.ExecuteAsync("DROP INDEX by_n ON items");
        await fixture.ExecuteAsync("DROP INDEX by_tenth ON items");
        await fixture.ExecuteAsync("CREATE INDEX by_both ON items (tenth INCLUDE MISSING, n)");
        var expected = await fixture.RowsAsync(Unordered(select + condition));

        // Act
        var rows = await fixture.RowsAsync(select + condition);

        // Assert
        rows.ShouldBe(expected);
        rows.ShouldNotBeEmpty();
        (await fixture.AccessAsync(select + condition)).ShouldBe(access);
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - Ordered driver: the entries between its equalities say how soon an index finds the page")]
    [InlineData("d.tenth = 3 AND d.third = 1 ORDER BY d.n LIMIT 6", "ordered by_both: =3")]
    [InlineData("d.tenth = 3 AND d.third = 1 ORDER BY d.n LIMIT 7", "by_third: =3 =1")]
    [InlineData("d.tenth = 3 AND d.third = 1 AND d.n >= 100 ORDER BY d.n LIMIT 6", "ordered by_both: =3 >=100")]
    [InlineData("d.tenth = 3 AND d.third = 1 AND d.n >= 100 ORDER BY d.n LIMIT 7", "by_third: =3 =1")]
    public async Task Execute_IndexWithTheEqualityOfTheDriver_ShouldCompareWithItsEntriesAsync(string condition, string access)
    {
        // Arrange: 60 documents have the tenth 3, and 20 of them the third 1. The range leaves 50 of the 60.
        await using var fixture = await CreateAsync();
        await fixture.ExecuteAsync("DROP INDEX by_n ON items");
        await fixture.ExecuteAsync("CREATE INDEX by_both ON items (tenth, n)");
        await fixture.ExecuteAsync("CREATE INDEX by_third ON items (tenth, third)");
        var expected = await fixture.RowsAsync(Unordered(select + condition));

        // Act
        var rows = await fixture.RowsAsync(select + condition);

        // Assert
        rows.ShouldBe(expected);
        rows.ShouldNotBeEmpty();
        (await fixture.AccessAsync(select + condition)).ShouldBe(access);
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - Ordered driver: a page stops in the index whatever its columns are")]
    public async Task Execute_PageWithoutFixedTypes_ShouldStopInTheIndexAsync()
    {
        // Arrange: the type of d.n is known only from its values, that of the id before the select runs.
        await using var fixture = await CreateAsync();
        const string page = " FROM items d WHERE d.tenth = 3 ORDER BY d.n LIMIT 1";

        // Act
        var value = await fixture.RowsAsync("SELECT d.n AS n" + page);
        long valueRead = fixture.Session.LastQueryDocumentsRead;
        var id = await fixture.RowsAsync("SELECT META(d).id AS id" + page);
        long idRead = fixture.Session.LastQueryDocumentsRead;

        // Assert
        value.ShouldBe(["1"]);
        id.ShouldBe(["0343"]);
        idRead.ShouldBeLessThan(20);
        valueRead.ShouldBe(idRead);
        (await fixture.AccessAsync("SELECT d.n AS n" + page)).ShouldBe("ordered by_n:");
        (await fixture.AccessAsync("SELECT META(d).id AS id" + page)).ShouldBe("ordered by_n:");
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - Ordered driver: EXPLAIN names the reason for the sort")]
    public async Task Explain_FewKnownDocuments_ShouldNameTheReasonAsync()
    {
        // Arrange
        await using var fixture = await CreateAsync();

        // Act
        var few = await fixture.ExplainAsync(select + "d.owner = 5 ORDER BY d.n LIMIT 2");
        var many = await fixture.ExplainAsync(select + "d.half = 1 ORDER BY d.n LIMIT 2");

        // Assert
        few.ShouldContain(node => node.Detail != null && node.Detail.Contains("sort=retained; order_reason=few_documents"));
        few.Single(node => node.Operator == "IndexSeek").Index.ShouldBe("by_owner");
        few.Single(node => node.Operator == "IndexOrderCandidate" && node.Index == "by_n").Detail.ShouldNotBeNull()
            .ShouldEndWith("; consumed=False; sort=retained; consumption_reason=few_documents");
        many.ShouldNotContain(node => node.Detail != null && node.Detail.Contains("few_documents"));
        many.Single(node => node.Operator == "IndexSeek").Index.ShouldBe("by_n");
    }

    // The sort expression hides the order from every index.
    private static string Unordered(string query) => query.Replace("ORDER BY d.owner", "ORDER BY CASE WHEN TRUE THEN d.owner ELSE NULL END")
        .Replace("ORDER BY d.tenth", "ORDER BY CASE WHEN TRUE THEN d.tenth ELSE NULL END")
        .Replace("ORDER BY d.n", "ORDER BY CASE WHEN TRUE THEN d.n ELSE NULL END");

    // 600 documents. An owner has 3 of them, a tenth 60 and a half 300. A third has 20 of each tenth.
    // The order of n is not that of the ids.
    private static async Task<DocumentAccessFixture> CreateAsync()
    {
        var fixture = await DocumentAccessFixture.CreateAsync();
        await fixture.FillAsync(600, i => $"{{\"n\":{i * 7 % 600},\"owner\":{i / 3},\"tenth\":{i % 10},\"third\":{i / 10 % 3},\"half\":{i % 2},\"same\":1}}");
        await fixture.ExecuteAsync("CREATE INDEX by_n ON items (n INCLUDE MISSING)");
        await fixture.ExecuteAsync("CREATE INDEX by_owner ON items (owner INCLUDE MISSING)");
        await fixture.ExecuteAsync("CREATE INDEX by_tenth ON items (tenth)");
        await fixture.ExecuteAsync("CREATE INDEX by_half ON items (half)");
        await fixture.ExecuteAsync("CREATE INDEX by_same ON items (same)");
        return fixture;
    }
}
