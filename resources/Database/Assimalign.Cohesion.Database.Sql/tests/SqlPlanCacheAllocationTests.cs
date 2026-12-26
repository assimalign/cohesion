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
    [InlineData(8, false)]
    [InlineData(8, true)]
    [InlineData(64, true)]
    public Task ExecuteAsync_RepeatedJoin_ShouldBoundPlanning(int count, bool clique)
        => CheckPlanningAsync(count, clique, parameterized: false);

    [Fact(DisplayName = "Cohesion Test [Sql] - Parameterized planning bounds allocation while reconsidering join order")]
    private Task ExecuteAsync_ParameterizedJoin_ShouldBoundPlanning()
        => CheckPlanningAsync(8, clique: false, parameterized: true);

    private async Task CheckPlanningAsync(int count, bool clique, bool parameterized)
    {
        // Arrange. Same relation, edges and data as SqlGreedyJoinSearchTests.
        await using var engine = SqlDatabaseEngine.Create("cache-cost", new());
        var database = await engine.CreateDatabaseAsync("app", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await session.ExecuteAsync("CREATE TABLE t(id INT PRIMARY KEY,k INT)", cancellationToken: CancellationToken.None);
        await session.ExecuteAsync("INSERT INTO t VALUES(1,1)", cancellationToken: CancellationToken.None);
        string from = string.Join(" CROSS JOIN ", Enumerable.Range(0, count).Select(i => $"t r{i}"));
        var edges = from right in Enumerable.Range(1, count - 1)
                    from left in Enumerable.Range(clique ? 0 : right - 1, clique ? right : 1)
                    select $"r{left}.k=r{right}.k";
        string sql = "SELECT r0.id FROM " + from + " WHERE " + string.Join(" AND ", edges);
        Dictionary<string, object?>? parameters = null;
        if (parameterized)
        {
            sql += " AND r0.id=@id";
            parameters = new() { ["id"] = 1 };
        }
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
            _output.WriteLine($"relations={count} clique={clique} parameterized={parameterized} cold={cold} warm={warm} probes={probes} weight={cache.Weight}");
            if (parameterized)
            {
                warm.ShouldBeLessThan(cold);
                warm.ShouldBeLessThanOrEqualTo(980_488);
                return;
            }
            cold.ShouldBeLessThanOrEqualTo(count == 64 ? 5_730_528 : clique ? 2_267_096 : 1_002_344);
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
                states.ShouldBe(warm && !parameterized ? 0 : count == 64 ? 127 : 255);
                work.ShouldBe(warm && !parameterized ? 0 : count == 64 ? 6111 : 6050);
                pairs.ShouldBe(!warm && count == 64 ? 5985 : 0);
                if (round > 0) { minimum = Math.Min(minimum, sample); }
            }
            return minimum;
        }
    }
}
#endif
