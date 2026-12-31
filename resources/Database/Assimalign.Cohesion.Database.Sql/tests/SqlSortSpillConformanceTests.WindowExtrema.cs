using System;
using System.Buffers.Binary;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Sql.Internal;

namespace Assimalign.Cohesion.Database.Sql.Tests;

public sealed partial class SqlSortSpillConformanceTests
{
    [Theory(DisplayName = "Cohesion Test [Sql] - Moving MAX preserves live evicted deque slots and replaces popped tails (#1789)")]
    [InlineData(262144, 0)]
    [InlineData(262144, 67108864)]
    [InlineData(16777216, 67108864)]
    public async Task ExecuteAsync_WindowExtremumQueueOverflow_ShouldMatchArchivedRows(long grant, long quota)
    {
        // Arrange. A 3,200-row descending sequence fills both 2,500-row segments
        // beyond their in-memory rings. The jump to 3,200 pops and overwrites tails.
        var token = CancellationToken.None;
        var builder = SqlDatabaseEngine.CreateBuilder("window-extremum");
        builder.Options.RootPath = Path.Combine(_root, "window-extremum");
        builder.Options.StatementMemoryBudget = grant;
        builder.Options.StatementTempSpaceQuota = quota;
        await using var engine = await builder.BuildAsync(token);
        await using var session = await (await engine.CreateDatabaseAsync("db", token)).CreateSessionAsync(token);
        session.Database.Catalog.ForceRowWindowsForTest = true;
        await session.ExecuteAsync("CREATE TABLE t(k INT,x INT)", cancellationToken: token);
        for (int first = 0; first < 7040; first += 64)
        {
            await session.ExecuteAsync("INSERT INTO t VALUES" + string.Join(',', Enumerable.Range(first, 64)
                .Select(k => $"({k},{3200 - k % 3200})")), cancellationToken: token);
        }
        const string query = "SELECT k,MAX(x) OVER(ORDER BY k ROWS BETWEEN 2500 PRECEDING AND 2500 FOLLOWING EXCLUDE CURRENT ROW) FROM t";
        if (quota == 0)
        {
            // Act / Assert. b135bfb6 refuses at 256 KiB with either temp quota.
            var failure = await Should.ThrowAsync<DatabaseException>(async () => await session.ExecuteAsync(query, cancellationToken: token));
            failure.Diagnostics[0].Code.ShouldBe("CS05079");
            failure.Diagnostics[0].Message.ShouldBe("Window state exceeds the statement memory budget of 262144 bytes.");
            session.LastStatementMetrics!.RecordsExamined.ShouldBe(1366);
            return;
        }
        using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] pair = new byte[8];
        int rows = 0, merges = 0;
        SqlRowCollector.ObserveBuffer = (phase, _) => { if (phase == "window-partition-merge") { merges++; } };
        try
        {
            // Act
            await using var result = (DatabaseResultSet)await session.ExecuteAsync(query, cancellationToken: token);
            await foreach (var row in result.GetRowsAsync(token))
            {
                BinaryPrimitives.WriteInt32LittleEndian(pair, (int)row.GetValue(0)!);
                BinaryPrimitives.WriteInt32LittleEndian(pair.AsSpan(4), (int)row.GetValue(1)!);
                digest.AppendData(pair);
                rows++;
            }
        }
        finally { SqlRowCollector.ObserveBuffer = null; }

        // Assert. The fitting archive returns this exact ordered stream of int pairs.
        rows.ShouldBe(7040);
        Convert.ToHexString(digest.GetHashAndReset()).ShouldBe("EA5C9E53B30DEC59745B5D3B2756B48636EF78CCD3B632264E7383EF02E6852A");
        (merges > 0).ShouldBe(grant == 262144);
        session.LastStatementMetrics!.RecordsExamined.ShouldBe(7040);
        session.LastStatementMetrics.HashMemoryBytes.ShouldBe(0);
        TempBytes(engine.TempSpace!).ShouldBe(0);
    }
}
