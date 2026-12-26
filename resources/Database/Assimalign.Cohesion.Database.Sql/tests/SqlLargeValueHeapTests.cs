using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Sql.Tests.TestObjects;

namespace Assimalign.Cohesion.Database.Sql.Tests;

/// <summary>
/// The memory that a statement holds while it works through values stored outside their rows. No
/// other test runs at the same time, because the samples show the heap of the whole process.
/// </summary>
[Collection("SQL bounded execution allocation")]
public sealed class SqlLargeValueHeapTests
{
    private const int large = 200_000;
    private const long megabyte = 1024 * 1024;

    [Theory(DisplayName = "Cohesion Test [Database] - Large value memory: Should hold few of a table's values at once")]
    [InlineData("SELECT id, LENGTH(big) FROM t ORDER BY id")]
    [InlineData("SELECT SUM(LENGTH(big)), COUNT(*) FROM t")]
    [InlineData("SELECT other, MAX(LENGTH(big)) FROM t GROUP BY other")]
    [InlineData("SELECT a.id FROM t a JOIN t b ON a.id = b.other WHERE LENGTH(a.big) = LENGTH(b.big)")]
    [InlineData("SELECT s.id FROM (SELECT * FROM t) s WHERE LENGTH(s.big) > 5")]
    [InlineData("UPDATE t SET other = LENGTH(big)")]
    [InlineData("DELETE FROM t WHERE LENGTH(big) > 5")]
    [InlineData("CREATE INDEX ix_long ON t(id) WHERE LENGTH(big) > 5")]
    [InlineData("ALTER TABLE t ADD CONSTRAINT long CHECK (LENGTH(big) > 5)")]
    [InlineData("ALTER TABLE t ALTER COLUMN other TYPE BIGINT")]
    [InlineData("ALTER TABLE t ALTER COLUMN big TYPE VARCHAR(300000)")]
    public async Task ExecuteAsync_ManyLargeValues_ShouldStayWithinASmallBudgetAsync(string sql)
    {
        // Arrange: the values take 8 MB as stored and 16 MB as text, eight times the budget.
        await using var database = await LargeValueDatabase.CreateInFilesAsync(2 * megabyte);
        await database.ExecuteAsync("CREATE TABLE t(id INT PRIMARY KEY, big TEXT, other INT)");
        for (int id = 1; id <= 40; id++) { await database.ExecuteAsync($"INSERT INTO t VALUES({id}, @v, {id})", ("v", LargeValueDatabase.Text(large, id))); }

        // Act
        long held = await PeakAsync(database, every: 13, () => database.ExecuteOrReadAsync(sql));

        // Assert
        held.ShouldBeLessThan(3 * megabyte);
    }

    [Theory(DisplayName = "Cohesion Test [Database] - Large value memory: Should write the values of one row out one at a time")]
    [InlineData("COPY w TO STDOUT")]
    [InlineData("COPY w TO STDOUT (FORMAT CSV, FORCE_QUOTE *)")]
    public async Task CopyToAsync_RowOfLargeValues_ShouldHoldOneAtATimeAsync(string sql)
    {
        // Arrange: the row takes 8 MB as stored and 16 MB as text. No statement could hold it.
        await using var database = await LargeValueDatabase.CreateInFilesAsync(4 * megabyte);
        await database.ExecuteAsync("CREATE TABLE w(id INT PRIMARY KEY, a TEXT, b TEXT, c TEXT, d TEXT, e TEXT, f TEXT, g TEXT, h TEXT)");
        await database.ExecuteAsync("INSERT INTO w(id) VALUES(1)");
        foreach (char column in "abcdefgh") { await database.ExecuteAsync($"UPDATE w SET {column} = @v", ("v", LargeValueDatabase.Text((int)megabyte, column))); }
        long count = 0;

        // Act
        long held = await PeakAsync(database, every: 4, async () => count = await database.Session.CopyToAsync(sql, Stream.Null, CancellationToken.None));

        // Assert
        count.ShouldBe(1);
        held.ShouldBeLessThan(6 * megabyte);
    }

    [Fact(DisplayName = "Cohesion Test [Database] - Large values: Should not keep the room of a large value while it copies the rows after it")]
    public async Task CopyToAsync_SmallerRowAfterALargeOne_ShouldNotKeepItsRoomAsync()
    {
        // Arrange
        await using var database = await LargeValueDatabase.CreateInFilesAsync(64 * megabyte);
        await database.ExecuteAsync("CREATE TABLE t(id INT PRIMARY KEY, big TEXT)");
        await database.ExecuteAsync("INSERT INTO t VALUES(1, @v)", ("v", LargeValueDatabase.Text(4 * (int)megabyte)));
        await database.ExecuteAsync("INSERT INTO t VALUES(2, @v)", ("v", LargeValueDatabase.Text(10_000)));

        // Act: the measurement runs at the read of the second value.
        long held = await PeakAsync(database, every: 2, () => database.Session.CopyToAsync("COPY t TO STDOUT", Stream.Null, CancellationToken.None).AsTask());

        // Assert
        held.ShouldBeLessThan(3 * megabyte);
    }

    // The most memory in use at every so many reads of a value, over what is in use before.
    private static async Task<long> PeakAsync(LargeValueDatabase database, int every, Func<Task> work)
    {
        long before = GC.GetTotalMemory(forceFullCollection: true);
        long peak = long.MinValue;
        int reads = 0;
        database.Database.DataStorage.LargeValueReading = _ =>
        {
            if (++reads % every == 0) { peak = Math.Max(peak, GC.GetTotalMemory(forceFullCollection: true)); }
        };
        await work();
        reads.ShouldBeGreaterThanOrEqualTo(every);
        return peak - before;
    }
}
