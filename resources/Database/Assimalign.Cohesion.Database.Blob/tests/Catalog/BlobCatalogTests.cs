using System;
using System.Buffers.Binary;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Blob.Internal;
using Assimalign.Cohesion.Database.Blob.Storage;
using Assimalign.Cohesion.Database.Blob.Tests.TestObjects;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Storage.Units;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Blob.Catalog.Tests;

[Collection(nameof(BlobLockHandoffCollection))]
public sealed partial class BlobCatalogTests
{
    [Fact(DisplayName = "Cohesion Test [Database.Blob.Catalog] - Listing: Should preserve metadata, ownership and ordinal prefix isolation")]
    public async Task Listing_ShouldPreserveMetadataAndContainerIsolation()
    {
        await using var database = new TestDatabase();
        var context = await database.Coordinator.BeginAsync(IsolationLevel.Snapshot);
        var first = new BlobContainerMetadata(Guid.NewGuid(), "archive", DatabaseObjectOwner.Schema, "ArchiveSchema");
        var second = new BlobContainerMetadata(Guid.NewGuid(), "live");
        await database.Catalog.SaveContainerAsync(first, context);
        await database.Catalog.SaveContainerAsync(second, context);
        var entry = Entry(first.Id, "reports/alpha");
        await database.Catalog.SaveBlobAsync(entry, context);
        await database.Catalog.SaveBlobAsync(Entry(first.Id, "Reports/beta"), context);
        await database.Catalog.SaveBlobAsync(Entry(second.Id, "reports/other"), context);
        await database.Coordinator.CommitAsync(context);

        var reader = await database.Coordinator.BeginAsync(IsolationLevel.Snapshot);
        database.Catalog.GetContainers(reader.Snapshot).Select(item => item.Name).ShouldBe(new[] { "archive", "live" });
        database.Catalog.FindContainer("archive", reader.Snapshot).ShouldBe(first);
        database.Catalog.GetBlobs(first.Id, "reports/", reader.Snapshot).ShouldHaveSingleItem().ShouldBe(entry);
        database.Catalog.GetBlobs(first.Id, null, reader.Snapshot).Count.ShouldBe(2);
        database.Catalog.FindBlob(second.Id, entry.Name, reader.Snapshot).ShouldBeNull();
        await database.Coordinator.RollbackAsync(reader);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Blob.Catalog] - MVCC: Should hide uncommitted metadata and restore it after rollback")]
    public async Task MetadataVersions_ShouldRespectSnapshotsAndRollback()
    {
        await using var database = new TestDatabase();
        var container = new BlobContainerMetadata(Guid.NewGuid(), "files");
        var original = Entry(container.Id, "item");
        var create = await database.Coordinator.BeginAsync(IsolationLevel.Snapshot);
        await database.Catalog.SaveContainerAsync(container, create);
        await database.Catalog.SaveBlobAsync(original, create);
        await database.Coordinator.CommitAsync(create);

        var oldReader = await database.Coordinator.BeginAsync(IsolationLevel.Snapshot);
        var writer = await database.Coordinator.BeginAsync(IsolationLevel.Snapshot);
        var replacement = original with { ETag = original.ETag + 1, ContentType = "application/new" };
        await database.Catalog.SaveBlobAsync(replacement, writer);
        await database.Catalog.DeleteContainerAsync(container.Id, writer);
        database.Catalog.FindBlob(container.Id, "item", writer.Snapshot).ShouldBe(replacement);
        database.Catalog.FindContainer("files", writer.Snapshot).ShouldBeNull();
        database.Catalog.FindBlob(container.Id, "item", oldReader.Snapshot).ShouldBe(original);
        database.Catalog.FindContainer("files", oldReader.Snapshot).ShouldBe(container);
        await database.Coordinator.RollbackAsync(writer);

        var reader = await database.Coordinator.BeginAsync(IsolationLevel.Snapshot);
        database.Catalog.FindBlob(container.Id, "item", reader.Snapshot).ShouldBe(original);
        database.Catalog.FindContainer("files", reader.Snapshot).ShouldBe(container);
        await database.Coordinator.RollbackAsync(reader);

        var committedWriter = await database.Coordinator.BeginAsync(IsolationLevel.Snapshot);
        await database.Catalog.SaveBlobAsync(replacement, committedWriter);
        await database.Coordinator.CommitAsync(committedWriter);
        database.Catalog.FindBlob(container.Id, "item", oldReader.Snapshot).ShouldBe(original);
        await database.Coordinator.RollbackAsync(oldReader);
        database.Coordinator.RunVersionPurgePass(default).ShouldBeGreaterThan(0);

        var fresh = await database.Coordinator.BeginAsync(IsolationLevel.Snapshot);
        database.Catalog.GetBlobs(container.Id, null, fresh.Snapshot).ShouldHaveSingleItem().ShouldBe(replacement);
        await database.Coordinator.RollbackAsync(fresh);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Blob.Catalog] - Crash: Should recover committed metadata and discard uncommitted publication")]
    public async Task Crash_ShouldPreserveCommittedMetadataAndScrubUncommittedVersions()
    {
        await using var database = new TestDatabase();
        var container = new BlobContainerMetadata(Guid.NewGuid(), "schema-files", DatabaseObjectOwner.Schema, "Documents");
        var original = Entry(container.Id, "retained");
        var create = await database.Coordinator.BeginAsync(IsolationLevel.Snapshot);
        await database.Catalog.SaveContainerAsync(container, create);
        await database.Catalog.SaveBlobAsync(original, create);
        await database.Coordinator.CommitAsync(create);

        var unfinished = await database.Coordinator.BeginAsync(IsolationLevel.Snapshot);
        await database.Catalog.SaveBlobAsync(original with { ETag = 12345 }, unfinished);
        await database.Catalog.SaveBlobAsync(Entry(container.Id, "unfinished"), unfinished);
        database.Storage.FlushPendingCommits();
        database.Storage.WriteBackDirtyPages(int.MaxValue);

        // Copy live persisted file assets before any disposal or logical rollback:
        // the new storage sees the same state as a separate process after a crash.
        using var reopenedStorage = BlobStorage.Open(
            Copy(database.Data),
            Copy(database.Journal),
            new MemoryStream(), checkpointOnOpen: false);
        await using var recovered = new TransactionCoordinator(reopenedStorage, reopenedStorage.WriteAheadJournal, reopenedStorage.Records);
        recovered.AnalyzeAndScrub();
        var catalog = BlobCatalog.Open(reopenedStorage, recovered);
        recovered.CompleteRecovery();
        var reader = await recovered.BeginAsync(IsolationLevel.Snapshot);
        catalog.FindContainer(container.Name, reader.Snapshot).ShouldBe(container);
        catalog.GetBlobs(container.Id, null, reader.Snapshot).ShouldHaveSingleItem().ShouldBe(original);
        catalog.FindBlob(container.Id, "unfinished", reader.Snapshot).ShouldBeNull();
        await recovered.RollbackAsync(reader);
        await database.Coordinator.RollbackAsync(unfinished);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Blob.Catalog] - Open: Should reject unsupported metadata formats")]
    public async Task Open_ShouldRejectUnsupportedFormat()
    {
        await using var database = new TestDatabase();
        byte[] malformed = new byte[34];
        malformed[16] = 1;
        malformed[17] = 255;
        using (var bracket = database.Storage.BeginTransaction())
        {
            database.Storage.InsertEntry(bracket, malformed);
            bracket.Commit();
        }
        Should.Throw<BlobCatalogException>(() => BlobCatalog.Open(database.Storage, database.Coordinator));
    }

