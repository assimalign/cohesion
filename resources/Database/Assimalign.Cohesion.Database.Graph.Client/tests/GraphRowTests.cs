using System;
using System.Collections.Generic;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Database.Graph.Client.Tests;

public sealed class GraphRowTests
{
    [Theory(DisplayName = "Cohesion Test [Graph.Client] - An invalid row ordinal names the index")]
    [InlineData(-1)]
    [InlineData(2)]
    [InlineData(int.MaxValue)]
    public void Indexer_OutsideRow_ShouldNameIndex(int index)
    {
        // Arrange
        var row = new GraphRow(["first", "last"], new Dictionary<string, int>());

        // Act
        var error = Should.Throw<ArgumentOutOfRangeException>(() => _ = row[index]);

        // Assert
        error.ParamName.ShouldBe("index");
    }

    [Fact(DisplayName = "Cohesion Test [Graph.Client] - Reading a row by ordinal allocates nothing")]
    public void Indexer_ValidOrdinal_ShouldReturnStoredValueWithoutAllocation()
    {
        // Arrange
        object value = 42;
        var row = new GraphRow([null, value], new Dictionary<string, int>());
        row[0].ShouldBeNull();

        // Act
        long before = GC.GetAllocatedBytesForCurrentThread();
        object? result = row[row.Count - 1];
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        // Assert
        result.ShouldBeSameAs(value);
        allocated.ShouldBe(0);
    }
}
