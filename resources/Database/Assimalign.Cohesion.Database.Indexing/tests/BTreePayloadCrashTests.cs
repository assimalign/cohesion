using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

using Shouldly;
using Xunit;
using Xunit.Abstractions;

using Assimalign.Cohesion.Database.Indexing.Tests.TestObjects;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Storage.Tests.TestObjects;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Indexing.Tests;

public sealed class BTreePayloadCrashTests
{
    private readonly ITestOutputHelper _output;

    public BTreePayloadCrashTests(ITestOutputHelper output)
    {
        _output = output;
    }

    [Theory(DisplayName = "Cohesion Test [Database.Indexing] - Payload: every whole/torn write of replacement and recursive splits replays exactly (#1809)")]
    [InlineData(0, false)]
    [InlineData(1, false)]
    [InlineData(16, false)]
    [InlineData(0, true)]
    [InlineData(1, true)]
    [InlineData(16, true)]
    public async Task Recovery_EveryPayloadWrite_ShouldConvergeToDurableCommit(int sectors, bool large)
    {
        // Arrange: dry run counts writes and checks images at each named durability boundary.
        var dryPoint = new CrashPoint();
        var dry = await RunAsync(dryPoint, 0, verifyBoundaries: true, large);
        int writes = dryPoint.Writes - dry.CreationWrites;
        writes.ShouldBeGreaterThan(20);

        // Act / Assert: the exact oracle follows the durable commit marker, including
        // a commit that reached media before Commit returned, and a truncated checkpoint log.
        for (int write = 1; write <= writes; write++)
        {
            var point = new CrashPoint { DurableSectors = sectors };
            var outcome = await RunAsync(point, write, verifyBoundaries: false, large);
            point.HasCrashed.ShouldBeTrue($"write {write}");
            using var log = StorageJournal.Create(new MemoryStream(outcome.Journal));
            bool committed = outcome.Acknowledged || log.ReadAll().Any(record =>
                record.Type == JournalRecordType.CommitTransaction && record.TransactionSequence == outcome.Sequence);
            await VerifyAsync(outcome.Data, outcome.Journal, outcome.Registrations, committed, large);
        }
        _output.WriteLine($"{writes} crash writes, {sectors} durable torn sectors; 4 durability boundary images.");
    }

