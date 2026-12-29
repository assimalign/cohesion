using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Storage.Tests.TestObjects;
using Assimalign.Cohesion.Database.Storage.Units;

// Deviates from RootNamespace because the Documents and Blob tests link this file and supply their own strategies.
namespace Assimalign.Cohesion.Database.Tests;

// A database that its engine did not close: what the next open reads, writes and releases.
public sealed partial class DatabaseContractTests
{
    [Fact(DisplayName = "Cohesion Test [Database] - An open replays the journal of a crashed database once")]
    public async Task OpenDatabaseAsync_CrashedDatabase_ShouldReplayOnceAsync()
    {
        // Arrange
        var image = await CaptureImageAsync();
        var strategy = new ImageStrategy(image);
        await using var engine = await BuildAsync(strategy);

        // Act
        var database = await engine.OpenDatabaseAsync("sales", CancellationToken.None);

        // Assert: one pass verifies and applies the records, one finds the records of each page, and the
        // check reads those of the pages it needs. A second replay would add at least one pass.
        strategy.Opens.ShouldBe(1);
        strategy.JournalReadsAtOpen.ShouldBeLessThan(CountingMemoryStream.JournalReadBytes(image.Journal, 3));
        (await ReadDataAsync(database)).ShouldBe(7);
    }

    [Theory(DisplayName = "Cohesion Test [Database] - An open that has started recovers the database after its token is canceled")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OpenDatabaseAsync_CanceledAfterItStarted_ShouldRecoverAsync(bool writes)
    {
        // Arrange: a client that gives up, such as a timed-out handshake, must not send the next one back to the start.
        var strategy = new ImageStrategy(await CaptureImageAsync());
        using var cancellation = new CancellationTokenSource();
        await using var engine = await BuildAsync(strategy);
        if (writes) { strategy.DataWritten = cancellation.Cancel; }
        else { strategy.JournalReading = cancellation.Cancel; }

        // Act
        var database = await engine.OpenDatabaseAsync("sales", cancellation.Token);

        // Assert
        cancellation.IsCancellationRequested.ShouldBeTrue();
        strategy.Opens.ShouldBe(1);
        (await ReadDataAsync(database)).ShouldBe(7);
    }

    [Theory(DisplayName = "Cohesion Test [Database] - A failed open releases every file and changes none")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OpenDatabaseAsync_FailedOpen_ShouldReleaseTheFilesAsync(bool header)
    {
        // Arrange: the header page is empty, or the journal cannot be read.
        var image = await CaptureImageAsync();
        if (header) { image.Data.AsSpan(0, Page.Size).Clear(); }
        var strategy = new ImageStrategy(image);
        if (!header) { strategy.JournalReading = () => throw new IOException("Injected read failure."); }
        await using var engine = await BuildAsync(strategy);

        // Act
        await Should.ThrowAsync<DatabaseException>(async () => await engine.OpenDatabaseAsync("sales", CancellationToken.None));

        // Assert
        AssertReleased(strategy);
        strategy.Data!.Writes.ShouldBe(0);
        strategy.Journal!.Writes.ShouldBe(0);
    }

    // The journal is long enough that a whole pass over it outweighs the check's reads of single pages.
    private static async Task<(byte[] Data, byte[] Journal)> CaptureImageAsync()
    {
        string root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string directory = await CaptureUnfinishedAsync(root, [], CancellationToken.None, writes: 1_000);
            var image = (Data: File.ReadAllBytes(Path.Combine(directory, DataSet + ".dat")), Journal: File.ReadAllBytes(Path.Combine(directory, DataSet + ".log")));
            JournalFrames.UsedLength(image.Journal).ShouldBeGreaterThan(2L * Page.Size);
            return image;
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private static void AssertReleased(ImageStrategy strategy)
    {
        strategy.Data!.CanRead.ShouldBeFalse();
        strategy.Journal!.CanRead.ShouldBeFalse();
        strategy.Backup!.CanRead.ShouldBeFalse();
    }

    // Serves one database from the bytes that its last storage left behind, and counts the device calls.
    // It disposes nothing itself: the open of the storage releases the streams of a failed open.
    private sealed partial class ImageStrategy
    {
        private (byte[] Data, byte[] Journal) _image;

        internal ImageStrategy((byte[] Data, byte[] Journal) image)
        {
            _image = image;
        }

        internal CountingMemoryStream? Data { get; private set; }
        internal CountingMemoryStream? Journal { get; private set; }
        internal CountingMemoryStream? Backup { get; private set; }
        internal int Opens { get; private set; }
        internal long JournalReadsAtOpen { get; private set; }
        internal Action? JournalReading { get; set; }
        internal Action? DataWritten { get; set; }

        private T OpenImage<T>(Func<StorageStream, StorageStream, StorageStream, T> open)
        {
            Opens++;
            if (Data is not null) { _image = (Data.ToArray(), Journal!.ToArray()); }
            Data = new CountingMemoryStream(_image.Data) { Written = DataWritten };
            Journal = new CountingMemoryStream(_image.Journal) { BytesReading = JournalReading };
            Backup = new CountingMemoryStream([]);
            try { return open(new StorageStream(Data), new StorageStream(Journal), new StorageStream(Backup)); }
            finally { JournalReadsAtOpen = Journal.BytesRead; }
        }
    }
}
