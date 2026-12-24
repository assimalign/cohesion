using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Graph.Internal;
using Assimalign.Cohesion.Database.Graph.Protocol;
using Assimalign.Cohesion.Database.Graph.Tests.TestObjects;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Storage.Units;
using Assimalign.Cohesion.Database.Transactions;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Graph.Storage.Tests;

public sealed partial class GraphStoreTests
{
    [Theory(DisplayName = "Cohesion Test [Graph.Storage] - Typed record boundaries keep exactly fitting values inline")]
    [InlineData(false, 0)]
    [InlineData(false, 1)]
    [InlineData(true, 0)]
    [InlineData(true, 1)]
    public async Task Encode_OverflowThreshold_ShouldRoundTripEitherSide(bool point, int excess)
    {
        await using var fixture = new Fixture();
        var writer = await fixture.Begin();
        ulong id = (ulong)fixture.Storage.ReserveTransactionSequence();
        object value = point ? GraphPoint.Create(4979, 1, 2, 3) : Embedding(16, 9);
        var properties = new Dictionary<string, object?> { ["v"] = value, ["pad"] = new string('a', 256) };
        var node = new StoredGraphNode(id, [], properties);
        var record = new GraphRecord(1, id, node, LabelIds: []);
        int empty = GraphRecordCodec.Encode(record, writer.Sequence).Length - 256;
        properties["pad"] = new string('b', SlottedPage.MaxRecordSize + excess - empty);

        byte[] bytes = GraphRecordCodec.Encode(record, writer.Sequence);
        bytes.Length.ShouldBe(SlottedPage.MaxRecordSize + excess);
        bytes[17].ShouldBe((byte)6);
        int tag = bytes.Length - (point ? 30 : 74);
        bytes[tag].ShouldBe(point ? (byte)15 : (byte)14);
        if (!point) { bytes[(tag + 5)..].ShouldBe(DatabaseValueCodec.EncodeComponent(value)); }
        GraphRecordCodec.Decode(bytes).Node!.Value.Properties["v"].ShouldBe(value);
        await fixture.Store.CreateNodeAsync(node, TestLabelIds.All, writer);
        fixture.Storage.GetOwnerPages(GraphStore.OverflowOwner).Count.ShouldBe(excess == 0 ? 0 : 2);
        fixture.Store.FindNode(id, writer.Snapshot)!.Value.Properties["v"].ShouldBe(value);
        await fixture.Coordinator.RollbackAsync(writer);
        fixture.Storage.GetOwnerPages(GraphStore.OverflowOwner).ShouldBeEmpty();

        var malformed = bytes.ToArray();
        BinaryPrimitives.WriteInt32LittleEndian(malformed.AsSpan(tag + 1), int.MaxValue);
        Should.Throw<StorageCorruptionException>(() => GraphRecordCodec.Decode(malformed, (PageId)2, 3))
            .SlotIndex.ShouldBe(3);
        Should.Throw<StorageCorruptionException>(() => GraphRecordCodec.Decode(bytes[..^1]));
    }

