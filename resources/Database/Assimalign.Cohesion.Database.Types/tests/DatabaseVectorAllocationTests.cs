using System;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Database.Types.Tests;

[Collection(TimingCollection.Name)]
public sealed class DatabaseVectorAllocationTests
{
    [Fact(DisplayName = "Cohesion Test [Database.Types] - Skipping a maximum dimension vector needs no allocation")]
    public void Skip_VectorBetweenComponents_ShouldConsumeExactlyOneWithoutAllocating()
    {
        var vector = DatabaseVector.Create(new float[16_000]);
        byte[] payload = new DatabaseKeyWriter().AppendInt8(-7).AppendVector(vector).AppendBoolean(true).ToArray();
        var warm = new DatabaseKeyReader(payload);
        warm.Skip();
        warm.Skip();

        var reader = new DatabaseKeyReader(payload);
        reader.ReadInt8().ShouldBe((sbyte)-7);
        long before = GC.GetAllocatedBytesForCurrentThread();
        reader.Skip();
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        allocated.ShouldBe(0L);
        reader.ReadBoolean().ShouldBeTrue();
        reader.IsAtEnd.ShouldBeTrue();
    }
}
