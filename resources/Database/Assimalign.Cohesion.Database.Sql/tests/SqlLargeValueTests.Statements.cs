using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Sql.Tests.TestObjects;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Sql.Tests;

public sealed partial class SqlLargeValueTests
{
    [Fact(DisplayName = "Cohesion Test [Database] - Large values: Should store and replace them through INSERT ON CONFLICT")]
    public async Task Upsert_LargeValues_ShouldStoreOneValuePerRowAsync()
    {
        // Arrange
        await using var database = await LargeValueDatabase.CreateAsync();
        await SeedAsync(database, rows: 2);
        string first = LargeValueDatabase.Text(large, 80), second = LargeValueDatabase.Text(large, 81);

        // Act
        var returned = await database.RowsAsync(
            "INSERT INTO t VALUES(1, @a, 7), (3, @b, 8) ON CONFLICT(id) DO UPDATE SET big = EXCLUDED.big RETURNING id, big, other",
            ("a", first), ("b", second));
        database.Purge();

        // Assert
        Same(returned, [[1, first, 1], [3, second, 8]]);
        Same(await database.RowsAsync("SELECT id, big, other FROM t ORDER BY id"),
            [[1, first, 1], [2, LargeValueDatabase.Text(large, 2), 2], [3, second, 8]]);
        database.Chunks("t").ShouldBe(3 * ChunksOf(large));
    }

    [Fact(DisplayName = "Cohesion Test [Database] - Large values: Should insert, replace and delete them through MERGE")]
    public async Task Merge_LargeValues_ShouldStoreOneValuePerRowAsync()
    {
        // Arrange
        await using var database = await LargeValueDatabase.CreateAsync();
        await SeedAsync(database, rows: 3);
        await database.ExecuteAsync("CREATE TABLE s(id INT PRIMARY KEY, big TEXT)");
        foreach (int id in new[] { 2, 3, 4 }) { await database.ExecuteAsync($"INSERT INTO s VALUES({id}, @v)", ("v", LargeValueDatabase.Text(large, 90 + id))); }

        // Act
        await database.ExecuteAsync("""
            MERGE INTO t USING s ON t.id = s.id
            WHEN MATCHED AND t.id = 3 THEN DELETE
            WHEN MATCHED THEN UPDATE SET big = s.big
            WHEN NOT MATCHED THEN INSERT VALUES(s.id, s.big, 40)
            """);
        await database.ExecuteAsync("DROP TABLE s");
        database.Purge();

        // Assert
        Same(await database.RowsAsync("SELECT id, big, other FROM t ORDER BY id"),
            [[1, LargeValueDatabase.Text(large, 1), 1], [2, LargeValueDatabase.Text(large, 92), 2], [4, LargeValueDatabase.Text(large, 94), 40]]);
        database.Chunks("t").ShouldBe(3 * ChunksOf(large));
    }

    [Fact(DisplayName = "Cohesion Test [Database] - Large values: Should give every table its own copy")]
    public async Task CopyBetweenTables_LargeValues_ShouldNotShareThemAsync()
    {
        // Arrange
        await using var database = await LargeValueDatabase.CreateAsync();
        await SeedAsync(database, rows: 3);
        await database.ExecuteAsync("CREATE TABLE inserted(id INT PRIMARY KEY, big TEXT, other INT)");
        await database.ExecuteAsync("CREATE TABLE joined(id INT PRIMARY KEY, big TEXT, other INT)");
        await database.ExecuteAsync("INSERT INTO joined VALUES(1, 'a', 1), (2, 'b', 2), (3, 'c', 3)");

        // Act
        await database.ExecuteAsync("INSERT INTO inserted SELECT * FROM t");
        await database.ExecuteAsync("CREATE TABLE created AS SELECT * FROM t");
        await database.ExecuteAsync("UPDATE joined SET big = t.big FROM t WHERE t.id = joined.id");
        await database.ExecuteAsync("DROP TABLE t");
        await ReclamationWait.DrainReclamationAsync(database.Database, CancellationToken.None);
        database.Purge();

        // Assert
        foreach (string table in new[] { "inserted", "created", "joined" })
        {
            Same(await database.RowsAsync($"SELECT id, big, other FROM {table} ORDER BY id"),
                [.. Enumerable.Range(1, 3).Select(id => new object?[] { id, LargeValueDatabase.Text(large, id), id })]);
            database.Chunks(table).ShouldBe(3 * ChunksOf(large));
        }
    }