    [Theory(DisplayName = "Cohesion Test [Graph.Storage] - Invalid or noncanonical point bytes report the record location")]
    [InlineData("wrapped-longitude")]
    [InlineData("negative-zero-x")]
    [InlineData("negative-zero-y")]
    [InlineData("negative-zero-z")]
    [InlineData("dimension")]
    [InlineData("srid")]
    [InlineData("latitude")]
    public void Decode_InvalidStoredPoint_ShouldReportCorruption(string damage)
    {
        var point = damage == "dimension" ? GraphPoint.Create(4326, 11, 22) : GraphPoint.Create(4979, 11, 22, 33);
        var node = new StoredGraphNode(1, [], Properties("p", point));
        byte[] bytes = GraphRecordCodec.Encode(new GraphRecord(1, 1, node, LabelIds: []), new TransactionSequence(7));
        var field = bytes.AsSpan(bytes.Length - (point.Z.HasValue ? 30 : 22));
        field[0].ShouldBe((byte)15);
        switch (damage)
        {
            case "wrapped-longitude": BinaryPrimitives.WriteDoubleLittleEndian(field[6..], 181); break;
            case "negative-zero-x": BinaryPrimitives.WriteInt64LittleEndian(field[6..], long.MinValue); break;
            case "negative-zero-y": BinaryPrimitives.WriteInt64LittleEndian(field[14..], long.MinValue); break;
            case "negative-zero-z": BinaryPrimitives.WriteInt64LittleEndian(field[22..], long.MinValue); break;
            case "dimension": field[5] = 1; break;
            case "srid": BinaryPrimitives.WriteInt32LittleEndian(field[1..], 99); break;
            case "latitude": BinaryPrimitives.WriteDoubleLittleEndian(field[14..], 91); break;
        }

        var failure = Should.Throw<StorageCorruptionException>(() => GraphRecordCodec.Decode(bytes, (PageId)2, 3));
        failure.PageId.ShouldBe((PageId)2);
        failure.SlotIndex.ShouldBe(3);
    }

    [Fact(DisplayName = "Cohesion Test [Graph.Storage] - Multiple typed fields share a suffix spanning many pages")]
    public async Task Encode_OverflowWithManyPoints_ShouldRoundTripAllProperties()
    {
        await using var fixture = new Fixture();
        var writer = await fixture.Begin();
        var properties = new Dictionary<string, object?>();
        for (int i = 0; i < 1000; i++)
        {
            properties.Add($"p{i}", i % 2 == 0 ? GraphPoint.Create(0, i, -i) : GraphPoint.Create(9157, -i, i, i + 0.5));
        }
        properties["a"] = Embedding(16_000, 1);
        properties["z"] = Embedding(16_000, 5);
        ulong id = (ulong)fixture.Storage.ReserveTransactionSequence();
        var node = new StoredGraphNode(id, [], properties);
        var bytes = GraphRecordCodec.Encode(new GraphRecord(1, id, node, LabelIds: []), writer.Sequence);
        bytes.Length.ShouldBeGreaterThan(18 * SlottedPage.MaxRecordSize);
        var decoded = GraphRecordCodec.Decode(bytes).Node!.Value.Properties;
        await fixture.Store.CreateNodeAsync(node, TestLabelIds.All, writer);
        var stored = fixture.Store.FindNode(id, writer.Snapshot)!.Value.Properties;
        foreach (var (name, value) in properties)
        {
            decoded[name].ShouldBe(value);
            stored[name].ShouldBe(value);
        }
        await fixture.Coordinator.RollbackAsync(writer);
        fixture.Storage.GetOwnerPages(GraphStore.OverflowOwner).ShouldBeEmpty();
    }

    [Fact(DisplayName = "Cohesion Test [Graph.Storage] - Logical size and ordinary field limits are independent")]
    public async Task Encode_OverflowLimits_ShouldRefuseBeforePageAllocation()
    {
        await using var fixture = new Fixture();
        var writer = await fixture.Begin();
        var vector = Embedding(16_000, 1);
        var properties = new Dictionary<string, object?> { ["a"] = vector, ["pad"] = new string('x', SlottedPage.MaxRecordSize) };
        ulong id = (ulong)fixture.Storage.ReserveTransactionSequence();
        var node = new StoredGraphNode(id, [], properties);
        await Should.ThrowAsync<GraphElementTooLargeException>(async () =>
            await fixture.Store.CreateNodeAsync(node, TestLabelIds.All, writer));
        properties.Clear();
        for (int i = 0; i < 263; i++) { properties.Add($"v{i}", vector); }
        await Should.ThrowAsync<GraphElementTooLargeException>(async () =>
            await fixture.Store.CreateNodeAsync(node, TestLabelIds.All, writer));
        fixture.Storage.GetOwnerPages(GraphStore.OverflowOwner).ShouldBeEmpty();
        await fixture.Coordinator.RollbackAsync(writer);
    }

