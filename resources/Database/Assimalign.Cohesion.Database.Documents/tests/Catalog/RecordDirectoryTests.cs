using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Documents.Internal;
using Assimalign.Cohesion.Database.Storage.Tests.TestObjects;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Documents.Catalog.Tests;

public sealed class RecordDirectoryTests
{
    private static readonly Guid _parent = Guid.NewGuid();

    [Theory(DisplayName = "Cohesion Test [Database.Documents.Catalog] - Directory: names that come and go match a sorted model (#1529)")]
    [InlineData(1, 6)]
    [InlineData(2, 300)]
    [InlineData(3, 4000)]
    public void PublishAndRemove_RandomNames_ShouldMatchSortedModel(int seed, int most)
    {
        // Arrange: in each round the names grow to the greatest number and then go again.
        var random = new Random(seed);
        var directory = new RecordDirectory<int>();
        var model = new SortedDictionary<string, RecordVersion<int>>(StringComparer.Ordinal);
        ulong writer = 0;
        for (int round = 0; round < 3; round++)
        {
            for (int step = 0; step < most * 4; step++)
            {
                // Act
                bool grow = random.Next(4) != 0 == step < most * 2;
                string name = random.Next(3) == 0 ? $"{step:D6}" : RandomName(random);
                if (grow && !model.ContainsKey(name))
                {
                    model.Add(name, Publish(directory, _parent, name, ++writer));
                }
                else if (!grow && model.Count != 0)
                {
                    var (gone, version) = model.ElementAt(random.Next(model.Count));
                    directory.Remove(_parent, gone, version.Location, version.Writer, undo: random.Next(2) == 0);
                    model.Remove(gone);
                    directory.FindHistory(_parent, gone).ShouldBeNull();
                }
                if (step % Math.Max(1, most / 20) != 0) { continue; }

                // Assert
                directory.GetNameCount(_parent).ShouldBe(model.Count);
                directory.EnumerateHistories(_parent).Select(history => history.Name).ShouldBe(model.Keys, $"seed={seed}, round={round}, step={step}");
                var range = new RecordNameRange(RandomLimit(random, model.Keys), random.Next(2) == 0, RandomLimit(random, model.Keys), random.Next(2) == 0);
                string place = $"seed={seed}, round={round}, step={step}, range={range}";
                string[] expected = [.. model.Keys.Where(key => IsInRange(key, range))];
                directory.EnumerateHistories(_parent, range).Select(history => history.Name).ShouldBe(expected, place);
                directory.EnumerateHistories(_parent, range, descending: true).Select(history => history.Name).ShouldBe(expected.Reverse(), place);
                var (count, isExact) = directory.GetNameCount(_parent, range);
                if (isExact) { count.ShouldBe(expected.Length, place); }
                else { count.ShouldBeInRange(expected.Length / 4, expected.Length * 4, place); }
            }
            foreach (var (name, version) in model) { directory.FindHistory(_parent, name)!.Newest.ShouldBeSameAs(version); }
            foreach (var (name, version) in model) { directory.Remove(_parent, name, version.Location, version.Writer, undo: false); }
            model.Clear();
            directory.GetNameCount(_parent).ShouldBe(0);
            directory.GetNameCount(_parent, new RecordNameRange(null, false, null, false)).ShouldBe((0, true));
            directory.EnumerateHistories(_parent).ShouldBeEmpty();
            directory.EnumerateHistories(_parent, descending: true).ShouldBeEmpty();
        }
    }

