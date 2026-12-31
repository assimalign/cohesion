using System;
using System.Collections.Generic;
using System.IO;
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

public sealed partial class SqlLargeValueTests
{
    [Fact(DisplayName = "Cohesion Test [Database] - Large values: Should take a value's memory from the statement's budget")]
    public async Task ExecuteAsync_ValueOverTheBudget_ShouldRefuseToStoreOrReadItAsync()
    {
        // Arrange: three times 100,000 bytes do not fit in 256 kB, and four times 30,000 do.
        await using var database = await LargeValueDatabase.CreateAsync(new() { StatementMemoryBudget = 256 * 1024 });
        await SeedAsync(database, rows: 0);
        await database.ExecuteAsync("INSERT INTO t VALUES(1, @v, 1)", ("v", LargeValueDatabase.Text(30_000)));
        long used = database.UsedPages;

        // Act
        var stored = await Should.ThrowAsync<DatabaseException>(() => database.ExecuteAsync("INSERT INTO t VALUES(2, @v, 2)", ("v", LargeValueDatabase.Text(large))));
        var updated = await Should.ThrowAsync<DatabaseException>(() => database.ExecuteAsync("UPDATE t SET big = @v", ("v", LargeValueDatabase.Text(large))));

        // Assert: nothing was written and the next statement has the whole budget again.
        stored.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS05067");
        updated.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS05067");
        database.UsedPages.ShouldBe(used);
        Same(await database.RowsAsync("SELECT id, big FROM t"), [[1, LargeValueDatabase.Text(30_000)]]);
    }

