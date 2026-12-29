#if !DEBUG
using System;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;
using Xunit.Abstractions;

using Assimalign.Cohesion.Database.Sql.Tests.TestObjects;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Sql.Tests;

[Collection("SqlIdentityConcurrency")]
public sealed class SqlOnUpdateAllocationTests
{
    private readonly ITestOutputHelper _output;

    public SqlOnUpdateAllocationTests(ITestOutputHelper output) { _output = output; }

    // .NET 11.0.0 x64 Release minima for 64 writes with page write-back deferred.
    [Theory(DisplayName = "Cohesion Test [Sql] - Ordinary writes: preserve pre-action Release allocations on nonempty paths (#1723)")]
    [InlineData("INSERT INTO t VALUES(1,1) ON CONFLICT(id) DO UPDATE SET v=excluded.v", "", 1_476_568L)]
    [InlineData("INSERT INTO p VALUES(2,2,2) ON CONFLICT(id) DO UPDATE SET k=excluded.k", "DELETE FROM p WHERE id=2", 1_619_496L)]
    [InlineData("DELETE FROM t WHERE id=1", "INSERT INTO t VALUES(1,1)", 1_307_072L)]
    [InlineData("UPDATE p SET v=v WHERE id=1", "", 2_076_760L, 1_566_168L)]
    public async Task ExecuteAsync_NoActionCanFire_ShouldKeepBaseAllocations(string sql, string reset, long baseline, long? exact = null)
    {
        // Arrange: reset outside each measurement so every request performs its advertised write.
        // Page write-back can drain the journal during warm-up and move a buffer resize
        // from a reset into a measured write. Contending for the journal lock also
        // allocates on the request thread. Keep the first pass outside the probe (#1813).
        await using var engine = SqlDatabaseEngine.Create("ordinary-write-allocation", new()
        {
            TempDirectory = SqlAllocationTemp.Directory,
            PageWriteBackInterval = TimeSpan.FromHours(1)
        });
        var db = await engine.CreateDatabaseAsync("db");
        using var hold = new SqlIndexMaintenanceHold(engine);
        await using var session = await db.CreateSessionAsync();
        await session.ExecuteAsync("CREATE TABLE t(id INT PRIMARY KEY,v INT)");
        await session.ExecuteAsync("CREATE TABLE p(id INT PRIMARY KEY,k INT UNIQUE,v INT)");
        await session.ExecuteAsync("CREATE TABLE c(k INT REFERENCES p(k) ON UPDATE CASCADE)");
        await session.ExecuteAsync("INSERT INTO t VALUES(1,1)");
        await session.ExecuteAsync("INSERT INTO p VALUES(1,1,1)");
        await using var transaction = await session.BeginTransactionAsync(IsolationLevel.ReadCommitted, CancellationToken.None);
        var request = SqlQueryRequest.FromSql(sql);
        var cleanup = reset.Length == 0 ? null : SqlQueryRequest.FromSql(reset);
        Measure(128);

        // Act
        long minimum = long.MaxValue;
        for (int round = 0; round < 5; round++) { minimum = Math.Min(minimum, Measure(64)); }

        // Assert
        _output.WriteLine($"{sql}: {minimum} B/64 = {minimum / 64.0:F4} B/request");
        minimum.ShouldBeLessThanOrEqualTo(baseline);
        // The target list holds four row names and the replacement list holds one.
        // Together their elements occupy 40 fewer bytes per write (2,560 bytes per round).
        if (exact is long expected && RuntimeInformation.ProcessArchitecture == Architecture.X64)
        { minimum.ShouldBe(expected); }

        long Measure(int count)
        {
            long bytes = 0;
            for (int index = 0; index < count; index++)
            {
                long before = GC.GetAllocatedBytesForCurrentThread();
                var pending = session.ExecuteAsync(request, CancellationToken.None);
                if (!pending.IsCompletedSuccessfully) { throw new InvalidOperationException("Allocation probe suspended."); }
                _ = pending.Result;
                bytes += GC.GetAllocatedBytesForCurrentThread() - before;
                if (cleanup is not null) { _ = session.ExecuteAsync(cleanup, CancellationToken.None).GetAwaiter().GetResult(); }
            }
            return bytes;
        }
    }
}
#endif
