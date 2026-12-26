using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;
using Xunit.Abstractions;

using Assimalign.Cohesion.Database.Blob.Internal;
using Assimalign.Cohesion.Database.Blob.Tests.TestObjects;
using Assimalign.Cohesion.Database.Storage.Units;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Blob.Catalog.Tests;

public sealed partial class BlobCatalogTests
{
    private readonly ITestOutputHelper _output;

    public BlobCatalogTests(ITestOutputHelper output)
    {
        _output = output;
    }

    [Fact(DisplayName = "Cohesion Test [Database.Blob.Catalog] - Deletion: the blob is absent now and stays for an old snapshot (#1281)")]
    public async Task FindBlob_DeletedRetainedHistory_ShouldFollowEachSnapshot()
    {
        // Arrange
        await using var database = new TestDatabase();
        var coordinator = database.Coordinator;
        var catalog = database.Catalog;
        var parent = Guid.NewGuid();
        var entry = Entry(parent, "item");
        var seed = await coordinator.BeginAsync(IsolationLevel.Snapshot);
        await catalog.SaveBlobAsync(entry, seed);
        await coordinator.CommitAsync(seed);
        var pinned = await coordinator.BeginAsync(IsolationLevel.Snapshot);
        var original = catalog.FindBlob(parent, "item", pinned.Snapshot);
        for (int version = 0; version < 64; version++)
        {
            var writer = await coordinator.BeginAsync(IsolationLevel.Snapshot);
            await catalog.SaveBlobAsync(entry with { ETag = (ulong)version + 100 }, writer);
            await coordinator.CommitAsync(writer);
        }
        var deleting = await coordinator.BeginAsync(IsolationLevel.Snapshot);
        await catalog.DeleteBlobAsync(parent, "item", deleting);
        catalog.FindBlob(parent, "item", deleting.Snapshot).ShouldBeNull();
        await coordinator.RollbackAsync(deleting);
        var restored = await coordinator.BeginAsync(IsolationLevel.Snapshot);
        catalog.FindBlob(parent, "item", restored.Snapshot).ShouldNotBeNull();
        await coordinator.RollbackAsync(restored);
        var delete = await coordinator.BeginAsync(IsolationLevel.Snapshot);
        await catalog.DeleteBlobAsync(parent, "item", delete);
        await coordinator.CommitAsync(delete);
        var current = await coordinator.BeginAsync(IsolationLevel.Snapshot);

        // Act
        var found = catalog.FindBlob(parent, "item", current.Snapshot);

        // Assert
        found.ShouldBeNull();
        catalog.FindBlob(parent, "item", pinned.Snapshot).ShouldBe(original);
        catalog.GetBlobs(parent, null, current.Snapshot).ShouldBeEmpty();
        await coordinator.RollbackAsync(current);
        await coordinator.RollbackAsync(pinned);
        coordinator.RunVersionPurgePass(default).ShouldBeGreaterThan(0);
        catalog.CachedVersions.ShouldBeEmpty();
        var fresh = await coordinator.BeginAsync(IsolationLevel.Snapshot);
        catalog.FindBlob(parent, "item", fresh.Snapshot).ShouldBeNull();
        await coordinator.RollbackAsync(fresh);
    }

    [Theory(DisplayName = "Cohesion Test [Database.Blob.Catalog] - Rollback: many own versions leave one behind and restore the version before them (#1281)")]
    [InlineData(32)]
    [InlineData(256)]
    public async Task FindBlob_RolledBackOwnHistory_ShouldRestorePriorVersion(int versions)
    {
        // Arrange
        await using var database = new TestDatabase();
        var coordinator = database.Coordinator;
        var catalog = database.Catalog;
        var parent = Guid.NewGuid();
        var entry = Entry(parent, "item");
        var seed = await coordinator.BeginAsync(IsolationLevel.Snapshot);
        await catalog.SaveBlobAsync(entry, seed);
        await coordinator.CommitAsync(seed);
        var pinned = await coordinator.BeginAsync(IsolationLevel.Snapshot);
        var original = catalog.FindBlob(parent, "item", pinned.Snapshot);
        var writer = await coordinator.BeginAsync(IsolationLevel.Snapshot);
        for (int version = 0; version < versions; version++)
        {
            await catalog.SaveBlobAsync(entry with { ETag = (ulong)version + 100 }, writer);
        }

        // The version before the writer and its last one.
        catalog.CachedVersions.Count().ShouldBe(2);
        await coordinator.RollbackAsync(writer);
        var reader = await coordinator.BeginAsync(IsolationLevel.Snapshot);

        // Act
        var found = catalog.FindBlob(parent, "item", reader.Snapshot);

        // Assert
        found.ShouldBe(original);
        catalog.CachedVersions.Count().ShouldBe(1);
        catalog.FindBlob(parent, "item", pinned.Snapshot).ShouldBe(original);
        await coordinator.RollbackAsync(reader);
        await coordinator.RollbackAsync(pinned);
    }