    [Fact(DisplayName = "Cohesion Test [Database] - Large values: Should leave the records of a reserved owner alone when a table goes")]
    public async Task DropTable_RecordOfAReservedOwner_ShouldStayAsync()
    {
        // Arrange: the owners of large values have the highest bit, and so do the engine's reserved owners.
        const ulong reserved = ulong.MaxValue - 255;
        await using var database = await LargeValueDatabase.CreateAsync();
        await SeedAsync(database, rows: 3);
        (PageId Page, int Slot) record;
        using (var bracket = database.Database.DataStorage.BeginTransaction())
        {
            record = database.Database.DataStorage.InsertRow(bracket, reserved, LargeValueDatabase.Bytes(100));
            bracket.Commit();
        }

        // Act
        await database.ExecuteAsync("DELETE FROM t WHERE id = 1");
        database.Purge();
        await database.ExecuteAsync("DROP TABLE t");
        await ReclamationWait.DrainReclamationAsync(database.Database, CancellationToken.None);

        // Assert
        database.Database.DataStorage.TryReadRecord(record.Page, record.Slot, reserved, out var kept).ShouldBeTrue();
        kept.ToArray().ShouldBe(LargeValueDatabase.Bytes(100));
    }

    [Fact(DisplayName = "Cohesion Test [Database] - Large values: Should keep or free them with the child rows of a foreign key")]
    public async Task DeleteParent_ChildrenWithLargeValues_ShouldKeepOrFreeThemAsync()
    {
        // Arrange
        await using var database = await LargeValueDatabase.CreateAsync();
        await database.ExecuteAsync("CREATE TABLE p(id INT PRIMARY KEY)");
        await database.ExecuteAsync("INSERT INTO p VALUES(1), (2)");
        await database.ExecuteAsync("CREATE TABLE kept(id INT PRIMARY KEY, pid INT REFERENCES p(id) ON DELETE SET NULL, big TEXT)");
        await database.ExecuteAsync("CREATE TABLE gone(id INT PRIMARY KEY, pid INT REFERENCES p(id) ON DELETE CASCADE, big TEXT)");
        string value = LargeValueDatabase.Text(large, 5);
        foreach (string table in new[] { "kept", "gone" }) { await database.ExecuteAsync($"INSERT INTO {table} VALUES(1, 1, @v), (2, 2, @v)", ("v", value)); }

        // Act
        int reads = await database.CountReadsAsync(() => database.ExecuteAsync("DELETE FROM p WHERE id = 1"));
        database.Purge();

        // Assert
        reads.ShouldBe(0);
        Same(await database.RowsAsync("SELECT id, pid, big FROM kept ORDER BY id"), [[1, null, value], [2, 2, value]]);
        Same(await database.RowsAsync("SELECT id, pid, big FROM gone"), [[2, 2, value]]);
        database.Chunks("kept").ShouldBe(2 * ChunksOf(large));
        database.Chunks("gone").ShouldBe(ChunksOf(large));
    }

