using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;
using Xunit.Abstractions;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Sql.Tests.TestObjects;

namespace Assimalign.Cohesion.Database.Sql.Tests;

[Collection(nameof(SqlDatabaseEventSourceCollection))]
public sealed partial class SqlDmlBatchTests
{
    // Four rows of four integers fill a batch: a 64th of this budget is 1,024 bytes, a row takes 240.
    private const int fourRowBudget = 65536;
    private const int largeBudget = 64 * 1024 * 1024;

    // Twelve rows: k and a are 1 to 12, b is 0 or 1, n is 3.
    private static readonly string[] _setup =
    [
        "CREATE TABLE t(k INT PRIMARY KEY,a INT UNIQUE,b INT,n INT NOT NULL DEFAULT 3)", "CREATE INDEX by_b ON t(b,k)",
        "INSERT INTO t SELECT i,i,i%2,3 FROM generate_series(1,12) s(i)", "CREATE TABLE u(k INT PRIMARY KEY,v INT)",
        "INSERT INTO u SELECT i,i*10 FROM generate_series(1,12) s(i)", "CREATE SEQUENCE s",
    ];

    private readonly ITestOutputHelper _output;

    public SqlDmlBatchTests(ITestOutputHelper output)
    {
        _output = output;
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - UPDATE and DELETE batches: Should change the rows that one bracket would change")]
    [InlineData("UPDATE t SET b=b+5", 3, 12)]
    [InlineData("UPDATE t SET b=b+5 WHERE k>=3 AND k<=10", 2, 8)]
    // The search reads the index whose key the statement moves. No row may come up again.
    [InlineData("UPDATE t SET k=k+1 WHERE k>=1", 6, 12)]
    [InlineData("UPDATE t SET b=b+1 WHERE b>=0", 3, 12)]
    // A row takes the key that a row of a later batch gives up.
    [InlineData("UPDATE t SET k=13-k", 6, 12)]
    [InlineData("UPDATE t SET a=a+1,k=k+1", 6, 12)]
    [InlineData("UPDATE t SET a=13-a WHERE k<>6 AND k<>7", 6, 10)]
    // A subquery may read another table, and a sequence is drawn once for each row.
    [InlineData("UPDATE t SET b=(SELECT v FROM u WHERE u.k=t.k)", 3, 12)]
    [InlineData("UPDATE t SET b=nextval('s')", 3, 12)]
    [InlineData("UPDATE t SET n=DEFAULT,b=NULL WHERE k<=8", 2, 8)]
    // The search may read the table: it ends before the first write.
    [InlineData("UPDATE t SET b=b+1 WHERE EXISTS (SELECT 1 FROM t x WHERE x.k=t.k+1 AND x.b=0)", 2, 6)]
    [InlineData("WITH RECURSIVE x AS (SELECT 1 AS k UNION ALL SELECT t.k FROM t JOIN x ON t.k=x.k+1) UPDATE t SET b=b+1 WHERE k IN (SELECT k FROM x)", 3, 12)]
    // A recursion that the statement does not read delays nothing: x is read before the first write.
    [InlineData("WITH RECURSIVE n AS (SELECT 1 AS i UNION ALL SELECT i+1 FROM n WHERE i<3), x AS (SELECT b FROM t) " +
        "UPDATE t SET b=CASE WHEN k>6 THEN (SELECT SUM(x.b) FROM x) ELSE b+1000 END", 3, 12)]
    [InlineData("UPDATE t SET b=9 WHERE k=100", 0, 0)]
    [InlineData("UPDATE t SET b=9 WHERE k<=4", 0, 4)]
    [InlineData("DELETE FROM t", 3, 12)]
    [InlineData("DELETE FROM t WHERE k>3", 3, 9)]
    [InlineData("DELETE FROM t WHERE EXISTS (SELECT 1 FROM t x WHERE x.k=t.k-1)", 3, 11)]
    [InlineData("DELETE FROM t WHERE k<=4", 0, 4)]
    public async Task ExecuteAsync_SmallBatches_ShouldEqualOneBracket(string statement, int batches, int affected)
    {
        await CompareAsync(_setup, statement, batches, affected);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - UPDATE and DELETE batches: Should return one result in the order of the search")]
    [InlineData("UPDATE t SET b=b+5 RETURNING k,b,a+n", 3, 12)]
    [InlineData("UPDATE t SET a=13-a WHERE k>=3 AND k<=10 RETURNING *", 4, 8)]
    [InlineData("DELETE FROM t RETURNING *", 3, 12)]
    [InlineData("DELETE FROM t WHERE k>=2 RETURNING k,nextval('s')", 3, 11)]
    public async Task ExecuteAsync_Returning_ShouldEqualOneBracket(string statement, int batches, int affected)
    {
        await CompareAsync(_setup, statement, batches, affected);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - UPDATE and DELETE batches: Should keep one bracket where the parts would give another answer")]
    // SET or RETURNING reads the rows that the statement writes, directly or through a function.
    [InlineData("UPDATE t SET b=(SELECT SUM(b) FROM t)", 12)]
    [InlineData("UPDATE t SET b=(SELECT COUNT(*) FROM t x WHERE x.b=t.b)", 12)]
    [InlineData("UPDATE t SET b=total()", 12)]
    [InlineData("UPDATE t SET b=b+1 RETURNING k,total()", 12)]
    [InlineData("DELETE FROM t WHERE k>2 RETURNING k,total()", 10)]
    // A recursion in the statement delays every WITH relation until a row needs it.
    [InlineData("WITH RECURSIVE x AS (SELECT k,b FROM t WHERE k=1 UNION ALL SELECT t.k,t.b FROM t JOIN x ON t.k=x.k+1) " +
        "UPDATE t SET b=CASE WHEN k>6 THEN (SELECT SUM(x.b) FROM x WHERE x.k<=t.k) ELSE b+1000 END", 12)]
    [InlineData("WITH RECURSIVE n AS (SELECT 1 AS i UNION ALL SELECT i+1 FROM n WHERE i<3), x AS (SELECT b FROM t) " +
        "UPDATE t SET b=CASE WHEN k>6 THEN (SELECT SUM(x.b) FROM x,n WHERE n.i=1) ELSE b+1000 END", 12)]
    // The numbers of RETURNING come after those of SET.
    [InlineData("UPDATE t SET b=nextval('s') RETURNING k,b,nextval('s')", 12)]
    public async Task ExecuteAsync_ReadsWrittenRows_ShouldKeepOneBracket(string statement, int affected)
    {
        await CompareAsync([.. _setup, "CREATE FUNCTION total() RETURNS BIGINT LANGUAGE SQL STABLE RETURN (SELECT SUM(b) FROM t)"],
            statement, batches: 0, affected);
    }

    // A function of the application can send SQL itself, so it counts as a read of the table.
    [Theory(DisplayName = "Cohesion Test [Sql] - UPDATE and DELETE batches: Should keep one bracket while a function of the application runs")]
    [InlineData("UPDATE d SET v=probe(k)", 0)]
    [InlineData("UPDATE d SET v=DEFAULT", 0)]
    [InlineData("DELETE FROM d RETURNING probe(k)", 0)]
    [InlineData("UPDATE d SET n=DEFAULT WHERE probe(k)>0", 3)]
    [InlineData("DELETE FROM d WHERE probe(k)>0", 3)]
    public async Task ExecuteAsync_ApplicationFunction_ShouldKeepOneBracket(string statement, int batches)
    {
        // Arrange
        var builder = SqlDatabaseEngine.CreateBuilder("application");
        builder.Options.StatementMemoryBudget = fourRowBudget;
        builder.Functions.Add(SqlScalarFunction.Create("probe", static (int value) => value, SqlFunctionVolatility.Immutable));
        await using var engine = await builder.BuildAsync(CancellationToken.None);
        await using var session = await (await engine.CreateDatabaseAsync("db")).CreateSessionAsync();
        await SetupAsync(session, "CREATE TABLE d(k INT PRIMARY KEY,v INT DEFAULT probe(1),n INT DEFAULT 3,w INT)",
            "INSERT INTO d SELECT i,i,i,i FROM generate_series(1,12) s(i)");
        int written = 0;
        SqlPlanExecutor.BetweenDmlBatches = () => { written++; return Task.CompletedTask; };

        // Act
        long affected;
        try { affected = (await session.ExecuteAsync(statement)).AffectedCount; }
        finally { SqlPlanExecutor.BetweenDmlBatches = null; }

        // Assert
        affected.ShouldBe(12);
        written.ShouldBe(batches);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - UPDATE batches: Should keep unique indexes right at the end of the statement")]
    // The key stays and the row enters or leaves the index: row 12 leaves in the last batch.
    [InlineData("CREATE UNIQUE INDEX one ON t(n) WHERE a>11", "UPDATE t SET a=13-a", 6)]
    [InlineData("CREATE UNIQUE INDEX one ON t(n) WHERE a>11", "UPDATE t SET b=b+1", 6)]
    [InlineData("CREATE UNIQUE INDEX pair ON t(b,a)", "UPDATE t SET a=13-a", 6)]
    [InlineData("CREATE UNIQUE INDEX covering ON t(k) INCLUDE(b,n)", "UPDATE t SET b=b+7,n=4", 3)]
    [InlineData("ALTER TABLE t ADD COLUMN g INT GENERATED ALWAYS AS (a*2) STORED UNIQUE", "UPDATE t SET a=13-a", 0)]
    public async Task ExecuteAsync_UniqueIndex_ShouldJudgeTheEnd(string index, string statement, int batches)
    {
        // Arrange: a fifth column makes three rows a batch.
        int count = index.StartsWith("ALTER", StringComparison.Ordinal) ? 8 : batches;

        // Act and assert
        await CompareAsync([.. _setup, index], statement, count, affected: 12);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - UPDATE and DELETE batches: Should judge foreign keys as one bracket would")]
    // Rows of the other table are there before and after, whatever the order.
    [InlineData("CREATE TABLE c(k INT REFERENCES u(k),v INT);INSERT INTO c SELECT i,i FROM generate_series(1,12) s(i)", "UPDATE c SET k=13-k", 12, true)]
    // The rows of a table that refers to itself, and NO ACTION, need every new row: they keep one bracket.
    [InlineData("CREATE TABLE c(k INT PRIMARY KEY,p INT REFERENCES c(k));INSERT INTO c SELECT i,13-i FROM generate_series(1,12) s(i)",
        "UPDATE c SET k=k+20,p=p+20", 12, false)]
    [InlineData("CREATE TABLE c(k INT PRIMARY KEY,p INT REFERENCES c(k));INSERT INTO c SELECT i,13-i FROM generate_series(1,12) s(i)", "DELETE FROM c", 12, false)]
    [InlineData("CREATE TABLE c(k INT PRIMARY KEY,v INT);INSERT INTO c SELECT i,i FROM generate_series(1,12) s(i);" +
        "CREATE TABLE d(k INT REFERENCES c(k));INSERT INTO d VALUES(1),(12)", "UPDATE c SET k=13-k", 12, false)]
    // RESTRICT is never deferred. Row 1 takes the key of row 5, which a later batch gives up.
    [InlineData("CREATE TABLE c(k INT PRIMARY KEY,p INT REFERENCES c(k) ON UPDATE RESTRICT DEFERRABLE INITIALLY DEFERRED,v INT);INSERT INTO c SELECT i,NULL,i FROM generate_series(1,12) s(i)",
        "UPDATE c SET k=k+4,p=CASE WHEN k<=4 THEN k+8 END", 12, false)]
    // A deferred key waits for COMMIT, so its rows can come in batches.
    [InlineData("CREATE TABLE c(k INT PRIMARY KEY,p INT REFERENCES c(k) DEFERRABLE INITIALLY DEFERRED);INSERT INTO c SELECT i,13-i FROM generate_series(1,12) s(i)",
        "UPDATE c SET k=k+20,p=p+20", 12, true)]
    [InlineData("CREATE TABLE c(k INT PRIMARY KEY,v INT);INSERT INTO c SELECT i,i FROM generate_series(1,12) s(i);" +
        "CREATE TABLE d(k INT REFERENCES c(k) DEFERRABLE INITIALLY DEFERRED);INSERT INTO d VALUES(1),(12)", "UPDATE c SET k=13-k", 12, true)]
    // The keys that the rows refer to stay where they are.
    [InlineData("CREATE TABLE c(k INT PRIMARY KEY,p INT REFERENCES c(k),v INT);INSERT INTO c SELECT i,13-i,i FROM generate_series(1,12) s(i)",
        "UPDATE c SET p=1+k%12", 12, true)]
    [InlineData("CREATE TABLE c(k INT PRIMARY KEY,p INT REFERENCES c(k),v INT);INSERT INTO c SELECT i,13-i,i FROM generate_series(1,12) s(i)",
        "UPDATE c SET v=v+1", 12, true)]
    public async Task ExecuteAsync_ForeignKeys_ShouldEqualOneBracket(string tables, string statement, int affected, bool batched)
    {
        await CompareAsync([.. _setup, .. tables.Split(';')], statement, batched ? -1 : 0, affected, "c");
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - UPDATE and DELETE batches: Should store large values and drop those that a failure leaves")]
    [InlineData(fourRowBudget)]
    [InlineData(1024 * 1024)]
    [InlineData(largeBudget)]
    public async Task ExecuteAsync_LargeValues_ShouldKeepEveryValue(int budget)
    {
        // Arrange: the values move out of the row, and half of them were outside before.
        await using var engine = SqlDatabaseEngine.Create("large", new() { StatementMemoryBudget = budget });
        await using var session = await (await engine.CreateDatabaseAsync("db")).CreateSessionAsync();
        await SetupAsync(session, "CREATE SEQUENCE s", "CREATE TABLE d(k INT PRIMARY KEY,v TEXT,n INT CHECK(n<40),e INT UNIQUE)",
            "INSERT INTO d SELECT i,CASE WHEN i%2=0 THEN RPAD(CAST(i AS TEXT),12000,'x') ELSE CAST(i AS TEXT) END,i,i FROM generate_series(1,40) s(i) WHERE i<40");
        int batches = 0;
        SqlPlanExecutor.BetweenDmlBatches = () => { batches++; return Task.CompletedTask; };

        // Act
        long grown, deleted;
        DatabaseException failure;
        try
        {
            // The odd rows fit one batch until they grow. Each row takes the unique value of another one.
            grown = (await session.ExecuteAsync("UPDATE d SET v=RPAD(v,14000,'y'),n=nextval('s'),e=40-e WHERE k%2=1")).AffectedCount;
            grown += (await session.ExecuteAsync("UPDATE d SET v=RPAD(v,14000,'y'),n=nextval('s'),e=40-e WHERE k%2=0")).AffectedCount;
            failure = await Should.ThrowAsync<DatabaseException>(() => session.ExecuteAsync("UPDATE d SET v=RPAD(v,15000,'z'),n=n+1").AsTask());
            deleted = (await session.ExecuteAsync("DELETE FROM d WHERE k>30")).AffectedCount;
        }
        finally { SqlPlanExecutor.BetweenDmlBatches = null; }

        // Assert
        grown.ShouldBe(39);
        deleted.ShouldBe(9);
        failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS03038");
        (batches > 0).ShouldBe(budget != largeBudget);
        session.LastStatementMetrics!.HashMemoryBytes.ShouldBe(0);
        (await ReadAsync(session, "SELECT COUNT(*),MAX(k) FROM d")).ShouldBe(new int[][] { [30, 30] });
        for (int k = 1; k <= 30; k++)
        {
            // The small budget holds one value at a time.
            var row = (await SqlPredicateExecutionTests.RowsAsync(session, $"SELECT k,v,n FROM d WHERE k={k}")).ShouldHaveSingleItem();
            string before = k % 2 == 0 ? k.ToString(CultureInfo.InvariantCulture).PadRight(12000, 'x') : k.ToString(CultureInfo.InvariantCulture);
            row[1].ShouldBe(before.PadRight(14000, 'y'));
            // No new row was computed twice.
            row[2].ShouldBe(k % 2 == 1 ? (k + 1) / 2 : 20 + (k / 2));
            (await ReadAsync(session, $"SELECT k FROM d WHERE e={40 - k}")).ShouldBe(new int[][] { [k] });
        }
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - UPDATE batches: Should compute every large value from the rows before the statement")]
    public async Task ExecuteAsync_LargeValuesFromTheTable_ShouldKeepOneBracket()
    {
        // Arrange: a twelfth of the budget holds seven of the new values.
        await using var engine = SqlDatabaseEngine.Create("large", new() { StatementMemoryBudget = 1024 * 1024 });
        await using var session = await (await engine.CreateDatabaseAsync("db")).CreateSessionAsync();
        await SetupAsync(session, "CREATE TABLE d(k INT PRIMARY KEY,v TEXT)", "INSERT INTO d SELECT i,CAST(i AS TEXT) FROM generate_series(1,9) s(i)");
        int batches = 0;
        SqlPlanExecutor.BetweenDmlBatches = () => { batches++; return Task.CompletedTask; };

        // Act
        long affected;
        try { affected = (await session.ExecuteAsync("UPDATE d SET v=RPAD(v,14000,'y')||(SELECT SUM(LENGTH(x.v)) FROM d x WHERE x.k<=d.k)")).AffectedCount; }
        finally { SqlPlanExecutor.BetweenDmlBatches = null; }

        // Assert: the text of each row was one character long.
        affected.ShouldBe(9);
        batches.ShouldBe(0);
        for (int k = 1; k <= 9; k++)
        {
            string text = k.ToString(CultureInfo.InvariantCulture);
            var row = (await SqlPredicateExecutionTests.RowsAsync(session, $"SELECT v FROM d WHERE k={k}")).ShouldHaveSingleItem();
            row[0].ShouldBe(text.PadRight(14000, 'y') + text);
        }
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - UPDATE and DELETE batches: Should write a row that is larger than a batch alone")]
    public async Task ExecuteAsync_WideRow_ShouldFillItsBatch()
    {
        // Arrange: the third row takes more than the batch of 1,024 bytes.
        await using var engine = SqlDatabaseEngine.Create("wide", new() { StatementMemoryBudget = fourRowBudget });
        await using var session = await (await engine.CreateDatabaseAsync("db")).CreateSessionAsync();
        await SetupAsync(session, "CREATE TABLE d(k INT PRIMARY KEY,v TEXT)",
            "INSERT INTO d SELECT i,CASE WHEN i=3 THEN RPAD('w',1000,'w') ELSE 'w' END FROM generate_series(1,6) s(i)");
        int written = 0;
        SqlPlanExecutor.BetweenDmlBatches = () => { written++; return Task.CompletedTask; };

        // Act
        long updated;
        try { updated = (await session.ExecuteAsync("UPDATE d SET v=v")).AffectedCount; }
        finally { SqlPlanExecutor.BetweenDmlBatches = null; }

        // Assert: rows 1 and 2, row 3, rows 4 to 6.
        updated.ShouldBe(6);
        written.ShouldBe(3);
        (await ReadAsync(session, "SELECT k,LENGTH(v) FROM d WHERE k>=2 AND k<=4 ORDER BY k")).ShouldBe(new int[][] { [2, 1], [3, 1000], [4, 1] });
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - UPDATE and DELETE batches: Should write at most 1,024 rows at a time")]
    [InlineData("UPDATE d SET v=v+1", 2048, 2)]
    [InlineData("UPDATE d SET v=v+1", 2049, 3)]
    [InlineData("DELETE FROM d", 2049, 3)]
    public async Task ExecuteAsync_ManySmallRows_ShouldLimitTheBatch(string statement, int rows, int batches)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("many", new() { StatementMemoryBudget = largeBudget });
        await using var session = await (await engine.CreateDatabaseAsync("db")).CreateSessionAsync();
        await SetupAsync(session, "CREATE TABLE d(v INT)", $"INSERT INTO d SELECT 1 FROM generate_series(1,{rows}) s(i)");
        int written = 0;
        SqlPlanExecutor.BetweenDmlBatches = () => { written++; return Task.CompletedTask; };

        // Act
        long affected;
        try { affected = (await session.ExecuteAsync(statement)).AffectedCount; }
        finally { SqlPlanExecutor.BetweenDmlBatches = null; }

        // Assert
        affected.ShouldBe(rows);
        written.ShouldBe(batches);
        (await ReadAsync(session, "SELECT COUNT(*) FROM d WHERE v<>2"))[0][0].ShouldBe(0);
    }

    // Runs the statement in batches and in one bracket, alone and inside a transaction.
    private static async Task CompareAsync(string[] setup, string statement, int batches, int affected, string table = "t")
    {
        var answers = new List<string>();
        foreach (int budget in new[] { fourRowBudget, largeBudget })
        {
            foreach (bool transaction in new[] { false, true })
            {
                // Arrange
                await using var engine = SqlDatabaseEngine.Create("batches", new() { StatementMemoryBudget = budget });
                var database = await engine.CreateDatabaseAsync("db");
                await using var session = await database.CreateSessionAsync();
                await SetupAsync(session, setup);
                if (transaction) { await SetupAsync(session, "BEGIN"); }
                int written = 0;
                SqlPlanExecutor.BetweenDmlBatches = () => { written++; return Task.CompletedTask; };

                // Act
                DatabaseResult result;
                string returned = string.Empty;
                try
                {
                    result = await session.ExecuteAsync(statement);
                    if (result is DatabaseResultSet rows)
                    {
                        await using var reader = rows;
                        await foreach (var row in reader.GetRowsAsync(CancellationToken.None))
                        { returned += string.Join(':', Enumerable.Range(0, row.FieldCount).Select(row.GetValue)) + " "; }
                    }
                }
                finally { SqlPlanExecutor.BetweenDmlBatches = null; }
                session.LastStatementMetrics!.HashMemoryBytes.ShouldBe(0);
                if (transaction) { await SetupAsync(session, "COMMIT"); }

                // Assert
                result.AffectedCount.ShouldBe(affected);
                if (budget == largeBudget) { written.ShouldBe(0); }
                else if (batches >= 0) { written.ShouldBe(batches); }
                else { written.ShouldBeGreaterThan(1); }
                await using var other = await database.CreateSessionAsync();
                var stored = await SqlPredicateExecutionTests.RowsAsync(other, $"SELECT * FROM {table} ORDER BY k");
                string answer = returned + "| " + string.Join(' ', stored.Select(static row => string.Join(':', row)));
                foreach (var row in stored)
                {
                    (await ReadAsync(other, $"SELECT COUNT(*) FROM {table} WHERE k={row[0]}"))[0][0].ShouldBe(1);
                    if (table == "t" && row[2] is not null) { (await ReadAsync(other, $"SELECT COUNT(*) FROM t WHERE b={row[2]} AND k={row[0]}"))[0][0].ShouldBe(1); }
                    if (table == "t") { (await ReadAsync(other, $"SELECT k FROM t WHERE a={row[1]}")).ShouldBe(new int[][] { [(int)row[0]!] }); }
                }
                answers.Add(answer);
            }
        }
        answers.Distinct().ShouldHaveSingleItem();
    }

    private static async Task SetupAsync(SqlDatabaseSession session, params string[] statements)
    {
        foreach (string sql in statements)
        {
            var result = await session.ExecuteAsync(sql, cancellationToken: CancellationToken.None);
            result.Status.ShouldBe(DatabaseResultStatus.Success, sql);
        }
    }

    private static Task<int[][]> ReadAsync(SqlDatabaseSession session, string sql)
        => SqlDmlSourceMemoryFixture.ReadAsync(session, sql);
}
