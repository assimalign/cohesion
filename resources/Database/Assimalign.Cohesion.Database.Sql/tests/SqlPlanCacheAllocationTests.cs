#if !DEBUG
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;
using Xunit.Abstractions;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Sql.Internal;

namespace Assimalign.Cohesion.Database.Sql.Tests;

[Collection(nameof(SqlDatabaseEventSourceCollection))]
public sealed class SqlPlanCacheAllocationTests
{
    private readonly ITestOutputHelper _output;

    public SqlPlanCacheAllocationTests(ITestOutputHelper output) { _output = output; }

    [Theory(DisplayName = "Cohesion Test [Sql] - Cached planning bounds allocation, probes and search work per SELECT (#1780)")]
    [InlineData(8, false, false)]
    [InlineData(8, true, false)]
    [InlineData(64, true, false)]
    [InlineData(8, false, true)]
    [InlineData(8, true, true)]
    [InlineData(64, true, true)]
    public Task ExecuteAsync_RepeatedJoin_ShouldBoundPlanning(int count, bool clique, bool inWhere)
        => CheckPlanningAsync(count, clique, inWhere, parameterized: false);

    [Theory(DisplayName = "Cohesion Test [Sql] - Parameterized planning bounds allocation while reconsidering join order")]
    [InlineData(false)]
    [InlineData(true)]
    public Task ExecuteAsync_ParameterizedJoin_ShouldBoundPlanning(bool inWhere)
        => CheckPlanningAsync(8, clique: false, inWhere, parameterized: true);

    private async Task CheckPlanningAsync(int count, bool clique, bool inWhere, bool parameterized)
    {
        // Arrange. Same relation, edges and data as SqlGreedyJoinSearchTests.
        await using var engine = SqlDatabaseEngine.Create("cache-cost", new());
        var database = await engine.CreateDatabaseAsync("app", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await session.ExecuteAsync("CREATE TABLE t(id INT PRIMARY KEY,k INT)", cancellationToken: CancellationToken.None);
        await session.ExecuteAsync("INSERT INTO t VALUES(1,1)", cancellationToken: CancellationToken.None);
        var edges = from right in Enumerable.Range(1, count - 1)
                    from left in Enumerable.Range(clique ? 0 : right - 1, clique ? right : 1)
                    select $"r{left}.k=r{right}.k";
        Dictionary<string, object?>? parameters = null;
        if (parameterized)
        {
            edges = edges.Append("r0.id=@id");
            parameters = new() { ["id"] = 1 };
        }
        string sql = "SELECT r0.id FROM " + SqlGreedyJoinSearchTests.Join(Enumerable.Range(0, count).Select(i => $"t r{i}"), edges, inWhere);
        var cache = database.PlanCache;
        int probes = 0, states = 0, thread = 0;
        long start = 0, sample = 0, work = 0, pairs = 0;
        bool reused = false;
        SqlQueryExecutor.BeforePlan = _ =>
        {
            thread = Environment.CurrentManagedThreadId;
            start = GC.GetAllocatedBytesForCurrentThread();
        };
        SqlPlanExecutor.CostProbeCompleted = _ => probes++;
        SqlPlanExecutor.JoinSearchCompleted = search =>
        {
            pairs += (search as SqlHeuristicJoinPlan)?.ComponentPairs ?? 0;
            states += search.States;
            work += (search as SqlHeuristicJoinPlan)?.CostEvaluations ?? search.Partitions;
        };
        cache.Planned = (_, hit) =>
        {
            sample = GC.GetAllocatedBytesForCurrentThread() - start;
            Environment.CurrentManagedThreadId.ShouldBe(thread);
            reused = hit;
        };
        try
        {
            // Act. Exclude parse, transaction setup and row execution. Warm the
            // runtime before the minimum of three rounds at each cache state.
            long cold = await MeasureAsync(false);
            long warm = await MeasureAsync(true);

            // Assert. Before caching the same binding + physical planning interval
            // used 998176, 2262976 and 5699528 bytes on .NET 11 linux-x64.
            _output.WriteLine($"relations={count} clique={clique} where={inWhere} parameterized={parameterized} cold={cold} warm={warm} probes={probes} weight={cache.Weight}");
            if (parameterized)
            {
                warm.ShouldBeLessThan(cold);
                warm.ShouldBeLessThanOrEqualTo(inWhere ? 46_000 : 980_488);
                return;
            }
            // Only the join search of a WHERE does without the plans of all orders.
            cold.ShouldBeLessThanOrEqualTo(count == 64 ? inWhere ? 5_650_000 : 5_900_000 :
                clique ? inWhere ? 110_000 : 2_267_096 : inWhere ? 54_000 : 1_002_344);
            warm.ShouldBeLessThanOrEqualTo(count == 64 ? 3_152 : 464);
        }
        finally
        {
            SqlQueryExecutor.BeforePlan = null;
            SqlPlanExecutor.CostProbeCompleted = null;
            SqlPlanExecutor.JoinSearchCompleted = null;
            cache.Planned = null;
        }

        async Task<long> MeasureAsync(bool warm)
        {
            long minimum = long.MaxValue;
            for (int round = 0; round <= 3; round++)
            {
                if (!warm) { cache.Clear(); }
                sample = -1;
                probes = states = 0;
                work = pairs = 0;
                await using var result = (DatabaseResultSet)await session.ExecuteAsync(sql, parameters, cancellationToken: CancellationToken.None);
                result.Status.ShouldBe(DatabaseResultStatus.Success);
                sample.ShouldBePositive();
                reused.ShouldBe(warm);
                probes.ShouldBe(parameterized ? count - 1 : count);
                states.ShouldBe(warm && !parameterized ? 0 : count != 64 ? 255 : inWhere ? 757 : 127);
                work.ShouldBe(warm && !parameterized ? 0 : count == 64 ? inWhere ? 32_332 : 6111 : inWhere ? 1016 : 6050);
                pairs.ShouldBe(warm || count != 64 ? 0 : inWhere ? 32_332 : 5985);
                if (round > 0) { minimum = Math.Min(minimum, sample); }
            }
            return minimum;
        }
    }
}
#endif
