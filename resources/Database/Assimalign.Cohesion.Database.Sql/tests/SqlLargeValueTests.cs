using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Sql.Tests.TestObjects;
using Assimalign.Cohesion.Database.Storage.Units;
using Assimalign.Cohesion.Database.Transactions;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Tests;

/// <summary>
/// Column values that do not fit in their row are stored in pages of their own (#2156).
/// </summary>
public sealed partial class SqlLargeValueTests
{
    private const int large = 100_000;

    [Theory(DisplayName = "Cohesion Test [Database] - Large values: Should insert, read, update and delete 100 kB of every type that moves")]
    [InlineData("TEXT")]
    [InlineData("VARCHAR(200000)")]
    [InlineData("CHAR(100000)")]
    [InlineData("JSON")]
    [InlineData("JSONB")]
    [InlineData("BYTEA")]
    [InlineData("INT[]")]
    [InlineData("REAL[]")]
    [InlineData("TEXT[]")]
    [InlineData("GEOMETRY")]
    [InlineData("GEOGRAPHY")]
    public async Task ExecuteAsync_LargeValueOfEachType_ShouldRoundTripAsync(string type)
    {
        // Arrange
        string root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string first = Literal(type, 1), second = Literal(type, 2);
            object? expected, replaced;
            await using (var database = await LargeValueDatabase.CreateAsync(new() { RootPath = root }))
            {
                expected = (await database.RowsAsync($"SELECT CAST(@v AS {type})", ("v", first)))[0][0];
                replaced = (await database.RowsAsync($"SELECT CAST(@v AS {type})", ("v", second)))[0][0];
                await database.ExecuteAsync($"CREATE TABLE t(id INT PRIMARY KEY, v {type}, note TEXT)");

                // Act
                await database.ExecuteAsync($"INSERT INTO t VALUES(1, CAST(@v AS {type}), 'a'), (2, NULL, 'b')", ("v", first));

                // Assert
                database.Chunks("t").ShouldBeGreaterThan(10);
                Same((await database.RowsAsync("SELECT id, v, note FROM t ORDER BY id")), [[1, expected, "a"], [2, null, "b"]]);
                (await database.RowsAsync($"SELECT COUNT(*) FROM t WHERE v::TEXT = CAST(@v AS {type})::TEXT", ("v", first)))[0][0].ShouldBe(1L);
                await database.ExecuteAsync($"UPDATE t SET v = CAST(@v AS {type}) WHERE id = 1", ("v", second));
                Same((await database.RowsAsync("SELECT v FROM t WHERE id = 1")), [[replaced]]);
            }

            // Assert: another process finds the same value, and a delete gives every page back.
            await using (var reopened = await LargeValueDatabase.OpenAsync(new() { RootPath = root }))
            {
                Same((await reopened.RowsAsync("SELECT v FROM t WHERE id = 1")), [[replaced]]);
                await reopened.ExecuteAsync("DELETE FROM t WHERE id = 1");
                reopened.Purge();
                reopened.Pages("t").ShouldBe(0);
                (await reopened.RowsAsync("SELECT id FROM t")).ShouldHaveSingleItem()[0].ShouldBe(2);
            }
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact(DisplayName = "Cohesion Test [Database] - Large values: Should move a value only when its row does not fit")]
    public async Task Insert_RowAtTheRecordLimit_ShouldStayInlineAsync()
    {
        // Arrange
        await using var database = await LargeValueDatabase.CreateAsync();
        await database.ExecuteAsync("CREATE TABLE t(id INT, v TEXT)");
        int fits = SlottedPage.MaxRecordSize - SqlRowCodec.Encode(database.Table("t"), [1, ""], new TransactionSequence(1)).Length;

        // Act
        await database.ExecuteAsync("INSERT INTO t VALUES(1, @v)", ("v", new string('x', fits)));
        int inline = database.Pages("t");
        await database.ExecuteAsync("INSERT INTO t VALUES(2, @v)", ("v", new string('x', fits + 1)));

        // Assert
        inline.ShouldBe(0);
        database.Pages("t").ShouldBeGreaterThan(0);
        (await database.RowsAsync("SELECT id, LENGTH(v) FROM t ORDER BY id")).Select(row => (int)row[1]!).ShouldBe([fits, fits + 1]);
    }