    [Theory(DisplayName = "Cohesion Test [Database] - Large values: Should free what a clustered table replaces or deletes")]
    [InlineData("UPDATE {0} SET big = 'short' WHERE id > 1", 1)]
    [InlineData("UPDATE {0} SET id = id + 10", 3)]
    [InlineData("UPDATE {0} SET big = s.big FROM s WHERE {0}.id = s.id", 3)]
    [InlineData("DELETE FROM {0} WHERE id > 1", 1)]
    [InlineData("DELETE FROM {0} USING s WHERE {0}.id = s.id", 1)]
    [InlineData("MERGE INTO {0} USING s ON {0}.id = s.id WHEN MATCHED AND s.id = 3 THEN DELETE WHEN MATCHED THEN UPDATE SET big = s.big", 2)]
    [InlineData("INSERT INTO {0} SELECT id, 1, big FROM s ON CONFLICT(id) DO UPDATE SET big = EXCLUDED.big", 3)]
    [InlineData("UPDATE p SET id = id + 10", 3)]
    [InlineData("DELETE FROM p WHERE id > 1", 1)]
    public async Task Execute_ClusteredTable_ShouldFreeOldValuesAsync(string sql, int values)
    {
        // Arrange
        await using var database = await LargeValueDatabase.CreateAsync();
        await database.ExecuteAsync("CREATE TABLE p(id INT PRIMARY KEY)");
        await database.ExecuteAsync("INSERT INTO p VALUES(1), (2), (3)");
        await database.ExecuteAsync("CREATE TABLE s(id INT PRIMARY KEY, big TEXT)");
        foreach (int id in new[] { 2, 3 }) { await database.ExecuteAsync($"INSERT INTO s VALUES({id}, @v)", ("v", LargeValueDatabase.Text(large, 90 + id))); }
        string[] tables = ["clustered", "plain"];
        foreach (string table in tables)
        {
            await database.ExecuteAsync($"CREATE TABLE {table}(id INT PRIMARY KEY {(table == "plain" ? "" : "CLUSTERED")}, " +
                "pid INT REFERENCES p(id) ON DELETE CASCADE ON UPDATE CASCADE, big TEXT)");
            for (int id = 1; id <= 3; id++) { await database.ExecuteAsync($"INSERT INTO {table} VALUES({id}, {id}, @v)", ("v", LargeValueDatabase.Text(large, id))); }
        }

        // Act
        foreach (string statement in tables.Select(table => sql.Replace("{0}", table, StringComparison.Ordinal)).Distinct())
        {
            await database.ExecuteAsync(statement);
        }
        database.Purge();

        // Assert
        Same(await database.RowsAsync("SELECT * FROM clustered ORDER BY id"), [.. await database.RowsAsync("SELECT * FROM plain ORDER BY id")]);
        foreach (string table in tables) { database.Chunks(table).ShouldBe(values * ChunksOf(large), table); }
    }

    [Fact(DisplayName = "Cohesion Test [Database] - Large values: Should compute generated columns from them and store large results")]
    public async Task Update_GeneratedFromLargeValue_ShouldFollowTheValueAsync()
    {
        // Arrange
        await using var database = await LargeValueDatabase.CreateAsync();
        await database.ExecuteAsync("""
            CREATE TABLE t(id INT PRIMARY KEY, big TEXT, other INT, size BIGINT GENERATED ALWAYS AS (LENGTH(big)) STORED,
                upper_big TEXT GENERATED ALWAYS AS (UPPER(big)) STORED)
            """);
        string first = LargeValueDatabase.Text(large, 6), second = LargeValueDatabase.Text(large + 1, 7);

        // Act
        await database.ExecuteAsync("INSERT INTO t(id, big, other) VALUES(1, @v, 1)", ("v", first));
        var inserted = await database.RowsAsync("SELECT size, upper_big FROM t");
        await database.ExecuteAsync("UPDATE t SET other = 2");
        var untouched = await database.RowsAsync("SELECT size, upper_big FROM t");
        await database.ExecuteAsync("UPDATE t SET big = @v", ("v", second));
        var replaced = await database.RowsAsync("SELECT size, upper_big FROM t");
        database.Purge();

        // Assert
        Same(inserted, [[(long)large, first.ToUpperInvariant()]]);
        Same(untouched, [[(long)large, first.ToUpperInvariant()]]);
        Same(replaced, [[(long)large + 1, second.ToUpperInvariant()]]);
        database.Chunks("t").ShouldBe(2 * ChunksOf(large + 1));
    }

    [Fact(DisplayName = "Cohesion Test [Database] - Large values: Should return them from INSERT, UPDATE and DELETE")]
    public async Task Returning_LargeValues_ShouldReturnTheRowOfEachWriteAsync()
    {
        // Arrange
        await using var database = await LargeValueDatabase.CreateAsync();
        await SeedAsync(database, rows: 0);
        string first = LargeValueDatabase.Text(large, 8), second = LargeValueDatabase.Text(large, 9);

        // Act
        var inserted = await database.RowsAsync("INSERT INTO t VALUES(1, @v, 1) RETURNING big, other", ("v", first));
        var kept = await database.RowsAsync("UPDATE t SET other = 2 RETURNING big, other");
        var replaced = await database.RowsAsync("UPDATE t SET big = @v RETURNING big, other", ("v", second));
        var deleted = await database.RowsAsync("DELETE FROM t RETURNING big, other");
        database.Purge();

        // Assert
        Same(inserted, [[first, 1]]);
        Same(kept, [[first, 2]]);
        Same(replaced, [[second, 2]]);
        Same(deleted, [[second, 2]]);
        database.Pages("t").ShouldBe(0);
    }

