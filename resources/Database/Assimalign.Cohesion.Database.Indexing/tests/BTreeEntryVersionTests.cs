using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Indexing.Internal;
using Assimalign.Cohesion.Database.Indexing.Tests.TestObjects;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Indexing.Tests;

[Collection(TimingCollection.Name)]
public sealed class BTreeEntryVersionTests
{
    private static readonly IndexKey _key = IndexKey.FromInt64(42);
    private const ulong row = ulong.MaxValue;

    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - Steps count within a row and writer, checked")]
    public void Next_WriterChangesOrOverflows_ShouldResetOrThrow()
    {
        var version = new BTreeEntryVersion(new(9), uint.MaxValue - 1);
        version = version.Next(new(9));
        version.Step.ShouldBe(uint.MaxValue);
        version.Next(new(5)).ShouldBe(new BTreeEntryVersion(new(5), 0));
        Should.Throw<OverflowException>(() => version.Next(new(9)));
    }

    [Theory(DisplayName = "Cohesion Test [Database.Indexing] - Step fences resume visible and invisible runs in both directions")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OpenCursor_StepFences_ShouldResumeInsideOneWriter(bool bulk)
    {
        // Synthetic live entries expose the whole physical order to a cursor.
        await using var harness = new IndexTestHarness();
        var seed = await harness.BeginAsync();
        var tree = await harness.IndexManager.CreateIndexAsync(seed, 1, new("steps"));
        await harness.CommitAsync(seed);
        var key = BTreePayloadTests.Key(1);
        const int count = 610;
        var entries = Enumerable.Range(0, count)
            .Select(i => new BTreeBuildEntry(key, row, new(seed.Sequence, (uint)i))).ToArray();
        if (bulk) { tree.BulkBuild(entries).ToArray(); }
        else
        {
            new Random(411).Shuffle(entries);
            using var bracket = harness.Storage.BeginTransaction();
            foreach (var entry in entries)
            {
                var version = entry.Version;
                await tree.InsertVersionAsync(bracket, key, row, version.Writer, default, version.Step,
                    version.Step % 2 == 0 ? default : BitConverter.GetBytes(version.Step));
            }
            bracket.Commit();
        }
        BTreeShape.Read(harness.Storage, tree.RootPageId).Height.ShouldBeGreaterThan(2);

        foreach (bool reverse in new[] { false, true })
        {
            await using var cursor = tree.OpenCursor(BTreePayloadTests.Snapshot(), IndexKeyRange.All, reverse, versions: true);
            cursor.BatchSizeOverride = 3;
            for (int i = 0; i < count; i++)
            {
                uint step = (uint)(reverse ? count - i - 1 : i);
                (await cursor.MoveNextAsync()).ShouldBeTrue();
                cursor.CurrentVersion.ShouldBe(new BTreeEntryVersion(seed.Sequence, step));
                cursor.CurrentPayload.ToArray().ShouldBe(bulk || step % 2 == 0 ? [] : BitConverter.GetBytes(step));
            }
            (await cursor.MoveNextAsync()).ShouldBeFalse();

            await using var invisible = tree.OpenCursor(PostingTestModel.View(next: seed.Sequence.Value),
                IndexKeyRange.All, reverse);
            int batches = 0;
            invisible.BatchRead = () =>
            {
                (++batches).ShouldBeLessThanOrEqualTo(3);
                if (batches == 1) { invisible.Continuation!.Value.Step.ShouldBe(reverse ? 354U : 255U); }
            };
            (await invisible.MoveNextAsync()).ShouldBeFalse();
            batches.ShouldBe(3);
        }
    }

    [Theory(DisplayName = "Cohesion Test [Database.Indexing] - The first, middle or last writer can be live across one or three leaves")]
    [InlineData(1, false)]
    [InlineData(3, false)]
    [InlineData(6, false)]
    [InlineData(1, true)]
    [InlineData(3, true)]
    [InlineData(6, true)]
    public async Task ReplaceAsync_LiveAnywhere_ShouldFindOnlyTheLiveVersion(int live, bool large)
    {
        await using var harness = new IndexTestHarness();
        var setup = await harness.BeginAsync();
        var tree = await harness.IndexManager.CreateIndexAsync(setup, 1, new("versions", IsUnique: true));
        var expected = new BTreeEntryVersion(new((ulong)live), 7);
        byte[] payload = new byte[large ? BTreeIndex.MaxPayloadLength(_key.Length) : 1];
        for (int i = 1; i <= 6; i++)
        {
            payload[0] = (byte)i;
            await tree.InsertVersionAsync(harness.GetStorageTransaction(setup), _key, row, new((ulong)i),
                i == live ? default : new(99), 7, payload);
        }
        await harness.CommitAsync(setup);
        BTreeShape.Read(harness.Storage, tree.RootPageId).LeafCounts.Count.ShouldBe(large ? 3 : 1);
        var writer = await harness.BeginAsync();
        var bracket = harness.GetStorageTransaction(writer);
        var entry = (await tree.FindLiveEntryAsync(writer, _key)).ShouldNotBeNull();
        entry.Version.ShouldBe(expected);
        entry.Payload.Span[0].ShouldBe((byte)live);
        await Should.ThrowAsync<IndexUniqueViolationException>(async () => await tree.InsertAsync(writer, _key, 3));
        (await tree.DeleteAsync(writer, _key, row)).ShouldBe(expected);
        (await tree.DeleteAsync(writer, _key, row)).ShouldBeNull();
        await Should.ThrowAsync<IndexException>(async () => await tree.ReplaceAsync(writer, _key, row, 8, payload));
        await tree.ClearDeleterAsync(bracket, _key, row, expected, new(101));
        tree.TryReadLive(_key.Encoded.Span, row, out _).ShouldBeFalse();
        await tree.ClearDeleterAsync(bracket, _key, row, writer.Sequence);

        int descents = 0;
        BTreeIndex.DescentStarted = () => descents++;
        try { (await tree.ReplaceAsync(writer, _key, row, 8, payload)).ShouldBe(expected); }
        finally { BTreeIndex.DescentStarted = null; }
        descents.ShouldBe(1);
        await Should.ThrowAsync<IndexException>(async () => await tree.ReplaceAsync(writer, _key, row, 8, default));
        tree.TryReadLive(_key.Encoded.Span, row, out var current).ShouldBeTrue();
        current.Version.ShouldBe(new BTreeEntryVersion(writer.Sequence, 8));
        (await tree.DeleteAsync(writer, _key, row)).ShouldBe(current.Version);
        tree.TryReadLive(_key.Encoded.Span, row, out _).ShouldBeFalse();
        await tree.ClearDeleterAsync(bracket, _key, row, current.Version, writer.Sequence);
        for (int i = 0; i < 2; i++)
        {
            await tree.EraseAsync(bracket, _key, row, current.Version);
            await tree.ClearDeleterAsync(bracket, _key, row, expected, writer.Sequence);
            tree.TryReadLive(_key.Encoded.Span, row, out var restored).ShouldBeTrue();
            restored.Version.ShouldBe(expected);
            restored.Payload.ToArray().ShouldBe(entry.Payload.ToArray());
        }
        await harness.RollbackAsync(writer);
    }

    [Theory(DisplayName = "Cohesion Test [Database.Indexing] - Two largest versions fit again after compaction or pruning")]
    [InlineData("compact")]
    [InlineData("prune")]
    [InlineData("split")]
    public async Task ReplaceAsync_FullLeaf_ShouldUseRoomInOrder(string mode)
    {
        TransactionSequence bound = default;
        await using var harness = new IndexTestHarness(pruneBound: () => bound, queue: true);
        var seed = await harness.BeginAsync();
        var tree = await harness.IndexManager.CreateIndexAsync(seed, 1, new("rows"));
        byte[] bytes = new byte[BTreeIndex.MaxPayloadLength(_key.Length)];
        await tree.InsertAsync(seed, _key, row, bytes);
        await tree.ReplaceAsync(seed, _key, row, 1, bytes);
        await harness.CommitAsync(seed);
        var writer = await harness.BeginAsync();
        var bracket = harness.GetStorageTransaction(writer);
        if (mode == "compact") { await tree.EraseAsync(bracket, _key, row, new(seed.Sequence, 0)); }
        if (mode == "prune") { bound = writer.Sequence; }
        bytes[^1] = 73;

        var replaced = await tree.ReplaceAsync(writer, _key, row, 0, bytes);
        replaced.ShouldBe(new BTreeEntryVersion(seed.Sequence, 1));
        BTreeShape.Read(harness.Storage, tree.RootPageId).LeafCounts.ShouldBe(mode == "split" ? [2, 1] : [2]);
        tree.TryReadLive(_key.Encoded.Span, row, out var current).ShouldBeTrue();
        current.Payload.Span[^1].ShouldBe((byte)73);
        tree.TryReadVisible(PostingTestModel.View(next: writer.Sequence.Value), _key.Encoded.Span, row, out var prior).ShouldBeTrue();
        prior.Version.ShouldBe(replaced);
        await harness.CommitAsync(writer);
        bound = new(writer.Sequence.Value + 1);
        harness.Queue!.Run().ShouldBeGreaterThan(0);
        BTreeShape.Read(harness.Storage, tree.RootPageId).LeafCounts.Sum().ShouldBe(1);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - In-place replace changes only the stamp, directory and new entry")]
    public async Task ReplaceAsync_RoomOnLeaf_ShouldJournalOnlyChangedRanges()
    {
        await using var harness = new IndexTestHarness();
        var setup = await harness.BeginAsync();
        var tree = await harness.IndexManager.CreateIndexAsync(setup, 1, new("delta", IsUnique: true));
        byte[] bytes = Enumerable.Repeat((byte)91, 98).ToArray();
        await tree.InsertAsync(setup, _key, row, bytes);
        await harness.CommitAsync(setup);
        var writer = await harness.BeginAsync();
        long sequence = harness.GetStorageTransaction(writer).Sequence;
        var before = Body();
        var keyOwner = await harness.Manager.BeginAsync();
        await harness.LockManager.AcquireAsync(keyOwner.Sequence, LockResource.Entry(1, _key.Hash()), LockMode.Exclusive);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await tree.ReplaceAsync(writer, _key, row, 7, bytes, timeout.Token);
        await harness.CommitAsync(writer);
        await harness.Manager.CommitAsync(keyOwner);
        var after = Body();
        int start = BinaryPrimitives.ReadUInt16LittleEndian(before.AsSpan(6));
        int incoming = start - (2 + 8 + 24 + 4 + 2 + 98);
        int stamp = start + 2 + 8 + 16;
        BinaryPrimitives.ReadUInt64LittleEndian(after.AsSpan(stamp)).ShouldBe(writer.Sequence.Value);
        BinaryPrimitives.ReadUInt16LittleEndian(after.AsSpan(6)).ShouldBe((ushort)incoming);
        BinaryPrimitives.ReadUInt32LittleEndian(after.AsSpan(incoming + 2 + 8 + 24)).ShouldBe(7U);
        for (int i = 0; i < after.Length; i++)
        {
            if (i is >= 4 and < 8 or >= 34 and < 36 || i >= incoming && i < start || i >= stamp && i < stamp + 8)
            { continue; }
            after[i].ShouldBe(before[i]);
        }
        var delta = harness.Storage.Log.ReadAll().Where(r => r.TransactionSequence == sequence &&
            r.Type is JournalRecordType.PageDelta or JournalRecordType.CommittedPageImage).ShouldHaveSingleItem();
        delta.Type.ShouldBe(JournalRecordType.PageDelta);
        delta.Payload.Length.ShouldBe(213);

        byte[] Body()
        {
            using var handle = harness.Storage.PageManager.GetPage(tree.RootPageId);
            return handle.Page.AsBodySpan().ToArray();
        }
    }

    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - All four leaf encodings survive erase, compaction and split")]
    public async Task InsertAsync_MixedFlags_ShouldKeepStepsAndPayloads()
    {
        await using var harness = new IndexTestHarness();
        var writer = await harness.BeginAsync();
        var tree = await harness.IndexManager.CreateIndexAsync(writer, 1, new("flags"));
        for (int i = 0; i < 4; i++)
        {
            await tree.InsertAsync(writer, _key, (ulong)i, Step(i), Data(i));
        }
        await tree.InsertAsync(writer, _key, 4, 8, new byte[3974]);
        await tree.InsertAsync(writer, _key, 5, new byte[3400]);
        CheckFlags();
        await tree.EraseAsync(harness.GetStorageTransaction(writer), _key, 4, new(writer.Sequence, 8));
        await tree.InsertAsync(writer, _key, 6, new byte[3700]);
        CheckFlags();
        await tree.InsertAsync(writer, _key, 7, new byte[3974]);
        BTreeShape.Read(harness.Storage, tree.RootPageId).LeafCounts.Count.ShouldBe(2);
        await using var cursor = tree.OpenCursor(writer.Snapshot, IndexKeyRange.All, versions: true);
        for (int i = 0; i < 4; i++)
        {
            (await cursor.MoveNextAsync()).ShouldBeTrue();
            cursor.CurrentVersion.Step.ShouldBe(Step(i));
            cursor.CurrentPayload.ToArray().ShouldBe(Data(i));
        }
        (await cursor.MoveNextAsync()).ShouldBeTrue();
        cursor.CurrentEntryReference.ShouldBe(5UL);
        await harness.CommitAsync(writer);

        static uint Step(int i) => (i & 1) == 0 ? 0 : uint.MaxValue;
        static byte[] Data(int i) => i < 2 ? [] : [4, (byte)i, 6];

        void CheckFlags()
        {
            using var handle = harness.Storage.PageManager.GetPage(tree.RootPageId);
            var body = handle.Page.AsBodySpan();
            var node = new BTreeNode(body);
            node.IsLeaf.ShouldBeTrue();
            node.OrphanedLeafBytes.ShouldBe(0);
            for (int i = 0; i < 4; i++)
            {
                int offset = BinaryPrimitives.ReadUInt16LittleEndian(body[(32 + i * 2)..]);
                BinaryPrimitives.ReadUInt16LittleEndian(body[offset..]).ShouldBe((ushort)(i << 14 | 8));
                offset += 2 + 8 + 24;
                if ((i & 1) != 0)
                {
                    BinaryPrimitives.ReadUInt32LittleEndian(body[offset..]).ShouldBe(Step(i));
                    offset += 4;
                }
                if (i >= 2)
                {
                    BinaryPrimitives.ReadUInt16LittleEndian(body[offset..]).ShouldBe((ushort)3);
                    body.Slice(offset + 2, 3).ToArray().ShouldBe(Data(i));
                }
            }
        }
    }

    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - A root split follows a moved tombstone by its full name")]
    public async Task ReplaceAsync_LowerWriter_ShouldQueueTheRightHalf()
    {
        TransactionSequence bound = default;
        await using var harness = new IndexTestHarness(pruneBound: () => bound, queue: true);
        var seed = await harness.BeginAsync();
        var tree = await harness.IndexManager.CreateIndexAsync(seed, 1, new("moved"));
        byte[] bytes = new byte[BTreeIndex.MaxPayloadLength(_key.Length)];
        var bracket = harness.GetStorageTransaction(seed);
        await tree.InsertVersionAsync(bracket, _key, row, new(9), new(9), 4, bytes);
        await tree.InsertVersionAsync(bracket, _key, row, new(9), default, 5, bytes);
        await harness.CommitAsync(seed);
        var writer = await harness.BeginAsync();
        (await tree.ReplaceAsync(writer, _key, row, 0, bytes)).ShouldBe(new BTreeEntryVersion(new(9), 5));
        await harness.CommitAsync(writer);
        // The separator (9,5) leaves (9,4) on the left. Only the right leaf
        // is queued, and the left tombstone is still above the safe horizon.
        BTreeShape.Read(harness.Storage, tree.RootPageId).LeafCounts.ShouldBe([2, 1]);
        bound = new(9);
        harness.Queue!.Run().ShouldBe(1);
        BTreeShape.Read(harness.Storage, tree.RootPageId).LeafCounts.Sum().ShouldBe(2);
        (await harness.IndexManager.PruneAsync(new(10))).ShouldBe(1);
        BTreeShape.Read(harness.Storage, tree.RootPageId).LeafCounts.Sum().ShouldBe(1);
        tree.TryReadLive(_key.Encoded.Span, row, out var live).ShouldBeTrue();
        live.Version.ShouldBe(new BTreeEntryVersion(writer.Sequence, 0));
    }

    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - A lookup of a row never returns another row of its key")]
    public async Task TryReadVisible_OtherRowsUnderTheKey_ShouldMiss()
    {
        // Rows 3 and 9 are live, the deletion of row 5 is committed, and no other row has this key.
        await using var harness = new IndexTestHarness();
        var seed = await harness.BeginAsync();
        var tree = await harness.IndexManager.CreateIndexAsync(seed, 1, new("neighbors"));
        foreach (ulong number in new ulong[] { 3, 5, 9 })
        {
            await tree.InsertAsync(seed, _key, number, new byte[] { (byte)number });
        }
        await harness.CommitAsync(seed);
        var writer = await harness.BeginAsync();
        await tree.DeleteAsync(writer, _key, 5);
        await harness.CommitAsync(writer);
        var reader = await harness.BeginAsync();

        foreach (ulong number in new ulong[] { 3, 9 })
        {
            tree.TryReadVisible(reader.Snapshot, _key.Encoded.Span, number, out var visible).ShouldBeTrue();
            visible.EntryReference.ShouldBe(number);
            visible.Payload.ToArray().ShouldBe([(byte)number]);
            tree.TryReadLive(_key.Encoded.Span, number, out var live).ShouldBeTrue();
            live.EntryReference.ShouldBe(number);
        }
        foreach (ulong number in new ulong[] { 5, 7, row })
        {
            tree.TryReadVisible(reader.Snapshot, _key.Encoded.Span, number, out _).ShouldBeFalse();
            tree.TryReadLive(_key.Encoded.Span, number, out _).ShouldBeFalse();
        }
        await harness.CommitAsync(reader);
    }

    [Theory(DisplayName = "Cohesion Test [Database.Indexing] - Version finds agree with reads and the history of each row")]
    [InlineData(118)]
    [InlineData(917)]
    public async Task TryFindLive_RandomVersionHistories_ShouldMatchReadsAndSnapshots(int seed)
    {
        // Arrange: several rows share each key. Keep a reader across every change of state.
        const int count = 36;
        var random = new Random(seed);
        await using var harness = new IndexTestHarness();
        var setup = await harness.BeginAsync();
        var tree = await harness.IndexManager.CreateIndexAsync(setup, 1, new("history"));
        await harness.CommitAsync(setup);
        var readers = new List<(TransactionContext Reader, BTreeEntryVersion?[] Expected)>();
        var committed = new BTreeEntryVersion?[count];
        int[] order = Enumerable.Range(0, count).ToArray();
        var keys = order.Select(i => IndexKey.FromInt64(i % 9)).ToArray();
        ulong Reference(int i) => i == 0 ? ulong.MaxValue : (ulong)i;

        // Act: check own writes, including repeated steps, then commit or undo the whole round.
        for (int round = 0; round < 9; round++)
        {
            readers.Add((await harness.Manager.BeginAsync(), committed));
            var writer = await harness.BeginAsync();
            var pending = (BTreeEntryVersion?[])committed.Clone();
            random.Shuffle(order);
            foreach (int i in order)
            {
                var key = keys[i];
                ulong number = Reference(i);
                var bytes = new byte[random.Next(1500)];
                if (pending[i] is null)
                {
                    await tree.InsertAsync(writer, key, number, bytes);
                }
                else if ((i + round) % 4 == 0)
                {
                    await tree.DeleteAsync(writer, key, number);
                    pending[i] = null;
                    continue;
                }
                else { await tree.ReplaceAsync(writer, key, number, 0, bytes); }
                uint step = (uint)random.Next(3);
                for (uint next = 1; next <= step; next++)
                { await tree.ReplaceAsync(writer, key, number, next, bytes); }
                pending[i] = new(writer.Sequence, step);
            }
            Check(pending, writer.Snapshot, pending);
            if (round % 3 == 2) { await harness.RollbackAsync(writer); }
            else { await harness.CommitAsync(writer); committed = pending; }

            // Assert: earlier snapshots retain the exact writer and step even across leaf splits.
            foreach (var (reader, expected) in readers) { Check(committed, reader.Snapshot, expected); }
        }
        foreach (var (reader, _) in readers) { await harness.Manager.CommitAsync(reader); }
        Should.Throw<ArgumentNullException>(() => tree.TryFindVisible(null!, default, row, out _));

        void Check(BTreeEntryVersion?[] live, TransactionSnapshot snapshot, BTreeEntryVersion?[] visible)
        {
            foreach (int i in order)
            {
                var key = keys[i].Encoded.Span;
                ulong number = Reference(i);
                bool found = tree.TryFindLive(key, number, out var version);
                found.ShouldBe(tree.TryReadLive(key, number, out var entry));
                version.ShouldBe(entry.Version);
                found.ShouldBe(live[i].HasValue);
                version.ShouldBe(live[i].GetValueOrDefault());
                found = tree.TryFindVisible(snapshot, key, number, out version);
                found.ShouldBe(tree.TryReadVisible(snapshot, key, number, out entry));
                version.ShouldBe(entry.Version);
                found.ShouldBe(visible[i].HasValue);
                version.ShouldBe(visible[i].GetValueOrDefault());
            }
        }
    }

#if !DEBUG
    [Theory(DisplayName = "Cohesion Test [Database.Indexing] - Version finds allocate nothing on resident paths")]
    [InlineData(0)]
    [InlineData(1000)]
    [InlineData(3974)]
    public async Task TryFindVisible_ResidentVersions_ShouldAllocateNothing(int size)
    {
        // Arrange: the first version can be several leaves behind the live one.
        await using var harness = new IndexTestHarness();
        var setup = await harness.BeginAsync();
        var tree = await harness.IndexManager.CreateIndexAsync(setup, 1, new("resident"));
        var bytes = new byte[size];
        await tree.InsertAsync(setup, _key, row, bytes);
        await harness.CommitAsync(setup);
        var reader = await harness.Manager.BeginAsync();
        var writer = await harness.BeginAsync();
        for (uint step = 0; step < 10; step++) { await tree.ReplaceAsync(writer, _key, row, step, bytes); }
        var snapshot = reader.Snapshot;
        var key = _key.Encoded.Span;
        tree.TryFindVisible(snapshot, key, row, out _).ShouldBeTrue();
        tree.TryFindLive(key, row, out _).ShouldBeTrue();

        // Act
        int hits = 0;
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 1000; i++)
        {
            if (tree.TryFindVisible(snapshot, key, row, out var visible) && visible.Writer == setup.Sequence) { hits++; }
            if (tree.TryFindLive(key, row, out var live) && live.Step == 9) { hits++; }
            if (tree.TryFindVisible(snapshot, key, row - 1, out _) || tree.TryFindLive(key, row - 1, out _)) { hits++; }
        }
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        // Assert
        hits.ShouldBe(2000);
        allocated.ShouldBe(0);
        await harness.CommitAsync(writer);
        await harness.Manager.CommitAsync(reader);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - Exact allocations for three point reads, a fitting replace and optional versions")]
    public async Task TryReadVisible_ResidentLeaf_ShouldOnlyAllocateOwnedBytes()
    {
        await using var harness = new IndexTestHarness();
        var writer = await harness.BeginAsync();
        var tree = await harness.IndexManager.CreateIndexAsync(writer, 1, new("resident"));
        var payload = new byte[98];
        await tree.InsertAsync(writer, _key, row, payload);
        var snapshot = writer.Snapshot;
        Unsafe.SizeOf<BTreeCursor.Entry>().ShouldBe(24);
        var best = Enumerable.Repeat(long.MaxValue, 7).ToArray();
        for (uint step = 1; step <= 5; step++)
        {
            var key = _key.Encoded.Span;
            long start = GC.GetAllocatedBytesForCurrentThread();
            tree.TryFindVisible(snapshot, key, out _);
            Record(0, start);
            start = GC.GetAllocatedBytesForCurrentThread();
            tree.TryReadVisible(snapshot, key, out var visible);
            Record(1, start);
            start = GC.GetAllocatedBytesForCurrentThread();
            tree.TryReadVisible(snapshot, key, row, out var exact);
            Record(2, start);
            start = GC.GetAllocatedBytesForCurrentThread();
            tree.TryReadLive(key, row, out var live);
            Record(3, start);
            foreach (var result in new[] { visible, exact, live })
            {
                MemoryMarshal.TryGetArray(result.Payload, out var segment).ShouldBeTrue();
                segment.Array!.Length.ShouldBe(98);
                result.Version.Step.ShouldBe(step - 1);
            }
            start = GC.GetAllocatedBytesForCurrentThread();
            await tree.ReplaceAsync(writer, _key, row, step, payload);
            Record(4, start);
            for (int i = 0; i <= 1; i++)
            {
                start = GC.GetAllocatedBytesForCurrentThread();
                var cursor = tree.OpenCursor(snapshot, IndexKeyRange.All, versions: i == 1);
                bool found = await cursor.MoveNextAsync();
                Record(5 + i, start);
                found.ShouldBeTrue();
                if (i == 0) { Should.Throw<InvalidOperationException>(() => cursor.CurrentVersion); }
                else { cursor.CurrentVersion.Step.ShouldBe(step); }
                await cursor.DisposeAsync();
            }
        }
        best.ShouldBe([48L, 128L, 128L, 128L, 344L, 432L, 472L]);

        void Record(int index, long start)
            => best[index] = Math.Min(best[index], GC.GetAllocatedBytesForCurrentThread() - start);
    }
#endif
}
