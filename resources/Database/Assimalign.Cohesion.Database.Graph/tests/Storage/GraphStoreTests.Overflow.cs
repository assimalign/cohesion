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
using Assimalign.Cohesion.Database.Graph.Storage.Tests.TestObjects;
using Assimalign.Cohesion.Database.Graph.Tests.TestObjects;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Storage.Units;
using Assimalign.Cohesion.Database.Transactions;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Graph.Storage.Tests;

public sealed partial class GraphStoreTests
{
    [Theory(DisplayName = "Cohesion Test [Graph.Storage] - A record that fits stays whole, and one byte more moves the largest value only")]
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
        bytes[17].ShouldBe((byte)7);
        int tag = bytes.Length - (point ? 30 : 74);
        bytes[tag].ShouldBe(point ? (byte)15 : (byte)14);
        if (!point) { bytes[(tag + 5)..].ShouldBe(DatabaseValueCodec.EncodeComponent(value)); }
        GraphRecordCodec.Decode(bytes).Node!.Value.Properties["v"].ShouldBe(value);
        await fixture.Store.CreateNodeAsync(node, TestLabelIds.All, writer);
        fixture.Storage.GetOwnerPages(GraphStore.OverflowOwner).Count.ShouldBe(excess);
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

    [Fact(DisplayName = "Cohesion Test [Graph.Storage] - A property map past one record leaves as a whole beside the large vectors")]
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

    [Fact(DisplayName = "Cohesion Test [Graph.Storage] - Vectors past 16 MiB are refused before a page is allocated")]
    public async Task Encode_OverflowLimits_ShouldRefuseBeforePageAllocation()
    {
        await using var fixture = new Fixture();
        var writer = await fixture.Begin();
        var vector = Embedding(16_000, 1);
        var properties = new Dictionary<string, object?>();
        for (int i = 0; i < 263; i++) { properties.Add($"v{i}", vector); }
        var node = new StoredGraphNode((ulong)fixture.Storage.ReserveTransactionSequence(), [], properties);
        await Should.ThrowAsync<GraphElementTooLargeException>(async () =>
            await fixture.Store.CreateNodeAsync(node, TestLabelIds.All, writer));
        fixture.Storage.GetOwnerPages(GraphStore.OverflowOwner).ShouldBeEmpty();
        await fixture.Coordinator.RollbackAsync(writer);
    }