    [Theory(DisplayName = "Cohesion Test [Database] - Large values: Should copy a table and a query out with them")]
    [InlineData("COPY t TO STDOUT")]
    [InlineData("COPY (SELECT * FROM t ORDER BY id) TO STDOUT")]
    public async Task CopyToAsync_LargeValues_ShouldWriteThemAsync(string sql)
    {
        // Arrange
        await using var database = await LargeValueDatabase.CreateAsync();
        await SeedAsync(database, rows: 3);
        using var output = new MemoryStream();

        // Act
        long count = await database.Session.CopyToAsync(sql, output, CancellationToken.None);

        // Assert
        count.ShouldBe(3);
        Encoding.UTF8.GetString(output.ToArray()).ShouldBe(string.Concat(Enumerable.Range(1, 3).Select(id => $"{id}\t{LargeValueDatabase.Text(large, id)}\t{id}\n")));
    }

    [Fact(DisplayName = "Cohesion Test [Database] - Large values: Should free the values of a dropped column with their rows")]
    public async Task DropColumn_LargeValues_ShouldFreeThemWithTheirRowsAsync()
    {
        // Arrange
        await using var database = await LargeValueDatabase.CreateAsync();
        await SeedAsync(database, rows: 3);

        // Act
        await database.ExecuteAsync("ALTER TABLE t DROP COLUMN big");
        database.Purge();
        int dropped = database.Chunks("t");
        await database.ExecuteAsync("UPDATE t SET other = 10 WHERE id = 1");
        await database.ExecuteAsync("DELETE FROM t WHERE id = 2");
        database.Purge();

        // Assert
        dropped.ShouldBe(3 * ChunksOf(large));
        database.Chunks("t").ShouldBe(ChunksOf(large));
        Same(await database.RowsAsync("SELECT * FROM t ORDER BY id"), [[1, 10], [3, 3]]);
        await database.ExecuteAsync("DELETE FROM t");
        database.Purge();
        database.Pages("t").ShouldBe(0);
    }

    [Theory(DisplayName = "Cohesion Test [Database] - Large values: Should carry them over when ALTER TABLE rewrites the rows")]
    [InlineData("ALTER TABLE t ALTER COLUMN big TYPE VARCHAR(200000)")]
    [InlineData("ALTER TABLE t ALTER COLUMN other TYPE BIGINT")]
    [InlineData("ALTER TABLE t ADD COLUMN size BIGINT GENERATED ALWAYS AS (LENGTH(big)) STORED")]
    public async Task AlterTable_RewriteWithLargeValues_ShouldStoreThemForTheNewRowsAsync(string sql)
    {
        // Arrange
        await using var database = await LargeValueDatabase.CreateAsync();
        await SeedAsync(database, rows: 5);
        long used = database.UsedPages;

        // Act
        await database.ExecuteAsync(sql);
        await ReclamationWait.DrainReclamationAsync(database.Database, CancellationToken.None);
        database.Purge();

        // Assert
        (await database.RowsAsync("SELECT big FROM t ORDER BY id")).Select(row => row[0]).ShouldBe(Enumerable.Range(1, 5).Select(id => LargeValueDatabase.Text(large, id)));
        database.Chunks("t").ShouldBe(5 * ChunksOf(large));
        database.UsedPages.ShouldBeInRange(used - 3, used + 3);
    }