    [Theory(DisplayName = "Cohesion Test [Database.Blob.Catalog] - Savepoint: own versions stay in the directory only while a savepoint can bring them back (#1529)")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SaveBlobAsync_SavepointEnded_ShouldKeepOneOwnVersion(bool rollback)
    {
        // Arrange
        await using var database = new TestDatabase();
        var entry = Entry(Guid.NewGuid(), "item");
        var writer = await database.Coordinator.BeginAsync(IsolationLevel.Snapshot);
        await database.Catalog.SaveBlobAsync(entry, writer);
        var mark = await database.Coordinator.CreateSavepointAsync(writer);
        for (uint etag = 1; etag <= 8; etag++) { await database.Catalog.SaveBlobAsync(entry with { ETag = etag }, writer); }
        int kept = database.Catalog.CachedVersions.Count();
        if (rollback) { await database.Coordinator.RollbackToSavepointAsync(writer, mark); }
        await database.Coordinator.ReleaseSavepointAsync(writer, mark);

        // Act
        for (uint etag = 11; etag <= 18; etag++) { await database.Catalog.SaveBlobAsync(entry with { ETag = etag }, writer); }

        // Assert
        kept.ShouldBe(9);
        database.Catalog.CachedVersions.Count().ShouldBe(1);
        database.Catalog.FindBlob(entry.ContainerId, "item", writer.Snapshot)!.Value.ETag.ShouldBe(18UL);
        await database.Coordinator.RollbackAsync(writer);
        database.Catalog.CachedVersions.ShouldBeEmpty();
    }

    [Fact(DisplayName = "Cohesion Test [Database.Blob.Catalog] - Lookup: writer order survives late publication, reopen and same-writer rollback (#1281)")]
    public async Task FindBlob_OutOfOrderPublication_ShouldPreserveVersionSelection()
    {
        // Arrange: a read-committed writer begins first but replaces a later writer.
        await using var database = new CatalogHistoryDatabase();
        var parent = Guid.NewGuid();
        var entry = Entry(parent, "item");
        var earlier = await database.Coordinator.BeginAsync(IsolationLevel.ReadCommitted);
        var later = await database.Coordinator.BeginAsync(IsolationLevel.Snapshot);
        await database.Catalog.SaveBlobAsync(entry with { ETag = 2 }, later);
        await database.Coordinator.CommitAsync(later);
        var oldReader = await database.Coordinator.BeginAsync(IsolationLevel.Snapshot);
        await database.Catalog.SaveBlobAsync(entry with { ETag = 1 }, earlier);
        await database.Coordinator.CommitAsync(earlier);
        var reader = await database.Coordinator.BeginAsync(IsolationLevel.Snapshot);

        // Act
        var selected = database.Catalog.FindBlob(parent, "item", reader.Snapshot);
        var retained = database.Catalog.FindBlob(parent, "item", oldReader.Snapshot);
        var writer = await database.Coordinator.BeginAsync(IsolationLevel.Snapshot);
        for (int version = 3; version <= 23; version++)
        {
            await database.Catalog.SaveBlobAsync(entry with { ETag = (ulong)version }, writer);
        }
        var own = database.Catalog.FindBlob(parent, "item", writer.Snapshot);
        await database.Coordinator.RollbackAsync(writer);

        // Assert
        selected.ShouldBe(entry with { ETag = 1 });
        retained.ShouldBe(entry with { ETag = 2 });
        own.ShouldBe(entry with { ETag = 23 });
        database.Catalog.FindBlob(parent, "item", oldReader.Snapshot).ShouldBe(retained);
        database.Catalog.FindBlob(parent, "item", reader.Snapshot).ShouldBe(selected);
        await database.Coordinator.RollbackAsync(reader);
        await database.Coordinator.RollbackAsync(oldReader);

        // Opened again, the version of the earlier writer is still the current one.
        await database.ReopenAsync();
        var fresh = await database.Coordinator.BeginAsync(IsolationLevel.Snapshot);
        database.Catalog.FindBlob(parent, "item", fresh.Snapshot).ShouldBe(selected);
        await database.Coordinator.RollbackAsync(fresh);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Blob.Catalog] - Overwrites: explicit purge bounds the data file and the directory (#1281)")]
    public async Task SaveBlob_SustainedContentOverwrites_ShouldReusePages()
    {
        // Arrange: 16 KiB per overwrite, 32 overwrites per explicit purge, no workers.
        await using var database = new TestDatabase();
        var containerId = Guid.NewGuid();
        byte[] payload = new byte[16 * 1024];
        BlobCatalogEntry? previous = null;
        long plateau = 0;
        for (int batch = 0; batch < 12; batch++)
        {
            for (int version = 0; version < 32; version++)
            {
                var writer = await database.Coordinator.BeginAsync(IsolationLevel.Snapshot);
                BlobContentReference content = default;
                await using (var upload = database.Storage.OpenWrite(database.Coordinator, writer,
                    value => { content = value; return default; }, _ => default, CancellationToken.None))
                {
                    payload[0] = (byte)(batch + version);
                    await upload.WriteAsync(payload, CancellationToken.None);
                }
                if (previous is { } old)
                {
                    await database.Storage.TombstoneContentAsync(database.Coordinator, writer,
                        new BlobContentReference(old.HeadLocation, old.Length, old.Checksum), CancellationToken.None);
                }
                var entry = Entry(containerId, "item") with
                {
                    ETag = (ulong)(batch * 32 + version + 1),
                    HeadLocation = content.Head,
                    Length = content.Length,
                    Checksum = content.Checksum
                };

                // Act
                await database.Catalog.SaveBlobAsync(entry, writer, CancellationToken.None);
                await database.Coordinator.CommitAsync(writer);
                previous = entry;
            }
            database.Coordinator.RunVersionPurgePass(default).ShouldBeGreaterThan(0);
            database.Coordinator.Checkpoint();
            if (batch == 2) { plateau = database.Data.Length; }
            _output.WriteLine($"Batch {batch + 1}: data bytes={database.Data.Length}, cached versions={database.Catalog.CachedVersions.Count()}");

            // Assert: allow one batch of pages for rotating checkpoint anchors and partially filled pages.
            if (batch > 2) { database.Data.Length.ShouldBeLessThanOrEqualTo(plateau + 128 * Page.Size); }
            var reader = await database.Coordinator.BeginAsync(IsolationLevel.Snapshot);
            database.Catalog.FindBlob(containerId, "item", reader.Snapshot).ShouldBe(previous);
            await using (var download = database.Storage.OpenRead(new BlobContentReference(previous!.Value.HeadLocation,
                previous.Value.Length, previous.Value.Checksum)))
            {
                using var bytes = new MemoryStream();
                await download.CopyToAsync(bytes, CancellationToken.None);
                bytes.ToArray().ShouldBe(payload);
            }
            await database.Coordinator.RollbackAsync(reader);
            database.Catalog.CachedVersions.Count().ShouldBe(1);
            database.Storage.GetOwnerPages(0).Count.ShouldBeLessThanOrEqualTo(2);
            database.Storage.GetOwnerPages(BlobStorage.ContentOwner).Count.ShouldBeLessThanOrEqualTo(3);
        }
        plateau.ShouldBeGreaterThan(0);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Blob.Catalog] - Save: a canceled one publishes nothing, and the next one works (#1281)")]
    public async Task SaveBlob_CanceledApply_ShouldKeepDirectoryUsable()
    {
        // Arrange
        await using var database = new TestDatabase();
        var writer = await database.Coordinator.BeginAsync(IsolationLevel.Snapshot);
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();

        // Act
        await Should.ThrowAsync<OperationCanceledException>(async () =>
            await database.Catalog.SaveBlobAsync(Entry(Guid.NewGuid(), "item"), writer, canceled.Token));

        // Assert
        database.Catalog.CachedVersions.ShouldBeEmpty();
        await database.Catalog.SaveBlobAsync(Entry(Guid.NewGuid(), "item"), writer);
        await database.Coordinator.CommitAsync(writer);
        database.Catalog.CachedVersions.Count().ShouldBe(1);
    }
}
