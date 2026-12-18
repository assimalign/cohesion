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
using Assimalign.Cohesion.Database.Sql.Tests.TestObjects;
using Assimalign.Cohesion.Database.Types;

using static Assimalign.Cohesion.Database.Sql.Tests.SqlPredicateExecutionTests;

namespace Assimalign.Cohesion.Database.Sql.Tests;

[Collection(SqlTimingCollection.Name)]
public sealed class SqlSpatialAccessChoiceTests
{
    private const string wide = "ST_DWithin(s, geometry 'POINT(5 5)', 50)";
    private const string narrow = "ST_DWithin(s, geometry 'POINT(10 10)', 0)";

    [Theory(DisplayName = "Cohesion Test [Sql] - Complete primary key equality avoids spatial and range probes")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Select_PrimaryKeyEquality_ShouldKeepSeek(bool parameter)
    {
        await using var engine = SqlDatabaseEngine.Create("primary", new());
        await using var session = await SetupAsync(engine);
        string id = parameter ? "@id" : "5";
        await CheckUniqueAsync(session, $"id = {id} AND {wide}", "PrimaryKey_pk_id_0",
            parameter ? new() { ["id"] = 5 } : null);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - A unique secondary equality beats spatial and nonunique alternatives")]
    public async Task Select_UniqueSecondaryEquality_ShouldKeepSeek()
    {
        await using var engine = SqlDatabaseEngine.Create("secondary", new());
        await using var session = await SetupAsync(engine);
        await ExecuteAsync(session, "CREATE UNIQUE INDEX iu ON pk(u)");
        await CheckUniqueAsync(session, $"u = 1005 AND {wide}", "iu");
        await CheckUniqueAsync(session, $"c = 5 AND u = @u AND {wide}", "iu", new() { ["u"] = 1005 });
        await ExecuteAsync(session, "DROP INDEX iu ON pk");
        await ExecuteAsync(session, "CREATE UNIQUE INDEX icu ON pk(c,u)");
        await CheckUniqueAsync(session, $"c = 5 AND u = @u AND {wide}", "icu", new() { ["u"] = 1005 });
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Selective B-tree bounds beat a wide spatial window and win ties")]
    [InlineData("c = 5 AND " + wide, "btree_count=1; spatial_count>=2")]
    [InlineData("c = 8 AND ST_DWithin(s, geometry 'POINT(20 20)', 50)", "btree_count=4; spatial_count>=5")]
    [InlineData("c >= 8 AND c < 9 AND " + wide, "btree_count=4; spatial_count>=5")]
    [InlineData("c = 5 AND ST_Intersects(s, geometry 'POINT(5 5)')", "btree_count=1; spatial_count=1")]
    public async Task Select_SelectiveBounds_ShouldKeepBTree(string where, string reason)
    {
        await using var engine = SqlDatabaseEngine.Create("bounds", new());
        await using var session = await SetupAsync(engine);
        await CheckAsync(session, $"SELECT id FROM {{0}} WHERE {where}", "seek:ic", "IndexSeek", "ic", reason);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - A narrow spatial window beats a broader B-tree and an unbounded ordering")]
    [InlineData("c = 7 AND " + narrow)]
    [InlineData("c >= 7 AND c < 8 AND " + narrow)]
    [InlineData("c BETWEEN 7 AND 7 AND " + narrow)]
    [InlineData("c = 7 AND " + narrow + " ORDER BY id")]
    [InlineData("c >= 1 AND " + narrow)]
    [InlineData(narrow + " ORDER BY id")]
    public async Task Select_NarrowWindow_ShouldUseSpatial(string where)
    {
        await using var engine = SqlDatabaseEngine.Create("window", new());
        await using var session = await SetupAsync(engine);
        await CheckAsync(session, $"SELECT id FROM {{0}} WHERE {where}", "spatial:ix", "SpatialIndexScan", "ix", "recheck=WHERE");
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - An included spatial operand still competes with the covered range")]
    public async Task Select_IncludedSpatialColumn_ShouldCompareCoveredSeek()
    {
        await using var engine = SqlDatabaseEngine.Create("included", new());
        await using var session = await SetupAsync(engine);
        await ExecuteAsync(session, "DROP INDEX ic ON pk");
        await ExecuteAsync(session, "CREATE INDEX ic ON pk(c) INCLUDE (id,s)");
        await CheckAsync(session, "SELECT id FROM {0} WHERE c = 7 AND s && @q",
            "spatial:ix", "SpatialIndexScan", "ix", "recheck=WHERE", new() { ["q"] = DatabaseGeometry.Parse("POINT(10 10)") });
        await CheckAsync(session, "SELECT id FROM {0} WHERE c = 5 AND s && @q",
            null, "IndexOnlyScan", "ic", "btree_count=1; spatial_count=1", new() { ["q"] = DatabaseGeometry.Parse("POINT(5 5)") });
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - IS NULL on a partial unique key can still admit multiple rows")]
    public async Task Select_NullUniqueKey_ShouldCompareCounts()
    {
        await using var engine = SqlDatabaseEngine.Create("nullable", new());
        await using var session = await SetupAsync(engine);
        await ExecuteAsync(session, "CREATE UNIQUE INDEX iu ON pk(u) WHERE u IS NULL");
        foreach (string table in new[] { "plain", "pk" })
        { await ExecuteAsync(session, $"UPDATE {table} SET u = NULL WHERE c = 7"); }
        await CheckAsync(session, $"SELECT id FROM {{0}} WHERE u IS NULL AND {narrow} ORDER BY u",
            "spatial:ix", "SpatialIndexScan", "ix", "recheck=WHERE");
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Spatial counts include overflow only when the probe would read it")]
    public async Task Select_EscapingWindow_ShouldCountOverflow()
    {
        await using var engine = SqlDatabaseEngine.Create("overflow", new());
        await using var session = await SetupAsync(engine);
        foreach (string table in new[] { "plain", "pk" })
        { await ExecuteAsync(session, $"INSERT INTO {table} VALUES(97,97,'POINT(130 130)',1097)"); }
        await CheckAsync(session, "SELECT id FROM {0} WHERE c = 97 AND ST_DWithin(s,ST_Point(127,127),1)",
            "spatial:ix", "SpatialIndexScan", "ix", "recheck=WHERE");
        await CheckAsync(session, "SELECT id FROM {0} WHERE c = 97 AND ST_DWithin(s,ST_Point(127,127),5)",
            "seek:ic", "IndexSeek", "ic", "btree_count=1; spatial_count=1");
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - A join inner input and a derived SELECT make the same spatial choice")]
    [InlineData("id = 5 AND " + wide, "IndexSeek", "PrimaryKey_pk_id_0", "unique seek")]
    [InlineData("c = 5 AND " + wide, "IndexSeek", "ic", "btree_count=1; spatial_count>=2")]
    [InlineData("c = 7 AND " + narrow, "SpatialIndexScan", "ix", "recheck=WHERE")]
    public async Task Select_InnerAndDerivedInputs_ShouldUseSameRule(string where, string op, string index, string detail)
    {
        await using var engine = SqlDatabaseEngine.Create("nested", new());
        await using var session = await SetupAsync(engine);
        await ExecuteAsync(session, "CREATE TABLE a(n int)");
        await ExecuteAsync(session, "INSERT INTO a VALUES(5),(10)");
        await CheckAsync(session, $"SELECT id FROM a CROSS JOIN {{0}} WHERE {where}", null, op, index, detail);
        await CheckAsync(session, $"SELECT id FROM a INNER JOIN {{0}} ON a.n < u WHERE {where}", null, op, index, detail);
        await CheckAsync(session, $"SELECT id FROM (SELECT id FROM {{0}} WHERE {where}) AS b", null, op, index, detail);
        await CheckAsync(session, $"SELECT b.id FROM a JOIN (SELECT id FROM {{0}} WHERE {where}) AS b ON a.n=b.id", null, op, index, detail);
    }

    private const string smallWindow = "ST_Intersects(s,geometry 'POINT(1 1)')";
    private const string largeWindow = "ST_DWithin(s,geometry 'POINT(1 1)',1.01)";

    [Fact(DisplayName = "Cohesion Test [Sql] - An unfinished range extends past the spatial sum for SELECT and its inputs")]
    public async Task Select_IncompleteRange_ShouldExtendPastSpatialSum()
    {
        await using var engine = SqlDatabaseEngine.Create("range", new());
        await using var session = await SetupRangeAsync(engine, 4096);
        await ExecuteAsync(session, "CREATE TABLE a(n int)");
        await ExecuteAsync(session, "INSERT INTO a VALUES(1)");
        const string query = "SELECT id FROM {0} WHERE c <= 3500 AND " + smallWindow;
        foreach (string sql in new[] { query, $"SELECT id FROM ({query}) AS b",
            "SELECT id FROM a CROSS JOIN {0} WHERE c <= 3500 AND " + smallWindow })
        {
            var probes = new List<BTreeRangeCount>();
            await CheckAsync(session, sql, sql == query ? "spatial:ix" : null, "SpatialIndexScan", "ix",
                "btree_count>=601; spatial_count=600", probes: probes);
            AssertExtension(probes, 601, 601, complete: false);
        }
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - A range just over the first limit beats a much wider window after one extension")]
    public async Task Select_IncompleteRange_ShouldFinishWithinSpatialSum()
    {
        await using var engine = SqlDatabaseEngine.Create("complete", new());
        await using var session = await SetupRangeAsync(engine, 4096);
        var probes = new List<BTreeRangeCount>();
        await CheckAsync(session, "SELECT id FROM {0} WHERE c <= 540 AND " + largeWindow, "seek:ic", "IndexSeek", "ic",
            "btree_count=540; spatial_count=1800", probes: probes);
        AssertExtension(probes, 540, 541, complete: true);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Complete and already decisive first counts need no extension")]
    public async Task Select_DecisiveCount_ShouldSkipExtension()
    {
        await using var engine = SqlDatabaseEngine.Create("decisive", new());
        await using var session = await SetupRangeAsync(engine, 1800);
        var probes = new List<BTreeRangeCount>();
        await CheckAsync(session, "SELECT id FROM {0} WHERE c <= 5 AND " + largeWindow, "seek:ic", "IndexSeek", "ic",
            "btree_count=5; spatial_count>=600", probes: probes);
        probes.ShouldHaveSingleItem().IsComplete.ShouldBeTrue();

        probes.Clear();
        await CheckAsync(session, "SELECT id FROM {0} WHERE c <= 1600 AND ST_Intersects(s,geometry 'POINT(4 1)')",
            "spatial:ix", "SpatialIndexScan", "ix", "btree_count>=512; spatial_count=0", probes: probes);
        probes.Count.ShouldBe(2); // The range and the existing base-table count.
        probes[0].IsComplete.ShouldBeFalse();
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - An extension capped before the spatial sum uses the planner estimate and keeps ties")]
    [InlineData(1024, true, "btree_count>=1024; spatial_count=1800; btree_estimate=2048")]
    [InlineData(900, false, "btree_count>=900; spatial_count=1800; btree_estimate=1800")]
    [InlineData(800, false, "btree_count>=800; spatial_count>=1800; btree_estimate=1600")]
    public async Task Select_CappedRange_ShouldCompareEstimate(int ceiling, bool spatial, string detail)
    {
        await using var engine = SqlDatabaseEngine.Create("capped", new());
        await using var session = await SetupRangeAsync(engine, 1800);
        var probes = new List<BTreeRangeCount>();
        int previous = SqlPlanExecutor.SpatialProbeEntryLimit.Value;
        try
        {
            SqlPlanExecutor.SpatialProbeEntryLimit.Value = ceiling;
            await CheckAsync(session, "SELECT id FROM {0} WHERE c <= 1600 AND " + largeWindow,
                spatial ? "spatial:ix" : "seek:ic", spatial ? "SpatialIndexScan" : "IndexSeek",
                spatial ? "ix" : "ic", detail, probes: probes);
        }
        finally { SqlPlanExecutor.SpatialProbeEntryLimit.Value = previous; }
        AssertExtension(probes, ceiling, ceiling, complete: false);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - An extension stopped by its scaled page limit uses the incomplete estimate")]
    public async Task Select_PageLimitedRange_ShouldCompareEstimate()
    {
        await using var engine = SqlDatabaseEngine.Create("pages", new());
        await using var session = await (await engine.CreateDatabaseAsync("db")).CreateSessionAsync();
        // Wide payloads ensure that the page budget runs out before 601 entries.
        await ExecuteAsync(session, $"CREATE TABLE pk(id int,c int,s geometry(geometry,0),p VARCHAR(960) DEFAULT '{new string('x', 960)}')");
        await ExecuteAsync(session, "INSERT INTO pk(id,c,s) VALUES " +
            string.Join(',', Enumerable.Range(1, 600).Select(i => $"({i},{i},'POINT(1 1)')")));
        await ExecuteAsync(session, "CREATE TABLE plain AS SELECT id,c,s FROM pk");
        await ExecuteAsync(session, "CREATE INDEX ic ON pk(c) INCLUDE(p)");
        await ExecuteAsync(session, "CREATE INDEX ix ON pk USING SPATIAL(s) WITH (xmin=0,ymin=0,xmax=10,ymax=10)");

        var probes = new List<BTreeRangeCount>();
        await CheckAsync(session, "SELECT id FROM {0} WHERE c <= 600 AND " + smallWindow,
            "spatial:ix", "SpatialIndexScan", "ix", "spatial_count=600; btree_estimate=1024", probes: probes);
        probes.Count.ShouldBe(3);
        probes[0].PagesVisited.ShouldBe(32);
        probes[2].IsComplete.ShouldBeFalse();
        probes[2].PagesVisited.ShouldBe(38);
        probes[2].EntriesExamined.ShouldBeLessThan(601);
    }

    private static void AssertExtension(List<BTreeRangeCount> probes, int count, int entries, bool complete)
    {
        // Choose probes the range and the whole table before comparing with spatial.
        probes.Count.ShouldBe(3);
        probes[0].IsComplete.ShouldBeFalse();
        probes[0].Count.ShouldBe(512);
        probes[1].EntriesExamined.ShouldBe(512);
        probes[2].IsComplete.ShouldBe(complete);
        probes[2].Count.ShouldBe(count);
        probes[2].EntriesExamined.ShouldBe(entries);
    }

    private static async Task<SqlDatabaseSession> SetupRangeAsync(SqlDatabaseEngine engine, int rows)
    {
        var session = await (await engine.CreateDatabaseAsync("db")).CreateSessionAsync();
        await ExecuteAsync(session, "CREATE TABLE pk(id int,c int,s geometry(geometry,0))");
        // The first cell contributes 600 postings, the next 1,200. The wide
        // query must keep summing after that first cell exceeds 512.
        for (int first = 1; first <= rows; first += 256)
        {
            string values = string.Join(',', Enumerable.Range(first, Math.Min(256, rows - first + 1)).Select(i =>
                $"({i},{i},'POINT({(i <= 600 ? 1 : i <= 1800 ? 2 : 3)} 1)')"));
            await ExecuteAsync(session, "INSERT INTO pk VALUES " + values);
        }
        await ExecuteAsync(session, "CREATE TABLE plain AS SELECT id,c,s FROM pk");
        await ExecuteAsync(session, "CREATE INDEX ic ON pk(c)");
        await ExecuteAsync(session, "CREATE INDEX ix ON pk USING SPATIAL(s) WITH (xmin=0,ymin=0,xmax=10,ymax=10)");
        return session;
    }

    private static async Task CheckUniqueAsync(SqlDatabaseSession session, string where, string index,
        Dictionary<string, object?>? parameters = null)
    {
        int probes = 0;
        SqlPlanExecutor.CostProbeCompleted = _ => probes++;
        try
        {
            await CheckAsync(session, $"SELECT id FROM {{0}} WHERE {where}", "seek:" + index,
                "IndexSeek", index, "SPATIAL unused: unique seek", parameters);
            probes.ShouldBe(0);
        }
        finally { SqlPlanExecutor.CostProbeCompleted = null; }
    }

    private static async Task<SqlDatabaseSession> SetupAsync(SqlDatabaseEngine engine)
    {
        var session = await (await engine.CreateDatabaseAsync("db")).CreateSessionAsync();
        await ExecuteAsync(session, "CREATE TABLE pk(id INT PRIMARY KEY,c INT,s geometry(geometry,0),u INT)");
        await ExecuteAsync(session, "CREATE TABLE plain(id INT,c INT,s geometry(geometry,0),u INT)");
        await ExecuteAsync(session, "CREATE INDEX ic ON pk(c)");
        await ExecuteAsync(session, "CREATE INDEX ix ON pk USING SPATIAL(s) WITH (xmin=0,ymin=0,xmax=128,ymax=128)");
        // Unique c=5, twelve rows at c=7, four at c=8. All points have distinct keys.
        string rows = string.Join(',', Enumerable.Range(1, 96).Select(i =>
            $"({i},{(i <= 6 ? i : i <= 18 ? 7 : i <= 22 ? 8 : i + 100)},'POINT({i} {i})',{1000 + i})"));
        await ExecuteAsync(session, "INSERT INTO pk VALUES " + rows);
        await ExecuteAsync(session, "INSERT INTO plain VALUES " + rows);
        return session;
    }

    private static async Task CheckAsync(SqlDatabaseSession session, string query, string? path, string op,
        string index, string detail, Dictionary<string, object?>? parameters = null,
        List<BTreeRangeCount>? probes = null)
    {
        string sql = query.Replace("{0}", "pk");
        var expected = await ReadAsync(query.Replace("{0}", "plain"));
        List<object?[]> actual;
        if (probes is not null) { SqlPlanExecutor.CostProbeCompleted = probes.Add; }
        try { actual = await ReadAsync(sql); }
        finally { if (probes is not null) { SqlPlanExecutor.CostProbeCompleted = null; } }
        if (path is not null) { session.LastStatementMetrics!.AccessPath.ShouldBe(path, sql); }
        actual.Select(row => (int)row[0]!).Order().ShouldBe(expected.Select(row => (int)row[0]!).Order(), sql);

        var explain = await ReadAsync("EXPLAIN " + sql);
        var details = explain.Where(row => (string?)row[2] == op && (string?)row[4] == index)
            .Select(row => (string?)row[5] ?? "").ToArray();
        details.Any(value => value.Contains(detail, StringComparison.Ordinal))
            .ShouldBeTrue($"{sql} expected {op} {index} with {detail}, found {string.Join(", ", details)}");

        async Task<List<object?[]>> ReadAsync(string text)
        {
            await using var result = (DatabaseResultSet)await session.ExecuteAsync(text, parameters, CancellationToken.None);
            var rows = new List<object?[]>();
            await foreach (var row in result.GetRowsAsync(CancellationToken.None))
            { rows.Add(Enumerable.Range(0, row.FieldCount).Select(row.GetValue).ToArray()); }
            return rows;
        }
    }
}