    [Fact(DisplayName = "Cohesion Test [Database.Blob.Catalog] - Read: Should surface malformed live metadata rather than report it absent")]
    public async Task Read_ShouldRejectMalformedLiveMetadata()
    {
        foreach (string field in new[] { "files", "item", "text/plain" })
        {
            await Read_InvalidUtf8_ShouldReportCatalogCorruptionAsync(field);
        }

        await using var database = new TestDatabase();
        var writer = await database.Coordinator.BeginAsync(IsolationLevel.Snapshot);
        await database.Catalog.SaveContainerAsync(new BlobContainerMetadata(Guid.NewGuid(), "files"), writer);
        await database.Coordinator.CommitAsync(writer);
        using (var iterator = database.Storage.GetUnitIterator(0))
        {
            iterator.MoveNext().ShouldBeTrue();
            var unit = iterator.Current;
            byte[] malformed = unit.Data.ToArray();
            malformed[16] = 99;
            using var bracket = database.Storage.BeginTransaction();
            database.Storage.UpdateEntry(bracket, unit.PageId, unit.SlotIndex, malformed);
            bracket.Commit();
        }
        var reader = await database.Coordinator.BeginAsync(IsolationLevel.Snapshot);
        Should.Throw<BlobCatalogException>(() => database.Catalog.FindContainer("files", reader.Snapshot));
        await database.Coordinator.RollbackAsync(reader);
    }

