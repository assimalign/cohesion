using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;

using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Storage.Tests.TestObjects;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Indexing.Tests.TestObjects;

internal static class PostingCrashWorkload
{
    private const int expandedCount = 26;
    private const ulong postingOwner = 1;
    private const ulong receiptOwner = 2;
    private static readonly IndexKey _common = new("common"u8.ToArray());
    private static readonly IndexKey _rare = new("rare"u8.ToArray());
    private static readonly IndexKey _receipt = new("retired"u8.ToArray());
    private static readonly TransactionSnapshot _latest = Snapshot(40);
    private static readonly TransactionSnapshot _physical = new(new(40), default, new(41), [new(11)]);

    internal enum Operation { Mutate, Prune, Empty, Retire }

    internal sealed record Image(byte[] Data, byte[] Journal, IReadOnlyList<PostingIndexRegistration> Postings,
        IReadOnlyList<BTreeIndexRegistration> Receipts, int Writes, long MutationSequence, bool CommitReturned);

    internal static async Task<Image> RunAsync(Operation operation, CrashPoint point, int crashAt)
    {
        var data = new CrashSimulationStream(writeThrough: true, point, "data");
        var journal = new CrashSimulationStream(writeThrough: false, point, "journal");
        var harness = new IndexTestHarness(data, journal);
        var manager = PostingIndexManager.Create(harness.IndexManager);
        var setup = await harness.BeginAsync();
        var index = await manager.CreateIndexAsync(setup, postingOwner, "terms");
        var receipts = await harness.IndexManager.CreateIndexAsync(setup, receiptOwner, new IndexDefinition("receipts"));
        await harness.CommitAsync(setup);
        var postings = manager.ExportRegistrations();
        var registrations = harness.IndexManager.ExportRegistrations();
        int seedCount = operation == Operation.Mutate ? 2 : expandedCount;
        using (var seed = harness.Storage.BeginTransaction())
        {
            for (int reference = 0; reference < seedCount; reference++)
            { await InsertAsync(index, seed, reference); }
            if (IsPrune(operation))
            {
                // Every second document, or every document so that the prune returns all pages.
                bool all = operation == Operation.Empty;
                for (int reference = all ? 0 : 1; reference < seedCount; reference += all ? 1 : 2)
                { await index.DeleteAsync(seed, Snapshot(11), (ulong)reference, Terms(reference)); }
            }
            seed.Commit();
        }
        harness.Storage.Checkpoint();
        int start = point.Writes;
        int writes = 0;
        long sequence = 0;
        bool commitReturned = false;
        if (crashAt > 0) { point.CrashAtWrite = start + crashAt; }
        try
        {
            if (operation == Operation.Mutate)
            {
                int inlinePages = harness.Storage.GetOwnerIndexPageCount(postingOwner);
                using var change = harness.Storage.BeginTransaction();
                sequence = change.Sequence;
                await index.DeleteAsync(change, Snapshot(11), 1, Terms(1));
                for (int reference = 2; reference < expandedCount; reference++)
                { await InsertAsync(index, change, reference); }
                // The seeded common term fit inline. More than one page of additional payload
                // now belongs to it even before accounting for stamps, other terms, or headers.
                harness.Storage.GetOwnerIndexPageCount(postingOwner).ShouldBeGreaterThan(inlinePages + 1);
                Flush(harness);
                change.Commit();
                commitReturned = true;
            }
            else if (IsPrune(operation))
            {
                await harness.IndexManager.PruneAsync(new(30), CancellationToken.None);
            }
            else
            {
                // This independent physical tree stands in for the catalog's durable unpublication
                // receipt. Reopen consults the receipt before attaching or reclaiming the owner.
                var drop = await harness.BeginAsync();
                await manager.DropIndexAsync(drop, postingOwner, "terms");
                await receipts.InsertVersionAsync(harness.GetStorageTransaction(drop), _receipt, postingOwner, default, default);
                Flush(harness);
                await harness.CommitAsync(drop);
                Reclaim(harness, steal: true);
            }
            Flush(harness);
            harness.Storage.Checkpoint();
            writes = point.Writes - start;
        }
        catch (Exception) when (point.HasCrashed) { }
        try { await harness.DisposeAsync(); }
        catch (Exception) when (point.HasCrashed) { }
        return new(data.CaptureDurable(), journal.CaptureDurable(), postings, registrations, writes, sequence, commitReturned);
    }

