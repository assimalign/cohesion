using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Sql.Client;
using Assimalign.Cohesion.Database.Sql.Client.Tests;
using Assimalign.Cohesion.Database.Sql.Internal;

namespace Assimalign.Cohesion.Database.Sql.Tests;

public sealed partial class SqlPlanCacheTests
{
    [Theory(DisplayName = "Cohesion Test [Sql] - Both plan cache caps hold independently during eviction (#1780)")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExecuteAsync_DistinctTexts_ShouldRespectBothLimits(bool large)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("cache-pressure", new());
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        var cache = database.PlanCache;

        // Act
        for (int i = 0; i < (large ? 512 : 1024); i++)
        {
            string sql = $"SELECT {i} AS n";
            if (large) { sql = sql.PadRight(SqlPlanCache.TextLimit); }
            var result = await ReadAsync(session, sql);
            Convert.ToInt32(result.Rows.Single()[0]).ShouldBe(i);
            cache.Count.ShouldBeInRange(1, SqlPlanCache.EntryLimit);
            cache.Weight.ShouldBeInRange(1, SqlPlanCache.WeightLimit);
        }

        // Assert
        if (large)
        {
            cache.Count.ShouldBeLessThan(SqlPlanCache.EntryLimit);
            cache.Weight.ShouldBeGreaterThan(SqlPlanCache.WeightLimit * 9 / 10);
        }
        else { cache.Count.ShouldBe(SqlPlanCache.EntryLimit); }
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Overlong text and oversized plans are never retained (#1780)")]
    public async Task ExecuteAsync_Oversized_ShouldBypass()
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("cache-oversize", new());
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        string sql = "SELECT 1".PadRight(SqlPlanCache.TextLimit + 1);
        string wide = "SELECT 1 WHERE " + string.Join(" OR ", Enumerable.Repeat("1=1", 4200));
        wide.Length.ShouldBeLessThan(SqlPlanCache.TextLimit);

        // Act
        foreach (string text in new[] { sql, wide })
        {
            var actual = await ReadAsync(session, text);
            actual.Status.ShouldBe(DatabaseResultStatus.Success);
            actual.Compare(await ReferenceAsync(session, text));
        }

        // Assert
        database.PlanCache.Count.ShouldBe(0);
        database.PlanCache.Weight.ShouldBe(0);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - A repeated statement outlives the texts that run once")]
    public async Task ExecuteAsync_TextsThatRunOnce_ShouldKeepTheRepeatedOne()
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("cache-repeated", new());
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        const string sql = "SELECT 'repeated' AS n";
        await WarmAsync(session, sql);
        int hits = 0;
        const int rounds = 4 * SqlPlanCache.EntryLimit;

        // Act
        database.PlanCache.Planned = (_, hit) => hits += hit ? 1 : 0;
        for (int i = 0; i < rounds; i++)
        {
            await ReadAsync(session, $"SELECT {i} AS n");
            await ReadAsync(session, sql);
        }

        // Assert
        hits.ShouldBe(rounds);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Distinct literals in a shared bucket keep their exact statement identities (#1780)")]
    public async Task ExecuteAsync_FullText_ShouldDisambiguateBucket()
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("cache-text", new());
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        // Nine statements force a shared bucket but fit even in one bucket.
        string[] queries = Enumerable.Range(1, 9).Select(i => $"SELECT '{i}' AS value").ToArray();

        // Act
        foreach (string sql in queries) { await WarmAsync(session, sql); }

        // Assert
        foreach (string sql in queries) { (await ReadAsync(session, sql)).Compare(await ReferenceAsync(session, sql)); }
        database.PlanCache.Count.ShouldBe(queries.Length);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Caller-owned typed requests cannot take or seed a text entry (#1780)")]
    public async Task ExecuteAsync_CallerOwnedTree_ShouldBypass()
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("cache-typed", new());
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        const string sql = "SELECT 1 AS n";
        var request = SqlQueryRequest.FromSql(sql);
        await using (var first = (DatabaseResultSet)await session.ExecuteAsync(request, CancellationToken.None))
        { first.Status.ShouldBe(DatabaseResultStatus.Success); }
        database.PlanCache.Count.ShouldBe(0);
        await WarmAsync(session, sql);
        bool observed = false;
        database.PlanCache.BeforeValidation = () => observed = true;

        // Act
        await using var second = (DatabaseResultSet)await session.ExecuteAsync(request, CancellationToken.None);

        // Assert
        second.Status.ShouldBe(DatabaseResultStatus.Success);
        observed.ShouldBeFalse();
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - A retired function environment cannot populate a new generation (#1780)")]
    public async Task ExecuteAsync_NewEnvironment_ShouldMiss()
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("cache-environment", new());
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await ExecuteAsync(session, "CREATE FUNCTION advance(p INT) RETURNS INT RETURN p+1");
        const string sql = "SELECT 1 AS n";
        await WarmAsync(session, sql);
        await using var publisher = await database.CreateSessionAsync(CancellationToken.None);
        var before = database.Catalog.BindingGeneration;
        bool cached = false;
        database.PlanCache.Planned = (_, _) => cached = true;
        SqlQueryExecutor.BeforePlan = _ =>
        {
            SqlQueryExecutor.BeforePlan = null;
            ExecuteAsync(publisher, "CREATE OR REPLACE FUNCTION advance(p INT) RETURNS INT RETURN p+2")
                .GetAwaiter().GetResult();
        };

        // Act
        Outcome held;
        try { held = await ReadAsync(session, sql); }
        finally
        {
            SqlQueryExecutor.BeforePlan = null;
            database.PlanCache.Planned = null;
        }

        // Assert
        cached.ShouldBeFalse();
        database.Catalog.BindingGeneration.ShouldNotBe(before);
        held.Status.ShouldBe(DatabaseResultStatus.Success);
        held.Compare(await CheckChangeAsync(session, sql));
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Wire execution shares templates with embedded queries and binds new values (#1780)")]
    public async Task QueryAsync_WireParameters_ShouldUseNewValues()
    {
        // Arrange
        await using var harness = await SqlClientTestHarness.StartAsync();
        var token = SqlClientTestHarness.Timeout(30);
        var database = await harness.Engine.OpenDatabaseAsync(SqlClientTestHarness.DatabaseName, token);
        await using var session = await database.CreateSessionAsync(token);
        await using var connection = await harness.Client.ConnectAsync(token);
        const string sql = "SELECT @p AS x,id FROM users WHERE id=@id";
        var hits = new List<bool>();
        database.PlanCache.Planned = (_, hit) => hits.Add(hit);

        // Act
        for (int i = 1; i <= 2; i++)
        {
            var command = new SqlCommand(sql).WithParameter("p", i).WithParameter("id", i);
            var row = (await connection.QueryAsync(command, token)).ShouldHaveSingleItem();
            row[0].ShouldBe(i);
            row[1].ShouldBe(i);
        }
        var result = await ReadAsync(session, sql, new Dictionary<string, object?> { ["p"] = 3, ["id"] = 1 }, token);

        // Assert
        result.Rows.Single().ShouldBe(new object?[] { 3, 1 });
        hits.ShouldBe([false, true, true]);
    }
}
