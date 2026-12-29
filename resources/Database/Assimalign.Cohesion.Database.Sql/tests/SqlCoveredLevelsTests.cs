using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Sql.Tests.TestObjects;
using Assimalign.Cohesion.Database.Transactions;

using Shouldly;
using Xunit;

using static Assimalign.Cohesion.Database.Sql.Tests.SqlPartialIndexTests;

namespace Assimalign.Cohesion.Database.Sql.Tests;

[Collection(nameof(SqlDatabaseEventSourceCollection))]
public sealed class SqlCoveredLevelsTests
{
    [Theory(DisplayName = "Cohesion Test [Sql] - Each level reads its own covering leaf and honors the heap oracle")]
    [InlineData("SELECT COUNT(*) FROM orders")]
    [InlineData("SELECT SUM(amount) FROM orders")]
    [InlineData("SELECT status, COUNT(*), SUM(amount) FROM orders GROUP BY status ORDER BY 1")]
    [InlineData("SELECT COUNT(*) FROM orders WHERE created>=TIMESTAMP '2026-01-10 00:00:00' AND created<TIMESTAMP '2026-01-20 00:00:00'")]
    [InlineData("SELECT created,amount FROM orders WHERE customer_id=5 ORDER BY created DESC LIMIT 10")]
    [InlineData("SELECT SUM(amount) FROM orders WHERE customer_id=5")]
    [InlineData("SELECT COALESCE(amount,0)+1 FROM orders WHERE customer_id=5 ORDER BY 1")]
    [InlineData("SELECT c.region,SUM(o.amount) FROM customers c JOIN orders o ON o.customer_id=c.id WHERE c.id<=500 GROUP BY c.region ORDER BY 1")]
    [InlineData("SELECT c.id,(SELECT SUM(o.amount) FROM orders o WHERE o.customer_id=c.id) FROM customers c WHERE c.id<=500 ORDER BY 1")]
    [InlineData("SELECT COUNT(*) FROM customers c WHERE c.id<=500 AND EXISTS(SELECT o.pad FROM orders o WHERE o.customer_id=c.id AND o.amount>100)")]
    [InlineData("SELECT x.status,MAX(x.amount) FROM (SELECT status,amount FROM orders WHERE status=3) x GROUP BY x.status")]
    [InlineData("SELECT MAX(w.s) FROM (SELECT customer_id,SUM(amount) OVER (PARTITION BY customer_id) AS s FROM orders WHERE customer_id<=500) w")]
    [InlineData("SELECT COUNT(*) FROM customers c JOIN orders o ON o.customer_id=c.id")]
    [InlineData("SELECT status,amount FROM orders WHERE status=3 UNION SELECT status,amount FROM orders WHERE status=4 ORDER BY 1,2")]
    [InlineData("SELECT CAST(amount AS BIGINT) FROM orders WHERE customer_id IN (1,5,6) ORDER BY 1")]
    [InlineData("SELECT amount FROM orders WHERE customer_id IN (SELECT id FROM customers WHERE id<=5) ORDER BY 1")]
    [InlineData("WITH x AS (SELECT amount FROM orders WHERE status=4) SELECT SUM(amount) FROM x")]
    [InlineData("SELECT c.id,x.v FROM customers c CROSS JOIN LATERAL (SELECT SUM(amount) AS v FROM orders WHERE customer_id=c.id) x ORDER BY 1")]
    public async Task ExecuteAsync_QueryLevel_ShouldReadOnlyLeaves(string sql)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("levels", new());
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        await Execute(session, "CREATE TABLE customers(id INT,region INT,pad TEXT)");
        await Execute(session, "CREATE UNIQUE INDEX cust ON customers(id) INCLUDE(region)");
        await Execute(session, "INSERT INTO customers VALUES(1,1,'a'),(5,1,'b'),(6,2,'c')");
        await Execute(session, "CREATE TABLE orders(customer_id INT,created TIMESTAMP,status INT,amount NUMERIC(12,2),pad TEXT)");
        await Execute(session, "CREATE INDEX by_customer ON orders(customer_id,created) INCLUDE(amount)");
        await Execute(session, "CREATE INDEX by_status ON orders(status) INCLUDE(amount)");
        await Execute(session, "CREATE INDEX by_date ON orders(created)");
        await Execute(session, "INSERT INTO orders VALUES(1,TIMESTAMP '2026-01-08 00:00:00',3,33,'p')," +
            "(5,TIMESTAMP '2026-01-12 00:00:00',4,150,'x'),(5,TIMESTAMP '2026-01-11 00:00:00',3,101,'y')");

