using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Documents.Internal;
using Assimalign.Cohesion.Database.Documents.Tests.TestObjects;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Documents.Catalog.Tests;

public sealed partial class DocumentCatalogTests
{
    [Theory(DisplayName = "Cohesion Test [Documents.Catalog] - A list finds what one seek for each of its values finds (#2321)")]
    [InlineData(0, 1, 1, 1)]
    [InlineData(0, 1, 64, 64)]
    [InlineData(0, 1, 65, 1)]
    [InlineData(1, 1, 700, 1)]
    [InlineData(1, 7, 100, 100)]
    [InlineData(600, 1, 105, 1)]
    public async Task SearchIndexAsync_List_ShouldFindWhatItsSeeksFindAsync(int first, int distance, int count, int reads)
    {
        // Arrange: a document for every third value, and two for every ninth.
        await using var f = await Fixture.Create();
        await f.CreateIndex("ix", "v");
        var values = KeyValues();
        for (int i = 0; i < values.Count; i += 3)
        {
            string json = JsonSerializer.Serialize(new Dictionary<string, object> { ["v"] = values[i] });
            await f.Write($"{i * 389 % 997:D3}", json);
            if (i % 9 == 0) { await f.Write($"{i * 389 % 997:D3}x", json); }
        }
        await f.Write("null", "{\"v\":null}");
        await f.Write("none", "{}");
        await f.Write("array", "{\"v\":[1]}");
        var list = Enumerable.Range(0, count).Select(i => values[first + i * distance]).ToArray();
        var expected = new List<string>();
        foreach (var value in list) { expected.AddRange(await f.Search("ix", value, true, value, true)); }
        long before = f.Catalog.IndexRangesRead;

        // Act
        var found = await f.Catalog.SearchIndexAsync(f.Collection.Id, "ix", [], new DocumentIndexList(0, list), null, false, null, false, Latest());

        // Assert
        found.Select(document => document.Id).ShouldBe(expected.Order(StringComparer.Ordinal));
        found.Count.ShouldBeGreaterThanOrEqualTo(count / 3);
        (f.Catalog.IndexRangesRead - before).ShouldBe(reads);
    }

    [Fact(DisplayName = "Cohesion Test [Documents.Catalog] - A list stands at any key of a composite index (#2321)")]
    public async Task SearchIndexAsync_ListInACompositeIndex_ShouldSeekItsKeyAsync()
    {
        // Arrange: the keys (a, b, c) have 2, 40 and 3 values.
        await using var f = await Fixture.Create();
        await CreateTypedIndexAsync(f, "ix", [DocumentIndexKey.Scalar("a"), DocumentIndexKey.Scalar("b"), DocumentIndexKey.Scalar("c")]);
        for (int i = 0; i < 240; i++) { await f.Write($"{i:D3}", $"{{\"a\":{i / 120},\"b\":{i / 3 % 40},\"c\":{i % 3}}}"); }

        // Act
        var first = await SearchAsync([7m], new DocumentIndexList(0, Numbers(0, 5)), lower: null);
        var middle = await SearchAsync([1m], new DocumentIndexList(1, Numbers(0, 5)), lower: 1m);
        var between = await SearchAsync([1m, 2m], new DocumentIndexList(1, Numbers(0, 5)), lower: null);
        var last = await SearchAsync([1m, 7m], new DocumentIndexList(2, Numbers(1, 5)), lower: null);
        var whole = await SearchAsync([1m], new DocumentIndexList(1, Numbers(0, 130)), lower: 1m);

        // Assert: a read of the whole list leaves the last key to the predicate.
        first.ShouldBe((6, 5));
        middle.ShouldBe((10, 5));
        between.ShouldBe((5, 5));
        last.ShouldBe((2, 5));
        whole.ShouldBe((120, 1));

        async Task<(int Documents, long Reads)> SearchAsync(IReadOnlyList<object> equalities, DocumentIndexList list, object? lower)
        {
            long before = f.Catalog.IndexRangesRead;
            var found = await f.Catalog.SearchIndexAsync(f.Collection.Id, "ix", equalities, list, lower, true, null, false, Latest());
            found.Select(document => document.Id).ShouldBe(found.Select(document => document.Id).Distinct().Order(StringComparer.Ordinal));
            return (found.Count, f.Catalog.IndexRangesRead - before);
        }
    }

    [Theory(DisplayName = "Cohesion Test [Documents.Catalog] - A long list is estimated from 16 of its values (#2321)")]
    [InlineData(0, 1, 2, true, false)]
    [InlineData(0, 16, 32, true, false)]
    [InlineData(0, 17, 34, false, true)]
    [InlineData(0, 200, 200, false, true)]
    [InlineData(100, 200, 0, false, true)]
    [InlineData(-1, 8, 78, false, false)]
    [InlineData(-1, 17, 66, false, false)]
    [InlineData(-1, 1, 64, true, false)]
    public async Task CountIndexSeeks_List_ShouldEstimateItsEntriesAsync(int first, int count, long expected, bool complete, bool sample)
    {
        // Arrange: each of 100 values has 2 documents, and -1 has as many as an estimate of 8 values reads for each.
        await using var f = await Fixture.Create();
        await f.CreateIndex("ix", "v");
        for (int i = 0; i < 200; i++) { await f.Write($"{i:D3}", $"{{\"v\":{i / 2}}}"); }
        for (int i = 0; i < 64; i++) { await f.Write($"many{i:D2}", "{\"v\":-1}"); }
        var definition = f.Catalog.GetIndexes(f.Collection.Id, Latest()).Single();

        // Act
        var estimate = f.Catalog.CountIndexSeeks(definition, [], new DocumentIndexList(0, Numbers(first, count)),
            null, false, null, false, Latest(), out bool sampled, CancellationToken.None);

        // Assert
        estimate.Count.ShouldBe(expected);
        estimate.IsComplete.ShouldBe(complete);
        sampled.ShouldBe(sample);
        estimate.EntriesExamined.ShouldBeLessThanOrEqualTo(512);
    }

