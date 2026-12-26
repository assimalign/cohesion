using Shouldly;
using Xunit;

using static Assimalign.Cohesion.Database.Sql.Tests.TestObjects.SqlHeapPool;

namespace Assimalign.Cohesion.Database.Sql.Tests;

/// <summary>
/// The heap gate's trim term on hand-made events, without a collection (#2273): per pool and length
/// only a trimmed array without a replacement yet is missing from a reading, and the term of a window
/// is the largest amount at any of its readings, the baseline included.
/// </summary>
public sealed class SqlHeapTrimLedgerTests
{
    private const int pool = 11, otherPool = 12, length = 1024, otherLength = 2048;
    private const long size = 1048;

    [Fact(DisplayName = "Cohesion Test [Sql] - Heap gate: one array trimmed and replaced twice counts once")]
    public void Read_TrimReplaceTrimReplace_ShouldCountOneArray()
    {
        // Arrange
        var ledger = new TrimLedger();
        ledger.Read().ShouldBe(0);

        // Act
        ledger.Trim(pool, length, size);
        long first = ledger.Read();
        ledger.Allocate(pool, length, size);
        ledger.Read();
        ledger.Trim(pool, length, size);
        ledger.Read();
        ledger.Allocate(pool, length, size);

        // Assert
        first.ShouldBe(size);
        ledger.Read().ShouldBe(size);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Heap gate: a trim without a replacement counts")]
    public void Read_TrimWithoutReplacement_ShouldCountTheArray()
    {
        // Arrange
        var ledger = new TrimLedger();
        ledger.Read();

        // Act
        ledger.Trim(pool, length, size);

        // Assert
        ledger.Read().ShouldBe(size);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Heap gate: two trims and one replacement count one array")]
    public void Read_TwoTrimsOneReplacement_ShouldCountOneArray()
    {
        // Arrange
        var ledger = new TrimLedger();
        ledger.Read();

        // Act
        ledger.Trim(pool, length, size);
        ledger.Trim(pool, length, size);
        ledger.Allocate(pool, length, size);

        // Assert
        ledger.Read().ShouldBe(size);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Heap gate: an allocation of another length or another pool replaces nothing")]
    public void Read_AllocationOfAnotherLengthOrPool_ShouldNotReplace()
    {
        // Arrange
        var ledger = new TrimLedger();
        ledger.Read();

        // Act
        ledger.Trim(pool, length, size);
        ledger.Allocate(pool, otherLength, 2 * size);
        ledger.Allocate(otherPool, length, size);

        // Assert
        ledger.Read().ShouldBe(size);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Heap gate: an allocation before the trim replaces nothing")]
    public void Read_AllocationBeforeTheTrim_ShouldNotReplace()
    {
        // Arrange
        var ledger = new TrimLedger();
        ledger.Read();

        // Act
        ledger.Allocate(pool, length, size);
        ledger.Trim(pool, length, size);

        // Assert
        ledger.Read().ShouldBe(size);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Heap gate: the baseline reading counts toward the term")]
    public void Read_TrimBeforeTheBaselineReading_ShouldStayInTheTerm()
    {
        // Arrange: the trim lands before the baseline reading, and its replacement after it.
        var ledger = new TrimLedger();
        ledger.Trim(pool, length, size);
        long baseline = ledger.Read();

        // Act
        ledger.Allocate(pool, length, size);

        // Assert
        baseline.ShouldBe(size);
        ledger.Read().ShouldBe(size);
    }
}
