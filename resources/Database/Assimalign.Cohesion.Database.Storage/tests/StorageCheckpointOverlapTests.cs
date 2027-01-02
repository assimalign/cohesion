using System;
using System.Linq;
using System.Threading;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Storage.Internal;
using Assimalign.Cohesion.Database.Storage.Tests.TestObjects;
using Assimalign.Cohesion.Database.Storage.Units;

namespace Assimalign.Cohesion.Database.Storage.Tests;

/// <summary>
/// Cut power while two checkpoints race a known sequence of changes. At most
/// one commit has uncertain durability. A crash may retain all or none of that
/// commit. Neither a live bracket nor its rollback may leave any visible bytes.
/// </summary>
public sealed class StorageCheckpointOverlapTests
{
    [Theory(DisplayName = "Cohesion Test [Storage] - Power loss during overlapping page changes and two checkpoints preserves whole commits")]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(7)]
    [InlineData(15)]
    [InlineData(-1)]
    public void Checkpoint_CrashDuringEveryWriteAndFlush_ShouldPreserveConfirmedWork(int sectors)
    {
        // Arrange. The last case chooses each sector of every write independently.
        var dry = new Workload(Point(sectors, 0));
        dry.Execute();
        var steps = dry.Steps;
        dry.Check(dry.Storage);
        dry.Storage.Dispose();
        steps.Count(entry => entry == dry.SecondPageWrite).ShouldBe(2);
        steps.ShouldContain("journal Sync 0 0");
        steps.ShouldContain("data Sync 0 0");

        for (int i = 0; i < steps.Length; i++)
        {
            var point = Point(sectors, i + 1);
            string context = $"step {i + 1} ({steps[i]}), sectors {sectors}, seed {point.SectorSeed}";
            try
            {
                // Act
                var run = new Workload(point);
                point.CrashAtWrite = point.Writes + i + 1;
                LosePower(point, run.Execute);

                // Assert. Reopen directly after each loss, then make the next
                // checkpoint and verify that a second open still agrees.
                point.Log[^1].ShouldBe(steps[i]);
                using var recovered = TornStorage.Open(run.Storage.CaptureDurable());
                var state = run.Check(recovered);
                recovered.Checkpoint();
                using var again = TornStorage.Open(recovered.CaptureDurable());
                run.Check(again).ShouldBe(state);
            }
            catch (Exception error) { throw new ShouldAssertException(context, error); }
        }
    }

    [Theory(DisplayName = "Cohesion Test [Storage] - After loss in the second WRITE, recovery can itself lose power at every step")]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(7)]
    [InlineData(15)]
    [InlineData(-1)]
    public void Recovery_CrashDuringEveryWriteAndFlush_ShouldBeRepeatable(int sectors)
    {
        // Arrange a torn page in the second checkpoint, after the first one
        // published its redo point with a concurrent bracket still open.
        var first = new CrashPoint { DurableSectors = 7 };
        var run = new Workload(first);
        int visits = 0;
        first.CrashWhen = (file, operation, offset, count) =>
            $"{file} {operation} {offset} {count}" == run.SecondPageWrite && ++visits == 2;
        LosePower(first, run.Execute);
        visits.ShouldBe(2);
        var images = run.Storage.CaptureDurable();
        var dry = Point(sectors, 0);
        using var opened = TornStorage.Open(images, dry, checkpointOnOpen: true);
        var state = run.Check(opened);
        var steps = dry.Log;
        // Staged recovery coalesces the five owner pages and both allocations.
        steps.ShouldContain($"data Write {2 * Page.Size} {7 * Page.Size}");

        for (int i = 0; i < steps.Count; i++)
        {
            var point = Point(sectors, i + 1);
            point.CrashAtWrite = i + 1;
            string context = $"recovery step {i + 1} ({steps[i]}), sectors {sectors}, seed {point.SectorSeed}";
            try
            {
                // Act
                var data = new CrashSimulationStream(images.Data, true, point, "data");
                var journal = new CrashSimulationStream(images.Journal, true, point, "journal");
                LosePower(point, () => TornStorage.Open(data, journal, checkpointOnOpen: true));

                // Assert
                point.Log[^1].ShouldBe(steps[i]);
                using var again = TornStorage.Open((data.CaptureDurable(), journal.CaptureDurable()));
                run.Check(again).ShouldBe(state);
            }
            catch (Exception error) { throw new ShouldAssertException(context, error); }
        }
    }

    private static CrashPoint Point(int sectors, int step) => new()
    {
        CountFlushes = true,
        SectorSeed = sectors < 0 ? 113_000 + step : null,
        DurableSectors = Math.Max(0, sectors)
    };

    private static void LosePower(CrashPoint point, Action action)
    {
        try { action(); }
        catch (Exception error) when (point.HasCrashed
            && (error is SimulatedPowerLossException or StorageOfflineException || error.InnerException is SimulatedPowerLossException))
        {
            return;
        }
        // Journal trimming is optional after the slot is durable. A failed
        // SetLength is absorbed even though the simulated process is gone.
        point.HasCrashed.ShouldBeTrue();
        point.Log[^1].ShouldStartWith("journal SetLength ");
    }

    private readonly record struct State(byte Tag, int Owner);

    private sealed class Workload
    {
        private readonly CrashPoint _point;
        private readonly int _start;
        private readonly long[] _pages;
        private readonly long _freed;
        private State _confirmed = new(10, 8);
        private State? _pending;

        internal Workload(CrashPoint point)
        {
            _point = point;
            // An eight-frame pool takes one page per WRITE batch. The owner
            // pages are in clock order and fit, including the fresh allocation.
            Storage = TornStorage.Create(point, poolCapacity: 8);
            _pages = Storage.FillPages(5);
            _freed = Storage.FillPages(1, owner: 8)[0];
            Storage.Checkpoint();
            using var seed = Storage.BeginTransaction();
            foreach (long page in _pages) { Storage.Update(seed, (PageId)page, 0, Row(10)); }
            seed.Commit();
            _start = point.Writes;
        }

        internal TornStorage Storage { get; }
        internal string[] Steps => _point.Log.Skip(_start).ToArray();
        internal string SecondPageWrite => $"data Write {_pages[1] * Page.Size} {Page.Size}";

        internal void Execute()
        {
            // The free's commit has not been forced when BEGIN returns. The
            // first data write must follow the WAL flush through BEGIN.
            Storage.FreeOwner(8, awaitDurability: false);
            _pending = new State(10, 0);
            int before = _point.Writes;
            var finish = Storage.BeginCheckpoint([]);
            _point.Writes.ShouldBe(before);

            var open = Storage.BeginTransaction();
            Storage.Update(open, (PageId)_pages[3], 0, Row(95));
            var held = Storage.OpenPageForWrite(open, (PageId)_pages[4]);
            Storage.Update(open, (PageId)_pages[4], 0, Row(96));
            int header = StorageHeaderPage.SlotOffset(1 - Storage.HeaderState.Slot);
            int hooks = 0;
            Storage.DataFaults.OnWriteAt = (_pages[0] * Page.Size, () =>
            {
                Confirm();
                hooks++;
                Storage.DataFaults.OnWriteAt = (_pages[1] * Page.Size, () =>
                {
                    // Revisit the page already written, the one in flight and
                    // the one still waiting for its copy, in one atomic change.
                    Change(20, allocate: true);
                    hooks++;
                    Storage.DataFaults.OnWriteAt = (header, () =>
                    {
                        // The WAL suffix must survive the slot publication.
                        Change(25);
                        hooks++;
                    });
                });
            });
            finish(CancellationToken.None);
            hooks.ShouldBe(3);
            held.Dispose();
            open.Rollback();

            Change(30, wait: false);
            before = _point.Writes;
            var second = Storage.BeginCheckpoint([]);
            _point.Writes.ShouldBe(before);
            Storage.DataFaults.OnWriteAt = (_pages[0] * Page.Size, () =>
            {
                Confirm();
                hooks++;
            });
            second(CancellationToken.None);
            hooks.ShouldBe(4);
        }

        private void Change(byte tag, bool allocate = false, bool wait = true)
        {
            using var transaction = Storage.BeginTransaction();
            for (int i = 0; i < 3; i++) { Storage.Update(transaction, (PageId)_pages[i], 0, Row(tag)); }
            if (allocate)
            {
                ((long)Storage.Insert(transaction, 9, Row(9)).PageId).ShouldBe(_freed);
                Storage.Insert(transaction, 10, Row(10));
            }
            _pending = new State(tag, 9);
            transaction.Commit(awaitDurability: wait);
            if (wait) { Confirm(); }
        }

        private void Confirm()
        {
            _confirmed = _pending!.Value;
            _pending = null;
        }

        internal State Check(TornStorage storage)
        {
            var rows = storage.ScanOwner(7);
            rows.Count.ShouldBe(5);
            byte tag = rows[0][0];
            for (int i = 0; i < rows.Count; i++) { CheckRow(rows[i], i < 3 ? tag : (byte)10); }
            var original = storage.ScanOwner(8);
            var reused = storage.ScanOwner(9);
            var fresh = storage.ScanOwner(10);
            (original.Count + reused.Count).ShouldBeLessThanOrEqualTo(1);
            fresh.Count.ShouldBe(reused.Count);
            if (original.Count == 1) { CheckRow(original[0], 1); }
            if (reused.Count == 1) { CheckRow(reused[0], 9); CheckRow(fresh[0], 10); }
            var actual = new State(tag, original.Count == 1 ? 8 : reused.Count == 1 ? 9 : 0);
            (actual == _confirmed || actual == _pending).ShouldBeTrue(
                $"recovered {actual}, confirmed {_confirmed}, pending {_pending}");
            return actual;
        }

        private static byte[] Row(byte value)
        {
            var row = new byte[7000];
            row.AsSpan().Fill(value);
            return row;
        }

        private static void CheckRow(byte[] row, byte expected)
        {
            row.Length.ShouldBe(7000);
            row.AsSpan().IndexOfAnyExcept(expected).ShouldBe(-1);
        }
    }
}
