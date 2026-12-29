using System;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Storage.Tests.TestObjects;

namespace Assimalign.Cohesion.Database.Storage.Tests;

/// <summary>
/// Grouped commit durability with the thread pool held: a grouped commit's registration on the
/// gate and the flush worker's pass that releases it need no pool thread, so a pool other work has
/// filled delays neither. The tests run alone (<see cref="ThreadPoolSaturationCollection"/>).
/// </summary>
[Collection(ThreadPoolSaturationCollection.Name)]
public sealed class StorageGroupCommitThreadPoolTests
{
    /// <summary>
    /// The worker test's scenario (<see cref="GroupedCommitScenario.AssertCompletesOnWorkerFlush"/>)
    /// with every pool worker parked and a queue behind them. Its committer used to start with
    /// <c>Task.Run</c>: held this way, it never started and the registration wait timed out at
    /// 10 s: the failure CI showed at 64c4b831, most likely because parallel test classes filled the pool.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [Storage] - GroupCommit: A grouped commit registers and completes on the worker's flush while the thread pool runs nothing")]
    public void Commit_GroupedWithWorkerAndThreadPoolHeld_ShouldCompleteWhenWorkerFlushes()
    {
        // Arrange
        using var saturation = ThreadPoolSaturation.Start();

        // Act / Assert: the whole scenario, with its own assertions.
        GroupedCommitScenario.AssertCompletesOnWorkerFlush();

        // Assert: nothing queued to the pool since the saturation began has run, so the scenario
        // passed without it.
        saturation.HasHeld.ShouldBeTrue();
    }

    [Theory(DisplayName = "Cohesion Test [Storage] - Journal handoff: synchronous force, checkpoint and close make progress with the pool held")]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task EnsureDurableAsync_PoolHeld_ShouldAllowBlockingCallersAndClose(int action)
    {
        var faults = new DeviceFaults();
        using var medium = new CrashSimulationStream();
        using var journal = StorageJournal.Create(faults.WrapJournal(medium));
        long first = journal.AppendCommit(1);
        faults.StallJournalFlushes();
        ValueTask pending;
        using (var pool = ThreadPoolSaturation.Start())
        {
            var leader = DedicatedTestTask.Run(() => journal.EnsureDurableAsync(first).GetAwaiter().GetResult());
            try
            {
                SpinWait.SpinUntil(() => faults.StalledJournalFlushes == 1, TimeSpan.FromSeconds(10)).ShouldBeTrue();
                long later = journal.AppendCommit(2);
                pending = journal.EnsureDurableAsync(later);
                faults.ReleaseJournalFlushes();
                SpinWait.SpinUntil(() => leader.IsCompleted, TimeSpan.FromSeconds(10)).ShouldBeTrue();
                await leader;
                pending.IsCompleted.ShouldBeFalse();
                if (action == 1) { journal.EnsureDurable(later); }
                if (action == 2) { journal.Checkpoint([]); }
                if (action == 3)
                {
                    journal.Dispose();
                    pending.IsFaulted.ShouldBeTrue();
                    journal.EnsureDurableAsync(first).IsCompletedSuccessfully.ShouldBeTrue();
                    Should.Throw<ObjectDisposedException>(() => { _ = journal.EnsureDurableAsync(later); });
                }
                if (action is 1 or 2) { journal.EnsureDurableAsync(later).IsCompletedSuccessfully.ShouldBeTrue(); }
                pool.HasHeld.ShouldBeTrue();
            }
            finally { faults.Clear(); }
        }

        if (action == 3)
        {
            await Should.ThrowAsync<ObjectDisposedException>(pending.AsTask());
        }
        else
        {
            await pending.AsTask().WaitAsync(TimeSpan.FromSeconds(10));
            medium.FlushCount.ShouldBe(2);
        }
    }
}
