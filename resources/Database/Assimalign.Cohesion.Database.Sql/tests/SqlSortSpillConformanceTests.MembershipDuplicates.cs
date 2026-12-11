using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Tests;

public sealed partial class SqlSortSpillConformanceTests
{
    [Fact(DisplayName = "Cohesion Test [Sql] - Membership releases cached keys when a larger index row needs the grant (#1789)")]
    public async Task Add_SpilledMembershipWithWideKey_ShouldReleaseOptionalCache()
    {
        // Arrange
        const long grant = 262144;
        await using var engine = await Create("membership-cache-grant", grant);
        using var statement = engine.TempSpace!.CreateStatement(67108864);
        var metrics = new SqlStatementMetrics();
        using (var index = new SqlMembershipHashIndex(statement, metrics, grant, Collation.Binary, CancellationToken.None))
        {
            for (int i = 0; i < 2000; i++)
            {
                byte[] key = new byte[512];
                key[0] = (byte)(i % 20);
                index.Add(key);
            }
            long other = grant - metrics.HashMemoryBytes - 1024;
            metrics.ReservePlainSelectMemory(other, grant);
            byte[] wide = new byte[12000];
            try
            {
                // Act. Both the encoded record and its decoded value exceed the
                // remaining 1 KiB. Releasing the cache makes room for them.
                index.Add(wide);
                index.Seal();

                // Assert
                index.Contains(wide).ShouldBeTrue();
                index.Contains(new byte[512]).ShouldBeTrue();
                StatementRuns(engine.TempSpace!).Select(run => run.RecordCount).ShouldBe(new[] { 21L, 21L });
                metrics.PeakHashMemoryBytes.ShouldBeLessThanOrEqualTo(grant);
            }
            finally { metrics.ReleasePlainSelectMemory(other); }
        }
        metrics.HashMemoryBytes.ShouldBe(0);
        statement.PhysicalBytes.ShouldBe(0);
        Files(engine).ShouldBe(0);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - A spilled low-cardinality membership index writes one entry per distinct value (#1789)")]
    [InlineData(262144L, false)]
    [InlineData(262144L, true)]
    [InlineData(16777216L, false)]
    [InlineData(16777216L, true)]
    public async Task Add_SpilledMembershipDuplicates_ShouldWriteEachDistinctKeyOnce(long grant, bool text)
    {
        // Arrange
        await using var engine = await Create("membership-duplicates", grant);
        using var statement = engine.TempSpace!.CreateStatement(67108864);
        var metrics = new SqlStatementMetrics();
        using (var index = new SqlMembershipHashIndex(statement, metrics, grant, Collation.Binary, CancellationToken.None))
        {
            long reads = 0;
            BeforeRead(engine.TempSpace!, () => reads++);
            try
            {
                // Act. Each key occurs 1,000 times with 199 other inputs between repeats.
                for (int i = 0; i < 200000; i++)
                {
                    long key = i * 7919L % 200;
                    index.Add(text ? $"c{key}" : key);
                }
                index.Seal();
            }
            finally { BeforeRead(engine.TempSpace!, null); }

            // Assert. Both the payload and its hash directory have exactly 200 entries.
            StatementRuns(engine.TempSpace!).Select(run => run.RecordCount).ShouldBe(new[] { 200L, 200L });
            reads.ShouldBeLessThanOrEqualTo(200);
            index.Passes.ShouldBe(1);
            for (int i = 0; i < 200; i++) { index.Contains(text ? $"c{i}" : (decimal)i).ShouldBeTrue(); }
            index.Contains(text ? "c200" : 200L).ShouldBeFalse();
            metrics.PeakHashMemoryBytes.ShouldBeLessThanOrEqualTo(grant);
        }
        metrics.HashMemoryBytes.ShouldBe(0);
        statement.PhysicalBytes.ShouldBe(0);
    }
}
