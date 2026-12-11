using System;
using System.Buffers.Binary;
using System.Linq;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Indexing.Internal;
using Assimalign.Cohesion.Database.Indexing.Tests.TestObjects;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Indexing.Tests;

public sealed class HnswPageLayoutTests
{
    [Theory(DisplayName = "Cohesion Test [Database.Indexing] - HNSW: packed side records and independent base links survive readback")]
    [InlineData(128)]
    [InlineData(2000)]
    public async Task SetNeighbors_PackedElements_ShouldStoreTwiceMPlusBothBackboneLinks(int dimension)
    {
        await using var harness = new IndexTestHarness();
        var (_, index) = await HnswTestModel.CreateAsync(harness, dimension);
        var point = DatabaseVector.Create(new float[dimension]);
        var tx = await harness.BeginAsync();
        for (ulong i = 1; i <= 96; i++) { await index.InsertAsync(tx, i, point); }
        await harness.CommitAsync(tx);

        var pages = index.Pages;
        int sidePages = 0, sideRecords = 0;
        foreach (var page in harness.Storage.GetOwnerIndexPages(HnswTestModel.Owner))
        {
            using var pin = harness.Storage.PageManager.GetPage(page);
            var body = pin.Page.AsBodySpan();
            if (!body[..2].SequenceEqual("HA"u8)) { continue; }
            sidePages++;
            sideRecords += BinaryPrimitives.ReadUInt16LittleEndian(body[6..]);
        }
        int promoted = Enumerable.Range(1, 96).Count(i => HnswGraph.AssignLevel((ulong)i, pages.M) > 0);
        sideRecords.ShouldBe(dimension == 2000 ? 96 : promoted);
        sidePages.ShouldBeInRange(1, sideRecords - 1);

        // Pin storage capacity independently of the selection heuristic. The middle
        // node has two permanent links and the supplied navigation list excludes both.
        const ulong middle = 40;
        long address = pages.ReadLatest(middle);
        var navigation = Enumerable.Range(1, 2 * pages.M).Select(i => pages.ReadLatest((ulong)i)).ToArray();
        using var bracket = harness.Storage.BeginTransaction();
        pages.Latch.EnterWrite();
        try
        {
            pages.Claim(bracket);
            pages.SetNeighbors(bracket, address, 0, navigation);
            Span<long> links = stackalloc long[navigation.Length + 2];
            pages.ReadNeighbors(address, 0, links).ShouldBe(links.Length);
            links[0].ShouldBe(pages.ReadLatest(middle - 1));
            links[1].ShouldBe(pages.ReadLatest(middle + 1));
            links[2..].ToArray().ShouldBe(navigation);
        }
        finally { pages.Latch.ExitWrite(); }
        bracket.Commit();
    }
    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - HNSW: rollback restores the packed side-page tail across rollover")]
    public async Task InsertAsync_RollbackAfterSidePageRollover_ShouldRestoreExistingSideRecords()
    {
        await using var harness = new IndexTestHarness();
        var (_, index) = await HnswTestModel.CreateAsync(harness, 2000);
        var vector = DatabaseVector.Create(new float[2000]);
        var first = await harness.BeginAsync();
        for (ulong i = 0; i < 46; i++) { await index.InsertAsync(first, i, vector); }
        await harness.CommitAsync(first);
        long tail;
        byte[] oldSide;
        using (var root = harness.Storage.PageManager.GetPage(index.Registration.RootPageId))
        { tail = BinaryPrimitives.ReadInt64LittleEndian(root.Page.AsBodySpan()[32..]); }
        using (var side = harness.Storage.PageManager.GetPage(tail))
        { oldSide = side.Page.AsBodySpan().ToArray(); }

        var writer = await harness.BeginAsync();
        for (ulong i = 46; i < 62; i++) { await index.InsertAsync(writer, i, vector); }
        using (var root = harness.Storage.PageManager.GetPage(index.Registration.RootPageId))
        { BinaryPrimitives.ReadInt64LittleEndian(root.Page.AsBodySpan()[32..]).ShouldNotBe(tail); }
        await harness.RollbackAsync(writer);

        using (var root = harness.Storage.PageManager.GetPage(index.Registration.RootPageId))
        { BinaryPrimitives.ReadInt64LittleEndian(root.Page.AsBodySpan()[32..]).ShouldBe(tail); }
        using (var side = harness.Storage.PageManager.GetPage(tail))
        { side.Page.AsBodySpan().SequenceEqual(oldSide).ShouldBeTrue(); }
        var retry = await harness.BeginAsync();
        await index.InsertAsync(retry, 46, vector);
        await harness.CommitAsync(retry);
        HnswTestModel.Walk(index).ShouldBe(Enumerable.Range(0, 47).Select(i => (ulong)i));
    }

}