        // Act
        var rows = await Rows(session, sql);
        var work = session.LastStatementMetrics!;
        session.ForceHeapForCoveredReads = true;
        var heap = await Rows(session, sql);

        // Assert
        work.IndexEntriesRead.ShouldBeGreaterThan(0, sql);
        work.BaseRowsFetched.ShouldBe(0, sql);
        session.LastStatementMetrics!.BaseRowsFetched.ShouldBeGreaterThan(0, sql);
        rows.Length.ShouldBe(heap.Length);
        for (int i = 0; i < rows.Length; i++) { rows[i].ShouldBe(heap[i], sql); }
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Only direct comparison operands may use canonical key values")]
    [InlineData("SELECT COUNT(t) FROM x", true)]
    [InlineData("SELECT COUNT(*) FROM x WHERE t IS NULL", true)]
    [InlineData("SELECT COUNT(*) FROM x WHERE t IS DISTINCT FROM TIMESTAMP '2000-01-01 00:00:00'", true)]
    [InlineData("SELECT 1 FROM x WHERE t BETWEEN TIMESTAMP '1990-01-01 00:00:00' AND TIMESTAMP '2001-01-01 00:00:00'", true)]
    [InlineData("SELECT 1 FROM x WHERE t IN (TIMESTAMP '2000-01-01 00:00:00')", true)]
    [InlineData("SELECT 1 FROM x ORDER BY t", true)]
    [InlineData("SELECT COUNT(*) FROM x GROUP BY t", true)]
    [InlineData("SELECT COUNT(*) OVER (PARTITION BY t) FROM x", true)]
    [InlineData("SELECT COUNT(*) FROM x a WHERE EXISTS (SELECT 1 FROM x b WHERE b.t=a.t)", true)]
    [InlineData("SELECT (SELECT a.t) FROM x a", false)]
    [InlineData("SELECT 1 FROM x a JOIN x b ON a.t=b.t", true)]
    [InlineData("SELECT 1 FROM x a JOIN x b USING(t)", true)]
    [InlineData("SELECT t FROM x a JOIN x b USING(t)", false)]
    [InlineData("SELECT t FROM x a LEFT JOIN x b USING(t)", false)]
    [InlineData("SELECT t FROM x a RIGHT JOIN x b USING(t)", false)]
    [InlineData("SELECT t FROM x a FULL JOIN x b USING(t)", false)]
    [InlineData("SELECT t FROM x a LEFT JOIN z b USING(t)", false)]
    [InlineData("SELECT 1 FROM x a JOIN x b USING(t) WHERE t>TIMESTAMP '1999-01-01 00:00:00'", true)]
    [InlineData("SELECT CAST(t AS VARCHAR(80)) FROM x a JOIN x b USING(t)", false)]
    [InlineData("SELECT CAST(t AS VARCHAR(80)) FROM x a LEFT JOIN x b USING(t)", false)]
    [InlineData("SELECT t FROM x GROUP BY t", false)]
    [InlineData("SELECT t FROM x WHERE t IS NULL", false)]
    [InlineData("SELECT CAST(t AS VARCHAR(80)) FROM x", false)]
    public async Task ExecuteAsync_ComparisonKey_ShouldRespectValueUses(string sql, bool covered)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("identity", new());
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        await Execute(session, "CREATE TABLE x(t TIMESTAMP,pad TEXT)");
        string columns = string.Concat(Enumerable.Range(0, 69).Select(i => $"c{i} INT,"));
        await Execute(session, $"CREATE TABLE w({columns}t TIMESTAMP,pad TEXT)");
        await Execute(session, "CREATE TABLE z(t TIMESTAMPTZ,pad TEXT)");
        foreach (string table in new[] { "x", "w", "z" })
        {
            await Execute(session, $"CREATE INDEX i{table} ON {table}(t)");
            await Execute(session, $"INSERT INTO {table}(t) VALUES(NULL),(TIMESTAMP '2000-01-01 00:00:00')");
        }

