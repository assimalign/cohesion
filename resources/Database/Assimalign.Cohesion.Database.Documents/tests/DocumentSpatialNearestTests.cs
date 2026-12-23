using System;
using System.Globalization;
using System.Text;
using System.Threading.Tasks;

using Shouldly;
using Xunit;
using Xunit.Abstractions;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Documents.Tests.TestObjects;
using Assimalign.Cohesion.Database.Transactions;
using Assimalign.Cohesion.Database.Types;

using static Assimalign.Cohesion.Database.Documents.Tests.DocumentVectorTests;

namespace Assimalign.Cohesion.Database.Documents.Tests;

[Collection("Document index concurrency")]
public sealed class DocumentSpatialNearestTests
{
    private readonly ITestOutputHelper _output;

    public DocumentSpatialNearestTests(ITestOutputHelper output)
    {
        _output = output;
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - Default nearest reads only ranked candidates and page winners")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Execute_ValidSpatialShapes_ShouldMatchNullsLastReads(bool geo)
    {
        // Arrange
        await using var engine = DocumentDatabaseEngine.Create("nearest", new());
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        var items = await session.CreateCollectionAsync("items");
        string method = geo ? "GEO" : "PLANAR";
        foreach (var (id, content) in SpatialNearestWorkload.Documents(geo))
        {
            await items.PutAsync(session, id, content);
        }
        await session.ExecuteAsync($"CREATE INDEX points ON items(p) USING {method}" +
            (geo ? "" : " WITH {\"min\":-181,\"max\":181}"));

        // Act
        long firstReads = 0, lastReads = 0, entries = 0;
        foreach (var site in SpatialNearestWorkload.Sites)
        {
            string point = SpatialNearestWorkload.Point(geo, site);
            string query = $"SELECT META().id FROM items ORDER BY {method}_DISTANCE(p,{point})";
            var first = await IdsAsync(session, query + " LIMIT 10");
            firstReads += session.LastQueryDocumentsRead - first.Length;
            long pageEntries = session.LastQueryIndexEntriesRead;
            entries += pageEntries;
            var last = await IdsAsync(session, query + " NULLS LAST LIMIT 10");
            lastReads += session.LastQueryDocumentsRead - last.Length;
            session.LastQueryIndexEntriesRead.ShouldBe(pageEntries);
            first.Length.ShouldBe(10);
            first.ShouldBe(last);
        }

        // Assert
        _output.WriteLine($"{method} default {firstReads}, last {lastReads}, entries {entries}");
        entries.ShouldBeGreaterThan(0);
        firstReads.ShouldBe(lastReads);
        firstReads.ShouldBeLessThan(2048L);
        firstReads.ShouldBeLessThanOrEqualTo(entries);
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - A page inside the NULL tie reads content only for projection")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Execute_NullDistancesFillPage_ShouldReadOnlyWinners(bool geo)
    {
        // Arrange
        await using var engine = DocumentDatabaseEngine.Create("page", new());
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        var items = await session.CreateCollectionAsync("items");
        string method = geo ? "GEO" : "PLANAR";
        await session.ExecuteAsync($"CREATE INDEX points ON items(p) USING {method}");
        for (int i = 2047; i >= 0; i--)
        {
            await items.PutAsync(session, i.ToString("D4", CultureInfo.InvariantCulture),
                i % 2 == 0 ? "{\"p\":null}"u8.ToArray() : "{}"u8.ToArray());
        }

        // Act
        long reads = 0, entries = 0;
        foreach (var site in SpatialNearestWorkload.Sites)
        {
            string point = SpatialNearestWorkload.Point(geo, site);
            var ids = await IdsAsync(session, $"SELECT META().id FROM items ORDER BY {method}_DISTANCE(p,{point}) LIMIT 10");
            reads += session.LastQueryDocumentsRead - ids.Length;
            entries += session.LastQueryIndexEntriesRead;
            session.LastQueryDocumentsRead.ShouldBe(10);
            session.LastQueryIndexEntriesRead.ShouldBeInRange(10L, 11L);
            ids.ShouldBe(["0000", "0001", "0002", "0003", "0004", "0005", "0006", "0007", "0008", "0009"]);
        }

        // Assert
        _output.WriteLine($"{method} nulls {reads}, entries {entries}");
        reads.ShouldBe(0);
        entries.ShouldBeInRange(80L, 88L);
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - Spatial distance pages agree with a scan across build, writes, rollback and delete")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Execute_SpatialValuesChange_ShouldMatchUnindexedTwin(bool geo)
    {
        // Arrange
        await using var engine = DocumentDatabaseEngine.Create("twins", new());
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        var indexed = await session.CreateCollectionAsync("items");
        var plain = await session.CreateCollectionAsync("plain");
        string method = geo ? "GEO" : "PLANAR";
        string point = SpatialNearestWorkload.Point(geo, (1, 2));
        string distance = $"{method}_DISTANCE(p,{point})";
        string malformed = geo ? """{"type":"Point","coordinates":[1]}""" : "[1]";
        string outside = geo ? """{"type":"Point","coordinates":[181,0]}""" : "[181,false]";
        string empty = geo ? DocumentGeoOracle.Empty : "[]";
        await PutAsync("z", null);
        await PutAsync("y", "null");
        await PutAsync("x", outside);
        await PutAsync("w", point);
        await PutAsync("v", malformed, keep: false);
        await PutAsync("u", empty);
        await PutAsync("t", point, keep: false);
        await PutAsync("s", "true");
        await PutAsync("r", null, keep: false);
        await PutAsync("q", "null");
        await PutAsync("p", SpatialNearestWorkload.Point(geo, (4, 5)));

        // Act and assert each visible state against the same ordered scan.
        await session.ExecuteAsync($"CREATE INDEX points ON items(p) USING {method}");
        await CheckAsync();
        await PutAsync("o", null);
        await PutAsync("n", "null");
        await CheckAsync();
        await using (var transaction = await session.BeginTransactionAsync())
        {
            await ChangeAsync();
            await CheckAsync();
            await transaction.RollbackAsync();
        }
        await CheckAsync();
        await ChangeAsync();
        await CheckAsync();
        foreach (string id in new[] { "z", "s", "o", "n" })
        {
            (await indexed.DeleteAsync(session, id)).ShouldBeTrue();
            (await plain.DeleteAsync(session, id)).ShouldBeTrue();
        }
        await CheckAsync();

        async Task PutAsync(string id, string? value, bool keep = true)
        {
            string field = value is null ? "" : ",\"p\":" + value;
            var content = Encoding.UTF8.GetBytes("{\"ok\":" + (keep ? "true" : "false") + field + "}");
            await indexed.PutAsync(session, id, content);
            await plain.PutAsync(session, id, content);
        }

        async Task ChangeAsync()
        {
            await PutAsync("z", point);
            await PutAsync("y", point);
            await PutAsync("w", "null");
            await PutAsync("p", null);
            await PutAsync("q", null);
            await PutAsync("r", "null", keep: false);
        }

        async Task CheckAsync()
        {
            foreach (string filter in new[] { "", " WHERE ok" })
            {
                string where = filter.Length == 0 ? " WHERE " : filter + " AND ";
                int count = (await IdsAsync(session, $"SELECT META().id FROM plain{where}{distance} IS NULL")).Length;
                foreach (string order in new[] { "", " ASC NULLS FIRST", " ASC NULLS LAST", " DESC", " DESC NULLS FIRST", " DESC NULLS LAST" })
                {
                    foreach (var (limit, offset) in new[] { (1, 0), (count, 0), (count + 5, 0), (2, 1) })
                    {
                        string suffix = $"{filter} ORDER BY {distance}{order} LIMIT {limit} OFFSET {offset}";
                        var expected = await IdsAsync(session, "SELECT META().id FROM plain" + suffix);
                        var actual = await IdsAsync(session, "SELECT META().id FROM items" + suffix);
                        actual.ShouldBe(expected, suffix);
                        (session.LastQueryIndexEntriesRead > 0).ShouldBe(!order.StartsWith(" DESC", StringComparison.Ordinal), suffix);
                    }
                }
            }
        }
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - All spatial predicates exclude both prefixes before exact evaluation")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Execute_ManyUnkeyedDocuments_ShouldLeaveRangeCandidatesUnchanged(bool geo)
    {
        // Arrange
        await using var engine = DocumentDatabaseEngine.Create("ranges", new());
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        var items = await session.CreateCollectionAsync("items");
        string method = geo ? "GEO" : "PLANAR";
        string point = SpatialNearestWorkload.Point(geo, (1, 2));
        await items.PutAsync(session, "hit", Encoding.UTF8.GetBytes("{\"p\":" + point + "}"));
        await session.ExecuteAsync($"CREATE INDEX points ON items(p) USING {method}");
        string[] predicates = geo
            ? [$"GEO_WITHIN(p,{point})", $"GEO_INTERSECTS(p,{point})", $"GEO_WITHIN_DISTANCE(p,{point},21000000)"]
            : ["PLANAR_WITHIN_BOX(p,[-180,-180],[180,180])", "PLANAR_WITHIN_CIRCLE(p,[0,0],500)",
                "PLANAR_WITHIN_POLYGON(p,[[-180,-180],[180,-180],[180,180],[-180,180]])"];
        var before = await CandidatesAsync();

        // Act
        for (int i = 0; i < 256; i++)
        {
            await items.PutAsync(session, i.ToString(CultureInfo.InvariantCulture),
                i % 2 == 0 ? "{}"u8.ToArray() : "{\"p\":null}"u8.ToArray());
        }
        var after = await CandidatesAsync();
        await using var pin = await session.BeginTransactionAsync(IsolationLevel.Snapshot);
        var snapshot = pin.Context.Snapshot;
        var collection = database.Catalog.FindCollection("items", snapshot)!.Value;
        var unbounded = await database.Catalog.SearchIndexAsync(collection.Id, "points", null, true, null, true, snapshot);

        // Assert
        after.ShouldBe(before);
        unbounded.ShouldHaveSingleItem().Id.ShouldBe("hit");
        await pin.RollbackAsync();

        async Task<(long Entries, long Reads)[]> CandidatesAsync()
        {
            var counts = new (long, long)[predicates.Length];
            for (int i = 0; i < predicates.Length; i++)
            {
                var ids = await IdsAsync(session, "SELECT META().id FROM items WHERE " + predicates[i]);
                ids.ShouldBe(["hit"]);
                session.LastQueryIndexEntriesRead.ShouldBeGreaterThan(0);
                session.LastQueryDocumentsRead.ShouldBe(1);
                counts[i] = (session.LastQueryIndexEntriesRead, session.LastQueryDocumentsRead);
            }
            return counts;
        }
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - Long and supplementary IDs keep ordinal distance ties at the page boundary")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Execute_OverlappingIdPrefixes_ShouldKeepFullOrdinalOrder(bool geo)
    {
        // Arrange
        await using var engine = DocumentDatabaseEngine.Create("ties", new());
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        var items = await session.CreateCollectionAsync("items");
        string method = geo ? "GEO" : "PLANAR";
        string point = SpatialNearestWorkload.Point(geo, (0, 0));
        string stem = new('a', 511);
        string[] ids = [stem, stem + "a", stem + "ab", stem + "b", "\U00010000", "\uE000"];
        for (int i = ids.Length - 1; i >= 0; i--)
        {
            await items.PutAsync(session, ids[i], i % 2 == 0 ? "{}"u8.ToArray() : "{\"p\":null}"u8.ToArray());
        }
        string query = $"SELECT META().id FROM items ORDER BY {method}_DISTANCE(p,{point})";
        (await IdsAsync(session, query + " LIMIT 6")).ShouldBe(ids);
        await session.ExecuteAsync($"CREATE INDEX points ON items(p) USING {method}");

        // Act and assert every cutoff, including ties across both prefixes.
        for (int i = 1; i <= ids.Length; i++)
        {
            var actual = await IdsAsync(session, query + $" LIMIT {i}");
            actual.ShouldBe(ids[..i]);
            session.LastQueryDocumentsRead.ShouldBe(i);
        }
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - The NULL tail and type inference read the same spatial postings")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Execute_UnderfilledNullsLast_ShouldReadOnlyRequiredTailUnlessInferring(bool geo)
    {
        // Arrange
        await using var engine = DocumentDatabaseEngine.Create("tail", new());
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        var items = await session.CreateCollectionAsync("items");
        string method = geo ? "GEO" : "PLANAR";
        string point = SpatialNearestWorkload.Point(geo, (12, 23));
        await session.ExecuteAsync($"CREATE INDEX points ON items(p) USING {method}");
        await items.PutAsync(session, "point", Encoding.UTF8.GetBytes("{\"p\":" + point + "}"));
        await items.PutAsync(session, "a", "{}"u8.ToArray());
        await items.PutAsync(session, "b", "{\"p\":null}"u8.ToArray());
        await items.PutAsync(session, "c", "{\"one\":true}"u8.ToArray());
        await items.PutAsync(session, "d", "{\"p\":false,\"two\":\"end\"}"u8.ToArray());
        string order = $" FROM items ORDER BY {method}_DISTANCE(p,{point}) NULLS LAST LIMIT 2";

        // Act
        var ids = await IdsAsync(session, "SELECT META().id" + order);
        long reads = session.LastQueryDocumentsRead;
        long entries = session.LastQueryIndexEntriesRead;
        await using var inferred = (DatabaseResultSet)await session.ExecuteAsync("SELECT one,two" + order);

        // Assert
        ids.ShouldBe(["point", "a"]);
        reads.ShouldBe(3);
        entries.ShouldBe(3);
        inferred.Columns[0].Type.ShouldBe(DatabaseType.Boolean);
        inferred.Columns[1].Type.ShouldBe(DatabaseType.String);
        session.LastQueryIndexEntriesRead.ShouldBe(5);
        session.LastQueryDocumentsRead.ShouldBe(7);
    }
}
