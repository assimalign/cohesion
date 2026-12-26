using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Internal;

namespace Assimalign.Cohesion.Database.Blob.Tests;

// The floor is shared source of the Blob, Documents, Graph and Key-Value engines.
public sealed class TempSpaceFloorTests
{
    private const long mebibyte = 1024 * 1024;

    [Theory(DisplayName = "Cohesion Test [Database.Blob] - Temp space: the free-space floor holds every database's pool and journal and a quarter more")]
    [InlineData(8 * mebibyte, 24 * mebibyte, 2, 65 * mebibyte + 65 * mebibyte / 4 + 1)]
    [InlineData(8 * mebibyte, 24 * mebibyte, 0, 33 * mebibyte + 33 * mebibyte / 4 + 1)]
    [InlineData(1024, 1024, 1, 2 * mebibyte + 2048)]
    [InlineData(8 * mebibyte, long.MaxValue, 1, long.MaxValue)]
    [InlineData(1, long.MaxValue / 2, 3, long.MaxValue)]
    public void GetFreeSpaceFloor_PoolAndJournal_ShouldAddUpWithoutOverflow(long pool, long journal, int databases, long expected)
    {
        // Act
        long actual = DatabaseTempSpace.GetFreeSpaceFloor(pool, journal, databases);

        // Assert
        actual.ShouldBe(expected);
    }
}
