using System.Runtime.CompilerServices;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Sql.Tests;

public sealed class SqlRowIdTests
{
    [Fact(DisplayName = "Cohesion Test [Sql] - Row name and writer fill two BIGINT cells without losing bits")]
    public void Write_ExtremeNamesAndWriter_ShouldRoundTrip()
    {
        // Arrange
        const long page = (1L << 48) - 1;
        var largest = SqlRowId.Stored(page, ushort.MaxValue);
        var writer = new TransactionSequence(ulong.MaxValue);
        var cells = new object?[1 + SqlRowId.FrameCells];

        // Act and assert
        Unsafe.SizeOf<SqlRowId>().ShouldBe(8);
        SqlRowId.FrameCells.ShouldBe(2);
        largest.Number.ShouldBe(ulong.MaxValue);
        largest.Unpack().PageId.Value.ShouldBe(page);
        largest.Unpack().SlotIndex.ShouldBe(65535);
        foreach (var row in new[] { largest, SqlRowId.Planned(17) })
        {
            row.Write(cells, 1, writer);
            cells[0].ShouldBeNull();
            cells[1].ShouldBeOfType<long>().ShouldBe(unchecked((long)row.Number));
            cells[2].ShouldBeOfType<long>().ShouldBe(-1);
            SqlRowId.Read(cells, 1).ShouldBe((row, writer));
        }
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Planned names are distinct and sort after stored versions")]
    public void CompareTo_StoredAndPlannedRows_ShouldOrderByUnsignedNumber()
    {
        // Arrange
        var first = SqlRowId.Stored(1, 0);
        var last = SqlRowId.Stored((1L << 47) - 1, ushort.MaxValue);
        var planned = SqlRowId.Planned(0);
        var next = SqlRowId.Planned(1);
        var end = SqlRowId.Planned(int.MaxValue);

        // Act and assert
        first.ShouldBe(new SqlRowId(65536));
        (first == SqlRowId.Stored(1, 0)).ShouldBeTrue();
        first.GetHashCode().ShouldBe(new SqlRowId(65536).GetHashCode());
        first.CompareTo(first).ShouldBe(0);
        first.ShouldBeLessThan(SqlRowId.Stored(1, 1));
        SqlRowId.Stored(1, ushort.MaxValue).ShouldBeLessThan(SqlRowId.Stored(2, 0));
        first.IsStored.ShouldBeTrue();
        last.IsStored.ShouldBeTrue();
        foreach (var row in new[] { planned, next, end })
        {
            row.IsStored.ShouldBeFalse();
            row.ShouldNotBe(first);
            row.ShouldBeGreaterThan(last);
        }
        end.ShouldBeLessThan(next);
        next.ShouldBeLessThan(planned);
        (planned != next).ShouldBeTrue();
    }
}
