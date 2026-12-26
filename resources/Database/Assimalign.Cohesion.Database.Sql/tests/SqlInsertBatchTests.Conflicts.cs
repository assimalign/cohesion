using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Sql.Tests.TestObjects;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Sql.Tests;

public sealed partial class SqlInsertBatchTests
{
    // Three rows of two integers fill a batch: a 64th of this budget is 1,024 bytes, a row takes 272.
    private const int threeRowBudget = 65536;

    [Theory(DisplayName = "Cohesion Test [Sql] - INSERT SELECT batches: Should write ON CONFLICT, self references and RETURNING calls as one statement would")]
    // Rows 2 and 8 exist already. 1 and 5 come twice, in different batches. The last batch is row 8 alone.
    [InlineData("INSERT INTO dst(i,v) SELECT i,v FROM src ON CONFLICT DO NOTHING", 3, 6,
        "1:10 2:-2 3:30 4:40 5:50 6:60 7:70 8:-8")]
    [InlineData("INSERT INTO dst(i,v) SELECT i,v FROM src ON CONFLICT(i) DO NOTHING", 3, 6,
        "1:10 2:-2 3:30 4:40 5:50 6:60 7:70 8:-8")]
    [InlineData("INSERT INTO dst(i,v) SELECT DISTINCT i,i FROM src ON CONFLICT(i) DO UPDATE SET v=dst.v+EXCLUDED.v", 3, 8,
        "1:1 2:0 3:3 4:4 5:5 6:6 7:7 8:0")]
    [InlineData("INSERT INTO dst(i,v) SELECT DISTINCT i,i FROM src ON CONFLICT(i) DO UPDATE SET v=EXCLUDED.v WHERE dst.v<-2", 3, 7,
        "1:1 2:-2 3:3 4:4 5:5 6:6 7:7 8:8")]
    // WITH before and after INSERT, and a recursive one.
    [InlineData("WITH c AS (SELECT DISTINCT i FROM src) INSERT INTO dst(i,v) SELECT i,i FROM c ON CONFLICT(i) DO UPDATE SET v=EXCLUDED.v+100", 3, 8,
        "1:1 2:102 3:3 4:4 5:5 6:6 7:7 8:108")]
    [InlineData("INSERT INTO dst(i,v) WITH c AS (SELECT i,v FROM src) SELECT i,v FROM c ON CONFLICT DO NOTHING", 3, 6,
        "1:10 2:-2 3:30 4:40 5:50 6:60 7:70 8:-8")]
    [InlineData("INSERT INTO dst(i,v) WITH RECURSIVE c(i) AS (SELECT 1 UNION ALL SELECT i+1 FROM c WHERE i<8) SELECT i,i FROM c ON CONFLICT(i) DO UPDATE SET v=0", 3, 8,
        "1:1 2:0 3:3 4:4 5:5 6:6 7:7 8:0")]
    // The source reads the target, so it ends before the first write.
    [InlineData("INSERT INTO dst(i,v) SELECT DISTINCT s.i,s.i*(SELECT COUNT(*) FROM dst) FROM src s ON CONFLICT(i) DO UPDATE SET v=EXCLUDED.v", 3, 8,
        "1:2 2:4 3:6 4:8 5:10 6:12 7:14 8:16")]
    // 9 stands for the parent. The first rows name one of the last batch, the last ones of the first.
    [InlineData("INSERT INTO tree SELECT i,9-i FROM generate_series(1,8) s(i)", 3, 8, "1:8 2:7 3:6 4:5 5:4 6:3 7:2 8:1")]
    [InlineData("INSERT INTO tree SELECT i,9-i FROM generate_series(1,8) s(i) ON CONFLICT DO NOTHING", 3, 8,
        "1:8 2:7 3:6 4:5 5:4 6:3 7:2 8:1")]
    [InlineData("INSERT INTO tree SELECT i,9-i FROM generate_series(1,8) s(i) ON CONFLICT(i) DO UPDATE SET p=EXCLUDED.p", 3, 8,
        "1:8 2:7 3:6 4:5 5:4 6:3 7:2 8:1")]
    public async Task ExecuteAsync_SmallBatches_ShouldEqualOneBatch(string insert, int batches, int affected, string expected)
    {
        foreach (int budget in new[] { threeRowBudget, 64 * 1024 * 1024 })
        {
            foreach (bool transaction in new[] { false, true })
            {
                // Arrange
                await using var engine = SqlDatabaseEngine.Create("conflicts", new() { StatementMemoryBudget = budget });
                await using var session = await (await engine.CreateDatabaseAsync("db")).CreateSessionAsync();
                await SetupAsync(session, _conflictSetup);
                if (transaction) { await SetupAsync(session, "BEGIN"); }
                int applied = 0;
                SqlPlanExecutor.AfterInsertApplied = () => applied++;

                // Act
                DatabaseResult result;
                try { result = await session.ExecuteAsync(insert); }
                finally { SqlPlanExecutor.AfterInsertApplied = null; }
                session.LastStatementMetrics!.HashMemoryBytes.ShouldBe(0);
                if (transaction) { await SetupAsync(session, "COMMIT"); }

                // Assert
                result.AffectedCount.ShouldBe(affected);
                applied.ShouldBe(budget == threeRowBudget ? batches : 1);
                string table = insert.Contains("tree", StringComparison.Ordinal) ? "tree" : "dst";
                var rows = await ReadAsync(session, $"SELECT * FROM {table} ORDER BY i");
                string.Join(' ', rows.Select(static row => $"{row[0]}:{row[1]}")).ShouldBe(expected);
            }
        }
    }

