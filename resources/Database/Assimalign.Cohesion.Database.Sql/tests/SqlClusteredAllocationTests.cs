#if !DEBUG
using System;
using System.Threading.Tasks;

using Shouldly;
using Xunit;
using Xunit.Abstractions;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Sql.Tests.TestObjects;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Sql.Tests;

[Collection(SqlTimingCollection.Name)]
public sealed class SqlClusteredAllocationTests
{
    private readonly ITestOutputHelper _output;

    public SqlClusteredAllocationTests(ITestOutputHelper output) => _output = output;

    // The two probes need no old values. Locking reads decode their input, DELETE collects it,
    // and UPDATE and MERGE also write new rows. Bound their measured width costs tightly enough
    // that one extra copy of the 984 additional payload bytes per row exceeds each limit.
    [Theory(DisplayName = "Cohesion Test [Sql] - Clustered version checks add no copy of a wide row")]
    [InlineData("INSERT INTO c SELECT n,n FROM GENERATE_SERIES(1,256) AS g(n)", 128)]
    [InlineData("SELECT id FROM p FOR UPDATE", 3400)]
    [InlineData("INSERT INTO p SELECT n,n,'x' FROM GENERATE_SERIES(1,256) AS g(n) ON CONFLICT DO NOTHING", 128)]
    [InlineData("UPDATE p SET v=v+1", 7600)]
    [InlineData("DELETE FROM p", 6100)]
    [InlineData("MERGE INTO p USING s ON p.id=s.id WHEN MATCHED THEN UPDATE SET v=s.v", 9600)]
    public async Task ExecuteAsync_WideClusteredRows_ShouldOnlyPayForRequiredValues(string sql, int widthBudget)
    {
        // Arrange
        const int rows = 256;
        var request = SqlQueryRequest.FromSql(sql);

        // Act
        long narrow = await MeasureAsync(16);
        long wide = await MeasureAsync(1000);

        // Assert
        _output.WriteLine($"{sql} allocated {narrow / (double)rows:F1} and {wide / (double)rows:F1} B/row");
        (wide - narrow).ShouldBeLessThanOrEqualTo((long)widthBudget * rows);

        async Task<long> MeasureAsync(int width)
        {
            await using var engine = SqlDatabaseEngine.Create("clustered-allocations", new()
            {
                TempDirectory = SqlAllocationTemp.Directory,
                PageWriteBackInterval = TimeSpan.FromHours(1)
            });
            var db = await engine.CreateDatabaseAsync("db");
            using var hold = new SqlIndexMaintenanceHold(engine);
            await using var session = await db.CreateSessionAsync();
            await session.ExecuteAsync("CREATE TABLE p(id INT PRIMARY KEY CLUSTERED,v INT,note VARCHAR(1200))");
            await session.ExecuteAsync($"INSERT INTO p SELECT n,n,RPAD('note',{width},'x') FROM GENERATE_SERIES(1,{rows}) AS g(n)");
            await session.ExecuteAsync("CREATE TABLE c(id INT PRIMARY KEY CLUSTERED,parent INT REFERENCES p(id))");
            await session.ExecuteAsync("CREATE TABLE s(id INT PRIMARY KEY CLUSTERED,v INT)");
            await session.ExecuteAsync($"INSERT INTO s SELECT n,n FROM GENERATE_SERIES(1,{rows}) AS g(n)");

            long minimum = long.MaxValue;
            for (int round = 0; round < 6; round++)
            {
                await using var transaction = await session.BeginTransactionAsync(IsolationLevel.ReadCommitted);
                long before = GC.GetTotalAllocatedBytes(precise: true);
                var result = await session.ExecuteAsync(request);
                int read = 0;
                if (result is DatabaseResultSet set)
                {
                    await using (set) { await foreach (var _ in set.GetRowsAsync()) { read++; } }
                }
                long allocated = GC.GetTotalAllocatedBytes(precise: true) - before;
                if (round > 0) { minimum = Math.Min(minimum, allocated); }
                if (result is DatabaseResultSet) { read.ShouldBe(rows); }
                else { result.AffectedCount.ShouldBe(sql.Contains("DO NOTHING", StringComparison.Ordinal) ? 0 : rows); }
                await transaction.RollbackAsync();
            }
            return minimum;
        }
    }
}
#endif
