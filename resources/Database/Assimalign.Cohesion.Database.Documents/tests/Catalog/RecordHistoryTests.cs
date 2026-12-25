using System;
using System.Collections.Generic;
using System.Linq;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Documents.Internal;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Documents.Catalog.Tests;

public sealed class RecordHistoryTests
{
    [Theory(DisplayName = "Cohesion Test [Database.Documents.Catalog] - History: random changes match a plain list in both directions (#1529)")]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void AddAndRemove_RandomChanges_ShouldMatchPlainList(int seed)
    {
        // Arrange
        var random = new Random(seed);
        var history = new RecordHistory<int>("a");
        var model = new List<RecordVersion<int>>();
        ulong writer = 1, location = 0;

        for (int step = 0; step < 5000; step++)
        {
            // Act
            switch (random.Next(5))
            {
                case 0:
                case 1:
                    if (random.Next(2) == 0) { writer++; }
                    bool keepOwn = random.Next(2) == 0;
                    var added = Version(writer, ++location);
                    history.Add(added, keepOwn);
                    while (!keepOwn && model.Count != 0 && model[^1].Writer == added.Writer) { model.RemoveAt(model.Count - 1); }
                    model.Add(added);
                    break;
                case 2:
                    // An undo takes back a version of the last writer.
                    if (model.Count == 0) { break; }
                    var last = model.Where(version => version.Writer == model[^1].Writer).ToList();
                    var undone = last[random.Next(last.Count)];
                    history.Remove(undone.Location, undone.Writer, undo: true);
                    model.Remove(undone);
                    break;
                case 3:
                    // The purge mostly takes the oldest version, and after a failed step a later one.
                    if (model.Count == 0) { break; }
                    var purged = model[random.Next(3) == 0 ? random.Next(model.Count) : 0];
                    history.Remove(purged.Location, purged.Writer, undo: false);
                    model.Remove(purged);
                    break;
                case 4:
                    // A version that is not in the history: its place is new, or another writer has it.
                    bool taken = model.Count != 0 && random.Next(2) == 0;
                    ulong place = taken ? model[random.Next(model.Count)].Location : ++location;
                    history.Remove(place, new TransactionSequence(taken || random.Next(2) == 0 ? ulong.MaxValue : writer), random.Next(2) == 0);
                    break;
            }

            // Assert
            Backwards(history.Newest).ShouldBe(model.AsEnumerable().Reverse(), $"seed={seed}, step={step}");
            Forwards(history.Oldest).ShouldBe(model, $"seed={seed}, step={step}");
        }
    }

    [Fact(DisplayName = "Cohesion Test [Database.Documents.Catalog] - History: the newest version whose writer the snapshot sees decides (#1529)")]
    public void Find_WritersOutOfOrder_ShouldTakeTheNewestVisibleVersion()
    {
        // Arrange: writer 5 began last but wrote first, and each writer replaced the version before its own.
        var history = new RecordHistory<int>("a");
        RecordVersion<int>[] versions = [Version(5, 1), Version(3, 2), Version(4, 3)];
        foreach (var version in versions) { history.Add(version, keepOwn: false); }
        (versions[0].Deleter, versions[1].Deleter) = (versions[1].Writer, versions[2].Writer);

        // Act
        var before = history.Find(Snapshot(active: [3, 4, 5]));
        var first = history.Find(Snapshot(active: [3, 4]));
        var second = history.Find(Snapshot(active: [4]));
        var third = history.Find(Snapshot(active: []));

        // Assert
        before.ShouldBeNull();
        first.ShouldBeSameAs(versions[0]);
        second.ShouldBeSameAs(versions[1]);
        third.ShouldBeSameAs(versions[2]);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Documents.Catalog] - History: a deleted name is absent for the snapshots that see the deletion (#1529)")]
    public void Find_DeletedAndWrittenAgain_ShouldFollowEachSnapshot()
    {
        // Arrange
        var history = new RecordHistory<int>("a");
        var first = Version(1, 1);
        var again = Version(3, 2);
        history.Add(first, keepOwn: false);
        first.Deleter = new TransactionSequence(2);
        history.Add(again, keepOwn: false);

        // Act
        var beforeDeletion = history.Find(Snapshot(active: [2, 3]));
        var afterDeletion = history.Find(Snapshot(active: [3]));
        var current = history.Find(Snapshot(active: []));
        var ofDeleter = history.Find(Snapshot(active: [2, 3], owner: 2));

        // Assert
        beforeDeletion.ShouldBeSameAs(first);
        afterDeletion.ShouldBeNull();
        current.ShouldBeSameAs(again);
        ofDeleter.ShouldBeNull();
    }

    [Fact(DisplayName = "Cohesion Test [Database.Documents.Catalog] - History: an undo takes back the deletion of its own version and of the one below (#1529)")]
    public void Restore_OwnVersionAndTheOneBelow_ShouldTakeTheirDeletionBack()
    {
        // Arrange: writer 3 has replaced the version of writer 2, and then its own one.
        var history = new RecordHistory<int>("a");
        RecordVersion<int>[] versions = [Version(1, 1), Version(2, 2), Version(3, 3), Version(3, 4)];
        foreach (var version in versions) { history.Add(version, keepOwn: true); }
        foreach (int index in Enumerable.Range(0, 3)) { versions[index].Deleter = versions[index + 1].Writer; }
        var writer = new TransactionSequence(3);

        // Act: the oldest version is not one that writer 3 can have deleted, and nothing lies in the last place.
        foreach (var version in versions) { history.Restore(version.Location, version.Writer, writer); }
        history.Restore(9, writer, writer);

        // Assert
        versions.Select(version => version.Deleter.Value).ShouldBe([2UL, 0UL, 0UL, 0UL]);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Documents.Catalog] - History: a lookup on a version that is removed goes on with the older ones (#1529)")]
    public void Remove_VersionUnderLookup_ShouldKeepItsWayBack()
    {
        // Arrange
        var history = new RecordHistory<int>("a");
        RecordVersion<int>[] versions = [.. Enumerable.Range(1, 4).Select(i => Version((ulong)i, (ulong)i))];
        foreach (var version in versions) { history.Add(version, keepOwn: false); }

        // Act: the lookup stands on the third version when that and the first one go.
        history.Remove(versions[2].Location, versions[2].Writer, undo: false);
        history.Remove(versions[0].Location, versions[0].Writer, undo: false);

        // Assert
        Backwards(versions[2]).ShouldBe([versions[2], versions[1]]);
        Backwards(history.Newest).ShouldBe([versions[3], versions[1]]);
    }

    private static RecordVersion<int> Version(ulong writer, ulong location) => new(location, new TransactionSequence(writer), (int)location);

    private static TransactionSnapshot Snapshot(ulong[] active, ulong owner = 0)
        => new(new TransactionSequence(owner), TransactionSequence.None, new TransactionSequence(100), active.Select(sequence => new TransactionSequence(sequence)));

    private static IEnumerable<RecordVersion<int>> Backwards(RecordVersion<int>? version)
    {
        for (; version is not null; version = version.Previous) { yield return version; }
    }

    private static IEnumerable<RecordVersion<int>> Forwards(RecordVersion<int>? version)
    {
        for (; version is not null; version = version.Next) { yield return version; }
    }
}