    private static readonly string[] _conflictSetup =
    [
        "CREATE TABLE src(i INT,v INT)", "INSERT INTO src VALUES(1,10),(2,20),(3,30),(4,40),(5,50),(1,11),(6,60),(7,70),(5,51),(8,80)",
        "CREATE TABLE dst(i INT PRIMARY KEY,v INT)", "INSERT INTO dst VALUES(2,-2),(8,-8)",
        "CREATE TABLE tree(i INT PRIMARY KEY,p INT REFERENCES tree(i))",
    ];

    [Theory(DisplayName = "Cohesion Test [Sql] - INSERT SELECT batches: Should refuse a second change of one row by a later batch")]
    [InlineData("SELECT i,v FROM src")]
    [InlineData("SELECT i,v FROM src WHERE i<>1")]
    // The later proposal meets a row that this statement updated rather than inserted.
    [InlineData("SELECT i,v FROM (VALUES(2,1),(3,2),(4,3),(6,4),(2,5)) s(i,v)")]
    public async Task ExecuteAsync_RowInTwoBatches_ShouldRefuse(string source)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("repeated", new() { StatementMemoryBudget = threeRowBudget });
        await using var session = await (await engine.CreateDatabaseAsync("db")).CreateSessionAsync();
        await SetupAsync(session, _conflictSetup);
        await SetupAsync(session, "BEGIN", "INSERT INTO dst VALUES(9,-9)");
        string insert = $"INSERT INTO dst {source} ON CONFLICT(i) DO UPDATE SET v=EXCLUDED.v";
        int applied = 0;
        SqlPlanExecutor.AfterInsertApplied = () => applied++;

        // Act
        DatabaseException failure;
        try { failure = await Should.ThrowAsync<DatabaseException>(() => session.ExecuteAsync(insert).AsTask()); }
        finally { SqlPlanExecutor.AfterInsertApplied = null; }

        // Assert
        failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS05036");
        applied.ShouldBeGreaterThan(0);
        session.LastStatementMetrics!.HashMemoryBytes.ShouldBe(0);
        (await ReadAsync(session, "SELECT i,v FROM dst ORDER BY i")).ShouldBe(new int[][] { [2, -2], [8, -8], [9, -9] });
        // A row that an earlier statement of the transaction wrote may change, once for each statement.
        for (int value = 1; value <= 2; value++)
        {
            (await session.ExecuteAsync("INSERT INTO dst SELECT DISTINCT i+1," + value + " FROM src ON CONFLICT(i) DO UPDATE SET v=EXCLUDED.v"))
                .AffectedCount.ShouldBe(8);
        }
        (await ReadAsync(session, "SELECT SUM(v) FROM dst"))[0][0].ShouldBe(16);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - INSERT SELECT batches: Should keep one batch where the parts would give another answer")]
    // Each update takes the key another one gives up.
    [InlineData("CREATE TABLE t(i INT PRIMARY KEY,k INT UNIQUE)", "INSERT INTO t SELECT i,9-i FROM generate_series(1,8) s(i) ON CONFLICT(i) DO UPDATE SET k=EXCLUDED.k",
        "1:8 2:7 3:6 4:5 5:4 6:3 7:2 8:1")]
    // An update moves a key that a later row proposes.
    [InlineData("CREATE TABLE t(i INT PRIMARY KEY,k INT)", "INSERT INTO t SELECT i,0 FROM generate_series(1,8) s(i) ON CONFLICT(i) DO UPDATE SET i=EXCLUDED.i+10",
        "11:1 12:2 13:3 14:4 15:5 16:6 17:7 18:8")]
    // The predicate of a unique index depends on the column the update sets.
    [InlineData("CREATE TABLE t(i INT PRIMARY KEY,k INT);CREATE UNIQUE INDEX positive ON t(k) WHERE k>0",
        "INSERT INTO t SELECT i,9-i FROM generate_series(1,8) s(i) ON CONFLICT(i) DO UPDATE SET k=EXCLUDED.k", "1:8 2:7 3:6 4:5 5:4 6:3 7:2 8:1")]
    // The update sets no key: row 1 enters the index while row 8 leaves it.
    [InlineData("CREATE TABLE t(i INT PRIMARY KEY,k INT,u INT DEFAULT 1);CREATE UNIQUE INDEX single ON t(u) WHERE k>7",
        "INSERT INTO t(i,k) SELECT i,9-i FROM generate_series(1,8) s(i) ON CONFLICT(i) DO UPDATE SET k=EXCLUDED.k", "1:8 2:7 3:6 4:5 5:4 6:3 7:2 8:1")]
    [InlineData("CREATE TABLE t(i INT PRIMARY KEY,k INT,g INT GENERATED ALWAYS AS (k*2) STORED UNIQUE)",
        "INSERT INTO t(i,k) SELECT i,9-i FROM generate_series(1,8) s(i) ON CONFLICT(i) DO UPDATE SET k=EXCLUDED.k", "1:8 2:7 3:6 4:5 5:4 6:3 7:2 8:1")]
    // The function reads the rows the statement writes.
    [InlineData("CREATE TABLE t(i INT PRIMARY KEY,k INT);CREATE FUNCTION total() RETURNS BIGINT LANGUAGE SQL STABLE RETURN (SELECT SUM(k) FROM t)",
        "INSERT INTO t SELECT i,0 FROM generate_series(1,8) s(i) ON CONFLICT(i) DO UPDATE SET k=total()", "1:36 2:36 3:36 4:36 5:36 6:36 7:36 8:36")]
    public async Task ExecuteAsync_DependentConflicts_ShouldKeepOneBatch(string table, string insert, string expected)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("whole", new() { StatementMemoryBudget = threeRowBudget });
        await using var session = await (await engine.CreateDatabaseAsync("db")).CreateSessionAsync();
        await SetupAsync(session, table.Split(';'));
        await SetupAsync(session, "INSERT INTO t(i,k) SELECT i,i FROM generate_series(1,8) s(i)");
        int applied = 0;
        SqlPlanExecutor.AfterInsertApplied = () => applied++;

