using System;
using System.Collections.Generic;
using System.Linq;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Transactions.Internal;

namespace Assimalign.Cohesion.Database.Transactions.Tests;

public sealed class PrunableVersionsTests
{
    [Fact(DisplayName = "Cohesion Test [Database.Transactions] - A round visits each eligible original version once")]
    public void Take_MixedRounds_ShouldVisitOnlyEligibleOriginalVersionsOnce()
    {
        // Arrange
        var versions = new PrunableVersions();
        var waiting = new List<PrunableVersion>();
        var random = new Random(1543);
        var batch = new PrunableVersion[64];
        ulong location = 0;
        for (int round = 0; round < 60; round++)
        {
            ulong bound = (ulong)random.Next(1, 100);
            for (int i = 0; i < 1200; i++)
            {
                var version = new PrunableVersion((ulong)random.Next(1, 100), 0, ++location);
                waiting.Add(version);
                versions.Add(version);
            }
            var expected = waiting.Where(v => v.Deleter < bound).ToArray();
            waiting.RemoveAll(v => v.Deleter < bound);
            var actual = new List<PrunableVersion>();

            // Act
            versions.StartRound();
            while (versions.HasWork)
            {
                int count = versions.Take(bound, batch.AsSpan(0, random.Next(1, 65)));
                actual.AddRange(batch.Take(count));
                if (count > 0)
                {
                    var late = new PrunableVersion(0, 0, ++location);
                    versions.Add(late);
                    waiting.Add(late);
                }
            }

            // Assert
            actual.ShouldBe(expected, ignoreOrder: true);
            versions.Count.ShouldBe(waiting.Count);
        }
    }

    [Fact(DisplayName = "Cohesion Test [Database.Transactions] - A pinned backlog allocates nothing")]
    public void Seek_PinnedBacklog_ShouldAllocateNothing()
    {
        // Arrange
        var versions = new PrunableVersions();
        for (ulong i = 0; i < 200000; i++)
        {
            versions.Add(new PrunableVersion(2, 0, i));
        }
        versions.StartRound();
        versions.Seek(2);

        // Act
        long before = GC.GetAllocatedBytesForCurrentThread();
        versions.StartRound();
        bool found = versions.Seek(2);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        // Assert
        found.ShouldBeFalse();
        versions.HasWork.ShouldBeFalse();
        versions.Count.ShouldBe(200000);
        allocated.ShouldBe(0);
    }
}
