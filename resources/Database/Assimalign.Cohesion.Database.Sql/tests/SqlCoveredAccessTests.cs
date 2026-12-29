using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Transactions;

using Shouldly;
using Xunit;

using static Assimalign.Cohesion.Database.Sql.Tests.SqlPartialIndexTests;

namespace Assimalign.Cohesion.Database.Sql.Tests;

public sealed class SqlCoveredAccessTests
{
    [Theory(DisplayName = "Cohesion Test [Sql] - Covered access labels agree with physical reads for every SELECT shape")]
    [InlineData("SELECT k FROM t", true)]
    [InlineData("SELECT v FROM t WHERE k=1", true)]
    [InlineData("SELECT k,v FROM t WHERE k BETWEEN 1 AND 5 AND v>0 ORDER BY k DESC LIMIT 2 OFFSET 1", true)]
    [InlineData("SELECT DISTINCT v+1 FROM t WHERE k IN (1,2,3) ORDER BY 1", true)]
    [InlineData("SELECT v FROM t ORDER BY v+1", true)]
    [InlineData("SELECT extra FROM t WHERE k=1", false)]
    [InlineData("SELECT k FROM t WHERE extra=1", false)]
    [InlineData("SELECT v FROM t ORDER BY extra", false)]
    [InlineData("SELECT COUNT(*) FROM t", true)]
    [InlineData("SELECT a.v FROM t a JOIN t b ON a.k=b.k", true)]
    [InlineData("SELECT k FROM t WHERE k IN (SELECT k FROM t)", true)]
    [InlineData("SELECT k,ROW_NUMBER() OVER (ORDER BY k) FROM t", true)]
    public async Task ExplainAnalyze_Select_ShouldIdentifyAccessThatOnlyReadsLeaves(string sql, bool expected)
    {
        await using var engine = SqlDatabaseEngine.Create("coverage", new());
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        await Execute(session, "CREATE TABLE t(k INT,v INT,extra INT)");
        await Execute(session, "INSERT INTO t VALUES(4,8,1),(1,5,1),(2,6,0),(3,7,2),(5,9,2)");
        await Execute(session, "CREATE INDEX ix ON t(k) INCLUDE(v)");
        var plan = await Rows(session, "EXPLAIN " + sql);
        plan.Any(row => Equals(row[2], "IndexOnlyScan")).ShouldBe(expected);
        var analyzed = await Rows(session, "EXPLAIN ANALYZE " + sql);
        analyzed.Any(row => Equals(row[2], "IndexOnlyScan")).ShouldBe(expected);
        var metrics = session.LastStatementMetrics!;
        (metrics.BaseRowsFetched == 0).ShouldBe(expected);
        if (!expected) { return; }
        int inputs = sql.Contains("JOIN", StringComparison.Ordinal) || sql.Contains("IN (SELECT", StringComparison.Ordinal) ? 2 : 1;
        var details = analyzed.Where(row => Equals(row[2], "IndexOnlyScan")).Select(row => (string)row[5]!).ToArray();
        details.Length.ShouldBe(inputs);
        details.Sum(detail => Counter(detail, "index_entries_read")).ShouldBe(metrics.IndexEntriesRead);
        foreach (var detail in details) { detail.ShouldContain("base_rows_fetched=0"); }
        metrics.IndexEntriesRead.ShouldBeGreaterThan(0);
        var actual = await Rows(session, sql);
        session.ForceHeapForCoveredReads = true;
        var reference = await Rows(session, sql);
        session.LastStatementMetrics!.IndexEntriesRead.ShouldBeGreaterThan(0);
        session.LastStatementMetrics.BaseRowsFetched.ShouldBeGreaterThan(0);
        actual.Select(r => string.Join("|", r)).ToArray().ShouldBe(reference.Select(r => string.Join("|", r)).ToArray());
        var mixed = await Rows(session, "EXPLAIN ANALYZE " + sql);
        mixed.Any(row => Equals(row[2], "IndexOnlyScan")).ShouldBeFalse();
        var heap = mixed.Where(row => Equals(row[2], "IndexScanWithHeapFetch")).ToArray();
        heap.Length.ShouldBe(inputs);
        heap.Sum(row => Counter((string)row[5]!, "base_rows_fetched")).ShouldBe(session.LastStatementMetrics!.BaseRowsFetched);
        session.LastStatementMetrics!.BaseRowsFetched.ShouldBeGreaterThan(0);
    }

