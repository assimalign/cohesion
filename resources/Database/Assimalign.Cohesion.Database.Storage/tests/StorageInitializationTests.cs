using System;
using System.Collections.Generic;
using System.IO;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Storage.Internal;
using Assimalign.Cohesion.Database.Storage.Tests.TestObjects;
using Assimalign.Cohesion.Database.Storage.Units;

namespace Assimalign.Cohesion.Database.Storage.Tests;

/// <summary>
/// Checks the durable boundary between creation, the first commit and a clean reopen.
/// </summary>
public sealed class StorageInitializationTests
{
    /// <summary>
    /// A header that verifies proves the data page was flushed before it was issued.
    /// </summary>
    /// <param name="policy">The durability requested for the new storage.</param>
    /// <param name="durable">Whether both flushes must reach the medium.</param>
    [Theory(DisplayName = "Cohesion Test [Storage] - Creation flushes the first data page before issuing the header")]
    [InlineData(StorageCommitDurability.Synchronous, true)]
    [InlineData(StorageCommitDurability.Grouped, true)]
    [InlineData(StorageCommitDurability.None, false)]
    public void InitializeNew_EachPolicy_ShouldFlushDataThenHeader(StorageCommitDurability policy, bool durable)
    {
        // Arrange
        var events = new List<string>();
        var point = new CrashPoint
        {
            CrashWhen = (file, operation, offset, count) =>
            {
                events.Add($"{file} {operation} {offset} {count}");
                return false;
            },
            Flushed = (file, sync) => events.Add($"{file} flush {sync}")
        };

        // Act
        using var storage = TornStorage.Create(point, durability: policy);

        // Assert
        events.ShouldBe(new[]
        {
            $"data SetLength {2 * Page.Size} 0",
            $"data Write {Page.Size} {Page.Size}",
            $"data flush {durable}",
            $"data Write 0 {Page.Size}",
            $"data flush {durable}"
        });
        storage.Log.LastLsn.ShouldBe(0L);
    }

    /// <summary>
    /// A one-shot failure leaves later writes possible, including a shutdown checkpoint.
    /// </summary>
    /// <param name="page">The initial page whose first write fails.</param>
    [Theory(DisplayName = "Cohesion Test [Storage] - A failed initial page write releases the files without publishing a header")]
    [InlineData(1)]
    [InlineData(0)]
    public void InitializeNew_InitialPageWriteFails_ShouldReleaseFilesWithoutCheckpoint(int page)
    {
        // Arrange
        string directory = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string dataPath = Path.Combine(directory, "store.dat");
            string journalPath = Path.Combine(directory, "store.log");
            string backupPath = Path.Combine(directory, "store.bak");
            var fault = new FlushFaultingHandle(StorageStream.FromFile(dataPath)) { FailWriteAt = page * Page.Size };
            using var data = new StorageStream(fault);
            using var journal = StorageStream.FromFile(journalPath);
            using var backup = StorageStream.FromFile(backupPath);

            // Act
            Should.Throw<IOException>(() => WorkerStorage.Create(data, journal, backup));

            // Assert: reopen exclusively before the test disposes its own handles.
            fault.FailWriteAt.ShouldBeNull();
            using var primary = File.Open(dataPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            using var log = File.Open(journalPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            using var copy = File.Open(backupPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            var header = new byte[Page.Size];
            primary.ReadExactly(header);
            StorageHeaderPage.TryReadSlot(header, 0, out _).ShouldBeFalse();
            StorageHeaderPage.TryReadSlot(header, 1, out _).ShouldBeFalse();
            log.Length.ShouldBe(0L);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    /// <summary>
    /// Growth after the data flush cannot raise the page count that the header certifies.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [Storage] - A header counts only pages covered by its preceding data sync")]
    public void FlushHeader_ConcurrentGrowthAfterDataSync_ShouldCountOnlySyncedPages()
    {
        // Arrange
        Action? afterSync = null;
        var point = new CrashPoint
        {
            Flushed = (file, durable) =>
            {
                if (file == "data" && durable) { afterSync?.Invoke(); }
            }
        };
        using var storage = TornStorage.Create(point, dataWriteThrough: false);
        long durablePages = 0;
        long livePages = 0;
        afterSync = () =>
        {
            afterSync = null;
            // Observe the unsynced extension before the subsequent slot flush can cover it.
            DedicatedTestTask.Run(() => storage.FillPages(1)).WaitAsync(TimeSpan.FromSeconds(30)).GetAwaiter().GetResult();
            livePages = storage.Data.Length / Page.Size;
            durablePages = storage.CaptureDurable().Data.LongLength / Page.Size;
        };

        // Act
        storage.FlushHeader();

        // Assert
        durablePages.ShouldBe(2L);
        livePages.ShouldBe(3L);
        StorageHeaderPage.TryReadSlot(storage.CaptureDurable().Data, 1, out var slot).ShouldBeTrue();
        slot!.Generation.ShouldBe(2L);
        slot.TotalPageCount.ShouldBe(durablePages);
    }

    /// <summary>
    /// The first acknowledged row must survive loss of all unsynced bytes without a checkpoint.
    /// </summary>
    /// <param name="policy">The durable commit policy.</param>
    [Theory(DisplayName = "Cohesion Test [Storage] - The first acknowledged commit survives on synced bytes alone")]
    [InlineData(StorageCommitDurability.Synchronous)]
    [InlineData(StorageCommitDurability.Grouped)]
    public void Commit_FirstRow_ShouldRecoverFromDurableFiles(StorageCommitDurability policy)
    {
        // Arrange
        using var storage = TornStorage.Create(dataWriteThrough: false, journalWriteThrough: false,
            journalDurableFlushesOnly: true, durability: policy);

        // Act
        var row = storage.Insert("first");
        using var recovered = TornStorage.Open(storage.CaptureDurable());

        // Assert
        recovered.Read(row.PageId, row.SlotIndex).ShouldBe("first");
    }

    /// <summary>
    /// Deferring the open-time checkpoint leaves an idle database idle.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [Storage] - A clean reopen is due for a timed checkpoint only after a write")]
    public void IsCheckpointDue_CleanReopen_ShouldWaitForAWrite()
    {
        // Arrange
        using var storage = TornStorage.Create();
        storage.Insert("first");
        storage.Dispose();

        // Act
        using var reopened = TornStorage.Open(storage.CaptureDurable(), checkpointOnOpen: false);

        // Assert
        reopened.IsCheckpointDue(TimeSpan.Zero).ShouldBeFalse();
        reopened.Insert("next");
        reopened.IsCheckpointDue(TimeSpan.Zero).ShouldBeTrue();
    }
}