    [Theory(DisplayName = "Cohesion Test [Graph.Storage] - Invalid links and foreign chunks fail at a bounded read")]
    [InlineData("cycle")]
    [InlineData("early-end")]
    [InlineData("foreign-version")]
    [InlineData("remainder")]
    public async Task FindNode_OverflowCorruption_ShouldRejectBrokenChain(string fault)
    {
        await using var fixture = new Fixture();
        var writer = await fixture.Begin();
        ulong id = (ulong)fixture.Storage.ReserveTransactionSequence();
        await fixture.Store.CreateNodeAsync(new(id, [], Properties("v", Embedding(16_000, 2))), TestLabelIds.All, writer);
        ulong head;
        using (var roots = fixture.Storage.GetUnitIterator(2))
        {
            roots.MoveNext().ShouldBeTrue();
            head = BinaryPrimitives.ReadUInt64LittleEndian(roots.Current.Data.Span[^8..]);
        }
        var (page, slot) = GraphStorage.UnpackLocation(head);
        byte[] chunk = fixture.Storage.ReadEntry(page, slot).ToArray();
        switch (fault)
        {
            case "cycle": BinaryPrimitives.WriteUInt64LittleEndian(chunk.AsSpan(38), head); break;
            case "early-end": BinaryPrimitives.WriteUInt64LittleEndian(chunk.AsSpan(38), 0); break;
            case "foreign-version": chunk[26] ^= 1; break;
            case "remainder": chunk[34] ^= 1; break;
        }
        using (var bracket = fixture.Storage.BeginTransaction())
        {
            fixture.Storage.UpdateEntry(bracket, page, slot, chunk);
            var failure = Should.Throw<StorageCorruptionException>(() => fixture.Store.FindNode(id, writer.Snapshot));
            failure.PageId.ShouldBe(page);
            failure.SlotIndex.ShouldBe(slot);
            bracket.Rollback();
        }
        await fixture.Coordinator.RollbackAsync(writer);
    }

    [Fact(DisplayName = "Cohesion Test [Graph.Storage] - Snapshot pins both the old vector and its final partial page until purge")]
    public async Task Update_OverflowSnapshot_ShouldKeepPriorChainUntilPurge()
    {
        await using var fixture = new Fixture();
        var first = Embedding(16_000, 3);
        var second = Embedding(12_345, 5);
        var seed = await fixture.Begin();
        var node = await fixture.Store.CreateNodeAsync(new((ulong)fixture.Storage.ReserveTransactionSequence(), ["N"], Properties("v", first)), TestLabelIds.All, seed);
        await fixture.Coordinator.CommitAsync(seed);
        var old = await fixture.Begin();
        var writer = await fixture.Begin();
        await fixture.Store.UpdateNodeAsync(node.Id, ["N"], Properties("v", second), TestLabelIds.All, writer);
        Read(old).ShouldBe(first);
        Read(writer).ShouldBe(second);
        await fixture.Coordinator.CommitAsync(writer);
        var newer = await fixture.Begin();
        Read(newer).ShouldBe(second);
        fixture.Coordinator.RunVersionPurgePass(default).ShouldBe(0);
        Read(old).ShouldBe(first);
        // The later snapshot also retains the low watermark captured while old was active.
        await fixture.Coordinator.RollbackAsync(newer);
        await fixture.Coordinator.RollbackAsync(old);
        newer = await fixture.Begin();
        fixture.Coordinator.RunVersionPurgePass(default).ShouldBeGreaterThan(0);
        Read(newer).ShouldBe(second);
        fixture.Storage.GetOwnerPages(GraphStore.OverflowOwner).Count.ShouldBe(7);

        var delete = await fixture.Begin();
        await fixture.Store.DeleteNodeAsync(node.Id, false, delete);
        await fixture.Coordinator.CommitAsync(delete);
        fixture.Coordinator.RunVersionPurgePass(default).ShouldBe(0);
        Read(newer).ShouldBe(second);
        await fixture.Coordinator.RollbackAsync(newer);
        fixture.Coordinator.RunVersionPurgePass(default).ShouldBeGreaterThan(0);
        fixture.Storage.GetOwnerPages(GraphStore.OverflowOwner).ShouldBeEmpty();

        DatabaseVector Read(TransactionContext context)
            => (DatabaseVector)fixture.Store.FindNode(node.Id, context.Snapshot)!.Value.Properties["v"]!;
    }

