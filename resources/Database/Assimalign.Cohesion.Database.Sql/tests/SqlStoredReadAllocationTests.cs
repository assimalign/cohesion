#if !DEBUG
using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;
using Xunit.Abstractions;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Indexing;
using Assimalign.Cohesion.Database.Sql.Tests.TestObjects;
using Assimalign.Cohesion.Database.Transactions;

using static Assimalign.Cohesion.Database.Sql.Tests.SqlPartialIndexTests;

namespace Assimalign.Cohesion.Database.Sql.Tests;

[Collection(nameof(SqlDatabaseEventSourceCollection))]
public sealed class SqlStoredReadAllocationTests
{
    private readonly ITestOutputHelper _output;

    public SqlStoredReadAllocationTests(ITestOutputHelper output) => _output = output;

    [Theory(DisplayName = "Cohesion Test [Sql] - Full reads allocate no SQL objects per input row or value")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExecuteAsync_MoreRows_ShouldOnlyAllocateOwnedLeafBytes(bool clustered)
    {
        // Arrange. Keep the same requests, result shapes and number of distinct keys as the table grows.
        await using var engine = SqlDatabaseEngine.Create("stored-alloc", new()
        {
            MaintenanceInterval = TimeSpan.FromHours(1),
            PageWriteBackInterval = TimeSpan.FromHours(1)
        });
        var db = await engine.CreateDatabaseAsync("db");
        using var hold = new SqlIndexMaintenanceHold(engine);
        await using var session = await db.CreateSessionAsync();
        string key = clustered ? ",PRIMARY KEY CLUSTERED(order_id,line_no)" : "";
        await Execute(session, "CREATE TABLE t(order_id BIGINT NOT NULL,line_no INT NOT NULL," +
            $"product INT NOT NULL,qty INT NOT NULL,amount NUMERIC(12,2) NOT NULL{key})");
        string[] sql =
        [
            "SELECT COUNT(*) FROM t WHERE qty>5",
            "SELECT SUM(amount) FROM t",
            "SELECT qty,COUNT(*),SUM(amount) FROM t GROUP BY qty",
            "SELECT COUNT(*),SUM(amount),MIN(amount),MAX(amount),AVG(qty) FROM t WHERE product<500 AND qty<4",
            "SELECT SUM(qty) FROM t WHERE amount BETWEEN 100 AND 200",
            "SELECT COUNT(*) FROM t WHERE qty IN (1,3,5)",
            "SELECT SUM(amount) FROM t WHERE line_no=3"
        ];
        var requests = sql.Select(static text => SqlQueryRequest.FromSql(text)).ToArray();

        // Act
        var small = await GrowAndMeasure(1, 10_000);
        var large = await GrowAndMeasure(10_001, 100_000);

        // Assert. BTreeCursor owns each leaf's bytes even after disposal. Measure that cost directly
        // over the same rows and snapshot. A heap scan has no such baseline to subtract.
        for (int i = 0; i < sql.Length; i++)
        {
            _output.WriteLine($"{sql[i]}: {small.Bytes[i]} / {large.Bytes[i]} bytes " +
                $"including {small.Cursor} / {large.Cursor} B-tree cursor bytes.");
            // The grouped plan also prices a choice of input order. Its estimate pins
            // a bounded sample of nodes at each level of the clustering index.
            long smallInput = small.Cursor + (i == 2 ? small.Estimate : 0);
            long largeInput = large.Cursor + (i == 2 ? large.Estimate : 0);
            (large.Bytes[i] - largeInput).ShouldBe(small.Bytes[i] - smallInput, sql[i]);
        }

        async Task<(long[] Bytes, long Cursor, long Estimate)> GrowAndMeasure(int first, int last)
        {
            for (int start = first; start <= last; start += 10_000)
            {
                await Execute(session, "INSERT INTO t SELECT 1+(n-1)/4,1+MOD(n-1,4),1+MOD(n*31,5000)," +
                    "1+MOD(n,9),CAST(MOD(n*17,100000) AS NUMERIC(12,2))/100 " +
                    $"FROM GENERATE_SERIES({start},{start + 9_999}) AS g(n)");
            }
            await using var transaction = await session.BeginTransactionAsync(IsolationLevel.Snapshot);
            long cursorBytes = 0, estimateBytes = 0;
            if (clustered)
            {
                var table = db.Catalog.Tables.Single();
                db.IndexManager.TryGetIndex(table.ObjectId, table.ClusteredIndex!.Name, out var tree).ShouldBeTrue();
                var snapshot = transaction.Context.Snapshot;
                estimateBytes = Minimum(() => tree.EstimateRange(IndexKeyRange.All));
                _output.WriteLine($"Index estimate on {last} rows allocated {estimateBytes} bytes.");
                cursorBytes = Minimum(() =>
                {
                    var cursor = tree.OpenCursor(snapshot, IndexKeyRange.All);
                    try
                    {
                        while (cursor.MoveNextAsync().GetAwaiter().GetResult()) { }
                    }
                    finally { cursor.DisposeAsync().GetAwaiter().GetResult(); }
                });
            }
            var bytes = new long[requests.Length];
            for (int i = 0; i < requests.Length; i++)
            {
                bytes[i] = Minimum(() =>
                {
                    var pending = session.ExecuteAsync(requests[i], CancellationToken.None);
                    if (!pending.IsCompletedSuccessfully) { throw new InvalidOperationException(sql[i]); }
                    var result = (DatabaseResultSet)pending.Result;
                    var disposal = result.DisposeAsync();
                    if (!disposal.IsCompletedSuccessfully) { throw new InvalidOperationException(sql[i]); }
                    disposal.GetAwaiter().GetResult();
                });
                session.LastStatementMetrics!.RecordsExamined.ShouldBe(last, sql[i]);
            }
            return (bytes, cursorBytes, estimateBytes);
        }
    }

    private static long Minimum(Action action)
    {
        action();
        action();
        long minimum = long.MaxValue;
        for (int round = 0; round < 3; round++)
        {
            long start = GC.GetAllocatedBytesForCurrentThread();
            action();
            minimum = Math.Min(minimum, GC.GetAllocatedBytesForCurrentThread() - start);
        }
        return minimum;
    }
}
#endif
