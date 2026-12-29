using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Transactions;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Database.Sql.Tests;

/// <summary>Compares scalar assignments and insert rows with PostgreSQL and exercises their statement lifetime.</summary>
public sealed class SqlScalarDmlTests
{
    [Theory(DisplayName = "Cohesion Test [Sql] - Scalar DML matches PostgreSQL's table contents and cardinality errors")]
    [InlineData(false, 166)]
    [InlineData(true, 82)]
    public async Task Execute_RecordedStatements_ShouldMatchPostgres(bool insert, int expectedCases)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("dml-oracle", new());
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        string[] lines = File.ReadAllLines(FixturePath());
        foreach (string line in lines.Where(line => line.StartsWith("# setup\t", StringComparison.Ordinal)))
        {
            await session.ExecuteAsync(line[8..], cancellationToken: CancellationToken.None);
        }
        const string query = "SELECT id, x, y FROM t ORDER BY id";
        string original = await RowsAsync(session, query);
        int cases = 0;

        // Act / Assert
        foreach (string line in lines.Where(line => !line.StartsWith('#')))
        {
            string[] entry = line.Split('\t');
            string sql = entry[1];
            if (sql.Contains("INSERT INTO t", StringComparison.Ordinal) != insert) { continue; }
            await using var transaction = await session.BeginTransactionAsync(CancellationToken.None);
            if (entry[0] == "21000")
            {
                var error = await Should.ThrowAsync<DatabaseException>(() => session.ExecuteAsync(sql).AsTask());
                error.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS02046", sql);
                (await RowsAsync(session, query)).ShouldBe(original, sql);
            }
            else
            {
                entry[0].ShouldBe("00000", sql);
                await session.ExecuteAsync(sql, cancellationToken: CancellationToken.None);
                (await RowsAsync(session, query)).ShouldBe(entry[2], sql);
            }
            await transaction.RollbackAsync(CancellationToken.None);
            cases++;
        }
        cases.ShouldBe(expectedCases);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Scalar assignments see earlier statements and never revisit a moved index entry")]
    [InlineData(IsolationLevel.ReadCommitted, false)]
    [InlineData(IsolationLevel.ReadCommitted, true)]
    [InlineData(IsolationLevel.Snapshot, false)]
    [InlineData(IsolationLevel.Snapshot, true)]
    public async Task Update_ReadingAssignedColumn_ShouldUseOriginalRows(IsolationLevel isolation, bool indexed)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("snapshot", new());
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        await session.ExecuteAsync("CREATE TABLE t(id INT PRIMARY KEY, x INT)");
        if (indexed) { await session.ExecuteAsync("CREATE INDEX by_x ON t(x)"); }
        await session.ExecuteAsync("INSERT INTO t VALUES (3,3), (1,1), (2,2)");
        // Keep the moving keys selective so the indexed target actually takes a seek.
        await session.ExecuteAsync("INSERT INTO t VALUES " + string.Join(',', Enumerable.Range(1, 100).Select(id => $"({-id},-1000)")));
        await using var transaction = await session.BeginTransactionAsync(isolation, CancellationToken.None);
        await session.ExecuteAsync("UPDATE t SET x = x + 10 WHERE id > 0");

        // Act
        const string sql = "UPDATE t SET x = 100 + " +
            "(SELECT COUNT(*) FROM t AS p WHERE p.x >= 11 AND p.x < 50 AND t.id > 0) WHERE x >= 11";
        string plan = await RowsAsync(session, "EXPLAIN " + sql);
        var update = await session.ExecuteAsync(sql);

        // Assert
        if (indexed) { plan.ShouldContain("by_x"); }
        update.AffectedCount.ShouldBe(3);
        (await RowsAsync(session, "SELECT id,x FROM t WHERE id > 0 ORDER BY id")).ShouldBe("1,103;2,103;3,103");
        await transaction.RollbackAsync(CancellationToken.None);
        (await RowsAsync(session, "SELECT id,x FROM t WHERE id > 0 ORDER BY id")).ShouldBe("1,1;2,2;3,3");
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - A SET subquery reads an ordered index before moving its target keys")]
    public async Task Update_IndexedSourceAndTarget_ShouldMaterializeBeforeWrite()
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("indexed-assignment", new());
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        await session.ExecuteAsync("CREATE TABLE t(x INT)");
        await session.ExecuteAsync("CREATE INDEX ix ON t(x)");
        await session.ExecuteAsync("INSERT INTO t VALUES " + string.Join(',', Enumerable.Range(1, 64).Select(n => $"({n})")));
        const string sql = "WITH hi AS (SELECT x FROM t ORDER BY x DESC LIMIT 1) " +
            "UPDATE t SET x=(SELECT x FROM hi) WHERE x<=10";

