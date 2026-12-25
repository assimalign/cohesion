using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

using Shouldly;
using Xunit;
using Xunit.Abstractions;

using Assimalign.Cohesion.Database.Documents.Internal;
using Assimalign.Cohesion.Database.Documents.Tests.TestObjects;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Documents.Catalog.Tests;

public sealed partial class DocumentCatalogTests
{
    private readonly ITestOutputHelper _output;

    public DocumentCatalogTests(ITestOutputHelper output)
    {
        _output = output;
    }

    [Theory(DisplayName = "Cohesion Test [Database.Documents.Catalog] - Lookup: the current version and that of an old snapshot stay apart until the purge (#1281)")]
    [InlineData(32)]
    [InlineData(256)]
    public async Task FindDocument_RetainedHistory_ShouldFollowEachSnapshot(int versions)
    {
        // Arrange
        await using var fixture = await Fixture.Create();
        await fixture.Write("item", "{}");
        var pinned = await fixture.Coordinator.BeginAsync(IsolationLevel.Snapshot);
        var original = fixture.Catalog.FindDocument(fixture.Collection.Id, "item", pinned.Snapshot);
        for (int version = 1; version <= versions; version++) { await fixture.Write("item", "{}"); }
        var reader = await fixture.Coordinator.BeginAsync(IsolationLevel.Snapshot);

        // Act
        var current = fixture.Catalog.FindDocument(fixture.Collection.Id, "item", reader.Snapshot);
        var retained = fixture.Catalog.FindDocument(fixture.Collection.Id, "item", pinned.Snapshot);

        // Assert
        current!.Value.Version.ShouldBe((ulong)versions + 1);
        retained.ShouldBe(original);
        fixture.Coordinator.RunVersionPurgePass(default).ShouldBe(0);
        await fixture.Coordinator.RollbackAsync(reader);
        await fixture.Coordinator.RollbackAsync(pinned);
        fixture.Coordinator.RunVersionPurgePass(default).ShouldBeGreaterThan(0);
        fixture.Catalog.CachedVersions.Count().ShouldBe(2);
        var fresh = await fixture.Coordinator.BeginAsync(IsolationLevel.Snapshot);
        fixture.Catalog.GetDocuments(fixture.Collection.Id, null, fresh.Snapshot).ShouldHaveSingleItem().ShouldBe(current.Value);
        await fixture.Coordinator.RollbackAsync(fresh);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Documents.Catalog] - Deletion: the document is absent now and stays for an old snapshot (#1281)")]
    public async Task FindDocument_DeletedRetainedHistory_ShouldFollowEachSnapshot()
    {
        // Arrange
        await using var fixture = await Fixture.Create();
        var coordinator = fixture.Coordinator;
        var catalog = fixture.Catalog;
        var parent = fixture.Collection.Id;
        await fixture.Write("item", "{}");
        var pinned = await coordinator.BeginAsync(IsolationLevel.Snapshot);
        var original = catalog.FindDocument(parent, "item", pinned.Snapshot);
        for (int version = 0; version < 64; version++)
        {
            await fixture.Write("item", "{}");
        }
        var deleting = await coordinator.BeginAsync(IsolationLevel.Snapshot);
        await catalog.DeleteDocumentAsync(parent, "item", deleting);
        catalog.FindDocument(parent, "item", deleting.Snapshot).ShouldBeNull();
        await coordinator.RollbackAsync(deleting);
        var restored = await coordinator.BeginAsync(IsolationLevel.Snapshot);
        catalog.FindDocument(parent, "item", restored.Snapshot).ShouldNotBeNull();
        await coordinator.RollbackAsync(restored);
        var delete = await coordinator.BeginAsync(IsolationLevel.Snapshot);
        await catalog.DeleteDocumentAsync(parent, "item", delete);
        await coordinator.CommitAsync(delete);
        var current = await coordinator.BeginAsync(IsolationLevel.Snapshot);

        // Act
        var found = catalog.FindDocument(parent, "item", current.Snapshot);

        // Assert
        found.ShouldBeNull();
        catalog.FindDocument(parent, "item", pinned.Snapshot).ShouldBe(original);
        catalog.GetDocuments(parent, null, current.Snapshot).ShouldBeEmpty();
        await coordinator.RollbackAsync(current);
        await coordinator.RollbackAsync(pinned);
        coordinator.RunVersionPurgePass(default).ShouldBeGreaterThan(0);
        catalog.CachedVersions.Count().ShouldBe(1);
        var fresh = await coordinator.BeginAsync(IsolationLevel.Snapshot);
        catalog.FindDocument(parent, "item", fresh.Snapshot).ShouldBeNull();
        await coordinator.RollbackAsync(fresh);
    }

    [Theory(DisplayName = "Cohesion Test [Database.Documents.Catalog] - Rollback: many own versions leave one behind and restore the version before them (#1281)")]
    [InlineData(32)]
    [InlineData(256)]
    public async Task FindDocument_RolledBackOwnHistory_ShouldRestorePriorVersion(int versions)
    {
        // Arrange
        await using var fixture = await Fixture.Create();
        var coordinator = fixture.Coordinator;
        var catalog = fixture.Catalog;
        var parent = fixture.Collection.Id;
        await fixture.Write("item", "{}");
        var pinned = await coordinator.BeginAsync(IsolationLevel.Snapshot);
        var original = catalog.FindDocument(parent, "item", pinned.Snapshot);
        var writer = await coordinator.BeginAsync(IsolationLevel.Snapshot);
        for (int version = 0; version < versions; version++)
        {
            await fixture.WriteIn(writer, "item", "{}");
        }

        // The collection, the version before the writer and its last one.
        catalog.CachedVersions.Count().ShouldBe(3);
        await coordinator.RollbackAsync(writer);
        var reader = await coordinator.BeginAsync(IsolationLevel.Snapshot);

        // Act
        var found = catalog.FindDocument(parent, "item", reader.Snapshot);

        // Assert
        found.ShouldBe(original);
        catalog.CachedVersions.Count().ShouldBe(2);
        catalog.FindDocument(parent, "item", pinned.Snapshot).ShouldBe(original);
        await coordinator.RollbackAsync(reader);
        await coordinator.RollbackAsync(pinned);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Documents.Catalog] - Lookup: writer order survives late publication, reopen and same-writer rollback (#1281)")]
    public async Task FindDocument_OutOfOrderPublication_ShouldPreserveVersionSelection()
    {
        // Arrange: a read-committed writer begins first but replaces a later writer.
        await using var fixture = await Fixture.Create();
        var earlier = await fixture.Coordinator.BeginAsync(IsolationLevel.ReadCommitted);
        var later = await fixture.Coordinator.BeginAsync(IsolationLevel.Snapshot);
        await fixture.WriteIn(later, "item", "{\"n\":2}");
        await fixture.Coordinator.CommitAsync(later);
        var oldReader = await fixture.Coordinator.BeginAsync(IsolationLevel.Snapshot);
        var oldVersion = fixture.Catalog.FindDocument(fixture.Collection.Id, "item", oldReader.Snapshot);
        await fixture.WriteIn(earlier, "item", "{\"n\":1}");
        await fixture.Coordinator.CommitAsync(earlier);
        var reader = await fixture.Coordinator.BeginAsync(IsolationLevel.Snapshot);
        var expected = fixture.Catalog.FindDocument(fixture.Collection.Id, "item", reader.Snapshot);

        // Act
        fixture.Catalog.FindDocument(fixture.Collection.Id, "item", oldReader.Snapshot).ShouldBe(oldVersion);
        var writer = await fixture.Coordinator.BeginAsync(IsolationLevel.Snapshot);
        for (int version = 0; version < 20; version++) { await fixture.WriteIn(writer, "item", "{\"n\":3}"); }
        var own = fixture.Catalog.FindDocument(fixture.Collection.Id, "item", writer.Snapshot);
        await fixture.Coordinator.RollbackAsync(writer);

        // Assert
        fixture.Catalog.FindDocument(fixture.Collection.Id, "item", oldReader.Snapshot).ShouldBe(oldVersion);
        fixture.Storage.ReadContent(Content(expected!.Value)).Span.SequenceEqual(Encoding.UTF8.GetBytes("{\"n\":1}")).ShouldBeTrue();
        own!.Value.Version.ShouldBeGreaterThan(expected.Value.Version);
        fixture.Catalog.FindDocument(fixture.Collection.Id, "item", reader.Snapshot).ShouldBe(expected);
        await fixture.Coordinator.RollbackAsync(reader);
        await fixture.Coordinator.RollbackAsync(oldReader);

        // Opened again, the version of the earlier writer is still the current one.
        fixture.Storage.WriteAheadJournal.Flush(forceDurable: false);
        using var storage = DocumentStorage.Open(Clone(fixture.Data), Clone(fixture.Journal), new MemoryStream(), false);
        await using var coordinator = new TransactionCoordinator(storage, storage.WriteAheadJournal, storage.Records);
        var plan = coordinator.AnalyzeAndScrub();
        var catalog = DocumentCatalog.Open(storage, coordinator);
        await catalog.RecoverIndexesAsync(plan.Aborted);
        coordinator.CompleteRecovery();
        catalog.FindDocument(fixture.Collection.Id, "item", Latest()).ShouldBe(expected);
    }
}
