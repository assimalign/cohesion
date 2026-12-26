using System;
using System.Collections.Generic;
using System.Linq;
using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Transactions.Internal;

namespace Assimalign.Cohesion.Database.Transactions.Tests;

/// <summary>
/// Tests the list of active writers every snapshot copies: its order, the copy captures share
/// while nothing changes, and the state published for captures without the lock.
/// </summary>
public class ActiveSequencesTests
{
    [Theory(DisplayName = "Cohesion Test [Database.Transactions] - Active sequences: random adds and removes keep the ascending list of a sorted set")]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void Capture_RandomAddsAndRemoves_ShouldMatchSortedSet(int seed)
    {
        // Arrange: mostly ascending adds, as a begin makes them, and some that arrive out of order.
        var random = new Random(seed);
        var active = new ActiveSequences();
        var expected = new SortedSet<ulong>();
        ulong next = 0;

        for (int step = 0; step < 20_000; step++)
        {
            // Act
            if (expected.Count == 0 || random.Next(100) < 51)
            {
                next += (ulong)random.Next(1, 4);
                ulong sequence = random.Next(10) == 0 && next > 40 ? next - (ulong)random.Next(40) : next;
                if (expected.Add(sequence)) { active.Add(sequence); }
            }
            else
            {
                ulong sequence = random.Next(20) == 0 ? next + 1 : expected.ElementAt(random.Next(Math.Min(expected.Count, 8)));
                expected.Remove(sequence);
                active.Remove(sequence);
            }

            // Assert
            active.Count.ShouldBe(expected.Count);
            if (step % 7 == 0) { active.Capture().ShouldBe(expected); }
        }

        active.Capture().ShouldBe(expected);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Transactions] - Active sequences: captures share one copy until the list changes, and a change never writes to it")]
    public void Capture_WithoutAndWithChange_ShouldShareThenReplaceTheCopy()
    {
        // Arrange
        var active = new ActiveSequences();
        active.Add(3);
        active.Add(8);

        // Act
        ulong[] first = active.Capture();
        ulong[] second = active.Capture();
        active.Add(9);
        ulong[] added = active.Capture();
        active.Remove(3);
        ulong[] removed = active.Capture();

        // Assert
        second.ShouldBeSameAs(first);
        first.ShouldBe([3UL, 8UL]);
        added.ShouldBe([3UL, 8UL, 9UL]);
        removed.ShouldBe([8UL, 9UL]);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Transactions] - Active sequences: an add and a remove each withdraw the published state")]
    public void Published_AfterChange_ShouldBeWithdrawn()
    {
        // Arrange
        var active = new ActiveSequences();
        active.Published.ShouldBeNull();

        // Act and assert
        var empty = active.Publish(5);
        empty.Sequences.ShouldBeEmpty();
        empty.Next.ShouldBe(5UL);
        active.Published.ShouldBeSameAs(empty);
        active.Add(5);
        active.Published.ShouldBeNull();
        var one = active.Publish(6);
        one.Sequences.ShouldBe([5UL]);
        active.Remove(5);
        active.Published.ShouldBeNull();
        empty.Sequences.ShouldBeEmpty();
        one.Sequences.ShouldBe([5UL]);
    }
}