        // Act
        string plan = await RowsAsync(session, "EXPLAIN " + sql);
        var update = await session.ExecuteAsync(sql);

        // Assert
        plan.ShouldContain("IndexOnlyScan,dbo.t,ix,; direction=backward; sort_removed=true");
        plan.ShouldContain("IndexSeek,dbo.t,ix");
        update.AffectedCount.ShouldBe(10);
        (await RowsAsync(session, "SELECT COUNT(*) FROM t WHERE x=64")).ShouldBe("11");
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - A volatile scalar SET runs once per occurrence and VALUES occurrences are distinct")]
    public async Task Execute_VolatileSubqueries_ShouldCountReachedOccurrences()
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("volatile-assignment", new());
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        await session.ExecuteAsync("CREATE SEQUENCE s");
        await session.ExecuteAsync("CREATE TABLE t(id INT, x BIGINT)");
        await session.ExecuteAsync("INSERT INTO t VALUES (1,0),(2,0),(3,0)");

        // Act
        await session.ExecuteAsync("UPDATE t SET x=(SELECT nextval('s')) WHERE id<0");
        await session.ExecuteAsync("UPDATE t SET x=(SELECT nextval('s'))");
        await session.ExecuteAsync("INSERT INTO t VALUES (4,(SELECT nextval('s'))), (5,(SELECT nextval('s')))");

        await session.ExecuteAsync("INSERT INTO t VALUES (6, nextval('s') - (SELECT nextval('s')))");
        await session.ExecuteAsync("UPDATE t SET x = nextval('s') - (SELECT nextval('s')) WHERE id=1");
        await session.ExecuteAsync("INSERT INTO t VALUES (7, CASE WHEN TRUE THEN nextval('s') - (SELECT nextval('s')) " +
            "ELSE (SELECT nextval('s')) END)");

        // Assert
        (await RowsAsync(session, "SELECT id,x FROM t ORDER BY id")).ShouldBe("1,-1;2,1;3,1;4,2;5,3;6,-1;7,-1");
        (await RowsAsync(session, "SELECT currval('s')")).ShouldBe("9");
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - VALUES children see CTEs and the target before upsert arbitration")]
    public async Task Insert_CteValuesAndConflict_ShouldUseOriginalCandidates()
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("scalar-upsert", new());
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        await session.ExecuteAsync("CREATE TABLE t(id INT PRIMARY KEY, x INT)");
        await session.ExecuteAsync("INSERT INTO t VALUES(1,10)");

        // Act
        await session.ExecuteAsync("WITH c AS (SELECT MAX(x)+1 AS x FROM t) INSERT INTO t VALUES " +
            "(1,(SELECT x FROM c)), (2,(SELECT MAX(x) FROM t)) ON CONFLICT(id) DO UPDATE SET x=excluded.x");

        // Assert
        (await RowsAsync(session, "SELECT id,x FROM t ORDER BY id")).ShouldBe("1,11;2,10");
        var error = await Should.ThrowAsync<DatabaseParseException>(() => session.ExecuteAsync(
            "INSERT INTO t VALUES(1,20) ON CONFLICT(id) DO UPDATE SET x=(SELECT excluded.x)").AsTask());
        error.Diagnostics.ShouldContain(d => d.Code == "CK00001");
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Scalar assignments flow through RETURNING, CHECK and foreign-key timing")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Update_ReturningAndConstraints_ShouldApplyToAssignedValue(bool deferred)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("constrained-assignment", new());
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        await session.ExecuteAsync("CREATE TABLE p(k INT PRIMARY KEY)");
        await session.ExecuteAsync("CREATE TABLE t(id INT PRIMARY KEY, x INT CHECK (x > 0), " +
            "CONSTRAINT fk FOREIGN KEY(x) REFERENCES p(k)" + (deferred ? " DEFERRABLE INITIALLY DEFERRED)" : ")"));
        await session.ExecuteAsync("INSERT INTO p VALUES(1),(2)");
        await session.ExecuteAsync("INSERT INTO t VALUES(1,1),(2,1)");
        await using var tx = await session.BeginTransactionAsync(CancellationToken.None);