    [Fact(DisplayName = "Cohesion Test [Graph.Storage] - Failed overflow update preserves the exception, version and ledger and returns its pages")]
    public async Task Update_OverflowStatementFailure_ShouldPreserveFailureAndVersionAndReturnPages()
    {
        await using var fixture = new Fixture();
        var initial = Embedding(16_000, 100);
        var seed = await fixture.Begin();
        var node = await fixture.Store.CreateNodeAsync(new((ulong)fixture.Storage.ReserveTransactionSequence(), ["N"], Properties("v", initial)), TestLabelIds.All, seed);
        await fixture.Coordinator.CommitAsync(seed);

        var writer = await fixture.Begin();
        var replacement = Embedding(16_000, 1);
        var properties = Properties("v", replacement);
        int tracked = fixture.Coordinator.VersionStore.TrackedVersionCount;
        int pagesBefore = fixture.Storage.GetOwnerPages(GraphStore.OverflowOwner).Count;
        var injected = new InvalidOperationException();
        fixture.Store.OnLabelIndexChanged = () => throw injected;
        var failure = await Should.ThrowAsync<InvalidOperationException>(UpdateAsync);
        fixture.Store.OnLabelIndexChanged = null;

        failure.ShouldBeSameAs(injected);
        fixture.Store.FindNode(node.Id, writer.Snapshot)!.Value.Properties["v"].ShouldBe(initial);
        fixture.Coordinator.VersionStore.TrackedVersionCount.ShouldBe(tracked);
        // The failed statement's bracket rolled back, so the pages it allocated are free again.
        fixture.Storage.GetOwnerPages(GraphStore.OverflowOwner).Count.ShouldBe(pagesBefore);

        await UpdateAsync();
        fixture.Store.FindNode(node.Id, writer.Snapshot)!.Value.Properties["v"].ShouldBe(replacement);
        fixture.Storage.GetOwnerPages(GraphStore.OverflowOwner).Count.ShouldBeGreaterThan(pagesBefore);
        await fixture.Coordinator.CommitAsync(writer);

        async Task UpdateAsync()
            => await fixture.Store.UpdateNodeAsync(node.Id, ["N"], properties, TestLabelIds.All, writer);
    }

