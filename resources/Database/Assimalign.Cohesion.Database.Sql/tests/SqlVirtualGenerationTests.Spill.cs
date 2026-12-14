using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Sql.Internal;

using static Assimalign.Cohesion.Database.Sql.Tests.SqlPredicateExecutionTests;

namespace Assimalign.Cohesion.Database.Sql.Tests;

public sealed partial class SqlVirtualGenerationTests
{
    [Fact(DisplayName = "Cohesion Test [Sql] - Sort, grouping and hash join spills retain the virtual input frame and computed keys")]
    public async Task Execute_SpilledRows_ShouldKeepValuesOnReplay()
    {
        string root = Path.Combine(Path.GetTempPath(), "virtual-spill-" + Guid.NewGuid().ToString("N"));
        try
        {
            var builder = SqlDatabaseEngine.CreateBuilder("virtual-spill");
            builder.Options.TempDirectory = root;
            builder.Options.StatementMemoryBudget = 262144;
            builder.Options.StatementTempSpaceQuota = 67108864;
            await using var engine = await builder.BuildAsync();
            await using var session = await (await engine.CreateDatabaseAsync("db")).CreateSessionAsync();
            await ExecuteAsync(session, "CREATE TABLE t(id INT, g INT GENERATED ALWAYS AS (id+k), k INT)");
            const int count = 6000;
            for (int start = 1; start <= count; start += 100)
            {
                await ExecuteAsync(session, "INSERT INTO t(id,k) VALUES " +
                    string.Join(",", Enumerable.Range(start, 100).Select(id => $"({id},10)")));
            }

            bool sorted = false;
            SqlRowCollector.ObserveSpill = _ => sorted = true;
            try
            {
                var groups = await RowsAsync(session, "SELECT g,MAX(g) FROM t GROUP BY g ORDER BY g DESC");
                SqlHashSpillMetrics.For(session.LastStatementMetrics!)!.HasOperatorSpill.ShouldBeTrue();
                groups.Count.ShouldBe(count);
                for (int i = 0; i < groups.Count; i++)
                {
                    groups[i][0].ShouldBe(count - i + 10);
                    groups[i][1].ShouldBe(groups[i][0]);
                }
                var joined = await RowsAsync(session, "SELECT l.g,r.g FROM t l JOIN t r ON l.id=r.id ORDER BY r.g");
                SqlHashSpillMetrics.For(session.LastStatementMetrics!)!.JoinSpilled.ShouldBeTrue();
                joined.Count.ShouldBe(count);
                for (int i = 0; i < joined.Count; i++)
                {
                    joined[i][0].ShouldBe(i + 11);
                    joined[i][1].ShouldBe(i + 11);
                }
                sorted.ShouldBeTrue();
            }
            finally { SqlRowCollector.ObserveSpill = null; }
        }
        finally { if (Directory.Exists(root)) { Directory.Delete(root, true); } }
    }
}