        // Act
        DatabaseResult result;
        try { result = await session.ExecuteAsync(insert); }
        finally { SqlPlanExecutor.AfterInsertApplied = null; }

        // Assert
        result.AffectedCount.ShouldBe(8);
        applied.ShouldBe(1);
        var rows = await ReadAsync(session, "SELECT i,k FROM t ORDER BY i");
        string.Join(' ', rows.Select(static row => $"{row[0]}:{row[1]}")).ShouldBe(expected);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - INSERT SELECT batches: Should match a self reference of two columns, or two of them, across batches")]
    // A reference with a NULL part names no parent. Text keys match in any casing under this collation.
    [InlineData("a INT,b VARCHAR(5) COLLATE case_insensitive,p INT,q VARCHAR(5) COLLATE case_insensitive,PRIMARY KEY(a,b),FOREIGN KEY(p,q) REFERENCES t(a,b)",
        "SELECT i,'K',CASE WHEN i=3 THEN NULL ELSE 9-i END,'k' FROM generate_series(1,8) s(i)", null)]
    [InlineData("a INT,b VARCHAR(5) COLLATE case_insensitive,p INT,q VARCHAR(5) COLLATE case_insensitive,PRIMARY KEY(a,b),FOREIGN KEY(p,q) REFERENCES t(a,b)",
        "SELECT i,'K',9-i,CASE WHEN i=2 THEN 'x' ELSE 'k' END FROM generate_series(1,8) s(i)", "CS03039")]
    [InlineData("a INT PRIMARY KEY,b INT UNIQUE,p INT REFERENCES t(a),q INT REFERENCES t(b)", "SELECT i,i+100,9-i,109-i FROM generate_series(1,8) s(i)", null)]
    [InlineData("a INT PRIMARY KEY,b INT UNIQUE,p INT REFERENCES t(a),q INT REFERENCES t(b)", "SELECT i,i+100,9-i,110-i FROM generate_series(1,8) s(i)", "CS03039")]
    public async Task ExecuteAsync_SeveralReferencedColumns_ShouldFindLaterParents(string columns, string source, string? code)
    {
        // Arrange: a row of four values takes 432 bytes or more, so a batch holds two.
        await using var engine = SqlDatabaseEngine.Create("columns", new() { StatementMemoryBudget = threeRowBudget });
        await using var session = await (await engine.CreateDatabaseAsync("db")).CreateSessionAsync();
        await SetupAsync(session, $"CREATE TABLE t({columns})");
        int applied = 0;
        SqlPlanExecutor.AfterInsertApplied = () => applied++;

        // Act
        Exception? failure;
        try { failure = await Record.ExceptionAsync(() => session.ExecuteAsync($"INSERT INTO t {source}").AsTask()); }
        finally { SqlPlanExecutor.AfterInsertApplied = null; }

        // Assert
        applied.ShouldBeGreaterThan(1);
        (failure as DatabaseException)?.Diagnostics.Single().Code.ShouldBe(code);
        (failure is null).ShouldBe(code is null);
        (await ReadAsync(session, "SELECT COUNT(*) FROM t"))[0][0].ShouldBe(code is null ? 8 : 0);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - INSERT SELECT batches: Should refuse a duplicate of a unique key that ON CONFLICT does not name, across batches")]
    public async Task ExecuteAsync_OtherUniqueKeyRepeats_ShouldRefuse()
    {
        // Arrange: rows 1 and 7 bring the same k.
        await using var engine = SqlDatabaseEngine.Create("other-key", new() { StatementMemoryBudget = threeRowBudget });
        await using var session = await (await engine.CreateDatabaseAsync("db")).CreateSessionAsync();
        await SetupAsync(session, "CREATE TABLE t(i INT PRIMARY KEY,k INT UNIQUE)");
        const string insert = "INSERT INTO t SELECT i,i%6 FROM generate_series(1,8) s(i) ON CONFLICT";

        // Act
        var named = await Should.ThrowAsync<DatabaseException>(() => session.ExecuteAsync(insert + "(i) DO NOTHING").AsTask());
        int left = (await ReadAsync(session, "SELECT COUNT(*) FROM t"))[0][0];
        var any = await session.ExecuteAsync(insert + " DO NOTHING");

        // Assert
        named.Diagnostics.Single().Code.ShouldBe("CS03037");
        left.ShouldBe(0);
        any.AffectedCount.ShouldBe(6);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - INSERT SELECT batches: Should meet a row that another transaction changed between two batches")]
    [InlineData(IsolationLevel.ReadCommitted, "UPDATE dst SET v=100 WHERE i=8", 101)]
    [InlineData(IsolationLevel.ReadCommitted, "DELETE FROM dst WHERE i=8", 0)]
    [InlineData(IsolationLevel.Snapshot, "UPDATE dst SET v=100 WHERE i=8", null)]
    // The key is free again, but the snapshot still sees the deleted row and would then see two rows with it.
    [InlineData(IsolationLevel.Snapshot, "DELETE FROM dst WHERE i=8", null)]
    public async Task ExecuteAsync_RowChangedBetweenBatches_ShouldFollowTheIsolationLevel(IsolationLevel level, string change, int? expected)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("changed", new() { StatementMemoryBudget = threeRowBudget });
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        await using var other = await database.CreateSessionAsync();
        await SetupAsync(session, "CREATE TABLE dst(i INT PRIMARY KEY,v INT)", "INSERT INTO dst VALUES(8,8)");
        await using var transaction = await session.BeginTransactionAsync(level);
        int batches = 0;
        SqlPlanExecutor.BetweenInsertBatches = async () => { if (++batches == 1) { await other.ExecuteAsync(change); } };

        // Act
        Exception? failure;
        try
        {
            failure = await Record.ExceptionAsync(() => session.ExecuteAsync(
                "INSERT INTO dst SELECT i,0 FROM generate_series(1,8) s(i) ON CONFLICT(i) DO UPDATE SET v=dst.v+1").AsTask());
        }
        finally { SqlPlanExecutor.BetweenInsertBatches = null; }

        // Assert
        batches.ShouldBe(2);
        if (expected is null)
        {
            failure.ShouldBeAssignableTo<DatabaseException>().ShouldNotBeNull();
            return;
        }
        failure.ShouldBeNull();
        await transaction.CommitAsync();
        (await ReadAsync(session, "SELECT v FROM dst WHERE i=8"))[0][0].ShouldBe(expected.Value);
        (await ReadAsync(session, "SELECT COUNT(*) FROM dst"))[0][0].ShouldBe(8);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - INSERT SELECT batches: Should name the first missing parent and leave no row")]
    [InlineData("", "", 40, 2)]
    [InlineData("", " ON CONFLICT DO NOTHING", 40, 2)]
    [InlineData("", " ON CONFLICT(i) DO UPDATE SET p=EXCLUDED.p", 40, 2)]
    // The first batch misses 7 as well, but the last one brings it: a NULL takes less room, so four rows fit.
    [InlineData("WHERE i<>1", "", 50, 1)]
    // The second batch of three brings 7, and 40 takes the place that 7 leaves before 50.
    [InlineData("WHERE i<>1 UNION ALL SELECT 9,9", "", 50, 2)]
    // Only a row of the last batch misses its parent.
    [InlineData("WHERE i NOT IN (1,4,5)", "", 90, 1)]
    public async Task ExecuteAsync_MissingParent_ShouldUndoEveryBatch(string filter, string conflict, int missing, int written)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("missing", new() { StatementMemoryBudget = threeRowBudget });
        await using var session = await (await engine.CreateDatabaseAsync("db")).CreateSessionAsync();
        await SetupAsync(session, _conflictSetup);
        await SetupAsync(session, "CREATE TABLE edges(i INT,p INT)",
            "INSERT INTO edges VALUES(1,40),(2,7),(3,2),(4,50),(5,40),(6,3),(7,NULL),(8,90)", "BEGIN", "INSERT INTO tree VALUES(0,NULL)");
        int applied = 0;
        SqlPlanExecutor.AfterInsertApplied = () => applied++;

        // Act
        SqlConstraintViolationException failure;
        try
        {
            failure = await Should.ThrowAsync<SqlConstraintViolationException>(() =>
                session.ExecuteAsync($"INSERT INTO tree SELECT i,p FROM edges {filter}{conflict}").AsTask());
        }
        finally { SqlPlanExecutor.AfterInsertApplied = null; }

        // Assert
        failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS03039");
        failure.OffendingValue.ShouldBe(missing);
        applied.ShouldBe(written);
        session.LastStatementMetrics!.HashMemoryBytes.ShouldBe(0);
        (await ReadAsync(session, "SELECT i FROM tree")).ShouldBe(new int[][] { [0] });
        (await session.ExecuteAsync("INSERT INTO tree SELECT i,CASE WHEN p<10 THEN p END FROM edges")).AffectedCount.ShouldBe(8);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - INSERT SELECT batches: Should draw the numbers of RETURNING as one batch would")]
    [InlineData("i INT,v INT", "SELECT i,0 FROM generate_series(1,8) s(i)", "", 3, "1 2 3 4 5 6 7 8")]
    [InlineData("i INT PRIMARY KEY,v INT", "SELECT i,0 FROM generate_series(1,8) s(i)", " ON CONFLICT DO NOTHING", 3, "1 2 3 4 5 6 7 8")]
    // The calls of the source and of the defaults come first.
    [InlineData("i INT,v INT", "SELECT nextval('n'),0 FROM generate_series(1,8) s(i)", "", 3, "9 10 11 12 13 14 15 16")]
    [InlineData("i INT,v INT DEFAULT nextval('n')", "SELECT i FROM generate_series(1,8) s(i)", "", 1, "9 10 11 12 13 14 15 16")]
    [InlineData("i INT PRIMARY KEY,v INT", "SELECT i,0 FROM generate_series(1,8) s(i)", " ON CONFLICT(i) DO UPDATE SET v=nextval('n')", 1, "1 2 3 4 5 6 7 8")]
    public async Task ExecuteAsync_ReturningCallsSequence_ShouldKeepTheOrderOfCalls(string columns, string source, string conflict, int batches, string expected)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("draws", new() { StatementMemoryBudget = threeRowBudget });
        await using var session = await (await engine.CreateDatabaseAsync("db")).CreateSessionAsync();
        await SetupAsync(session, "CREATE SEQUENCE n", $"CREATE TABLE t({columns})");
        string target = source.Contains("i,0", StringComparison.Ordinal) || source.Contains("),0", StringComparison.Ordinal) ? "t(i,v)" : "t(i)";
        int applied = 0;
        SqlPlanExecutor.AfterInsertApplied = () => applied++;

        // Act
        object?[][] rows;
        try { rows = await SqlPartialIndexTests.Rows(session, $"INSERT INTO {target} {source}{conflict} RETURNING nextval('n')"); }
        finally { SqlPlanExecutor.AfterInsertApplied = null; }

        // Assert
        applied.ShouldBe(batches);
        string.Join(' ', rows.Select(static row => row[0])).ShouldBe(expected);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - INSERT SELECT batches: Should draw every number of the source before the first one of DO UPDATE")]
    public async Task ExecuteAsync_SourceAndUpdateCallSequence_ShouldKeepTheOrderOfCalls()
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("updates", new() { StatementMemoryBudget = threeRowBudget });
        await using var session = await (await engine.CreateDatabaseAsync("db")).CreateSessionAsync();
        await SetupAsync(session, "CREATE SEQUENCE n", "CREATE TABLE t(i INT PRIMARY KEY,v INT)", "INSERT INTO t SELECT i,0 FROM generate_series(1,8) s(i)");
        int applied = 0;
        SqlPlanExecutor.AfterInsertApplied = () => applied++;

        // Act
        try { await session.ExecuteAsync("INSERT INTO t SELECT nextval('n'),0 FROM generate_series(1,8) s(i) ON CONFLICT(i) DO UPDATE SET v=nextval('n')"); }
        finally { SqlPlanExecutor.AfterInsertApplied = null; }

        // Assert
        applied.ShouldBe(3);
        (await ReadAsync(session, "SELECT v FROM t ORDER BY i")).Select(static row => row[0]).ShouldBe([9, 10, 11, 12, 13, 14, 15, 16]);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - INSERT SELECT batches: Should let a function of RETURNING read the target as one batch would")]
    // Beside a sequence call the list is evaluated before the first write, so the function finds an empty table.
    [InlineData("", "nextval('n'),total()", 1, "1: 2: 3: 4: 5: 6: 7: 8:")]
    [InlineData(" ON CONFLICT DO NOTHING", "nextval('n'),total()", 1, "1: 2: 3: 4: 5: 6: 7: 8:")]
    // Without one each row is returned as it is written.
    [InlineData("", "i,total()", 3, "1:1 2:2 3:3 4:4 5:5 6:6 7:7 8:8")]
    [InlineData("", "nextval('n'),fixed()", 3, "1:5 2:5 3:5 4:5 5:5 6:5 7:5 8:5")]
    public async Task ExecuteAsync_ReturningReadsTarget_ShouldEqualOneBatch(string conflict, string returning, int batches, string expected)
    {
        foreach (int budget in new[] { threeRowBudget, 64 * 1024 * 1024 })
        {
            // Arrange
            await using var engine = SqlDatabaseEngine.Create("reads", new() { StatementMemoryBudget = budget });
            await using var session = await (await engine.CreateDatabaseAsync("db")).CreateSessionAsync();
            await SetupAsync(session, "CREATE SEQUENCE n", "CREATE TABLE t(i INT PRIMARY KEY,k INT)",
                "CREATE FUNCTION total() RETURNS BIGINT LANGUAGE SQL STABLE RETURN (SELECT SUM(k) FROM t)",
                "CREATE FUNCTION fixed() RETURNS BIGINT LANGUAGE SQL IMMUTABLE RETURN 5");
            int applied = 0;
            SqlPlanExecutor.AfterInsertApplied = () => applied++;

            // Act
            object?[][] rows;
            try { rows = await SqlPartialIndexTests.Rows(session, $"INSERT INTO t SELECT i,1 FROM generate_series(1,8) s(i){conflict} RETURNING {returning}"); }
            finally { SqlPlanExecutor.AfterInsertApplied = null; }

            // Assert
            applied.ShouldBe(budget == threeRowBudget ? batches : 1);
            string.Join(' ', rows.Select(static row => $"{row[0]}:{row[1]}")).ShouldBe(expected);
        }
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - INSERT SELECT batches: Should return the rows it wrote and not those it skipped, in the order of the source")]
    // Rows 2, 5 and 8 exist: one in each batch.
    [InlineData("DO NOTHING", "1:1 3:3 4:4 6:6 7:7 9:9")]
    [InlineData("(i) DO UPDATE SET v=EXCLUDED.v*10 WHERE dst.v<>-5", "1:1 2:20 3:3 4:4 6:6 7:7 8:80 9:9")]
    public async Task ExecuteAsync_SkippedRowsInEveryBatch_ShouldReturnTheOthers(string action, string expected)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("returned", new() { StatementMemoryBudget = threeRowBudget });
        await using var session = await (await engine.CreateDatabaseAsync("db")).CreateSessionAsync();
        await SetupAsync(session, "CREATE TABLE dst(i INT PRIMARY KEY,v INT)", "INSERT INTO dst VALUES(2,-2),(5,-5),(8,-8)");

        // Act
        var rows = await SqlPartialIndexTests.Rows(session, $"INSERT INTO dst SELECT i,i FROM generate_series(1,9) s(i) ON CONFLICT {action} RETURNING i,v");

        // Assert
        string.Join(' ', rows.Select(static row => $"{row[0]}:{row[1]}")).ShouldBe(expected);
        session.LastStatementMetrics!.HashMemoryBytes.ShouldBe(0);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - INSERT SELECT batches: Should know every slot of a page that the statement wrote")]
    public async Task ExecuteAsync_ManyRowsOnOnePage_ShouldRefuseEachRepeatedOne()
    {
        // Arrange: a page takes more than 64 rows of this table. A batch takes 64 KiB / 64, three rows.
        const int count = 400;
        await using var engine = SqlDatabaseEngine.Create("slots", new() { StatementMemoryBudget = 64 * 1024 });
        await using var session = await (await engine.CreateDatabaseAsync("db")).CreateSessionAsync();
        await SetupAsync(session, "CREATE TABLE dst(i INT PRIMARY KEY,v INT)");

        // Act: the last row of the source repeats one of the others.
        var codes = new List<string>();
        for (int repeated = 1; repeated <= count; repeated += 7)
        {
            var failure = await Should.ThrowAsync<DatabaseException>(() => session.ExecuteAsync("INSERT INTO dst " +
                $"SELECT CASE WHEN i>{count} THEN {repeated} ELSE i END,0 FROM generate_series(1,{count + 1}) s(i) ON CONFLICT(i) DO UPDATE SET v=1").AsTask());
            codes.Add(failure.Diagnostics.Single().Code!);
        }
        var distinct = await session.ExecuteAsync($"INSERT INTO dst SELECT i,0 FROM generate_series(1,{count}) s(i) ON CONFLICT(i) DO UPDATE SET v=1");
        var updated = await session.ExecuteAsync($"INSERT INTO dst SELECT i,0 FROM generate_series(1,{count}) s(i) ON CONFLICT(i) DO UPDATE SET v=1");

        // Assert
        codes.ShouldAllBe(static code => code == "CS05036");
        distinct.AffectedCount.ShouldBe(count);
        updated.AffectedCount.ShouldBe(count);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - INSERT SELECT batches: Should give back the keys of DO NOTHING only when no batch wrote a row")]
    [InlineData(8, true)]
    // The first batch writes row 9, so the keys of the statement stay, those of the skipped rows too.
    [InlineData(9, false)]
    public async Task ExecuteAsync_AllConflicts_ShouldReleaseTheKeys(int first, bool released)
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var engine = SqlDatabaseEngine.Create("released", new() { StatementMemoryBudget = threeRowBudget, LockTimeout = TimeSpan.FromMilliseconds(200) });
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        await using var other = await database.CreateSessionAsync();
        await SetupAsync(session, "CREATE TABLE dst(i INT PRIMARY KEY,v INT)", "INSERT INTO dst SELECT i,i FROM generate_series(1,8) s(i)", "BEGIN");

        // Act
        var result = await session.ExecuteAsync($"INSERT INTO dst SELECT 0-i,0 FROM generate_series({-first},-1) s(i) ON CONFLICT DO NOTHING", cancellationToken: timeout.Token);
        var changed = await Record.ExceptionAsync(() => other.ExecuteAsync("UPDATE dst SET i=20 WHERE i=8", cancellationToken: timeout.Token).AsTask());
        await SetupAsync(session, "COMMIT");

        // Assert
        result.AffectedCount.ShouldBe(released ? 0 : 1);
        if (released) { changed.ShouldBeNull(); }
        else { changed.ShouldBeAssignableTo<DatabaseException>().ShouldNotBeNull(); }
        (await ReadAsync(session, "SELECT COUNT(*) FROM dst WHERE i=20"))[0][0].ShouldBe(released ? 1 : 0);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - INSERT SELECT batches: Should not hold the source of a large upsert or tree")]
    [InlineData("INSERT INTO dst SELECT i,v FROM src ON CONFLICT(i) DO NOTHING", 0)]
    // A page of the target takes one entry for all rows the statement wrote to it.
    [InlineData("INSERT INTO dst SELECT i,v FROM src ON CONFLICT(i) DO UPDATE SET v=EXCLUDED.v", 4)]
    [InlineData("INSERT INTO dst SELECT i,v FROM src", 0)]
    public async Task ExecuteAsync_LargeSource_ShouldChargeOneBatch(string insert, int perRow)
    {
        // Arrange
        const int count = 20000;
        await using var engine = SqlDatabaseEngine.Create("large", new());
        await using var session = await (await engine.CreateDatabaseAsync("db")).CreateSessionAsync();
        string reference = insert.Contains("CONFLICT", StringComparison.Ordinal) ? "" : " REFERENCES dst(i)";
        await SetupAsync(session, "CREATE TABLE src(i INT,v INT)", $"CREATE TABLE dst(i INT PRIMARY KEY,v INT{reference})",
            $"INSERT INTO src SELECT i,i/2+1 FROM generate_series(1,{count}) s(i)");

        // Act
        var result = await session.ExecuteAsync(insert);

        // Assert
        result.AffectedCount.ShouldBe(count);
        session.LastStatementMetrics!.PeakHashMemoryBytes.ShouldBeInRange(1024 * 272L, 1024 * 272L + count * perRow);
        session.LastStatementMetrics.HashMemoryBytes.ShouldBe(0);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - INSERT SELECT batches: Should charge the parents that later batches still owe")]
    public async Task ExecuteAsync_ManyMissingParents_ShouldRefuseAboveTheBudget()
    {
        // Arrange: every row of the first half names one of the second half.
        await using var engine = SqlDatabaseEngine.Create("owed", new() { StatementMemoryBudget = threeRowBudget });
        await using var session = await (await engine.CreateDatabaseAsync("db")).CreateSessionAsync();
        await SetupAsync(session, "CREATE TABLE dst(i INT PRIMARY KEY,v INT REFERENCES dst(i))");
        static string Insert(int half) => $"INSERT INTO dst SELECT i,CASE WHEN i<={half} THEN i+{half} END FROM generate_series(1,{2 * half}) s(i)";

        // Act
        var failure = await Should.ThrowAsync<DatabaseException>(() => session.ExecuteAsync(Insert(1000)).AsTask());
        long refused = session.LastStatementMetrics!.HashMemoryBytes;
        var result = await session.ExecuteAsync(Insert(300));

        // Assert
        failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS05067");
        refused.ShouldBe(0);
        result.AffectedCount.ShouldBe(600);
        session.LastStatementMetrics.PeakHashMemoryBytes.ShouldBeGreaterThan(300 * 96L);
        session.LastStatementMetrics.HashMemoryBytes.ShouldBe(0);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - INSERT SELECT batches: Should give back the room of a missing parent when a later batch brings it")]
    public async Task ExecuteAsync_ParentsInLaterBatches_ShouldNotGrowWithTheRows()
    {
        // Arrange: every row names the one ten rows ahead, so ten to thirteen parents are missing at a time.
        await using var engine = SqlDatabaseEngine.Create("near", new() { StatementMemoryBudget = threeRowBudget });
        await using var session = await (await engine.CreateDatabaseAsync("db")).CreateSessionAsync();
        await SetupAsync(session, "CREATE TABLE dst(i INT PRIMARY KEY,v INT REFERENCES dst(i))");

        // Act
        var result = await session.ExecuteAsync("INSERT INTO dst SELECT i,CASE WHEN i<=1990 THEN i+10 END FROM generate_series(1,2000) s(i)");

        // Assert
        result.AffectedCount.ShouldBe(2000);
        session.LastStatementMetrics!.PeakHashMemoryBytes.ShouldBeLessThan(threeRowBudget / 4);
        session.LastStatementMetrics.HashMemoryBytes.ShouldBe(0);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - INSERT SELECT batches: Should lock a parent that was there before, and none that an earlier batch wrote")]
    public async Task ExecuteAsync_ParentsInEarlierBatches_ShouldTakeNoLock()
    {
        // Arrange: rows 1 to 4 name row 0, rows 5 to 8 name the rows 1 to 4.
        await using var engine = SqlDatabaseEngine.Create("parents", new() { StatementMemoryBudget = threeRowBudget });
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        await SetupAsync(session, "CREATE TABLE dst(i INT PRIMARY KEY,p INT REFERENCES dst(i))", "INSERT INTO dst VALUES(0,NULL)", "BEGIN");
        database.Catalog.TryGetTable("dbo", "dst", out var table).ShouldBeTrue();
        var locks = database.Coordinator.LockManager;
        var probe = new TransactionSequence(ulong.MaxValue - 1);
        var locked = new List<bool>();

        // Act
        await session.ExecuteAsync("INSERT INTO dst SELECT i,CASE WHEN i>4 THEN i-4 ELSE 0 END FROM generate_series(1,8) s(i)");
        using (var rows = database.DataStorage.GetUnitIterator(table!.ObjectId))
        {
            while (rows.MoveNext())
            {
                var row = LockResource.Entry(table.ObjectId, SqlRecordLocation.Pack(rows.Current.PageId, rows.Current.SlotIndex));
                locked.Add(!locks.TryAcquire(probe, row, LockMode.Exclusive));
            }
        }
        locks.ReleaseAll(probe);

        // Assert
        locked.ShouldBe([true, false, false, false, false, false, false, false, false]);
        await SetupAsync(session, "COMMIT");
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - INSERT SELECT batches: Should arbitrate a later batch again after it waited for a parent")]
    // Row 5 names parent 77, which does not exist. The batch of rows 4 to 6 waits for parent -5 meanwhile.
    [InlineData("DO NOTHING", "", 0)]
    // Another transaction brings row 5 during the wait, so the proposal and its parent are out.
    [InlineData("DO NOTHING", "(5,NULL)", 8)]
    [InlineData("(i) DO UPDATE SET p=NULL", "(5,NULL)", 9)]
    // The batch has nothing left to write.
    [InlineData("DO NOTHING", "(4,NULL),(5,NULL),(6,NULL)", 6)]
    public async Task ExecuteAsync_LaterBatchWaits_ShouldForgetTheFirstAttempt(string action, string brought, int affected)
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var engine = SqlDatabaseEngine.Create("waits", new() { StatementMemoryBudget = threeRowBudget });
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        await using var other = await database.CreateSessionAsync();
        await using var third = await database.CreateSessionAsync();
        await SetupAsync(session, "CREATE TABLE tree(i INT PRIMARY KEY,p INT REFERENCES tree(i))", "INSERT INTO tree VALUES(-5,NULL)");
        await SetupAsync(other, "BEGIN", "UPDATE tree SET p=-5 WHERE i=-5");
        await using var transaction = await session.BeginTransactionAsync(IsolationLevel.ReadCommitted, timeout.Token);
        using var waits = new LockWaitListener(database.Name);

        // Act
        var insert = session.ExecuteAsync("INSERT INTO tree SELECT i,CASE i WHEN 4 THEN -5 WHEN 5 THEN 77 END " +
            $"FROM generate_series(1,9) s(i) ON CONFLICT {action}", cancellationToken: timeout.Token).AsTask();
        await waits.WaitForWaitAsync(transaction.Context.Sequence, timeout.Token);
        if (brought.Length != 0) { await SetupAsync(third, $"INSERT INTO tree VALUES{brought}"); }
        await SetupAsync(other, "COMMIT");
        var failure = await Record.ExceptionAsync(() => insert);

        // Assert
        session.LastStatementMetrics!.HashMemoryBytes.ShouldBe(0);
        if (affected == 0)
        {
            failure.ShouldBeOfType<SqlConstraintViolationException>().OffendingValue.ShouldBe(77);
            (await ReadAsync(session, "SELECT i FROM tree")).ShouldBe(new int[][] { [-5] });
            return;
        }
        failure.ShouldBeNull();
        (await insert).AffectedCount.ShouldBe(affected);
        (await ReadAsync(session, "SELECT COUNT(*) FROM tree"))[0][0].ShouldBe(10);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - INSERT SELECT batches: Should settle the missing parents when the last batch writes nothing")]
    // Rows 1 to 3 name a parent. Rows 4 to 6 exist, so the last batch writes none of its rows.
    [InlineData(5, false, true)]
    [InlineData(40, false, false)]
    // Another transaction commits row 40 after the first batch missed it.
    [InlineData(40, true, true)]
    public async Task ExecuteAsync_LastBatchWritesNothing_ShouldStillCheckParents(int parent, bool commitsLater, bool succeeds)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("owes", new() { StatementMemoryBudget = threeRowBudget });
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        await using var other = await database.CreateSessionAsync();
        await SetupAsync(session, "CREATE TABLE tree(i INT PRIMARY KEY,p INT REFERENCES tree(i))", "INSERT INTO tree VALUES(4,NULL),(5,NULL),(6,NULL)");
        await using var transaction = await session.BeginTransactionAsync(IsolationLevel.ReadCommitted);
        int batches = 0;
        SqlPlanExecutor.BetweenInsertBatches = async () =>
        {
            batches++;
            if (commitsLater) { await other.ExecuteAsync("INSERT INTO tree VALUES(40,NULL)"); }
        };

        // Act
        Exception? failure;
        try
        {
            failure = await Record.ExceptionAsync(() => session.ExecuteAsync(
                $"INSERT INTO tree SELECT i,{parent} FROM generate_series(1,6) s(i) ON CONFLICT DO NOTHING").AsTask());
        }
        finally { SqlPlanExecutor.BetweenInsertBatches = null; }

        // Assert
        batches.ShouldBe(1);
        session.LastStatementMetrics!.HashMemoryBytes.ShouldBe(0);
        if (succeeds) { failure.ShouldBeNull(); }
        else { failure.ShouldBeOfType<SqlConstraintViolationException>().OffendingValue.ShouldBe(parent); }
        (await ReadAsync(session, "SELECT COUNT(*) FROM tree WHERE i<=6"))[0][0].ShouldBe(succeeds ? 6 : 3);
        (await ReadAsync(session, "SELECT COUNT(*) FROM tree c WHERE p IS NOT NULL AND NOT EXISTS (SELECT 1 FROM tree q WHERE q.i=c.p)"))[0][0].ShouldBe(0);
    }
}