    private static long Counter(string detail, string name)
        => long.Parse(detail.Split(name + "=", StringSplitOptions.None)[1].Split(';')[0],
            System.Globalization.CultureInfo.InvariantCulture);

    [Theory(DisplayName = "Cohesion Test [Sql] - A query that an index alone can answer reads the keys of its condition and no row of the table")]
    [InlineData(1000)]
    [InlineData(100)]
    public async Task ExecuteAsync_CoveredRanges_ShouldReadOnlyKeys(int size)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("covered-ranges", new());
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        foreach (string name in new[] { "t", "plain" })
        {
            string key = name == "t" ? "PRIMARY KEY" : "NOT NULL";
            await Execute(session, $"CREATE TABLE {name}(id INT {key},a INT NOT NULL,b INT NOT NULL,x INT NOT NULL)");
            await Execute(session, $"INSERT INTO {name} SELECT n,n%10,n,n FROM GENERATE_SERIES(1,{size}) AS g(n)");
        }
        foreach (string columns in new[] { "a", "a,b", "b,a" })
        { await Execute(session, $"CREATE INDEX {columns.Replace(',', '_')} ON t({columns})"); }
        string half = string.Join(',', Enumerable.Range(1, size / 2).Select(static n => 2 * n));
        string all = string.Join(',', Enumerable.Range(1, size));

        // Act and assert. A second range costs more than the one key that it leaves out.
        const string id = "PrimaryKey_t_id_0";
        await Check("SELECT id FROM t WHERE id>5", id, size - 5);
        await Check("SELECT id FROM t WHERE id<>5", id, size);
        await Check("SELECT id FROM t WHERE id>5 AND id<>77", id, size - 6);
        await Check("SELECT id FROM t WHERE id NOT IN (1,2,3)", id, size);
        await Check("SELECT id FROM t WHERE id IN (1,2,3)", id, 3);
        await Check($"SELECT id FROM t WHERE id IN ({half})", id, size == 1000 ? 500 : size);
        await Check($"SELECT id FROM t WHERE id IN ({all})", id, size);
        await Check("SELECT id FROM t WHERE id<>5 ORDER BY id DESC LIMIT 3", id, 3);
        await Check("SELECT a FROM t WHERE a=5", "a", size / 10);
        await Check("SELECT a,b FROM t WHERE a=5", "a_b", size / 10);
        await Check("SELECT a,b FROM t WHERE a<>5", "a_b", size / 10 * 9);
        await Check("SELECT b FROM t WHERE a>=1", "a_b", size / 10 * 9);
        await Check("SELECT a,b FROM t WHERE a>8 ORDER BY b", "a_b", size / 10);
        await Check("SELECT a,b FROM t WHERE b>3 ORDER BY a", "a_b", size);
        await Rows(session, "SELECT x FROM t WHERE a>0");
        session.LastStatementMetrics!.AccessPath.ShouldBe("scan");

