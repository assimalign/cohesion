using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Sql.Tests.TestObjects;

using Shouldly;
using Xunit;

using static Assimalign.Cohesion.Database.Sql.Tests.SqlPartialIndexTests;

namespace Assimalign.Cohesion.Database.Sql.Tests;

[Collection(nameof(SqlDatabaseEventSourceCollection))]
public sealed class SqlReadColumnsTests
{
    [Theory(DisplayName = "Cohesion Test [Sql] - Binding records the exact inputs of each stored reference")]
    [InlineData("SELECT COUNT(*) FROM t", "")]
    [InlineData("SELECT a, b+1 FROM t WHERE c>0 ORDER BY d", "abcd")]
    [InlineData("SELECT DISTINCT ON(c) a FROM t ORDER BY c,d", "acd")]
    [InlineData("SELECT COUNT(b) FILTER (WHERE c>0) FROM t GROUP BY a HAVING SUM(d)>0", "abcd")]
    [InlineData("SELECT COUNT(*) FROM t GROUP BY GROUPING SETS ((b),(d),())", "bd")]
    [InlineData("SELECT SUM(b) OVER (PARTITION BY c ORDER BY a) FROM t", "abc")]
    [InlineData("SELECT x.a, y.d FROM t x JOIN t y ON x.b=y.c", "ab,cd")]
    [InlineData("SELECT x.a FROM t x JOIN t y USING(b)", "ab,b")]
    [InlineData("SELECT a FROM t NATURAL JOIN u", "ab,b")]
    [InlineData("SELECT u.v FROM t JOIN u ON t.c=u.b", "c,bxv")]
    [InlineData("SELECT t.a FROM t CROSS JOIN LATERAL (SELECT u.x FROM u WHERE u.b=t.c) q", "ac,bx")]
    [InlineData("SELECT a FROM t WHERE EXISTS (SELECT u.x+t.d FROM u WHERE u.b=t.c)", "ac,b")]
    [InlineData("SELECT a,(SELECT (SELECT x FROM u WHERE b=t.d)) FROM t", "ad,bx")]
    [InlineData("SELECT a FROM t WHERE b IN (SELECT x FROM u)", "ab,x")]
    [InlineData("SELECT q.b FROM (SELECT b,c FROM t WHERE d=2) q", "bcd")]
    [InlineData("UPDATE t SET a=u.x FROM u WHERE t.b=u.b RETURNING u.v", "*,bxv")]
    [InlineData("DELETE FROM t USING u WHERE t.b=u.b RETURNING t.a", "*,b")]
    [InlineData("SELECT a FROM t FOR UPDATE", "*")]
    public async Task Plan_ReadColumns_ShouldBelongToTheReference(string sql, string expected)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("read-set", new());
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        await Execute(session, "CREATE TABLE t(a INT,b INT,c INT,d INT,e INT)");
        await Execute(session, "CREATE TABLE u(b INT,x INT,z INT,v INT GENERATED ALWAYS AS (b+x) VIRTUAL)");

        // Act
        var plan = new SqlPlanner(database.Catalog, null, database.Definitions.Functions)
            .Plan(SqlQueryRequest.FromSql(sql).Statement.SqlExpression);

