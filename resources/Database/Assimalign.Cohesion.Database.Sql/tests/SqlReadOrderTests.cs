using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Types;

using static Assimalign.Cohesion.Database.Sql.Tests.SqlPartialIndexTests;

namespace Assimalign.Cohesion.Database.Sql.Tests;

[Collection(nameof(SqlDatabaseEventSourceCollection))]
public sealed class SqlReadOrderTests
{
    [Fact(DisplayName = "Cohesion Test [Sql] - Group boundaries and order follow different column proofs")]
    public async Task ExecuteAsync_KeySubsets_ShouldMatchHashAndSort()
    {
        await using var engine = SqlDatabaseEngine.Create("order-keys", new());
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await Execute(session, "CREATE TABLE t(a INT,b INT,c INT,d INT)");
        await Execute(session, "INSERT INTO t VALUES (1,1,1,2),(1,1,2,3),(1,2,1,3),(2,2,2,4)," +
            "(2,1,NULL,4),(NULL,1,1,1),(NULL,1,2,1),(2,1,NULL,3)");
        // The planner compares the ways to read only for a range of more than 16 rows.
        await Execute(session, "INSERT INTO t SELECT a,b,c,d FROM t CROSS JOIN GENERATE_SERIES(1,16) s(n)");
        await Execute(session, "CREATE CLUSTERED INDEX abc ON t(a,b DESC,c NULLS LAST)");
        await Execute(session, "CREATE TABLE r(id INT PRIMARY KEY CLUSTERED,v INT)");
        await Execute(session, "INSERT INTO r VALUES (1,8),(2,9)");
        await Execute(session, "CREATE TABLE u(id INT,v INT)");
        await Execute(session, "CREATE UNIQUE INDEX ui ON u(id) INCLUDE(v)");
        await Execute(session, "INSERT INTO u VALUES(NULL,3),(1,4),(2,5)");

        await Execute(session, "CREATE TABLE p(id INT,v INT,active BOOLEAN)");
        await Execute(session, "CREATE UNIQUE INDEX pi ON p(id) INCLUDE(v) WHERE active");
        await Execute(session, "INSERT INTO p VALUES(NULL,3,TRUE),(NULL,1,TRUE),(NULL,3,TRUE),(1,4,TRUE)");
        await Execute(session, "CREATE TABLE h(a INT,b INT,v INT,PRIMARY KEY(a,b))");
        await Execute(session, "INSERT INTO h VALUES(1,1,4),(2,1,5),(1,2,6)");
        // A fragment of the primary key cannot identify one driver row in a heap.
        foreach (string sql in new[]
        {
            "SELECT a,SUM(v) FROM h GROUP BY a",
            "SELECT a,SUM(h.v) FROM h LEFT JOIN r ON h.b=r.id GROUP BY a",
        })
        {
            (await Detail(session, sql)).ShouldContain("group_method=hash");
            await Compare(session, sql, false);
        }
        await Execute(session, "CREATE TABLE z(k INT, v INT, UNIQUE(k,v))");
        await Execute(session, "INSERT INTO z VALUES(NULL,1),(NULL,2),(1,3)");

        foreach (var (source, keys, order, grouped, sorted) in new (string, string, string, bool, bool)[]
        {
            ("t", "b,a", "a,b DESC", true, true),
            ("t", "c,a", "a,c", false, false),
            ("t", "a,b", "b,a", true, false),
            ("t", "a,b", "a,b", true, false),
            ("t", "a", "a NULLS LAST", true, false),
            ("t", "a", "a DESC NULLS LAST", true, true),
            ("t WHERE b=1", "a,c", "a,c NULLS LAST", true, true),
            ("t WHERE a IS NULL", "b", "b", true, true),
            ("t WHERE a=b", "b,c", "b,c NULLS LAST", true, true),
            ("t WHERE a IN (1,2)", "b", "b", false, false),
            ("t WHERE a IN (1,2)", "a,b", "a DESC,b", true, true),
            ("r", "id,v", "id,v DESC", true, true),
            ("p WHERE active", "id,v", "id,v", false, false),
            ("p WHERE active AND id IS NOT NULL", "id,v", "id,v", true, true),
            ("z", "k", "k", true, true),
            ("u", "id,v", "id,v", false, false),
            ("u WHERE id IS NOT NULL", "id,v", "id,v", true, true),
            ("t JOIN r ON a=r.id", "r.id,r.v", "r.id", true, true),
            ("r LEFT JOIN t ON a=r.id", "r.id,r.v", "r.id", true, true),
            ("t LEFT JOIN r ON a=r.id", "a,r.v", "a", true, true),
            ("t LEFT JOIN r ON a=r.id AND c=1", "a,r.v", "a", false, false),
            ("t LEFT JOIN r ON a=r.id", "r.id", "r.id", false, false),
        })
        {
            string sql = $"SELECT {keys},COUNT(*) FROM {source} GROUP BY {keys} ORDER BY {order}";
            string detail = await Detail(session, sql);
            detail.ShouldContain("group_method=" + (grouped ? "ordered" : "hash"), Case.Sensitive, sql);
            detail.Contains("sort_removed=true", StringComparison.Ordinal).ShouldBe(sorted, sql);
            await Compare(session, sql, false);
        }
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Seeded index, join and grouping queries equal the unordered executor")]
    [InlineData(2921)]
    [InlineData(8261)]
    public async Task ExecuteAsync_RandomPlans_ShouldMatchReference(int seed)
    {
        var random = new Random(seed);
        await using var engine = SqlDatabaseEngine.Create("random-reads", new());
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await Execute(session, "CREATE TABLE r(id INT PRIMARY KEY CLUSTERED,v INT)");
        await Execute(session, "INSERT INTO r VALUES(1,2),(2,3),(3,4),(4,5),(5,1)");
        int ordered = 0;
        for (int i = 0; i < 12; i++)
        {
            string table = "t" + i;
            string direction = random.Next(2) == 0 ? " ASC NULLS LAST" : " DESC NULLS FIRST";
            string[] columns = random.Next(2) == 0 ? ["a", "b"] : ["b", "a"];
            string a = columns[0], b = columns[1];
            string first = a + direction;
            string second = b + (random.Next(2) == 0 ? " ASC" : " DESC");
            bool partial = i % 4 == 3;
            bool main = i % 4 == 0;
            string ddl = (main ? "CREATE CLUSTERED" : "CREATE") + $" INDEX ix{i} ON {table}({first},{second})" +
                (i % 4 == 1 ? " INCLUDE(v)" : "") + (partial ? " WHERE v>0" : "");
            await Execute(session, $"CREATE TABLE {table}(a INT,b INT,v INT)");
            await Execute(session, $"INSERT INTO {table} VALUES" + string.Join(',', Enumerable.Range(0, 96)
                .Select(_ => $"({Cell()},{Cell()},{random.Next(12)})")));
            await Execute(session, ddl);
            for (int j = 0; j <= 3; j++)
            {
                string from = table;
                for (int k = 0; k < j; k++)
                {
                    string link = k == 0 ? a : "r" + k + ".v";
                    from += (random.Next(2) == 1 ? " LEFT" : "") + $" JOIN r r{k + 1} ON {link}=r{k + 1}.id";
                }
                string filter = partial ? $" WHERE {table}.v>0" : "";
                string page = $" LIMIT {random.Next(1, 12)} OFFSET {random.Next(6)}";
                string keys = random.Next(2) == 0 ? $"{a},{b}" : $"{b},{a}";
                string sql = $"SELECT {keys},SUM({table}.v),COUNT(DISTINCT {table}.v) FROM {from}{filter} " +
                    $"GROUP BY {keys} HAVING COUNT(*)>=1 ORDER BY {first},{second}{page}";
                await Compare(session, sql, true);
                if ((await Detail(session, sql)).Contains("group_method=ordered", StringComparison.Ordinal)) { ordered++; }
                await Compare(session, $"SELECT DISTINCT {keys} FROM {from}{filter} ORDER BY {first},{second}{page}", true);
                await Compare(session, $"SELECT {keys} FROM {from}{filter} ORDER BY {first},{second}{page}", true);
            }
        }
        ordered.ShouldBeGreaterThan(0);

        string Cell() => random.Next(3) == 0 ? "NULL" : random.Next(1, 6).ToString(System.Globalization.CultureInfo.InvariantCulture);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - An ordered group, DISTINCT and join visit only the requested prefix")]
    public async Task ExecuteAsync_Pages_ShouldStopAtTheLastNeededRow()
    {
        await using var engine = SqlDatabaseEngine.Create("read-pages", new());
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await Execute(session, "CREATE TABLE t(id INT PRIMARY KEY CLUSTERED,v INT)");
        await Execute(session, "CREATE TABLE l(id INT,n INT,qty INT, PRIMARY KEY CLUSTERED(id,n))");
        await Execute(session, "INSERT INTO t SELECT n,101-n FROM GENERATE_SERIES(1,100) s(n)");
        await Execute(session, "INSERT INTO l SELECT 1+(n-1)/4,n,1 FROM GENERATE_SERIES(1,400) s(n)");
        await Execute(session, "CREATE INDEX tv ON t(v) INCLUDE(id)");
        foreach (var (sql, count) in new (string, long)[]
        {
            ("SELECT id,SUM(qty) FROM l GROUP BY id ORDER BY id LIMIT 10", 41),
            ("SELECT id,SUM(qty) FROM l GROUP BY id LIMIT 10", 41),
            ("SELECT id FROM l GROUP BY id HAVING id>2 ORDER BY id LIMIT 3 OFFSET 1", 25),
            ("SELECT DISTINCT id FROM l ORDER BY id LIMIT 10", 37),
            ("SELECT DISTINCT id FROM l ORDER BY id DESC LIMIT 3 OFFSET 1", 13),
            ("SELECT t.id,l.n FROM t JOIN l ON l.id=t.id ORDER BY t.id LIMIT 0", 0),
            ("SELECT t.id,l.n FROM t JOIN l ON l.id=t.id ORDER BY t.id DESC LIMIT 20", 25),
            ("SELECT t.v,l.n FROM l JOIN t ON l.id=t.id ORDER BY t.v DESC LIMIT 20", 25),
            ("SELECT t.id FROM t WHERE EXISTS (SELECT 1 FROM l WHERE l.id=t.id) ORDER BY t.id LIMIT 3", 6),
            ("SELECT id FROM t WHERE id IN (SELECT id FROM l WHERE n<401) ORDER BY id DESC LIMIT 3", 403),
        })
        {
            await Rows(session, sql);
            session.LastStatementMetrics!.RecordsExamined.ShouldBe(count, sql);
            session.LastStatementMetrics.PeakOrderedRows.ShouldBe(0, sql);
            session.LastStatementMetrics.HashMemoryBytes.ShouldBe(0);
            session.LastStatementMetrics.PlainSelectMemoryBytes.ShouldBe(0);
        }
        const string projected = "SELECT id,(SELECT MAX(n) FROM l WHERE l.id=t.id) FROM t ORDER BY id DESC LIMIT 3";
        await Compare(session, projected, true);
        session.LastStatementMetrics!.PeakOrderedRows.ShouldBe(0);
        session.LastStatementMetrics.RecordsExamined.ShouldBe(15);
        var explain = await Rows(session, "EXPLAIN ANALYZE SELECT id,COUNT(*) FROM l GROUP BY id ORDER BY id DESC LIMIT 1");
        var scan = explain.Single(row => Equals(row[2], "ClusteredIndexScan"));
        scan[7].ShouldBeOfType<long>().ShouldBe(5L);
        scan[5].ShouldBeOfType<string>().ShouldStartWith("direction=backward; sort_removed=true");

        await Execute(session, "CREATE SEQUENCE s");
        var page = await Rows(session, "SELECT id,nextval('s') FROM l GROUP BY id ORDER BY id DESC LIMIT 2 OFFSET 3");
        session.LastStatementMetrics!.RecordsExamined.ShouldBe(21);
        page.Length.ShouldBe(2);
        page[0][0].ShouldBeOfType<int>().ShouldBe(97);
        page[0][1].ShouldBeOfType<long>().ShouldBe(4L);
        page[1][1].ShouldBeOfType<long>().ShouldBe(5L);
        (await Rows(session, "SELECT nextval('s')")).Single()[0].ShouldBeOfType<long>().ShouldBe(6L);

        await Execute(session, "CREATE TABLE dst AS SELECT id,SUM(qty) AS v FROM l GROUP BY id ORDER BY id LIMIT 3");
        await Execute(session, "INSERT INTO dst SELECT id,SUM(qty) FROM l GROUP BY id ORDER BY id DESC LIMIT 3");
        var copied = await Rows(session, "SELECT id,v FROM dst ORDER BY id");
        copied.Select(row => row[0].ShouldBeOfType<int>()).ShouldBe(new[] { 1, 2, 3, 98, 99, 100 });
        foreach (var row in copied) { row[1].ShouldBeOfType<decimal>().ShouldBe(4m); }
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - A group releases keys, aggregate state and distinct arguments at its boundary")]
    public async Task ExecuteAsync_ManyGroups_ShouldFitOneGroupGrant()
    {
        await using var engine = SqlDatabaseEngine.Create("group-grant", new() { StatementMemoryBudget = 262144 });
        TestObjects.SqlExecutionBudget.UseDefaultParseLimit(engine);
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await Execute(session, "CREATE TABLE t(id INT PRIMARY KEY CLUSTERED,v INT)");
        await Execute(session, "CREATE TABLE l(id INT PRIMARY KEY CLUSTERED,qty INT)");
        foreach (string table in new[] { "t", "l" })
        { await Execute(session, $"INSERT INTO {table} SELECT n,1 FROM GENERATE_SERIES(1,200000) s(n)"); }
        foreach (string sql in new[]
        {
            "SELECT id, SUM(v) FROM t GROUP BY id ORDER BY id OFFSET 199999 ROWS",
            "SELECT t.id, SUM(qty) FROM t JOIN l ON t.id=l.id GROUP BY t.id,t.v ORDER BY t.id OFFSET 199999 ROWS",
            "SELECT DISTINCT id FROM l ORDER BY id OFFSET 199999 ROWS",
        })
        {
            (await Rows(session, sql)).Single()[0].ShouldBeOfType<int>().ShouldBe(200000);
            session.LastStatementMetrics!.PlainSelectMemoryBytes.ShouldBe(0);
            session.LastStatementMetrics.HashMemoryBytes.ShouldBe(0);
        }
        var result = (await Rows(session, "SELECT COUNT(DISTINCT id),COUNT(DISTINCT v) FROM t")).Single();
        result[0].ShouldBeOfType<long>().ShouldBe(200000L);
        result[1].ShouldBeOfType<long>().ShouldBe(1L);
        session.LastStatementMetrics!.PlainSelectMemoryBytes.ShouldBe(0);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - No transition after LIMIT or the first failed transition")]
    public async Task ExecuteAsync_LaterFault_ShouldRemainUnseen()
    {
        await using var engine = SqlDatabaseEngine.Create("group-error", new());
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await Execute(session, "CREATE TABLE t(k INT PRIMARY KEY CLUSTERED,v INT)");
        await Execute(session, "INSERT INTO t VALUES (1,1),(2,2),(3,0),(4,4)");
        const string sql = "SELECT k,SUM(10/v) FROM t GROUP BY k ORDER BY k LIMIT ";
        (await Rows(session, sql + "2")).Length.ShouldBe(2);
        await Refuses(session, sql + "3", "CS02001");
        session.LastStatementMetrics!.RecordsExamined.ShouldBe(3);
        session.LastStatementMetrics.PlainSelectMemoryBytes.ShouldBe(0);

        await Execute(session, "CREATE TABLE x(k INT,b INT,v INT)");
        await Execute(session, "CREATE CLUSTERED INDEX xk ON x(k)");
        await Execute(session, "INSERT INTO x VALUES(1,1,2),(1,2,3),(1,1,4),(2,2,0)");
        const string filtered = "SELECT b,SUM(v) FROM x WHERE b=k AND 10/v>0 GROUP BY b ORDER BY b LIMIT ";
        (await Rows(session, filtered + "1")).Single()[1].ShouldBeOfType<decimal>().ShouldBe(6m);
        await Refuses(session, filtered + "2", "CS02001");
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Repeated equal values have the same leading key bytes")]
    public async Task ExecuteAsync_EqualEncodings_ShouldPermitFollowingKeys()
    {
        foreach (var (type, first, second, collation) in new (DatabaseType, object, object, Collation)[]
        {
            (DatabaseType.Float32, -0f, 0f, Collation.Binary),
            (DatabaseType.Float64, -0d, 0d, Collation.Binary),
            (DatabaseType.Float32, float.NaN, BitConverter.UInt32BitsToSingle(0x7f800001), Collation.Binary),
            (DatabaseType.Float64, double.NaN, BitConverter.UInt64BitsToDouble(0x7ff0000000000001), Collation.Binary),
            (DatabaseType.Decimal, 1.0m, 1.00m, Collation.Binary),
            (DatabaseType.Character, new SqlCharacter("a"), new SqlCharacter("a  "), Collation.Binary),
            (DatabaseType.DateTimeOffset, DateTimeOffset.UnixEpoch,
                DateTimeOffset.UnixEpoch.ToOffset(TimeSpan.FromHours(5)), Collation.Binary),
            (DatabaseType.TimeSpan, TimeSpan.FromDays(1), TimeSpan.FromHours(24), Collation.Binary),
            (DatabaseType.String, "A", "a", Collation.CaseInsensitive),
            (DatabaseType.String, "É", "e", Collation.CaseAccentInsensitive),
            (DatabaseType.Array, SqlArray.FromParameter(new[] { 1m }), SqlArray.FromParameter(new[] { 1.00m }), Collation.Binary),
            (DatabaseType.Array, SqlArray.FromParameter(new[] { -0d }), SqlArray.FromParameter(new[] { 0d }), Collation.Binary),
            (DatabaseType.JsonBinary, SqlJsonbValue.Normalize("{\"k\":1.0}"),
                SqlJsonbValue.Normalize("{ \"k\": 1.00 }"), Collation.Binary),
        })
        {
            SqlValueComparer.Compare(first, second, collation).ShouldBe(0, type.ToString());
            for (int i = 0; i < 4; i++) { Encode(first, i).ShouldBe(Encode(second, i), type.ToString()); }
            byte[] Encode(object value, int order)
            {
                var writer = new DatabaseKeyWriter();
                SqlRowCodec.AppendKeyValue(writer, type, value, collation);
                byte[] bytes = writer.ToArray();
                SqlIndexKeyEncoding.Transform(bytes, (SqlCatalogIndexKeyOrder)order);
                return bytes;
            }
        }
        await using var engine = SqlDatabaseEngine.Create("read-equal", new());
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        await Execute(session, "CREATE TABLE t(a NUMERIC,b INT)");
        await Execute(session, "INSERT INTO t VALUES(1.0,1),(1.0,2),(1.00,1),(1.00,2)");
        await Execute(session, "CREATE CLUSTERED INDEX ab ON t(a,b)");
        const string sql = "SELECT b,COUNT(*) FROM t GROUP BY b,a ORDER BY a,b";
        (await Detail(session, sql)).ShouldContain("group_method=ordered");
        await Compare(session, sql, true);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - A written-order restart chooses its consumer at the first row")]
    [InlineData("SELECT mark.v,COUNT(*)", " GROUP BY mark.v ORDER BY mark.v")]
    [InlineData("SELECT DISTINCT mark.v", " ORDER BY mark.v")]
    [InlineData("SELECT mark.v", " ORDER BY mark.v")]
    public async Task ExecuteAsync_Restart_ShouldRevokeOrder(string select, string tail)
    {
        await using var engine = SqlDatabaseEngine.Create("order-restart", new() { StatementMemoryBudget = 60000 });
        var database = await engine.CreateDatabaseAsync("db");
        database.Catalog.ReadAllColumnsForTest = true;
        await using var session = await database.CreateSessionAsync();
        await Execute(session, "CREATE TABLE note(id INT PRIMARY KEY,k INT,body VARCHAR(600))");
        await Execute(session, "CREATE TABLE mark(id INT PRIMARY KEY,k INT,v INT)");
        await Execute(session, "CREATE CLUSTERED INDEX mv ON mark(v)");
        await Execute(session, "INSERT INTO note SELECT n,MOD(n*7,50),RPAD('n',500,'x') FROM GENERATE_SERIES(1,70) s(n)");
        await Execute(session, "INSERT INTO mark SELECT n,MOD(n*11,480),MOD(n,25) FROM GENERATE_SERIES(1,140) s(n)");
        string sql = select + " FROM note,mark WHERE note.k=mark.k" + tail;
        (await Detail(session, sql)).ShouldContain("sort_removed=true");
        var plan = await Rows(session, "EXPLAIN ANALYZE " + sql);
        plan.ShouldContain(row => Equals(row[2], "WrittenOrder") && Equals(row[5], "runs=1; reason=memory"));
        string executed = string.Join(" ", plan.Select(row => row[5]));
        executed.ShouldNotContain("sort_removed=true");
        if (tail.Contains("GROUP BY", StringComparison.Ordinal)) { executed.ShouldContain("group_method=hash"); }
        if (select.Contains("DISTINCT", StringComparison.Ordinal)) { executed.ShouldContain("distinct_method=hash"); }
        await Compare(session, sql, true);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Moving rows across a live ordered group scan preserves its snapshot")]
    public async Task ExecuteAsync_KeyMoves_ShouldKeepEachVersionOnce()
    {
        using var release = new ManualResetEventSlim();
        TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var builder = SqlDatabaseEngine.CreateBuilder("group-visibility");
        builder.Functions.Add(SqlScalarFunction.Create("pause_group", (long id) =>
        {
            if (id == 32 && entered.TrySetResult()) { release.Wait(TimeSpan.FromSeconds(30)).ShouldBeTrue(); }
            return id;
        }));
        await using var engine = await builder.BuildAsync();
        var database = await engine.CreateDatabaseAsync("db");
        await using var writer = await database.CreateSessionAsync();
        await using var reader = await database.CreateSessionAsync();
        await Execute(writer, "CREATE TABLE t(id INT PRIMARY KEY,k INT)");
        await Execute(writer, "CREATE CLUSTERED INDEX tk ON t(k)");
        await Execute(writer, "INSERT INTO t SELECT n,n/2 FROM GENERATE_SERIES(0,95) s(n)");
        const string sql = "SELECT k,COUNT(*),SUM(id) FROM t WHERE pause_group(id)>-1 GROUP BY k ORDER BY k";
        (await Detail(reader, sql)).ShouldContain("group_method=ordered");
        var task = Task.Run(() => Rows(reader, sql));
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(30));
            await Execute(writer, "UPDATE t SET k=CASE WHEN id<16 THEN k+100 ELSE k-100 END WHERE id<16 OR id>63");
        }
        finally { release.Set(); }
        var result = await task.WaitAsync(TimeSpan.FromSeconds(30));
        result.Length.ShouldBe(48);
        for (int i = 0; i < result.Length; i++)
        {
            result[i][0].ShouldBeOfType<int>().ShouldBe(i);
            result[i][1].ShouldBeOfType<long>().ShouldBe(2L);
            result[i][2].ShouldBeOfType<decimal>().ShouldBe(4m * i + 1);
        }
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Prefix, equality, direction and NULL placement agree across scans and joins")]
    public async Task ExecuteAsync_KeyMatrix_ShouldComparePlansAndRows()
    {
        await using var engine = SqlDatabaseEngine.Create("order-matrix", new());
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        await Execute(session, "CREATE TABLE r(id INT PRIMARY KEY CLUSTERED)");
        await Execute(session, "INSERT INTO r VALUES(1),(2)");
        string[] orders = [" ASC NULLS FIRST", " ASC NULLS LAST", " DESC NULLS FIRST", " DESC NULLS LAST"];
        for (int index = 0; index < orders.Length; index++)
        {
            string name = "m" + index;
            await Execute(session, $"CREATE TABLE {name}(a INT,b INT)");
            await Execute(session, $"INSERT INTO {name} VALUES(1,2),(1,1),(2,1),(2,2),(NULL,1),(1,NULL),(1,NULL),(NULL,NULL)");
            await Execute(session, $"INSERT INTO {name} SELECT a,b FROM {name} CROSS JOIN GENERATE_SERIES(1,16) s(n)");
            await Execute(session, $"CREATE CLUSTERED INDEX i{index} ON {name}(a{orders[index]},b{orders[index]})");
            foreach (bool join in new[] { false, true })
            {
                string from = name + (join ? " LEFT JOIN r ON a=r.id" : "");
                foreach (var (filter, keys, column, adjacent, nullable) in new[]
                {
                    ("", "a", "a", true, true),
                    ("", "b,a", "a", true, true),
                    ("", "b", "b", false, true),
                    (" WHERE a IS NULL", "b", "b", true, true),
                    (" WHERE a=1", "b", "b", true, true),
                    (" WHERE a=b", "b", "b", true, false),
                    (" WHERE b IS NOT NULL", "b,a", "a", true, true)
                })
                {
                    for (int direction = 0; direction < orders.Length; direction++)
                    {
                        bool sorted = adjacent && (!nullable || (index ^ direction) is 0 or 3);
                        string order = " ORDER BY " + column + orders[direction];
                        string group = $"SELECT {keys},COUNT(*) FROM {from}{filter} GROUP BY {keys}" + order;
                        var plan = await Detail(session, group);
                        plan.ShouldContain("group_method=" + (adjacent ? "ordered" : "hash"), Case.Sensitive, group);
                        plan.Contains("sort_removed=true", StringComparison.Ordinal).ShouldBe(sorted, group);
                        if (sorted) { plan.ShouldContain((index ^ direction) < 2 ? "direction=forward" : "direction=backward"); }
                        await Compare(session, group, keys.Length == 1);
                        string distinct = $"SELECT DISTINCT {keys} FROM {from}{filter}" + order;
                        var method = await Detail(session, distinct);
                        method.ShouldContain("distinct_method=" + (adjacent ? "ordered" : "hash"), Case.Sensitive, distinct);
                        method.Contains("sort_removed=true", StringComparison.Ordinal).ShouldBe(sorted, distinct);
                        await Compare(session, distinct, keys.Length == 1);
                    }
                }
            }
        }
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - DISTINCT calls use their own arguments and FILTER boundaries")]
    public async Task ExecuteAsync_DistinctCalls_ShouldUseOnlyFollowingOrFixedColumns()
    {
        await using var engine = SqlDatabaseEngine.Create("distinct-calls", new());
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        await Execute(session, "CREATE TABLE t(a INT,b INT,c INT)");
        await Execute(session, "CREATE CLUSTERED INDEX ab ON t(a,b)");
        await Execute(session, "INSERT INTO t VALUES(1,1,0),(1,1,1),(1,1,2),(1,2,1),(1,NULL,1),(2,2,1),(2,2,0)");
        const string sql = "SELECT a, COUNT(DISTINCT a), COUNT(DISTINCT b) FILTER(WHERE c<>0)," +
            " SUM(DISTINCT b), COUNT(DISTINCT c) FROM t GROUP BY a ORDER BY a DESC";
        (await Detail(session, sql)).ShouldContain("ordered_distinct_aggregates=3");
        await Compare(session, sql, true);
        await Execute(session, "CREATE TABLE f(a INT,b INT,c INT)");
        await Execute(session, "CREATE CLUSTERED INDEX fab ON f(a,b)");
        await Execute(session, "INSERT INTO f SELECT a,b,c FROM t CROSS JOIN GENERATE_SERIES(1,17) s(n)");
        const string fixedKey = "SELECT b,COUNT(*) FROM f WHERE a=(SELECT 1) GROUP BY b ORDER BY b DESC LIMIT 2";
        await Compare(session, fixedKey, true);
        session.LastStatementMetrics!.PeakOrderedRows.ShouldBe(0);
        foreach (int key in new[] { 1, 2, 1 })
        {
            var request = SqlQueryRequest.FromSql(
                "SELECT b,COUNT(*) FROM f WHERE a=$1 GROUP BY b ORDER BY b DESC LIMIT 1",
                new Dictionary<string, object?> { ["1"] = key });
            await using var page = (DatabaseResultSet)await session.ExecuteAsync(request, CancellationToken.None);
            int count = 0;
            await foreach (var row in page.GetRowsAsync(CancellationToken.None))
            {
                row.GetValue(0).ShouldBeOfType<int>().ShouldBe(2);
                row.GetValue(1).ShouldBeOfType<long>().ShouldBe(17L * key);
                count++;
            }
            count.ShouldBe(1);
            session.LastStatementMetrics!.PeakOrderedRows.ShouldBe(0);
        }
        const string correlated = "SELECT a,(SELECT MAX(c) FROM t y WHERE y.a=x.a) FROM t x GROUP BY a ORDER BY a";
        (await Detail(session, correlated)).ShouldContain("group_method=hash");
        await Compare(session, correlated, true);
        await Execute(session, "CREATE TABLE money(k INT,amount NUMERIC(12,2))");
        await Execute(session, "CREATE CLUSTERED INDEX mk ON money(k)");
        await Execute(session, "INSERT INTO money VALUES(1,NULL),(1,NULL),(2,1.25),(2,-3.50),(2,NULL)");
        await Compare(session, "SELECT k,SUM(amount) FROM money GROUP BY k ORDER BY k", true);
        await Compare(session, "SELECT k,AVG(amount) FROM money GROUP BY k ORDER BY k DESC", true);
        const string collect = "SELECT a, ARRAY_AGG(DISTINCT b ORDER BY b)::TEXT, JSONB_AGG(c ORDER BY c)::TEXT" +
            " FROM t GROUP BY a ORDER BY a LIMIT 1";
        (await Detail(session, collect)).ShouldContain("ordered_distinct_aggregates=1");
        await Compare(session, collect, true);
        session.LastStatementMetrics!.RecordsExamined.ShouldBe(6);
        session.LastStatementMetrics.PlainSelectMemoryBytes.ShouldBe(0);
        const string varied = "SELECT DISTINCT b FROM t ORDER BY c LIMIT 2";
        await Compare(session, varied, true);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Joined and grouped benchmark shapes report their actual visits")]
    public async Task ExecuteAsync_StatementMetrics_ShouldCountDriverAndInner()
    {
        await using var engine = SqlDatabaseEngine.Create("order-visits", new());
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        await Execute(session, "CREATE TABLE orders(id INT PRIMARY KEY CLUSTERED,customer_id INT NOT NULL,created INT)");
        await Execute(session, "CREATE INDEX created_ix ON orders(created)");
        await Execute(session, "CREATE TABLE customers(id INT PRIMARY KEY CLUSTERED,name INT,region INT)");
        await Execute(session, "CREATE TABLE lines(order_id INT,line_no INT,amount INT,PRIMARY KEY CLUSTERED(order_id,line_no))");
        await Execute(session, "CREATE TABLE sales(day INT,store INT,amount INT)");
        await Execute(session, "CREATE CLUSTERED INDEX ds ON sales(day,store)");
        await Execute(session, "INSERT INTO customers SELECT n,n,MOD(n,5) FROM GENERATE_SERIES(1,100) s(n)");
        await Execute(session, "INSERT INTO orders SELECT n,n,101-n FROM GENERATE_SERIES(1,100) s(n)");
        await Execute(session, "INSERT INTO lines SELECT 1+(n-1)/4,n,1 FROM GENERATE_SERIES(1,400) s(n)");
        await Execute(session, "INSERT INTO sales SELECT n/10,MOD(n,2),n FROM GENERATE_SERIES(1,400) s(n)");
        const string grouped = "SELECT order_id,SUM(amount) FROM lines GROUP BY order_id";
        const string distinct = "SELECT DISTINCT order_id FROM lines";
        const string join = " FROM orders o JOIN lines l ON o.id=l.order_id";
        const string latest = "SELECT o.id,c.name FROM orders o JOIN customers c ON c.id=o.customer_id ORDER BY ";
        foreach (var (sql, count) in new (string, long)[]
        {
            (grouped, 400),
            (grouped + " ORDER BY order_id LIMIT 10", 41),
            ("SELECT COUNT(*) FROM (" + distinct + ") d", 400),
            (distinct + " ORDER BY order_id LIMIT 10", 37),
            ("SELECT day,store,SUM(amount) FROM sales GROUP BY day,store ORDER BY day,store", 400),
            ("SELECT o.id,o.customer_id,SUM(amount)" + join + " GROUP BY o.id,o.customer_id ORDER BY o.id", 500),
            ("SELECT COUNT(*),SUM(amount)" + join, 500),
            (latest + "o.id DESC LIMIT 20", 40),
            (latest + "o.created DESC LIMIT 20", 40),
            ("SELECT id FROM orders WHERE customer_id IN (SELECT id FROM customers WHERE region=3) ORDER BY id LIMIT 10", 148),
        })
        {
            await Rows(session, sql);
            session.LastStatementMetrics!.RecordsExamined.ShouldBe(count, sql);
            session.LastStatementMetrics.PeakOrderedRows.ShouldBe(0, sql);
        }
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - A range of at most 16 rows is grouped without a comparison of the ways to read it")]
    [InlineData("CREATE TABLE t(a INT,b INT,PRIMARY KEY CLUSTERED(a,b))")]
    [InlineData("CREATE TABLE t(a INT,b INT,PRIMARY KEY(a,b))")]
    public async Task ExecuteAsync_SmallRange_ShouldKeepTheHash(string table)
    {
        await using var engine = SqlDatabaseEngine.Create("small-range", new());
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        await Execute(session, table);
        await Execute(session, "INSERT INTO t SELECT 1,n FROM GENERATE_SERIES(1,16) s(n)");
        await Execute(session, "INSERT INTO t SELECT 2,n FROM GENERATE_SERIES(1,17) s(n)");

        foreach (var (a, method) in new[] { (1, "hash"), (2, "ordered") })
        {
            string group = $"SELECT b,COUNT(*) FROM t WHERE a={a} GROUP BY b ORDER BY b";
            string distinct = $"SELECT DISTINCT b FROM t WHERE a={a} ORDER BY b";
            (await Detail(session, group)).ShouldContain("group_method=" + method);
            (await Detail(session, distinct)).ShouldContain("distinct_method=" + method);
            (await Detail(session, distinct + " DESC LIMIT 2")).ShouldContain("distinct_method=ordered");
            await Compare(session, group, true);
            await Compare(session, distinct, true);
            await Compare(session, distinct + " DESC LIMIT 2", true);
        }
    }

    private static async Task<string> Detail(SqlDatabaseSession session, string sql)
        => string.Join(" ", (await Rows(session, "EXPLAIN " + sql)).Select(row => row[5]));

    private static async Task Compare(SqlDatabaseSession session, string sql, bool ordered)
    {
        object?[][] expected;
        session.Database.Catalog.DisableReadOrder = true;
        try { expected = await Rows(session, sql); }
        finally { session.Database.Catalog.DisableReadOrder = false; }
        var actual = await Rows(session, sql);
        Keyed(actual).ShouldBe(Keyed(expected), sql);

        string[] Keyed(object?[][] rows)
        {
            var keys = rows.Select(row => string.Join("|", row.Select(v => v is null ? "NULL" : v.GetType().Name + "/" + v)));
            return (ordered ? keys : keys.Order(StringComparer.Ordinal)).ToArray();
        }
    }
}
