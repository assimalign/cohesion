using System.IO;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Sql.Internal;

namespace Assimalign.Cohesion.Database.Sql.Tests;

public sealed partial class SqlSortSpillConformanceTests
{
    [Theory(DisplayName = "Cohesion Test [Sql] - Window cache follows reached definitions and overload resolution (#1871)")]
    [InlineData("direct")]
    [InlineData("transitive")]
    [InlineData("overload")]
    [InlineData("domain")]
    public async Task ExecuteAsync_WindowBinding_ShouldInvalidateOnDependencyChange(string kind)
    {
        // Arrange
        await using var engine = await CreateWindowAsync("window-binding", 262144);
        await using var session = await (await engine.CreateDatabaseAsync("db")).CreateSessionAsync();
        session.Database.Catalog.ForceRowWindowsForTest = true;
        await Seed(session);
        const string safe = "CREATE OR REPLACE FUNCTION leaf(x INT) RETURNS INT IMMUTABLE RETURN x";
        const string unsafeBody = "CREATE OR REPLACE FUNCTION leaf(x INT) RETURNS INT IMMUTABLE RETURN watched(CAST(x AS TEXT))";
        const string overload = "CREATE FUNCTION choose_id(x INT,y TEXT) RETURNS INT IMMUTABLE RETURN x";
        const string domain = "CREATE DOMAIN watched_int AS INT";
        await session.ExecuteAsync("CREATE FUNCTION watched(s TEXT) RETURNS INT IMMUTABLE RETURN 1");
        await session.ExecuteAsync(safe);
        if (kind == "transitive") { await session.ExecuteAsync("CREATE FUNCTION wrap(x INT) RETURNS INT IMMUTABLE RETURN leaf(x)"); }
        if (kind == "overload") { await session.ExecuteAsync("CREATE FUNCTION choose_id(x BIGINT,y INT) RETURNS INT IMMUTABLE RETURN 1"); }
        if (kind == "domain") { await session.ExecuteAsync(domain); }
        string value = kind switch
        {
            "transitive" => "wrap(id)",
            "overload" => "choose_id(id,NULL)",
            "domain" => "CAST(id AS watched_int)",
            _ => "leaf(id)",
        };
        string sql = "SELECT " + value + "," + rank + " FROM t";
        bool? hit = null;
        session.Database.PlanCache.Planned = (_, reused) => hit = reused;
        try
        {
            // Act and assert each publication on the very next execution.
            await CheckAsync(false, true);
            await CheckAsync(true, true);
            await session.ExecuteAsync("CREATE FUNCTION unused(s TEXT) RETURNS INT IMMUTABLE RETURN 0");
            await CheckAsync(true, true);
            await session.ExecuteAsync("CREATE OR REPLACE FUNCTION unused(s TEXT) RETURNS INT IMMUTABLE RETURN 1");
            await CheckAsync(true, true);
            await session.ExecuteAsync("DROP FUNCTION unused(TEXT)");
            await CheckAsync(true, true);
            await session.ExecuteAsync("CREATE DOMAIN unused_domain AS INT CHECK(VALUE>0)");
            await CheckAsync(true, true);

            if (kind == "domain") { await session.ExecuteAsync("DROP DOMAIN watched_int"); }
            await session.ExecuteAsync(kind switch
            {
                "domain" => domain + " CHECK(VALUE>=0)",
                "overload" => overload,
                _ => unsafeBody,
            });
            await CheckAsync(false, false);
            await CheckAsync(true, false);

            if (kind == "domain") { await session.ExecuteAsync("DROP DOMAIN watched_int"); }
            await session.ExecuteAsync(kind switch
            {
                "domain" => domain,
                "overload" => "DROP FUNCTION choose_id(INT,TEXT)",
                _ => safe,
            });
            await CheckAsync(false, true);
            await CheckAsync(true, true);
        }
        finally { session.Database.PlanCache.Planned = null; }

        async Task CheckAsync(bool reused, bool spills)
        {
            hit = null;
            if (spills)
            {
                await using var rows = (DatabaseResultSet)await session.ExecuteAsync(sql);
                (await Rows(rows)).Length.ShouldBe(4000);
            }
            else { (await RefusalAsync(session, sql)).ShouldBe("CS05079"); }
            hit.ShouldBe(reused);
            ((SqlHashSpillMetrics.For(session.LastStatementMetrics!)?.Runs ?? 0) > 0).ShouldBe(spills);
        }
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Fitting window hits use the bound decision without catalog walks (#1871)")]
    public async Task ExecuteAsync_FittingWindow_ShouldReuseEligibility()
    {
        // Arrange
        var builder = SqlDatabaseEngine.CreateBuilder("window-catalog");
        builder.Options.TempDirectory = Path.Combine(_root, "catalog");
        builder.Options.StatementMemoryBudget = 8388608;
        builder.Functions.Add(SqlScalarFunction.Create("observe_text", static (string value) => value.Length));
        builder.Types.AddCast(SqlCast.Create<bool, int>(SqlType.Boolean, SqlType.Integer,
            static value => value ? 1 : 0, SqlCastContext.Assignment));
        await using var engine = await builder.BuildAsync();
        await using var session = await (await engine.CreateDatabaseAsync("db")).CreateSessionAsync();
        await Seed(session);
        int walks = 0, hits = 0;
        engine.Functions.Enumerating = engine.Types.Enumerating = () => walks++;
        session.Database.PlanCache.Planned = (_, hit) => { if (hit) { hits++; } };
        try
        {
            // Act
            for (int i = 0; i < 3; i++)
            {
                await using var result = (DatabaseResultSet)await session.ExecuteAsync(windowQuery);
                (await Rows(result)).Length.ShouldBe(4000);
            }

            // Assert
            hits.ShouldBe(2);
            walks.ShouldBe(0);
        }
        finally
        {
            session.Database.PlanCache.Planned = null;
            engine.Functions.Enumerating = engine.Types.Enumerating = null;
        }
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Unused numeric SQL functions allow indexed and unpartitioned spill (#1871)")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExecuteAsync_UnusedNumericSqlFunction_ShouldSpill(bool partitioned)
    {
        // Arrange
        string sql = partitioned
            ? "SELECT id,LENGTH(pad),ROW_NUMBER() OVER(PARTITION BY p ORDER BY id) AS n FROM t"
            : UnpartitionedQuery(0);
        var fitted = await ProbeWindowPartitionAsync(21, 16777216, 0, sql);

        // Act
        var spilled = await ProbeWindowPartitionAsync(21, partitionGrant, partitionTempQuota, sql);

        // Assert
        fitted.Code.ShouldBe("ok");
        spilled.Code.ShouldBe("ok", spilled.Message);
        spilled.Digest.ShouldBe(fitted.Digest);
        spilled.Spill.ShouldBeGreaterThan(0);
    }
}
