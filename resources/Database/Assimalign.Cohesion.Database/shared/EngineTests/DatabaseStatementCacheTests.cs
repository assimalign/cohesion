using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

// Deviates from RootNamespace because each model compiles its own copy of the cache.
namespace Assimalign.Cohesion.Database.Tests;

/// <summary>
/// The bounded store of the statements that an open database keeps.
/// </summary>
public sealed class DatabaseStatementCacheTests
{
    private const int bucketEntries = DatabaseStatementCache<Entry>.EntryLimit / 8;

    [Fact(DisplayName = "Cohesion Test [Database] - Statement cache: Should hold both limits and fill them")]
    public void Add_DistinctTexts_ShouldHoldBothLimits()
    {
        // Arrange
        var many = new DatabaseStatementCache<Entry>();
        var heavy = new DatabaseStatementCache<Entry>();
        const int third = DatabaseStatementCache<Entry>.BucketWeightLimit / 3;

        // Act
        for (int i = 0; i < 2048; i++)
        {
            many.Add(new Entry("many " + i));
            heavy.Add(new Entry("heavy " + i, third));
            many.Count.ShouldBeLessThanOrEqualTo(DatabaseStatementCache<Entry>.EntryLimit);
            heavy.Weight.ShouldBeLessThanOrEqualTo(DatabaseStatementCache<Entry>.WeightLimit);
        }

        // Assert
        many.Count.ShouldBe(DatabaseStatementCache<Entry>.EntryLimit);
        heavy.Count.ShouldBe(24);
        heavy.Weight.ShouldBe(24 * third);
    }

    [Fact(DisplayName = "Cohesion Test [Database] - Statement cache: Should let the oldest unused entry leave first")]
    public void Add_FullBucket_ShouldDropTheOldestUse()
    {
        // Arrange
        var cache = new DatabaseStatementCache<Entry>();
        var entries = SameBucket(bucketEntries + 3);
        foreach (var entry in entries.Take(bucketEntries)) { cache.Add(entry); }

        // Act
        cache.Find(entries[0].Text).ShouldBeSameAs(entries[0]);
        cache.Add(entries[bucketEntries]);
        cache.Use(entries[2]);
        cache.Add(entries[bucketEntries + 1]);
        cache.Add(entries[bucketEntries + 2]);

        // Assert
        cache.Find(entries[1].Text).ShouldBeNull();
        cache.Find(entries[3].Text).ShouldBeNull();
        cache.Find(entries[4].Text).ShouldBeNull();
        cache.Find(entries[0].Text).ShouldBeSameAs(entries[0]);
        cache.Find(entries[2].Text).ShouldBeSameAs(entries[2]);
        cache.Read(entries[0].Text).Length.ShouldBe(bucketEntries);
        cache.Read(entries[0].Text)[0].ShouldBeSameAs(entries[bucketEntries + 2]);
    }

    [Fact(DisplayName = "Cohesion Test [Database] - Statement cache: Should keep a repeated text beside many that run once")]
    public void Add_TextsThatRunOnce_ShouldKeepTheRepeatedOne()
    {
        // Arrange
        var cache = new DatabaseStatementCache<Entry>();
        var repeated = new Entry("repeated");
        cache.Add(repeated);

        // Act
        for (int i = 0; i < 4096; i++)
        {
            cache.Add(new Entry("once " + i));
            cache.Find("repeated").ShouldBeSameAs(repeated);
        }

        // Assert
        cache.Find("once 0").ShouldBeNull();
        cache.Find("once 4095").ShouldNotBeNull();
    }

    [Fact(DisplayName = "Cohesion Test [Database] - Statement cache: Should make room for a heavy entry and refuse one above the limit")]
    public void Add_HeavyEntry_ShouldDropWhatIsNeeded()
    {
        // Arrange
        const int half = DatabaseStatementCache<Entry>.BucketWeightLimit / 2;
        var cache = new DatabaseStatementCache<Entry>();
        var texts = SameBucket(5).Select(entry => entry.Text).ToArray();
        cache.Add(new Entry(texts[0], half));
        cache.Add(new Entry(texts[1], 1));
        cache.Add(new Entry(texts[2], half - 1));

        // Act
        cache.Add(new Entry(texts[3], DatabaseStatementCache<Entry>.BucketWeightLimit + 1));
        int before = cache.Count;
        cache.Add(new Entry(texts[4], half));

        // Assert
        before.ShouldBe(3);
        cache.Find(texts[0]).ShouldBeNull();
        cache.Find(texts[3]).ShouldBeNull();
        cache.Count.ShouldBe(3);
        cache.Weight.ShouldBe(2 * half);
    }