    [Fact(DisplayName = "Cohesion Test [Database] - Large values: Should move the largest values first and leave a short row")]
    public void Encode_SeveralLargeValues_ShouldMoveTheLargestFirst()
    {
        // Arrange
        var table = new SqlCatalogTable(1, "dbo", "t", [.. Enumerable.Range(0, 5).Select(index =>
            new SqlCatalogColumn($"c{index}", new DatabaseTypeInfo(DatabaseType.String)))]);
        object?[] values = [new string('a', 500), new string('b', 6000), new string('c', 1500), new string('d', 3000), new string('e', 900)];

        // Act
        byte[] image = SqlRowCodec.Encode(table, values, new TransactionSequence(7));
        var staged = new SqlStagedRow(image);
        for (int index = 0; index < staged.Count; index++) { staged.SetLocation(index, (ulong)index + 1); }
        var row = SqlRowCodec.Decode(SqlStagedRow.GetRecord(image), table, out var writer, out var deleter, out int stored);

        // Assert: 6,000 and 3,000 leave less than 3,000 bytes, and 1,500 brings the row to its target.
        row.Select(value => value is SqlLargeValue).ShouldBe([false, true, true, true, false]);
        SqlStagedRow.GetRecord(image).Length.ShouldBeLessThanOrEqualTo(SqlRowCodec.LargeRowTarget);
        writer.ShouldBe(new TransactionSequence(7));
        deleter.ShouldBe(TransactionSequence.None);
        stored.ShouldBe(5);
        row[0].ShouldBe(values[0]);
        row[4].ShouldBe(values[4]);
    }

    [Theory(DisplayName = "Cohesion Test [Database] - Large values: Should refuse a row that does not fit even without its large values")]
    [InlineData(200)]
    [InlineData(30)]
    public void Encode_TooManyColumns_ShouldReportRowSize(int length)
    {
        // Arrange: a value moves to a pointer of 36 bytes, and one that is shorter than a pointer stays.
        SqlCatalogTable Table(int columns) => new(1, "dbo", "t", [.. Enumerable.Range(0, columns).Select(index =>
            new SqlCatalogColumn($"c{index}", new DatabaseTypeInfo(DatabaseType.String)))]);
        object?[] Row(int columns) => [.. Enumerable.Repeat<object?>(new string('x', length), columns)];
        int one = SqlRowCodec.Encode(Table(1), Row(1), new TransactionSequence(1)).Length;
        int inline = SqlRowCodec.Encode(Table(2), Row(2), new TransactionSequence(1)).Length - one;
        int empty = one - inline;
        int value = Math.Min(inline, SqlLargeValuePointer.Size);
        int most = (SlottedPage.MaxRecordSize - empty) / value;

        // Act
        byte[] fits = SqlRowCodec.Encode(Table(most), Row(most), new TransactionSequence(1));
        var failure = Should.Throw<SqlEvaluationException>(() => SqlRowCodec.Encode(Table(most + 1), Row(most + 1), new TransactionSequence(1)));

        // Assert
        SqlStagedRow.GetRecord(fits).Length.ShouldBeLessThanOrEqualTo(SlottedPage.MaxRecordSize);
        (fits.Length > SlottedPage.MaxRecordSize).ShouldBe(length > SqlLargeValuePointer.Size);
        failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS05042");
        failure.Message.ShouldContain($"size {empty + ((most + 1) * value)} bytes, maximum size {SlottedPage.MaxRecordSize} bytes", Case.Sensitive);
    }