        // Assert
        string.Join(",", Sources(plan).Select(Names)).ShouldBe(expected, sql);
    }

    private static IEnumerable<SqlRelationSource> Sources(SqlPlan plan)
    {
        switch (plan)
        {
            case SqlSelectPlan select: yield return select.Source; break;
            case SqlGroupPlan group:
                foreach (var source in Sources(group.Input)) { yield return source; }
                break;
            case SqlWindowAggregatePlan window:
                foreach (var source in Sources(window.Input)) { yield return source; }
                break;
            case SqlDistinctOnPlan distinct:
                foreach (var source in Sources(distinct.Input)) { yield return source; }
                break;
            case SqlLockRowsPlan locked:
                foreach (var source in Sources(locked.Input)) { yield return source; }
                break;
            case SqlCorrelatedSubqueryPlan correlated:
                foreach (var source in Sources(correlated.Input)) { yield return source; }
                foreach (var query in correlated.Queries)
                { foreach (var source in Sources(query.Query)) { yield return source; } }
                break;
            case SqlSubqueryPlan nested:
                foreach (var source in Sources(nested.Input)) { yield return source; }
                foreach (var query in nested.Queries)
                { foreach (var source in Sources(query.Query)) { yield return source; } }
                break;
            case SqlDeletePlan delete:
                foreach (var source in Sources(delete.Source!.Associations)) { yield return source; }
                break;
            case SqlUpdatePlan update:
                foreach (var source in Sources(update.Source!.Associations)) { yield return source; }
                break;
            case SqlJoinPlan join:
                foreach (var binding in join.Bindings)
                {
                    if (binding.Source.Derived is { } derived)
                    { foreach (var source in Sources(derived.Query)) { yield return source; } }
                    else { yield return binding.Source; }
                }
                break;
            case SqlConstantPlan: break;
            default: throw new InvalidOperationException(plan.GetType().Name);
        }
    }

    private static string Names(SqlRelationSource source) => source.Reads is not { } reads ? "*" :
        string.Concat(source.Columns.Where((_, ordinal) => reads.Contains(ordinal)).Select(column => column.Name));

    [Theory(DisplayName = "Cohesion Test [Sql] - A cached binding keeps a closed set across executions")]
    [InlineData("SELECT b FROM t WHERE a=@a", "ab")]
    [InlineData("SELECT SUM(b) OVER (ORDER BY a) FROM t", "ab")]
    public async Task ExecuteAsync_CachedReads_ShouldRefuseLateMarks(string sql, string expected)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("read-cache", new());
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        await Execute(session, "CREATE TABLE t(a INT,b INT,c INT)");
        var observed = new List<(SqlRelationSource Source, bool Hit)>();
        database.PlanCache.Planned = (plan, hit) => observed.Add((Sources(plan).Single(), hit));

        // Act
        for (int i = 0; i < 2; i++)
        {
            await using var rows = (Assimalign.Cohesion.Database.Execution.DatabaseResultSet)await session.ExecuteAsync(sql,
                sql.Contains('@') ? new Dictionary<string, object?> { ["a"] = i } : null, CancellationToken.None);
        }

        // Assert
        observed.Select(item => item.Hit).ShouldBe([false, true]);
        var reads = observed[0].Source.Reads.ShouldNotBeNull();
        observed[1].Source.Reads.ShouldBeSameAs(reads);
        Names(observed[1].Source).ShouldBe(expected);
        reads.NeedsValue(0).ShouldBeFalse();
        reads.Mark(0, comparison: true);
        reads.Mark(1);
        Should.Throw<InvalidOperationException>(() => reads.Mark(0));
        Should.Throw<InvalidOperationException>(() => reads.Mark(2));
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - A statement over a computed column gives the same rows a second time")]
    [InlineData("SELECT COUNT(DISTINCT v) FROM t", "3", true)]
    [InlineData("SELECT COUNT(*) FROM t WHERE v IS NOT DISTINCT FROM 'A'", "2", true)]
    [InlineData("SELECT v, COUNT(*) FROM t GROUP BY v ORDER BY v", "A,2;B,1;C,1", true)]
    [InlineData("SELECT v, COUNT(*) FROM t GROUP BY ROLLUP(v) HAVING COUNT(DISTINCT v)=1 ORDER BY v", "A,2;B,1;C,1", false)]
    [InlineData("SELECT a, SUM(a) OVER (PARTITION BY v ORDER BY a) FROM t ORDER BY a", "1,1;2,2;3,4;4,4", false)]
    [InlineData("SELECT x.a, COUNT(y.v) FROM t x LEFT JOIN t y ON y.a=x.a+2 GROUP BY x.a ORDER BY x.a", "1,1;2,1;3,0;4,0", true)]
    public async Task ExecuteAsync_ComputedColumnTwice_ShouldGiveTheSameRows(string sql, string expected, bool cached)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("computed-cache", new());
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        await Execute(session, "CREATE TABLE t(a INT,b TEXT,v TEXT GENERATED ALWAYS AS (UPPER(b)) VIRTUAL)");
        await Execute(session, "INSERT INTO t(a,b) VALUES(1,'a'),(2,'b'),(3,'a'),(4,'c')");
        var hits = new List<bool>();
        database.PlanCache.Planned = (_, hit) => hits.Add(hit);

        // Act
        var first = await Rows(session, sql);
        var second = await Rows(session, sql);

        // Assert
        hits.ShouldBe([false, cached]);
        Text(first).ShouldBe(expected);
        Text(second).ShouldBe(expected);

        static string Text(object?[][] rows) => string.Join(";", rows.Select(row => string.Join(",", row)));
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - A grouping that keeps its input reads a computed JSONB column")]
    public async Task ExecuteAsync_ComputedJsonInKeptRows_ShouldCount()
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("computed-kept", new());
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        await Execute(session, "CREATE TABLE t(id INT,j JSONB,v JSONB GENERATED ALWAYS AS (j) VIRTUAL)");
        await Execute(session, "INSERT INTO t(id,j) VALUES(1,'[1]'),(2,NULL),(3,'[1]')");

        // Act
        var rows = await Rows(session, "SELECT MAX(id),COUNT(v),COUNT(DISTINCT v) FROM t WHERE EXISTS (SELECT 1 FROM t z WHERE z.id=t.id)");

        // Assert
        rows.Single().ShouldBe(new object?[] { 3, 2L, 1L });
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - A skipped large value has no pointer in the decoded row and reads no pages")]
    public async Task ExecuteAsync_SkipLargeValue_ShouldReadOnlyRequestedCells()
    {
        // Arrange
        await using var database = await LargeValueDatabase.CreateAsync();
        await database.ExecuteAsync("CREATE TABLE t(a INT,b TEXT,c INT)");
        await database.ExecuteAsync("INSERT INTO t VALUES(1,@v,3)", ("v", LargeValueDatabase.Text(100000, 1)));
        await database.ExecuteAsync("ALTER TABLE t ADD COLUMN d INT DEFAULT 4");
        await database.ExecuteAsync("ALTER TABLE t ADD COLUMN e INT DEFAULT 5");
        object?[]? decoded = null;
        SqlPlanExecutor.RowDecoded = row => decoded = row;
        try
        {
            // Act
            int reads = await database.CountReadsAsync(() => database.ExecuteOrReadAsync("SELECT c,e FROM t"));

            // Assert
            reads.ShouldBe(0);
            decoded.ShouldNotBeNull();
            decoded[2].ShouldBe(3);
            decoded[4].ShouldBe(5);
            foreach (int i in new[] { 0, 1, 3 }) { decoded[i].ShouldBeNull(); }
        }
        finally { SqlPlanExecutor.RowDecoded = null; }
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Random projections match full decoding and heap reads")]
    [InlineData(95031)]
    [InlineData(659971)]
    public async Task ExecuteAsync_RandomReads_ShouldMatchBothOracles(int seed)
    {
        var random = new Random(seed);
        await using var engine = SqlDatabaseEngine.Create("read-oracle", new());
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        database.PlanCache.Disabled = true;
        await Execute(session, "CREATE TYPE mood AS ENUM ('low','high')");
        (string Type, string Value)[] values =
        [
            ("INT", "7"), ("BIGINT", "19"), ("SMALLINT", "11"), ("TINYINT", "2"),
            ("NUMERIC", "2.300"), ("NUMERIC(10,2)", "-3.25"), ("REAL", "0.125"),
            ("DOUBLE PRECISION", "3.125"), ("BOOLEAN", "TRUE"), ("TEXT", "'plain'"),
            ("VARCHAR(20)", "'mixed'"), ("CHAR(6)", "'hi'"), ("BYTEA", "@bytes"),
            ("DATE", "DATE '2026-01-01'"), ("TIME", "TIME '12:34:05'"),
            ("TIMESTAMP", "@ts"), ("TIMESTAMPTZ", "@tz"), ("INTERVAL", "@span"),
            ("UUID", "@uuid"), ("JSON", "'[1,null]'"), ("JSONB", "'[2.00]'"),
            ("INT[]", "ARRAY[1,2]"), ("mood", "'high'"), ("TEXT COLLATE case_insensitive", "'AbC'"),
            ("GEOMETRY", "ST_Point(1,2)"), ("GEOGRAPHY", "ST_Point(1,2,4326)::GEOGRAPHY")
        ];
        var parameters = new Dictionary<string, object?>
        {
            ["bytes"] = new byte[] { 0, 1, 255 }, ["ts"] = new DateTime(2025, 12, 1, 1, 2, 3, DateTimeKind.Utc),
            ["tz"] = new DateTimeOffset(2025, 12, 1, 1, 2, 3, TimeSpan.FromHours(5)),
            ["span"] = TimeSpan.FromTicks(12345), ["uuid"] = Guid.Parse("01234567-89ab-cdef-0123-456789abcdef")
        };
        foreach (int width in new[] { 3, random.Next(4, 63), 64, 65, 70 })
        {
            string t = "t" + width;
            var fields = Enumerable.Range(0, width - 3).Select(i => values[i % values.Length]).ToArray();
            random.Shuffle(fields);
            string columns = string.Concat(fields.Select((item, i) => $",c{i} {item.Type}"));
            await Execute(session, $"CREATE TABLE {t}(id INT,old INT,k INT{columns})");
            for (int id = 1; id <= 8; id++)
            {
                string data = string.Concat(fields.Select(item => "," + (id != 1 && random.Next(4) == 0 ? "NULL" : item.Value)));
                var result = await session.ExecuteAsync($"INSERT INTO {t} VALUES({id},-1,{random.Next(4)}{data})",
                    parameters, CancellationToken.None);
                result.Status.ShouldBe(Assimalign.Cohesion.Database.Execution.DatabaseResultStatus.Success, $"seed={seed}");
            }
            await Execute(session, $"ALTER TABLE {t} DROP COLUMN old");
            await Execute(session, $"ALTER TABLE {t} ADD COLUMN tail INT DEFAULT 29");
            await Execute(session, $"INSERT INTO {t}(id,k,tail) VALUES(9,1,17)");
            await Execute(session, $"CREATE INDEX ix{width} ON {t}(k) INCLUDE(id)");
            await Execute(session, $"CREATE INDEX key{width} ON {t}(id)");
            await Execute(session, $"CREATE INDEX part{width} ON {t}(id) INCLUDE(k) WHERE k>0");
            string from = t + " a";
            for (int n = 1; n <= 4; n++)
            {
                char alias = (char)('a' + n - 1);
                if (n > 1) { from += $" JOIN {t} {alias} ON {alias}.id=a.id"; }
                int limit = random.Next(2, 9);
                string extra = fields.Length == 0 ? "tail" : "c" + random.Next(fields.Length);
                await Compare($"SELECT a.id,{alias}.{extra},{alias}.tail FROM {from} WHERE a.id<={limit} ORDER BY 1");
                await Compare($"SELECT a.k,SUM({alias}.id) FROM {from} WHERE a.k>0 GROUP BY a.k ORDER BY a.k");
                await Compare($"SELECT a.id,SUM({alias}.k) OVER(PARTITION BY a.k) FROM {from} ORDER BY a.id");
            }
            await Compare($"SELECT * FROM {t} ORDER BY id");
            await Compare($"SELECT a.id,(SELECT MAX(b.k) FROM {t} b WHERE b.id=a.id) FROM {t} a ORDER BY 1");
            await Compare($"SELECT a.id FROM {t} a WHERE EXISTS (SELECT tail FROM {t} b WHERE b.k=a.id) ORDER BY 1");
            await Compare($"SELECT a.id,x.k FROM {t} a CROSS JOIN LATERAL (SELECT b.k FROM {t} b WHERE b.id=a.id) x ORDER BY 1");
            await Compare($"SELECT id FROM (SELECT id,k FROM {t}) d WHERE k IN (SELECT id FROM {t}) ORDER BY 1");
            await Compare($"WITH q AS (SELECT k,id FROM {t}) SELECT id FROM q UNION SELECT id FROM {t} ORDER BY 1");
            await Compare($"SELECT DISTINCT ON(k) k,id FROM {t} ORDER BY k,id");
            await Compare($"SELECT k,COUNT(*) FROM {t} GROUP BY GROUPING SETS ((k),()) ORDER BY k");
        }

        async Task Compare(string sql)
        {
            string message = $"seed={seed} {sql}";
            try
            {
                var actual = await Rows(session, sql);
                database.Catalog.ReadAllColumnsForTest = true;
                var full = await Rows(session, sql);
                database.Catalog.ReadAllColumnsForTest = false;
                session.ForceHeapForCoveredReads = true;
                var heap = await Rows(session, sql);
                actual.Length.ShouldBe(full.Length, message);
                actual.Length.ShouldBe(heap.Length, message);
                for (int i = 0; i < actual.Length; i++)
                {
                    actual[i].ShouldBe(full[i], message);
                    actual[i].ShouldBe(heap[i], message);
                }
            }
            catch (Exception exception) { throw new InvalidOperationException(message, exception); }
            finally { database.Catalog.ReadAllColumnsForTest = false; session.ForceHeapForCoveredReads = false; }
        }
    }
}