    private static async Task Read_InvalidUtf8_ShouldReportCatalogCorruptionAsync(string field)
    {
        // Arrange
        await using var database = new TestDatabase();
        var container = new BlobContainerMetadata(Guid.NewGuid(), "files");
        var writer = await database.Coordinator.BeginAsync(IsolationLevel.Snapshot);
        await database.Catalog.SaveContainerAsync(container, writer);
        await database.Catalog.SaveBlobAsync(Entry(container.Id, "item"), writer);
        await database.Coordinator.CommitAsync(writer);
        StorageUnit unit;
        using (var iterator = database.Storage.GetUnitIterator(0))
        {
            do
            {
                iterator.MoveNext().ShouldBeTrue();
                unit = iterator.Current;
            }
            while (unit.Data.Span[16] != (field == "files" ? 1 : 2));
        }

        byte[] record = unit.Data.ToArray();
        // Both names start at byte 38. Content type follows the blob name and length.
        int offset = field == "text/plain" ? 38 + "item".Length + sizeof(long) + sizeof(int) : 38;
        record.AsSpan(offset).StartsWith(System.Text.Encoding.UTF8.GetBytes(field)).ShouldBeTrue();
        record[offset] = 0x80;
        using (var bracket = database.Storage.BeginTransaction())
        {
            database.Storage.UpdateEntry(bracket, unit.PageId, unit.SlotIndex, record);
            bracket.Commit();
        }

        // Act
        var failure = Should.Throw<BlobCatalogException>(() => BlobCatalog.Open(database.Storage, database.Coordinator));

        // Assert
        failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CB06006");
        var corruption = StorageCorruptionException.Find(failure).ShouldNotBeNull();
        corruption.Code.ShouldBe("CK06003");
        corruption.PageId.ShouldBe(unit.PageId);
        corruption.SlotIndex.ShouldBe(unit.SlotIndex);
        corruption.InnerException.ShouldBeOfType<BlobCatalogException>()
            .InnerException.ShouldBeOfType<System.Text.DecoderFallbackException>();
    }