    [Theory(DisplayName = "Cohesion Test [Database] - Large values: Should not read a value that a statement does not use")]
    [InlineData("SELECT id, other FROM t")]
    [InlineData("SELECT COUNT(*) FROM t")]
    [InlineData("SELECT COUNT(big) FROM t")]
    [InlineData("SELECT other, COUNT(big) FROM t GROUP BY other")]
    [InlineData("SELECT other, COUNT(big) FROM t GROUP BY ROLLUP(other)")]
    [InlineData("SELECT COUNT(big ORDER BY id) FROM t")]
    [InlineData("SELECT COUNT(big) OVER (PARTITION BY other) FROM t")]
    [InlineData("SELECT id FROM t WHERE other = 1")]
    [InlineData("SELECT id FROM t WHERE id = 2")]
    [InlineData("SELECT id FROM t WHERE big IS NULL")]
    [InlineData("SELECT id FROM t WHERE big IS NOT NULL")]
    [InlineData("SELECT other, COUNT(*), SUM(id) FROM t GROUP BY other ORDER BY other")]
    [InlineData("SELECT id FROM t ORDER BY other DESC, id LIMIT 2")]
    [InlineData("SELECT a.id, b.other FROM t a JOIN t b ON a.id = b.other")]
    [InlineData("SELECT id FROM t WHERE EXISTS (SELECT 1 FROM t s WHERE s.other = t.id)")]
    [InlineData("SELECT id, ROW_NUMBER() OVER (ORDER BY other) FROM t")]
    [InlineData("SELECT other, COUNT(*) FROM t GROUP BY GROUPING SETS ((other), ())")]
    [InlineData("SELECT DISTINCT other FROM t")]
    [InlineData("SELECT id FROM (SELECT * FROM t) s ORDER BY id")]
    [InlineData("SELECT s.id FROM (SELECT * FROM (SELECT big AS value, id FROM t WHERE id > 1) q) s JOIN t ON t.id = s.id")]
    [InlineData("SELECT COUNT(value) FROM (SELECT big AS value FROM t) s")]
    [InlineData("WITH c AS (SELECT * FROM t) SELECT a.id FROM c a JOIN c b ON a.id = b.other")]
    [InlineData("SELECT id, other FROM v WHERE other > 0")]
    [InlineData("SELECT t.id, s.other FROM t CROSS JOIN LATERAL (SELECT * FROM t i WHERE i.id = t.other) s")]
    [InlineData("CREATE INDEX ix_other ON t(other)")]
    [InlineData("CREATE UNIQUE INDEX ix_unique ON t(id, other)")]
    [InlineData("CREATE INDEX ix_part ON t(id) WHERE other > 0")]
    [InlineData("ALTER TABLE t ADD CONSTRAINT positive CHECK (id > 0)")]
    [InlineData("UPDATE t SET other = other + 1")]
    [InlineData("UPDATE t SET other = 7 WHERE id = 1 RETURNING id")]
    [InlineData("INSERT INTO t VALUES (1, 'x', 5) ON CONFLICT(id) DO UPDATE SET other = EXCLUDED.other")]
    [InlineData("MERGE INTO t USING (SELECT 1 AS k) s ON t.id = s.k WHEN MATCHED THEN UPDATE SET other = 9")]
    [InlineData("DELETE FROM t WHERE other = 1")]
    [InlineData("DELETE FROM t")]
    public async Task ExecuteAsync_LargeColumnNotUsed_ShouldNotReadItAsync(string sql)
    {
        // Arrange
        await using var database = await LargeValueDatabase.CreateAsync();
        await SeedAsync(database, rows: 5);
        await database.ExecuteAsync("CREATE VIEW v AS SELECT * FROM t");

        // Act
        int reads = await database.CountReadsAsync(() => database.ExecuteOrReadAsync(sql));

        // Assert
        reads.ShouldBe(0);
    }

    [Theory(DisplayName = "Cohesion Test [Database] - Large values: Should read a value where a statement uses it")]
    [InlineData("SELECT big FROM t WHERE id = 1", 1)]
    [InlineData("SELECT id FROM t WHERE LENGTH(big) > 10 AND other = 1", 1)]
    [InlineData("SELECT id FROM t WHERE other = 1 AND LENGTH(big) > 10", 1)]
    [InlineData("SELECT MAX(big) FROM t", 5)]
    [InlineData("SELECT COUNT(DISTINCT big) FROM t", 5)]
    [InlineData("SELECT big FROM t", 5)]
    public async Task ExecuteAsync_LargeColumnUsed_ShouldReadItAsync(string sql, int fewest)
    {
        // Arrange
        await using var database = await LargeValueDatabase.CreateAsync();
        await SeedAsync(database, rows: 5);

        // Act
        int reads = await database.CountReadsAsync(() => database.ExecuteOrReadAsync(sql));

        // Assert: a value that is used twice may be read twice when the first copy was collected.
        reads.ShouldBeInRange(fewest, 10);
    }

    [Fact(DisplayName = "Cohesion Test [Database] - Large values: Should not read a value again for each use in an expression")]
    public async Task ExecuteAsync_LargeColumnUsedOften_ShouldRememberItAsync()
    {
        // Arrange
        await using var database = await LargeValueDatabase.CreateAsync();
        await SeedAsync(database, rows: 1);

        // Act
        int reads = await database.CountReadsAsync(() => database.ExecuteOrReadAsync(
            "SELECT id FROM t WHERE " + string.Join(" + ", Enumerable.Repeat("LENGTH(big)", 20)) + " > 0"));

        // Assert: a collection between two uses can drop the value, but not between all of them.
        reads.ShouldBeInRange(1, 10);
    }