    [Theory(DisplayName = "Cohesion Test [Graph.Storage] - Invalid links and foreign chunks fail at a bounded read")]
    [InlineData("cycle")]
    [InlineData("early-end")]
    [InlineData("late-end")]
    [InlineData("foreign-version")]
    [InlineData("foreign-node")]
    [InlineData("revision")]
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
            // The one 28-byte pointer and the pointer count end the root.
            head = BinaryPrimitives.ReadUInt64LittleEndian(roots.Current.Data.Span[^25..]);
        }
        var (page, slot) = GraphStorage.UnpackLocation(head);
        byte[] chunk = fixture.Storage.ReadEntry(page, slot).ToArray();
        while (fault == "late-end" && BinaryPrimitives.ReadUInt64LittleEndian(chunk.AsSpan(38)) is var next && next != 0)
        {
            (page, slot) = GraphStorage.UnpackLocation(next);
            chunk = fixture.Storage.ReadEntry(page, slot).ToArray();
        }
        switch (fault)
        {
            case "cycle":
            case "late-end": BinaryPrimitives.WriteUInt64LittleEndian(chunk.AsSpan(38), head); break;
            case "early-end": BinaryPrimitives.WriteUInt64LittleEndian(chunk.AsSpan(38), 0); break;
            case "foreign-version": chunk[0] ^= 1; break;
            case "foreign-node": chunk[18] ^= 1; break;
            case "revision": chunk[26] ^= 1; break;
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

    [Theory(DisplayName = "Cohesion Test [Graph.Storage] - Open reads no chain of a property and none of a deleted node")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Open_LostChain_ShouldFailOnlyWhereItIsRead(bool deleted)
    {
        // Arrange: a live node loses the chain of its property, a deleted one the chain of its labels.
        await using var fixture = new Fixture();
        var reader = await fixture.Begin();
        var writer = await fixture.Begin();
        ulong id = (ulong)fixture.Storage.ReserveTransactionSequence();
        var labels = LongLabels(deleted ? 3 : 1, 2900);
        await fixture.Store.CreateNodeAsync(new(id, [.. labels.Keys], deleted ? new Dictionary<string, object?>() : Properties("v", new string('v', 9000))), labels, writer);
        await fixture.Coordinator.CommitAsync(writer);
        if (deleted)
        {
            writer = await fixture.Begin();
            await fixture.Store.DeleteNodeAsync(id, detach: false, writer, CancellationToken.None);
            await fixture.Coordinator.CommitAsync(writer);
        }
        ulong head;
        using (var roots = fixture.Storage.GetUnitIterator(2))
        {
            roots.MoveNext().ShouldBeTrue();
            head = BinaryPrimitives.ReadUInt64LittleEndian(roots.Current.Data.Span[^25..]);
        }
        var (page, slot) = GraphStorage.UnpackLocation(head);
        using (var bracket = fixture.Storage.BeginTransaction())
        {
            fixture.Storage.DeleteEntry(bracket, page, slot);
            bracket.Commit();
        }

        // Act
        var store = GraphStore.Open(fixture.Storage, fixture.Coordinator);

        // Assert
        var latest = await fixture.Begin();
        if (deleted) { store.FindNode(id, latest.Snapshot).ShouldBeNull(); }
        else { Should.Throw<StorageCorruptionException>(() => store.FindNode(id, latest.Snapshot)); }
        await fixture.Coordinator.RollbackAsync(latest);
        await fixture.Coordinator.RollbackAsync(reader);
    }

    [Theory(DisplayName = "Cohesion Test [Graph.Storage] - A damaged list of chains fails at the record that holds it")]
    [InlineData("no-pointers")]
    [InlineData("many-pointers")]
    [InlineData("length")]
    [InlineData("location")]
    [InlineData("value-index")]
    [InlineData("labels-index")]
    public async Task FindNode_OverflowRootCorruption_ShouldReportTheRecord(string fault)
    {
        // Arrange: the root holds the labels marker, one property with a value marker, two pointers and their count.
        await using var fixture = new Fixture();
        var writer = await fixture.Begin();
        ulong id = (ulong)fixture.Storage.ReserveTransactionSequence();
        var labels = LongLabels(3, 2900);
        await fixture.Store.CreateNodeAsync(new(id, [.. labels.Keys], Properties("v", new string('v', 9000))), labels, writer);
        PageId page;
        int slot;
        byte[] root;
        using (var roots = fixture.Storage.GetUnitIterator(2))
        {
            roots.MoveNext().ShouldBeTrue();
            (page, slot) = (roots.Current.PageId, roots.Current.SlotIndex);
            root = roots.Current.Data.ToArray();
        }
        root.Length.ShouldBe(34 + 4 + 4 + 2 + 2 + 2 * 28 + 1);
        root[^1].ShouldBe((byte)2);
        switch (fault)
        {
            case "no-pointers": root[^1] = 0; break;
            case "many-pointers": root[^1] = 9; break;
            case "length": BinaryPrimitives.WriteInt32LittleEndian(root.AsSpan(46), -1); break;
            case "location": BinaryPrimitives.WriteUInt64LittleEndian(root.AsSpan(50), 0); break;
            case "value-index": root[45] = 2; break;
            case "labels-index": BinaryPrimitives.WriteInt32LittleEndian(root.AsSpan(34), ~2); break;
        }

        // Act and assert
        using (var bracket = fixture.Storage.BeginTransaction())
        {
            fixture.Storage.UpdateEntry(bracket, page, slot, root);
            var failure = Should.Throw<StorageCorruptionException>(() => fixture.Store.FindNode(id, writer.Snapshot));
            failure.PageId.ShouldBe(page);
            failure.SlotIndex.ShouldBe(slot);
            bracket.Rollback();
        }
        await fixture.Coordinator.RollbackAsync(writer);
    }

    [Theory(DisplayName = "Cohesion Test [Graph.Storage] - A value whose chain is not named in order fails, also for a reader of another property")]
    [InlineData("repeated")]
    [InlineData("swapped")]
    [InlineData("lost")]
    [InlineData("entries")]
    [InlineData("names")]
    [InlineData("map")]
    [InlineData("map-entries")]
    [InlineData("map-repeated")]
    [InlineData("map-negative")]
    [InlineData("map-huge")]
    public async Task Read_OverflowIndexCorruption_ShouldReportTheRecord(string fault)
    {
        // Arrange: two values leave the record, then its labels or its property map.
        await using var fixture = new Fixture();
        var writer = await fixture.Begin();
        ulong id = (ulong)fixture.Storage.ReserveTransactionSequence();
        bool chained = fault.StartsWith("map", StringComparison.Ordinal);
        var labels = chained ? new Dictionary<string, Guid> { ["N"] = Guid.NewGuid() } : LongLabels(3, 2900);
        var properties = new Dictionary<string, object?> { ["a"] = new string('a', 9000), ["b"] = new string('b', 9000), ["n"] = 1L };
        for (int i = 0; chained && i < 9; i++) { properties[$"p{i}"] = new string('p', 1000); }
        await fixture.Store.CreateNodeAsync(new(id, [.. labels.Keys], properties), labels, writer);
        PageId page;
        int slot;
        using (var roots = fixture.Storage.GetUnitIterator(2))
        {
            roots.MoveNext().ShouldBeTrue();
            (page, slot) = (roots.Current.PageId, roots.Current.SlotIndex);
        }
        var (rootPage, rootSlot) = (page, slot);
        byte[] bytes = fixture.Storage.ReadEntry(page, slot).ToArray();
        bytes[^1].ShouldBe((byte)3);

        // The property map starts after the labels or in the first chunk of its chain.
        int map = 38;
        if (chained && fault != "map")
        {
            (page, slot) = GraphStorage.UnpackLocation(BinaryPrimitives.ReadUInt64LittleEndian(bytes.AsSpan(^25)));
            bytes = fixture.Storage.ReadEntry(page, slot).ToArray();
            map = 46;
        }
        if (fault != "map") { bytes[(map + 4)..(map + 12)].ShouldBe([1, (byte)'a', 16, 0, 1, (byte)'b', 16, 1]); }
        switch (fault)
        {
            case "repeated" or "map-repeated": bytes[map + 11] = 0; break;
            case "swapped": bytes[map + 7] = 1; bytes[map + 11] = 0; break;
            case "lost": bytes[map + 10] = 4; break;
            case "entries" or "map-entries": bytes[map]--; break;
            case "names": BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(34), ~0); break;
            case "map": BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(38 + 18), ~0); break;
            case "map-negative": BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(map), -1); break;
            case "map-huge": BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(map), int.MaxValue); break;
        }
        using (var bracket = fixture.Storage.BeginTransaction())
        {
            fixture.Storage.UpdateEntry(bracket, page, slot, bytes);
            bracket.Commit();
        }

        // Act: an index build reads its one property and leaves the other chains alone.
        var whole = Should.Throw<StorageCorruptionException>(() => fixture.Store.FindNode(id, writer.Snapshot));
        var named = await Should.ThrowAsync<StorageCorruptionException>(async () =>
            await fixture.Store.CreateIndexAsync(labels.Keys.First(), "n", writer));

        // Assert
        foreach (var failure in new[] { whole, named })
        {
            failure.PageId.ShouldBe(rootPage);
            failure.SlotIndex.ShouldBe(rootSlot);
        }
        await fixture.Coordinator.RollbackAsync(writer);
    }

    [Fact(DisplayName = "Cohesion Test [Graph.Storage] - A node with a damaged chain refuses an update and a delete and works again once repaired")]
    public async Task Mutate_DamagedChain_ShouldFailWithoutAChange()
    {
        // Arrange
        await using var fixture = new Fixture();
        var properties = new Dictionary<string, object?> { ["text"] = new string('t', 20_000), ["n"] = 1L };
        var writer = await fixture.Begin();
        ulong id = (ulong)fixture.Storage.ReserveTransactionSequence();
        await fixture.Store.CreateNodeAsync(new(id, [], properties), TestLabelIds.All, writer);
        await fixture.Coordinator.CommitAsync(writer);
        var chunks = Chunks(fixture.Storage);
        ulong head = chunks.Single(location => BinaryPrimitives.ReadInt32LittleEndian(Chunk(location).Span[34..]) > 20_000);
        var (page, slot) = GraphStorage.UnpackLocation(BinaryPrimitives.ReadUInt64LittleEndian(Chunk(head).Span[38..]));
        byte[] intact = fixture.Storage.ReadEntry(page, slot).ToArray(), damaged = [.. intact];
        damaged[34] ^= 1;
        Write(damaged);

        // Act
        writer = await fixture.Begin();
        var update = await Should.ThrowAsync<StorageCorruptionException>(async () =>
            await fixture.Store.UpdateNodeAsync(id, [], new Dictionary<string, object?>(properties) { ["n"] = 2L }, TestLabelIds.All, writer));
        var delete = await Should.ThrowAsync<StorageCorruptionException>(async () => await fixture.Store.DeleteNodeAsync(id, false, writer));
        await fixture.Coordinator.CommitAsync(writer);
        Write(intact);

        // Assert
        update.PageId.ShouldBe(page);
        update.SlotIndex.ShouldBe(slot);
        delete.PageId.ShouldBe(page);
        delete.SlotIndex.ShouldBe(slot);
        Chunks(fixture.Storage).ShouldBe(chunks, ignoreOrder: true);
        var reader = await fixture.Begin();
        fixture.Store.FindNode(id, reader.Snapshot)!.Value.Properties.ShouldBe(properties, ignoreOrder: true);
        await fixture.Coordinator.RollbackAsync(reader);
        await ShouldFreeEverythingAsync(fixture, id);

        ReadOnlyMemory<byte> Chunk(ulong location)
        {
            var (chunkPage, chunkSlot) = GraphStorage.UnpackLocation(location);
            return fixture.Storage.ReadEntry(chunkPage, chunkSlot);
        }

        void Write(byte[] bytes)
        {
            using var bracket = fixture.Storage.BeginTransaction();
            fixture.Storage.UpdateEntry(bracket, page, slot, bytes);
            bracket.Commit();
        }
    }

    [Theory(DisplayName = "Cohesion Test [Graph.Storage] - A count that its record cannot hold is refused before anything is allocated for it")]
    [InlineData(34)]
    [InlineData(38)]
    public void Decode_CountPastTheRecord_ShouldReportCorruption(int offset)
    {
        // Arrange: a node without labels, whose value is long enough for a small list of either kind.
        var node = new StoredGraphNode(1, [], Properties("p", new string('x', 170)));
        byte[] bytes = GraphRecordCodec.Encode(new GraphRecord(1, 1, node, LabelIds: []), new TransactionSequence(7));
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(offset), 170);

        // Act
        var failure = Should.Throw<StorageCorruptionException>(() => GraphRecordCodec.Decode(bytes, (PageId)2, 3));

        // Assert
        failure.InnerException.ShouldBeNull();
        failure.PageId.ShouldBe((PageId)2);
        failure.SlotIndex.ShouldBe(3);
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

    [Theory(DisplayName = "Cohesion Test [Graph.Storage] - Every journal frame and page write recovers one intact version with no lost pages")]
    [InlineData("create")]
    [InlineData("replace")]
    [InlineData("free")]
    [InlineData("keep")]
    [InlineData("shrink")]
    [InlineData("names")]
    [InlineData("map")]
    public async Task Recover_OverflowWriteBoundaries_ShouldReclaimUnreachablePages(string action)
    {
        var labels = LongLabels(4, 2900);
        string[] three = [.. labels.Keys.Take(3)];
        var vector = Embedding(9_123, 6);
        // Each state is its labels, its properties and the overflow pages it needs.
        (string[] Labels, Dictionary<string, object?> Properties, int Pages)? before = action switch
        {
            "create" => null,
            "keep" => ([], new() { ["v"] = vector, ["n"] = 1L, ["s"] = "old" }, 5),
            "names" => (three, new() { ["v"] = vector, ["n"] = 1L }, 6),
            "map" => ([], Small(20, 0), 3),
            _ => ([], new() { ["v"] = vector }, 5),
        };
        (string[] Labels, Dictionary<string, object?> Properties, int Pages)? after = action switch
        {
            "free" => null,
            "keep" => ([], new() { ["v"] = vector, ["n"] = 2L, ["s"] = "longer than before" }, 5),
            "shrink" => ([], new() { ["v"] = Embedding(16, 6) }, 0),
            "names" => ([.. labels.Keys], new() { ["v"] = vector, ["n"] = 2L }, 7),
            "map" => ([], Small(20, 1), 3),
            _ => ([], new() { ["v"] = Embedding(16_000, 101) }, 8),
        };
        var data = new RecordingStream();
        var journal = new MemoryStream();
        using var storage = GraphStorage.Create(data, journal, new MemoryStream(), "overflow");
        await using var coordinator = new TransactionCoordinator(storage, storage.WriteAheadJournal, storage.Records);
        var store = GraphStore.Open(storage, coordinator);
        var seed = await coordinator.BeginAsync(IsolationLevel.Snapshot);
        // Keep the entity and label pages live even after deleting the test node.
        await store.CreateNodeAsync(new((ulong)storage.ReserveTransactionSequence(), action == "names" ? [.. labels.Keys.Select(label => label[..8])] : [], _empty),
            labels.ToDictionary(label => label.Key[..8], label => label.Value), seed);
        ulong id = (ulong)storage.ReserveTransactionSequence();
        if (before is { } first) { await store.CreateNodeAsync(new(id, first.Labels, first.Properties), labels, seed); }
        await coordinator.CommitAsync(seed);
        coordinator.Checkpoint();
        storage.GetOwnerPages(GraphStore.OverflowOwner).Count.ShouldBe(before?.Pages ?? 0);
        var manager = storage.PageManager;
        long basePages = manager.PageCount - manager.FreePageCount - (before?.Pages ?? 0);
        byte[] start = data.ToArray();
        int initialLength = (int)journal.Length;
        var images = new List<(byte[] Data, byte[] Journal)>();
        data.Written = () => images.Add((data.ToArray(), journal.ToArray()));

        var writer = await coordinator.BeginAsync(IsolationLevel.Snapshot);
        if (after is not { } last) { await store.DeleteNodeAsync(id, false, writer); }
        else if (before is null) { await store.CreateNodeAsync(new(id, last.Labels, last.Properties), labels, writer); }
        else { await store.UpdateNodeAsync(id, last.Labels, last.Properties, labels, writer); }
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
            var expected = wal.Length >= committed ? after : before;
            await using var image = await GraphStoreImage.OpenAsync(pages, wal);
            var reader = await image.Coordinator.BeginAsync(IsolationLevel.Snapshot);
            var actual = image.Store.FindNode(id, reader.Snapshot);
            (actual is null).ShouldBe(expected is null);
            if (expected is { } state)
            {
                actual!.Value.Labels.ShouldBe(state.Labels, ignoreOrder: true);
                actual.Value.Properties.ShouldBe(state.Properties, ignoreOrder: true);
            }
            int count = expected?.Pages ?? 0;
            image.Storage.GetOwnerPages(GraphStore.OverflowOwner).Count.ShouldBe(count);
            (image.Storage.PageManager.PageCount - image.Storage.PageManager.FreePageCount).ShouldBe(basePages + count);
            await image.Coordinator.RollbackAsync(reader);
        }

        static Dictionary<string, object?> Small(int count, int seed)
            => Enumerable.Range(0, count).ToDictionary(i => $"p{i}", i => (object?)new string((char)('a' + (i + seed) % 26), 1000));
    }

    // Labels of one length whose first eight characters already differ.
    private static Dictionary<string, Guid> LongLabels(int count, int length)
        => Enumerable.Range(0, count).ToDictionary(i => $"L{i:D7}{new string('l', length - 8)}", _ => Guid.NewGuid());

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
