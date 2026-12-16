using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Indexing.Tests.TestObjects;
using Assimalign.Cohesion.Database.Transactions;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Indexing.Tests;

public sealed class HnswCorruptionTests
{
    [Theory(DisplayName = "Cohesion Test [Database.Indexing] - HNSW: distance and row preparation refuse a nonfinite stored coordinate")]
    [InlineData(VectorMetric.L2, 5, float.NaN)]
    [InlineData(VectorMetric.Cosine, 1999, float.PositiveInfinity)]
    public async Task Search_NonfiniteStoredCoordinate_ShouldReportDamagedPage(VectorMetric metric, int coordinate, float damage)
    {
        await using var harness = new IndexTestHarness();
        var (_, index) = await HnswTestModel.CreateAsync(harness, 2000, metric);
        var zero = DatabaseVector.Create(new float[2000]);
        var writer = await harness.BeginAsync();
        await index.InsertAsync(writer, 1, zero);
        await harness.CommitAsync(writer);
        long id = index.Pages.ReadTail();
        using (var transaction = harness.Storage.BeginTransaction())
        {
            using (var element = harness.Storage.OpenPageForWrite(transaction, id))
            {
                // One wide record per page: four header bytes, then forty stamp/link bytes.
                var value = element.Page.AsBodySpan()[(4 + 40 + sizeof(float) * coordinate)..];
                BinaryPrimitives.WriteSingleLittleEndian(value, damage);
                element.MarkDirty();
            }
            transaction.Commit();
        }

        Should.Throw<IndexCorruptionException>(() => index.Search(PostingTestModel.View(), zero, 1)).PageId.ShouldBe(id);
        var row = new float[2000];
        Should.Throw<IndexCorruptionException>(() => index.Pages.CopyVector(id, row, out _)).PageId.ShouldBe(id);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - HNSW: a neighbor pointing outside the file reports index corruption")]
    public async Task Search_UnallocatedNeighbor_ShouldReportDamagedAddress()
    {
        await using var harness = new IndexTestHarness();
        var (_, index) = await HnswTestModel.CreateAsync(harness, 2000);
        var point = DatabaseVector.Create(new float[2000]);
        var writer = await harness.BeginAsync();
        await index.InsertAsync(writer, 1, point);
        await harness.CommitAsync(writer);

        // A wide element occupies its own page and its base list lives on HA.
        // Follow the side record's page/slot address and corrupt the first link.
        long side;
        using (var element = harness.Storage.PageManager.GetPage(index.Pages.ReadTail()))
        { side = BinaryPrimitives.ReadInt64LittleEndian(element.Page.AsBodySpan()[(4 + 24)..]); }
        using (var damage = harness.Storage.BeginTransaction())
        {
            using (var pin = harness.Storage.OpenPageForWrite(damage, side >> 10))
            {
                var body = pin.Page.AsBodySpan();
                int directory = body.Length - sizeof(ushort) * ((int)(side & 1023) + 1);
                int start = BinaryPrimitives.ReadUInt16LittleEndian(body[directory..]);
                BinaryPrimitives.WriteUInt32LittleEndian(body[(start + 24)..], uint.MaxValue);
                pin.MarkDirty();
            }
            damage.Commit();
        }

        var failure = Should.Throw<IndexCorruptionException>(() => index.Search(PostingTestModel.View(), point, 1));
        failure.PageId.ShouldBe((long)uint.MaxValue);
        failure.Message.ShouldStartWith(IndexCorruptionException.ErrorCode);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - HNSW: a shared side page refuses a record belonging to another element")]
    public async Task DeleteAsync_SideAddressOfAnotherElement_ShouldRefuseBeforeChangingStamps()
    {
        await using var harness = new IndexTestHarness();
        var (_, index) = await HnswTestModel.CreateAsync(harness, 2000);
        var vector = DatabaseVector.Create(new float[2000]);
        var writer = await harness.BeginAsync();
        await index.InsertAsync(writer, 1, vector);
        long first = index.Pages.ReadTail();
        await index.InsertAsync(writer, 2, vector);
        await harness.CommitAsync(writer);

        long other;
        using (var second = harness.Storage.PageManager.GetPage(index.Pages.ReadTail()))
        { other = BinaryPrimitives.ReadInt64LittleEndian(second.Page.AsBodySpan()[(4 + 24)..]); }
        using (var damage = harness.Storage.BeginTransaction())
        {
            using (var element = harness.Storage.OpenPageForWrite(damage, first))
            {
                var pointer = element.Page.AsBodySpan()[(4 + 24)..];
                long original = BinaryPrimitives.ReadInt64LittleEndian(pointer);
                (original >> 10).ShouldBe(other >> 10);
                original.ShouldNotBe(other);
                BinaryPrimitives.WriteInt64LittleEndian(pointer, other);
                element.MarkDirty();
            }
            damage.Commit();
        }
        var transaction = await harness.BeginAsync();
        var failure = await Should.ThrowAsync<IndexCorruptionException>(async () => await index.DeleteAsync(transaction, 1));
        failure.PageId.ShouldBe(other >> 10);
        await harness.RollbackAsync(transaction);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - HNSW: a shortened append position cannot overwrite an existing side record")]
    public async Task InsertAsync_ShortenedUsedExtent_ShouldRefuseSideAllocation()
    {
        await using var harness = new IndexTestHarness();
        var (_, index) = await HnswTestModel.CreateAsync(harness, 2000);
        var vector = DatabaseVector.Create(new float[2000]);
        var writer = await harness.BeginAsync();
        await index.InsertAsync(writer, 1, vector);
        await index.InsertAsync(writer, 2, vector);
        await harness.CommitAsync(writer);

        long sidePage;
        using (var root = harness.Storage.PageManager.GetPage(index.Registration.RootPageId))
        { sidePage = BinaryPrimitives.ReadInt64LittleEndian(root.Page.AsBodySpan()[32..]); }
        using (var damage = harness.Storage.BeginTransaction())
        {
            using (var pin = harness.Storage.OpenPageForWrite(damage, sidePage))
            {
                var used = pin.Page.AsBodySpan()[4..];
                int previous = BinaryPrimitives.ReadUInt16LittleEndian(used);
                BinaryPrimitives.WriteUInt16LittleEndian(used, (ushort)(previous - 8));
                pin.MarkDirty();
            }
            damage.Commit();
        }
        byte[] before;
        using (var pin = harness.Storage.PageManager.GetPage(sidePage))
        { before = pin.Page.AsBodySpan().ToArray(); }
        var rejected = await harness.BeginAsync();
        var failure = await Should.ThrowAsync<IndexCorruptionException>(async () => await index.InsertAsync(rejected, 3, vector));
        failure.PageId.ShouldBe(sidePage);
        using (var pin = harness.Storage.PageManager.GetPage(sidePage))
        { pin.Page.AsBodySpan().SequenceEqual(before).ShouldBeTrue(); }
        await harness.RollbackAsync(rejected);
        index.Pages.ReadLatest(3).ShouldBe(0);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - HNSW: a damaged occupied count cannot reclaim a page holding another element")]
    public async Task PruneAsync_UndercountedElementPage_ShouldRefuseWholePageReuse()
    {
        await using var harness = new IndexTestHarness();
        var (_, graph) = await HnswTestModel.CreateAsync(harness);
        var vector = HnswTestModel.Point(1);
        using (var seed = harness.Storage.BeginTransaction())
        {
            await graph.InsertAsync(seed, PostingTestModel.View(10), 1, vector);
            await graph.InsertAsync(seed, PostingTestModel.View(10), 2, vector);
            seed.Commit();
        }
        using (var delete = harness.Storage.BeginTransaction())
        {
            await graph.DeleteAsync(delete, PostingTestModel.View(20), 1);
            delete.Commit();
        }
        // Both narrow elements fit on the same HE page. Claim only one is
        // occupied while preserving the other slot's live record marker.
        long damaged = 0;
        using (var damage = harness.Storage.BeginTransaction())
        {
            foreach (var page in harness.Storage.GetOwnerIndexPages(HnswTestModel.Owner))
            {
                using var pin = harness.Storage.OpenPageForWrite(damage, page);
                var body = pin.Page.AsBodySpan();
                if (!body[..2].SequenceEqual("HE"u8)) { continue; }
                body[^7].ShouldBe((byte)2);
                body[^7] = 1;
                damaged = (long)page;
                pin.MarkDirty();
                break;
            }
            damage.Commit();
        }
        damaged.ShouldBeGreaterThan(0);

        var failure = await Should.ThrowAsync<IndexCorruptionException>(async () =>
            await harness.IndexManager.PruneAsync(new(21)));

        failure.PageId.ShouldBe(damaged);
        graph.Search(PostingTestModel.View(), vector, 10).ToArray().ShouldBe(new VectorMatch[] { new(2, 0) });
    }

    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - HNSW: recovery refuses a backward edge without its forward counterpart")]
    public async Task PurgeWritersAsync_SkippedChainMember_ShouldReportCorruption()
    {
        await using var harness = new IndexTestHarness();
        var (_, index) = await HnswTestModel.CreateAsync(harness, 2000);
        var point = DatabaseVector.Create(new float[2000]);
        var writer = await harness.BeginAsync();
        await index.InsertAsync(writer, 1, point);
        long first = index.Pages.ReadTail();
        await index.InsertAsync(writer, 2, point);
        await index.InsertAsync(writer, 3, point);
        await harness.CommitAsync(writer);

        // The tail now names the first element as its predecessor. The first
        // element still names the second as its successor.
        using (var damage = harness.Storage.BeginTransaction())
        {
            using (var pin = harness.Storage.OpenPageForWrite(damage, index.Pages.ReadTail()))
            {
                BinaryPrimitives.WriteUInt32LittleEndian(pin.Page.AsBodySpan()[(4 + 32)..], (uint)first);
                pin.MarkDirty();
            }
            damage.Commit();
        }

        using var recovery = harness.Storage.BeginTransaction();
        var aborted = new HashSet<TransactionSequence> { new(999) };
        var failure = await Should.ThrowAsync<IndexCorruptionException>(async () =>
            await harness.IndexManager.PurgeWritersAsync(recovery, aborted));
        failure.PageId.ShouldBe(first);
    }
}