    [Fact(DisplayName = "Cohesion Test [Database] - Large values: Should free a value written and removed in one transaction")]
    public async Task Commit_ValueWrittenAndRemovedInOneTransaction_ShouldFreeItAsync()
    {
        // Arrange
        await using var database = await LargeValueDatabase.CreateAsync();
        await SeedAsync(database, rows: 0);

        // Act
        await database.ExecuteAsync("BEGIN");
        await database.ExecuteAsync("INSERT INTO t VALUES(1, @v, 1)", ("v", LargeValueDatabase.Text(large, 1)));
        await database.ExecuteAsync("UPDATE t SET big = @v", ("v", LargeValueDatabase.Text(large, 2)));
        await database.ExecuteAsync("UPDATE t SET other = 2");
        await database.ExecuteAsync("DELETE FROM t");
        await database.ExecuteAsync("COMMIT");
        database.Purge();

        // Assert
        database.Pages("t").ShouldBe(0);
    }

    [Theory(DisplayName = "Cohesion Test [Database] - Large values: Should keep a replaced value until a running statement has read it")]
    [InlineData(IsolationLevel.ReadCommitted)]
    [InlineData(IsolationLevel.Snapshot)]
    public async Task Select_ValueReplacedAndPurgedDuringTheStatement_ShouldReadTheOldValueAsync(IsolationLevel isolation)
    {
        // Arrange: the writer began first, so the reader's own sequence does not hold the purge back.
        await using var database = await LargeValueDatabase.CreateAsync();
        await SeedAsync(database, rows: 3);
        await using var writer = await database.Database.CreateSessionAsync();
        var writing = await writer.BeginTransactionAsync(IsolationLevel.ReadCommitted);
        await writer.ExecuteAsync("UPDATE t SET big = @v", new Dictionary<string, object?> { ["v"] = LargeValueDatabase.Text(large, 100) }, CancellationToken.None);
        await using var reader = await database.Database.CreateSessionAsync();
        var reading = await reader.BeginTransactionAsync(isolation);
        bool replaced = false;
        database.Database.DataStorage.LargeValueReading = _ =>
        {
            if (replaced) { return; }
            replaced = true;
            writing.CommitAsync().AsTask().GetAwaiter().GetResult();
            database.Purge();
        };

        // Act
        var rows = await LargeValueDatabase.RowsAsync(reader, "SELECT id, big FROM t ORDER BY id");
        await reading.CommitAsync();
        database.Purge();

        // Assert
        replaced.ShouldBeTrue();
        Same(rows, [.. Enumerable.Range(1, 3).Select(id => new object?[] { id, LargeValueDatabase.Text(large, id) })]);
        database.Chunks("t").ShouldBe(3 * ChunksOf(large));
        (await database.RowsAsync("SELECT big FROM t")).ShouldAllBe(row => (string)row[0]! == LargeValueDatabase.Text(large, 100));
    }

    [Theory(DisplayName = "Cohesion Test [Database] - Large values: Should report a changed chunk where the value is read")]
    [InlineData("a byte of the value")]
    [InlineData("the checksum")]
    [InlineData("the bytes left")]
    [InlineData("a chunk after the last one")]
    [InlineData("a longer chunk")]
    [InlineData("a shorter chunk")]
    [InlineData("a chunk without its header")]
    public async Task Select_ChangedChunk_ShouldReportTheValueAndLetTheRowBeDeletedAsync(string change)
    {
        // Arrange: a chunk starts with its version stamp (16 bytes), the checksum (4), the bytes left (4) and the next location (8).
        await using var database = await LargeValueDatabase.CreateAsync();
        await SeedAsync(database, rows: 1);
        database.ChangeLastChunk((await PointerOfAsync(database, 1)).Location, chunk =>
        {
            switch (change)
            {
                case "a byte of the value": chunk[^1] ^= 1; return chunk;
                case "the checksum": chunk[16] ^= 1; return chunk;
                case "the bytes left": chunk[20] ^= 1; return chunk;
                case "a chunk after the last one": chunk[24] = 1; return chunk;
                case "a longer chunk": return [.. chunk, 0];
                case "a shorter chunk": return chunk[..^1];
                default: return chunk[..20];
            }
        });

        // Act
        var failure = await Should.ThrowAsync<Exception>(() => database.RowsAsync("SELECT big FROM t"));
        await database.ExecuteAsync("DELETE FROM t");

        // Assert
        failure.GetBaseException().ShouldBeOfType<StorageCorruptionException>().Message.ShouldContain("'big'", Case.Sensitive);
        Same(await database.RowsAsync("SELECT id FROM t"), []);
    }

