using System;
using System.IO;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Sql.Tests.TestObjects;

namespace Assimalign.Cohesion.Database.Sql.Tests;

public sealed class CrashCaptureSqlStorageStrategyTests
{
    [Theory(DisplayName = "Cohesion Test [Sql] - Crash capture preserves unflushed overwrites and truncations across chunks")]
    [InlineData(false)]
    [InlineData(true)]
    public void CaptureDurable_OverwriteAndRegrow_ShouldRespectFlushPolicy(bool writeThrough)
    {
        // Arrange
        byte[] original = new byte[3 * 8192];
        Array.Fill(original, (byte)7);
        int changes = 0;
        using var stream = new CrashCaptureSqlStorageStrategy.GatedStream(original, writeThrough,
            () => changes++, () => { }, _ => { }, () => true);

        // Act
        stream.Seek(8190, SeekOrigin.Begin);
        stream.Write([1, 2, 3, 4], 0, 4);
        stream.SetLength(8193);
        var truncated = stream.CaptureDurable();
        stream.SetLength(original.Length);
        stream.Position = original.Length - 1;
        stream.WriteByte(9);
        var beforeFlush = stream.CaptureDurable();
        stream.Position = 0;
        var live = new byte[original.Length];
        stream.ReadExactly(live);
        stream.Flush();

        // Assert
        var expected = (byte[])original.Clone();
        expected[8190] = 1;
        expected[8191] = 2;
        expected[8192] = 3;
        expected.AsSpan(8193).Clear();
        expected[^1] = 9;
        live.ShouldBe(expected);
        truncated.ShouldBe(writeThrough ? expected[..8193] : original);
        beforeFlush.ShouldBe(writeThrough ? expected : original);
        stream.CaptureDurable().ShouldBe(expected);
        stream.FlushCount.ShouldBe(1);
        changes.ShouldBe(writeThrough ? 5 : 1);
        stream.ChargedBytes.ShouldBe(original.Length);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Growing and flushing a crash capture stream allocates less than one file copy")]
    [InlineData(false)]
    [InlineData(true)]
    public void Flush_SmallGrowth_ShouldAvoidAllocatingAFileCopy(bool writeThrough)
    {
        // Arrange
        const int size = 1024 * 1024;
        using var stream = new CrashCaptureSqlStorageStrategy.GatedStream(new byte[size], writeThrough,
            () => { }, () => { }, _ => { }, () => false);
        stream.Position = size;

        // Act
        long start = GC.GetAllocatedBytesForCurrentThread();
        stream.WriteByte(1);
        stream.Flush();
        long allocated = GC.GetAllocatedBytesForCurrentThread() - start;

        // Assert
        allocated.ShouldBeLessThan(size);
        stream.CaptureDurable()[size].ShouldBe((byte)1);
    }
}
