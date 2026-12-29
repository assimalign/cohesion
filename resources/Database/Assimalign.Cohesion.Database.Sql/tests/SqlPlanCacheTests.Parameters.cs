using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Indexing;
using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Tests;

public sealed partial class SqlPlanCacheTests
{
    [Theory(DisplayName = "Cohesion Test [Sql] - Every parameter position hits with the same result and physical decisions as fresh binding")]
    [InlineData("SELECT @p AS x,@p AS y")]
    [InlineData("SELECT @p,@q,@r")]
    [InlineData("SELECT @p+1")]
    [InlineData("SELECT DISTINCT @p,v FROM t")]
    [InlineData("SELECT id FROM t WHERE id=@p")]
    [InlineData("SELECT id FROM floats WHERE v=@p")]
    [InlineData("SELECT v,SUM(id+@p) FROM t GROUP BY v ORDER BY v")]
    [InlineData("SELECT id FROM t WHERE k=@p ORDER BY id")]
    [InlineData("SELECT @p AS supplied,id FROM t WHERE id=@p")]
    [InlineData("SELECT @p AS supplied,id FROM t WHERE @p=id ORDER BY supplied")]
    [InlineData("SELECT id FROM t WHERE id>=@p AND v<>@p ORDER BY id")]
    [InlineData("SELECT id FROM t WHERE id>@p AND id>=@q AND id<@r ORDER BY id")]
    [InlineData("SELECT id FROM t WHERE v=@p AND k>=@q AND k<=@r ORDER BY k,id")]
    [InlineData("SELECT id FROM t WHERE id BETWEEN @p AND @q ORDER BY id")]
    [InlineData("SELECT id FROM t WHERE id IN (@p,@q,4) AND v IS NOT NULL ORDER BY id")]
    [InlineData("SELECT id FROM t WHERE v IS DISTINCT FROM @p ORDER BY id")]
    [InlineData("SELECT id FROM t WHERE k=@p OR (v=@q AND id<>1) ORDER BY id")]
    [InlineData("SELECT a.id,b.id FROM t a JOIN t b ON b.id=a.k AND b.v=@p WHERE a.id>=@q ORDER BY a.id")]
    [InlineData("SELECT a.id,b.id FROM t a JOIN t b ON b.id=a.k AND b.v=@p ORDER BY a.id")]
    [InlineData("SELECT a.id,b.id FROM t a LEFT JOIN t b ON b.id=a.k AND b.v=@p WHERE a.id>=@q ORDER BY a.id")]
    [InlineData("SELECT a.id,b.id,c.id FROM t a,t b JOIN t c ON b.k=c.id AND c.v=@p WHERE a.id=b.id ORDER BY a.id")]
    [InlineData("SELECT a.id FROM t a,t b,t c WHERE a.id=b.id AND b.id=c.id AND a.id=@p")]
    [InlineData("SELECT a.*,b.* FROM t a CROSS JOIN t b WHERE a.v=@p AND b.id=@q ORDER BY a.id")]
    [InlineData("SELECT id FROM t ORDER BY @p,id")]
    [InlineData("SELECT id FROM t ORDER BY id*@p,id")]
    [InlineData("SELECT id FROM t WHERE @p IS NULL OR v=@p ORDER BY id")]
    [InlineData("SELECT @p AS supplied,id FROM t ORDER BY supplied,id")]
    [InlineData("SELECT DISTINCT v FROM t WHERE id>=@p ORDER BY v")]
    [InlineData("SELECT id FROM t WHERE v>=@p ORDER BY id LIMIT 2 OFFSET 1")]
    [InlineData("SELECT id FROM t ORDER BY id LIMIT @p OFFSET @q")]
    [InlineData("SELECT id FROM t ORDER BY id LIMIT @p")]
    [InlineData("SELECT v,COUNT(*),SUM(id),MIN(k),MAX(k) FROM t WHERE id>=@p GROUP BY v HAVING COUNT(*)>=@q ORDER BY v")]
    [InlineData("SELECT COUNT(*) FROM t HAVING COUNT(*)>@p")]
    [InlineData("SELECT a.v,COUNT(DISTINCT b.id) FROM t a LEFT JOIN t b ON b.id=a.k AND b.v=@p GROUP BY a.v HAVING COUNT(*)>=@q ORDER BY a.v")]
    [InlineData("SELECT id+@p,k*2 FROM t WHERE v+1>=@q ORDER BY id")]
    [InlineData("SELECT -v,TRIM(s)||s FROM t WHERE k>=@p ORDER BY id")]
    [InlineData("SELECT ABS(@p) AS v FROM t ORDER BY id")]
    [InlineData("SELECT ABS(@p),ABS(v-2),UPPER(s),LOWER(s) FROM t WHERE LENGTH(s)>=@q ORDER BY id")]
    [InlineData("SELECT id FROM t WHERE ABS(v-2)>=@p AND id=ABS(@q) ORDER BY id")]
    [InlineData("SELECT * FROM generated WHERE g>=@p ORDER BY g")]
    [InlineData("SELECT a.g,b.id FROM generated a LEFT JOIN t b ON a.g=b.id AND b.v=@p ORDER BY a.g")]
    [InlineData("SELECT id FROM filtered WHERE v=@p AND id>=@q ORDER BY id")]
    [InlineData("SELECT id FROM filtered WHERE v=1 AND id>=@p")]
    [InlineData("SELECT id FROM filtered WHERE v=ABS(@p) AND id>=@q ORDER BY id")]
    [InlineData("SELECT a.id FROM t a JOIN filtered b ON a.id=b.id AND b.v=1 WHERE a.id>=@p ORDER BY a.id")]
    private async Task ExecuteAsync_ParameterMatrix_ShouldSpecializeOnEveryHit(string sql)
    {
        await using var engine = SqlDatabaseEngine.Create("cache-matrix", new());
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await ExecuteAsync(session, "CREATE TABLE t(id INT PRIMARY KEY,v INT,k INT,s TEXT)",
            "CREATE INDEX by_vk ON t(v,k)",
            "INSERT INTO t VALUES (1,1,2,'Aa'),(2,1,3,'b'),(3,2,1,'ccc'),(4,NULL,3,NULL)",
            "CREATE TABLE floats(id INT,v DOUBLE PRECISION)", "CREATE INDEX ix ON floats(v)",
            "INSERT INTO floats VALUES (1,1),(2,0),(3,2)",
            "CREATE TABLE generated(id INT, g INT GENERATED ALWAYS AS (id+1) VIRTUAL)",
            "INSERT INTO generated(id) VALUES (1),(2),(3)",
            "CREATE TABLE filtered(id INT,v INT)", "CREATE INDEX partial_id ON filtered(id) WHERE v=1",
            "INSERT INTO filtered VALUES (1,1),(2,1),(3,2)");
        var parameters = new Dictionary<string, object?> { ["p"] = 1 };
        if (sql.Contains("@q", StringComparison.Ordinal)) { parameters["q"] = 1; }
        if (sql.Contains("@r", StringComparison.Ordinal)) { parameters["r"] = 3; }
        object?[] samples = [1, 2, null, int.MinValue, int.MaxValue, 17, 2L, long.MinValue, long.MaxValue];
        if (sql.Contains("floats", StringComparison.Ordinal)) { samples = [.. samples, 1d, 0d, -0d, double.MinValue, double.MaxValue]; }
        if (sql.Contains("id>@p", StringComparison.Ordinal)) { samples = [.. samples, 1m, 1.5m, 2.5m]; }
        var hits = new List<bool>();
        var probes = new List<BTreeRangeCount>();
        var searches = new List<(string Order, double Cost)>();
        database.PlanCache.Planned = (_, hit) => hits.Add(hit);
        SqlIndexSeekPath? seek = null;
        SqlQueryExecutor.AfterPlan = (_, plan) => seek = (plan as SqlSelectPlan)?.Access as SqlIndexSeekPath;
        SqlPlanExecutor.CostProbeCompleted = probes.Add;
        SqlPlanExecutor.JoinSearchCompleted = plan => searches.Add((plan.ChosenOrder, plan.SearchCost));
        try
        {
            foreach (string name in parameters.Keys.ToArray())
            {
                var initial = parameters[name];
                foreach (var sample in samples)
                {
                    parameters[name] = sample;
                    hits.Clear();
                    var first = await RunAsync(false);
                    var second = await RunAsync(false);
                    var reference = await RunAsync(true);
                    if (sample is 1) { reference.Result.Status.ShouldBe(DatabaseResultStatus.Success, sql); }
                    if (reference.Result.Status == DatabaseResultStatus.Error) { reference.Result.Codes.ShouldNotBeEmpty(); }
                    foreach (var actual in new[] { first, second })
                    {
                        actual.Result.Compare(reference.Result);
                        actual.Path.ShouldBe(reference.Path, sql);
                        // Coverage and residual checks can hide a weaker range.
                        // Compare the bound path before costing replaces it.
                        (actual.Seek?.Index.Name).ShouldBe(reference.Seek?.Index.Name, sql);
                        (actual.Seek?.Keys.Point?.ToArray()).ShouldBe(reference.Seek?.Keys.Point?.ToArray(), sql);
                        (actual.Seek?.Keys.Ranges?.Select(range => range.Physical()).ToArray())
                            .ShouldBe(reference.Seek?.Keys.Ranges?.Select(range => range.Physical()).ToArray(), sql);
                        if (reference.Seek is { } expected)
                        { SqlPlanner.DescribeKeys(actual.Seek!).ShouldBe(SqlPlanner.DescribeKeys(expected), sql); }
                        actual.Probes.ShouldBe(reference.Probes, sql);
                        actual.Searches.ShouldBe(reference.Searches, sql);
                    }
                    hits.Count.ShouldBe(2, $"{sql} {name}={sample}");
                    hits[1].ShouldBeTrue(sql);
                    if (sample is 2 or int.MinValue or int.MaxValue or 17 or long.MinValue or long.MaxValue)
                    { hits[0].ShouldBeTrue(sql); }
                }
                parameters[name] = initial;
            }
        }
        finally
        {
            SqlQueryExecutor.AfterPlan = null;
            SqlPlanExecutor.CostProbeCompleted = null;
            SqlPlanExecutor.JoinSearchCompleted = null;
            database.PlanCache.Planned = null;
        }

        async Task<(Outcome Result, string Path, SqlIndexSeekPath? Seek, BTreeRangeCount[] Probes, (string, double)[] Searches)> RunAsync(bool fresh)
        {
            seek = null;
            probes.Clear();
            searches.Clear();
            var result = fresh ? await ReferenceAsync(session, sql, parameters) : await ReadAsync(session, sql, parameters);
            return (result, session.LastStatementMetrics!.AccessPath, seek, probes.ToArray(), searches.ToArray());
        }
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - A published comparison has an empty slot and shares bound column ordinals")]
    private async Task ExecuteAsync_CachedPredicate_ShouldKeepOnlyStructure()
    {
        await using var engine = SqlDatabaseEngine.Create("cache-template", new());
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await ExecuteAsync(session, "CREATE TABLE t(id INT PRIMARY KEY,v INT)", "INSERT INTO t VALUES(1,1),(2,2)");
        const string sql = "SELECT v FROM t WHERE id=@p";
        var args = new Dictionary<string, object?> { ["p"] = 1 };
        await ReadAsync(session, sql, args);
        var key = new SqlPlanCache.Key(sql, [new("p", DatabaseType.Int32)], database.Catalog.BindingGeneration,
            database.Definitions.Functions);
        var entry = database.PlanCache.Find(key).ShouldNotBeNull();
        entry.Plan.ShouldBeNull();
        var source = entry.Source.ShouldNotBeNull();
        var predicate = source.Comparisons.ShouldBeOfType<SqlBoundBinary>();
        predicate.Right.ShouldBeOfType<SqlBoundParameter>().Value.ShouldBeNull();
        database.PlanCache.Planned = (plan, hit) =>
        {
            hit.ShouldBeTrue();
            var select = (SqlSelectPlan)plan;
            select.Projections.ShouldBeSameAs(source.Projections);
            var rebound = select.Where.ShouldBeOfType<SqlBoundBinary>();
            rebound.Left.ShouldBeSameAs(predicate.Left);
            rebound.Right.ShouldBeOfType<SqlBoundParameter>().Value.ShouldBe(2);
        };
        args["p"] = 2;
        (await ReadAsync(session, sql, args)).Rows.Single()[0].ShouldBe(2);
        predicate.Right.ShouldBeOfType<SqlBoundParameter>().Value.ShouldBeNull();
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Window size changes ordered access on a hit")]
    private async Task ExecuteAsync_RowCounts_ShouldReconsiderOrderedAccess()
    {
        await using var engine = SqlDatabaseEngine.Create("cache-ordered", new());
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await ExecuteAsync(session, "CREATE TABLE t(id INT,k INT)", "CREATE INDEX ix ON t(k)",
            "INSERT INTO t VALUES " + string.Join(',', Enumerable.Range(1, 80).Select(i => $"({i},{81-i})")));
        const string sql = "SELECT id FROM t ORDER BY k ASC NULLS FIRST LIMIT @p OFFSET @q";
        var hits = new List<bool>();
        database.PlanCache.Planned = (_, hit) => hits.Add(hit);
        foreach (var (limit, offset, expected) in new[] { (2, 1, "ordered:ix:forward"), (80, 1, "scan"), (2, 75, "scan"), (2, 1, "ordered:ix:forward") })
        {
            var args = new Dictionary<string, object?> { ["p"] = limit, ["q"] = offset };
            var actual = await ReadAsync(session, sql, args);
            session.LastStatementMetrics!.AccessPath.ShouldBe(expected);
            actual.Compare(await ReferenceAsync(session, sql, args));
            session.LastStatementMetrics!.AccessPath.ShouldBe(expected);
        }
        hits.ShouldBe([false, true, true, true]);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - CHAR comparison and coercion use the current string on every execution")]
    private async Task ExecuteAsync_CharacterParameter_ShouldBindEachComparand()
    {
        await using var engine = SqlDatabaseEngine.Create("cache-character", new());
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await ExecuteAsync(session, "CREATE TABLE t(k CHAR(3) PRIMARY KEY,id INT)", "INSERT INTO t VALUES ('a',1),('b',2)");
        const string sql = "SELECT id FROM t WHERE k=@p";
        var hits = new List<bool>();
        database.PlanCache.Planned = (_, hit) => hits.Add(hit);
        foreach (var value in new object?[] { "a", "b ", null, "", "zzz", "unrepresentable", 1 })
        {
            var args = new Dictionary<string, object?> { ["p"] = value };
            var first = await ReadAsync(session, sql, args);
            var second = await ReadAsync(session, sql, args);
            var expected = await ReferenceAsync(session, sql, args);
            first.Compare(expected);
            second.Compare(expected);
            hits[^1].ShouldBeTrue();
        }
        hits.Count.ShouldBe(14);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Each normalized name, position and type participates in cache lookup")]
    private async Task ExecuteAsync_ParameterSignature_ShouldMatchEveryPosition()
    {
        await using var engine = SqlDatabaseEngine.Create("cache-signature", new());
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        const string sql = "SELECT @a,@b,@c";
        var hits = new List<bool>();
        database.PlanCache.Planned = (_, hit) => hits.Add(hit);
        await CheckAsync(new() { ["a"] = 1, ["b"] = 2, ["c"] = 3 });
        await CheckAsync(new() { ["$a"] = 2, ["@b"] = 3, ["c"] = 4 });
        await CheckAsync(new() { ["a"] = 2, ["c"] = 3, ["b"] = 4 });
        await CheckAsync(new() { ["a"] = 1, ["b"] = 2L, ["c"] = 3 });
        await CheckAsync(new() { ["a"] = 1, ["b"] = 2, ["c"] = null });
        await CheckAsync(new() { ["a"] = 1, ["b"] = 2, ["c"] = null, ["extra"] = null });
        await CheckAsync(new() { ["a"] = 1, ["b"] = 2, ["c"] = null, ["EXTRA"] = null });
        await CheckAsync(new() { ["a"] = 1, ["b"] = 2, ["c"] = null });
        hits.ShouldBe([false, true, false, false, false, false, false, true]);
        // A missing reference reports the same error even after a bound NULL.
        var missing = new Dictionary<string, object?> { ["a"] = 1, ["b"] = 2 };
        var error = await ReadAsync(session, sql, missing);
        error.Status.ShouldBe(DatabaseResultStatus.Error);
        error.Compare(await ReferenceAsync(session, sql, missing));

        async Task CheckAsync(Dictionary<string, object?> args)
            => (await ReadAsync(session, sql, args)).Compare(await ReferenceAsync(session, sql, args));
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - A cached join can change order with the supplied restriction")]
    private async Task ExecuteAsync_JoinSkew_ShouldSearchAgain()
    {
        await using var engine = SqlDatabaseEngine.Create("cache-join-skew", new());
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await ExecuteAsync(session, "CREATE TABLE a(i INT PRIMARY KEY)", "INSERT INTO a VALUES(1)",
            "CREATE TABLE b(i INT)", "CREATE INDEX by_i ON b(i)",
            "INSERT INTO b VALUES (1)," + string.Join(',', Enumerable.Repeat("(2)", 40)),
            "CREATE TABLE c(i INT PRIMARY KEY)", "INSERT INTO c VALUES(1),(2),(3),(4)");
        const string sql = "SELECT a.i,b.i,c.i FROM a,b,c WHERE b.i=@p";
        var hits = new List<bool>();
        var orders = new List<string>();
        database.PlanCache.Planned = (plan, hit) =>
        {
            var choice = ((SqlJoinPlan)plan).Inputs[1].Access;
            // Both parameter values are covered. The fan-out still changes the order.
            choice.ShouldBeOfType<SqlIndexSeekPath>().Index.Name.ShouldBe("by_i");
            hits.Add(hit);
        };
        SqlPlanExecutor.JoinSearchCompleted = search => orders.Add(search.ChosenOrder);
        try
        {
            foreach (int value in new[] { 1, 2 })
            {
                var args = new Dictionary<string, object?> { ["p"] = value };
                var actual = await ReadAsync(session, sql, args);
                actual.Compare(await ReferenceAsync(session, sql, args));
                actual.Rows.Count.ShouldBe(value == 1 ? 4 : 160);
            }
            hits.ShouldBe([false, true]);
            orders.Count.ShouldBe(4);
            orders[0].ShouldBe(orders[1]);
            orders[2].ShouldBe(orders[3]);
            orders[0].ShouldNotBe(orders[2]);
        }
        finally { SqlPlanExecutor.JoinSearchCompleted = null; }
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Inferred restrictions and all three seek keys use the current parameter")]
    private async Task ExecuteAsync_TransitiveEquality_ShouldRebuildEveryInput()
    {
        await using var engine = SqlDatabaseEngine.Create("cache-inference", new());
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await ExecuteAsync(session, "CREATE TABLE t(id INT PRIMARY KEY)", "INSERT INTO t VALUES (1),(2)");
        const string sql = "SELECT a.id FROM t a JOIN t b ON a.id=b.id JOIN t c ON b.id=c.id WHERE a.id=@p";
        var hits = new List<bool>();
        SqlJoinPlan? ready = null;
        database.PlanCache.Planned = (plan, hit) => { ready = (SqlJoinPlan)plan; hits.Add(hit); };
        foreach (int value in new[] { 1, 2 })
        {
            var args = new Dictionary<string, object?> { ["p"] = value };
            var actual = await ReadAsync(session, sql, args);
            actual.Compare(await ReferenceAsync(session, sql, args));
            actual.Rows.Single()[0].ShouldBe(value);
            foreach (var input in ready!.Inputs)
            {
                input.Access.ShouldBeOfType<SqlIndexSeekPath>().Keys.Point!.Single().ShouldBe(value);
                input.Filter.ShouldNotBeNull();
            }
        }
        hits.ShouldBe([false, true]);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - A parameter cannot replace the literal proof of partial-index membership")]
    private async Task ExecuteAsync_PartialProof_ShouldKeepLiteralWitness()
    {
        await using var engine = SqlDatabaseEngine.Create("cache-partial", new());
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await ExecuteAsync(session, "CREATE TABLE t(id INT,v INT)", "CREATE INDEX part ON t(id) WHERE v=1",
            "INSERT INTO t VALUES(1,1),(2,2),(3,1)");
        var hits = new List<bool>();
        SqlAccessPath? access = null;
        database.PlanCache.Planned = (plan, hit) => { access = ((SqlSelectPlan)plan).Access; hits.Add(hit); };
        foreach (var literal in new[] { false, true })
        {
            string sql = "SELECT id,v FROM t WHERE id>=@p AND v=" + (literal ? "1" : "@p");
            foreach (int value in new[] { 1, 2 })
            {
                var args = new Dictionary<string, object?> { ["p"] = value };
                (await ReadAsync(session, sql, args)).Compare(await ReferenceAsync(session, sql, args));
                if (literal)
                {
                    var seek = access.ShouldBeOfType<SqlPartialIndexSeekPath>();
                    seek.Index.Name.ShouldBe("part");
                    seek.Keys.Ranges!.Single().Start.Values!.Single().ShouldBe(value);
                }
                else { access.ShouldBeOfType<SqlScanPath>(); }
            }
        }
        hits.ShouldBe([false, true, false, true]);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - A two-input hit reconsiders the probe direction or hash build")]
    [InlineData(true)]
    [InlineData(false)]
    private async Task ExecuteAsync_TwoInputs_ShouldReconsiderDriverAndHash(bool indexed)
    {
        await using var engine = SqlDatabaseEngine.Create("cache-driver", new());
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await ExecuteAsync(session, "CREATE TABLE a(id INT PRIMARY KEY,k INT,x INT)", "CREATE INDEX ix ON a(x)",
            "CREATE TABLE b(id INT PRIMARY KEY,k INT)",
            "INSERT INTO a VALUES (1,1,1)," + string.Join(',', Enumerable.Range(2, 40).Select(i => $"({i},{i % 20},2)")),
            "INSERT INTO b VALUES " + string.Join(',', Enumerable.Range(1, 20).Select(i => $"({i},{i % 20})")));
        if (indexed) { await ExecuteAsync(session, "CREATE INDEX ak ON a(k)", "CREATE INDEX bk ON b(k)"); }
        const string sql = "SELECT a.id,b.id FROM a JOIN b ON a.k=b.k WHERE a.x=@p";
        var hits = new List<bool>();
        SqlJoinPlan? plan = null;
        database.PlanCache.Planned = (ready, hit) => { plan = (SqlJoinPlan)ready; hits.Add(hit); };
        foreach (int value in new[] { 1, 2, 1 })
        {
            var args = new Dictionary<string, object?> { ["p"] = value };
            var actual = await ReadAsync(session, sql, args);
            actual.Compare(await ReferenceAsync(session, sql, args));
            actual.Rows.Count.ShouldBe(value == 1 ? 1 : 40);
            if (indexed)
            {
                plan!.FirstBinding.ShouldBe(value == 1 ? 0 : 1);
                plan.Steps.Single().Access!.InnerBinding.ShouldBe(value == 1 ? 1 : 0);
            }
            else { (plan!.Steps.Single().Hash is not null).ShouldBe(value == 2); }
        }
        hits.ShouldBe([false, true, true]);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Ordered costing uses the current sibling seek as residual evidence")]
    private async Task ExecuteAsync_ResidualEvidence_ShouldReconsiderSelectivity()
    {
        await using var engine = SqlDatabaseEngine.Create("cache-residual", new());
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await ExecuteAsync(session, "CREATE TABLE t(id INT,x INT,k INT)", "CREATE INDEX ix ON t(x)", "CREATE INDEX ik ON t(k)",
            "INSERT INTO t VALUES (1,1,1)," + string.Join(',', Enumerable.Range(2, 79).Select(i => $"({i},2,{i})")));
        const string sql = "SELECT id FROM t WHERE x=@p ORDER BY k ASC NULLS FIRST LIMIT 1";
        var hits = new List<bool>();
        database.PlanCache.Planned = (_, hit) => hits.Add(hit);
        foreach (int value in new[] { 1, 2, 1 })
        {
            var args = new Dictionary<string, object?> { ["p"] = value };
            var actual = await ReadAsync(session, sql, args);
            string expected = value == 1 ? "seek:ix" : "ordered:ik:forward";
            session.LastStatementMetrics!.AccessPath.ShouldBe(expected);
            actual.Compare(await ReferenceAsync(session, sql, args));
            session.LastStatementMetrics!.AccessPath.ShouldBe(expected);
        }
        hits.ShouldBe([false, true, true]);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Skew changes the chosen index on an actual cache hit")]
    private async Task ExecuteAsync_Skew_ShouldResampleAllCandidates()
    {
        await using var engine = SqlDatabaseEngine.Create("cache-skew", new());
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await ExecuteAsync(session, "CREATE TABLE t(id INT,x INT,y INT)", "CREATE INDEX ix ON t(x)", "CREATE INDEX iy ON t(y)",
            "INSERT INTO t VALUES (1,1,1),(2,2,2)," + string.Join(',', Enumerable.Range(3, 64).Select(i => $"({i},2,1)")));
        const string sql = "SELECT id FROM t WHERE x=@p AND y=@p";
        var choices = new List<string>();
        var hits = new List<bool>();
        database.PlanCache.Planned = (plan, hit) =>
        {
            hits.Add(hit);
            var seek = ((SqlSelectPlan)plan).Access.ShouldBeAssignableTo<SqlIndexSeekPath>();
            seek.Cost!.Estimate!.Value.Count.ShouldBe(1);
            choices.Add(seek.Index.Name);
        };
        foreach (int value in new[] { 1, 2, 1 })
        {
            var args = new Dictionary<string, object?> { ["p"] = value };
            var actual = await ReadAsync(session, sql, args);
            var path = session.LastStatementMetrics!.AccessPath;
            actual.Compare(await ReferenceAsync(session, sql, args));
            session.LastStatementMetrics!.AccessPath.ShouldBe(path);
            actual.Rows.Single()[0].ShouldBe(value);
        }
        hits.ShouldBe([false, true, true]);
        choices.ShouldBe(["ix", "iy", "ix"]);
    }
}