    [Fact(DisplayName = "Cohesion Test [Database] - Large values: Should not read a value from the pages of another table")]
    public async Task ReadLargeValue_OtherTable_ShouldFindNothingAsync()
    {
        // Arrange
        await using var database = await LargeValueDatabase.CreateAsync();
        await SeedAsync(database, rows: 1);
        await database.ExecuteAsync("CREATE TABLE other(id INT)");
        var pointer = await PointerOfAsync(database, 1);
        var storage = database.Database.DataStorage;

        // Act
        var own = storage.ReadLargeValue(database.Table("t").ObjectId, pointer.Location, pointer.Length, pointer.Checksum);
        var other = storage.ReadLargeValue(database.Table("other").ObjectId, pointer.Location, pointer.Length, pointer.Checksum);

        // Assert
        own.ShouldNotBeNull().Length.ShouldBe(pointer.Length);
        other.ShouldBeNull();
    }

    [Fact(DisplayName = "Cohesion Test [Database] - Large values: Should report a lost chunk where the value is read and nowhere else")]
    public async Task Select_LostChunk_ShouldReportTheValueAndLetTheRowBeDeletedAsync()
    {
        // Arrange
        await using var database = await LargeValueDatabase.CreateAsync();
        await SeedAsync(database, rows: 2);
        database.RemoveChunk((await PointerOfAsync(database, 1)).Location);

        // Act
        var failure = await Should.ThrowAsync<Exception>(() => database.RowsAsync("SELECT big FROM t WHERE id = 1"));
        var count = await database.RowsAsync("SELECT COUNT(*), COUNT(big) FROM t");
        var other = await database.RowsAsync("SELECT big FROM t WHERE id = 2");
        await database.ExecuteAsync("DELETE FROM t WHERE id = 1");
        database.Purge();

        // Assert
        failure.GetBaseException().ShouldBeOfType<StorageCorruptionException>().Message.ShouldContain("'big'", Case.Sensitive);
        Same(count, [[2L, 2L]]);
        Same(other, [[LargeValueDatabase.Text(large, 2)]]);
        Same(await database.RowsAsync("SELECT id FROM t"), [[2]]);
        database.Chunks("t").ShouldBeLessThan(2 * ChunksOf(large));
    }

    [Theory(DisplayName = "Cohesion Test [Database] - Large values: Should build an index without a value only when no snapshot sees its version")]
    [InlineData("CREATE INDEX ix_long ON c(id) WHERE LENGTH(k) > 5", false)]
    [InlineData("CREATE INDEX ix_long ON c(id) WHERE LENGTH(k) > 5", true)]
    [InlineData("CREATE INDEX ix_key ON c(k)", false)]
    [InlineData("CREATE INDEX ix_key ON c(k)", true)]
    public async Task CreateIndex_DeadVersionWithoutItsValue_ShouldSkipOrReportItAsync(string sql, bool visible)
    {
        // Arrange: a replaced version loses its value. The purge does that before it removes the version.
        await using var database = await LargeValueDatabase.CreateAsync();
        await CreateReferencingAsync(database, "");
        await database.ExecuteAsync($"INSERT INTO c VALUES {Child(1, 'a')}");
        ulong location = ChildPointer(database).Location;
        await using var reader = await database.Database.CreateSessionAsync();
        var snapshot = visible ? await reader.BeginTransactionAsync(IsolationLevel.Snapshot) : null;
        await database.ExecuteAsync($"UPDATE c SET k = '{Key('b')}'");
        database.RemoveChunk(location);

        // Act
        var failure = await Record.ExceptionAsync(() => database.ExecuteAsync(sql));
        if (snapshot is not null) { await snapshot.CommitAsync(); }

        // Assert
        if (visible) { failure.ShouldNotBeNull().GetBaseException().ShouldBeOfType<StorageCorruptionException>(); }
        else { failure.ShouldBeNull(); }
        Same(await database.RowsAsync($"SELECT id FROM c WHERE k = '{Key('b')}' AND id = 1 AND LENGTH(k) > 5"), [[1]]);
    }