    [Theory(DisplayName = "Cohesion Test [Database] - Large values: Should refuse to read a value that takes more than the budget")]
    [InlineData("SELECT id FROM t WHERE LENGTH(big) > 5")]
    [InlineData("SELECT big FROM t")]
    [InlineData("UPDATE t SET other = LENGTH(big)")]
    public async Task ExecuteAsync_StoredValueOverTheBudget_ShouldRefuseToReadItAsync(string sql)
    {
        // Arrange: the value was stored under a larger budget.
        string directory = Path.Combine(Path.GetTempPath(), "sql-large-values-" + Guid.NewGuid().ToString("N"));
        try
        {
            await using (var roomy = await LargeValueDatabase.CreateAsync(new() { RootPath = directory })) { await SeedAsync(roomy, rows: 1); }
            await using var database = await LargeValueDatabase.OpenAsync(new() { RootPath = directory, StatementMemoryBudget = 256 * 1024 });

            // Act
            var refused = await Should.ThrowAsync<DatabaseException>(() => database.ExecuteOrReadAsync(sql));
            var ids = await database.RowsAsync("SELECT id FROM t");
            await database.ExecuteAsync("DELETE FROM t");
            database.Purge();

            // Assert: a statement that does not use the value still reaches the row.
            refused.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS05067");
            Same(ids, [[1]]);
            database.Pages("t").ShouldBe(0);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Theory(DisplayName = "Cohesion Test [Database] - Large values: Should not read or write an unused value when rows spill")]
    [InlineData("SELECT COUNT(*) FROM t x JOIN t y ON x.other = y.other")]
    [InlineData("SELECT x.id, y.other FROM t x LEFT JOIN t y ON x.other = y.other + 1 ORDER BY y.pad, x.id")]
    [InlineData("SELECT id, ROW_NUMBER() OVER (PARTITION BY other ORDER BY id) FROM t", 256, true)]
    [InlineData("SELECT id, ROW_NUMBER() OVER (PARTITION BY other ORDER BY id) FROM t", 80)]
    [InlineData("SELECT s.id FROM (SELECT * FROM t ORDER BY pad) s WHERE s.id > 0")]
    [InlineData("SELECT pad, COUNT(big), MIN(id) FROM t GROUP BY pad")]
    [InlineData("SELECT id, COUNT(big) OVER (ORDER BY id ROWS BETWEEN 2 PRECEDING AND CURRENT ROW) FROM t", 256, true)]
    [InlineData("SELECT id, COUNT(big) OVER (ORDER BY id ROWS BETWEEN 2 PRECEDING AND CURRENT ROW) FROM t", 80)]
    [InlineData("SELECT id, COUNT(big) FILTER (WHERE other > 5) OVER (ORDER BY id ROWS BETWEEN 2 PRECEDING AND CURRENT ROW) FROM t", 256, true)]
    [InlineData("SELECT id, COUNT(big) FILTER (WHERE other > 5) OVER (ORDER BY id ROWS BETWEEN 2 PRECEDING AND CURRENT ROW) FROM t", 80)]
    [InlineData("WITH c AS (SELECT * FROM t) SELECT COUNT(*) FROM c x JOIN c y ON x.id = y.id")]
    public async Task Select_UnusedLargeValuesInRowsThatSpill_ShouldReadNoneAsync(string sql, int kilobytes = 256, bool rowWindows = false)
    {
        // Arrange: a window over row numbers needs less memory than one over rows.
        await using var spilling = await CreatePaddedAsync(await LargeValueDatabase.CreateSpillingAsync(kilobytes * 1024));
        spilling.Database.Catalog.ForceRowWindowsForTest = rowWindows;
        await using var roomy = await CreatePaddedAsync(await LargeValueDatabase.CreateAsync());
        List<object?[]> rows = [];

        // Act
        int reads = await spilling.CountReadsAsync(async () => rows = await spilling.RowsAsync(sql));
        string plan = string.Join('\n', (await spilling.RowsAsync("EXPLAIN ANALYZE " + sql)).Select(Describe));

        // Assert
        reads.ShouldBe(0);
        plan.ShouldContain("spill", Case.Sensitive);
        rows.Select(Describe).Order().ShouldBe((await roomy.RowsAsync(sql)).Select(Describe).Order());
    }

    [Theory(DisplayName = "Cohesion Test [Database] - Large values: Should read a value from the row that a spill wrote out")]
    [InlineData("SELECT id, pad, big FROM t ORDER BY pad")]
    [InlineData("SELECT id, pad FROM t ORDER BY big")]
    [InlineData("SELECT DISTINCT pad, big FROM t")]
    [InlineData("SELECT big, COUNT(*), MIN(id) FROM t GROUP BY big")]
    [InlineData("SELECT id, LENGTH(big) FROM t WHERE pad || big > 'c' ORDER BY pad")]
    [InlineData("SELECT x.id, y.big, x.big FROM t x JOIN t y ON x.big = y.big AND x.pad = y.pad")]
    [InlineData("SELECT x.id, y.id, y.big FROM t x LEFT JOIN t y ON x.id = y.other AND LENGTH(y.big) > x.id")]
    [InlineData("SELECT id, big, FIRST_VALUE(big) OVER (PARTITION BY other % 3 ORDER BY id) FROM t")]
    [InlineData("SELECT id, MAX(big) OVER (ORDER BY id ROWS BETWEEN 2 PRECEDING AND CURRENT ROW), pad FROM t")]
    [InlineData("SELECT s.big, s.pad FROM (SELECT * FROM t ORDER BY pad) s WHERE s.id % 2 = 0")]
    [InlineData("SELECT id, pad, big FROM t UNION SELECT id, pad, big FROM t")]
    [InlineData("SELECT id FROM t WHERE big IN (SELECT big FROM t WHERE other > 5)")]
    public async Task Select_UsedLargeValuesInRowsThatSpill_ShouldReturnThemAsync(string sql)
    {
        // Arrange
        await using var spilling = await CreatePaddedAsync(await LargeValueDatabase.CreateSpillingAsync(256 * 1024));
        await using var roomy = await CreatePaddedAsync(await LargeValueDatabase.CreateAsync());

        string plan = string.Join('\n', (await spilling.RowsAsync("EXPLAIN ANALYZE " + sql)).Select(Describe));

        // Act: the table's values are gone before the first row is read from the result.
        List<object?[]> rows;
        await using (var result = (DatabaseResultSet)await spilling.Session.ExecuteAsync(sql, cancellationToken: CancellationToken.None))
        {
            await using var other = await spilling.Database.CreateSessionAsync(CancellationToken.None);
            await other.ExecuteAsync("DELETE FROM t", cancellationToken: CancellationToken.None);
            spilling.Purge();
            spilling.Chunks("t").ShouldBe(0);
            rows = await SqlT1ScalarTests.ReadAsync(result);
        }

        // Assert
        plan.ShouldContain("spill", Case.Sensitive);
        rows.Select(Describe).Order().ShouldBe((await roomy.RowsAsync(sql)).Select(Describe).Order());
        spilling.SpillFiles.ShouldBe(0);
    }

    [Fact(DisplayName = "Cohesion Test [Database] - Large values: Should tell the columns of a row that a spill wrote out apart")]
    public async Task Select_LargeValuesOfTwoColumnsInRowsThatSpill_ShouldReturnBothAsync()
    {
        // Arrange
        await using var database = await LargeValueDatabase.CreateSpillingAsync(256 * 1024);
        await database.ExecuteAsync("CREATE TABLE m(id INT PRIMARY KEY, words TEXT, bytes BYTEA, pad TEXT)");
        for (int id = 1; id <= 300; id++)
        {
            await database.ExecuteAsync("INSERT INTO m VALUES(@id, @words, @bytes, @pad)", ("id", id),
                ("words", LargeValueDatabase.Text(9_000, id)), ("bytes", LargeValueDatabase.Bytes(9_000, id)), ("pad", LargeValueDatabase.Text(1_500, id)));
        }

        // Act
        const string sql = "SELECT x.id, x.bytes, x.words, y.bytes, y.words FROM m x JOIN m y ON x.pad = y.pad";
        var rows = await database.RowsAsync(sql);
        string plan = string.Join('\n', (await database.RowsAsync("EXPLAIN ANALYZE " + sql)).Select(Describe));

        // Assert
        plan.ShouldContain("hash_status=spilled", Case.Sensitive);
        Same([.. rows.OrderBy(row => row[0])], [.. Enumerable.Range(1, 300)
            .Select(id => (Id: id, Bytes: LargeValueDatabase.Bytes(9_000, id), Words: LargeValueDatabase.Text(9_000, id)))
            .Select(row => new object?[] { row.Id, row.Bytes, row.Words, row.Bytes, row.Words })]);
    }

    [Fact(DisplayName = "Cohesion Test [Database] - Large values: Should join an inline value with a stored one when the join spills")]
    public async Task Select_SameValueInlineAndStoredInAJoinThatSpills_ShouldMatchAsync()
    {
        // Arrange: the second column makes every row over 100 too long, so only those rows move the value.
        await using var database = await LargeValueDatabase.CreateSpillingAsync(256 * 1024);
        await database.ExecuteAsync("CREATE TABLE s(id INT PRIMARY KEY, v TEXT, w TEXT)");
        for (int id = 1; id <= 200; id++)
        {
            await database.ExecuteAsync("INSERT INTO s VALUES(@id, @v, @w)", ("id", id),
                ("v", LargeValueDatabase.Text(6_000, id % 100)), ("w", id <= 100 ? "" : LargeValueDatabase.Text(3_000, id)));
        }

        // Act
        const string sql = "SELECT a.id, b.id FROM s a LEFT JOIN s b ON a.v = b.v AND b.id <= 100 WHERE a.id > 100";
        var rows = await database.RowsAsync(sql);
        string plan = string.Join('\n', (await database.RowsAsync("EXPLAIN ANALYZE " + sql)).Select(Describe));

        // Assert
        plan.ShouldContain("hash_status=spilled", Case.Sensitive);
        rows.Count.ShouldBe(100);
        rows.ShouldAllBe(row => Math.Abs((int)row[0]! - (int)row[1]!) == 100);
    }

    [Theory(DisplayName = "Cohesion Test [Database] - Large values: Should spill more of them than the budget holds")]
    [InlineData("SELECT id, big FROM t")]
    [InlineData("SELECT id, big FROM t ORDER BY id")]
    [InlineData("SELECT id, big FROM t ORDER BY big")]
    [InlineData("SELECT DISTINCT big FROM t")]
    [InlineData("SELECT big, COUNT(*) FROM t GROUP BY big")]
    [InlineData("SELECT id, big, ROW_NUMBER() OVER (ORDER BY other) FROM t")]
    [InlineData("SELECT a.big, b.id FROM t a JOIN t b ON a.id = b.other")]
    [InlineData("SELECT a.id, b.big FROM t a LEFT JOIN t b ON a.big = b.big")]
    [InlineData("SELECT big FROM t UNION SELECT big FROM t")]
    [InlineData("SELECT big FROM (SELECT big, other FROM t ORDER BY other LIMIT 100) s")]
    [InlineData("WITH c AS (SELECT id, big FROM t) SELECT big FROM c ORDER BY id")]
    public async Task Select_ManyLargeValues_ShouldReturnThemAllAsync(string sql)
    {
        // Arrange: the values take 6 MB as stored and 12 MB as text, three times the smaller budget.
        await using var spilling = await LargeValueDatabase.CreateSpillingAsync(4 * 1024 * 1024);
        await using var roomy = await LargeValueDatabase.CreateAsync();
        await SeedAsync(spilling, rows: 60);
        await SeedAsync(roomy, rows: 60);

        // Act
        var rows = await spilling.RowsAsync(sql);

        // Assert
        rows.Count.ShouldBe(60);
        rows.Select(Describe).Order().ShouldBe((await roomy.RowsAsync(sql)).Select(Describe).Order());
        spilling.SpillFiles.ShouldBe(0);
    }

    [Theory(DisplayName = "Cohesion Test [Database] - Large values: Should copy more of them than the budget holds")]
    [InlineData(512 * 1024)]
    [InlineData(2 * 1024 * 1024)]
    public async Task CreateTableAs_ManyLargeValues_ShouldStoreThemAllAsync(long budget)
    {
        // Arrange
        await using var database = await LargeValueDatabase.CreateSpillingAsync(budget);
        await SeedAsync(database, rows: 60);

        // Act
        await database.ExecuteAsync("CREATE TABLE copy AS SELECT * FROM t");

        // Assert
        database.Chunks("copy").ShouldBe(database.Chunks("t"));
        (await database.RowsAsync("SELECT COUNT(*) FROM t JOIN copy ON t.id = copy.id AND t.big = copy.big")).ShouldHaveSingleItem()[0].ShouldBe(60L);
    }

    [Theory(DisplayName = "Cohesion Test [Database] - Large values: Should insert more of them than the budget holds")]
    [InlineData("", 0)]
    [InlineData(" ON CONFLICT (id) DO NOTHING", 0)]
    [InlineData(" ON CONFLICT (id) DO NOTHING", 30)]
    [InlineData(" ON CONFLICT (id) DO UPDATE SET big = EXCLUDED.big, other = EXCLUDED.other", 60)]
    [InlineData(" ON CONFLICT (id) DO UPDATE SET big = LOWER(EXCLUDED.big), other = EXCLUDED.other", 30)]
    public async Task InsertSelect_ManyLargeValues_ShouldStoreThemAllAsync(string conflict, int present)
    {
        // Arrange: a text takes 200,000 bytes, and all of them twelve times the budget.
        await using var database = await LargeValueDatabase.CreateSpillingAsync(1024 * 1024);
        await SeedAsync(database, rows: 60);
        await database.ExecuteAsync("CREATE TABLE target(id INT PRIMARY KEY, big TEXT, other INT)");
        await database.ExecuteAsync($"INSERT INTO target SELECT id, 'x', 0 FROM t WHERE id <= {present}");
        bool updates = conflict.Contains("UPDATE", StringComparison.Ordinal);

        // Act
        await database.ExecuteAsync("INSERT INTO target SELECT * FROM t" + conflict);

        // Assert
        int expected = updates ? 60 : 60 - present;
        database.Chunks("target").ShouldBe(expected * ChunksOf(large));
        (await database.RowsAsync("SELECT COUNT(*) FROM t JOIN target ON t.id = target.id AND t.big = target.big AND t.other = target.other"))
            .ShouldHaveSingleItem()[0].ShouldBe((long)expected);
    }

    [Theory(DisplayName = "Cohesion Test [Database] - Large values: Should charge the encoded rows of a batch")]
    [InlineData(1, " ON CONFLICT (id) DO UPDATE SET big = LOWER(EXCLUDED.big)", 384, 640)]
    [InlineData(3, " ON CONFLICT (id) DO UPDATE SET id = EXCLUDED.id + 10", 768, 1024)]
    public async Task InsertSelect_EncodedRowsOverTheBudget_ShouldRefuseThemAsync(int rows, string conflict, int tooSmall, int enough)
    {
        // Arrange: a text takes 200,000 bytes in the batch, a new text 300,000 with its row, and an
        // encoded row 100,000. An update of the key keeps all rows in one batch.
        foreach (int budget in (int[])[tooSmall, enough])
        {
            await using var database = await LargeValueDatabase.CreateAsync(new() { StatementMemoryBudget = budget * 1024L });
            await SeedAsync(database, rows);
            await database.ExecuteAsync("CREATE TABLE target(id INT PRIMARY KEY, big TEXT, other INT)");
            if (rows == 1) { await database.ExecuteAsync("INSERT INTO target VALUES(1, 'x', 0)"); }
            var statement = () => database.ExecuteAsync("INSERT INTO target SELECT * FROM t" + conflict);

            // Act
            var refused = budget == tooSmall ? await statement().ShouldThrowAsync<DatabaseException>() : null;
            if (refused is null) { await statement(); }

            // Assert
            refused?.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS05067");
            database.Chunks("target").ShouldBe(refused is null ? rows * ChunksOf(large) : 0);
        }
    }

    [Fact(DisplayName = "Cohesion Test [Database] - Large values: Should release only the encoded rows of the batch at hand")]
    public void ReleaseStaged_AfterACompletedBatch_ShouldReleaseTheNewRows()
    {
        // Arrange
        var metrics = new SqlStatementMetrics();
        using var batch = new SqlInsertBatch(new SqlInsertSelectPlan(null!, [], null!), isWhole: false, metrics, budget: 1000);
        batch.ReserveStaged(100);
        batch.Complete(written: 1);
        batch.ReserveStaged(40);

        // Act
        batch.ReleaseStaged();

        // Assert
        metrics.HashMemoryBytes.ShouldBe(0);
    }

    [Theory(DisplayName = "Cohesion Test [Database] - Large values: Should convert more of them than the budget holds")]
    [InlineData(512 * 1024)]
    [InlineData(2 * 1024 * 1024)]
    public async Task AlterColumnType_ManyLargeValues_ShouldConvertThemAllAsync(long budget)
    {
        // Arrange
        await using var database = await LargeValueDatabase.CreateSpillingAsync(budget);
        await SeedAsync(database, rows: 60);

        // Act
        await database.ExecuteAsync("ALTER TABLE t ALTER COLUMN big TYPE TEXT USING UPPER(big)");

        // Assert
        database.Chunks("t").ShouldBe(60 * ChunksOf(large));
        (await database.RowsAsync($"SELECT COUNT(*) FROM t WHERE LENGTH(big) = {large} AND big = UPPER(big)")).ShouldHaveSingleItem()[0].ShouldBe(60L);
    }

    [Theory(DisplayName = "Cohesion Test [Database] - Large values: Should refuse to copy a row that the budget cannot hold")]
    [InlineData("SELECT id, big || big || big || big || big || big AS big FROM t ORDER BY other")]
    [InlineData("SELECT id, RPAD('€', 200000, '€') AS big FROM t WHERE id = 1")]
    public async Task CreateTableAs_RowOverTheBudget_ShouldRefuseItAsync(string query)
    {
        // Arrange: the first row takes more than the budget as a value. The second fits as a value of
        // two bytes for a character, and not as a record of three.
        await using var database = await LargeValueDatabase.CreateSpillingAsync(512 * 1024);
        await SeedAsync(database, rows: 3);

        // Act
        var failure = await Should.ThrowAsync<DatabaseException>(() => database.ExecuteAsync("CREATE TABLE copy AS " + query));

        // Assert
        failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS05067");
    }

    [Fact(DisplayName = "Cohesion Test [Database] - Large values: Should count a row's values together against the budget")]
    public async Task Select_RowOverTheBudget_ShouldRefuseItAsync()
    {
        // Arrange: one value needs 300,000 bytes and two of them 600,000.
        await using var database = await LargeValueDatabase.CreateSpillingAsync(512 * 1024);
        await database.ExecuteAsync("CREATE TABLE w(id INT PRIMARY KEY, a TEXT, b TEXT)");
        await database.ExecuteAsync("INSERT INTO w VALUES(1, @v, 'b')", ("v", LargeValueDatabase.Text(large, 1)));
        await database.ExecuteAsync("INSERT INTO w VALUES(2, 'a', @v)", ("v", LargeValueDatabase.Text(large, 2)));
        await database.ExecuteAsync("CREATE TABLE both_values(id INT PRIMARY KEY, a TEXT, b TEXT)");

        // Act
        var one = await database.RowsAsync("SELECT a, b FROM w ORDER BY id");
        var read = await Should.ThrowAsync<DatabaseException>(() => database.RowsAsync("SELECT x.a, y.b FROM w x JOIN w y ON y.id = x.id + 1"));
        var correlated = await Should.ThrowAsync<DatabaseException>(() => database.RowsAsync(
            "SELECT x.a, y.b, (SELECT COUNT(*) FROM w z WHERE z.id = x.id) FROM w x JOIN w y ON y.id = x.id + 1"));

        // Assert
        Same(one, [[LargeValueDatabase.Text(large, 1), "b"], ["a", LargeValueDatabase.Text(large, 2)]]);
        read.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS05067");
        correlated.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS05067");
    }

    [Theory(DisplayName = "Cohesion Test [Database] - Large values: Should give the memory of an encoded row back when an upsert starts over")]
    [InlineData("VALUES(1, @v, 1), (2, 'c', 3) ON CONFLICT(id) DO UPDATE SET other = EXCLUDED.other")]
    [InlineData("SELECT * FROM s ON CONFLICT(id) DO UPDATE SET other = EXCLUDED.other, id = 2")]
    public async Task Upsert_StartingOver_ShouldReleaseTheEncodedRowAsync(string source)
    {
        // Arrange: the first row is encoded when the second one meets a locked row. The budget holds one
        // encoded row. An update of the key keeps all rows of the SELECT in one batch.
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var database = await LargeValueDatabase.CreateAsync(new() { StatementMemoryBudget = 384 * 1024 });
        await database.ExecuteAsync("CREATE TABLE t(id INT PRIMARY KEY, big TEXT, other INT)");
        await database.ExecuteAsync("INSERT INTO t VALUES(2, 'b', 2)");
        await database.ExecuteAsync("CREATE TABLE s(id INT PRIMARY KEY, big TEXT, other INT)");
        await database.ExecuteAsync("INSERT INTO s VALUES(1, @v, 1), (2, 'c', 3)", ("v", LargeValueDatabase.Text(large, 1)));
        await using var session = await database.Database.CreateSessionAsync();
        await using var holder = await session.BeginTransactionAsync();
        await HoldFirstRowAsync(database, holder.Context.Sequence, timeout.Token);
        await using var upsert = await database.Session.BeginTransactionAsync(IsolationLevel.ReadCommitted);
        using var waits = new LockWaitListener(database.Database.Name);

        // Act
        var pending = database.ExecuteAsync("INSERT INTO t " + source, ("v", LargeValueDatabase.Text(large, 1)));
        await waits.WaitForWaitAsync(upsert.Context.Sequence, timeout.Token);
        await holder.CommitAsync();
        await pending;
        await upsert.CommitAsync();

        // Assert
        Same(await database.RowsAsync("SELECT id, big, other FROM t ORDER BY id"), [[1, LargeValueDatabase.Text(large, 1), 1], [2, "b", 3]]);
        database.Chunks("t").ShouldBe(ChunksOf(large));
    }

    [Theory(DisplayName = "Cohesion Test [Database] - Large values: Should charge the values that RETURNING keeps")]
    [InlineData("UPDATE t SET other = other + 1{0} RETURNING id, big")]
    [InlineData("UPDATE t SET other = s.other FROM (SELECT id, other FROM t) s WHERE t.id = s.id{1} RETURNING t.id, t.big")]
    [InlineData("DELETE FROM t{0} RETURNING id, big")]
    [InlineData("DELETE FROM t USING (SELECT id FROM t) s WHERE t.id = s.id{1} RETURNING t.id, t.big")]
    [InlineData("MERGE INTO t USING (SELECT id AS source FROM t) s ON t.id = s.source{1} WHEN MATCHED THEN UPDATE SET other = 1 RETURNING id, big")]
    [InlineData("INSERT INTO t SELECT id, NULL, 7 FROM t{0} ON CONFLICT (id) DO UPDATE SET other = 7 RETURNING id, big")]
    public async Task ExecuteAsync_ReturningOverTheBudget_ShouldRefuseItAsync(string sql)
    {
        // Arrange: each returned text takes 200,000 bytes, so that five of them fit in 2 MB and sixty do not.
        await using var database = await LargeValueDatabase.CreateAsync(new() { StatementMemoryBudget = 2 * 1024 * 1024 });
        await SeedAsync(database, rows: 60);

        // Act
        var refused = await Should.ThrowAsync<DatabaseException>(() => database.RowsAsync(string.Format(null, sql, "", "")));
        var untouched = await database.RowsAsync("SELECT COUNT(*), SUM(other) FROM t WHERE LENGTH(big) = 100000");
        var few = await database.RowsAsync(string.Format(null, sql, " WHERE id < 6", " AND t.id < 6"));

        // Assert
        refused.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS05067");
        untouched.ShouldHaveSingleItem()[0].ShouldBe(60L);
        Same([.. few.OrderBy(row => (int)row[0]!)], [.. Enumerable.Range(1, 5).Select(id => new object?[] { id, LargeValueDatabase.Text(large, id) })]);
    }

    private static string Describe(object?[] row) => string.Join('|', row);

    // The rows without their large values take more than 256 KB, and one large value takes less.
    private static async Task<LargeValueDatabase> CreatePaddedAsync(LargeValueDatabase database)
    {
        await database.ExecuteAsync("CREATE TABLE t(id INT PRIMARY KEY, other INT, pad VARCHAR(600), big TEXT)");
        for (int id = 1; id <= 700; id++)
        {
            await database.ExecuteAsync($"INSERT INTO t VALUES({id}, {id * 7 % 701}, '{LargeValueDatabase.Text(600, id)}', @v)", ("v", LargeValueDatabase.Text(9_000, id)));
        }
        return database;
    }

    private static async Task HoldFirstRowAsync(LargeValueDatabase database, TransactionSequence owner, CancellationToken cancellationToken)
    {
        ulong table = database.Table("t").ObjectId;
        using var records = database.Database.DataStorage.GetUnitIterator(table);
        records.MoveNext().ShouldBeTrue();
        var row = LockResource.Entry(table, SqlRowId.Stored(records.Current.PageId, records.Current.SlotIndex).Number);
        await database.Database.Coordinator.LockManager.AcquireAsync(owner, row, LockMode.Exclusive, cancellationToken);
    }
}