    [Fact(DisplayName = "Cohesion Test [Database.Documents.Catalog] - Directory: a whole range of names can go and come back between the others (#1529)")]
    public void RemoveAndPublish_WholeRangeOfNames_ShouldKeepTheOrder()
    {
        // Arrange: the range fills several blocks, and so do the names on each side of it.
        var directory = new RecordDirectory<int>();
        string[] names = [.. Enumerable.Range(0, 3000).Select(i => $"{i:D6}")];
        foreach (string name in names) { Publish(directory, _parent, name, 1); }

        // Act
        foreach (string name in names[1000..2000]) { directory.Remove(_parent, name, location: 1, new TransactionSequence(1), undo: false); }
        string[] others = [.. directory.EnumerateHistories(_parent).Select(history => history.Name)];
        foreach (string name in names[1000..2000].Reverse()) { Publish(directory, _parent, name, 2); }

        // Assert
        others.ShouldBe([.. names[..1000], .. names[2000..]]);
        directory.EnumerateHistories(_parent).Select(history => history.Name).ShouldBe(names);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Documents.Catalog] - Directory: each parent has its own names (#1529)")]
    public void EnumerateHistories_TwoParents_ShouldKeepTheirNamesApart()
    {
        // Arrange
        var directory = new RecordDirectory<int>();
        var other = Guid.NewGuid();
        var first = Publish(directory, _parent, "a", 1);
        var second = Publish(directory, other, "a", 2);
        var third = Publish(directory, other, "b", 3);

        // Act
        directory.Remove(_parent, "b", third.Location, third.Writer, undo: false);
        directory.Remove(_parent, "a", first.Location, first.Writer, undo: false);

        // Assert
        directory.FindHistory(_parent, "a").ShouldBeNull();
        directory.EnumerateHistories(_parent).ShouldBeEmpty();
        directory.EnumerateHistories(other).Select(history => history.Name).ShouldBe(["a", "b"]);
        directory.EnumerateVersions().ShouldBe([(second.Location, second.Writer, TransactionSequence.None), (third.Location, third.Writer, TransactionSequence.None)]);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Documents.Catalog] - Directory: a lookup and a listing show what the snapshot sees (#1529)")]
    public void FindAndEnumerate_NamesOfSeveralWriters_ShouldFollowTheSnapshot()
    {
        // Arrange: the second transaction has added "b" and deleted "a", and the third has replaced "c".
        var directory = new RecordDirectory<int>();
        var a = Publish(directory, _parent, "a", 1);
        var c = Publish(directory, _parent, "c", 1);
        var b = Publish(directory, _parent, "b", 2);
        a.Deleter = b.Writer;
        var later = Publish(directory, _parent, "c", 3);
        c.Deleter = later.Writer;
        TransactionSnapshot[] snapshots = [.. new ulong[] { 1, 2, 3, 4 }.Select(maximum => new TransactionSnapshot(
            TransactionSequence.None, TransactionSequence.None, new TransactionSequence(maximum), []))];

        // Act
        var listed = snapshots.Select(snapshot => directory.Enumerate(_parent, snapshot).Select(found => (found.Name, found.Version)).ToList()).ToList();
        var listedFrom = directory.Enumerate(_parent, snapshots[1], new RecordNameRange("b", true, null, false)).Select(found => found.Name);
        var listedLastFirst = directory.Enumerate(_parent, snapshots[2], descending: true).Select(found => found.Name).ToList();
        directory.Restore(_parent, "a", a.Location, a.Writer, b.Writer);
        directory.Restore(_parent, "missing", a.Location, a.Writer, b.Writer);
        directory.Restore(Guid.NewGuid(), "a", a.Location, a.Writer, b.Writer);

        // Assert
        listed.ShouldBe([[], [("a", a), ("c", c)], [("b", b), ("c", c)], [("b", b), ("c", later)]]);
        listedFrom.ShouldBe(["c"]);
        listedLastFirst.ShouldBe(["c", "b"]);
        directory.Find(_parent, "c", snapshots[2]).ShouldBeSameAs(c);
        directory.Find(_parent, "c", snapshots[3]).ShouldBeSameAs(later);
        directory.Find(_parent, "missing", snapshots[3]).ShouldBeNull();
        directory.Find(Guid.NewGuid(), "c", snapshots[3]).ShouldBeNull();
        directory.Find(_parent, "a", snapshots[3]).ShouldBeSameAs(a);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Documents.Catalog] - Directory: a listing ends when it is canceled (#1529)")]
    public void Enumerate_CanceledBetweenTwoNames_ShouldThrow()
    {
        // Arrange
        var directory = new RecordDirectory<int>();
        foreach (string name in new[] { "a", "b" }) { Publish(directory, _parent, name, 1); }
        using var cancellation = new CancellationTokenSource();
        var snapshot = new TransactionSnapshot(TransactionSequence.None, TransactionSequence.None, new TransactionSequence(2), []);
        using var listing = directory.Enumerate(_parent, snapshot, cancellationToken: cancellation.Token).GetEnumerator();
        listing.MoveNext().ShouldBeTrue();

        // Act
        cancellation.Cancel();

        // Assert
        Should.Throw<OperationCanceledException>(() => listing.MoveNext());
    }

    [Theory(DisplayName = "Cohesion Test [Database.Documents.Catalog] - Directory: a listing shows each name that stays once and in order while others change (#1529)")]
    [InlineData(1)]
    [InlineData(255)]
    [InlineData(256)]
    [InlineData(257)]
    [InlineData(2000)]
    public void EnumerateHistories_NamesChangeMeanwhile_ShouldShowTheRemainingNamesOnce(int count)
    {
        // Arrange
        var random = new Random(count);
        var directory = new RecordDirectory<int>();
        string[] staying = [.. Enumerable.Range(0, count).Select(i => $"{i:D6}")];
        foreach (string name in staying) { Publish(directory, _parent, name, 1); }
        var passing = new Dictionary<string, RecordVersion<int>>();
        ulong writer = 1;

        // Act
        var listed = new List<string>();
        foreach (var history in directory.EnumerateHistories(_parent))
        {
            listed.Add(history.Name);
            for (int change = 0; change < 4; change++)
            {
                string name = $"{random.Next(count):D6}-{random.Next(4)}";
                if (passing.Remove(name, out var version)) { directory.Remove(_parent, name, version.Location, version.Writer, undo: false); }
                else { passing[name] = Publish(directory, _parent, name, ++writer); }
            }
        }

        // Assert
        listed.ShouldBe(listed.Distinct().Order(StringComparer.Ordinal));
        listed.Where(name => name.Length == 6).ShouldBe(staying);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Documents.Catalog] - Directory: lookups and listings on other threads always see the names that stay (#1529)")]
    public async Task FindAndEnumerate_ConcurrentChanges_ShouldSeeRemainingNames()
    {
        // Arrange: the snapshot sees the names that stay, and the others were written after it.
        var directory = new RecordDirectory<int>();
        string[] staying = [.. Enumerable.Range(0, 600).Select(i => $"{i:D6}")];
        foreach (string name in staying) { Publish(directory, _parent, name, 1); }
        var snapshot = new TransactionSnapshot(TransactionSequence.None, TransactionSequence.None, new TransactionSequence(2), []);
        using var stop = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        int listings = 0, changes = 0;

        // Act
        var readers = Enumerable.Range(0, 2).Select(_ => DedicatedTestTask.Run(() =>
        {
            while (!stop.IsCancellationRequested)
            {
                foreach (string name in staying) { directory.Find(_parent, name, snapshot)!.Writer.Value.ShouldBe(1UL); }
                directory.Enumerate(_parent, snapshot).Select(found => found.Name).ShouldBe(staying);
                var listed = directory.EnumerateHistories(_parent).Select(history => history.Name).ToList();
                listed.Where(name => name.Length == 6).ShouldBe(staying);
                listed.ShouldBe(listed.Order(StringComparer.Ordinal));
                if (Interlocked.Increment(ref listings) >= 200 && Volatile.Read(ref changes) >= 20000) { stop.Cancel(); }
            }
        })).ToList();
        var writer = DedicatedTestTask.Run(() =>
        {
            var random = new Random(1529);
            var passing = new Dictionary<string, RecordVersion<int>>();
            for (ulong sequence = 2; !stop.IsCancellationRequested; sequence++)
            {
                string name = $"{random.Next(600):D6}-{random.Next(8)}";
                if (passing.Remove(name, out var version)) { directory.Remove(_parent, name, version.Location, version.Writer, undo: false); }
                else { passing[name] = Publish(directory, _parent, name, sequence); }
                Interlocked.Increment(ref changes);
            }
        });
        await Task.WhenAll([.. readers, writer]);

        // Assert
        listings.ShouldBeGreaterThanOrEqualTo(200);
        changes.ShouldBeGreaterThanOrEqualTo(20000);
    }

    private static RecordVersion<int> Publish(RecordDirectory<int> directory, Guid parent, string name, ulong writer)
    {
        var version = new RecordVersion<int>(location: writer, new TransactionSequence(writer), record: 0);
        directory.Publish(parent, name, version, keepOwn: false);
        return version;
    }

    // A limit is absent, the text of a name, or a text that need not be a name.
    private static string? RandomLimit(Random random, ICollection<string> names) => random.Next(4) switch
    {
        0 => null,
        1 => RandomName(random),
        _ => names.Count == 0 ? null : names.ElementAt(random.Next(names.Count)),
    };

    private static bool IsInRange(string name, RecordNameRange range)
    {
        int lower = range.Lower is null ? 1 : string.CompareOrdinal(name, range.Lower);
        int upper = range.Upper is null ? -1 : string.CompareOrdinal(name, range.Upper);
        return (lower > 0 || lower == 0 && range.IncludesLower) && (upper < 0 || upper == 0 && range.IncludesUpper);
    }

    // Names that are prefixes of each other, and characters whose ordinal order is not that of a language.
    private static string RandomName(Random random)
    {
        string[] parts = ["a", "B", "\u00E9", "\uE000", "\U0001F600", "0", "-"];
        return string.Concat(Enumerable.Range(0, 1 + random.Next(7)).Select(_ => parts[random.Next(parts.Length)]));
    }
}