    [Theory(DisplayName = "Cohesion Test [Database] - Large values: Should take an inline value and a stored value for equal")]
    [InlineData("SELECT COUNT(*) FROM s GROUP BY v", 1)]
    [InlineData("SELECT DISTINCT v FROM s", 1)]
    [InlineData("SELECT COUNT(*) OVER (PARTITION BY v) FROM s", 2)]
    [InlineData("SELECT v FROM s UNION SELECT v FROM s", 1)]
    [InlineData("SELECT v FROM s WHERE id = 1 INTERSECT SELECT v FROM s WHERE id = 2", 1)]
    [InlineData("SELECT v FROM s WHERE id = 1 EXCEPT SELECT v FROM s WHERE id = 2", 0)]
    [InlineData("SELECT a.id, b.id FROM s a JOIN s b ON a.v = b.v", 4)]
    [InlineData("SELECT id FROM s WHERE v IN (SELECT i.v FROM s i WHERE i.id = 1)", 2)]
    [InlineData("SELECT id FROM s WHERE v IN (SELECT i.v FROM s i WHERE i.id = 2)", 2)]
    [InlineData("SELECT id FROM s WHERE id = 1 AND v = (SELECT i.v FROM s i WHERE i.id = 2)", 1)]
    public async Task ExecuteAsync_SameValueInlineAndStored_ShouldMatchAsync(string sql, int rows)
    {
        // Arrange: the second column makes the second row too long, so only that row moves the value.
        await using var database = await LargeValueDatabase.CreateAsync();
        await database.ExecuteAsync("CREATE TABLE s(id INT PRIMARY KEY, v TEXT, w TEXT)");
        await database.ExecuteAsync("INSERT INTO s VALUES(1, @v, '')", ("v", LargeValueDatabase.Text(6_000)));
        int inline = database.Chunks("s");
        await database.ExecuteAsync("INSERT INTO s VALUES(2, @v, @w)", ("v", LargeValueDatabase.Text(6_000)), ("w", LargeValueDatabase.Text(3_000, 2)));

        // Act
        var result = await database.RowsAsync(sql);

        // Assert
        inline.ShouldBe(0);
        database.Chunks("s").ShouldBe(2);
        result.Count.ShouldBe(rows);
    }

    [Fact(DisplayName = "Cohesion Test [Database] - Large values: Should keep a value's pages when an update leaves the column alone")]
    public async Task Update_OtherColumn_ShouldKeepTheStoredValueAsync()
    {
        // Arrange
        await using var database = await LargeValueDatabase.CreateAsync();
        await SeedAsync(database, rows: 1);
        int chunks = database.Chunks("t");
        ulong location = Pointer(database).Location;

        // Act
        for (int count = 0; count < 5; count++) { await database.ExecuteAsync("UPDATE t SET other = other + 1"); }
        int updated = database.Chunks("t");
        database.Purge();

        // Assert: the dead versions shared the value with the live one, so the purge keeps it.
        updated.ShouldBe(chunks);
        database.Chunks("t").ShouldBe(chunks);
        Pointer(database).Location.ShouldBe(location);
        (await database.RowsAsync("SELECT big, other FROM t")).ShouldHaveSingleItem().ShouldBe([LargeValueDatabase.Text(large, 1), 6]);
        await database.ExecuteAsync("DELETE FROM t");
        database.Purge();
        database.Pages("t").ShouldBe(0);
    }

    [Fact(DisplayName = "Cohesion Test [Database] - Large values: Should keep a replaced value for an older snapshot and free it afterwards")]
    public async Task Update_LargeColumn_ShouldKeepTheOldValueForAnOlderSnapshotAsync()
    {
        // Arrange
        await using var database = await LargeValueDatabase.CreateAsync();
        await SeedAsync(database, rows: 1);
        int pages = database.Pages("t");
        string before = LargeValueDatabase.Text(large, 1), after = LargeValueDatabase.Text(large, 99);
        await using var reader = await database.Database.CreateSessionAsync();
        var snapshot = await reader.BeginTransactionAsync(IsolationLevel.Snapshot);
        (await LargeValueDatabase.RowsAsync(reader, "SELECT id FROM t")).ShouldHaveSingleItem();

        // Act
        await database.ExecuteAsync("UPDATE t SET big = @v", ("v", after));
        database.Purge();
        var older = await LargeValueDatabase.RowsAsync(reader, "SELECT big FROM t");
        await snapshot.CommitAsync();
        int kept = database.Pages("t");
        database.Purge();

        // Assert
        older.ShouldHaveSingleItem()[0].ShouldBe(before);
        kept.ShouldBeGreaterThan(pages);
        database.Pages("t").ShouldBe(pages);
        (await database.RowsAsync("SELECT big FROM t")).ShouldHaveSingleItem()[0].ShouldBe(after);
    }

