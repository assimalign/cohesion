using System;
using System.Diagnostics.Tracing;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.KeyValuePair.Internal;
using Assimalign.Cohesion.Database.Transactions;
using Assimalign.Cohesion.Testing;

namespace Assimalign.Cohesion.Database.KeyValuePair.Tests;

[Collection(nameof(KeyValueWorkerResilienceTests))]
public sealed class JournalAdmissionPauseTests
{
    [Theory(DisplayName = "Cohesion Test [Database.KeyValuePair] - Catalog writes wait outside the metadata monitor and honor cancellation (#1283)")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CheckpointWorker_PausedCatalogMutation_ShouldCancelOrResumeAsync(bool format)
    {
        // Arrange
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var release = new ManualResetEventSlim();
        await using var engine = KeyValueDatabaseEngine.Create("catalog-pause", new()
        { CheckpointJournalSize = 0, CheckpointInterval = TimeSpan.FromHours(1), MaintenanceInterval = TimeSpan.FromHours(1) });
        var database = await engine.CreateDatabaseAsync("paused", guard.Token);
        var registrations = database.IndexManager.ExportRegistrations();
        var gate = TransactionCheckpointInterlock.ForStorage(database.DataStorage);
        using (var bracket = database.DataStorage.BeginTransaction()) { bracket.Commit(); }
        var source = EventSource.GetSources().Single(s => s.Name == "Assimalign.Cohesion.Database.Transactions");
        using var recorder = new EventSourceRecorder(source, EventLevel.Verbose);
        int attempts = 0;
        var worker = engine.Workers.OfType<KeyValueCheckpointWorker>().Single();
        worker.BeforeCheckpoint = _ => { Interlocked.Increment(ref attempts); release.Wait(guard.Token); };
        gate.JournalSizeLimit = 2; database.DataStorage.CheckpointJournalSize = 1;
        gate.ObserveAdmissionPause().ShouldBeTrue();
        using var canceled = CancellationTokenSource.CreateLinkedTokenSource(guard.Token);
        try
        {
            // Act: cancel the first admission, then allow a second waiter to resume.
            var first = WriteAsync(canceled.Token);
            await WaitForAdmissionsAsync(1);
            var snapshot = await Task.Run(database.Catalog.CaptureSnapshot, guard.Token).WaitAsync(guard.Token);
            snapshot.IndexRegistrations.Count.ShouldBe(registrations.Count);
            canceled.Cancel();

            // Assert
            var failure = (await first.WaitAsync(guard.Token)).ShouldBeOfType<TransactionAdmissionCanceledException>();
            failure.CancellationToken.ShouldBe(canceled.Token);
            guard.IsCancellationRequested.ShouldBeFalse();
            database.Catalog.GetIndexRegistrations().Count.ShouldBe(registrations.Count);
            var second = WriteAsync(guard.Token);
            await WaitForAdmissionsAsync(2);
            second.IsCompleted.ShouldBeFalse();
            release.Set();
            engine.CheckpointNeededSignal.Set();
            (await second.WaitAsync(guard.Token)).ShouldBeNull();
            while (gate.IsAdmissionPaused) { await Task.Delay(1, guard.Token); }
            Volatile.Read(ref attempts).ShouldBeGreaterThan(0);
            gate.IsAdmissionPaused.ShouldBeFalse(); database.IsOffline.ShouldBeFalse();
            recorder.Events.ShouldNotContain(e => e.EventId == 0);
        }
        finally
        {
            worker.BeforeCheckpoint = null; release.Set(); gate.JournalSizeLimit = 0;
        }

        Task<Exception?> WriteAsync(CancellationToken cancellationToken) => Task.Factory.StartNew<Exception?>(() =>
            Record.Exception(() =>
            {
                if (format) { database.Catalog.SetEntrySpaceFormatVersionAsync(database.Catalog.EntrySpaceFormatVersion, cancellationToken).GetAwaiter().GetResult(); }
                else { database.Catalog.SaveIndexRegistrationsAsync(registrations, cancellationToken).GetAwaiter().GetResult(); }
            }), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

        async Task WaitForAdmissionsAsync(int count)
        {
            while (recorder.Events.Count(e => e.EventId == 25 && Equals(e.Payload![0], (string)database.DataStorage.Name)
                && Equals(e.Payload![1], "KeyValuePairCatalog")) < count)
            {
                await Task.Delay(1, guard.Token);
            }
        }
    }
}