    [Theory(DisplayName = "Cohesion Test [Database.Indexing] - Versioned replacement at every whole and torn write")]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(16)]
    public async Task Recovery_ReplaceAndSplit_ShouldPublishBothChangesOrNeither(int sectors)
    {
        // The first change fits, the next splits the root and the third fills the sibling.
        var key = IndexKey.FromInt64(99);
        byte[] payload = new byte[BTreeIndex.MaxPayloadLength(key.Length)];
        var dry = new CrashPoint();
        int writes = await CutAsync(dry, 0);
        writes.ShouldBeGreaterThan(5);
        for (int write = 1; write <= writes; write++)
        {
            var point = new CrashPoint { DurableSectors = sectors };
            await CutAsync(point, write);
            point.HasCrashed.ShouldBeTrue($"cut {write} of {writes}");
        }

        async Task<int> CutAsync(CrashPoint point, int cut)
        {
            var data = new CrashSimulationStream(writeThrough: true, point, "data");
            var journal = new CrashSimulationStream(writeThrough: false, point, "journal");
            var harness = new IndexTestHarness(data, journal);
            var setup = await harness.BeginAsync();
            var tree = await harness.IndexManager.CreateIndexAsync(setup, 1, new("chain"));
            payload[0] = 0;
            await tree.InsertAsync(setup, key, 42, payload);
            await harness.CommitAsync(setup);
            harness.Storage.Checkpoint();
            var registrations = harness.IndexManager.ExportRegistrations();
            int start = point.Writes;
            if (cut != 0) { point.CrashAtWrite = start + cut; }
            long sequence = 0;
            BTreeEntryVersion last = default;
            bool committed = false;
            try
            {
                var writer = await harness.BeginAsync();
                sequence = harness.GetStorageTransaction(writer).Sequence;
                last = new(writer.Sequence, 2);
                for (uint step = 0; step < 3; step++)
                {
                    payload[0] = (byte)(step + 1);
                    await tree.ReplaceAsync(writer, key, 42, step, payload);
                }
                harness.Storage.PageManager.FlushAll();
                harness.Storage.Journal.FlushDurable();
                await harness.CommitAsync(writer);
                committed = true;
                harness.Storage.PageManager.FlushAll();
                harness.Storage.Checkpoint();
            }
            catch (Exception) when (point.HasCrashed) { }
            int count = point.Writes - start;
            var image = data.CaptureDurable();
            var logBytes = journal.CaptureDurable();
            try { await harness.DisposeAsync(); }
            catch (Exception) when (point.HasCrashed) { }

            using var log = StorageJournal.Create(new MemoryStream(logBytes));
            committed |= log.ReadAll().Any(record => record.Type == JournalRecordType.CommitTransaction &&
                record.TransactionSequence == sequence);
            await using var recovered = IndexTestHarness.Reopen(image, logBytes, registrations);
            recovered.IndexManager.TryGetIndex(1, "chain", out var index).ShouldBeTrue();
            index.TryReadLive(key.Encoded.Span, 42, out var live).ShouldBeTrue();
            live.Version.ShouldBe(committed ? last : new(setup.Sequence, 0));
            payload[0] = committed ? (byte)3 : (byte)0;
            live.Payload.ToArray().ShouldBe(payload);
            await using var scan = index.OpenCursor(BTreePayloadTests.Snapshot(), IndexKeyRange.All, versions: true);
            (await scan.MoveNextAsync()).ShouldBeTrue();
            scan.CurrentVersion.ShouldBe(live.Version);
            (await scan.MoveNextAsync()).ShouldBeFalse();
            BTreeShape.Read(recovered.Storage, index.RootPageId).LeafCounts.Sum().ShouldBe(committed ? 4 : 1);
            return count;
        }
    }

    private static async Task<Outcome> RunAsync(CrashPoint point, int crashAtWrite, bool verifyBoundaries, bool large)
    {
        var data = new CrashSimulationStream(writeThrough: true, point, "data");
        var journal = new CrashSimulationStream(writeThrough: false, point, "journal");
        var harness = new IndexTestHarness(data, journal);
        var setup = await harness.BeginAsync();
        var index = await harness.IndexManager.CreateIndexAsync(setup, 1, new IndexDefinition("payload"));
        await harness.CommitAsync(setup);
        var registrations = harness.IndexManager.ExportRegistrations();
        using (var build = harness.Storage.BeginTransaction())
        {
            for (int i = 0; i < 7; i++)
            { await index.InsertVersionAsync(build, BTreePayloadTests.Key(i), (ulong)i, default, default, BTreePayloadTests.Payload(i).AsMemory(0, 17)); }
            // A committed writer, an aborted writer and both committed/aborted deleters
            // coexist with physical payloads in every crash image. Open-time purge below
            // removes the aborted insert and restores the aborted delete's payload.
            await index.InsertVersionAsync(build, StampedKey(100), 100, new(500), new(600), BTreePayloadTests.Payload(100).AsMemory(0, 17));
            await index.InsertVersionAsync(build, StampedKey(101), 101, new(600), default, BTreePayloadTests.Payload(101).AsMemory(0, 17));
            await index.InsertVersionAsync(build, StampedKey(102), 102, new(500), new(700), BTreePayloadTests.Payload(102).AsMemory(0, 17));
            await index.InsertVersionAsync(build, StampedKey(103), 103, new(500), default, BTreePayloadTests.Payload(103).AsMemory(0, 17));
            build.Commit();
        }
        harness.Storage.Checkpoint();
        int creationWrites = point.Writes;
        if (crashAtWrite > 0) { point.CrashAtWrite = creationWrites + crashAtWrite; }
        bool acknowledged = false;
        long sequence = 0;
        try
        {
            using var change = harness.Storage.BeginTransaction();
            sequence = change.Sequence;
            for (int i = 0; i < 7; i++)
            { await index.ReplacePayloadAsync(change, BTreePayloadTests.Key(i), (ulong)i, Payload(i, large)); }
            for (int i = 7; i < 40; i++)
            { await index.InsertVersionAsync(change, BTreePayloadTests.Key(i), (ulong)i, default, default, Payload(i, large)); }
            BTreeShape.Read(harness.Storage, index.RootPageId).Height.ShouldBeGreaterThanOrEqualTo(3);
            harness.Storage.PageManager.FlushAll();
            harness.Storage.Journal.FlushDurable();
            if (verifyBoundaries) { await VerifyAsync(data.CaptureDurable(), journal.CaptureDurable(), registrations, false, large); }
            change.Commit();
            acknowledged = true;
            if (verifyBoundaries) { await VerifyAsync(data.CaptureDurable(), journal.CaptureDurable(), registrations, true, large); }
            harness.Storage.PageManager.FlushAll();
            harness.Storage.Journal.FlushDurable();
            if (verifyBoundaries) { await VerifyAsync(data.CaptureDurable(), journal.CaptureDurable(), registrations, true, large); }
            harness.Storage.Checkpoint();
            if (verifyBoundaries) { await VerifyAsync(data.CaptureDurable(), journal.CaptureDurable(), registrations, true, large); }
        }
        catch (Exception) when (point.HasCrashed)
        {
            // Storage can wrap the injected power loss while fencing its failed bracket.
            // The fixture's shared point proves this is the scheduled loss, not a test error.
        }
        try { await harness.DisposeAsync(); }
        catch (Exception) when (point.HasCrashed) { } // Failed storage cannot flush during disposal.
        return new Outcome(data.CaptureDurable(), journal.CaptureDurable(), registrations, creationWrites, sequence, acknowledged);
    }

    private static async Task VerifyAsync(byte[] data, byte[] journal, IReadOnlyList<BTreeIndexRegistration> registrations, bool committed, bool large)
    {
        await using var recovered = IndexTestHarness.Reopen(data, journal, registrations);
        recovered.IndexManager.TryGetIndex(1, "payload", out var index).ShouldBeTrue();
        using (var purge = recovered.Storage.BeginTransaction())
        {
            index.PurgeWriters(purge, new HashSet<TransactionSequence> { new(600) }).ShouldBe(2);
            purge.Commit();
        }
        foreach (bool reverse in new[] { false, true })
        {
            await using var cursor = index.OpenCursor(BTreePayloadTests.Snapshot(), IndexKeyRange.All, reverse);
            var references = Enumerable.Range(0, committed ? 40 : 7).Concat(new[] { 100, 103 }).ToArray();
            if (reverse) { Array.Reverse(references); }
            foreach (int reference in references)
            {
                (await cursor.MoveNextAsync()).ShouldBeTrue();
                cursor.CurrentEntryReference.ShouldBe((ulong)reference);
                byte[] payload = Payload(reference, large);
                cursor.CurrentPayload.ToArray().ShouldBe(committed && reference < 40 ? payload : payload[..17]);
            }
            (await cursor.MoveNextAsync()).ShouldBeFalse();
        }
        BTreeShape.Read(recovered.Storage, index.RootPageId).Height.ShouldBe(committed ? large ? 4 : 3 : 1);
    }

    private static byte[] Payload(int value, bool large)
    {
        if (!large) { return BTreePayloadTests.Payload(value); }
        var payload = new byte[BTreeIndex.MaxPayloadLength(BTreeIndex.MaxKeyLength)];
        new Random(value).NextBytes(payload);
        return payload;
    }

    private static IndexKey StampedKey(int value) => new(new byte[] { 0x7f, (byte)value });

    private sealed record Outcome(byte[] Data, byte[] Journal, IReadOnlyList<BTreeIndexRegistration> Registrations,
        int CreationWrites, long Sequence, bool Acknowledged);
}