    [Theory(DisplayName = "Cohesion Test [Graph.Storage] - Every journal frame and page write recovers an intact overflow version with no lost pages")]
    [InlineData("create")]
    [InlineData("replace")]
    [InlineData("free")]
    public async Task Recover_OverflowWriteBoundaries_ShouldReclaimUnreachablePages(string action)
    {
        var data = new RecordingStream();
        var journal = new MemoryStream();
        using var storage = GraphStorage.Create(data, journal, new MemoryStream(), "overflow");
        await using var coordinator = new TransactionCoordinator(storage, storage.WriteAheadJournal, storage.Records);
        var store = GraphStore.Open(storage, coordinator);
        var seed = await coordinator.BeginAsync(IsolationLevel.Snapshot);
        // Keep the entity page live even after deleting the test node.
        await store.CreateNodeAsync(new((ulong)storage.ReserveTransactionSequence(), [], _empty), TestLabelIds.All, seed);
        ulong id = (ulong)storage.ReserveTransactionSequence();
        DatabaseVector? before = action == "create" ? null : Embedding(9_123, 6);
        DatabaseVector? after = action == "free" ? null : Embedding(16_000, 101);
        if (before is not null) { await store.CreateNodeAsync(new(id, [], Properties("v", before)), TestLabelIds.All, seed); }
        await coordinator.CommitAsync(seed);
        coordinator.Checkpoint();
        var manager = storage.PageManager;
        long basePages = manager.PageCount - manager.FreePageCount - storage.GetOwnerPages(GraphStore.OverflowOwner).Count;
        byte[] start = data.ToArray();
        int initialLength = (int)journal.Length;
        var images = new List<(byte[] Data, byte[] Journal)>();
        data.Written = () => images.Add((data.ToArray(), journal.ToArray()));

        var writer = await coordinator.BeginAsync(IsolationLevel.Snapshot);
        if (before is null) { await store.CreateNodeAsync(new(id, [], Properties("v", after)), TestLabelIds.All, writer); }
        else if (after is null) { await store.DeleteNodeAsync(id, false, writer); }
        else { await store.UpdateNodeAsync(id, [], Properties("v", after), TestLabelIds.All, writer); }
        storage.WriteAheadJournal.Flush();
        storage.WriteBackDirtyPages(int.MaxValue);
        await coordinator.CommitAsync(writer);
        storage.WriteAheadJournal.Flush();
        int committed = (int)journal.Length;
        coordinator.RunVersionPurgePass(default);
        storage.WriteAheadJournal.Flush();
        storage.WriteBackDirtyPages(int.MaxValue);
        data.Written = null;

        byte[] log = journal.ToArray();
        int frames = 0;
        for (int end = initialLength; end < log.Length;)
        {
            // Length and magic precede the frame body. CRC32C follows it.
            end += 12 + BinaryPrimitives.ReadInt32LittleEndian(log.AsSpan(end));
            await VerifyAsync(start, log[..end]);
            frames++;
        }
        frames.ShouldBeGreaterThan(5);
        images.Count.ShouldBeGreaterThan(0);
        foreach (var (pages, wal) in images) { await VerifyAsync(pages, wal); }

        async Task VerifyAsync(byte[] pages, byte[] wal)
        {
            DatabaseVector? expected = wal.Length >= committed ? after : before;
            using var image = GraphStorage.Open(Clone(new MemoryStream(pages)), Clone(new MemoryStream(wal)), new MemoryStream());
            await using var recovery = new TransactionCoordinator(image, image.WriteAheadJournal, image.Records);
            GraphStore.EnsureIndexFormat(image);
            var plan = recovery.AnalyzeAndScrub();
            var reopened = GraphStore.Open(image, recovery);
            await reopened.RecoverIndexesAsync(plan.Aborted);
            recovery.CompleteRecovery();
            recovery.RunVersionPurgePass(CancellationToken.None);
            var reader = await recovery.BeginAsync(IsolationLevel.Snapshot);
            var actual = reopened.FindNode(id, reader.Snapshot);
            (actual is null).ShouldBe(expected is null);
            if (expected is not null) { actual!.Value.Properties["v"].ShouldBe(expected); }
            int count = expected is null ? 0 : expected.Dimension == 16_000 ? 8 : 5;
            image.GetOwnerPages(GraphStore.OverflowOwner).Count.ShouldBe(count);
            (image.PageManager.PageCount - image.PageManager.FreePageCount).ShouldBe(basePages + count);
            await recovery.RollbackAsync(reader);
        }
    }

    private static DatabaseVector Embedding(int dimension, int seed)
        => DatabaseVector.Create(Enumerable.Range(0, dimension).Select(i => (float)(seed - i)).ToArray());

    private sealed class RecordingStream : MemoryStream
    {
        internal Action? Written { get; set; }
        public override void Write(byte[] buffer, int offset, int count)
        {
            base.Write(buffer, offset, count);
            Written?.Invoke();
        }
    }
}
