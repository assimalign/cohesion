using Shouldly;
using Xunit;

using static Assimalign.Cohesion.Database.Documents.Tests.TestObjects.DocumentHeapAcceptance;

namespace Assimalign.Cohesion.Database.Documents.Tests;

/// <summary>
/// The heap gate's rule on made-up readings (#2273): a trim only frees memory, so a floor reads the
/// raw difference and only a ceiling adds the trim term.
/// </summary>
public sealed class DocumentHeapCheckTests
{
    private const double bound = 1000, trimmed = 4096;

    [Fact(DisplayName = "Cohesion Test [Documents] - Heap gate: a trim does not lower a floor, and a ceiling adds it")]
    public void Holds_TrimInWindow_ShouldLeaveFloorAndRaiseCeiling()
    {
        // Arrange
        var term = new Term(trimmed, []);

        // Act
        HeapCheck floor = Floor("floor", bound + 1, bound, term);
        HeapCheck ceiling = Ceiling("ceiling", bound - 1, bound, term);

        // Assert
        floor.Adjusted.ShouldBe(bound + 1);
        floor.Holds.ShouldBeTrue();
        ceiling.Adjusted.ShouldBe(bound - 1 + trimmed);
        ceiling.Holds.ShouldBeFalse();
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - Heap gate: a reading below the bound fails the floor, with and without a trim")]
    [InlineData(0d)]
    [InlineData(trimmed)]
    public void Holds_ReadingBelowFloor_ShouldFail(double bytes)
    {
        // Act
        HeapCheck floor = Floor("floor", bound - 1, bound, new Term(bytes, []));

        // Assert
        floor.Margin.ShouldBe(-1);
        floor.Holds.ShouldBeFalse();
    }
}
