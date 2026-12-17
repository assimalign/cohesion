using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit.Abstractions;

using Assimalign.Cohesion.Database.Indexing.Internal;
using Assimalign.Cohesion.Database.Indexing.Tests.TestObjects;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Storage.Tests.TestObjects;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Indexing.Tests.Internal;

internal static class BTreeSplitScenario
{
    // Use Storage's existing reservation hook. A refusal here exercises the
    // allocator's real cleanup after reserving an id, before pinning a frame.
    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "set_PageReserved")]
    private static extern void OnReservation(StoragePageManager manager, Action<PageId>? callback);

    private enum Fault
    {
        Neighbor,
        Parent,
        Grandparent,
        OldLeafRoot,
        OldInternalRoot,
        LeafSibling,
        InternalSibling,
        NewRoot,
        BufferPool,
        Cancellation,
    }

    internal static async Task VerifyWriteConflictsAsync(ITestOutputHelper output, bool replacement)
    {
        await VerifyFailureAsync(output, replacement, Fault.Neighbor, 13);
        await VerifyFailureAsync(output, replacement, Fault.Parent, 13);
        await VerifyFailureAsync(output, replacement, Fault.Grandparent, 73);
        await VerifyFailureAsync(output, replacement, Fault.OldLeafRoot, 7);
        await VerifyFailureAsync(output, replacement, Fault.OldInternalRoot, 49);
    }

    internal static async Task VerifyReservationFailuresAsync(ITestOutputHelper output, bool replacement)
    {
        // Storage releases a refused reservation. Cancellation lets the current
        // allocation finish, then stops the next reservation or publication.
        await VerifyFailureAsync(output, replacement, Fault.LeafSibling, 13, attempts: 1, retained: 0);
        await VerifyFailureAsync(output, replacement, Fault.InternalSibling, 73, attempts: 2, retained: 1);
        await VerifyFailureAsync(output, replacement, Fault.NewRoot, 7, attempts: 2, retained: 1);
        await VerifyFailureAsync(output, replacement, Fault.NewRoot, 49, attempts: 3, retained: 2);
        await VerifyFailureAsync(output, replacement, Fault.BufferPool, 49, attempts: 2, retained: 1);
        await VerifyFailureAsync(output, replacement, Fault.Cancellation, 49, attempts: 2, retained: 2);
        await VerifyFailureAsync(output, replacement, Fault.Cancellation, 49, attempts: 3, retained: 3);
    }

    private static async Task VerifyFailureAsync(ITestOutputHelper output, bool replacement, Fault fault, int count,
        int attempts = 0, int retained = 0)
    {
        // Seven long keys fill a leaf. Sequential splits leave six on the left.
        // At 49 entries the internal root is full. At 73 the rightmost parent
        // is full and its own parent has room.
        await using var harness = new IndexTestHarness();
        var storage = harness.Storage;
        var model = new SortedDictionary<int, byte[]>();
        var index = await SeedAsync(harness, model, count, replacement);
        long blocked = index.RootPageId;
        int target = 2 * (count - 3);
        if (fault == Fault.Neighbor)
        {
            // Fill the left leaf too. Its split must change the right leaf's back link.
            using var fill = storage.BeginTransaction();
            model.Add(1, [1]);
            await index.InsertVersionAsync(fill, BTreePayloadTests.Key(1), 1, default, default, model[1]);
            fill.Commit();
            using var root = storage.PageManager.GetPage(index.RootPageId);
            blocked = new BTreeNode(root.Page.AsBodySpan()).GetChild(0);
            target = 6;
        }
        output.WriteLine($"Fault {fault}, committed entries {model.Count}, replacement {replacement}, expected reservations {attempts}.");
        var shape = BTreeShape.Read(storage, index.RootPageId);
        shape.Height.ShouldBe(count == 7 ? 1 : count == 73 ? 3 : 2);
        shape.LeafCounts[^1].ShouldBe(7);
        SeedFreePages(storage, 3);
        var before = Counters(storage);
        before.Owned.ShouldBe(shape.PageCount);
        var bodies = Capture(storage);
        var reader = await harness.BeginAsync();
        var writer = await harness.BeginAsync();
        using var blocker = storage.BeginTransaction();
        using var cancellation = new CancellationTokenSource();
        if (attempts == 0)
        {
            using (storage.OpenPageForWrite(blocker, blocked)) { }
        }

        // Insert into the gap immediately after the growth target.
        int reservations = 0;
        int capacity = storage.BufferPoolCapacity;
        if (fault == Fault.BufferPool) { storage.BufferPoolCapacity = 3; } // leaf, parent and one sibling
        OnReservation(storage.PageManager, _ =>
        {
            if (++reservations != attempts || fault == Fault.BufferPool) { return; }
            if (fault == Fault.Cancellation) { cancellation.Cancel(); }
            else { throw new IOException(); }
        });
        try
        {
            if (attempts == 0) { await Should.ThrowAsync<StorageTransactionException>(ChangeAsync); }
            else if (fault == Fault.BufferPool) { await Should.ThrowAsync<StorageIOException>(ChangeAsync); }
            else if (fault == Fault.Cancellation)
            {
                var error = await Should.ThrowAsync<OperationCanceledException>(ChangeAsync);
                error.CancellationToken.ShouldBe(cancellation.Token);
            }
            else { await Should.ThrowAsync<IOException>(ChangeAsync); }
        }
        finally
        {
            OnReservation(storage.PageManager, null);
            if (fault == Fault.BufferPool) { storage.BufferPoolCapacity = capacity; }
        }

        var failed = Counters(storage);

        // FindLiveEntryAsync takes exclusive key locks. Release each reader's
        // locks before checking the same keys through the next transaction.
        await VerifyAsync(index, reader, model, output);
        await harness.RollbackAsync(reader);
        await VerifyAsync(index, writer, model, output);
        CheckBodies(storage, bodies);
        CheckFailureCounters(before, failed, retained, shape.Height);
        reservations.ShouldBe(attempts);

        await harness.RollbackAsync(writer);
        blocker.Rollback();
        var rolledBack = Counters(storage);
        output.WriteLine($"Allocated, free, owned before {before}, failed {failed}, rolled back {rolledBack}.");
        CheckFailureCounters(before, rolledBack, retained, shape.Height);
        var after = BTreeShape.Read(storage, index.RootPageId);
        after.Height.ShouldBe(shape.Height);
        after.PageCount.ShouldBe(shape.PageCount);
        after.LeafCounts.ShouldBe(shape.LeafCounts);
        var restored = await harness.BeginAsync();
        await VerifyAsync(index, restored, model, output);
        await harness.RollbackAsync(restored);
        CheckBodies(storage, bodies);

        if (attempts > 0)
        {
            // The same full leaf must still split and publish a searchable entry.
            int value = target + 1;
            var retry = await harness.BeginAsync();
            model.Add(value, BTreePayloadTests.Payload(99));
            await index.InsertAsync(retry, BTreePayloadTests.Key(value), (ulong)value, model[value]);
            await harness.CommitAsync(retry);
            var split = BTreeShape.Read(storage, index.RootPageId);
            split.LeafCounts.Count.ShouldBe(shape.LeafCounts.Count + 1);
            // The next split cannot reuse the pages still owned under #2143.
            Counters(storage).Owned.ShouldBe(split.PageCount + retained);
            output.WriteLine($"Follow-up split grew from {shape.PageCount} to {split.PageCount} reachable pages.");
            var committed = await harness.BeginAsync();
            await VerifyAsync(index, committed, model, output);
            await harness.RollbackAsync(committed);
        }

        async Task ChangeAsync()
        {
            var payload = BTreePayloadTests.Payload(99);
            var change = harness.GetStorageTransaction(writer);
            if (replacement)
            {
                await index.ReplacePayloadAsync(change, BTreePayloadTests.Key(target), (ulong)target, payload, cancellation.Token);
            }
            else
            {
                await index.InsertVersionAsync(change, BTreePayloadTests.Key(target + 1), (ulong)(target + 1),
                    writer.Sequence, default, payload, cancellation.Token);
            }
        }
    }

    // Use recycled ids so a refused reservation cannot raise the file's
    // high-water mark and increase the free count.
    private static void SeedFreePages(Storage.Storage storage, int count)
    {
        using var spare = storage.BeginTransaction();
        for (int i = 0; i < count; i++)
        {
            using var page = storage.AllocatePageForWrite(spare, PageType.Index, 2);
        }
        storage.FreeOwnerPages(spare, 2).ShouldBe(count);
        spare.Commit();
    }

    private static (long Allocated, long Free, int Owned) Counters(Storage.Storage storage)
        => (storage.PageManager.PageCount - storage.PageManager.FreePageCount,
            storage.PageManager.FreePageCount, storage.GetOwnerIndexPageCount(1));

    private static void CheckFailureCounters((long Allocated, long Free, int Owned) before,
        (long Allocated, long Free, int Owned) after, int retained, int height)
    {
        if (retained == 0)
        {
            after.ShouldBe(before);
            return;
        }

        // Storage does not undo completed allocations on rollback (#2143).
        (after.Owned - before.Owned).ShouldBe(retained);
        (after.Owned - before.Owned).ShouldBeLessThanOrEqualTo(height + 1);
        after.Allocated.ShouldBe(before.Allocated + retained);
        after.Free.ShouldBe(before.Free - retained);
    }

    private static Dictionary<PageId, byte[]> Capture(Storage.Storage storage)
        => storage.GetOwnerIndexPages(1).ToDictionary(id => id, id =>
        {
            using var page = storage.PageManager.GetPage(id);
            return page.Page.AsBodySpan().ToArray();
        });

    private static void CheckBodies(Storage.Storage storage, Dictionary<PageId, byte[]> bodies)
    {
        foreach (var (id, expected) in bodies)
        {
            using var page = storage.PageManager.GetPage(id);
            page.Page.AsBodySpan().SequenceEqual(expected).ShouldBeTrue($"page {id}");
        }
    }

    internal static async Task ConcurrentAsync(ITestOutputHelper output, int iterations, int seed)
    {
        output.WriteLine($"Concurrency seed {seed}, {iterations} rounds.");
        var random = new Random(seed);
        await using var harness = new IndexTestHarness();
        var storage = harness.Storage;
        var model = new SortedDictionary<int, byte[]>();
        var index = await SeedAsync(harness, model, 73, physical: false);
        SeedFreePages(storage, 3 * iterations);
        var before = Counters(storage);
        int failed = 0, retained = 0;
        for (int round = 0; round < iterations; round++)
        {
            int first = model.Keys.Last() + 2;
            int refuse = round == 0 ? 2 : round % 3 == 0 ? 1 : 0;
            var reader = await harness.BeginAsync();
            var writer = await harness.BeginAsync();
            var rival = await harness.BeginAsync();
            var start = Counters(storage);
            var timeout = TimeSpan.FromSeconds(30);
            using var ready = new Barrier(5);
            int reservations = 0;
            OnReservation(storage.PageManager, _ =>
            {
                // The writer holds the tree latch. Start all three scans and
                // the other writer here, before publishing or failing the split.
                int ordinal = Interlocked.Increment(ref reservations);
                if (ordinal == 1) { ready.SignalAndWait(timeout).ShouldBeTrue(); }
                // The first round needs an internal sibling. Refuse it with
                // the leaf sibling already pinned and the readers waiting.
                if (ordinal == refuse) { throw new IOException(); }
            });
            var keys = model.Keys.ToArray();
            int offset = random.Next(keys.Length / 2, keys.Length - 4);
            var bounded = new IndexKeyRange(BTreePayloadTests.Key(keys[offset]), BTreePayloadTests.Key(keys[^1]), true, true);
            try
            {
                var split = DedicatedTestTask.Run(async () =>
                {
                    if (refuse != 0) { await Should.ThrowAsync<IOException>(AppendAsync); }
                    else { await AppendAsync(); }
                });
                var conflict = DedicatedTestTask.Run(async () =>
                {
                    ready.SignalAndWait(timeout).ShouldBeTrue();
                    await Should.ThrowAsync<StorageTransactionException>(async () =>
                        await index.InsertAsync(rival, BTreePayloadTests.Key(first + 1), (ulong)(first + 1)));
                });
                await Task.WhenAll(split, conflict,
                    ScanAsync(IndexKeyRange.All, false, keys),
                    ScanAsync(IndexKeyRange.All, true, keys.Reverse()),
                    ScanAsync(bounded, false, keys[offset..])).WaitAsync(timeout);
            }
            finally { OnReservation(storage.PageManager, null); }
            reservations.ShouldBePositive();
            await harness.RollbackAsync(rival);
            if (refuse != 0)
            {
                reservations.ShouldBe(refuse);
                int height = BTreeShape.Read(storage, index.RootPageId).Height;
                CheckFailureCounters(start, Counters(storage), refuse - 1, height);
                await harness.RollbackAsync(writer);
                CheckFailureCounters(start, Counters(storage), refuse - 1, height);
                retained += refuse - 1;
                failed++;
            }
            else
            {
                // An append leaves two on the right. Fill it to seven so every
                // round drives a split, including the one after a refusal.
                for (int value = first + 2; value <= first + 10; value += 2)
                {
                    await index.InsertAsync(writer, BTreePayloadTests.Key(value), (ulong)value, new byte[] { 1 });
                }
                await harness.CommitAsync(writer);
                for (int value = first; value <= first + 10; value += 2) { model.Add(value, [1]); }
            }
            await harness.RollbackAsync(reader);

            async Task AppendAsync()
                => await index.InsertAsync(writer, BTreePayloadTests.Key(first), (ulong)first, new byte[] { 1 });

            Task ScanAsync(IndexKeyRange range, bool reverse, IEnumerable<int> expected)
                => DedicatedTestTask.Run(async () =>
                {
                    ready.SignalAndWait(timeout).ShouldBeTrue();
                    (await WalkAsync(index, reader, model, range, reverse)).ShouldBe(expected);
                });
        }
        failed.ShouldBe(iterations / 3);
        var final = await harness.BeginAsync();
        await VerifyAsync(index, final, model, output);
        await harness.RollbackAsync(final);
        CheckGrowth(storage, index, before, retained);
        output.WriteLine($"{iterations - failed} committed splits, {failed} refused, {iterations} rival conflicts. Pages {before} to {Counters(storage)}.");
    }

    internal static async Task StressAsync(ITestOutputHelper output, int iterations, int seed)
    {
        output.WriteLine($"Stress seed {seed}, {iterations} statements.");
        var random = new Random(seed);
        await using var harness = new IndexTestHarness();
        var storage = harness.Storage;
        var model = new SortedDictionary<int, byte[]>();
        var index = await SeedAsync(harness, model, 73, physical: true);
        BTreeShape.Read(storage, index.RootPageId).Height.ShouldBeGreaterThanOrEqualTo(3);
        SeedFreePages(storage, iterations);
        var before = Counters(storage);
        int inserted = 0, grown = 0, refusedInserts = 0, refusedGrowth = 0, late = 0;
        for (int i = 0; i < iterations; i++)
        {
            var small = model.Where(pair => pair.Value.Length == 1).Select(pair => pair.Key).ToArray();
            bool growth = small.Length > 0 && random.Next(2) == 0;
            int value = growth ? small[random.Next(small.Length)] : random.Next(2 * iterations);
            if (!growth) { while (model.ContainsKey(value)) { value++; } }
            byte[] payload = growth || random.Next(3) == 0 ? BTreePayloadTests.Payload(i) : [1];
            var key = BTreePayloadTests.Key(value);
            var writer = await harness.BeginAsync();
            var bracket = harness.GetStorageTransaction(writer);
            var pages = Counters(storage);
            int refuse = random.Next(4) switch { 0 or 1 => 1, 2 => 2, _ => 0 };
            int attempts = 0;
            bool fired = false;
            if (refuse != 0)
            {
                OnReservation(storage.PageManager, _ =>
                {
                    if (++attempts != refuse) { return; }
                    fired = true;
                    throw new IOException();
                });
            }

            try
            {
                if (growth) { (await index.ReplacePayloadAsync(bracket, key, (ulong)value, payload)).ShouldBeTrue(); }
                else { await index.InsertVersionAsync(bracket, key, (ulong)value, default, default, payload); }
            }
            catch (IOException) when (fired)
            {
                if (refuse > 1) { late++; }
                if (growth) { refusedGrowth++; }
                else { refusedInserts++; }
            }
            finally { OnReservation(storage.PageManager, null); }

            if (fired)
            {
                attempts.ShouldBe(refuse);
                int height = BTreeShape.Read(storage, index.RootPageId).Height;
                CheckFailureCounters(pages, Counters(storage), refuse - 1, height);
                var other = await harness.BeginAsync();
                await VerifyAsync(index, other, model, output);
                await harness.RollbackAsync(other);
                await VerifyAsync(index, writer, model, output);
                await harness.RollbackAsync(writer);
                CheckFailureCounters(pages, Counters(storage), refuse - 1, height);
                BTreeShape.Read(storage, index.RootPageId).LeafCounts.Sum().ShouldBe(model.Count);
                var restored = await harness.BeginAsync();
                await VerifyAsync(index, restored, model, output);
                await harness.RollbackAsync(restored);
            }
            else
            {
                await harness.CommitAsync(writer);
                model[value] = payload;
                if (growth) { grown++; }
                else { inserted++; }
            }
        }
        inserted.ShouldBePositive();
        grown.ShouldBePositive();
        refusedInserts.ShouldBePositive();
        refusedGrowth.ShouldBePositive();
        late.ShouldBePositive();
        var reader = await harness.BeginAsync();
        await VerifyAsync(index, reader, model, output);
        await harness.RollbackAsync(reader);
        CheckGrowth(storage, index, before, late);
        output.WriteLine($"Committed {inserted} inserts and {grown} replacements. Refused {refusedInserts} inserts and {refusedGrowth} replacements, {late} at the second allocation.");
    }

    private static void CheckGrowth(Storage.Storage storage, BTreeIndex index, (long Allocated, long Free, int Owned) before, int retained)
    {
        var after = Counters(storage);
        // Each completed allocation before a refusal remains owned but unreachable (#2143).
        after.Owned.ShouldBe(BTreeShape.Read(storage, index.RootPageId).PageCount + retained);
        long growth = after.Owned - before.Owned;
        (after.Allocated - before.Allocated).ShouldBe(growth);
        (before.Free - after.Free).ShouldBe(growth);
    }

    private static async Task<BTreeIndex> SeedAsync(IndexTestHarness harness, SortedDictionary<int, byte[]> model, int count, bool physical)
    {
        var setup = await harness.BeginAsync();
        var index = await harness.IndexManager.CreateIndexAsync(setup, 1, new IndexDefinition("payload", IndexKind.BTree, true));
        for (int i = 0; i < count; i++)
        {
            int value = 2 * i;
            model.Add(value, [1]);
            await index.InsertVersionAsync(harness.GetStorageTransaction(setup), BTreePayloadTests.Key(value),
                (ulong)value, physical ? default : setup.Sequence, default, model[value]);
        }
        await harness.CommitAsync(setup);
        return index;
    }

    private static async Task VerifyAsync(BTreeIndex index, TransactionContext transaction,
        SortedDictionary<int, byte[]> model, ITestOutputHelper output)
    {
        var forward = await WalkAsync(index, transaction, model, IndexKeyRange.All, false);
        var reverse = await WalkAsync(index, transaction, model, IndexKeyRange.All, true);
        int bounded = 0;
        int points = 0;
        foreach (int value in model.Keys)
        {
            var key = BTreePayloadTests.Key(value);
            var range = new IndexKeyRange(key, key, true, true);
            var ascending = await WalkAsync(index, transaction, model, range, false);
            var descending = await WalkAsync(index, transaction, model, range, true);
            if (ascending.SequenceEqual([value]) && descending.SequenceEqual([value])) { bounded++; }
            if (await index.FindLiveEntryAsync(transaction, key) == (ulong)value) { points++; }
        }
        output.WriteLine($"Forward {forward.Count}, reverse {reverse.Count}, bounded in both directions {bounded}, point {points}.");
        forward.ShouldBe(model.Keys);
        reverse.ShouldBe(model.Keys.Reverse());
        bounded.ShouldBe(model.Count);
        points.ShouldBe(model.Count);
    }

    private static async Task<List<int>> WalkAsync(BTreeIndex index, TransactionContext transaction,
        SortedDictionary<int, byte[]> model, IndexKeyRange range, bool reverse)
    {
        var seen = new List<int>();
        await using var cursor = index.OpenCursor(transaction, range, reverse);
        while (await cursor.MoveNextAsync())
        {
            int value = checked((int)cursor.CurrentEntryReference);
            cursor.CurrentKey.ShouldBe(BTreePayloadTests.Key(value));
            cursor.CurrentPayload.Span.SequenceEqual(model[value]).ShouldBeTrue();
            seen.Add(value);
            seen.Count.ShouldBeLessThanOrEqualTo(model.Count);
        }
        return seen;
    }
}