    [Fact(DisplayName = "Cohesion Test [Documents.Catalog] - The estimate of a list in a composite index counts at the list's key (#2321)")]
    public async Task CountIndexSeeks_ListBeforeAnEquality_ShouldCountItsSeeksAsync()
    {
        // Arrange: of each of the 5 values of a, 18 documents have b = 7 and 2 have b = 8.
        await using var f = await Fixture.Create();
        await CreateTypedIndexAsync(f, "ix", [DocumentIndexKey.Scalar("a"), DocumentIndexKey.Scalar("b")]);
        for (int i = 0; i < 100; i++) { await f.Write($"{i:D2}", $"{{\"a\":{i % 5},\"b\":{(i < 90 ? 7 : 8)}}}"); }
        var definition = f.Catalog.GetIndexes(f.Collection.Id, Latest()).Single();

        // Act
        long many = Count(7m);
        long few = Count(8m);

        // Assert
        many.ShouldBe(54);
        few.ShouldBe(6);

        long Count(decimal b) => f.Catalog.CountIndexSeeks(definition, [b], new DocumentIndexList(0, Numbers(0, 3)),
            null, false, null, false, Latest(), out _, CancellationToken.None).Count;
    }

    [Fact(DisplayName = "Cohesion Test [Documents.Catalog] - The estimate of a list reaches the leaves of a deep index (#2321)")]
    public async Task CountIndexSeeks_DeepIndex_ShouldReachTheLeavesAsync()
    {
        // Arrange: a page holds only a few of these long keys, so 600 of them need more than two levels.
        await using var f = await Fixture.Create();
        await f.CreateIndex("ix", "v");
        string[] values = [.. Enumerable.Range(0, 600).Select(i => new string('k', 296) + i.ToString("D4"))];
        for (int i = 0; i < values.Length; i++) { await f.Write($"{i:D4}", $"{{\"v\":\"{values[i]}\"}}"); }
        var definition = f.Catalog.GetIndexes(f.Collection.Id, Latest()).Single();

        // Act
        var estimate = f.Catalog.CountIndexSeeks(definition, [], new DocumentIndexList(0, values), null, false, null, false,
            Latest(), out bool sampled, CancellationToken.None);

        // Assert
        estimate.Count.ShouldBe(600);
        estimate.PagesVisited.ShouldBeGreaterThan(2 * 16);
        sampled.ShouldBeTrue();
    }

    [Fact(DisplayName = "Cohesion Test [Documents.Catalog] - Named documents come in the order of their ids and from one snapshot (#2322)")]
    public async Task FindDocuments_ManyIds_ShouldReturnTheVisibleOnesAsync()
    {
        // Arrange: a snapshot of 1,100 documents, then one is deleted, one is changed and one is new.
        await using var f = await Fixture.Create();
        for (int i = 0; i < 1100; i++) { await f.Write($"{i:D4}", "{}"); }
        var reader = await f.Coordinator.BeginAsync(IsolationLevel.Snapshot);
        var writer = await f.Coordinator.BeginAsync(IsolationLevel.Snapshot);
        await f.Catalog.DeleteDocumentAsync(f.Collection.Id, "0000", writer);
        await f.WriteIn(writer, "0001", "{\"v\":1}");
        await f.WriteIn(writer, "1100", "{}");
        await f.Coordinator.CommitAsync(writer);
        string[] ids = [.. Enumerable.Range(0, 1200).Select(i => i.ToString("D4")).Reverse()];

        // Act
        var before = f.Catalog.FindDocuments(f.Collection.Id, ids, reader.Snapshot);
        var after = f.Catalog.FindDocuments(f.Collection.Id, ids, Latest());
        var elsewhere = f.Catalog.FindDocuments(Guid.NewGuid(), ids, Latest());

        // Assert
        before.Select(document => document.Id).ShouldBe(ids.Skip(100));
        before[^2].Version.ShouldBe(1UL);
        after.Select(document => document.Id).ShouldBe(ids.Skip(99).SkipLast(1));
        after[^1].Version.ShouldBe(2UL);
        elsewhere.ShouldBeEmpty();
        f.Catalog.GetDocumentCount(f.Collection.Id).ShouldBe(1101);
        await f.Coordinator.CommitAsync(reader);
    }

    [Fact(DisplayName = "Cohesion Test [Documents.Catalog] - A canceled statement does not look up its ids (#2322)")]
    public async Task FindDocuments_Canceled_ShouldThrowAsync()
    {
        // Arrange
        await using var f = await Fixture.Create();
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();

        // Act / Assert
        Should.Throw<OperationCanceledException>(() => f.Catalog.FindDocuments(f.Collection.Id, ["a"], Latest(), cancellation.Token));
    }

    private static object[] Numbers(int first, int count) => [.. Enumerable.Range(first, count).Select(i => (object)(decimal)i)];

    // 705 values in the order of the index keys: the UTF-16 units of a string decide its place.
    private static List<object> KeyValues() =>
    [
        false, true,
        .. Enumerable.Range(-300, 600).Select(i => (object)(i / 2m)),
        "", "a",
        .. Enumerable.Range(0, 99).Select(i => (object)$"s{i:D2}"),
        "\U00010000", "\uE000",
    ];
}
