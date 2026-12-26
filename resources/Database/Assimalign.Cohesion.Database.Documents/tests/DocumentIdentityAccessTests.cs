using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Documents.Tests.TestObjects;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Documents.Tests;

/// <summary>
/// A condition that names the documents by <c>META().id</c> reads these documents and no others.
/// </summary>
public sealed class DocumentIdentityAccessTests
{
    // The projection names a field that no document has, so that the documents are read.
    private const string query = "SELECT RAW IFMISSING(d.none, META(d).id) FROM items d WHERE ";

    private static readonly Dictionary<string, object?> _parameters = new()
    {
        ["id"] = "b",
        ["ids"] = JsonSerializer.SerializeToElement<object?[]>(["d", "a", "d", 1, null, "z"]),
        ["none"] = JsonSerializer.SerializeToElement(Array.Empty<string>()),
    };

    [Theory(DisplayName = "Cohesion Test [Documents] - Identity: the documents that an index finds arrive in the order of their ids")]
    [InlineData("d.n > 0", "by_n: >0")]
    [InlineData("d.n IN [1, 2, 3, 4]", "by_n: IN(1,2,3,4)")]
    [InlineData("SEARCH(d.words, 'red')", "search beside scan")]
    [InlineData("GEO_WITHIN_DISTANCE(d.place, {type:'Point',coordinates:[0,0]}, 1000000)", "DocumentSpatialRangePath")]
    [InlineData("PLANAR_WITHIN_CIRCLE(d.p, [0,0], 10)", "DocumentSpatialRangePath")]
    public async Task Execute_IndexFindsDocuments_ShouldReturnThemInTheOrderOfTheirIdsAsync(string predicate, string access)
    {
        // Arrange: neither their numbers nor their places have the order of the ids, in which "B" is before "a".
        await using var fixture = await DocumentAccessFixture.CreateAsync();
        await fixture.FillAsync(40, _ => "{}");
        string[] ids = ["c", "a", "B", "d"];
        for (int i = 1; i <= ids.Length; i++)
        {
            await fixture.PutAsync(ids[i - 1], $"{{\"n\":{i},\"words\":\"red\",\"place\":{{\"type\":\"Point\",\"coordinates\":[{i},{i}]}},\"p\":[{i},{i}]}}");
        }
        await fixture.ExecuteAsync("CREATE INDEX by_n ON items (n)");
        await fixture.ExecuteAsync("CREATE INDEX by_words ON items (words) USING FTS");
        await fixture.ExecuteAsync("CREATE INDEX by_place ON items (place) USING GEO");
        await fixture.ExecuteAsync("CREATE INDEX by_p ON items (p) USING PLANAR");

        // Act
        var rows = await fixture.RowsAsync(query + predicate);

        // Assert
        rows.ShouldBe(["B", "a", "c", "d"]);
        fixture.Session.LastQueryDocumentsRead.ShouldBe(4);
        (await fixture.AccessAsync(query + predicate)).ShouldBe(access);
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - Identity: a condition on META().id reads only the named documents")]
    [InlineData("META(d).id = 'b'", "ids b")]
    [InlineData("'b' = META(d).id", "ids b")]
    [InlineData("META().id = $id", "ids b")]
    [InlineData("META(d).id = 'z'", "ids z")]
    [InlineData("META(d).id IN ('c', 'a', 'c')", "ids a,c")]
    [InlineData("META(d).id IN ['c', $id]", "ids b,c")]
    [InlineData("META(d).id IN $ids", "ids a,d,z")]
    [InlineData("META(d).id IN ('b', 2, TRUE, NULL, MISSING, ['a'])", "ids b")]
    [InlineData("META(d).id = 'b' AND d.n = 2", "ids b")]
    [InlineData("d.n >= 2 AND META(d).id IN ('a', 'b', 'c') AND d.n < 3", "ids a,b,c")]
    [InlineData("META(d).id IN ('a', 'b', 'c') AND META(d).id IN ('b', 'z')", "ids b,z")]
    [InlineData("META(d).id IN ('a', 'b') AND META(d).id = 'b'", "ids b")]
    [InlineData("META(d).id >= 'b' AND META(d).id IN ('a', 'b', 'c')", "ids b,c")]
    public async Task Execute_NamedDocuments_ShouldReadOnlyTheseAsync(string predicate, string access)
    {
        // Arrange
        await using var fixture = await CreateAsync();
        var expected = await fixture.RowsAsync($"{query}({predicate}) OR FALSE", _parameters);
        fixture.Session.LastQueryDocumentsRead.ShouldBe(4);

        // Act
        var rows = await fixture.RowsAsync(query + predicate, _parameters);

        // Assert
        rows.ShouldBe(expected);
        fixture.Session.LastQueryDocumentsRead.ShouldBeLessThan(4);
        fixture.Session.LastQueryKeyLookups.ShouldBe(access.Count(character => character == ',') + 1);
        (await fixture.AccessAsync(query + predicate, _parameters)).ShouldBe(access);
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - Identity: a value that is no string names no document")]
    [InlineData("META(d).id = 2")]
    [InlineData("META(d).id = NULL")]
    [InlineData("META(d).id = MISSING")]
    [InlineData("META(d).id = ['b']")]
    [InlineData("META(d).id = 'b' AND META(d).id = 2")]
    [InlineData("META(d).id IN (2, NULL, ['b'])")]
    [InlineData("META(d).id IN []")]
    [InlineData("META(d).id IN $none")]
    [InlineData("d.n = 2 AND META(d).id IN $none")]
    public async Task Execute_ValueThatIsNoString_ShouldReadNothingAsync(string predicate)
    {
        // Arrange
        await using var fixture = await CreateAsync();

        // Act
        var rows = await fixture.RowsAsync(query + predicate, _parameters);

        // Assert
        rows.ShouldBeEmpty();
        fixture.Session.LastQueryDocumentsRead.ShouldBe(0);
        (await fixture.AccessAsync(query + predicate, _parameters)).ShouldBe("nothing");
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - Identity: a condition that neither names the documents nor limits their ids keeps the scan")]
    [InlineData("META(d).id = 'b' OR d.n = 3")]
    [InlineData("NOT (META(d).id = 'b')")]
    [InlineData("META(d).id != 'b'")]
    [InlineData("META(d).id NOT IN ('b', 'c')")]
    [InlineData("META(d).id >= 'b' OR d.n = 1")]
    [InlineData("NOT (META(d).id < 'b')")]
    [InlineData("META(d).id NOT BETWEEN 'b' AND 'c'")]
    [InlineData("META(d).id >= d.self")]
    [InlineData("META(d).id = d.self")]
    [InlineData("META(d).id IN (d.self, 'a')")]
    [InlineData("CONCAT(META(d).id, '') = 'b'")]
    [InlineData("(META(d).id = 'b') = TRUE")]
    public async Task Execute_ConditionWithoutNames_ShouldScanAsync(string predicate)
    {
        // Arrange
        await using var fixture = await CreateAsync();

        // Act
        var rows = await fixture.RowsAsync(query + predicate, _parameters);

        // Assert
        rows.ShouldNotBeEmpty();
        fixture.Session.LastQueryDocumentsRead.ShouldBe(4);
        (await fixture.AccessAsync(query + predicate, _parameters)).ShouldBe("scan");
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - Identity: a condition on META().version keeps the scan")]
    public async Task Execute_ConditionOnTheVersion_ShouldScanAsync()
    {
        // Arrange
        await using var fixture = await CreateAsync();
        string version = (await fixture.RowsAsync("SELECT RAW META(d).version FROM items d WHERE META(d).id = 'b'")).Single();

        // Act
        var rows = await fixture.RowsAsync(query + "META(d).version = " + version);

        // Assert
        rows.ShouldContain("b");
        fixture.Session.LastQueryDocumentsRead.ShouldBe(4);
        (await fixture.AccessAsync(query + "META(d).version = " + version)).ShouldBe("scan");
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - Identity: the id of another source names no document of this one")]
    [InlineData("SELECT RAW META(u).id FROM items u WHERE EXISTS (SELECT RAW 1 FROM items d WHERE META(u).id = 'b' AND d.n = 3)", new[] { "b" })]
    [InlineData("SELECT RAW META(d).id FROM items d JOIN items o ON META(o).id = d.self WHERE META(o).id = 'c'", new[] { "b", "c" })]
    public async Task Execute_IdOfAnotherSource_ShouldNotNameADocumentAsync(string statement, string[] expected)
    {
        // Arrange
        await using var fixture = await CreateAsync();

        // Act
        var rows = await fixture.RowsAsync(statement);

        // Assert
        rows.ShouldBe(expected);
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - Identity: the same id in another collection is another document")]
    public async Task Execute_IdInTwoCollections_ShouldReadItsOwnCollectionAsync()
    {
        // Arrange
        await using var fixture = await CreateAsync();
        var others = await fixture.Session.CreateCollectionAsync("others", CancellationToken.None);
        await fixture.PutAsync(others, "b", "{\"n\":20}");
        await fixture.PutAsync(others, "x", "{\"n\":30}");

        // Act
        var own = await fixture.RowsAsync("SELECT RAW d.n FROM others d WHERE META(d).id IN ('a', 'b', 'x')");
        var joined = await fixture.RowsAsync("SELECT d.n AS n, o.n AS m FROM items d JOIN others o ON META(o).id = META(d).id WHERE META(d).id IN ('b', 'c')");

        // Assert
        own.ShouldBe(["20", "30"]);
        joined.ShouldBe(["2 20"]);
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - Identity: a transaction reads its own version of a named document")]
    public async Task Execute_IdInATransaction_ShouldSeeItsSnapshotAsync()
    {
        // Arrange
        await using var fixture = await CreateAsync();
        await using var other = await fixture.Database.CreateSessionAsync(CancellationToken.None);
        const string statement = "SELECT META(d).id AS id, d.n AS n FROM items d WHERE META(d).id IN ('a', 'b', 'new')";
        await using var transaction = await fixture.Session.BeginTransactionAsync(IsolationLevel.Snapshot, CancellationToken.None);
        await fixture.PutAsync("a", "{\"n\":10}");
        await fixture.PutAsync("new", "{\"n\":50}");
        await fixture.Items.DeleteAsync(fixture.Session, "b", cancellationToken: CancellationToken.None);

        // Act
        var own = await fixture.RowsAsync(statement);
        var others = await fixture.RowsAsync(statement, session: other);
        await transaction.CommitAsync(CancellationToken.None);
        var after = await fixture.RowsAsync(statement, session: other);

        // Assert
        own.ShouldBe(["a 10", "new 50"]);
        others.ShouldBe(["a 1", "b 2"]);
        after.ShouldBe(["a 10", "new 50"]);
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - Identity: UPDATE and DELETE read and change only the named documents")]
    public async Task Execute_WriteToNamedDocuments_ShouldReadOnlyTheseAsync()
    {
        // Arrange
        await using var fixture = await CreateAsync();

        // Act
        long updated = await fixture.ExecuteAsync("UPDATE items SET n = n * 10 WHERE META().id = 'b'");
        long updateRead = fixture.Session.LastQueryDocumentsRead;
        long deleted = await fixture.ExecuteAsync("DELETE FROM items WHERE META().id IN $ids AND n > 1", _parameters);
        long deleteRead = fixture.Session.LastQueryDocumentsRead;

        // Assert
        updated.ShouldBe(1);
        updateRead.ShouldBe(1);
        deleted.ShouldBe(1);
        deleteRead.ShouldBe(2);
        (await fixture.RowsAsync("SELECT META(d).id AS id, d.n AS n FROM items d")).ShouldBe(["a 1", "b 20", "c 3"]);
        (await fixture.AccessAsync("DELETE FROM items WHERE META().id IN $ids AND n > 1", _parameters)).ShouldBe("ids a,d,z");
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - Identity: a named document that another transaction changed is a write conflict")]
    public async Task Execute_UpdateOfAChangedDocument_ShouldReportTheConflictAsync()
    {
        // Arrange
        await using var fixture = await CreateAsync();
        await using var other = await fixture.Database.CreateSessionAsync(CancellationToken.None);
        await using var transaction = await fixture.Session.BeginTransactionAsync(IsolationLevel.Snapshot, CancellationToken.None);
        (await fixture.RowsAsync(query + "META(d).id = 'b'")).ShouldBe(["b"]);
        await other.ExecuteAsync("UPDATE items SET n = 20 WHERE META().id = 'b'", cancellationToken: CancellationToken.None);

        // Act
        var conflict = await Should.ThrowAsync<DatabaseTransactionAbortedException>(async () =>
            await fixture.ExecuteAsync("UPDATE items SET n = 30 WHERE META().id = 'b'"));

        // Assert
        conflict.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CD04102");
        await transaction.RollbackAsync(CancellationToken.None);
        (await fixture.RowsAsync("SELECT RAW n FROM items WHERE META().id = 'b'")).ShouldBe(["20"]);
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - Identity: a long list of ids finds every document once in the order of the ids")]
    public async Task Execute_ManyIds_ShouldFindEachDocumentOnceAsync()
    {
        // Arrange: every second id has a document.
        await using var fixture = await DocumentAccessFixture.CreateAsync();
        await fixture.FillAsync(1300, i => $"{{\"n\":{i}}}");
        await fixture.ExecuteAsync("DELETE FROM items WHERE n % 2 = 1");
        var ids = Enumerable.Range(0, 2600).Select(i => (2599 - i).ToString("D4")).ToArray();
        var parameters = new Dictionary<string, object?> { ["ids"] = JsonSerializer.SerializeToElement(ids.Concat(ids)) };

        // Act
        var rows = await fixture.RowsAsync(query + "META(d).id IN $ids", parameters);

        // Assert
        rows.ShouldBe(Enumerable.Range(0, 650).Select(i => (i * 2).ToString("D4")));
        fixture.Session.LastQueryKeyLookups.ShouldBe(2600);
        fixture.Session.LastQueryDocumentsRead.ShouldBe(650);
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - Identity: a complete page looks up no further ids")]
    [InlineData("LIMIT 2", new[] { "0000", "0002" }, 3)]
    [InlineData("OFFSET 1 LIMIT 1", new[] { "0002" }, 3)]
    [InlineData("ORDER BY META(d).id LIMIT 1", new[] { "0000" }, 1)]
    [InlineData("ORDER BY META(d).id DESC LIMIT 2", new[] { "0098", "0096" }, 4)]
    [InlineData("ORDER BY d.n DESC LIMIT 1", new[] { "0098" }, 100)]
    public async Task Execute_PageOfNamedDocuments_ShouldStopLookingUpAsync(string page, string[] expected, long lookups)
    {
        // Arrange: every second id has a document.
        await using var fixture = await DocumentAccessFixture.CreateAsync();
        await fixture.FillAsync(200, i => $"{{\"n\":{i}}}");
        await fixture.ExecuteAsync("DELETE FROM items WHERE n % 2 = 1");
        var parameters = new Dictionary<string, object?> { ["ids"] = JsonSerializer.SerializeToElement(Enumerable.Range(0, 100).Select(i => i.ToString("D4"))) };

        // Act
        var rows = await fixture.RowsAsync(query + "META(d).id IN $ids " + page, parameters);

        // Assert
        rows.ShouldBe(expected);
        fixture.Session.LastQueryKeyLookups.ShouldBe(lookups);
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - Identity: an index that finds fewer documents than the ids name is used instead")]
    public async Task Execute_IdsBesideAnIndex_ShouldChooseByCostAsync()
    {
        // Arrange
        await using var fixture = await DocumentAccessFixture.CreateAsync();
        await fixture.FillAsync(200, i => $"{{\"rare\":{i / 2},\"broad\":{i / 100}}}");
        await fixture.ExecuteAsync("CREATE INDEX by_broad ON items (broad)");
        await fixture.ExecuteAsync("CREATE INDEX by_rare ON items (rare)");
        const string ids = "META(d).id IN ('0004', '0005', '0006', '0107')";

        // Act
        var rare = await fixture.RowsAsync(query + ids + " AND d.rare = 2");
        long rareRead = fixture.Session.LastQueryDocumentsRead;
        var broad = await fixture.RowsAsync(query + ids + " AND d.broad = 0");
        long broadRead = fixture.Session.LastQueryDocumentsRead;

        // Assert: two ids and two index entries cost the same, and the ids win.
        rare.ShouldBe(["0004", "0005"]);
        rareRead.ShouldBe(2);
        (await fixture.AccessAsync(query + ids + " AND d.rare = 2")).ShouldBe("by_rare: =2");
        broad.ShouldBe(["0004", "0005", "0006"]);
        broadRead.ShouldBe(4);
        (await fixture.AccessAsync(query + ids + " AND d.broad = 0")).ShouldBe("ids 0004,0005,0006,0107");
        (await fixture.AccessAsync(query + "META(d).id IN ('0004', '0006') AND d.rare = 2")).ShouldBe("ids 0004,0006");
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - Identity: one id is used without a look at the indexes")]
    [InlineData("META(d).id = '0004' AND d.rare = 2", "ids 0004", 0)]
    [InlineData("META(d).id = 4 AND d.rare = 2", "nothing", 0)]
    [InlineData("META(d).id IN ('0004', '0006') AND d.rare = 2", "ids 0004,0006", 1)]
    public async Task Plan_OneIdBesideAnIndex_ShouldNotCountTheIndexAsync(string predicate, string access, long counted)
    {
        // Arrange
        await using var fixture = await DocumentAccessFixture.CreateAsync();
        await fixture.FillAsync(200, i => $"{{\"rare\":{i / 2}}}");
        await fixture.ExecuteAsync("CREATE INDEX by_rare ON items (rare)");
        long before = fixture.Database.Catalog.IndexRangesCounted;

        // Act
        var chosen = await fixture.AccessAsync(query + predicate);

        // Assert
        chosen.ShouldBe(access);
        (fixture.Database.Catalog.IndexRangesCounted - before).ShouldBe(counted);
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - Identity: named documents compose with the other clauses")]
    [InlineData("SELECT META(d).id AS id, t AS t FROM items d UNNEST d.tags AS t WHERE META(d).id IN ('b', 'c')", new[] { "b 1", "b 2", "c 1" })]
    [InlineData("SELECT d.self AS s, COUNT(*) AS n FROM items d WHERE META(d).id IN ('a', 'b', 'c') GROUP BY d.self", new[] { "a 1", "c 2" })]
    [InlineData("SELECT RAW META(d).id FROM items d WHERE META(d).id IN ('a', 'b', 'c') ORDER BY d.n DESC LIMIT 2", new[] { "c", "b" })]
    [InlineData("SELECT RAW META(d).id FROM items d WHERE META(d).id IN ('a', 'b', 'c') ORDER BY META(d).id OFFSET 1 LIMIT 1", new[] { "b" })]
    [InlineData("SELECT RAW META(d).id FROM items d WHERE META(d).id = 'a' UNION ALL SELECT RAW META(d).id FROM items d WHERE META(d).id = 'c'", new[] { "a", "c" })]
    [InlineData("SELECT DISTINCT RAW d.self FROM items d WHERE META(d).id IN ('b', 'c')", new[] { "c" })]
    public async Task Execute_NamedDocumentsWithOtherClauses_ShouldComposeAsync(string statement, string[] expected)
    {
        // Arrange
        await using var fixture = await CreateAsync();

        // Act
        var rows = await fixture.RowsAsync(statement);

        // Assert
        rows.ShouldBe(expected);
        fixture.Session.LastQueryDocumentsRead.ShouldBeLessThan(4);
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - Identity: EXPLAIN shows the lookup and the number of ids")]
    public async Task Explain_NamedDocuments_ShouldShowTheLookupAsync()
    {
        // Arrange
        await using var fixture = await CreateAsync();

        // Act
        var named = await fixture.ExplainAsync(query + "META(d).id IN ('b', 'c', 'b')");
        var ordered = await fixture.ExplainAsync(query + "META(d).id = 'b' ORDER BY d.n");
        var delete = await fixture.ExplainAsync("DELETE FROM items WHERE META().id = 'b'");

        // Assert
        var lookup = named.Single(node => node.Operator == "KeyLookup");
        lookup.Detail.ShouldBe("ids=2");
        lookup.EstimatedRows.ShouldBe(2);
        named.ShouldNotContain(node => node.Operator == "CollectionScan");
        ordered.Single(node => node.Operator == "KeyLookup").Detail.ShouldBe("ids=1; order_eligible=False; order_reason=key_lookup");
        delete.Single(node => node.Operator == "KeyLookup").Detail.ShouldBe("ids=1");
    }

    private static async Task<DocumentAccessFixture> CreateAsync()
    {
        var fixture = await DocumentAccessFixture.CreateAsync();
        await fixture.PutAsync("a", "{\"n\":1,\"self\":\"a\",\"tags\":[]}");
        await fixture.PutAsync("b", "{\"n\":2,\"self\":\"c\",\"tags\":[1,2]}");
        await fixture.PutAsync("c", "{\"n\":3,\"self\":\"c\",\"tags\":[1]}");
        await fixture.PutAsync("d", "{\"n\":4,\"self\":\"x\"}");
        return fixture;
    }
}
