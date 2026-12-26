using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Blob.Internal;
using Assimalign.Cohesion.Database.Blob.Tests.TestObjects;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Blob.Catalog.Tests;

public sealed partial class BlobCatalogTests
{
    [Theory(DisplayName = "Cohesion Test [Database.Blob.Catalog] - History: seeded operations match the physical highest-visible-writer oracle (#1281, #1529)")]
    [InlineData(17)]
    [InlineData(1281)]
    [InlineData(907)]
    [InlineData(1529)]
    public async Task FindBlob_SeededWriterHandoff_ShouldMatchPhysicalVisibilityOracle(int seed)
    {
        // Arrange: one model writer holds publication through commit or completed undo.
        await using var database = new CatalogHistoryDatabase();
        var random = new Random(seed);
        var parent = Guid.NewGuid();
        var readers = new List<TransactionContext>();
        var savepoints = new List<TransactionSavepoint>();
        TransactionContext? writer = null;
        TransactionSequence opened = TransactionSequence.None, forgotten = TransactionSequence.None;
        ulong version = 0;
        int verified = 0, deferred = 0, reopened = 0, partial = 0, stopped = 0;

        void Verify()
        {
            var stored = ReadStoredVersions(database.Storage);
            var snapshots = readers.Select(reader => reader.Snapshot).ToList();

            // A writer whose way back to a savepoint has failed reads nothing until it is repeated.
            bool returning = writer is not null && TransactionCoordinator.IsPartialUndoPending(writer);
            if (writer is not null && !returning) { snapshots.Add(writer.Snapshot); }
            foreach (var snapshot in snapshots)
            {
                var expected = new Dictionary<string, (BlobCatalogEntry Entry, TransactionSequence Writer)>(StringComparer.Ordinal);
                foreach (var (_, entry, created, deleted) in stored)
                {
                    if (!snapshot.IsVisible(created) || (deleted != TransactionSequence.None && snapshot.IsVisible(deleted))) { continue; }
                    if (!expected.TryGetValue(entry.Name, out var prior) || created >= prior.Writer)
                    {
                        expected[entry.Name] = (entry, created);
                    }
                }
                foreach (string name in Enumerable.Range(0, 6).Select(index => $"n{index}").Append("missing"))
                {
                    var actual = database.Catalog.FindBlob(parent, name, snapshot);
                    actual.ShouldBe(expected.TryGetValue(name, out var found) ? found.Entry : null,
                        $"seed={seed}, verification={verified}, name={name}, owner={snapshot.Owner.Value}");
                }
                database.Catalog.GetBlobs(parent, null, snapshot)
                    .ShouldBe(expected.Values.Select(value => value.Entry).OrderBy(entry => entry.Name, StringComparer.Ordinal));
                database.Catalog.GetBlobs(parent, "n1", snapshot)
                    .ShouldBe(expected.Values.Select(value => value.Entry).Where(entry => entry.Name.StartsWith("n1", StringComparison.Ordinal)));
            }

            // The catalog knows no version that is not stored. It knows every stored version but those that
            // were deleted when it was opened. It may have forgotten what the own writer has replaced and
            // what a purge or an undo had reached when it failed.
            var known = database.Catalog.CachedVersions.ToDictionary(version => (version.Location, version.Writer), version => version.Deleter);
            var pending = database.Coordinator.VersionStore.PendingAbortedPurges;
            bool IsUndoing(TransactionSequence sequence) => pending.Contains(sequence.Value) || (returning && sequence == writer!.Sequence);
            foreach (var (place, entry, created, deleted) in stored)
            {
                bool isKnown = known.Remove((BlobStorage.PackLocation(place.Page, place.Slot), created), out var knownDeleter);
                string where = $"seed={seed}, verification={verified}, name={entry.Name}, writer={created.Value}, deleter={deleted.Value}";
                if (deleted != TransactionSequence.None && deleted < opened) { isKnown.ShouldBeFalse(where); }
                else if ((deleted == TransactionSequence.None || deleted >= forgotten) && deleted != created && !IsUndoing(created))
                {
                    isKnown.ShouldBeTrue(where);
                }

                // It knows who has deleted the version. An undo that failed may have taken a deletion back
                // in the catalog alone.
                if (isKnown && !(knownDeleter == TransactionSequence.None && IsUndoing(deleted))) { knownDeleter.ShouldBe(deleted, where); }
            }
            known.ShouldBeEmpty($"seed={seed}, verification={verified}");
            verified++;
        }

        async Task Begin(IsolationLevel isolation = IsolationLevel.Snapshot)
        {
            writer = await database.Coordinator.BeginAsync(isolation);
            Verify();
        }

        async Task Save(string name)
        {
            var entry = Entry(parent, name) with { ETag = ++version };
            await database.Catalog.SaveBlobAsync(entry, writer!);
            Verify();
        }

        async Task Delete(string name)
        {
            await database.Catalog.DeleteBlobAsync(parent, name, writer!);
            Verify();
        }

        async Task End(bool commit)
        {
            if (commit) { await database.Coordinator.CommitAsync(writer!); }
            else { await database.Coordinator.RollbackAsync(writer!); }
            writer = null;
            savepoints.Clear();
            Verify();
        }

        async Task Reopen()
        {
            await database.ReopenAsync();
            writer = null;
            savepoints.Clear();
            readers.Clear();
            var first = await database.Coordinator.BeginAsync(IsolationLevel.Snapshot);
            opened = first.Sequence;
            await database.Coordinator.RollbackAsync(first);
            readers.Add(await database.Coordinator.BeginAsync(IsolationLevel.Snapshot));
            reopened++;
            Verify();
        }

        // Mandatory: a blob is deleted while a reader still sees it, and then the database is opened.
        await Begin();
        await Save("n0");
        await End(true);
        await Begin();
        await Save("n0");
        await End(true);
        readers.Add(await database.Coordinator.BeginAsync(IsolationLevel.Snapshot));
        Verify();
        await Begin();
        await Delete("n0");
        await End(true);
        await Reopen();

        // Mandatory late ReadCommitted publication followed by one invisible version.
        await Begin(IsolationLevel.ReadCommitted);
        var early = writer;
        writer = null;
        for (int index = 0; index < 32; index++)
        {
            await Begin();
            await Save("n1");
            await End(true);
        }
        writer = early;
        await Save("n1");
        await End(true);
        await Begin();
        await Save("n1");
        readers.Add(await database.Coordinator.BeginAsync(IsolationLevel.Snapshot));
        Verify();
        await End(false);
        await Begin();
        await Save("n1");
        await Reopen();

        // Mandatory recreate over a physically purged deletion, then rollback.
        await Begin();
        await Save("n0");
        await End(true);
        await Begin();
        await Delete("n0");
        await End(true);
        foreach (var reader in readers) { await database.Coordinator.RollbackAsync(reader); }
        readers.Clear();
        await Begin();
        database.Coordinator.RunVersionPurgePass(default).ShouldBeGreaterThan(0);
        database.Catalog.CachedVersions.Count().ShouldBe(1);
        await Save("n0");
        await End(false);
        readers.Add(await database.Coordinator.BeginAsync(IsolationLevel.Snapshot));
        Verify();

        // Act: random histories include savepoints, undo that fails half way, physical purge, retained
        // readers, same-writer saves/deletes/recreates, both isolation levels and repeated opening.
        for (int step = 0; step < 1000; step++)
        {
            if (database.Coordinator.VersionStore.PendingAbortedPurges.Count != 0)
            {
                // Until the undo is complete, the writer is in flight for every snapshot.
                if (random.Next(2) == 0) { await Reopen(); }
                else
                {
                    database.Coordinator.RunVersionPurgePass(default);
                    Verify();
                }
                continue;
            }
            string name = $"n{random.Next(6)}";
            switch (random.Next(16))
            {
                case 0:
                case 1:
                case 2:
                case 3:
                    if (writer is null) { await Begin(random.Next(2) == 0 ? IsolationLevel.Snapshot : IsolationLevel.ReadCommitted); }
                    await Save(name);
                    break;
                case 4:
                    if (writer is null) { await Begin(); }
                    await Delete(name);
                    break;
                case 5:
                    if (writer is not null) { await End(true); }
                    break;
                case 6:
                    if (writer is not null) { await End(false); }
                    break;
                case 7:
                    if (writer is null) { await Begin(); }
                    await Save(name);
                    database.ChangesBeforeFailure = random.Next(3);
                    await End(false);
                    database.ChangesBeforeFailure = null;
                    deferred += database.Coordinator.VersionStore.PendingAbortedPurges.Count;
                    break;
                case 8:
                    if (readers.Count < 12)
                    {
                        readers.Add(await database.Coordinator.BeginAsync(random.Next(3) == 0 ? IsolationLevel.ReadCommitted : IsolationLevel.Snapshot));
                    }
                    break;
                case 9:
                    if (readers.Count != 0)
                    {
                        int index = random.Next(readers.Count);
                        await database.Coordinator.RollbackAsync(readers[index]);
                        readers.RemoveAt(index);
                    }
                    break;
                case 10:
                    if (random.Next(4) == 0) { database.ChangesBeforeFailure = random.Next(3); }
                    try { database.Coordinator.RunVersionPurgePass(default); }
                    catch (IOException)
                    {
                        forgotten = database.Coordinator.PruneBound;
                        stopped++;
                    }
                    database.ChangesBeforeFailure = null;
                    break;
                case 11:
                    if (random.Next(4) == 0) { await Reopen(); }
                    break;
                case 12:
                case 13:
                    if (writer is null) { await Begin(); }
                    savepoints.Add(await database.Coordinator.CreateSavepointAsync(writer!));
                    break;
                case 14:
                    if (savepoints.Count == 0) { break; }
                    int target = random.Next(savepoints.Count);
                    if (random.Next(2) == 0)
                    {
                        database.ChangesBeforeFailure = random.Next(3);
                        try { await database.Coordinator.RollbackToSavepointAsync(writer!, savepoints[target]); }
                        catch (IOException) { partial++; }
                        database.ChangesBeforeFailure = null;
                        Verify();
                    }
                    await database.Coordinator.RollbackToSavepointAsync(writer!, savepoints[target]);
                    savepoints.RemoveRange(target + 1, savepoints.Count - target - 1);
                    break;
                case 15:
                    if (savepoints.Count == 0) { break; }
                    int released = random.Next(savepoints.Count);
                    await database.Coordinator.ReleaseSavepointAsync(writer!, savepoints[released]);
                    savepoints.RemoveRange(released, savepoints.Count - released);
                    break;
            }
            var fresh = await database.Coordinator.BeginAsync(IsolationLevel.Snapshot);
            readers.Add(fresh);
            Verify();
            readers.Remove(fresh);
            await database.Coordinator.RollbackAsync(fresh);
        }

        // Assert: every operation was checked, also after each kind of failure.
        _output.WriteLine($"Seed {seed}: {verified} checks, {deferred} deferred undos, {partial} failed ways back to a savepoint, {stopped} failed purges, {reopened} reopens");
        verified.ShouldBeGreaterThan(1000);
        deferred.ShouldBeGreaterThan(0);
        partial.ShouldBeGreaterThan(0);
        stopped.ShouldBeGreaterThan(0);
        reopened.ShouldBeGreaterThan(2);
        if (writer is not null) { await End(false); }
        foreach (var reader in readers) { await database.Coordinator.RollbackAsync(reader); }
        readers.Clear();
        database.Coordinator.RunVersionPurgePass(default);
        database.Coordinator.VersionStore.PendingAbortedPurges.ShouldBeEmpty();
        Verify();
        database.Catalog.CachedVersions.Count().ShouldBe(ReadStoredVersions(database.Storage).Count);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Blob.Catalog] - Purge: the catalog forgets each version with its record, without a lookup (#1281, #1529)")]
    public async Task RunVersionPurgePass_IdleNames_ShouldForgetPurgedVersions()
    {
        // Arrange
        await using var database = new CatalogHistoryDatabase();
        var parent = Guid.NewGuid();
        var pinned = await database.Coordinator.BeginAsync(IsolationLevel.Snapshot);
        const int names = 32;
        const int versions = 17;
        for (int version = 1; version <= versions; version++)
        {
            var writer = await database.Coordinator.BeginAsync(IsolationLevel.Snapshot);
            for (int name = 0; name < names; name++)
            {
                var entry = Entry(parent, $"n{name}") with { ETag = (ulong)version };
                await database.Catalog.SaveBlobAsync(entry, writer);
            }
            await database.Coordinator.CommitAsync(writer);
        }
        database.Catalog.CachedVersions.Count().ShouldBe(names * versions);
        database.Coordinator.RunVersionPurgePass(default).ShouldBe(0);
        database.Catalog.CachedVersions.Count().ShouldBe(names * versions);
        await database.Coordinator.RollbackAsync(pinned);

        // Act
        long purged = database.Coordinator.RunVersionPurgePass(default);

        // Assert
        purged.ShouldBe(names * (versions - 1));
        database.Catalog.CachedVersions.Count().ShouldBe(names);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Blob.Catalog] - Open: blobs of one media type share its text (#1529)")]
    public async Task Open_ManyBlobsOfOneMediaType_ShouldKeepOneText()
    {
        // Arrange
        await using var database = new CatalogHistoryDatabase();
        var parent = Guid.NewGuid();
        var writer = await database.Coordinator.BeginAsync(IsolationLevel.Snapshot);
        foreach (string name in new[] { "a", "b", "c" })
        {
            await database.Catalog.SaveBlobAsync(Entry(parent, name) with { ContentType = "text/plain" }, writer);
        }
        await database.Coordinator.CommitAsync(writer);

        // Act
        await database.ReopenAsync();

        // Assert
        var blobs = database.Catalog.GetBlobs(parent, null, (await database.Coordinator.BeginAsync(IsolationLevel.Snapshot)).Snapshot);
        blobs.Select(blob => blob.ContentType).ShouldBe(["text/plain", "text/plain", "text/plain"]);
        blobs[1].ContentType.ShouldBeSameAs(blobs[0].ContentType);
        blobs[2].ContentType.ShouldBeSameAs(blobs[0].ContentType);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Blob.Catalog] - Media type: many different texts stay apart, before and after an open (#1529)")]
    public async Task GetBlobs_ManyMediaTypes_ShouldKeepEachText()
    {
        // Arrange: more texts than the table of shared texts has places.
        await using var database = new CatalogHistoryDatabase();
        var parent = Guid.NewGuid();
        var types = Enumerable.Range(100, 300).Select(number => $"type/{number}").ToArray();
        var writer = await database.Coordinator.BeginAsync(IsolationLevel.Snapshot);
        foreach (string type in types) { await database.Catalog.SaveBlobAsync(Entry(parent, type) with { ContentType = type }, writer); }
        await database.Coordinator.CommitAsync(writer);

        // Act
        var before = await ReadAsync();
        await database.ReopenAsync();
        var after = await ReadAsync();

        // Assert
        before.ShouldBe(types);
        after.ShouldBe(types);

        async Task<string?[]> ReadAsync()
        {
            var reader = await database.Coordinator.BeginAsync(IsolationLevel.Snapshot);
            return [.. database.Catalog.GetBlobs(parent, null, reader.Snapshot).Select(blob => blob.ContentType)];
        }
    }

    [Fact(DisplayName = "Cohesion Test [Database.Blob.Catalog] - Lookup: the catalog answers from memory and reads no page (#1529)")]
    public async Task FindBlobAndGetBlobs_StorageClosed_ShouldAnswerFromMemory()
    {
        // Arrange: an old and a new snapshot of a blob, and one blob that is deleted.
        await using var database = new CatalogHistoryDatabase();
        var parent = Guid.NewGuid();
        var container = new BlobContainerMetadata(parent, "files");
        var (a, b, replacement) = (Entry(parent, "a"), Entry(parent, "b"), Entry(parent, "a") with { ETag = 43, ContentType = null });
        var first = await database.Coordinator.BeginAsync(IsolationLevel.Snapshot);
        await database.Catalog.SaveContainerAsync(container, first);
        await database.Catalog.SaveBlobAsync(a, first);
        await database.Catalog.SaveBlobAsync(b, first);
        await database.Coordinator.CommitAsync(first);
        var before = await database.Coordinator.BeginAsync(IsolationLevel.Snapshot);
        var second = await database.Coordinator.BeginAsync(IsolationLevel.Snapshot);
        await database.Catalog.SaveBlobAsync(replacement, second);
        await database.Catalog.DeleteBlobAsync(parent, "b", second);
        await database.Coordinator.CommitAsync(second);
        var after = await database.Coordinator.BeginAsync(IsolationLevel.Snapshot);
        var (old, current) = (before.Snapshot, after.Snapshot);

        // Act
        await database.DisposeAsync();

        // Assert
        Should.Throw<ObjectDisposedException>(() => ReadStoredVersions(database.Storage));
        database.Catalog.FindContainer("files", current).ShouldBe(container);
        database.Catalog.FindBlob(parent, "a", current).ShouldBe(replacement);
        database.Catalog.FindBlob(parent, "b", current).ShouldBeNull();
        database.Catalog.GetBlobs(parent, null, old).ShouldBe([a, b]);
        database.Catalog.SeesSameBlobs(parent, current, current).ShouldBeTrue();
        database.Catalog.SeesSameBlobs(parent, old, current).ShouldBeFalse();
    }

    // The stored versions of all blobs, in the order of their places.
    private static List<((PageId Page, int Slot) Place, BlobCatalogEntry Entry, TransactionSequence Writer, TransactionSequence Deleter)>
        ReadStoredVersions(BlobStorage storage)
    {
        var stored = new List<((PageId, int), BlobCatalogEntry, TransactionSequence, TransactionSequence)>();
        using var iterator = storage.GetUnitIterator(0);
        while (iterator.MoveNext())
        {
            var unit = iterator.Current;
            var (writer, deleter) = RecordVersionStamp.ReadStamps(unit.Data.Span);
            stored.Add(((unit.PageId, unit.SlotIndex), BlobCatalogCodec.Decode(unit.Data.Span).Blob!.Value, writer, deleter));
        }
        return stored;
    }
}