    [Theory(DisplayName = "Cohesion Test [Database] - Large values: Should leave no page behind after a rollback")]
    [InlineData("INSERT INTO t VALUES(10, @v, 1)")]
    [InlineData("UPDATE t SET big = @v")]
    [InlineData("UPDATE t SET big = @v, other = 0 WHERE id = 1")]
    [InlineData("UPDATE t SET other = 0")]
    [InlineData("DELETE FROM t")]
    public async Task Rollback_LargeValueWrite_ShouldLeaveNoPageAsync(string sql)
    {
        // Arrange
        await using var database = await LargeValueDatabase.CreateAsync();
        await SeedAsync(database, rows: 3);
        long used = database.UsedPages;
        int chunks = database.Chunks("t");

        // Act
        var transaction = await database.Session.BeginTransactionAsync();
        await database.ExecuteAsync(sql, ("v", LargeValueDatabase.Text(large, 50)));
        await transaction.RollbackAsync();

        // Assert
        database.Chunks("t").ShouldBe(chunks);
        database.UsedPages.ShouldBe(used);
        await SeededAsync(database, rows: 3);
        database.Purge();
        database.Chunks("t").ShouldBe(chunks);
        await SeededAsync(database, rows: 3);
    }

    [Fact(DisplayName = "Cohesion Test [Database] - Large values: Should undo only the writes after a savepoint")]
    public async Task RollbackToSavepoint_LargeValueWrites_ShouldKeepTheEarlierOnesAsync()
    {
        // Arrange
        await using var database = await LargeValueDatabase.CreateAsync();
        await SeedAsync(database, rows: 2);
        string kept = LargeValueDatabase.Text(large, 60);

        // Act
        await database.ExecuteAsync("BEGIN");
        await database.ExecuteAsync("UPDATE t SET big = @v WHERE id = 1", ("v", kept));
        long used = database.UsedPages;
        int chunks = database.Chunks("t");
        await database.ExecuteAsync("SAVEPOINT s");
        await database.ExecuteAsync("UPDATE t SET big = @v", ("v", LargeValueDatabase.Text(large, 61)));
        await database.ExecuteAsync("INSERT INTO t VALUES(9, @v, 9)", ("v", LargeValueDatabase.Text(large, 62)));
        await database.ExecuteAsync("DELETE FROM t WHERE id = 2");
        await database.ExecuteAsync("ROLLBACK TO SAVEPOINT s");
        int undone = database.Chunks("t");
        long left = database.UsedPages;
        await database.ExecuteAsync("COMMIT");
        database.Purge();

        // Assert
        undone.ShouldBe(chunks);
        left.ShouldBe(used);
        (await database.RowsAsync("SELECT big FROM t ORDER BY id")).Select(row => row[0]).ShouldBe([kept, LargeValueDatabase.Text(large, 2)]);
        database.Chunks("t").ShouldBe(2 * ChunksOf(large));
    }