    internal static async Task VerifyAsync(Operation operation, Image image)
    {
        await using var harness = IndexTestHarness.Reopen(image.Data, image.Journal, image.Receipts);
        harness.IndexManager.TryGetIndex(receiptOwner, "receipts", out var receipts).ShouldBeTrue();
        await using var receipt = receipts.OpenCursor(_latest, IndexKeyRange.All);
        if (await receipt.MoveNextAsync())
        {
            operation.ShouldBe(Operation.Retire);
            receipt.CurrentKey.ShouldBe(_receipt);
            receipt.CurrentEntryReference.ShouldBe(postingOwner);
            (await receipt.MoveNextAsync()).ShouldBeFalse();
            Reclaim(harness, steal: false);
            harness.Storage.GetOwnerIndexPageCount(postingOwner).ShouldBe(0);
            harness.Storage.GetIndexOwners(0).Select(pair => pair.OwnerId).ShouldBe([receiptOwner]);
            return;
        }

        var manager = PostingIndexManager.Create(harness.IndexManager, image.Postings);
        manager.TryGetIndex(postingOwner, "terms", out var index).ShouldBeTrue();
        using var records = StorageJournal.Create(new MemoryStream(image.Journal));
        bool mutated = operation == Operation.Mutate && (image.CommitReturned || records.ReadAll().Any(record =>
            record.Type == JournalRecordType.CommitTransaction && record.TransactionSequence == image.MutationSequence));
        int count = operation == Operation.Mutate && !mutated ? 2 : expandedCount;
        var live = Enumerable.Range(0, count).Where(reference => operation switch
        {
            Operation.Prune => reference % 2 == 0,
            Operation.Empty => false,
            _ => !mutated || reference != 1,
        }).ToArray();
        await VerifyContentsAsync(index, count, live, IsPrune(operation));
        if (IsPrune(operation))
        {
            // One pass can commit several different leaves. Their counts agree with a recount
            // both immediately after recovery and after the remaining page brackets commit.
            long previous = index.CompletedPrunePasses;
            for (int pass = 0; pass < expandedCount && index.CompletedPrunePasses == previous; pass++)
            { await harness.IndexManager.PruneAsync(new(30), CancellationToken.None); }
            index.CompletedPrunePasses.ShouldBeGreaterThan(previous);
            await VerifyContentsAsync(index, count, live, partialPrune: false, fullyPruned: true);
            if (operation == Operation.Empty)
            {
                // The metadata page and the empty dictionary. No torn write lost a page or freed one twice.
                harness.Storage.GetOwnerIndexPageCount(postingOwner).ShouldBe(2);
                using var refill = harness.Storage.BeginTransaction();
                for (int reference = 0; reference < count; reference++) { await InsertAsync(index, refill, reference); }
                refill.Commit();
                await VerifyContentsAsync(index, count, [.. Enumerable.Range(0, count)], partialPrune: false);
            }
        }
    }

    private static bool IsPrune(Operation operation) => operation is Operation.Prune or Operation.Empty;

    private static async Task VerifyContentsAsync(PostingIndex index, int count, int[] live, bool partialPrune, bool fullyPruned = false)
    {
        long entries = 0, length = 0;
        for (int reference = 0; reference < count; reference++)
        {
            int? storedLength = index.GetDocumentLength(_physical, (ulong)reference);
            if (storedLength.HasValue)
            {
                storedLength.Value.ShouldBe(reference + 1);
                entries++;
                length += storedLength.Value;
            }
            bool visible = live.Contains(reference);
            index.GetDocumentLength(_latest, (ulong)reference).ShouldBe(visible ? reference + 1 : (int?)null);
            if (!partialPrune) { storedLength.HasValue.ShouldBe(!fullyPruned || visible); }
        }
        foreach (var key in new[] { _common, _rare })
        {
            var actual = await ReadAsync(index, key, _latest);
            var physical = await ReadAsync(index, key, _physical);
            actual.ShouldBe(live.Where(reference => key.Equals(_common) || reference % 4 == 0));
            if (!partialPrune)
            {
                var expected = fullyPruned ? live : Enumerable.Range(0, count);
                physical.ShouldBe(expected.Where(reference => key.Equals(_common) || reference % 4 == 0));
            }
            var counters = index.GetCounters(key);
            counters.PostingCount.ShouldBe((long)physical.Count);
            counters.EntryCount.ShouldBe(entries);
            counters.TotalDocumentLength.ShouldBe(length);
        }
    }

    private static async Task<List<int>> ReadAsync(PostingIndex index, IndexKey key, TransactionSnapshot snapshot)
    {
        var references = new List<int>();
        await using var cursor = index.OpenCursor(snapshot, key);
        while (await cursor.MoveNextAsync(CancellationToken.None))
        {
            int reference = checked((int)cursor.CurrentEntryReference);
            cursor.CurrentPayload.ToArray().ShouldBe(Payload(reference));
            references.Add(reference);
        }
        return references;
    }

    private static async Task InsertAsync(PostingIndex index, StorageTransaction bracket, int reference)
        => await index.InsertAsync(bracket, Snapshot(10), (ulong)reference, reference + 1, Terms(reference));

    private static PostingTerm[] Terms(int reference)
    {
        var payload = Payload(reference);
        return reference % 4 == 0 ? [new(_common, payload), new(_rare, payload)] : [new(_common, payload)];
    }

    private static byte[] Payload(int reference)
    {
        var payload = new byte[reference < 2 ? 2 : PostingIndex.MaxPayloadLength];
        for (int i = 0; i < payload.Length; i++) { payload[i] = (byte)(reference + i); }
        return payload;
    }

    private static TransactionSnapshot Snapshot(ulong owner) => new(new(owner), default, new(owner + 1), []);

    private static void Flush(IndexTestHarness harness)
    {
        harness.Storage.PageManager.FlushAll();
        harness.Storage.Journal.FlushDurable();
    }

    private static void Reclaim(IndexTestHarness harness, bool steal)
    {
        while (harness.Storage.GetOwnerIndexPageCount(postingOwner) != 0)
        {
            using var bracket = harness.Storage.BeginTransaction();
            harness.Storage.FreeOwnerPages(bracket, postingOwner, maximumPages: 2).ShouldBeGreaterThan(0);
            if (steal) { Flush(harness); }
            bracket.Commit();
        }
    }
}