    /// <summary>
    /// The directory keeps a reference to every version a blob's metadata had until a lookup finds
    /// it stale. Once the purge reclaims enough old versions to empty a metadata page, the page is
    /// freed, and a lookup that reaches one of its references treats it as reclaimed. Before #1342
    /// the lookup read the freed page and failed with "Page N is not allocated".
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [Database.Blob.Catalog] - Reclaimed versions: a lookup skips references into metadata pages the purge freed (#1342)")]
    public async Task FindBlob_PurgeFreedOldVersionPages_ShouldReturnTheLatestVersion()
    {
        // Arrange: enough versions of one blob's metadata to fill several metadata pages.
        await using var database = new TestDatabase();
        var container = new BlobContainerMetadata(Guid.NewGuid(), "files");
        var create = await database.Coordinator.BeginAsync(IsolationLevel.Snapshot);
        await database.Catalog.SaveContainerAsync(container, create);
        await database.Coordinator.CommitAsync(create);
        const ulong versions = 250;
        var entry = Entry(container.Id, "item");
        for (ulong etag = 1; etag <= versions; etag++)
        {
            var writer = await database.Coordinator.BeginAsync(IsolationLevel.Snapshot);
            await database.Catalog.SaveBlobAsync(entry with { ETag = etag }, writer);
            await database.Coordinator.CommitAsync(writer);
        }

        long freeBeforePurge = database.Storage.FreeSpaceMap.FreePageCount;
        database.Coordinator.RunVersionPurgePass(default).ShouldBeGreaterThan(0);
        var reader = await database.Coordinator.BeginAsync(IsolationLevel.Snapshot);

        // Act
        var latest = database.Catalog.FindBlob(container.Id, "item", reader.Snapshot);

        // Assert
        database.Storage.FreeSpaceMap.FreePageCount.ShouldBeGreaterThan(freeBeforePurge);
        latest.ShouldBe(entry with { ETag = versions });
        database.Catalog.GetBlobs(container.Id, null, reader.Snapshot).ShouldHaveSingleItem().ShouldBe(entry with { ETag = versions });
        await database.Coordinator.RollbackAsync(reader);
    }

    [Theory(DisplayName = "Cohesion Test [Database.Blob.Catalog] - Reclaimed versions: 120 overwrite and rollback rounds skip freed metadata pages (#1287)")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FindBlob_RepeatedPageReclamation_ShouldKeepCorrectMetadata(bool rollback)
    {
        // Arrange: each version requires its own page; the catalog keeps its cached references.
        await using var database = new TestDatabase();
        var container = new BlobContainerMetadata(Guid.NewGuid(), "files");
        var original = Entry(container.Id, new string('b', 6_000)) with { ETag = 1 };
        var create = await database.Coordinator.BeginAsync(IsolationLevel.Snapshot);
        await database.Catalog.SaveContainerAsync(container, create);
        await database.Catalog.SaveBlobAsync(Entry(container.Id, new string('p', 4_000)), create);
        await database.Catalog.SaveBlobAsync(original, create);
        await database.Coordinator.CommitAsync(create);
        int freed = 0;
        for (int round = 1; round <= 120; round++)
        {
            var before = database.Storage.GetOwnerPages(0).ToArray();
            var writer = await database.Coordinator.BeginAsync(IsolationLevel.Snapshot);
            var current = original with { ETag = (ulong)round + 1 };
            await database.Catalog.SaveBlobAsync(current, writer);
            var allocated = database.Storage.GetOwnerPages(0).Except(before).ShouldHaveSingleItem();

            // Act
            if (rollback) { await database.Coordinator.RollbackAsync(writer); }
            else
            {
                await database.Coordinator.CommitAsync(writer);
                database.Coordinator.RunVersionPurgePass(default).ShouldBeGreaterThan(0);
            }
            if (rollback) { database.Storage.FreeSpaceMap.IsAllocated(allocated).ShouldBeFalse(); }
            else { before.Count(page => !database.Storage.FreeSpaceMap.IsAllocated(page)).ShouldBe(1); }
            freed++;

            // Assert: a freed page behind the cached reference cannot hide the committed value.
            var reader = await database.Coordinator.BeginAsync(IsolationLevel.Snapshot);
            var expected = rollback ? original : current;
            database.Catalog.FindBlob(container.Id, original.Name, reader.Snapshot).ShouldBe(expected);
            database.Catalog.GetBlobs(container.Id, null, reader.Snapshot).Where(blob => blob.Name == original.Name)
                .ShouldHaveSingleItem().ShouldBe(expected);
            await database.Coordinator.CommitAsync(reader);
        }
        freed.ShouldBe(120);
    }

    /// <summary>
    /// A metadata page that cannot be read is not a reclaimed one: the lookup fails instead of
    /// reading the blob as absent (#1342).
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [Database.Blob.Catalog] - Reclaimed versions: a lookup over a malformed metadata page throws instead of reading the blob as absent (#1342)")]
    public async Task FindBlob_LatestVersionSlotMalformed_ShouldThrowStorageCorruption()
    {
        // Arrange: the newest metadata record's slot entry made to address bytes past its page.
        await using var database = new TestDatabase();
        var container = new BlobContainerMetadata(Guid.NewGuid(), "files");
        var writer = await database.Coordinator.BeginAsync(IsolationLevel.Snapshot);
        await database.Catalog.SaveContainerAsync(container, writer);
        await database.Catalog.SaveBlobAsync(Entry(container.Id, "item"), writer);
        await database.Coordinator.CommitAsync(writer);
        var page = database.Storage.GetOwnerPages(0)[^1];
        using (var handle = database.Storage.PageManager.GetPage(page))
        {
            int newest = new SlottedPage(handle.Page).SlotCount - 1;
            BinaryPrimitives.WriteUInt16LittleEndian(handle.Page.AsSpan().Slice(Page.Size - ((newest + 1) * 4), 2), Page.Size - 1);
        }

        var reader = await database.Coordinator.BeginAsync(IsolationLevel.Snapshot);

        // Act
        var failure = Should.Throw<StorageCorruptionException>(() => database.Catalog.FindBlob(container.Id, "item", reader.Snapshot));

        // Assert
        failure.PageId.ShouldBe(page);
        await database.Coordinator.RollbackAsync(reader);
    }

    [Theory(DisplayName = "Cohesion Test [Database.Blob.Catalog] - Lookup: current reads have constant work while a snapshot retains history (#1281)")]
    [InlineData(32)]
    [InlineData(256)]
    public async Task FindBlob_RetainedHistory_ShouldBoundCurrentRecordReads(int versions)
    {
        // Arrange
        await using var database = new TestDatabase();
        var container = new BlobContainerMetadata(Guid.NewGuid(), "files");
        var entry = Entry(container.Id, "item");
        var create = await database.Coordinator.BeginAsync(IsolationLevel.Snapshot);
        await database.Catalog.SaveContainerAsync(container, create);
        await database.Catalog.SaveBlobAsync(entry, create);
        await database.Coordinator.CommitAsync(create);
        var pinned = await database.Coordinator.BeginAsync(IsolationLevel.Snapshot);
        for (int version = 1; version <= versions; version++)
        {
            var writer = await database.Coordinator.BeginAsync(IsolationLevel.Snapshot);
            await database.Catalog.SaveBlobAsync(entry with { ETag = (ulong)version }, writer);
            await database.Coordinator.CommitAsync(writer);
        }
        var reader = await database.Coordinator.BeginAsync(IsolationLevel.Snapshot);

        // Act: count all metadata reads, including directory cleanup, in three rounds.
        long reads = long.MaxValue;
        for (int round = 0; round < 3; round++)
        {
            long before = database.Catalog.RecordReadCount;
            database.Catalog.FindBlob(container.Id, entry.Name, reader.Snapshot).ShouldBe(entry with { ETag = (ulong)versions });
            reads = Math.Min(reads, database.Catalog.RecordReadCount - before);
        }

        // Assert
        _output.WriteLine($"{versions} overwrites: minimum record reads of 3 rounds={reads}");
        reads.ShouldBe(3);
        database.Catalog.FindBlob(container.Id, entry.Name, pinned.Snapshot).ShouldBe(entry);
        database.Coordinator.RunVersionPurgePass(default).ShouldBe(0);
        await database.Coordinator.RollbackAsync(reader);
        await database.Coordinator.RollbackAsync(pinned);
        database.Coordinator.RunVersionPurgePass(default).ShouldBeGreaterThan(0);
        var fresh = await database.Coordinator.BeginAsync(IsolationLevel.Snapshot);
        for (int probe = 0; probe <= versions; probe++)
        {
            long before = database.Catalog.RecordReadCount;
            database.Catalog.GetBlobs(container.Id, null, fresh.Snapshot).ShouldHaveSingleItem();
            (database.Catalog.RecordReadCount - before).ShouldBeLessThanOrEqualTo(3);
        }
        database.Catalog.CachedReferenceCount.ShouldBe(2);
        await database.Coordinator.RollbackAsync(fresh);
    }

    private static BlobCatalogEntry Entry(Guid containerId, string name)
        => new(containerId, name, 0, "text/plain", 42,
            new DateTimeOffset(2026, 9, 17, 8, 30, 0, TimeSpan.FromHours(-4)),
            new DateTimeOffset(2026, 9, 17, 10, 30, 0, TimeSpan.FromHours(-4)), 0, 0);

    private static MemoryStream Copy(MemoryStream source)
    {
        var copy = new MemoryStream();
        copy.Write(source.ToArray());
        copy.Position = 0;
        return copy;
    }

    private sealed class TestDatabase : IAsyncDisposable
    {
        internal MemoryStream Data { get; } = new();
        internal MemoryStream Journal { get; } = new();
        internal BlobStorage Storage { get; }
        internal TransactionCoordinator Coordinator { get; }
        internal BlobCatalog Catalog { get; }

        internal TestDatabase()
        {
            Storage = BlobStorage.Create(Data, Journal, new MemoryStream(), "catalog-tests");
            Coordinator = new TransactionCoordinator(Storage, Storage.WriteAheadJournal, Storage.Records);
            Catalog = BlobCatalog.Open(Storage, Coordinator);
        }

        public async ValueTask DisposeAsync()
        {
            await Coordinator.DisposeAsync();
            await Storage.DisposeAsync();
        }
    }
}
