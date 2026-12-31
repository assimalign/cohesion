using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Storage;

namespace Assimalign.Cohesion.Database.Sql.Tests;

public sealed partial class SqlWindowInputTests
{
    private const string recursive = "WITH RECURSIVE r(n) AS (SELECT 1 UNION ALL SELECT n+1 FROM r WHERE n<";
    private const string sizeRank = ",RANK() OVER(ORDER BY COUNT(*))";
    private const string doubled = "CREATE FUNCTION doubled(p INT) RETURNS INT IMMUTABLE RETURN CAST(p*2 AS INT)";

    // The first part of a window that does not fit is another one at each size: its rows, its keys, its results or its output.
    private static readonly int[] _windowSizes = [500, 600, 800, 1000, 1300, 1700, 2500];

    [Theory(DisplayName = "Cohesion Test [Sql] - A join gives its hash table back before a window counts the rows")]
    [InlineData(720, "SELECT RANK() OVER(ORDER BY t.id) FROM t JOIN k ON k.id=t.id WHERE t.id<720")]
    [InlineData(720, "SELECT RANK() OVER(ORDER BY t.id) FROM t LEFT JOIN k ON k.id=t.id WHERE t.id<720")]
    [InlineData(580, "SELECT RANK() OVER(ORDER BY t.id),h.s FROM t JOIN h ON h.id=t.id WHERE t.id<580")]
    public async Task ExecuteAsync_HashJoinInput_ShouldCountRowsAfterJoin(int size, string sql)
    {
        // Arrange
        await using var engine = await CreateAsync(262144, false);
        await using var session = await (await engine.CreateDatabaseAsync("db")).CreateSessionAsync();
        session.Database.Catalog.ForceRowWindowsForTest = true;
        await SeedNumbersAsync(session, 850);

        // Act
        var rows = await ReadAsync(session, sql);

        // Assert
        rows.Select(row => row[0]).ShouldBe(Enumerable.Range(1, size).Select(i => (object?)(long)i));
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - A group gives its collected rows back before it makes the output")]
    [InlineData(420, "SELECT id,ARRAY_AGG(id) FROM t WHERE id<420 GROUP BY id")]
    [InlineData(520, "SELECT id,BOOL_AND(id>=0) FROM t WHERE id<520 GROUP BY id")]
    [InlineData(300, recursive + "420) SELECT CAST((n-1)%300 AS INT),ARRAY_AGG(n) FROM r GROUP BY CAST((n-1)%300 AS INT)")]
    public async Task ExecuteAsync_CollectedGroupInput_ShouldEndBeforeOutput(int size, string sql)
    {
        // Arrange
        await using var engine = await CreateAsync(262144, false);
        await using var session = await (await engine.CreateDatabaseAsync("db")).CreateSessionAsync();
        await SeedNumbersAsync(session, 850);

        // Act
        var rows = await ReadAsync(session, sql);

        // Assert
        rows.Select(row => row[0]).ShouldBe(Enumerable.Range(0, size).Select(i => (object?)i));
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - A stage over a recursive query gives each row back when it is read")]
    [InlineData(recursive + "980) SELECT n%7,ARRAY_AGG(n) FROM r GROUP BY n%7")]
    [InlineData(recursive + "960) SELECT n%7,ARRAY_AGG(n)" + sizeRank + " FROM r GROUP BY n%7")]
    [InlineData(recursive + "3000) SELECT n%7,ARRAY_AGG(n)" + sizeRank + " FROM r GROUP BY n%7")]
    [InlineData(recursive + "1150),x AS (SELECT RANK() OVER(ORDER BY n DESC) AS k FROM r) SELECT k,RANK() OVER(ORDER BY k) FROM x")]
    public async Task ExecuteAsync_RecursiveInput_ShouldLeaveWhenRead(string sql)
    {
        // Arrange
        await using var reference = await CreateAsync(64L << 20, false);
        await using var limited = await CreateAsync(262144, true);
        await using var large = await (await reference.CreateDatabaseAsync("db")).CreateSessionAsync();
        await using var small = await (await limited.CreateDatabaseAsync("db")).CreateSessionAsync();

        // Act and assert
        await ShouldAnswerAlikeAsync(small, large, sql);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Rows that a window or a group collects first can wait in a file")]
    [InlineData(recursive + "3000) SELECT n,RANK() OVER(ORDER BY n%7) FROM r")]
    [InlineData("SELECT id%7,ARRAY_AGG(id),RANK() OVER(ORDER BY id%7) FROM t GROUP BY id%7")]
    [InlineData("SELECT id%7,ARRAY_AGG(id) FROM t GROUP BY id%7")]
    [InlineData("SELECT id%7,JSON_ARRAYAGG(s) FROM h GROUP BY id%7")]
    public async Task ExecuteAsync_CollectedRowsBeyondMemory_ShouldWaitInFile(string sql)
    {
        // Arrange
        await using var reference = await CreateAsync(64L << 20, false);
        await using var memory = await CreateAsync(262144, false);
        await using var files = await CreateAsync(262144, true);
        await using var large = await (await reference.CreateDatabaseAsync("db")).CreateSessionAsync();
        await using var refusing = await (await memory.CreateDatabaseAsync("db")).CreateSessionAsync();
        refusing.Database.Catalog.ForceRowWindowsForTest = true;
        await using var spilling = await (await files.CreateDatabaseAsync("db")).CreateSessionAsync();
        spilling.Database.Catalog.ForceRowWindowsForTest = true;
        foreach (var session in new[] { large, refusing, spilling }) { await SeedNumbersAsync(session, 3000); }

        // Act
        var refusal = await Should.ThrowAsync<DatabaseException>(() => refusing.ExecuteAsync(sql).AsTask());

        // Assert
        refusal.Diagnostics[0].Code.ShouldBeOneOf("CS05067", "CS05079");
        await ShouldAnswerAlikeAsync(spilling, large, sql);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - A window that stays in memory can read its rows from a file")]
    [InlineData("SELECT doubled(id)" + sizeRank + " FROM t WHERE id<540 GROUP BY id")]
    [InlineData("SELECT doubled(id),s" + sizeRank + " FROM h WHERE id<460 GROUP BY id,s")]
    // Restrict the pair so neither input shrinks before the hash. Equal ids give 600 and 500 window rows.
    [InlineData("SELECT doubled(t.id),RANK() OVER(ORDER BY t.id) FROM t JOIN k ON k.id=t.id WHERE t.id+k.id<1200")]
    [InlineData("SELECT doubled(h.id),h.s,RANK() OVER(ORDER BY h.id) FROM h JOIN k ON k.id=h.id WHERE h.id+k.id<1000")]
    public async Task ExecuteAsync_RowsBesideSqlFunction_ShouldWaitInFile(string sql)
    {
        // Arrange
        await using var reference = await CreateAsync(64L << 20, false);
        await using var memory = await CreateAsync(262144, false);
        await using var files = await CreateAsync(262144, true);
        await using var large = await (await reference.CreateDatabaseAsync("db")).CreateSessionAsync();
        large.Database.Catalog.ForceRowWindowsForTest = true;
        await using var refusing = await (await memory.CreateDatabaseAsync("db")).CreateSessionAsync();
        refusing.Database.Catalog.ForceRowWindowsForTest = true;
        await using var spilling = await (await files.CreateDatabaseAsync("db")).CreateSessionAsync();
        spilling.Database.Catalog.ForceRowWindowsForTest = true;
        foreach (var session in new[] { large, refusing, spilling })
        {
            await SeedNumbersAsync(session, 3000);
            await session.ExecuteAsync(doubled);
        }

        // Act
        var refusal = await Should.ThrowAsync<DatabaseException>(() => refusing.ExecuteAsync(sql).AsTask());

        // Assert
        refusal.Diagnostics[0].Code.ShouldBe("CS05067");
        await ShouldAnswerAlikeAsync(spilling, large, sql);
        if (sql.Contains(" JOIN ", StringComparison.Ordinal))
        { SqlHashSpillMetrics.For(spilling.LastStatementMetrics!)!.Runs.ShouldBeGreaterThan(0); }
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - A window that reads its rows back ends as soon as they cannot fit")]
    [InlineData("SELECT doubled(b.id),LENGTH(b.s),RANK() OVER(ORDER BY b.id) FROM b")]
    [InlineData("SELECT doubled(b.id),LENGTH(b.s),RANK() OVER(ORDER BY b.id) FROM b JOIN k ON k.id=b.id%200")]
    public async Task ExecuteAsync_RowsThatCannotComeBack_ShouldEndEarly(string sql)
    {
        // Arrange. A row needs more than 256 bytes, so fewer than 1,024 of the 5,000 rows fit.
        await using var engine = await CreateAsync(262144, true);
        await using var session = await (await engine.CreateDatabaseAsync("db")).CreateSessionAsync();
        session.Database.Catalog.ForceRowWindowsForTest = true;
        await SeedNumbersAsync(session, 200);
        await session.ExecuteAsync("CREATE TABLE b(id INT,s TEXT)");
        for (int first = 0; first < 5000; first += 200)
        {
            await session.ExecuteAsync($"INSERT INTO b SELECT i,RPAD(CAST(i AS VARCHAR(10)),110,'x') " +
                $"FROM generate_series({first},{first + 199}) s(i)");
        }
        await session.ExecuteAsync(doubled);

        // Act
        var refusal = await Should.ThrowAsync<DatabaseException>(() => session.ExecuteAsync(sql).AsTask());
        var refused = session.LastStatementMetrics.ShouldNotBeNull();
        var rows = await ReadAsync(session, sql + " WHERE b.id<200");

        // Assert
        refusal.Diagnostics[0].Code.ShouldBe("CS05079");
        refused.RecordsExamined.ShouldBeLessThan(2000);
        refused.HashMemoryBytes.ShouldBe(0);
        refused.PlainSelectMemoryBytes.ShouldBe(0);
        TempBytes(engine.TempSpace!).ShouldBe(0);
        rows.Select(row => row[2]).ShouldBe(Enumerable.Range(1, 200).Select(i => (object?)(long)i));
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Groups that need the memory of their input send the rest of it to a file")]
    [InlineData(1, "JSON_ARRAYAGG(s)")]
    [InlineData(13, "ARRAY_AGG(s)")]
    [InlineData(30, "BOOL_OR(id>3),ARRAY_AGG(DISTINCT id%5)")]
    [InlineData(120, "JSON_ARRAYAGG(s)")]
    public async Task ExecuteAsync_InputThatFillsMemory_ShouldMoveRestToFile(int groups, string aggregates)
    {
        // Arrange
        await using var reference = await CreateAsync(64L << 20, false);
        await using var limited = await CreateAsync(262144, true);
        await using var large = await (await reference.CreateDatabaseAsync("db")).CreateSessionAsync();
        await using var small = await (await limited.CreateDatabaseAsync("db")).CreateSessionAsync();
        await SeedNumbersAsync(large, 1700);
        await SeedNumbersAsync(small, 1700);

        // Act and assert the sizes at which the input alone takes most of the memory.
        for (int size = 1200; size <= 1700; size += 20)
        {
            string source = $" FROM h WHERE id<{size} GROUP BY id%{groups}";
            await ShouldAnswerAlikeAsync(small, large, $"SELECT id%{groups},{aggregates}" + source);
            await ShouldAnswerAlikeAsync(small, large, $"SELECT id%{groups},{aggregates}" + sizeRank + source);
        }
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - A group's rows in a file do not count as an open result")]
    [InlineData("SELECT id%7,ARRAY_AGG(id) FROM t GROUP BY id%7")]
    [InlineData("SELECT id%13,ARRAY_AGG(s) FROM h WHERE id<1500 GROUP BY id%13")]
    [InlineData("SELECT id%120,JSON_ARRAYAGG(s) FROM h WHERE id<1500 GROUP BY id%120")]
    public async Task ExecuteAsync_CollectedRowsInFile_ShouldTakeNoResultSlot(string sql)
    {
        // Arrange
        await using var reference = await CreateAsync(64L << 20, false);
        await using var limited = await CreateAsync(262144, true);
        await using var large = await (await reference.CreateDatabaseAsync("db")).CreateSessionAsync();
        await using var small = await (await limited.CreateDatabaseAsync("db")).CreateSessionAsync();
        await SeedNumbersAsync(large, 3000);
        await SeedNumbersAsync(small, 3000);
        var open = new List<DatabaseResultSet>();
        for (int i = 0; i < SqlSpillLifetime.MaximumResultsPerSession; i++)
        {
            open.Add((DatabaseResultSet)await small.ExecuteAsync("SELECT id FROM t ORDER BY id DESC"));
            open[i].ShouldBeOfType<SqlSpilledResultSet>();
        }

        // Act and assert
        await ShouldAnswerAlikeAsync(small, large, sql);
        foreach (var result in open) { await result.DisposeAsync(); }
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - A file limit that is too small for a group's rows ends the statement and leaves nothing")]
    public async Task ExecuteAsync_CollectedRowsBeyondFileQuota_ShouldRefuseAndRelease()
    {
        // Arrange
        const string sql = "SELECT id%13,CARDINALITY(ARRAY_AGG(s)) FROM b GROUP BY id%13";
        await using var engine = await CreateAsync(262144, true, 65536);
        await using var session = await (await engine.CreateDatabaseAsync("db")).CreateSessionAsync();
        await session.ExecuteAsync("CREATE TABLE b(id INT,s TEXT)");
        string text = new('x', 100);
        for (int first = 0; first < 800; first += 100)
        {
            await session.ExecuteAsync($"INSERT INTO b SELECT i,'{text}'||CAST(i AS VARCHAR(10)) " +
                $"FROM generate_series({first},{first + 99}) s(i)");
        }

        // Act
        var refusal = await Should.ThrowAsync<DatabaseException>(() => session.ExecuteAsync(sql).AsTask());
        var refused = session.LastStatementMetrics.ShouldNotBeNull();
        var rows = await ReadAsync(session, sql.Replace("FROM b", "FROM b WHERE id<400", StringComparison.Ordinal));

        // Assert
        refusal.Diagnostics[0].Code.ShouldBe("CK05002");
        refused.HashMemoryBytes.ShouldBe(0);
        refused.PlainSelectMemoryBytes.ShouldBe(0);
        TempBytes(engine.TempSpace!).ShouldBe(0);
        rows.Sum(row => (int)row[1]!).ShouldBe(400);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - A window whose expressions cannot run twice finds memory or a file at every size")]
    [InlineData(recursive + "@) SELECT n,RANK() OVER(ORDER BY n%7),(SELECT COUNT(*) FROM k WHERE k.id=r.n) FROM r ORDER BY n DESC LIMIT 20")]
    [InlineData(recursive + "@) SELECT n,RANK() OVER(ORDER BY n%7) FROM r ORDER BY (SELECT MAX(k.id) FROM k WHERE k.id=r.n) DESC LIMIT 20")]
    [InlineData(recursive + "@) SELECT n,SUM((SELECT COUNT(*) FROM k WHERE k.id=r.n)) OVER(ORDER BY n) FROM r")]
    [InlineData(recursive + "@) SELECT n,SUM((SELECT COUNT(*) FROM k WHERE k.id=r.n)) OVER(ORDER BY n) FROM r ORDER BY n DESC LIMIT 50")]
    [InlineData(recursive + "@) SELECT n,RANK() OVER(ORDER BY (SELECT MAX(k.id) FROM k WHERE k.id=r.n)) FROM r")]
    [InlineData("SELECT id,SUM(fresh(id)) OVER(PARTITION BY id%7 ORDER BY id) FROM (SELECT id FROM t WHERE id<@ ORDER BY id DESC) d")]
    public async Task ExecuteAsync_WindowThatCannotStartAgain_ShouldRunAtEverySize(string sql)
    {
        // Arrange
        await using var reference = await CreateAsync(64L << 20, false);
        await using var limited = await CreateAsync(262144, true);
        await using var large = await (await reference.CreateDatabaseAsync("db")).CreateSessionAsync();
        await using var small = await (await limited.CreateDatabaseAsync("db")).CreateSessionAsync();
        foreach (var session in new[] { large, small })
        {
            await SeedNumbersAsync(session, 3000);
            await session.ExecuteAsync("CREATE FUNCTION fresh(p INT) RETURNS INT VOLATILE RETURN CAST(p*2 AS INT)");
        }

        // Act and assert
        foreach (int size in _windowSizes) { await ShouldAnswerAlikeAsync(small, large, AtSize(sql, size)); }
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - A window takes each number of a sequence once, in memory and in a file")]
    [InlineData("SELECT id,SUM(nextval('s')) OVER(ORDER BY id) FROM (SELECT id FROM t WHERE id<@ ORDER BY id DESC) d")]
    [InlineData("WITH d AS (SELECT id FROM t WHERE id<@ ORDER BY id DESC) SELECT id,SUM(nextval('s')) OVER(ORDER BY id) FROM d")]
    [InlineData("SELECT id,SUM(nextval('s')) OVER(PARTITION BY id%7 ORDER BY id) FROM (SELECT id FROM t WHERE id<@ ORDER BY id DESC) d")]
    [InlineData("SELECT id,RANK() OVER(ORDER BY nextval('s')) FROM (SELECT id FROM t WHERE id<@ ORDER BY id DESC) d")]
    [InlineData("SELECT id,RANK() OVER(ORDER BY id%7),nextval('s') FROM (SELECT id FROM t WHERE id<@ ORDER BY id DESC) d")]
    [InlineData("SELECT id,SUM(nextval('s')) OVER() FROM (SELECT id FROM t WHERE id<@ ORDER BY id DESC) d")]
    [InlineData("SELECT id,SUM(nextval('s')) OVER() FROM t WHERE id<@")]
    public async Task ExecuteAsync_WindowWithSequence_ShouldTakeEachNumberOnce(string sql)
    {
        // Arrange
        await using var reference = await CreateAsync(64L << 20, false);
        await using var limited = await CreateAsync(262144, true);
        await using var large = await (await reference.CreateDatabaseAsync("db")).CreateSessionAsync();
        await using var small = await (await limited.CreateDatabaseAsync("db")).CreateSessionAsync();
        foreach (var session in new[] { large, small })
        {
            await SeedNumbersAsync(session, 3000);
            await session.ExecuteAsync("CREATE SEQUENCE s");
        }

        foreach (int size in _windowSizes)
        {
            // Act
            await ShouldAnswerAlikeAsync(small, large, AtSize(sql, size));
            var next = await ReadAsync(small, "SELECT nextval('s')");

            // Assert
            next[0][0].ShouldBe((long)size + 1, sql);
            foreach (var session in new[] { large, small }) { await session.ExecuteAsync("ALTER SEQUENCE s RESTART WITH 1"); }
        }
    }

    private static string AtSize(string sql, int size) => sql.Replace("@", size.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal);

    private static async Task ShouldAnswerAlikeAsync(SqlDatabaseSession small, SqlDatabaseSession large, string sql)
    {
        var expected = await ReadAsync(large, sql);
        var actual = await ReadAsync(small, sql);
        actual.Count.ShouldBe(expected.Count, sql);
        for (int i = 0; i < actual.Count; i++) { actual[i].ShouldBe(expected[i], sql); }
    }

    private static async Task SeedNumbersAsync(SqlDatabaseSession session, int count)
    {
        await session.ExecuteAsync("CREATE TABLE t(id INT)");
        await session.ExecuteAsync("CREATE TABLE k(id INT)");
        await session.ExecuteAsync("CREATE TABLE h(id INT,s TEXT)");
        for (int first = 0; first < count; first += 500)
        {
            string numbers = $"generate_series({first},{Math.Min(first + 500, count) - 1}) s(i)";
            await session.ExecuteAsync("INSERT INTO t SELECT i FROM " + numbers);
            await session.ExecuteAsync("INSERT INTO k SELECT i FROM " + numbers);
            await session.ExecuteAsync("INSERT INTO h SELECT i,'row'||CAST(i AS VARCHAR(10)) FROM " + numbers);
        }
    }

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_bytes")]
    private static extern ref long TempBytes(StorageTempSpace space);
}
