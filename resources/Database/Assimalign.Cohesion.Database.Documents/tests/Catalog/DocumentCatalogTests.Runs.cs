using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Documents.Internal;
using Assimalign.Cohesion.Database.Documents.Tests.TestObjects;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Documents.Catalog.Tests;

public sealed partial class DocumentCatalogTests
{
    [Theory(DisplayName = "Cohesion Test [Documents] - Index build: Should store the same entries in several sorted runs as an index that writes kept")]
    [InlineData(1, "v", 0)]
    [InlineData(2, "v,w", 1)]
    [InlineData(3, "[tags]", 0)]
    [InlineData(4, "w,[tags]", 1)]
    [InlineData(5, "[prices>10]", 0)]
    public async Task CreateIndexAsync_RandomDocumentsSmallBudget_ShouldMatchIndexKeptByWrites(int seed, string definition, int includeMissing)
    {
        // Arrange: a run holds less than 200 entries under this budget.
        var random = new Random(seed);
        await using var f = await Fixture.Create();
        f.Catalog.IndexBuildMemoryBudget = 16 * 1024;
        var keys = definition.Split(',').Select(key => key switch
        {
            "[tags]" => DocumentIndexKey.DistinctArray("tags"),
            "[prices>10]" => DocumentIndexKey.DistinctArray("prices", "p",
                DocumentIndexPredicate.Compare("p", DocumentIndexComparison.GreaterThan, 10m)),
            _ => DocumentIndexKey.Scalar(key),
        }).ToArray();
        var kept = await CreateTypedIndexAsync(f, "kept", keys, includeMissing != 0);
        for (int i = 0; i < 700; i++) { await f.Write($"d{random.Next(500):D3}", Json()); }
        for (int i = 0; i < 60; i++)
        {
            var deleting = await f.Coordinator.BeginAsync(IsolationLevel.Snapshot);
            string id = $"d{random.Next(500):D3}";
            if (f.Catalog.FindDocument(f.Collection.Id, id, deleting.Snapshot) is not null)
            {
                await f.Catalog.DeleteDocumentAsync(f.Collection.Id, id, deleting);
            }
            await f.Coordinator.CommitAsync(deleting);
        }
        int applied = 0;
        var chunks = new List<int>();
        f.Catalog.AfterIndexRetirementMutation = stage => { if (stage == "build-chunk") { chunks.Add(applied - chunks.Sum()); } };
        f.Catalog.AfterIndexPostingApplied = count => applied = count;

        // Act
        var built = await CreateTypedIndexAsync(f, "built", keys, includeMissing != 0);

        // Assert
        var expected = await ReadRawEntriesAsync(f.Storage, kept, Latest());
        expected.Count.ShouldBeGreaterThan(200);
        (await ReadRawEntriesAsync(f.Storage, built, Latest())).ShouldBe(expected);
        applied.ShouldBe(expected.Count);
        chunks.ShouldAllBe(count => count <= 64);
        chunks.Count(count => count < 64).ShouldBeGreaterThan(1, "each run ends with a chunk that is not full");

        string Json()
        {
            var parts = new List<string>();
            if (random.Next(5) != 0) { parts.Add("\"v\":" + Value()); }
            if (random.Next(5) != 0) { parts.Add("\"w\":" + Value()); }
            if (random.Next(5) != 0) { parts.Add($"\"tags\":[{string.Join(',', Enumerable.Range(0, random.Next(5)).Select(_ => Value()))}]"); }
            if (random.Next(5) != 0) { parts.Add($"\"prices\":[{string.Join(',', Enumerable.Range(0, random.Next(6)).Select(_ => $"{{\"p\":{random.Next(30)}}}"))}]"); }
            return "{" + string.Join(',', parts) + "}";
        }
        string Value() => random.Next(6) switch
        {
            0 => "null",
            1 => "true",
            2 => $"\"{new string((char)('a' + random.Next(26)), random.Next(1, 12))}\"",
            _ => random.Next(-50, 50).ToString(),
        };
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - Index build: Should fill the pages of a tree alike whatever order the keys have")]
    public async Task CreateIndexAsync_KeysInRandomOrder_ShouldFillPagesLikeOrderedKeys()
    {
        // Arrange: both paths hold the numbers 0 to 1,999 once.
        await using var f = await Fixture.Create();
        for (int i = 0; i < 2_000; i++) { await f.Write($"d{i:D4}", $"{{\"ordered\":{i},\"mixed\":{i * 7_919 % 2_000}}}"); }

        // Act
        var ordered = await CreateTypedIndexAsync(f, "ordered", [DocumentIndexKey.Scalar("ordered")]);
        var mixed = await CreateTypedIndexAsync(f, "mixed", [DocumentIndexKey.Scalar("mixed")]);

        // Assert
        int pages = f.Storage.GetOwnerIndexPages(ordered.ObjectId).Count();
        pages.ShouldBeGreaterThan(8);
        f.Storage.GetOwnerIndexPages(mixed.ObjectId).Count().ShouldBe(pages);
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - Index build: Should give the memory of a run to a document that needs it")]
    public async Task CreateIndexAsync_LargeDocumentAfterSmallOnes_ShouldReleaseRun()
    {
        // Arrange: alone, the large document fits 64 KiB with little to spare.
        await using var f = await Fixture.Create();
        f.Catalog.IndexBuildMemoryBudget = 64 * 1024;
        await f.Write("large", "{\"tags\":[" + string.Join(',', Enumerable.Range(0, 300)) + "]}");
        for (int i = 0; i < 500; i++) { await f.Write($"a{i:D3}", $"{{\"tags\":[{1_000 - i}]}}"); }
        for (int i = 0; i < 10; i++) { await f.Write($"z{i}", $"{{\"tags\":[{2_000 - i}]}}"); }

        // Act
        var metadata = await CreateTypedIndexAsync(f, "ix", [DocumentIndexKey.DistinctArray("tags")]);

        // Assert
        var entries = await ReadRawEntriesAsync(f.Storage, metadata, Latest());
        entries.Count.ShouldBe(810);
        entries.Distinct().Count().ShouldBe(810);
        entries.Select(entry => entry.Key).ShouldBeInOrder();
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - Index build: Should name the same duplicate however many runs a UNIQUE build takes")]
    public async Task CreateIndexAsync_DuplicateAcrossRuns_ShouldNameSameDocuments()
    {
        // Arrange: the first duplicate in key order is 10,020. Its smaller id was written later.
        await using var f = await Fixture.Create();
        for (int i = 0; i < 600; i++) { await f.Write($"d{i:D3}", $"{{\"v\":{(i * 7_919) % 600}}}"); }
        foreach (var (id, value) in new[] { ("d010", 590), ("d580", 590), ("d450", 20), ("d300", 20) })
        {
            await f.Write(id, $"{{\"v\":{value + 10_000}}}");
        }

        // Act
        var one = await RefuseAsync(256L * 1024 * 1024);
        var several = await RefuseAsync(16 * 1024);

        // Assert
        one.Chunks.ShouldBe(10);
        several.Chunks.ShouldBeGreaterThan(10);
        several.Message.ShouldBe(one.Message);
        one.Message.ShouldContain("d450");
        one.Message.IndexOf("d300", StringComparison.Ordinal).ShouldBeInRange(1, one.Message.IndexOf("d450", StringComparison.Ordinal));

        async Task<(string Message, int Chunks)> RefuseAsync(long budget)
        {
            int chunks = 0;
            f.Catalog.IndexBuildMemoryBudget = budget;
            f.Catalog.AfterIndexRetirementMutation = stage => { if (stage == "build-chunk") { chunks++; } };
            var writer = await f.Coordinator.BeginAsync(IsolationLevel.Snapshot);
            var refusal = await Should.ThrowAsync<DocumentConstraintViolationException>(async () =>
                await f.Catalog.CreateIndexAsync(f.Collection.Id, "unique", ["v"], true, writer));
            await f.Coordinator.RollbackAsync(writer);
            return (refusal.Message, chunks);
        }
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - Index build: Should report the first bad key of a UNIQUE index in the order of the ids")]
    [InlineData("a", "b", "CD02021")]
    [InlineData("b", "a", "CD02026")]
    public async Task CreateIndexAsync_SeveralBadKeys_ShouldReportFirst(string array, string tooLong, string code)
    {
        // Arrange
        await using var f = await Fixture.Create();
        await f.Write(array, "{\"v\":[1]}");
        await f.Write(tooLong, $"{{\"v\":\"{new string('x', 2_000)}\"}}");
        await f.Write("c", "{\"v\":1}");
        var writer = await f.Coordinator.BeginAsync(IsolationLevel.Snapshot);

        // Act
        var refusal = await Should.ThrowAsync<Exception>(async () =>
            await f.Catalog.CreateIndexAsync(f.Collection.Id, "unique", ["v"], true, writer));

        // Assert
        (refusal is DocumentCatalogException error ? error.Code : ((DatabaseException)refusal).Diagnostics.Single().Code).ShouldBe(code);
        await f.Coordinator.RollbackAsync(writer);
    }
}
