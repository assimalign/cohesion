using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Documents.Tests.TestObjects;

namespace Assimalign.Cohesion.Database.Documents.Tests;

/// <summary>
/// An <c>IN</c> condition whose list no document changes seeks an index once for each value of the list.
/// </summary>
public sealed class DocumentInAccessTests
{
    private const string query = "SELECT RAW META().id FROM items WHERE ";

    private static readonly Dictionary<string, object?> _parameters = new()
    {
        ["list"] = JsonSerializer.SerializeToElement<object[]>([2, 1, 2]),
        ["two"] = 2,
    };

    [Theory(DisplayName = "Cohesion Test [Documents] - IN: a list seeks the index once for each of its values")]
    [InlineData("a", "a IN (2, 1, 2)", "ix: IN(1,2)")]
    [InlineData("a", "a IN [2, 1]", "ix: IN(1,2)")]
    [InlineData("a", "a IN $list", "ix: IN(1,2)")]
    [InlineData("a", "a IN ($two, 1)", "ix: IN(1,2)")]
    [InlineData("a", "a IN (NULL, 2, MISSING, 1)", "ix: IN(1,2)")]
    [InlineData("a", "a IN (2, 'x', TRUE, 1, FALSE)", "ix: IN(FALSE,TRUE,1,2,'x')")]
    [InlineData("a", "a IN (1, 2) AND c = 1", "ix: IN(1,2)")]
    [InlineData("a", "a IN (1, 2) AND a > 1", "ix: IN(1,2)")]
    [InlineData("a", "a IN (1, 2, 3) AND a IN (3, 2)", "ix: IN(2,3)")]
    [InlineData("a, b", "a = 1 AND b IN (3, 2)", "ix: =1 IN(2,3)")]
    [InlineData("a, b", "b IN (3, 2) AND a = 1", "ix: =1 IN(2,3)")]
    [InlineData("a, b", "a IN (2, 1) AND b = 3", "ix: IN(1,2) =3")]
    [InlineData("a, b", "a IN (1, 2) AND b > 2", "ix: IN(1,2) >2")]
    [InlineData("a, b", "a IN (1, 2) AND b BETWEEN 2 AND 3", "ix: IN(1,2) >=2 <=3")]
    [InlineData("a, b", "a IN (1, 2) AND b IN (2, 3, 4)", "ix: IN(1,2)")]
    [InlineData("a, b", "a > 1 AND b IN (2, 3)", "ix: >1")]
    [InlineData("a, b, c", "a = 1 AND b IN (2, 3) AND c = 2", "ix: =1 IN(2,3) =2")]
    [InlineData("a, b, c", "a IN (1, 2) AND b = 2 AND c >= 2", "ix: IN(1,2) =2 >=2")]
    public async Task Execute_FixedList_ShouldSeekEachValueAsync(string keys, string predicate, string access)
    {
        // Arrange
        await using var fixture = await CreateAsync();
        var expected = await fixture.RowsAsync(query + predicate, _parameters);
        expected.ShouldNotBeEmpty();
        fixture.Session.LastQueryDocumentsRead.ShouldBe(64);

        // Act
        await fixture.ExecuteAsync($"CREATE INDEX ix ON items ({keys})");
        var rows = await fixture.RowsAsync(query + predicate, _parameters);

        // Assert
        rows.ShouldBe(expected);
        fixture.Session.LastQueryDocumentsRead.ShouldBeLessThan(64);
        (await fixture.AccessAsync(query + predicate, _parameters)).ShouldBe(access);
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - IN: a list with one value is an equality")]
    [InlineData("a", "a IN (2)", "ix: =2")]
    [InlineData("a", "a IN (2, 2.0)", "ix: =2")]
    [InlineData("a", "a IN (NULL, 2)", "ix: =2")]
    [InlineData("a", "a IN (1, 2) AND a = 2", "ix: =2")]
    [InlineData("a, b", "a IN (2) AND b IN (3, 4)", "ix: =2 IN(3,4)")]
    public async Task Execute_ListWithOneValue_ShouldSeekLikeAnEqualityAsync(string keys, string predicate, string access)
    {
        // Arrange
        await using var fixture = await CreateAsync();
        var expected = await fixture.RowsAsync(query + predicate);
        expected.ShouldNotBeEmpty();

        // Act
        await fixture.ExecuteAsync($"CREATE INDEX ix ON items ({keys})");

        // Assert
        (await fixture.RowsAsync(query + predicate)).ShouldBe(expected);
        (await fixture.AccessAsync(query + predicate)).ShouldBe(access);
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - IN: a list that no document can match reads no document")]
    [InlineData("a IN []")]
    [InlineData("a IN (NULL)")]
    [InlineData("a IN (NULL, MISSING)")]
    [InlineData("a IN [] AND b = 1")]
    [InlineData("b = 1 AND a IN [NULL]")]
    [InlineData("META().version IN []")]
    public async Task Execute_ListWithoutValues_ShouldReadNoDocumentAsync(string predicate)
    {
        // Arrange
        await using var fixture = await CreateAsync();

        // Act
        var rows = await fixture.RowsAsync(query + predicate);

        // Assert
        rows.ShouldBeEmpty();
        fixture.Session.LastQueryDocumentsRead.ShouldBe(0);
        (await fixture.AccessAsync(query + predicate)).ShouldBe("nothing");
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - IN: a condition that no seek can answer keeps the scan")]
    [InlineData("a, b", "a IN (1, [2])")]
    [InlineData("a, b", "a IN (1, {'v': 2})")]
    [InlineData("a, b", "a IN [[2]]")]
    [InlineData("a, b", "a IN ([2], NULL)")]
    [InlineData("a, b", "a NOT IN (1, 2)")]
    [InlineData("a, b", "NOT (a IN (1, 2))")]
    [InlineData("a, b", "a IN (1, 2) OR b = 1")]
    [InlineData("a, b", "a IN (b, 1)")]
    [InlineData("a, b", "a IN [b, 1]")]
    [InlineData("a, b", "1 IN (a, b)")]
    [InlineData("b", "b + 0 IN (1, 2)")]
    [InlineData("a, b", "b IN (1, 2)")]
    public async Task Execute_ListWithoutASeek_ShouldScanAsync(string keys, string predicate)
    {
        // Arrange
        await using var fixture = await CreateAsync();
        var expected = await fixture.RowsAsync(query + predicate);
        expected.ShouldNotBeEmpty();

        // Act
        await fixture.ExecuteAsync($"CREATE INDEX ix ON items ({keys})");

        // Assert
        (await fixture.RowsAsync(query + predicate)).ShouldBe(expected);
        (await fixture.AccessAsync(query + predicate)).ShouldBe("scan");
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - IN: a list of array elements finds a document once and UNNEST keeps its elements")]
    [InlineData("SELECT RAW META(d).id FROM items d WHERE ANY v IN d.tags SATISFIES v.n IN (1, 2) END", "ix: IN(1,2)")]
    [InlineData("SELECT RAW META(d).id FROM items d WHERE ANY v IN d.tags SATISFIES v.n IN (1, 2) AND v.k = 'x' END", "ix: IN(1,2)")]
    [InlineData("SELECT META(d).id AS id, v.n AS n, v.k AS k FROM items d UNNEST d.tags AS v WHERE v.n IN (1, 2)", "ix: IN(1,2)")]
    [InlineData("SELECT RAW META(d).id FROM items d WHERE EVERY v IN d.tags SATISFIES v.n IN (1, 2) END", "scan")]
    public async Task Execute_ListOfElements_ShouldMatchTheScanAsync(string statement, string access)
    {
        // Arrange
        await using var fixture = await DocumentAccessFixture.CreateAsync();
        await fixture.PutAsync("both", "{\"tags\":[{\"n\":1,\"k\":\"x\"},{\"n\":2,\"k\":\"y\"},{\"n\":1,\"k\":\"y\"}]}");
        await fixture.PutAsync("empty", "{\"tags\":[]}");
        await fixture.PutAsync("missing", "{}");
        await fixture.PutAsync("mixed", "{\"tags\":[{\"n\":3,\"k\":\"x\"},{\"n\":2,\"k\":\"x\"}]}");
        await fixture.PutAsync("other", "{\"tags\":[{\"n\":3,\"k\":\"x\"},{\"n\":null},{}]}");
        var expected = await fixture.RowsAsync(statement);
        expected.ShouldNotBeEmpty();

        // Act
        await fixture.ExecuteAsync("CREATE INDEX ix ON items (DISTINCT ARRAY v.n FOR v IN tags END)");

        // Assert
        (await fixture.RowsAsync(statement)).ShouldBe(expected);
        (await fixture.AccessAsync(statement)).ShouldBe(access);
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - IN: the cheaper of a list and an equality drives the query, and close ones intersect")]
    public async Task Execute_ListBesideAnotherIndex_ShouldChooseByCostAsync()
    {
        // Arrange: half of the documents are open, a group holds 4 and a part holds 50 of them.
        await using var fixture = await DocumentAccessFixture.CreateAsync();
        await fixture.FillAsync(400, i => $"{{\"open\":{(i % 2 == 0 ? "true" : "false")},\"group\":{i / 4},\"part\":{i / 50}}}");
        await fixture.ExecuteAsync("CREATE INDEX by_group ON items (\"group\")");
        await fixture.ExecuteAsync("CREATE INDEX by_open ON items (\"open\")");
        await fixture.ExecuteAsync("CREATE INDEX by_part ON items (part)");
        const string few = query + "\"open\" = TRUE AND \"group\" IN (3, 7)";
        const string many = query + "\"group\" = 3 AND part IN (0, 1, 2)";
        const string close = query + "\"open\" = TRUE AND part IN (3, 4)";

        // Act
        var fewRows = await fixture.RowsAsync(few);
        long fewRead = fixture.Session.LastQueryDocumentsRead;
        var manyRows = await fixture.RowsAsync(many);
        long manyRead = fixture.Session.LastQueryDocumentsRead;
        var closeRows = await fixture.RowsAsync(close);
        long closeRead = fixture.Session.LastQueryDocumentsRead;

        // Assert
        fewRows.ShouldBe(["0012", "0014", "0028", "0030"]);
        fewRead.ShouldBe(8);
        (await fixture.AccessAsync(few)).ShouldBe("by_group: IN(3,7)");
        manyRows.ShouldBe(["0012", "0013", "0014", "0015"]);
        manyRead.ShouldBe(4);
        (await fixture.AccessAsync(many)).ShouldBe("by_group: =3");
        closeRows.ShouldBe(Enumerable.Range(150, 100).Where(i => i % 2 == 0).Select(i => i.ToString("D4")));
        closeRead.ShouldBe(50);
        (await fixture.AccessAsync(close)).ShouldBe("by_part: IN(3,4) + by_open: =TRUE");
    }

    // A value costs a seek also when it finds nothing: 10 documents of a page cost less than 16 values that find 4.
    [Theory(DisplayName = "Cohesion Test [Documents] - IN: the number of documents and of values decides between indexes")]
    [InlineData("page = 1 AND \"group\" IN (3, 500, 501, 502, 503, 504, 505, 506, 507, 508, 509, 510, 511, 512, 513, 514)", "by_page: =1")]
    [InlineData("part = 0 AND \"group\" IN (0, 1, 2, 3, 4, 5, 6, 107, 108, 109, 110, 111, 112, 113, 114, 115, 116)", "by_group: IN(0,1,2,3,4,5,6,107,108,109,110,111,112,113,114,115,116)")]
    [InlineData("part = 3 AND page IN (12, 13, 14, 15, 16, 17, 18, 19)", "by_part: =3 + by_page: IN(12,13,14,15,16,17,18,19)")]
    [InlineData("size = 1 AND kind IN (1, 2)", "with_kind: IN(1,2) =1")]
    public async Task Plan_ListBesideAnotherIndex_ShouldCountDocumentsAndValuesAsync(string predicate, string access)
    {
        // Arrange: a group holds 4, a page 10 and a part 50 documents. 10 have the size 1, and 8 of these are of kind 1 or 2.
        await using var fixture = await DocumentAccessFixture.CreateAsync();
        await fixture.FillAsync(400, i => $"{{\"group\":{i / 4},\"page\":{i / 10},\"part\":{i / 50},\"size\":{(i < 10 ? 1 : 0)},\"kind\":{(i < 8 ? i % 2 + 1 : 3)}}}");
        await fixture.ExecuteAsync("CREATE INDEX by_group ON items (\"group\")");
        await fixture.ExecuteAsync("CREATE INDEX by_page ON items (page)");
        await fixture.ExecuteAsync("CREATE INDEX by_part ON items (part)");
        await fixture.ExecuteAsync("CREATE INDEX by_size ON items (size)");
        await fixture.ExecuteAsync("CREATE INDEX with_kind ON items (kind, size)");
        var expected = await fixture.RowsAsync($"{query}({predicate}) OR FALSE");

        // Act
        var rows = await fixture.RowsAsync(query + predicate);

        // Assert
        rows.ShouldNotBeEmpty();
        rows.ShouldBe(expected);
        (await fixture.AccessAsync(query + predicate)).ShouldBe(access);
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - IN: UPDATE, DELETE and the source of MERGE read only the documents of the list")]
    public async Task Execute_WriteWithAList_ShouldReadOnlyItsDocumentsAsync()
    {
        // Arrange
        await using var fixture = await DocumentAccessFixture.CreateAsync();
        await fixture.Session.CreateCollectionAsync("copies", CancellationToken.None);
        await fixture.FillAsync(100, i => $"{{\"n\":{i}}}");
        await fixture.ExecuteAsync("CREATE INDEX ix ON items (n)");

        // Act
        long updated = await fixture.ExecuteAsync("UPDATE items SET marked = TRUE WHERE n IN (5, 6, 500)");
        long updateRead = fixture.Session.LastQueryDocumentsRead;
        long deleted = await fixture.ExecuteAsync("DELETE FROM items WHERE n IN (7, 8, 9)");
        long deleteRead = fixture.Session.LastQueryDocumentsRead;
        long merged = await fixture.ExecuteAsync("MERGE INTO copies t USING (SELECT META(i).id AS id, i.n AS n FROM items i WHERE i.n IN (5, 7, 10)) AS s " +
            "ON KEY s.id WHEN NOT MATCHED THEN INSERT {n: s.n}");

        // Assert
        updated.ShouldBe(2);
        updateRead.ShouldBe(2);
        deleted.ShouldBe(3);
        deleteRead.ShouldBe(3);
        merged.ShouldBe(2);
        (await fixture.RowsAsync("SELECT RAW META().id FROM items WHERE marked = TRUE")).ShouldBe(["0005", "0006"]);
        (await fixture.RowsAsync("SELECT RAW META().id FROM copies")).ShouldBe(["0005", "0010"]);
        (await fixture.RowsAsync("SELECT RAW COUNT(*) FROM items")).ShouldBe(["97"]);
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - IN: a transaction finds its own writes and not those of others")]
    public async Task Execute_ListInATransaction_ShouldSeeItsSnapshotAsync()
    {
        // Arrange
        await using var fixture = await DocumentAccessFixture.CreateAsync();
        await fixture.FillAsync(20, i => $"{{\"n\":{i}}}");
        await fixture.ExecuteAsync("CREATE INDEX ix ON items (n)");
        await using var other = await fixture.Database.CreateSessionAsync(CancellationToken.None);
        const string statement = query + "n IN (3, 4, 40)";
        await using var transaction = await fixture.Session.BeginTransactionAsync(cancellationToken: CancellationToken.None);
        await fixture.PutAsync("0003", "{\"n\":30}");
        await fixture.PutAsync("new", "{\"n\":40}");

        // Act
        var own = await fixture.RowsAsync(statement);
        var others = await fixture.RowsAsync(statement, session: other);
        await transaction.RollbackAsync(CancellationToken.None);
        var after = await fixture.RowsAsync(statement);

        // Assert
        own.ShouldBe(["0004", "new"]);
        others.ShouldBe(["0003", "0004"]);
        after.ShouldBe(["0003", "0004"]);
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - IN: a long list finds the same documents whether its values lie close together or far apart")]
    [InlineData(1)]
    [InlineData(5)]
    [InlineData(300)]
    public async Task Execute_LongList_ShouldMatchTheScanAsync(int distance)
    {
        // Arrange
        await using var fixture = await DocumentAccessFixture.CreateAsync();
        await fixture.FillAsync(600, i => $"{{\"n\":{i % 300},\"keep\":{(i % 3 == 0 ? "true" : "false")}}}");
        var parameters = new Dictionary<string, object?>
        {
            ["list"] = JsonSerializer.SerializeToElement(Enumerable.Range(0, 200).Select(i => 299 - i * distance)),
        };
        var expected = await fixture.RowsAsync(query + "n IN $list AND keep = TRUE", parameters);
        fixture.Session.LastQueryDocumentsRead.ShouldBe(600);

        // Act
        await fixture.ExecuteAsync("CREATE INDEX ix ON items (n)");
        var rows = await fixture.RowsAsync(query + "n IN $list AND keep = TRUE", parameters);

        // Assert
        rows.ShouldBe(expected);
        fixture.Session.LastQueryDocumentsRead.ShouldBe(distance == 1 ? 400 : distance == 5 ? 120 : 2);
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - IN: EXPLAIN shows the number of values and how the rows are estimated")]
    public async Task Explain_List_ShouldShowValuesAndEstimateAsync()
    {
        // Arrange
        await using var fixture = await DocumentAccessFixture.CreateAsync();
        await fixture.FillAsync(400, i => $"{{\"a\":{i / 4},\"b\":{i % 4}}}");
        await fixture.ExecuteAsync("CREATE INDEX ix ON items (a, b)");
        string forty = string.Join(", ", Enumerable.Range(0, 40));

        // Act
        var few = (await fixture.ExplainAsync(query + "a IN (3, 5, 1000) AND b >= 1")).Single(node => node.Operator == "IndexSeek");
        var after = (await fixture.ExplainAsync(query + "a = 3 AND b IN (1, 2)")).Single(node => node.Operator == "IndexSeek");
        var many = (await fixture.ExplainAsync(query + $"a IN ({forty})")).Single(node => node.Operator == "IndexSeek");

        // Assert
        few.EstimatedRows.ShouldBe(6);
        few.Detail.ShouldNotBeNull().ShouldStartWith("a IN (3 values) AND b >= 1; estimate_kind=exact_index_entries; ", Case.Sensitive);
        after.EstimatedRows.ShouldBe(2);
        after.Detail.ShouldNotBeNull().ShouldStartWith("a = 3 AND b IN (2 values); estimate_kind=exact_index_entries; ", Case.Sensitive);
        many.EstimatedRows.ShouldBe(160);
        many.Detail.ShouldNotBeNull().ShouldStartWith("a IN (40 values); estimate_kind=sampled; ", Case.Sensitive);
        fixture.Session.LastQueryDocumentsRead.ShouldBe(0);
    }

    // 64 documents: every pair of a and b, a being one of eight values and b being 1 to 4, twice with c 1 and 2.
    private static async Task<DocumentAccessFixture> CreateAsync()
    {
        string[] values = ["", "\"a\":null,", "\"a\":1,", "\"a\":2,", "\"a\":3.0,", "\"a\":\"x\",", "\"a\":true,", "\"a\":[2],"];
        var fixture = await DocumentAccessFixture.CreateAsync();
        await fixture.FillAsync(64, i => $"{{{values[i % 8]}\"b\":{i / 8 % 4 + 1},\"c\":{i / 32 + 1}}}");
        return fixture;
    }
}