        async Task Check(string sql, string index, int entries)
        {
            var expected = await Rows(session, sql.Replace(" t ", " plain "));
            var plan = await Rows(session, "EXPLAIN " + sql);
            plan.Single(static row => Equals(row[2], "IndexOnlyScan"))[4].ShouldBe(index, sql);
            var actual = await Rows(session, sql);
            session.LastStatementMetrics!.IndexEntriesRead.ShouldBe(entries, sql);
            session.LastStatementMetrics.BaseRowsFetched.ShouldBe(0, sql);
            Text(actual).ShouldBe(Text(expected), sql);

            string[] Text(IEnumerable<object?[]> rows)
            {
                var lines = rows.Select(static row => string.Join('|', row)).ToArray();
                if (!sql.Contains("ORDER BY")) { Array.Sort(lines, StringComparer.Ordinal); }
                return lines;
            }
        }
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Empty index probes retain the access they would use for a match")]
    public async Task ExplainAnalyze_EmptyRange_ShouldRequireProofEvenWhenNoRowWasFetched()
    {
        await using var engine = SqlDatabaseEngine.Create("empty-coverage", new());
        var db = await engine.CreateDatabaseAsync("db");
        await using var session = await db.CreateSessionAsync();
        await Execute(session, "CREATE TABLE t(k INT PRIMARY KEY,v INT)");
        await Execute(session, "INSERT INTO t VALUES (1,4)");
        foreach (bool covered in new[] { false, true })
        {
            string column = covered ? "k" : "v";
            var plan = await Rows(session, $"EXPLAIN ANALYZE SELECT {column} FROM t WHERE k=2");
            plan[1][2].ShouldBe(covered ? "IndexOnlyScan" : "IndexSeek");
            session.LastStatementMetrics!.IndexEntriesRead.ShouldBe(0);
            session.LastStatementMetrics.BaseRowsFetched.ShouldBe(0);
        }
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - A partial covering tree requires implication and a completely supplied residual predicate")]
    public async Task Explain_PartialIndex_ShouldRequireMembershipAndAllResidualInputs()
    {
        await using var engine = SqlDatabaseEngine.Create("partial-coverage", new());
        var db = await engine.CreateDatabaseAsync("db");
        await using var session = await db.CreateSessionAsync();
        await Execute(session, "CREATE TABLE t(k INT,v INT,extra INT)");
        await Execute(session, "INSERT INTO t VALUES(1,4,2),(5,3,1),(-1,4,2)");
        await Execute(session, "CREATE INDEX pos ON t(k) INCLUDE(v) WHERE k>0");
        const string query = "SELECT v FROM t WHERE k>0 AND v>3 ORDER BY k";
        var plan = await Rows(session, "EXPLAIN ANALYZE " + query);
        ((string)plan.Single(row => Equals(row[2], "IndexOnlyScan"))[5]!).ShouldContain("implied_by=");
        (await Rows(session, query)).Single().Single().ShouldBe(4);
        session.LastStatementMetrics!.BaseRowsFetched.ShouldBe(0);
        foreach (string filter in new[] { "v>3", "k>0 AND extra=2" })
        {
            plan = await Rows(session, "EXPLAIN ANALYZE SELECT v FROM t WHERE " + filter);
            plan.Any(row => Equals(row[2], "IndexOnlyScan")).ShouldBeFalse();
            session.LastStatementMetrics!.BaseRowsFetched.ShouldBeGreaterThan(0);
        }
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Plain key-only scans can use the index alone while DML and locking reads need heap identities")]
    public async Task ExecuteAsync_KeyOnlyAndMutationTargets_ShouldKeepReadContracts()
    {
        await using var engine = SqlDatabaseEngine.Create("key-access", new());
        var db = await engine.CreateDatabaseAsync("db");
        await using var session = await db.CreateSessionAsync();
        await Execute(session, "CREATE TABLE t(k INT PRIMARY KEY,v INT)");
        await Execute(session, "INSERT INTO t VALUES (1,4)");
        var plan = await Rows(session, "EXPLAIN ANALYZE SELECT k FROM t WHERE k=1");
        plan.Any(row => Equals(row[2], "IndexOnlyScan")).ShouldBeTrue();
        session.LastStatementMetrics!.IndexEntriesRead.ShouldBe(1);
        session.LastStatementMetrics.BaseRowsFetched.ShouldBe(0);
        foreach (var sql in new[] { "UPDATE t SET v=5 WHERE k=1", "DELETE FROM t WHERE k=1" })
        { (await Rows(session, "EXPLAIN " + sql)).Any(row => Equals(row[2], "IndexOnlyScan")).ShouldBeFalse(); }
        foreach (var strength in new[] { "UPDATE", "SHARE" })
        {
            var locked = await Rows(session, "EXPLAIN ANALYZE SELECT k FROM t WHERE k=1 FOR " + strength);
            locked.Any(row => Equals(row[2], "LockRows")).ShouldBeTrue();
            locked.Any(row => Equals(row[2], "IndexSeek")).ShouldBeTrue();
            locked.Any(row => Equals(row[2], "IndexOnlyScan")).ShouldBeFalse();
            (await Rows(session, "SELECT k FROM t FOR " + strength)).Single()[0].ShouldBe(1);
        }
        foreach (var strength in new[] { "NO KEY UPDATE", "KEY SHARE" })
        {
            var refusal = await Should.ThrowAsync<DatabaseException>(async () => await session.ExecuteAsync("SELECT k FROM t FOR " + strength));
            refusal.Diagnostics.ShouldContain(d => d.Code == "CK00001");
        }
        await Should.ThrowAsync<DatabaseException>(async () => await session.BeginTransactionAsync(IsolationLevel.Serializable));
    }
}
