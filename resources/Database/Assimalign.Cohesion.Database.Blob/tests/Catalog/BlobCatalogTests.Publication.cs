using System;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Blob.Tests.TestObjects;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Blob.Catalog.Tests;

public sealed partial class BlobCatalogTests
{
    [Theory(DisplayName = "Cohesion Test [Database.Blob.Catalog] - Late writer: its version is the current one, below that of an open writer (#1281)")]
    [InlineData(32, false)]
    [InlineData(32, true)]
    [InlineData(256, false)]
    [InlineData(256, true)]
    public async Task FindBlob_LateReadCommittedWriter_ShouldSeeItsVersion(int versions, bool reopen)
    {
        // Arrange
        await using var fixture = new CatalogHistoryDatabase();
        var parent = Guid.NewGuid();
        var entry = Entry(parent, "item");
        var earlier = await fixture.Coordinator.BeginAsync(IsolationLevel.ReadCommitted);
        for (int version = 1; version <= versions; version++)
        {
            var writer = await fixture.Coordinator.BeginAsync(IsolationLevel.Snapshot);
            ulong value = (ulong)version;
            await fixture.Catalog.SaveBlobAsync(entry with { ETag = value }, writer);
            await fixture.Coordinator.CommitAsync(writer);
        }
        {
            var writer = earlier;
            ulong value = (ulong)versions + 1;
            await fixture.Catalog.SaveBlobAsync(entry with { ETag = value }, writer);
        }
        await fixture.Coordinator.CommitAsync(earlier);
        if (reopen) { await fixture.ReopenAsync(); }
        var pending = await fixture.Coordinator.BeginAsync(IsolationLevel.Snapshot);
        {
            var writer = pending;
            ulong value = (ulong)versions + 2;
            await fixture.Catalog.SaveBlobAsync(entry with { ETag = value }, writer);
        }
        var reader = await fixture.Coordinator.BeginAsync(IsolationLevel.Snapshot);

        // Act
        var found = fixture.Catalog.FindBlob(parent, "item", reader.Snapshot);
        var own = fixture.Catalog.FindBlob(parent, "item", pending.Snapshot);

        // Assert
        found!.Value.ETag.ShouldBe((ulong)versions + 1);
        own!.Value.ETag.ShouldBe((ulong)versions + 2);
        await fixture.Coordinator.RollbackAsync(reader);
        await fixture.Coordinator.RollbackAsync(pending);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Blob.Catalog] - Reopen: a deleted blob is absent and its versions are reclaimed (#1281, #1529)")]
    public async Task Open_AllTombstonedHistory_ShouldLeaveTheNameAbsentAndReclaimIt()
    {
        // Arrange
        await using var fixture = new CatalogHistoryDatabase();
        var parent = Guid.NewGuid();
        var entry = Entry(parent, "item");
        for (ulong value = 1; value <= 2; value++)
        {
            var writer = await fixture.Coordinator.BeginAsync(IsolationLevel.Snapshot);
            await fixture.Catalog.SaveBlobAsync(entry with { ETag = value }, writer);
            await fixture.Coordinator.CommitAsync(writer);
        }
        var reader = await fixture.Coordinator.BeginAsync(IsolationLevel.Snapshot);
        var expected = fixture.Catalog.FindBlob(parent, "item", reader.Snapshot);
        var deleting = await fixture.Coordinator.BeginAsync(IsolationLevel.Snapshot);
        await fixture.Catalog.DeleteBlobAsync(parent, "item", deleting);
        await fixture.Coordinator.CommitAsync(deleting);
        fixture.Coordinator.RunVersionPurgePass(default);
        expected!.Value.ETag.ShouldBe(2UL);
        fixture.Catalog.FindBlob(parent, "item", reader.Snapshot).ShouldBe(expected);
        fixture.Catalog.GetBlobs(parent, null, reader.Snapshot).ShouldHaveSingleItem().ShouldBe(expected.Value);

        // Act: the reader is gone, and with it the last snapshot that sees the blob.
        await fixture.ReopenAsync();

        // Assert
        var fresh = await fixture.Coordinator.BeginAsync(IsolationLevel.Snapshot);
        fixture.Catalog.FindBlob(parent, "item", fresh.Snapshot).ShouldBeNull();
        fixture.Catalog.GetBlobs(parent, null, fresh.Snapshot).ShouldBeEmpty();
        fixture.Catalog.CachedVersions.ShouldBeEmpty();
        ReadStoredVersions(fixture.Storage).Count.ShouldBe(1);
        await fixture.Coordinator.RollbackAsync(fresh);
        fixture.Coordinator.RunVersionPurgePass(default).ShouldBe(1);
        ReadStoredVersions(fixture.Storage).ShouldBeEmpty();
    }
}