        // Act / Assert
        (await RowsAsync(session, "UPDATE t SET x=(SELECT MAX(k) FROM p) WHERE id=2 RETURNING id,x")).ShouldBe("2,2");
        var check = await Should.ThrowAsync<DatabaseException>(() => session.ExecuteAsync("UPDATE t SET x=(SELECT -1)").AsTask());
        check.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS03038");
        const string missing = "UPDATE t SET x=(SELECT MAX(k)+1 FROM p) WHERE id=1 RETURNING x";
        if (deferred)
        {
            (await RowsAsync(session, missing)).ShouldBe("3");
            var fk = await Should.ThrowAsync<DatabaseException>(() => session.ExecuteAsync("SET CONSTRAINTS fk IMMEDIATE").AsTask());
            fk.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS03039");
            await session.ExecuteAsync("INSERT INTO p VALUES(3)");
        }
        else
        {
            var fk = await Should.ThrowAsync<DatabaseException>(() => RowsAsync(session, missing));
            fk.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS03039");
        }
        await tx.CommitAsync(CancellationToken.None);
        (await RowsAsync(session, "SELECT id,x FROM t ORDER BY id")).ShouldBe(deferred ? "1,3;2,2" : "1,1;2,2");
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Cancellation in the third SET child releases the statement grant and stages no writes")]
    public async Task Update_CancelledChild_ShouldReleaseMemoryAndPreserveRows()
    {
        // Arrange
        using var stop = new CancellationTokenSource();
        var probe = new CorrelationCancellationFunction(stop);
        var builder = SqlDatabaseEngine.CreateBuilder("cancel-assignment");
        builder.Functions.Add(probe);
        await using var engine = await builder.BuildAsync();
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        await session.ExecuteAsync("CREATE TABLE t(id INT, x INT)");
        await session.ExecuteAsync("INSERT INTO t VALUES(1,0),(2,0),(3,0),(4,0)");
        await using var tx = await session.BeginTransactionAsync(CancellationToken.None);

        // Act
        var error = await Should.ThrowAsync<OperationCanceledException>(() => session.ExecuteAsync(
            "UPDATE t SET x=(SELECT t.id WHERE cancel_third(t.id))", cancellationToken: stop.Token).AsTask());

        // Assert
        probe.Calls.ShouldBe(3);
        error.CancellationToken.ShouldBe(stop.Token);
        session.LastStatementMetrics!.HashMemoryBytes.ShouldBe(0);
        (await RowsAsync(session, "SELECT x FROM t ORDER BY id")).ShouldBe("0;0;0;0");
        await tx.CommitAsync(CancellationToken.None);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - An over-budget SET child releases its grant and leaves every row intact")]
    public async Task Update_OverBudgetChild_ShouldReleaseMemoryAndPreserveRows()
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("assignment-budget", new() { StatementMemoryBudget = 8192 });
        TestObjects.SqlExecutionBudget.UseDefaultParseLimit(engine);
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        await session.ExecuteAsync("CREATE TABLE t(id INT, x INT)");
        await session.ExecuteAsync("CREATE TABLE u(n INT)");
        await session.ExecuteAsync("INSERT INTO t VALUES(1,0),(2,0)");
        await session.ExecuteAsync("INSERT INTO u VALUES " + string.Join(',', Enumerable.Range(1, 256).Select(n => $"({n})")));
        await using var tx = await session.BeginTransactionAsync(CancellationToken.None);

        // Act
        var failure = await Should.ThrowAsync<DatabaseException>(() => session.ExecuteAsync(
            "UPDATE t SET x=(SELECT MAX(r) FROM (SELECT ROW_NUMBER() OVER (ORDER BY n) AS r FROM u) ranked)").AsTask());

        // Assert
        failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS05079");
        session.LastStatementMetrics!.HashMemoryBytes.ShouldBe(0);
        (await RowsAsync(session, "SELECT x FROM t ORDER BY id")).ShouldBe("0;0");
        await tx.CommitAsync(CancellationToken.None);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - MERGE matched updates and candidate inserts see one target image")]
    public async Task Merge_AssignmentAndValues_ShouldSeeOriginalTarget()
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("merge-image", new());
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        await session.ExecuteAsync("CREATE TABLE t(id INT PRIMARY KEY, x INT)");
        await session.ExecuteAsync("CREATE TABLE s(id INT)");
        await session.ExecuteAsync("INSERT INTO t VALUES(1,8),(2,7)");
        await session.ExecuteAsync("INSERT INTO s VALUES(1),(2),(3)");

        // Act
        await session.ExecuteAsync("MERGE INTO t USING s ON s.id=t.id " +
            "WHEN MATCHED THEN UPDATE SET x=(SELECT MAX(p.x)+s.id FROM t p) " +
            "WHEN NOT MATCHED THEN INSERT VALUES(s.id,(SELECT MAX(p.x)+s.id FROM t p))");

        // Assert
        (await RowsAsync(session, "SELECT id,x FROM t ORDER BY id")).ShouldBe("1,9;2,10;3,11");
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - EXPLAIN visits every scalar assignment or inserted value without executing it")]
    [InlineData("UPDATE t SET x=(SELECT 1/0 FROM a), id=(SELECT t.id FROM b)")]
    [InlineData("UPDATE t SET x=(SELECT s.id FROM a), id=(SELECT t.id FROM b) FROM s WHERE s.id=t.id")]
    [InlineData("INSERT INTO t VALUES(1,(SELECT 1/0 FROM a)), (2,(SELECT 1/0 FROM b))")]
    [InlineData("MERGE INTO t USING s ON s.id=t.id WHEN MATCHED THEN UPDATE SET x=(SELECT s.id FROM a) WHEN NOT MATCHED THEN INSERT VALUES(s.id,(SELECT s.id FROM b))")]
    public async Task Explain_DmlSubqueries_ShouldDescribeBothChildren(string sql)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("explain-assignment", new());
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        foreach (string table in new[] { "t", "s", "a", "b" })
        {
            await session.ExecuteAsync($"CREATE TABLE {table}(id INT, x INT)");
            await session.ExecuteAsync($"INSERT INTO {table} VALUES(1,1)");
        }

        // Act
        string plan = await RowsAsync(session, "EXPLAIN " + sql);

        // Assert
        plan.ShouldContain("dbo.a");
        plan.ShouldContain("dbo.b");
        (await RowsAsync(session, "SELECT id,x FROM t")).ShouldBe("1,1");
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Row assignments reject the opening parenthesis before target binding")]
    public async Task Update_RowValuedAssignment_ShouldReportSyntaxBeforeBinding()
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("assignment-syntax", new());
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();

        // Act
        var failure = await Should.ThrowAsync<DatabaseParseException>(() => session.ExecuteAsync(
            "UPDATE absent SET (a,b) = (SELECT 1,2)").AsTask());

        // Assert
        failure.Diagnostics.ShouldContain(diagnostic => diagnostic.Code == "CS00003");
    }

    private static string FixturePath([CallerFilePath] string source = "")
        => Path.Combine(Path.GetDirectoryName(source)!, "TestObjects", "ScalarDmlPostgres16_15.tsv");

    private static async Task<string> RowsAsync(SqlDatabaseSession session, string sql)
    {
        await using var result = (DatabaseResultSet)await session.ExecuteAsync(sql, cancellationToken: CancellationToken.None);
        var rows = new List<string>();
        await foreach (var row in result.GetRowsAsync(CancellationToken.None))
        {
            rows.Add(string.Join(',', Enumerable.Range(0, row.FieldCount).Select(i => row.GetValue(i) is { } value
                ? Convert.ToString(value, CultureInfo.InvariantCulture) : "NULL")));
        }
        return string.Join(';', rows);
    }
}
