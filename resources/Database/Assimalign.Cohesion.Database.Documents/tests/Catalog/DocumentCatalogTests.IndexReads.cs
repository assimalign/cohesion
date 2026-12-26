using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Documents.Internal;
using Assimalign.Cohesion.Database.Documents.Tests.TestObjects;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Documents.Catalog.Tests;

public sealed partial class DocumentCatalogTests
{
    [Theory(DisplayName = "Cohesion Test [Documents.Catalog] - A failed statement reports its own error, and the next use reads the index trees again")]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(3)]
    public async Task SaveDocumentAsync_StatementFails_ShouldReadTheTreesAtTheNextUse(int unreadable)
    {
        // Arrange
        await using var f = await Fixture.Create();
        await f.CreateIndex("ix", "value");
        await f.Write("a", "{\"value\":1}");
        int registrations = CountRegistrations(f);
        int reads = 0;
        f.Catalog.AfterIndexRegistrationsCleared = () => { if (++reads <= unreadable) { throw new IOException("unreadable"); } };

        // Act
        await FailWriteAsync(f);
        int readsOfTheStatement = reads;
        for (int i = 0; i < unreadable; i++)
        { (await Should.ThrowAsync<IOException>(() => f.Search("ix", 1m, true, 9m, true))).Message.ShouldBe("unreadable"); }
        await f.Write("c", "{\"value\":3}");

        // Assert
        readsOfTheStatement.ShouldBe(0);
        reads.ShouldBe(unreadable + 1);
        CountRegistrations(f).ShouldBe(registrations);
        (await f.Search("ix", 1m, true, 9m, true)).ShouldBe(["a", "c"]);
        await VerifyOpenAsync(f, "a", "c");
    }

    [Fact(DisplayName = "Cohesion Test [Documents.Catalog] - A write without an index never records unread trees")]
    public async Task SaveCollectionAsync_TreesUnreadable_ShouldNotRecordThemTwice()
    {
        // Arrange
        await using var f = await Fixture.Create();
        await f.CreateIndex("ix", "value");
        await f.Write("a", "{\"value\":1}");
        int registrations = CountRegistrations(f);
        int reads = 0;
        f.Catalog.AfterIndexRegistrationsCleared = () => { if (++reads == 1) { throw new IOException("unreadable"); } };
        await FailWriteAsync(f);

        // Act: a new collection has no index to look up.
        var writer = await f.Coordinator.BeginAsync(IsolationLevel.Snapshot);
        await Should.ThrowAsync<IOException>(async () =>
            await f.Catalog.SaveCollectionAsync(new DocumentCollectionMetadata(Guid.NewGuid(), "second"), writer));
        await f.Catalog.SaveCollectionAsync(new DocumentCollectionMetadata(Guid.NewGuid(), "second"), writer);
        await f.Coordinator.CommitAsync(writer);

        // Assert
        reads.ShouldBe(2);
        CountRegistrations(f).ShouldBe(registrations);
        await VerifyOpenAsync(f, "a");
    }

    [Fact(DisplayName = "Cohesion Test [Documents.Catalog] - A writer that waits for a failed statement records no tree twice")]
    public async Task SaveCollectionAsync_WaitsForFailedStatement_ShouldNotRecordTheTreesTwice()
    {
        // Arrange: the second writer has the apply gate while the first one's failure returns.
        await using var f = await Fixture.Create();
        await f.CreateIndex("ix", "value");
        await f.Write("a", "{\"value\":1}");
        int registrations = CountRegistrations(f);
        using var applying = new ManualResetEventSlim();
        using var waiting = new ManualResetEventSlim();
        using var written = new ManualResetEventSlim();
        var failing = new AsyncLocal<bool>();
        f.Catalog.AfterIndexPostingApplied = _ =>
        {
            applying.Set();
            waiting.Wait(TimeSpan.FromSeconds(30)).ShouldBeTrue();
            throw new InvalidOperationException("statement");
        };
        f.Catalog.AfterIndexRegistrationsCleared = () => { if (failing.Value) { written.Wait(TimeSpan.FromSeconds(30)); } };

        // Act
        var first = Task.Run(async () =>
        {
            failing.Value = true;
            await Should.ThrowAsync<InvalidOperationException>(() => f.Write("b", "{\"value\":2}"));
        });
        applying.Wait(TimeSpan.FromSeconds(30)).ShouldBeTrue();
        var writer = await f.Coordinator.BeginAsync(IsolationLevel.Snapshot);
        var second = f.Catalog.SaveCollectionAsync(new DocumentCollectionMetadata(Guid.NewGuid(), "second"), writer).AsTask();
        second.IsCompleted.ShouldBeFalse();
        waiting.Set();
        await second;
        await f.Coordinator.CommitAsync(writer);
        written.Set();
        await first;

        // Assert
        CountRegistrations(f).ShouldBe(registrations);
        await VerifyOpenAsync(f, "a");
    }

    [Fact(DisplayName = "Cohesion Test [Documents.Catalog] - An undo that cannot read the index trees is repeated by the next purge")]
    public async Task RollbackAsync_TreesUnreadable_ShouldUndoTheIndexLater()
    {
        // Arrange
        await using var f = await Fixture.Create();
        await f.CreateIndex("ix", "value");
        await f.Write("a", "{\"value\":1}");
        int registrations = CountRegistrations(f);
        var writer = await f.Coordinator.BeginAsync(IsolationLevel.Snapshot);
        await f.WriteIn(writer, "b", "{\"value\":2}");
        int reads = 0;
        f.Catalog.AfterIndexRegistrationsCleared = () => { if (++reads == 1) { throw new IOException("unreadable"); } };
        f.Catalog.AfterIndexPostingApplied = _ => throw new InvalidOperationException("statement");
        await Should.ThrowAsync<InvalidOperationException>(() => f.WriteIn(writer, "c", "{\"value\":3}"));
        f.Catalog.AfterIndexPostingApplied = null;

        // Act
        await f.Coordinator.RollbackAsync(writer);
        int waiting = f.Coordinator.VersionStore.PendingAbortedPurges.Count();
        f.Coordinator.RunVersionPurgePass(CancellationToken.None);
        await f.Write("d", "{\"value\":4}");

        // Assert
        waiting.ShouldBe(1);
        reads.ShouldBe(2);
        CountRegistrations(f).ShouldBe(registrations);
        (await f.Search("ix", 1m, true, 9m, true)).ShouldBe(["a", "d"]);
        await VerifyOpenAsync(f, "a", "d");
    }

    [Theory(DisplayName = "Cohesion Test [Documents.Catalog] - A failed index build leaves no tree behind when the trees cannot be read")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CreateIndexAsync_FailsAndTreesUnreadable_ShouldForgetTheNewTree(bool purge)
    {
        // Arrange
        await using var f = await Fixture.Create();
        await f.CreateIndex("ix", "value");
        await f.Write("a", "{\"value\":1}");
        int registrations = CountRegistrations(f);
        int reads = 0;
        f.Catalog.AfterIndexRegistrationsCleared = () => { if (++reads == 1) { throw new IOException("unreadable"); } };
        f.Catalog.BeforeIndexRegistrationInsert = () => throw new InvalidOperationException("statement");

        // Act: the rollback has freed the page of the new tree, and memory still holds the tree.
        await Should.ThrowAsync<InvalidOperationException>(() => f.CreateIndex("second", "value"));
        f.Catalog.BeforeIndexRegistrationInsert = null;
        if (purge) { Should.Throw<IOException>(() => f.Coordinator.RunVersionPurgePass(CancellationToken.None)); }
        else { await Should.ThrowAsync<IOException>(() => f.Write("b", "{\"value\":2}")); }
        await f.Write("b", "{\"value\":2}");

        // Assert
        reads.ShouldBe(2);
        CountRegistrations(f).ShouldBe(registrations);
        await VerifyOpenAsync(f, "a", "b");
    }

    [Theory(DisplayName = "Cohesion Test [Documents.Catalog] - A purge that retires a tree beside unread ones records it once")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RunVersionPurgePass_TreesUnreadable_ShouldRetireTheDroppedTree(bool statementFails)
    {
        // Arrange
        await using var f = await Fixture.Create();
        await f.CreateIndex("ix", "value");
        await f.CreateIndex("old", "value");
        await f.Write("a", "{\"value\":1}");
        int registrations = CountRegistrations(f);
        var writer = await f.Coordinator.BeginAsync(IsolationLevel.Snapshot);
        await f.Catalog.DeleteIndexAsync(f.Collection.Id, "old", writer);
        await f.Coordinator.CommitAsync(writer);
        int reads = 0;
        f.Catalog.AfterIndexRegistrationsCleared = () => { if (++reads == 1) { throw new IOException("unreadable"); } };

        // Act: the purge reads the trees first after a failed statement, and last after the release of one.
        if (statementFails) { await FailWriteAsync(f); }
        for (int pass = 0; pass < 8 && reads == 0; pass++)
        {
            try { f.Coordinator.RunVersionPurgePass(CancellationToken.None); }
            catch (IOException error) { error.Message.ShouldBe("unreadable"); }
        }
        CountRegistrations(f).ShouldBeLessThanOrEqualTo(registrations);
        await f.Write("b", "{\"value\":2}");
        for (int pass = 0; pass < 8; pass++) { f.Coordinator.RunVersionPurgePass(CancellationToken.None); }

        // Assert
        reads.ShouldBeGreaterThan(1);
        CountRegistrations(f).ShouldBe(registrations - 1);
        await VerifyOpenAsync(f, "a", "b");
    }

    [Fact(DisplayName = "Cohesion Test [Documents.Catalog] - A retirement that cannot read the trees afterwards records the tree once")]
    public async Task Reclaim_TreesUnreadable_ShouldNotRecordTheTreeAgain()
    {
        // Arrange: the retirement marks the tree and stops, and the read after it fails too.
        await using var f = await Fixture.Create();
        await f.CreateIndex("ix", "value");
        await f.CreateIndex("old", "value");
        await f.Write("a", "{\"value\":1}");
        int registrations = CountRegistrations(f);
        var writer = await f.Coordinator.BeginAsync(IsolationLevel.Snapshot);
        await f.Catalog.DeleteIndexAsync(f.Collection.Id, "old", writer);
        await f.Coordinator.CommitAsync(writer);
        f.Catalog.AfterIndexRegistrationsCleared = () => throw new IOException("unreadable");
        f.Catalog.AfterIndexRetirementMutation = step =>
        {
            if (step == "retire-registration") { throw new InvalidOperationException("retirement"); }
        };
        Should.Throw<IOException>(() => f.Coordinator.RunVersionPurgePass(CancellationToken.None)).Message.ShouldBe("unreadable");
        f.Catalog.AfterIndexRegistrationsCleared = null;
        f.Catalog.AfterIndexRetirementMutation = null;

        // Act: the worker continues the retirement before any other use of a tree.
        for (int pass = 0; pass < 8; pass++) { f.Catalog.Reclaim(CancellationToken.None); }

        // Assert
        CountRegistrations(f).ShouldBe(registrations - 1);
        await VerifyOpenAsync(f, "a");
    }

    private static async Task FailWriteAsync(Fixture fixture)
    {
        fixture.Catalog.AfterIndexPostingApplied = _ => throw new InvalidOperationException("statement");
        await Should.ThrowAsync<InvalidOperationException>(() => fixture.Write("failed", "{\"value\":5}"));
        fixture.Catalog.AfterIndexPostingApplied = null;
    }

    private static int CountRegistrations(Fixture fixture)
    {
        int count = 0;
        using var registrations = fixture.Storage.GetUnitIterator(1);
        while (registrations.MoveNext()) { count++; }
        return count;
    }

    // Opens a copy of the files as they are now, as after a crash.
    private static async Task VerifyOpenAsync(Fixture fixture, params string[] expected)
    {
        fixture.Storage.WriteAheadJournal.Flush(forceDurable: false);
        using var storage = DocumentStorage.Open(Clone(fixture.Data), Clone(fixture.Journal), new MemoryStream(), false);
        await using var coordinator = new TransactionCoordinator(storage, storage.WriteAheadJournal, storage.Records);
        DocumentCatalog.EnsureIndexFormat(storage);
        var plan = coordinator.AnalyzeAndScrub();
        var catalog = DocumentCatalog.Open(storage, coordinator);
        await catalog.RecoverIndexesAsync(plan.Aborted);
        coordinator.CompleteRecovery();
        var found = await catalog.SearchIndexAsync(fixture.Collection.Id, "ix", 1m, true, 9m, true, Latest());
        found!.Select(document => document.Id).ShouldBe(expected);
    }
}
