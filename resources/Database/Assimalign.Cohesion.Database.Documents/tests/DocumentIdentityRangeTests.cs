using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Documents.Tests.TestObjects;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Documents.Tests;

/// <summary>
/// A condition that limits <c>META().id</c> on one side or on both reads this part of the collection and
/// no other documents.
/// </summary>
public sealed class DocumentIdentityRangeTests
{
    // The projection names a field that no document has, so that the documents are read.
    private const string query = "SELECT RAW IFMISSING(d.none, META(d).id) FROM items d WHERE ";

    private static readonly Dictionary<string, object?> _parameters = new() { ["low"] = "b", ["high"] = "c", ["number"] = 2 };

    [Theory(DisplayName = "Cohesion Test [Documents] - Id range: a comparison with a text reads only the documents of the range")]
    [InlineData("META(d).id >= 'b'", "scan in >='b'", 4)]
    [InlineData("META(d).id > 'b'", "scan in >'b'", 3)]
    [InlineData("META(d).id < 'c'", "scan in <'c'", 2)]
    [InlineData("META(d).id <= 'c'", "scan in <='c'", 3)]
    [InlineData("'b' <= META(d).id", "scan in >='b'", 4)]
    [InlineData("'b' < META(d).id", "scan in >'b'", 3)]
    [InlineData("'c' > META().id", "scan in <'c'", 2)]
    [InlineData("'c' >= META().id", "scan in <='c'", 3)]
    [InlineData("META(d).id BETWEEN 'b' AND 'c'", "scan in >='b' <='c'", 2)]
    [InlineData("META(d).id BETWEEN $low AND $high", "scan in >='b' <='c'", 2)]
    [InlineData("META(d).id >= 'b' AND META(d).id < 'd'", "scan in >='b' <'d'", 2)]
    [InlineData("META(d).id >= 'a' AND META(d).id >= 'c' AND META(d).id <= 'e' AND META(d).id < 'e'", "scan in >='c' <'e'", 2)]
    [InlineData("META(d).id > 'b' AND META(d).id >= 'b'", "scan in >'b'", 3)]
    [InlineData("d.n >= 2 AND (d.n < 5 AND META(d).id > 'bb')", "scan in >'bb'", 3)]
    [InlineData("META(d).id > 'b' AND META(d).id != 'd'", "scan in >'b'", 3)]
    [InlineData("META(d).id >= ''", "scan in >=''", 5)]
    [InlineData("META(d).id >= 'c' AND META(d).id < 'b'", "scan in >='c' <'b'", 0)]
    [InlineData("META(d).id BETWEEN NULL AND 'b'", "scan in <='b'", 2)]
    [InlineData("META(d).id > $number AND META(d).id < 'b'", "scan in <'b'", 1)]
    [InlineData("META(d).id > 1", "scan", 5)]
    [InlineData("META(d).id IN ('a', 'b', 'c', 'd') AND META(d).id >= 'b' AND META(d).id < 'd'", "ids b,c", 2)]
    [InlineData("META(d).id = 'a' AND META(d).id > 'b'", "nothing", 0)]
    public async Task Execute_RangeOfIds_ShouldReadOnlyItsDocumentsAsync(string predicate, string access, long documentsRead)
    {
        // Arrange
        await using var fixture = await CreateAsync();
        var expected = await fixture.RowsAsync($"{query}({predicate}) OR FALSE", _parameters);
        fixture.Session.LastQueryDocumentsRead.ShouldBe(5);

        // Act
        var rows = await fixture.RowsAsync(query + predicate, _parameters);

        // Assert
        rows.ShouldBe(expected);
        fixture.Session.LastQueryDocumentsRead.ShouldBe(documentsRead);
        (await fixture.AccessAsync(query + predicate, _parameters)).ShouldBe(access);
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - Id range: a page in the order of the ids begins at an end of the range and stops")]
    [InlineData("WHERE META(d).id > 'a' ORDER BY META(d).id LIMIT 2", new[] { "b", "c" }, 2)]
    [InlineData("WHERE META(d).id < 'd' ORDER BY META(d).id DESC LIMIT 2", new[] { "c", "b" }, 2)]
    [InlineData("WHERE META(d).id <= 'd' ORDER BY META(d).id DESC OFFSET 1 LIMIT 1", new[] { "c" }, 2)]
    [InlineData("ORDER BY META(d).id DESC LIMIT 1", new[] { "e" }, 1)]
    [InlineData("WHERE META(d).id >= 'b' LIMIT 1", new[] { "b" }, 1)]
    [InlineData("WHERE META(d).id BETWEEN 'b' AND 'd' AND d.n != 3 ORDER BY META(d).id DESC", new[] { "d", "b" }, 3)]
    public async Task Execute_PageOfARange_ShouldStopAfterThePageAsync(string clauses, string[] expected, long documentsRead)
    {
        // Arrange
        await using var fixture = await CreateAsync();

        // Act
        var rows = await fixture.RowsAsync("SELECT RAW IFMISSING(d.none, META(d).id) FROM items d " + clauses);

        // Assert
        rows.ShouldBe(expected);
        fixture.Session.LastQueryDocumentsRead.ShouldBe(documentsRead);
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - Id range: a long range arrives complete in both directions")]
    [InlineData("", 100)]
    [InlineData(" DESC", 899)]
    public async Task Execute_LongRange_ShouldArriveInOrderAsync(string direction, int first)
    {
        // Arrange
        await using var fixture = await DocumentAccessFixture.CreateAsync();
        await fixture.FillAsync(1000, i => $"{{\"n\":{i}}}");
        int step = first == 100 ? 1 : -1;

        // Act
        var rows = await fixture.RowsAsync(query + "META(d).id >= '0100' AND META(d).id < '0900' ORDER BY META(d).id" + direction);

        // Assert
        rows.ShouldBe(Enumerable.Range(0, 800).Select(i => (first + i * step).ToString("D4")));
        fixture.Session.LastQueryDocumentsRead.ShouldBe(800);
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - Id range: the shorter of a range and an index is read, and the index leaves other ids out")]
    [InlineData("META(d).id < '0010' AND d.broad = 0", "scan in <'0010'", 10, 5)]
    [InlineData("META(d).id < '0200' AND d.rare = 3", "by_rare: =3 in <'0200'", 4, 4)]
    [InlineData("META(d).id < '0014' AND d.rare = 3", "by_rare: =3 in <'0014'", 2, 2)]
    [InlineData("META(d).id > '0012' AND d.rare = 3", "by_rare: =3 in >'0012'", 3, 3)]
    [InlineData("META(d).id < '0004' AND d.rare = 3", "scan in <'0004'", 4, 0)]
    [InlineData("META(d).id < '0300' AND d.ten = 3 AND d.eight = 3", "by_ten: =3 + by_eight: =3 in <'0300'", 8, 8)]
    [InlineData("META(d).id < '0300' AND d.rare IN (3, 80)", "by_rare: IN(3,80) in <'0300'", 4, 4)]
    public async Task Execute_RangeBesideAnIndex_ShouldReadTheShorterOneAsync(string predicate, string access, long documentsRead, int found)
    {
        // Arrange
        await using var fixture = await DocumentAccessFixture.CreateAsync();
        await fixture.FillAsync(400, i => $"{{\"rare\":{i / 4},\"broad\":{i % 2},\"ten\":{i % 10},\"eight\":{i % 8}}}");
        foreach (string key in new[] { "rare", "broad", "ten", "eight" }) { await fixture.ExecuteAsync($"CREATE INDEX by_{key} ON items ({key})"); }
        var expected = await fixture.RowsAsync($"{query}({predicate}) OR FALSE");

        // Act
        var rows = await fixture.RowsAsync(query + predicate);

        // Assert
        rows.ShouldBe(expected);
        rows.Count.ShouldBe(found);
        fixture.Session.LastQueryDocumentsRead.ShouldBe(documentsRead);
        (await fixture.AccessAsync(query + predicate)).ShouldBe(access);
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - Id range: an index that delivers the order leaves other ids out before it reads their documents")]
    public async Task Execute_OrderedIndexWithARange_ShouldSkipOtherIdsAsync()
    {
        // Arrange
        await using var fixture = await DocumentAccessFixture.CreateAsync();
        await fixture.FillAsync(1000, i => $"{{\"n\":{i}}}");
        await fixture.ExecuteAsync("CREATE INDEX by_n ON items (n)");
        const string page = query + "META(d).id < '0700' AND d.n >= 0 ORDER BY d.n DESC LIMIT 3";

        // Act
        var rows = await fixture.RowsAsync(page);

        // Assert
        rows.ShouldBe(["0699", "0698", "0697"]);
        fixture.Session.LastQueryDocumentsRead.ShouldBe(3);
        (await fixture.AccessAsync(page)).ShouldBe("ordered by_n: >=0 in <'0700'");
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - Id range: a search and the nearest documents leave other ids out before they read them")]
    [InlineData("CREATE INDEX by_x ON items (w) USING FTS", "WHERE SEARCH(d.w, 'red') AND META(d).id < '0003'", "FullTextSearch", new[] { "0000", "0001", "0002" }, 3L)]
    [InlineData("CREATE INDEX by_x ON items (w) USING FTS", "WHERE SEARCH(d.w, 'red') AND META(d).id < '0003' ORDER BY META(d).id DESC", "FullTextSearch", new[] { "0002", "0001", "0000" }, 3L)]
    [InlineData("CREATE INDEX by_x ON items (w) USING FTS", "WHERE (SEARCH(d.w, 'red') OR d.x = 9) AND META(d).id < '0003'", "KeyRangeScan", new[] { "0000", "0001", "0002" }, 3L)]
    [InlineData("CREATE INDEX by_x ON items (g) USING GEO", "WHERE GEO_WITHIN_DISTANCE(d.g, {type:'Point',coordinates:[3,1]}, 1000) AND META(d).id < '0003'", "GeoRangeScan", new string[0])]
    [InlineData("CREATE INDEX by_x ON items (p) USING PLANAR", "WHERE PLANAR_WITHIN_CIRCLE(d.p, [2,0], 1) AND META(d).id < '0003'", "PlanarRangeScan", new[] { "0001", "0002" })]
    [InlineData("CREATE INDEX by_x ON items (g) USING GEO", "WHERE META(d).id < '0020' ORDER BY GEO_DISTANCE(d.g, {type:'Point',coordinates:[19,1]}) LIMIT 3", "GeoNearest", new[] { "0019", "0018", "0017" })]
    [InlineData("CREATE INDEX by_x ON items (p) USING PLANAR", "WHERE META(d).id < '0020' ORDER BY PLANAR_DISTANCE(d.p, [25,0]) LIMIT 3", "PlanarNearest", new[] { "0019", "0018", "0017" })]
    [InlineData("CREATE VECTOR INDEX by_x ON items (p VECTOR) WITH {\"dimension\":2,\"similarity\":\"euclidean\"}", "WHERE META(d).id < '0020' ORDER BY APPROX_VECTOR_DISTANCE(d.p, [25,0], 'EUCLIDEAN') LIMIT 3", "HnswScan", new[] { "0019", "0018", "0017" })]
    public async Task Execute_RangeWithOtherIndexes_ShouldSkipOtherIdsAsync(string index, string clauses, string access, string[] expected, long? documentsRead = null)
    {
        // Arrange
        await using var fixture = await DocumentAccessFixture.CreateAsync();
        await fixture.FillAsync(40, i => $"{{\"x\":{i},\"w\":\"red\",\"p\":[{i},0],\"g\":{{\"type\":\"Point\",\"coordinates\":[{i},1]}}}}");
        await fixture.ExecuteAsync(index);
        string statement = "SELECT RAW META(d).id FROM items d " + clauses;
        int limit = clauses.Contains("'0003'", StringComparison.Ordinal) ? 3 : 20;
        string range = $"META(d).id < '{limit:D4}'";

        // Below an OR the range is a filter, and the condition before it fails on the first id outside the range.
        string filtered = statement.Replace(range, $"({range} OR FALSE)");
        string failing = $"1 / (d.x - {limit}) != 5 AND ";

        // Act
        var rows = await fixture.RowsAsync(statement);
        long read = fixture.Session.LastQueryDocumentsRead;
        var plan = await fixture.ExplainAsync(statement);

        // Assert: how many candidates a spatial or a vector search offers is its own matter.
        rows.ShouldBe(expected);
        (await fixture.RowsAsync(filtered)).ShouldBe(expected);
        read.ShouldBeLessThan(fixture.Session.LastQueryDocumentsRead);
        if (documentsRead is { } exact) { read.ShouldBe(exact); }
        (await fixture.RowsAsync(statement.Replace(range, failing + range))).ShouldBe(expected);
        (await Should.ThrowAsync<DatabaseException>(() => fixture.RowsAsync(filtered.Replace($"({range}", $"{failing}({range}"))))
            .Diagnostics[0].Code.ShouldBe("CD02006");
        plan.Single(node => node.Operator == access).Detail.ShouldNotBeNull().ShouldContain(range["META(d)".Length..], Case.Sensitive);
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - Id range: a range on the ids of one collection does not limit the search in a joined one")]
    public async Task Execute_SearchInAJoinedCollection_ShouldFindOtherIdsAsync()
    {
        // Arrange
        await using var fixture = await DocumentAccessFixture.CreateAsync();
        await fixture.FillAsync(10, i => $"{{\"w\":\"{(i == 8 ? "blue" : "red")}\",\"next\":\"{i + 7:D4}\"}}");
        await fixture.ExecuteAsync("CREATE INDEX by_w ON items (w) USING FTS");

        // Act
        var rows = await fixture.RowsAsync("SELECT RAW META(o).id FROM items d JOIN items o ON META(o).id = d.next " +
            "WHERE SEARCH(o.w, 'red') AND META(d).id < '0003'");

        // Assert
        rows.ShouldBe(["0007", "0009"]);
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - Id range: a spatial index is left when it has more entries than the range has documents")]
    [InlineData("GEO", "GEO_WITHIN_DISTANCE(d.p, {type:'Point',coordinates:[0,0]}, 1000000)", "{\"p\":{\"type\":\"Point\",\"coordinates\":[1,1]}}")]
    [InlineData("PLANAR", "PLANAR_WITHIN_CIRCLE(d.p, [0,0], 5)", "{\"p\":[1,1]}")]
    public async Task Execute_SpatialIndexLongerThanTheRange_ShouldReadTheRangeAsync(string kind, string predicate, string document)
    {
        // Arrange
        await using var fixture = await DocumentAccessFixture.CreateAsync();
        await fixture.FillAsync(100, _ => document);
        await fixture.ExecuteAsync($"CREATE INDEX by_p ON items (p) USING {kind}");

        // Act
        var rows = await fixture.RowsAsync($"{query}{predicate} AND META(d).id < '0010'");

        // Assert
        rows.ShouldBe(Enumerable.Range(0, 10).Select(i => i.ToString("D4")));
        fixture.Session.LastQueryIndexEntriesRead.ShouldBe(11);
        fixture.Session.LastQueryDocumentsRead.ShouldBe(10);
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - Id range: an index is left when it has more entries than its estimate said and than the range has documents")]
    public async Task Execute_IndexLongerThanItsEstimate_ShouldReadTheRangeAsync()
    {
        // Arrange
        await using var fixture = await DocumentAccessFixture.CreateAsync();
        await fixture.FillAsync(400, i => $"{{\"g\":{(i % 2 == 0 ? 1 : 100)}}}");
        await fixture.ExecuteAsync("CREATE INDEX by_g ON items (g)");

        // The estimate looks at every second of 32 values, so it misses the one that has documents.
        string statement = $"{query}META(d).id < '0100' AND d.g IN ({string.Join(", ", Enumerable.Range(0, 32))})";

        // Act
        var rows = await fixture.RowsAsync(statement);

        // Assert
        rows.ShouldBe(Enumerable.Range(0, 50).Select(i => (2 * i).ToString("D4")));
        fixture.Session.LastQueryDocumentsRead.ShouldBe(100);
        (await fixture.AccessAsync(statement)).ShouldStartWith("by_g: IN(0,1,", Case.Sensitive);
    }

    // The document that a join looks up counts as read.
    [Theory(DisplayName = "Cohesion Test [Documents] - Id range: a range composes with the other clauses")]
    [InlineData("SELECT META(d).id AS id, t AS t FROM items d UNNEST d.tags AS t WHERE META(d).id < 'c'", new[] { "a 1", "b 1", "b 2" }, 2)]
    [InlineData("SELECT META(d).id AS id, META(o).id AS o FROM items d JOIN items o ON META(o).id = d.next WHERE META(d).id > 'c'", new[] { "d a" }, 3)]
    [InlineData("SELECT META(d).id AS id, META(o).id AS o FROM items d JOIN items o ON META(o).id = d.next WHERE META(o).id > 'c'", new[] { "b d" }, 7)]
    [InlineData("SELECT d.n % 2 AS odd, COUNT(*) AS n FROM items d WHERE META(d).id >= 'c' GROUP BY d.n % 2", new[] { "0 1", "1 2" }, 3)]
    [InlineData("SELECT DISTINCT RAW d.n % 2 FROM items d WHERE META(d).id <= 'b'", new[] { "1", "0" }, 2)]
    [InlineData("SELECT RAW META(d).id FROM items d WHERE META(d).id < 'c' ORDER BY d.n DESC LIMIT 1", new[] { "b" }, 2)]
    [InlineData("SELECT RAW IFMISSING(d.none, META(d).id) FROM items d WHERE META(d).id < 'b' UNION ALL SELECT RAW IFMISSING(d.none, META(d).id) FROM items d WHERE META(d).id > 'd'", new[] { "a", "e" }, 2)]
    [InlineData("SELECT RAW x FROM (SELECT RAW IFMISSING(d.none, META(d).id) FROM items d WHERE META(d).id > 'c') AS x", new[] { "d", "e" }, 2)]
    [InlineData("SELECT RAW IFMISSING(d.none, META(d).id) FROM items d WHERE META(d).id > 'd' AND EXISTS (SELECT RAW s.n FROM items s WHERE META(s).id < 'b')", new[] { "e" }, 2)]
    public async Task Execute_RangeWithOtherClauses_ShouldComposeAsync(string statement, string[] expected, long documentsRead)
    {
        // Arrange
        await using var fixture = await CreateAsync();

        // Act
        var rows = await fixture.RowsAsync(statement);

        // Assert
        rows.ShouldBe(expected);
        fixture.Session.LastQueryDocumentsRead.ShouldBe(documentsRead);
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - Id range: UPDATE and DELETE read and change only the documents of the range")]
    public async Task Execute_WriteToARange_ShouldReadOnlyItsDocumentsAsync()
    {
        // Arrange
        await using var fixture = await CreateAsync();

        // Act
        long updated = await fixture.ExecuteAsync("UPDATE items SET n = n * 10 WHERE META().id > 'c'");
        long updateRead = fixture.Session.LastQueryDocumentsRead;
        long deleted = await fixture.ExecuteAsync("DELETE FROM items WHERE META().id BETWEEN 'b' AND 'd' AND n < 10");
        long deleteRead = fixture.Session.LastQueryDocumentsRead;

        // Assert
        updated.ShouldBe(2);
        updateRead.ShouldBe(2);
        deleted.ShouldBe(2);
        deleteRead.ShouldBe(3);
        (await fixture.RowsAsync("SELECT META(d).id AS id, d.n AS n FROM items d")).ShouldBe(["a 1", "d 40", "e 50"]);
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - Id range: a transaction reads the range of its own snapshot")]
    public async Task Execute_RangeInATransaction_ShouldSeeItsSnapshotAsync()
    {
        // Arrange
        await using var fixture = await CreateAsync();
        await using var other = await fixture.Database.CreateSessionAsync(CancellationToken.None);
        const string statement = query + "META(d).id >= 'b' AND META(d).id < 'd' ORDER BY META(d).id DESC";
        await using var transaction = await fixture.Session.BeginTransactionAsync(IsolationLevel.Snapshot, CancellationToken.None);
        await fixture.PutAsync("bb", "{\"n\":6}");
        await fixture.Items.DeleteAsync(fixture.Session, "c", cancellationToken: CancellationToken.None);

        // Act
        var own = await fixture.RowsAsync(statement);
        var others = await fixture.RowsAsync(statement, session: other);
        await transaction.CommitAsync(CancellationToken.None);
        var after = await fixture.RowsAsync(statement, session: other);

        // Assert
        own.ShouldBe(["bb", "b"]);
        others.ShouldBe(["c", "b"]);
        after.ShouldBe(["bb", "b"]);
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - Id range: EXPLAIN shows the range and how many documents it has")]
    public async Task Explain_RangeOfIds_ShouldShowTheRangeAsync()
    {
        // Arrange
        await using var fixture = await CreateAsync();
        await fixture.ExecuteAsync("CREATE INDEX by_n ON items (n)");

        // Act
        var range = await fixture.ExplainAsync(query + "META(d).id > 'a' AND META(d).id <= 'c'");
        var sorted = await fixture.ExplainAsync(query + "META(d).id < 'c' ORDER BY d.s");
        var delete = await fixture.ExplainAsync("DELETE FROM items WHERE META().id >= 'c'");
        var seek = await fixture.ExplainAsync(query + "META(d).id < 'd' AND d.n = 2");
        var descending = await fixture.ExplainAsync(query + "META(d).id < 'd' ORDER BY META(d).id DESC LIMIT 1");

        // Assert
        var scan = range.Single(node => node.Operator == "KeyRangeScan");
        scan.Detail.ShouldBe("META().id > 'a' AND META().id <= 'c'; estimate_kind=exact_ids");
        scan.EstimatedRows.ShouldBe(2);
        range.ShouldNotContain(node => node.Operator == "CollectionScan");
        sorted.Single(node => node.Operator == "KeyRangeScan").Detail
            .ShouldBe("META().id < 'c'; estimate_kind=exact_ids; order_eligible=False; order_reason=key_range_scan");
        delete.Single(node => node.Operator == "KeyRangeScan").Detail.ShouldBe("META().id >= 'c'; estimate_kind=exact_ids");
        seek.Single(node => node.Operator == "IndexSeek").Detail.ShouldNotBeNull().ShouldEndWith("; id_range=META().id < 'd'", Case.Sensitive);
        descending.Single(node => node.Operator == "KeyRangeScan").Detail.ShouldBe("META().id < 'd'; estimate_kind=exact_ids");
        descending.Single(node => node.Operator == "Select").Detail.ShouldNotBeNull()
            .ShouldEndWith("; ordering=META().id DESC; sort=elided", Case.Sensitive);
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - Id range: EXPLAIN says that the count of a long range is an estimate")]
    public async Task Explain_LongRange_ShouldEstimateItsLengthAsync()
    {
        // Arrange
        await using var fixture = await DocumentAccessFixture.CreateAsync();
        await fixture.FillAsync(6000, _ => "{}");

        // Act
        var plan = await fixture.ExplainAsync(query + "META(d).id >= '0500'");

        // Assert
        var scan = plan.Single(node => node.Operator == "KeyRangeScan");
        scan.Detail.ShouldBe("META().id >= '0500'; estimate_kind=approximate_ids");
        scan.EstimatedRows.ShouldNotBeNull().ShouldBeInRange(5200, 5800);
    }

    private static async Task<DocumentAccessFixture> CreateAsync()
    {
        var fixture = await DocumentAccessFixture.CreateAsync();
        await fixture.PutAsync("a", "{\"n\":1,\"tags\":[1]}");
        await fixture.PutAsync("b", "{\"n\":2,\"tags\":[1,2],\"next\":\"d\"}");
        await fixture.PutAsync("c", "{\"n\":3,\"tags\":[],\"next\":\"a\"}");
        await fixture.PutAsync("d", "{\"n\":4,\"next\":\"a\"}");
        await fixture.PutAsync("e", "{\"n\":5}");
        return fixture;
    }
}
