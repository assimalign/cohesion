using System;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Database.Sql.Tests;

[Collection(SqlTimingCollection.Name)]
public sealed class SqlIndexIncludeCompatibilityTests
{
    [Theory(DisplayName = "Cohesion Test [Database.Sql] - Packed leaf update pins plain page bytes and the heap-fetching seek plan")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExecuteAsync_SplitIndex_ShouldKeepOriginalSeekPlan(bool include)
    {
        await using var engine = SqlDatabaseEngine.Create("probe", new());
        var db = await engine.CreateDatabaseAsync("db");
        await using var session = await db.CreateSessionAsync();
        await session.ExecuteAsync("CREATE TABLE t (k INTEGER, v INTEGER)");
        await session.ExecuteAsync("INSERT INTO t VALUES " + string.Join(",", Enumerable.Range(0, 300).Select(i => $"({i},{-i})")));
        await session.ExecuteAsync("CREATE INDEX ix ON t (k)" + (include ? " INCLUDE(v)" : ""));
        await session.ExecuteAsync("UPDATE t SET v = 5 WHERE k=100");
        await session.ExecuteAsync("DELETE FROM t WHERE k=50");

        var plan = await SqlPartialIndexTests.Rows(session, "EXPLAIN SELECT v FROM t WHERE k=100");
        plan.Length.ShouldBe(2);
        plan[0][2].ShouldBe("Select");
        plan[1][2].ShouldBe(include ? "IndexOnlyScan" : "IndexSeek");
        plan[1][4].ShouldBe("ix");

        if (!include)
        {
            var text = plan.Select(row => string.Join("|", row)).ToArray();
            text.ShouldBe([
                "0||Select|dbo.t||filter=True; order_keys=0; order_by=[]; distinct=False; limit=; offset=||",
                "1|0|IndexSeek|dbo.t|ix|k = 100; estimate_kind=exact_probe; probe_entries=3; probe_pages=2|1|"
            ]);
            db.CheckpointDataStorage(CancellationToken.None);
            var registration = db.IndexManager.ExportRegistrations().Single();
            var owner = db.IndexManager.PageOwner(registration);
            var pages = db.DataStorage.GetOwnerIndexPages(owner).OrderBy(page => (long)page).ToArray();
            // Key 100 gets another version in the full first leaf. It
            // splits, leaving three leaves under the same root.
            pages.Length.ShouldBe(4);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var image = new byte[8192];
            foreach (var page in pages)
            {
                db.DataStorage.Data.ReadPage(page, image);
                hash.AppendData(image);
            }
            // Complete persisted 8 KiB pages, including headers, in page-id order.
            Convert.ToHexString(hash.GetHashAndReset()).ShouldBe("C2D8E462538F427C7C666A8D76CF8AA146338CAF9D66BD31150173F8A0BEC219");
        }
    }
}
