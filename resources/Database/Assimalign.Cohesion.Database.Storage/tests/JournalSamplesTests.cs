using System.Linq;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Storage.Internal;
using Assimalign.Cohesion.Database.Storage.Tests.TestObjects;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Database.Storage.Tests;

public sealed class JournalSamplesTests
{
    [Fact(DisplayName = "Cohesion Test [Storage] - Journal observation: cancellation boundaries match the header-selected verification and replay")]
    public void JournalReadBytes_MultiplePieces_ShouldExcludeStandaloneCheckpointSearch()
    {
        using var file = new CrashSimulationStream();
        using var journal = StorageJournal.Create(file);
        journal.AppendOperation(1, new byte[117]);
        journal.Checkpoint([]);
        for (int i = 0; i < 4; i++) { journal.AppendOperation(2, new byte[100000]); }
        journal.EnsureDurable(journal.AppendCommit(2));
        var image = file.CaptureDurable();

        using var medium = new CountingMemoryStream(image);
        using var opened = StorageJournal.Create(medium);
        opened.EnsureInitialized(redoOffset: journal.RedoOffset);
        CountingMemoryStream.JournalReadBytes(image, 1).ShouldBe(medium.BytesRead);
        opened.ReadRecoveryAnalysis(default, out var token);
        opened.ReadRecoveryRecords(token).Count().ShouldBe(6);
        CountingMemoryStream.JournalReadBytes(image, 2).ShouldBe(medium.BytesRead);
    }

    [Fact(DisplayName = "Cohesion Test [Storage] - Journal observation: count a checkpoint split at every byte and preserve all confirmed slots on failure")]
    public void Collect_SplitCheckpoint_ShouldCountOnlyFrameBytes()
    {
        for (int split = 1; split < 38; split++)
        {
            using var file = new JournalTrackingStream();
            using var journal = StorageJournal.Create(new SimulatedDurableFileHandle(file));
            journal.AppendOperation(1, new byte[StorageJournalPieces.Capacity - split - 38]);
            journal.Checkpoint([]);
            file.Counters.Written.ShouldBe(StorageJournalPieces.Capacity - split + 38L);
            file.Counters.Truncations.ShouldBe(1);

            file.Confirm();
            byte[] confirmed = file.ToArray();
            file.Position = 0;
            file.Write([1, 2, 3]);
            file.SetLength(10);
            using var reopened = file.CopyJournal(new JournalTrackingStream(), confirmedOnly: true);
            reopened.ToArray().ShouldBe(confirmed);
        }
    }

    [Fact(DisplayName = "Cohesion Test [Storage] - Journal observation: complete append/truncate cycles cannot disappear (#1285)")]
    public async Task CollectAsync_CyclesBetweenObservations_ShouldCountEveryAppendAndTruncation()
    {
        using var journal = new JournalTrackingStream();
        var writers = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var result = await JournalSamples.CollectAsync(() =>
        {
            // Both complete cycles happen before the first observation.
            if (!writers.Task.IsCompleted)
            {
                journal.Write(new byte[2048]);
                journal.SetLength(0);
                journal.Position = 0;
                journal.Write(new byte[2048]);
                journal.SetLength(0);
                writers.SetResult();
            }
            return journal.Counters;
        }, 4096, writers.Task);

        result.Written.ShouldBe(4096);
        result.Truncations.ShouldBe(2);
        result.Largest.ShouldBe(2048);
    }
}