    [Fact(DisplayName = "Cohesion Test [Database] - Statement cache: Should replace the entry of the same key only")]
    public void Add_SameKey_ShouldReplaceTheEntry()
    {
        // Arrange
        var cache = new DatabaseStatementCache<Entry>();
        cache.Add(new Entry("text", Version: 1));
        cache.Add(new Entry("text", Version: 2));
        var replacement = new Entry("text", 7, Version: 1);

        // Act
        cache.Add(replacement);

        // Assert
        cache.Count.ShouldBe(2);
        cache.Weight.ShouldBe(8);
        cache.Read("text")[0].ShouldBeSameAs(replacement);
        cache.Read("text")[1].Version.ShouldBe(2);
    }

    [Fact(DisplayName = "Cohesion Test [Database] - Statement cache: Should tell texts apart that differ in case only")]
    public void Find_TextInAnotherCase_ShouldMatchNothing()
    {
        // Arrange
        const string text = "select value";
        var cache = new DatabaseStatementCache<Entry>();
        cache.Add(new Entry(text));
        var others = new List<string>();
        for (int mask = 1; mask < 1 << text.Length; mask++)
        {
            string other = string.Concat(text.Select((letter, i) => (mask & 1 << i) == 0 ? letter : char.ToUpperInvariant(letter)));
            if (other != text && !cache.Read(other).IsEmpty) { others.Add(other); }
        }

        // Act
        var found = others.Where(other => cache.Find(other) is not null);

        // Assert
        others.ShouldNotBeEmpty();
        found.ShouldBeEmpty();
        cache.Find(text).ShouldNotBeNull();
    }

    [Fact(DisplayName = "Cohesion Test [Database] - Statement cache: Should copy the entries that the model accepts")]
    public void Select_SomeAccepted_ShouldKeepTheirPlaceAndUse()
    {
        // Arrange
        var cache = new DatabaseStatementCache<Entry>();
        var entries = SameBucket(bucketEntries + 1);
        foreach (var entry in entries.Take(bucketEntries)) { cache.Add(entry); }
        cache.Use(entries[0]);

        // Act
        var copy = cache.Select(entry => ReferenceEquals(entry, entries[1]) ? null : entry with { Version = 9 });
        copy.Add(new Entry(entries[1].Text));
        copy.Add(entries[bucketEntries]);

        // Assert
        cache.Read(entries[0].Text).Length.ShouldBe(bucketEntries);
        copy.Read(entries[0].Text).Length.ShouldBe(bucketEntries);
        copy.Find(entries[0].Text)!.Version.ShouldBe(9);
        copy.Find(entries[1].Text)!.Version.ShouldBe(0);
        copy.Find(entries[2].Text).ShouldBeNull();
        cache.Select(_ => null).Count.ShouldBe(0);
    }

    [Fact(DisplayName = "Cohesion Test [Database] - Statement cache: Should serve readers while other threads add entries")]
    public void Add_Concurrently_ShouldStayWhole()
    {
        // Arrange
        var cache = new DatabaseStatementCache<Entry>();
        string[] texts = Enumerable.Range(0, 400).Select(i => "text " + i).ToArray();

        // Act
        Parallel.For(0, 40_000, new ParallelOptions { MaxDegreeOfParallelism = 4 }, i =>
        {
            string text = texts[i * 7 % texts.Length];
            var entry = cache.Find(text);
            if (entry is null) { cache.Add(new Entry(text)); }
            else { entry.Text.ShouldBe(text); }
        });

        // Assert
        cache.Count.ShouldBeInRange(1, DatabaseStatementCache<Entry>.EntryLimit);
        foreach (string text in texts) { cache.Read(text).ToArray().Count(entry => entry.Text == text).ShouldBeLessThanOrEqualTo(1); }
    }

    // The hash of a text differs between processes, so the texts of one bucket are found by trial.
    private static List<Entry> SameBucket(int count)
    {
        var probe = new DatabaseStatementCache<Entry>();
        var entries = new List<Entry> { new("text") };
        probe.Add(entries[0]);
        for (int i = 0; entries.Count < count; i++)
        {
            if (!probe.Read("text " + i).IsEmpty) { entries.Add(new Entry("text " + i)); }
        }
        return entries;
    }

    private sealed record Entry(string Text, int Weight = 1, int Version = 0) : DatabaseStatementEntry(Text, Weight)
    {
        internal override bool IsFor(DatabaseStatementEntry other) => base.IsFor(other) && ((Entry)other).Version == Version;
    }
}
