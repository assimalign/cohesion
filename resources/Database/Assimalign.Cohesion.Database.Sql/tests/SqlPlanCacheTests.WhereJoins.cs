using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Sql.Internal;

namespace Assimalign.Cohesion.Database.Sql.Tests;

public sealed partial class SqlPlanCacheTests
{
    /// <summary>
    /// Runs a join whose conditions stand in WHERE with other values in its output. The order that the search found stays while a
    /// large table keeps about its size. When a small one grows or a large one doubles, the tables are searched again.
    /// </summary>
    /// <returns>A task representing the test.</returns>
    [Fact(DisplayName = "Cohesion Test [Sql] - A cached WHERE join keeps its order until the size of a table changes much")]
    public async Task ExecuteAsync_WhereJoin_ShouldSearchAgainWhenASizeChangesMuch()
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("cache-where-join", new());
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await ExecuteAsync(session, "CREATE TABLE large(id INT PRIMARY KEY, half INT)",
            "INSERT INTO large SELECT n, MOD(n, 1500) + 1 FROM GENERATE_SERIES(1, 100) AS g(n)",
            "CREATE TABLE half(id INT PRIMARY KEY, small INT)", "INSERT INTO half SELECT n, n FROM GENERATE_SERIES(1, 1500) AS g(n)",
            "CREATE TABLE small(id INT PRIMARY KEY)", "INSERT INTO small SELECT n FROM GENERATE_SERIES(1, 40) AS g(n)");
        const string sql = "SELECT @p AS p, large.id, half.id FROM large, half, small WHERE large.half = half.id AND half.small = small.id";
        var runs = new List<(int Rows, bool IsKept, string Orders)>();
        var hits = new List<bool>();
        var orders = new List<string>();
        database.PlanCache.Planned = (_, hit) => hits.Add(hit);
        SqlPlanExecutor.JoinSearchCompleted = search => orders.Add(search.ChosenOrder);
        try
        {
            // Act: the same tables twice, then the first one grows from 100 to 3,000 rows, then to 3,500 and then to 7,500.
            await RunAsync(1);
            await RunAsync(2);
            await GrowAsync(101, 3000);
            await RunAsync(3);
            await RunAsync(4);
            await GrowAsync(3001, 3500);
            await RunAsync(5);
            await GrowAsync(3501, 7500);
            await RunAsync(6);
            await RunAsync(7);
        }
        finally
        {
            SqlPlanExecutor.JoinSearchCompleted = null;
            database.PlanCache.Planned = null;
        }

        // Assert
        runs.ShouldBe([
            (39, false, "((large,half),small)"), (39, true, ""),
            (80, false, "((half,small),large)"), (80, true, ""), (119, true, ""),
            (200, false, "((half,small),large)"), (200, true, ""),
        ]);

        async Task GrowAsync(int first, int last)
            => await session.ExecuteAsync($"INSERT INTO large SELECT n, MOD(n, 1500) + 1 FROM GENERATE_SERIES({first}, {last}) AS g(n)");

        async Task RunAsync(int value)
        {
            hits.Clear();
            orders.Clear();
            var read = await ReadAsync(session, sql, new Dictionary<string, object?> { ["p"] = value });
            read.Rows.All(row => row[0] is int output && output == value).ShouldBeTrue();
            runs.Add((read.Rows.Count, hits.ShouldHaveSingleItem(), string.Join(' ', orders)));
        }
    }
}