        // The answer is the same for a column behind 64 others.
        foreach (string table in new[] { "x", "w" })
        {
            string query = sql.Replace("FROM x", "FROM " + table, StringComparison.Ordinal)
                .Replace("JOIN x", "JOIN " + table, StringComparison.Ordinal);

            // Act
            var rows = await Rows(session, query);

            // Assert
            rows.Length.ShouldBeGreaterThan(0, query);
            (session.LastStatementMetrics!.BaseRowsFetched == 0).ShouldBe(covered, query);
            if (covered) { session.LastStatementMetrics.IndexEntriesRead.ShouldBeGreaterThan(0, query); }
        }
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - A computed column needs only the leaf that holds its inputs")]
    [InlineData("SELECT v FROM t ORDER BY k", "3;;7")]
    [InlineData("SELECT SUM(v),COUNT(v),COUNT(*) FROM t", "10,2,3")]
    [InlineData("SELECT k FROM t WHERE v=7", "3")]
    [InlineData("SELECT a.k,b.v FROM t a LEFT JOIN t b ON b.k=a.k+1 ORDER BY a.k", "1,;2,7;3,")]
    [InlineData("SELECT a.k,b.k IS NULL,b.v IS NULL FROM t a LEFT JOIN t b ON b.k=a.k+2 ORDER BY a.k", "1,False,False;2,True,True;3,True,True")]
    public async Task ExecuteAsync_ComputedColumn_ShouldReadItsInputsFromTheLeaf(string sql, string expected)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("computed", new());
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        await Execute(session, "CREATE TABLE t(k INT,n INT,v INT GENERATED ALWAYS AS (k+n) VIRTUAL,pad TEXT)");
        await Execute(session, "CREATE INDEX ix ON t(k) INCLUDE(n)");
        await Execute(session, "INSERT INTO t(k,n,pad) VALUES(1,2,'a'),(2,NULL,'b'),(3,4,'c')");

        // Act
        var rows = await Rows(session, sql);

        // Assert
        string.Join(";", rows.Select(row => string.Join(",", row))).ShouldBe(expected, sql);
        session.LastStatementMetrics!.IndexEntriesRead.ShouldBeGreaterThan(0, sql);
        session.LastStatementMetrics.BaseRowsFetched.ShouldBe(0, sql);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - A comparison uses the key and INCLUDE returns the original representation")]
    [InlineData("TIMESTAMP", "TIMESTAMP '2021-02-01 00:20:10'")]
    [InlineData("TIMESTAMPTZ", "TIMESTAMPTZ '2021-02-01 00:20:10+03:00'")]
    [InlineData("NUMERIC", "123.450")]
    [InlineData("REAL", "CAST('-0' AS REAL)")]
    [InlineData("DOUBLE PRECISION", "CAST('-0' AS DOUBLE PRECISION)")]
    [InlineData("REAL", "CAST('NaN' AS REAL)")]
    [InlineData("DOUBLE PRECISION", "CAST('NaN' AS DOUBLE PRECISION)")]
    [InlineData("TEXT COLLATE case_insensitive", "'XyZ'", false)]
    [InlineData("JSONB", "CAST('{\"x\": 1}' AS JSONB)", false)]
    [InlineData("INT[]", "ARRAY[1,2]", false)]
    public async Task ExecuteAsync_OriginalKey_ShouldRoundTrip(string type, string literal, bool comparable = true)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("lossy", new());
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        await Execute(session, $"CREATE TABLE x(k {type},n INT,pad VARCHAR(100),other TEXT)");
        await Execute(session, $"INSERT INTO x VALUES({literal},1,'a','b'),(NULL,2,'c','d')");
        await Execute(session, "CREATE INDEX ix ON x(k)");
        string compare = $"SELECT COUNT(*) FROM x WHERE k={literal} OR k IS NULL";