    [Fact(DisplayName = "Cohesion Test [Database] - Large values: Should read only the shapes near the origin in a nearest search")]
    public async Task Select_NearestOfLargeShapes_ShouldReadTheNearOnesAsync()
    {
        // Arrange: three long lines near (50 50), three far from it, and enough points for the search to pay.
        await using var database = await LargeValueDatabase.CreateAsync();
        await database.ExecuteAsync("CREATE TABLE shapes(id INT PRIMARY KEY, g GEOMETRY(GEOMETRY,0))");
        await database.ExecuteAsync("CREATE INDEX near ON shapes USING SPATIAL(g) WITH (xmin=0,ymin=0,xmax=100,ymax=100)");
        await database.ExecuteAsync("INSERT INTO shapes VALUES " + string.Join(',', Enumerable.Range(0, 1000).Select(i => $"({i + 1},'POINT({i % 20} {i / 20})')")));
        for (int i = 1; i <= 3; i++)
        {
            await database.ExecuteAsync($"INSERT INTO shapes VALUES({2000 + i}, '{Line(50, 50 + i)}'), ({3000 + i}, '{Line(90, 90 + i)}')");
        }
        const string sql = "SELECT id FROM shapes ORDER BY g <-> geometry 'POINT(50 50)' LIMIT 3";

        // Act
        List<object?[]> nearest = [];
        int reads = await database.CountReadsAsync(async () => nearest = await database.RowsAsync(sql));
        var shape = await database.RowsAsync(sql.Replace("id", "LENGTH(ST_AsText(g)) > 9000", StringComparison.Ordinal));
        var plan = await database.RowsAsync("EXPLAIN " + sql);

        // Assert
        plan.ShouldContain(row => Equals(row[2], "SpatialNearestScan"));
        Same(nearest, [[2001], [2002], [2003]]);
        Same(shape, [[true], [true], [true]]);
        reads.ShouldBe(3);

        static string Line(int x, int y)
            => "LINESTRING(" + string.Join(',', Enumerable.Range(0, 1000).Select(i => string.Create(CultureInfo.InvariantCulture, $"{x + i / 1000.0} {y + i % 2 / 10.0}"))) + ")";
    }

    [Fact(DisplayName = "Cohesion Test [Database] - Large values: Should give each reader of a binary value its own array")]
    public async Task Select_BinaryValueTwice_ShouldReturnSeparateArraysAsync()
    {
        // Arrange
        await using var database = await LargeValueDatabase.CreateAsync();
        await database.ExecuteAsync("CREATE TABLE t(id INT PRIMARY KEY, big BYTEA)");
        await database.ExecuteAsync("CREATE TABLE uses(id INT PRIMARY KEY, t_id INT)");
        byte[] value = LargeValueDatabase.Bytes(large);
        await database.ExecuteAsync("INSERT INTO t VALUES(1, @v)", ("v", value));
        await database.ExecuteAsync("INSERT INTO uses VALUES(1, 1), (2, 1)");

        // Act
        var row = (await database.RowsAsync("SELECT big, big, CASE WHEN id = 1 THEN big END FROM t")).ShouldHaveSingleItem();
        ((byte[])row[0]!)[0] ^= 0xFF;
        var joined = await database.RowsAsync("SELECT t.big FROM t LEFT JOIN uses ON uses.t_id = t.id");
        ((byte[])joined[0][0]!)[0] ^= 0xFF;

        // Assert
        ((byte[])row[1]!).ShouldBe(value);
        ((byte[])row[2]!).ShouldBe(value);
        joined.Count.ShouldBe(2);
        ((byte[])joined[1][0]!).ShouldBe(value);
        ((byte[])(await database.RowsAsync("SELECT big FROM t"))[0][0]!).ShouldBe(value);
    }

    private static async Task<SqlLargeValuePointer> PointerOfAsync(LargeValueDatabase database, int id)
    {
        (await database.RowsAsync("SELECT id FROM t ORDER BY id"))[0][0].ShouldBe(id);
        using var records = database.Database.DataStorage.GetUnitIterator(database.Table("t").ObjectId);
        records.MoveNext().ShouldBeTrue();
        return SqlRowCodec.ReadPointers(records.Current.Data.Span).ShouldNotBeNull().ShouldHaveSingleItem();
    }
}
