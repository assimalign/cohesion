using System;
using System.Threading;
using System.Threading.Tasks;
using Shouldly;
using Xunit;
using Xunit.Abstractions;
using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Graph.Internal;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Graph.Tests;

public sealed class GraphScalarRowAllocationTests
{
    private readonly ITestOutputHelper _output;
    public GraphScalarRowAllocationTests(ITestOutputHelper output) { _output = output; }

    [Fact(DisplayName = "Cohesion Test [Graph] - Arrays cannot reach the scalar writer in plain or mixed rows")]
    public async Task Encode_ArrayInScalarColumn_ShouldRefuseBothRowLayouts()
    {
        await using var result = new GraphQueryResult(
            [new DatabaseColumn { Name = "x", Ordinal = 0, Type = DatabaseType.Null },
             new DatabaseColumn { Name = "y", Ordinal = 1, Type = DatabaseType.Null }],
            [new object?[] { new[] { 1, 2 }, new int?[] { 3, null } }]);
        using var plain = new GraphResultRowEncoder(new DatabaseKeyWriter(), null);
        using var mixed = new GraphResultRowEncoder(new DatabaseKeyWriter(), [true, false]);
        using var lists = new GraphResultRowEncoder(new DatabaseKeyWriter(), [true, true]);
        await foreach (var row in result.GetRowsAsync(CancellationToken.None))
        {
            Should.Throw<DatabaseTypeException>(() => plain.Encode(row));
            Should.Throw<DatabaseTypeException>(() => mixed.Encode(row));
            byte[] first = Protocol.GraphValueCodec.Encode(new System.Collections.Generic.List<int> { 1, 2 });
            byte[] second = Protocol.GraphValueCodec.Encode(new System.Collections.Generic.List<int?> { 3, null });
            byte[] expected = [1, (byte)first.Length, 0, 0, 0, .. first, 1, (byte)second.Length, 0, 0, 0, .. second];
            lists.Encode(row).ShouldBe(expected);
        }
    }

    [Theory(DisplayName = "Cohesion Test [Graph] - Scalar rows: plain and unmarked columns retain the tuple allocation and bytes")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Encode_ScalarResult_ShouldAllocateOnlyPayload(bool hasColumnFlags)
    {
        // Arrange
        await using var result = new GraphQueryResult([new DatabaseColumn { Name = "x", Ordinal = 0, Type = DatabaseType.Null }], [new object?[] { 42L }]);
        DatabaseRow? row = null;
        await foreach (var current in result.GetRowsAsync(CancellationToken.None)) { row = current; }
        row.ShouldNotBeNull();
        using var encoder = new GraphResultRowEncoder(new DatabaseKeyWriter(32), hasColumnFlags ? new[] { false } : null);
        // Act: tiered compilation can settle after several complete measurement batches.
        long previous = -1, allocated = 0;
        int bytes = 0, batches = 0;
        do
        {
            previous = allocated;
            long before = GC.GetAllocatedBytesForCurrentThread();
            bytes = 0;
            for (int i = 0; i < 10_000; i++) { bytes += encoder.Encode(row).Length; }
            allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            batches++;
        } while ((batches < 2 || allocated != previous) && batches < 100);
        // Assert
        allocated.ShouldBe(previous, "two successive measurement batches must reach steady state");
        bytes.ShouldBe(90_000);
        allocated.ShouldBe(400_000);
        encoder.Encode(row).ShouldBe(DatabaseValueCodec.EncodeComponent(42L));
        _output.WriteLine($"{(hasColumnFlags ? "Unmarked" : "Plain")}: {allocated / 10_000} B/row, {bytes / 10_000} wire bytes/row");
    }
}
