using System;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Sql.Internal;

namespace Assimalign.Cohesion.Database.Sql.Tests;

public sealed class SqlWindowMemoryTests
{
    [Fact(DisplayName = "Cohesion Test [Sql] - Reset keeps exactly one charged ledger through repeated passes and growth (#1874)")]
    public void Reset_RepeatedPasses_ShouldAllocateEachCapacityOnce()
    {
        // Arrange. Exclude the statement, owner and payloads from the array measurement.
        var metrics = new SqlStatementMetrics();
        var values = new object[64];
        for (int i = 0; i < values.Length; i++) { values[i] = new object(); }
        using (var memory = new SqlWindowMemory(metrics, 4096))
        {
            long allocated = 0;
            for (int pass = 0; pass < 100; pass++)
            {
                int count = pass < 25 ? 16 : pass < 50 ? 32 : 64;

                // Act
                long before = GC.GetAllocatedBytesForCurrentThread();
                for (int i = 0; i < count; i++) { memory.RetainValue(values[i]); }
                long live = metrics.HashMemoryBytes;
                memory.Reset();
                long bytes = GC.GetAllocatedBytesForCurrentThread() - before;
                allocated += bytes;

                // Assert. The very same objects must be charged afresh after each reset.
                long arrays = 48L + 20L * count;
                live.ShouldBe(1024 + arrays + 24L * count);
                metrics.HashMemoryBytes.ShouldBe(1024 + arrays);
                bytes.ShouldBe(pass is 0 or 25 or 50 ? arrays : 0L);
            }
            allocated.ShouldBe(368L + 688 + 1328);
            metrics.PeakHashMemoryBytes.ShouldBe(3888);
        }
        metrics.HashMemoryBytes.ShouldBe(0);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Spare window slots yield before a wide pass without changing its refusal (#1874)")]
    [InlineData(false, "CS05079")]
    [InlineData(true, "CS05067")]
    public void Reset_TightGrant_ShouldPreserveGrowthOverlapAndRefusal(bool plain, string code)
    {
        // Arrange. The first pass fills the grant. The next only fits a 16-slot ledger.
        const long budget = 3888;
        var metrics = new SqlStatementMetrics();
        using (var memory = new SqlWindowMemory(metrics, budget))
        {
            for (int i = 0; i < 64; i++) { memory.RetainValue(new object()); }
            memory.Reset();
            metrics.HashMemoryBytes.ShouldBe(1024 + 1328);
            var first = new object();
            memory.RetainValue(first);

            // Act
            if (plain) { metrics.ReservePlainSelectMemory(2000, budget); }
            else { memory.Reserve(2000); }
            memory.RetainValue(first);
            memory.ReleaseValue(first);
            for (int i = 1; i < 16; i++) { memory.RetainValue(new object()); }
            var failure = Should.Throw<SqlExecutionException>(() => memory.RetainValue(new object()));

            // Assert
            failure.Diagnostics[0].Code.ShouldBe(code);
            metrics.HashMemoryBytes.ShouldBe(1024 + 368 + 16 * 24 + 2000);
            if (plain) { metrics.ReleasePlainSelectMemory(2000); }
            memory.Reset();
            metrics.AvailableWithSeenWorkspace(budget).ShouldBe(budget - 1024);
        }
        metrics.HashMemoryBytes.ShouldBe(0);
        metrics.PlainSelectMemoryBytes.ShouldBe(0);
    }
}