    [Theory(DisplayName = "Cohesion Test [Database] - Large values: Should undo them from temporary files")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Rollback_UndoInTemporaryFiles_ShouldLeaveNoPageAsync(bool savepoint)
    {
        // Arrange
        await using var database = await LargeValueDatabase.CreateSpillingAsync(8 * 1024 * 1024, undoMemory: 32 * 1024);
        await SeedAsync(database, rows: 20);
        long used = database.UsedPages;

        // Act: each value has 13 chunks, and each written or deleted chunk is an entry of the undo.
        await database.ExecuteAsync("BEGIN");
        await database.ExecuteAsync("UPDATE t SET other = other WHERE id = 1");
        await database.ExecuteAsync("SAVEPOINT s");
        for (int write = 0; write < 150; write++)
        {
            await database.ExecuteAsync($"UPDATE t SET big = @v WHERE id = {write % 20 + 1}", ("v", LargeValueDatabase.Text(large, 70 + write)));
        }
        await database.ExecuteAsync("DELETE FROM t WHERE id > 5");
        int files = database.SpillFiles;
        await database.ExecuteAsync(savepoint ? "ROLLBACK TO SAVEPOINT s" : "ROLLBACK");
        long left = database.UsedPages;
        if (savepoint) { await database.ExecuteAsync("COMMIT"); }

        // Assert
        files.ShouldBeGreaterThan(0);
        left.ShouldBe(used);
        await SeededAsync(database, rows: 20);
        database.Purge();
        database.Chunks("t").ShouldBe(20 * ChunksOf(large));
        database.SpillFiles.ShouldBe(0);
    }

    [Fact(DisplayName = "Cohesion Test [Database] - Large values: Should leave no page of a statement that fails")]
    public async Task Insert_FailingStatement_ShouldLeaveNoPageAsync()
    {
        // Arrange
        await using var database = await LargeValueDatabase.CreateAsync();
        await SeedAsync(database, rows: 1);
        long used = database.UsedPages;

        // Act: the second row repeats a key after the first one was written.
        await Should.ThrowAsync<SqlConstraintViolationException>(() => database.ExecuteAsync("INSERT INTO t VALUES(5, @v, 1), (1, @v, 1)",
            ("v", LargeValueDatabase.Text(large, 70))));

        // Assert
        database.UsedPages.ShouldBe(used);
        database.Chunks("t").ShouldBe(ChunksOf(large));
    }

    private static async Task SeedAsync(LargeValueDatabase database, int rows)
    {
        await database.ExecuteAsync("CREATE TABLE t(id INT PRIMARY KEY, big TEXT, other INT)");
        for (int id = 1; id <= rows; id++) { await database.ExecuteAsync($"INSERT INTO t VALUES({id}, @v, {id})", ("v", LargeValueDatabase.Text(large, id))); }
    }

    private static async Task SeededAsync(LargeValueDatabase database, int rows)
    {
        var read = await database.RowsAsync("SELECT id, big, other FROM t ORDER BY id");
        read.Count.ShouldBe(rows);
        for (int id = 1; id <= rows; id++) { read[id - 1].ShouldBe([id, LargeValueDatabase.Text(large, id), id]); }
    }

    private static SqlLargeValuePointer Pointer(LargeValueDatabase database)
    {
        var table = database.Table("t");
        SqlLargeValuePointer? pointer = null;
        using var records = database.Database.DataStorage.GetUnitIterator(table.ObjectId);
        while (records.MoveNext())
        {
            if (SqlRowCodec.ReadStamps(records.Current.Data.Span).Deleter != TransactionSequence.None) { continue; }
            pointer.ShouldBeNull();
            pointer = SqlRowCodec.ReadPointers(records.Current.Data.Span).ShouldNotBeNull().ShouldHaveSingleItem();
        }
        return pointer.ShouldNotBeNull();
    }

    // A text component has a tag, a collation, the text and two closing bytes.
    private static int ChunksOf(int length) => (length + 5 + SqlStorage.LargeValueChunkCapacity - 1) / SqlStorage.LargeValueChunkCapacity;

    private static void Same(List<object?[]> actual, object?[][] expected)
    {
        actual.Count.ShouldBe(expected.Length);
        for (int row = 0; row < expected.Length; row++)
        {
            for (int column = 0; column < expected[row].Length; column++)
            {
                if (expected[row][column] is Array array) { actual[row][column].ShouldBeAssignableTo<Array>()!.Cast<object?>().ShouldBe(array.Cast<object?>()); }
                else { actual[row][column].ShouldBe(expected[row][column]); }
            }
        }
    }

    private static string Literal(string type, int seed)
    {
        var random = new Random(seed);
        return type switch
        {
            "JSON" or "JSONB" => "{\"a\": [" + string.Join(", ", Enumerable.Range(0, large / 8).Select(_ => random.Next(100_000, 999_999))) + "], \"b\": \"é\"}",
            "BYTEA" => "\\x" + Convert.ToHexString(LargeValueDatabase.Bytes(large, seed)).ToLowerInvariant(),
            "INT[]" => "{" + string.Join(",", Enumerable.Range(0, large / 4).Select(index => index == 7 ? "NULL" : random.Next().ToString())) + "}",
            "REAL[]" => "{" + string.Join(",", Enumerable.Range(0, large / 4).Select(_ => (random.Next(2000) - 1000) / 8f)) + "}",
            "TEXT[]" => "{" + string.Join(",", Enumerable.Range(0, large / 50).Select(index => LargeValueDatabase.Text(50, seed + index))) + "}",
            "GEOMETRY" or "GEOGRAPHY" => "LINESTRING(" + string.Join(",", Enumerable.Range(0, large / 16).Select(_ => $"{random.Next(180)} {random.Next(90)}")) + ")",
            _ => LargeValueDatabase.Text(large, seed),
        };
    }
}
