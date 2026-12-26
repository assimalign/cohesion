using System;
using System.Collections.Generic;
using System.Linq;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Indexing.Internal;

namespace Assimalign.Cohesion.Database.Indexing.Tests;

public sealed class PostingReferenceSetTests
{
    [Theory(DisplayName = "Cohesion Test [Database.Indexing] - Posting reference set: Should know exactly the references that were added")]
    [InlineData(1, 40_000, 70, 3)]
    [InlineData(2, 40_000, 400, 40)]
    [InlineData(3, 700, 1, 1)]
    [InlineData(4, 1, 64, 2)]
    public void Contains_RandomReferences_ShouldAgreeWithAHashSet(int seed, int pages, int slots, int gap)
    {
        // Arrange: a reference packs a page and a slot, as in the models. The ends of a group are frequent.
        var random = new Random(seed);
        var references = new SortedSet<ulong>();
        ulong page = 0;
        for (int i = 0; i < pages; i++)
        {
            page += (ulong)random.Next(1, gap + 1);
            for (int j = random.Next(1, 6); j > 0; j--) { references.Add((page << 16) + (ulong)random.Next(slots)); }
            if (random.Next(4) == 0) { references.Add((page << 16) + 63); }
            if (random.Next(4) == 0) { references.Add((page << 16) + 64); }
        }
        if (seed == 2)
        {
            references.Add(0);
            references.Add(ulong.MaxValue);
        }
        long granted = 0;
        var set = new PostingReferenceSet(bytes =>
        {
            granted += bytes;
            return true;
        });

        // Act
        foreach (ulong reference in references) { set.Add(reference); }

        // Assert
        int groups = references.Select(reference => reference >> 6).Distinct().Count();
        granted.ShouldBe((groups + PostingReferenceSet.SegmentGroups - 1) / PostingReferenceSet.SegmentGroups * 4_128L);
        foreach (ulong reference in references)
        {
            set.Contains(reference).ShouldBeTrue();
            foreach (ulong other in new[] { unchecked(reference - 1), unchecked(reference + 1), reference ^ 64, unchecked(reference + 65_536) })
            {
                set.Contains(other).ShouldBe(references.Contains(other), $"{other} beside {reference}");
            }
        }
    }

    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - Posting reference set: Should not know the references after a refusal and never ask again")]
    public void Contains_MemoryRefused_ShouldKnowTheReferencesBefore()
    {
        // Arrange: each reference has a group of its own. Two segments hold 512 of them.
        int asked = 0;
        var set = new PostingReferenceSet(_ => asked++ < 2);

        // Act
        for (ulong i = 1; i <= 2_000; i++) { set.Add(i * 100); }

        // Assert
        asked.ShouldBe(3);
        for (ulong i = 1; i <= 2_000; i++)
        {
            set.Contains(i * 100).ShouldBe(i <= 512, i.ToString());
            set.Contains(i * 100 - 1).ShouldBeFalse(i.ToString());
        }
        set.Contains(200_001).ShouldBeFalse();
    }

    [Theory(DisplayName = "Cohesion Test [Database.Indexing] - Posting reference set: Should need no memory for references without a gap")]
    [InlineData(0UL)]
    [InlineData(5_000UL)]
    [InlineData(ulong.MaxValue - 299)]
    public void Contains_ReferencesWithoutAGap_ShouldNeedNoMemory(ulong first)
    {
        // Arrange
        var set = new PostingReferenceSet(null);
        set.Contains(first).ShouldBeFalse();

        // Act
        for (ulong i = 0; i < 300; i++) { set.Add(first + i); }

        // Assert
        for (ulong i = 0; i < 300; i++) { set.Contains(first + i).ShouldBeTrue(); }
        if (first > 0) { set.Contains(first - 1).ShouldBeFalse(); }
        if (first < ulong.MaxValue - 299) { set.Contains(first + 300).ShouldBeFalse(); }
    }

    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - Posting reference set: Should not know references with a gap without memory")]
    public void Contains_WithoutMemory_ShouldKnowNoReference()
    {
        // Arrange
        var set = new PostingReferenceSet(null);

        // Act
        set.Add(10);
        set.Add(12);

        // Assert
        for (ulong reference = 9; reference <= 13; reference++) { set.Contains(reference).ShouldBeFalse(); }
    }
}
