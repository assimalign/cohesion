using System;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Documents.Internal;
using Assimalign.Cohesion.Database.Documents.Tests.TestObjects;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Documents.Catalog.Tests;

public sealed partial class DocumentCatalogTests
{
    [Theory(DisplayName = "Cohesion Test [Database.Documents.Catalog] - Late writer: its version is the current one, below that of an open writer (#1281)")]
    [InlineData(32, false)]
    [InlineData(32, true)]
    [InlineData(256, false)]
    [InlineData(256, true)]
    public async Task FindDocument_LateReadCommittedWriter_ShouldSeeItsVersion(int versions, bool reopen)
    {
        // Arrange
        await using var fixture = new CatalogHistoryDatabase();
        var parent = Guid.NewGuid();
        var earlier = await fixture.Coordinator.BeginAsync(IsolationLevel.ReadCommitted);
        for (int version = 1; version <= versions; version++)
        {
            var writer = await fixture.Coordinator.BeginAsync(IsolationLevel.Snapshot);
            ulong value = (ulong)version;
            await fixture.Catalog.SaveDocumentAsync(new DocumentCatalogEntry(parent, "item", value, 1, 2, 0), writer);
            await fixture.Coordinator.CommitAsync(writer);
        }
        {
            var writer = earlier;
            ulong value = (ulong)versions + 1;
            await fixture.Catalog.SaveDocumentAsync(new DocumentCatalogEntry(parent, "item", value, 1, 2, 0), writer);
        }
        await fixture.Coordinator.CommitAsync(earlier);
        if (reopen) { await fixture.ReopenAsync(); }
        var pending = await fixture.Coordinator.BeginAsync(IsolationLevel.Snapshot);
        {
            var writer = pending;
            ulong value = (ulong)versions + 2;
            await fixture.Catalog.SaveDocumentAsync(new DocumentCatalogEntry(parent, "item", value, 1, 2, 0), writer);
        }
        var reader = await fixture.Coordinator.BeginAsync(IsolationLevel.Snapshot);

        // Act
        var found = fixture.Catalog.FindDocument(parent, "item", reader.Snapshot);
        var own = fixture.Catalog.FindDocument(parent, "item", pending.Snapshot);

        // Assert
        found!.Value.Version.ShouldBe((ulong)versions + 1);
        own!.Value.Version.ShouldBe((ulong)versions + 2);
        await fixture.Coordinator.RollbackAsync(reader);
        await fixture.Coordinator.RollbackAsync(pending);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Documents.Catalog] - Reopen: a deleted document is absent and its versions are reclaimed (#1281, #1529)")]
    public async Task Open_AllTombstonedHistory_ShouldLeaveTheNameAbsentAndReclaimIt()
    {
        // Arrange
        await using var fixture = new CatalogHistoryDatabase();
        var parent = Guid.NewGuid();
        for (ulong value = 1; value <= 2; value++)
        {
            var writer = await fixture.Coordinator.BeginAsync(IsolationLevel.Snapshot);
            await fixture.Catalog.SaveDocumentAsync(new DocumentCatalogEntry(parent, "item", value, 1, 2, 0), writer);
            await fixture.Coordinator.CommitAsync(writer);
        }
        var reader = await fixture.Coordinator.BeginAsync(IsolationLevel.Snapshot);
        var expected = fixture.Catalog.FindDocument(parent, "item", reader.Snapshot);
        var deleting = await fixture.Coordinator.BeginAsync(IsolationLevel.Snapshot);
        await fixture.Catalog.DeleteDocumentAsync(parent, "item", deleting);
        await fixture.Coordinator.CommitAsync(deleting);
        fixture.Coordinator.RunVersionPurgePass(default);
        expected!.Value.Version.ShouldBe(2UL);
        fixture.Catalog.FindDocument(parent, "item", reader.Snapshot).ShouldBe(expected);
        fixture.Catalog.GetDocuments(parent, null, reader.Snapshot).ShouldHaveSingleItem().ShouldBe(expected.Value);

        // Act: the reader is gone, and with it the last snapshot that sees the document.
        await fixture.ReopenAsync();

        // Assert
        var fresh = await fixture.Coordinator.BeginAsync(IsolationLevel.Snapshot);
        fixture.Catalog.FindDocument(parent, "item", fresh.Snapshot).ShouldBeNull();
        fixture.Catalog.GetDocuments(parent, null, fresh.Snapshot).ShouldBeEmpty();
        fixture.Catalog.CachedVersions.ShouldBeEmpty();
        ReadStoredVersions(fixture.Storage).Count.ShouldBe(1);
        await fixture.Coordinator.RollbackAsync(fresh);
        fixture.Coordinator.RunVersionPurgePass(default).ShouldBe(1);
        ReadStoredVersions(fixture.Storage).ShouldBeEmpty();
    }
}
