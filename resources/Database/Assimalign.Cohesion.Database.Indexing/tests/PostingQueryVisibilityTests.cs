using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;
using Xunit.Abstractions;

using Assimalign.Cohesion.Database.Indexing.Tests.TestObjects;
using Assimalign.Cohesion.Database.Storage.Tests.TestObjects;
using Assimalign.Cohesion.Database.Transactions;
using Assimalign.Cohesion.Database.Types.Text;

namespace Assimalign.Cohesion.Database.Indexing.Tests;

[Collection(TimingCollection.Name)]
public sealed class PostingQueryVisibilityTests
{
    private static readonly TextQuery _phrase = TextQuery.ParseLiteral("red:A <-> blue");
    private static readonly PostingTerm[] _ordered = Terms(1, 2);
    private static readonly PostingTerm[] _reversed = Terms(2, 1);
    private const int documentLength = 65;
    private const int visitLimit = 1_000_000;
    private const int memoryLimit = 8 * 1024 * 1024;
    private readonly ITestOutputHelper _output;

    public PostingQueryVisibilityTests(ITestOutputHelper output)
    {
        _output = output;
    }

    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - OpenScan: a snapshot between deletion and replacement sees neither version")]
    public async Task OpenScan_SnapshotBetweenCommittedDeleteAndReplacement_ShouldExcludeBothVersions()
    {
        const ulong reference = 29;
        await using var harness = new IndexTestHarness();
        var (_, index) = await PostingTestModel.CreateAsync(harness);
        var oldTerms = Version("old");
        var newTerms = Version("new");
        var seed = await harness.BeginAsync();
        await index.InsertAsync(seed, reference, 2, oldTerms);
        await harness.CommitAsync(seed);

        var older = await harness.BeginAsync();
        var deletion = await harness.BeginAsync();
        await index.DeleteAsync(deletion, reference, oldTerms);
        await harness.CommitAsync(deletion);
        var gap = await harness.BeginAsync();
        var replacement = await harness.BeginAsync();
        await index.InsertAsync(replacement, reference, 2, newTerms);

        await CheckAsync(gap.Snapshot, oldVisible: false, newVisible: false);
        await CheckAsync(replacement.Snapshot, oldVisible: false, newVisible: true);
        await harness.CommitAsync(replacement);
        await CheckAsync(gap.Snapshot, oldVisible: false, newVisible: false);
        await CheckAsync(older.Snapshot, oldVisible: true, newVisible: false);
        var fresh = await harness.BeginAsync();
        await CheckAsync(fresh.Snapshot, oldVisible: false, newVisible: true);
        await harness.CommitAsync(older);
        await harness.CommitAsync(gap);
        await harness.CommitAsync(fresh);

        static PostingTerm[] Version(string text) =>
        [
            PostingTerm.Encode(TextLexeme.Create(text, [TextPosition.Create(1, TextWeight.A)])),
            PostingTerm.Encode(TextLexeme.Create("shared", [TextPosition.Create(2)]))
        ];

        async Task CheckAsync(TransactionSnapshot snapshot, bool oldVisible, bool newVisible)
        {
            foreach (var (expression, visible) in new[]
            {
                ("old", oldVisible), ("old:A <-> shared", oldVisible),
                ("new", newVisible), ("new:A <-> shared", newVisible), ("shared", oldVisible || newVisible)
            })
            {
                var query = TextQuery.ParseLiteral(expression);
                ulong[] expected = visible ? [reference] : [];
                (await MatchesAsync(index, snapshot, query)).ShouldBe(expected);
                var ranked = index.FindTopK(snapshot, query, 1);
                ranked.StoppedAtBound.ShouldBeFalse();
                ranked.Matches.Select(hit => hit.EntryReference).ShouldBe(expected);
            }
        }
    }

    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - OpenScan: a pinned reader survives overlapping writes, abort and prune between batches")]
    public async Task OpenScan_ConcurrentReplaceAbortAndPrune_ShouldReturnPinnedPhraseMatchesOnce()
    {
        const int count = 360;
        await using var harness = new IndexTestHarness();
        var (_, index) = await PostingTestModel.CreateAsync(harness);
        var seed = await harness.BeginAsync();
        for (ulong id = 0; id < count; id++) { await index.InsertAsync(seed, id, documentLength, _ordered); }
        await harness.CommitAsync(seed);
        var remove = await harness.BeginAsync();
        for (ulong id = 1; id < count; id += 2) { await index.DeleteAsync(remove, id, _ordered); }
        await harness.CommitAsync(remove);

        var reader = await harness.BeginAsync();
        ulong[] pinned = Enumerable.Range(0, count / 2).Select(i => 2UL * (ulong)i).ToArray();
        long longestHold = 0;
        int holds = 0;
        index.QueryReadTimedForTest = ticks =>
        {
            holds++;
            longestHold = Math.Max(longestHold, ticks);
        };
        await using var scan = index.OpenScan(reader.Snapshot, _phrase, visitLimit: visitLimit, memoryLimitBytes: memoryLimit);
        var actual = new List<ulong>();
        (await scan.MoveNextAsync()).ShouldBeTrue();
        actual.Add(scan.CurrentEntryReference);

        // Leave the enumerator suspended while a second actor updates both lists, inserts
        // references on both sides of the continuation and prunes physically dead versions.
        using var staged = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var writer = DedicatedTestTask.Run(async () =>
        {
            var change = await harness.BeginAsync();
            for (ulong id = 0; id < count; id += 4)
            {
                await index.DeleteAsync(change, id, _ordered);
                await index.InsertAsync(change, id, documentLength, _reversed);
                await index.InsertAsync(change, id + 1, documentLength, _ordered);
            }
            staged.Set();
            release.Wait(TimeSpan.FromSeconds(30)).ShouldBeTrue();
            await harness.CommitAsync(change);
            var abort = await harness.BeginAsync();
            for (ulong id = 2; id < count; id += 4) { await index.DeleteAsync(abort, id, _ordered); }
            await index.InsertAsync(abort, count, documentLength, _ordered);
            await harness.RollbackAsync(abort);
            var red = _ordered[1].Term;
            long physical = index.GetCounters(red).PostingCount;
            long removed = 0;
            long previousPass = index.CompletedPrunePasses;
            for (int pass = 0; previousPass == index.CompletedPrunePasses && pass < 32; pass++)
            {
                removed += await harness.IndexManager.PruneAsync(reader.Sequence);
            }
            index.CompletedPrunePasses.ShouldBeGreaterThan(previousPass);
            removed.ShouldBeGreaterThan(0);
            index.GetCounters(red).PostingCount.ShouldBe(physical - count / 2);
        });
        try
        {
            staged.Wait(TimeSpan.FromSeconds(30)).ShouldBeTrue();
            for (int i = 0; i < 66; i++)
            {
                (await scan.MoveNextAsync()).ShouldBeTrue();
                actual.Add(scan.CurrentEntryReference);
            }
        }
        finally { release.Set(); }
        await writer.WaitAsync(TimeSpan.FromSeconds(30));
        while (await scan.MoveNextAsync())
        {
            scan.RequiresRecheck.ShouldBeFalse();
            actual.Add(scan.CurrentEntryReference);
        }
        scan.StoppedAtBound.ShouldBeFalse();
        actual.ShouldBe(pinned);
        await harness.CommitAsync(reader);
        var fresh = await harness.BeginAsync();
        var after = await MatchesAsync(index, fresh.Snapshot, _phrase);
        after.ShouldBe(Enumerable.Range(0, count).Where(i => i % 4 is 1 or 2).Select(i => (ulong)i));
        await harness.CommitAsync(fresh);
        index.QueryReadTimedForTest = null;
        holds.ShouldBeGreaterThan(0);
        _output.WriteLine($"Query read holds {holds}, longest {Stopwatch.GetElapsedTime(0, longestHold).TotalMilliseconds:F4} ms.");
    }

    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - OpenScan: committed text phrases and ranks survive a torn page write")]
    public async Task OpenScan_TornDataPageAfterCommit_ShouldRecoverTheSameMatchesAndRanks()
    {
        var point = new CrashPoint { DurableSectors = 1 };
        var data = new CrashSimulationStream(true, point, "data");
        var journal = new CrashSimulationStream(false, point, "journal") { DurableFlushesOnly = true };
        var harness = new IndexTestHarness(data, journal);
        var (manager, index) = await PostingTestModel.CreateAsync(harness);
        var registrations = manager.ExportRegistrations();
        harness.Storage.Checkpoint();
        var seed = await harness.BeginAsync();
        for (ulong id = 0; id < 180; id++)
        {
            await index.InsertAsync(seed, id, documentLength, id % 3 == 0 ? _reversed : _ordered);
        }
        await harness.CommitAsync(seed);
        var snapshot = PostingTestModel.View();
        ulong[] before = await MatchesAsync(index, snapshot, _phrase);
        before.Length.ShouldBe(120);
        var top = index.FindTopK(snapshot, _phrase, 11, visitLimit: visitLimit, memoryLimitBytes: memoryLimit);
        top.StoppedAtBound.ShouldBeFalse();

        point.CrashWhen = (stream, operation, _, _) => stream == "data" && operation == "Write";
        try
        {
            harness.Storage.Checkpoint();
        }
        catch (Exception) when (point.HasCrashed) { }
        finally
        {
            try { await harness.DisposeAsync(); }
            catch (Exception) when (point.HasCrashed) { }
        }
        point.HasCrashed.ShouldBeTrue();
        await using var recovered = IndexTestHarness.Reopen(data.CaptureDurable(), journal.CaptureDurable(), []);
        var reopened = PostingTestModel.Attach(recovered, registrations);
        (await MatchesAsync(reopened, snapshot, _phrase)).ShouldBe(before);
        var after = reopened.FindTopK(snapshot, _phrase, 11, visitLimit: visitLimit, memoryLimitBytes: memoryLimit);
        after.StoppedAtBound.ShouldBeFalse();
        after.Matches.ShouldBe(top.Matches);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - OpenScan: unweighted membership reads legacy opaque payloads after a crash")]
    public async Task OpenScan_OpaquePostingsAfterPowerLoss_ShouldReadMembershipWithoutDecodingPositions()
    {
        var point = new CrashPoint { DurableSectors = 1 };
        var image = await PostingCrashWorkload.RunAsync(PostingCrashWorkload.Operation.Mutate, point, 1);
        point.HasCrashed.ShouldBeTrue();
        await using var harness = IndexTestHarness.Reopen(image.Data, image.Journal, image.Receipts);
        var manager = PostingIndexManager.Create(harness.IndexManager, image.Postings);
        manager.TryGetIndex(1, "terms", out var index).ShouldBeTrue();
        (await MatchesAsync(index, PostingTestModel.View(), TextQuery.ParseLiteral("common & !rare")))
            .ShouldBe(new ulong[] { 1 });
    }

    private static async Task<ulong[]> MatchesAsync(PostingIndex index, TransactionSnapshot snapshot, TextQuery query)
    {
        var result = new List<ulong>();
        await using var scan = index.OpenScan(snapshot, query, visitLimit: visitLimit, memoryLimitBytes: memoryLimit);
        while (await scan.MoveNextAsync())
        {
            scan.RequiresRecheck.ShouldBeFalse();
            result.Add(scan.CurrentEntryReference);
        }
        scan.StoppedAtBound.ShouldBeFalse();
        return result.ToArray();
    }

    private static PostingTerm[] Terms(int redPosition, int bluePosition) =>
    [
        PostingTerm.Encode(TextLexeme.Create("blue", [TextPosition.Create(bluePosition)])),
        // These additional positions force the red list across several posting leaves.
        // Only the explicit A-weight position participates in the test phrase.
        PostingTerm.Encode(TextLexeme.Create("red", Enumerable.Range(10, documentLength - 2)
            .Select(i => TextPosition.Create(i)).Prepend(TextPosition.Create(redPosition, TextWeight.A))))
    ];
}