        // Act
        var count = await Rows(session, compare);
        var access = session.LastStatementMetrics!;
        var expected = await Rows(session, "SELECT n,k FROM x ORDER BY n");
        await Execute(session, "CREATE INDEX fullkey ON x(k) INCLUDE(n)");
        var actual = await Rows(session, "SELECT n,k FROM x ORDER BY n");

        // Assert
        count.Single()[0].ShouldBe(2L);
        (access.BaseRowsFetched == 0).ShouldBe(comparable);
        session.LastStatementMetrics!.BaseRowsFetched.ShouldBe(0);
        session.LastStatementMetrics.IndexEntriesRead.ShouldBe(2);
        actual[1][1].ShouldBeNull();
        switch (actual[0][1])
        {
            case DateTimeOffset offset: offset.EqualsExact((DateTimeOffset)expected[0][1]!).ShouldBeTrue(); break;
            case DateTime date: date.ToBinary().ShouldBe(((DateTime)expected[0][1]!).ToBinary()); break;
            case float f: BitConverter.SingleToInt32Bits(f).ShouldBe(BitConverter.SingleToInt32Bits((float)expected[0][1]!)); break;
            case double d: BitConverter.DoubleToInt64Bits(d).ShouldBe(BitConverter.DoubleToInt64Bits((double)expected[0][1]!)); break;
            case decimal m: decimal.GetBits(m).ShouldBe(decimal.GetBits((decimal)expected[0][1]!)); break;
            case Array values: values.Cast<object>().ToArray().ShouldBe(((Array)expected[0][1]!).Cast<object>().ToArray()); break;
            default: actual[0][1].ShouldBe(expected[0][1]); break;
        }
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - A comparison needs the key alone, whatever the type of its other side")]
    [InlineData("f=0", 1)]
    [InlineData("3>f", 2)]
    [InlineData("f BETWEEN 0 AND 3", 2)]
    [InlineData("f IS DISTINCT FROM 0", 2)]
    [InlineData("f IN (0,7)", 1)]
    [InlineData("f NOT IN (SELECT i FROM k)", 1)]
    [InlineData("f>=ALL(SELECT i FROM k)", 2)]
    [InlineData("f<>ANY(ARRAY[0,0])", 1)]
    [InlineData("n=CAST(1.5 AS DOUBLE PRECISION)", 1)]
    [InlineData("t=DATE '2020-01-02'", 1)]
    [InlineData("t=z", 1)]
    [InlineData("z IN (TIMESTAMP '2020-01-02 00:00:00',DATE '2020-01-03')", 2)]
    public async Task ExecuteAsync_ComparisonAcrossTypes_ShouldReadTheKeyAlone(string condition, long expected)
    {
        // Arrange: no key gives back the sign of the zero, the scale of 1.50 or the offset.
        await using var engine = SqlDatabaseEngine.Create("across", new());
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        await Execute(session, "CREATE TABLE x(f DOUBLE PRECISION,n NUMERIC,t TIMESTAMP,z TIMESTAMPTZ,pad TEXT)");
        await Execute(session, "CREATE INDEX ix ON x(f,n,t,z)");
        await Execute(session, "INSERT INTO x VALUES" +
            "(CAST('-0' AS DOUBLE PRECISION),1.50,TIMESTAMP '2020-01-02 00:00:00',TIMESTAMPTZ '2020-01-02 02:00:00+02:00','a')," +
            "(2.5,7,TIMESTAMP '2020-01-05 00:00:00',TIMESTAMPTZ '2020-01-02 22:00:00-02:00','b'),(NULL,NULL,NULL,NULL,'c')");
        await Execute(session, "CREATE TABLE k(i INT PRIMARY KEY)");
        await Execute(session, "INSERT INTO k VALUES(0)");
        string sql = "SELECT COUNT(*) FROM x WHERE " + condition;

        // Act
        var leaf = await Rows(session, sql);
        var work = session.LastStatementMetrics!;
        session.ForceHeapForCoveredReads = true;
        var heap = await Rows(session, sql);

        // Assert
        leaf.Single()[0].ShouldBe(expected);
        heap.Single()[0].ShouldBe(expected);
        work.IndexEntriesRead.ShouldBeGreaterThan(0);
        work.BaseRowsFetched.ShouldBe(0);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - A binary fixed-width value and an enum round trip through the key")]
    public async Task ExecuteAsync_PaddedAndEnumKey_ShouldReturnStoredValues()
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("key", new());
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        await Execute(session, "CREATE TYPE mood AS ENUM ('low','high')");
        await Execute(session, "CREATE TABLE t(k CHAR(5) COLLATE binary,m mood,extra TEXT)");
        await Execute(session, "INSERT INTO t(k,m) VALUES('ń😀  ','high'),('','low')");
        var heap = await Rows(session, "SELECT k,m FROM t ORDER BY m");

        // Act
        await Execute(session, "CREATE INDEX ix ON t(m,k)");
        var result = await Rows(session, "SELECT k,m FROM t ORDER BY m");

        // Assert
        session.LastStatementMetrics!.IndexEntriesRead.ShouldBe(2);
        session.LastStatementMetrics.BaseRowsFetched.ShouldBe(0);
        result[0].ShouldBe(heap[0]);
        result[1].ShouldBe(heap[1]);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - An oversized folded original cannot invalidate a legal named payload")]
    public async Task ExecuteAsync_OversizedOriginal_ShouldFetchOnlyWhenRequired()
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("oversized", new());
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        await Execute(session, "CREATE TABLE t(k CHAR(5000) COLLATE case_insensitive,n INT,pad TEXT,other TEXT)");
        await Execute(session, "CREATE INDEX ix ON t(k) INCLUDE(n)");
        await Execute(session, "INSERT INTO t VALUES('Hi',7,NULL,NULL)");

        // Act
        var numbers = await Rows(session, "SELECT n FROM t");
        var narrow = session.LastStatementMetrics!;
        var value = await Rows(session, "SELECT k FROM t");

        // Assert
        numbers.Single()[0].ShouldBe(7);
        narrow.IndexEntriesRead.ShouldBe(1);
        narrow.BaseRowsFetched.ShouldBe(0);
        ((string)value.Single()[0]!).TrimEnd().ShouldBe("Hi");
        session.LastStatementMetrics!.BaseRowsFetched.ShouldBe(1);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - A historical key payload survives a kind change, TRUNCATE and DML")]
    public async Task ExecuteAsync_TypeAndTruncate_ShouldRebuildOriginals()
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("rebuild", new());
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        await Execute(session, "CREATE TABLE t(k TIMESTAMP,v INT,other TEXT)");
        await Execute(session, "INSERT INTO t VALUES(TIMESTAMP '2024-01-02 10:00:00',8,'a')");
        await Execute(session, "CREATE INDEX ix ON t(k) INCLUDE(v)");

        // Act
        SqlIndexIncludePayloadTests.CheckPhysical(database, "ix", ["v","k"]).ShouldBe(1);
        await Execute(session, "ALTER TABLE t ALTER COLUMN v TYPE BIGINT");
        SqlIndexIncludePayloadTests.CheckPhysical(database, "ix", ["v","k"]).ShouldBe(1);
        await Execute(session, "TRUNCATE TABLE t");
        await Execute(session, "INSERT INTO t VALUES(TIMESTAMP '2024-01-03 10:00:00',9,'b')");

        // Assert
        SqlIndexIncludePayloadTests.CheckPhysical(database, "ix", ["v","k"]).ShouldBe(1);
        (await Rows(session, "SELECT k,v FROM t")).Single()[1].ShouldBe(9L);
        session.LastStatementMetrics!.BaseRowsFetched.ShouldBe(0);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - A derived aggregate sees the payload of its visible version")]
    public async Task ExecuteAsync_NestedRead_ShouldRespectVersionsAndRollback()
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("versions", new());
        var database = await engine.CreateDatabaseAsync("db");
        await using var reader = await database.CreateSessionAsync();
        await using var writer = await database.CreateSessionAsync();
        await Execute(writer, "CREATE TABLE t(k INT,v INT,pad TEXT)");
        await Execute(writer, "CREATE UNIQUE INDEX ix ON t(k) INCLUDE(v)");
        await Execute(writer, "INSERT INTO t VALUES(1,10,'a')");
        await using var snapshot = await reader.BeginTransactionAsync(IsolationLevel.Snapshot);
        await Check(reader, 10);

        // Act
        await using (var transaction = await writer.BeginTransactionAsync())
        {
            await Execute(writer, "UPDATE t SET v=11");
            await Check(writer, 11);
            await Check(reader, 10);
            await Execute(writer, "SAVEPOINT s");
            await Execute(writer, "UPDATE t SET v=12");
            await Check(writer, 12);
            await Execute(writer, "ROLLBACK TO SAVEPOINT s");
            await Check(writer, 11);
            await transaction.CommitAsync();
        }
        await Execute(writer, "UPDATE t SET v=13");
        await using (var transaction = await writer.BeginTransactionAsync())
        {
            await Execute(writer, "UPDATE t SET v=14");
            await Check(writer, 14);
            await transaction.RollbackAsync();
        }

        // Assert
        await Check(reader, 10);
        await Check(writer, 13);

        static async Task Check(SqlDatabaseSession session, int expected)
        {
            var result = await Rows(session, "SELECT MAX(x.v) FROM (SELECT v FROM t WHERE k=1) x");
            result.Single()[0].ShouldBe(expected);
            session.LastStatementMetrics!.IndexEntriesRead.ShouldBe(1);
            session.LastStatementMetrics.BaseRowsFetched.ShouldBe(0);
        }
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - A write reads its source leaf and fetches the target")]
    [InlineData("INSERT INTO copy SELECT k,v FROM src")]
    [InlineData("CREATE TABLE copied AS SELECT k,v FROM src")]
    [InlineData("UPDATE dst SET v=src.v FROM src WHERE dst.k=src.k RETURNING src.v")]
    [InlineData("DELETE FROM dst USING src WHERE dst.k=src.k RETURNING src.v")]
    [InlineData("MERGE INTO dst USING src ON dst.k=src.k WHEN MATCHED THEN UPDATE SET v=src.v")]
    public async Task ExecuteAsync_WriteSource_ShouldUseTheLeaf(string sql)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("source", new());
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        await Execute(session, "CREATE TABLE src(k INT,v INT,pad TEXT,extra INT,tail INT)");
        await Execute(session, "CREATE INDEX ix ON src(k) INCLUDE(v)");
        await Execute(session, "INSERT INTO src VALUES(1,10,'row',0,0)");
        await Execute(session, "CREATE TABLE dst(k INT PRIMARY KEY,v INT)");
        await Execute(session, "INSERT INTO dst VALUES(1,0)");
        await Execute(session, "CREATE TABLE copy(k INT,v INT)");
        int sources = 0, targets = 0;
        SqlPlanExecutor.RowDecoded = values =>
        {
            if (values.Length == 5) { sources++; }
            else { targets++; }
        };

        // Act
        try
        {
            if (sql.Contains("RETURNING", StringComparison.Ordinal)) { (await Rows(session, sql)).Single()[0].ShouldBe(10); }
            else { await Execute(session, sql); }
        }
        finally { SqlPlanExecutor.RowDecoded = null; }

        // Assert
        sources.ShouldBe(0);
        if (sql.Contains("dst", StringComparison.Ordinal)) { targets.ShouldBeGreaterThan(0); }
        else
        {
            string table = sql.StartsWith("INSERT", StringComparison.Ordinal) ? "copy" : "copied";
            (await Rows(session, $"SELECT v FROM {table}")).Single()[0].ShouldBe(10);
        }
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - A frozen missing value anywhere in the definition excludes leaf access")]
    [InlineData("(m) INCLUDE(k)", "m=7")]
    [InlineData("(k) INCLUDE(m)", "k=1")]
    [InlineData("(k) WHERE m=7", "k=1 AND m=7")]
    public async Task ExecuteAsync_MissingValue_ShouldRequireTheTable(string definition, string predicate)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("missing", new());
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        await Execute(session, "CREATE TABLE t(k INT,pad TEXT)");
        await Execute(session, "INSERT INTO t VALUES(1,'a')");
        await Execute(session, "ALTER TABLE t ADD COLUMN m INT DEFAULT 7");
        await Execute(session, "CREATE INDEX ix ON t" + definition);
        database.Catalog.TryGetTable("dbo", "t", out var table).ShouldBeTrue();
        database.Catalog.TryGetIndex(table.ObjectId, "ix", out var index).ShouldBeTrue();
        var plan = (SqlSelectPlan)new SqlPlanner(database.Catalog, null)
            .Plan(SqlQueryRequest.FromSql("SELECT k FROM t").Statement.SqlExpression);

        // Act
        var rows = await Rows(session, "SELECT k FROM t WHERE " + predicate);

        // Assert
        // Even if only k is requested, the predicate dependency disqualifies the definition.
        database.Definitions.Get(table).GetIndex(index).Supplies(plan.Source.Reads!).ShouldBeFalse();
        rows.Single()[0].ShouldBe(1);
        session.LastStatementMetrics!.BaseRowsFetched.ShouldBe(1);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - A bound scan checks both the table version and the registered tree")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExecuteAsync_UnavailableLeaf_ShouldReadTheBoundTable(bool detach)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("unavailable", new());
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        await Execute(session, "CREATE TABLE t(k INT,pad TEXT)");
        await Execute(session, "INSERT INTO t VALUES(1,'a')");
        await Execute(session, "CREATE INDEX ix ON t(k)");
        var plan = (SqlSelectPlan)new SqlPlanner(database.Catalog, null)
            .Plan(SqlQueryRequest.FromSql("SELECT k FROM t").Statement.SqlExpression);
        var executor = new SqlPlanExecutor(database.DataStorage, database.Catalog, database.IndexManager, database.Definitions);
        var original = executor.FindCoveredAccess(plan.Source, null, CancellationToken.None).ShouldNotBeNull();
        if (!detach) { await Execute(session, "ALTER TABLE t ADD COLUMN extra INT"); }
        await using var transaction = await session.BeginTransactionAsync(CancellationToken.None);
        if (detach)
        {
            await database.IndexManager.DropIndexAsync(transaction.Context, plan.Table.ObjectId, "ix", CancellationToken.None);
        }
        var context = new SqlStatementContext(transaction.Context, database.Coordinator);
        context.Metrics.MeasureSelectReads();

        // Act
        int count = 0;
        await using (var result = (DatabaseResultSet)await executor.ExecuteAsync(plan, context, CancellationToken.None))
        {
            await foreach (var row in result.GetRowsAsync(CancellationToken.None))
            {
                row.GetValue(0).ShouldBe(1);
                count++;
            }
        }

        // Assert
        count.ShouldBe(1);
        executor.FindCoveredAccess(plan.Source, original.Seek, CancellationToken.None).ShouldBeNull();
        context.Metrics.BaseRowsFetched.ShouldBe(1);
        context.Metrics.IndexEntriesRead.ShouldBe(0);
        await transaction.RollbackAsync(CancellationToken.None);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - A scan picks the smallest complete tree and rejects a larger payload")]
    public async Task Explain_Scan_ShouldCompareSizes()
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("size", new());
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        await Execute(session, "CREATE TABLE t(k INT,n INT,pad TEXT)");
        await Execute(session, "CREATE INDEX wide ON t(k) INCLUDE(pad)");
        await Execute(session, "CREATE INDEX narrow ON t(k)");
        await Execute(session, "INSERT INTO t SELECT g,g,RPAD('x',200,'x') FROM generate_series(1,500) g");
        await Execute(session, "CREATE TABLE x(t TIMESTAMP,n INT)");
        await Execute(session, "CREATE INDEX too_wide ON x(t) INCLUDE(n)");
        await Execute(session, "INSERT INTO x VALUES(TIMESTAMP '2021-01-01 00:00:00',1)");

        // Act
        var small = await Rows(session, "EXPLAIN ANALYZE SELECT SUM(k) FROM t");
        var large = await Rows(session, "EXPLAIN ANALYZE SELECT SUM(n) FROM x");

        // Assert
        small.Single(row => Equals(row[2], "IndexOnlyScan"))[4].ShouldBe("narrow");
        large.Single(row => Equals(row[2], "TableScan"))[3].ShouldBe("dbo.x");
        session.LastStatementMetrics!.BaseRowsFetched.ShouldBe(1);
    }
}
