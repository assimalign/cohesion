using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Sql.Tests.TestObjects;

namespace Assimalign.Cohesion.Database.Sql.Tests;

public sealed class SqlWindowPositionMemoryTests
{
    [Theory(DisplayName = "Cohesion Test [Sql] - Fitting statements keep their answers across the grant sweep")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Execute_BudgetSweep_ShouldPreserveFittingCasesAsync(bool files)
    {
        // Arrange
        string[] statements =
        [
            "SELECT id,ROW_NUMBER() OVER(PARTITION BY p ORDER BY k) FROM t",
            "SELECT LENGTH(pad),SUM(v+2) OVER(ORDER BY id),LAG(v) OVER(ORDER BY k) FROM t",
            "SELECT DISTINCT p,DENSE_RANK() OVER(ORDER BY k) AS n FROM t ORDER BY n,p LIMIT 9",
            "SELECT LENGTH(pad),FIRST_VALUE(pad) OVER(PARTITION BY p ORDER BY id) FROM t LIMIT 5",
        ];
        int ran = 0;
        foreach (int budget in new[] { 98304, 131072, 196608, 262144, 393216, 524288, 1048576, 2097152 })
        {
            await using var query = new SqlPositionWindowCase(files, budget);
            await query.SeedAsync(520);
            foreach (string sql in statements)
            {
                // Act
                var expected = await query.RunAsync(sql, force: true);
                var actual = await query.RunAsync(sql);

                // Assert
                if (expected.Error is null)
                {
                    ran++;
                    actual.ShouldMatch(expected, $"{sql} at {budget}");
                }
                if (actual.Error is null) { query.Metrics.PeakHashMemoryBytes.ShouldBeLessThanOrEqualTo(budget); }
            }
        }
        ran.ShouldBeGreaterThanOrEqualTo(statements.Length);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Live input, records, row numbers and flags share a peak grant")]
    public async Task Execute_ReservedArrays_ShouldCoverAllLiveBuffersAsync()
    {
        // Arrange
        const int count = 256;
        await using var query = new SqlPositionWindowCase(false);
        await query.SeedAsync(count);
        long input = 24 + 8 * count + (24 + 5 * 8) * count + 24 * (count * 2 - count / 11);
        long keys = 24 + 24 * count + 24 + 32;
        long ordering = 24 + 4 * count + 24 + count;

        // Act
        var answer = await query.RunAsync("SELECT ROW_NUMBER() OVER(PARTITION BY p ORDER BY k) FROM t LIMIT 1");

        // Assert
        answer.Error.ShouldBeNull();
        query.Phases.ShouldContain("positions");
        query.Metrics.PeakHashMemoryBytes.ShouldBeGreaterThanOrEqualTo(input + keys + ordering);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - A join can retain many references to one wide value in a small grant")]
    public async Task Execute_SharedJoinText_ShouldPayForOnePayloadAsync()
    {
        // Arrange
        await using var query = new SqlPositionWindowCase(false);
        await query.SeedAsync(270);
        await query.ExecuteAsync("CREATE TABLE words(word TEXT)");
        await query.ExecuteAsync("INSERT INTO words VALUES(RPAD('a',1500,'b'))");

        // Act
        var result = await query.RunAsync("SELECT LENGTH(word),ROW_NUMBER() OVER(ORDER BY id) FROM t CROSS JOIN words");

        // Assert
        result.Error.ShouldBeNull();
        query.Phases.ShouldContain("positions");
        result.Rows.Count.ShouldBe(270);
        result.Rows.All(row => Convert.ToInt32(row[0]) == 1500).ShouldBeTrue();
        query.Metrics.PeakHashMemoryBytes.ShouldBeLessThan(262144);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Recounting shared narrow references preserves a fitting identity grant")]
    public void Retain_RepeatedNarrowText_ShouldTransferToIdentity()
    {
        // Arrange
        var metrics = new SqlStatementMetrics();
        using var memory = new SqlWindowMemory.Positional(metrics, 64000, 0);
        var rows = new System.Collections.Generic.List<object?[]>();
        var shared = new string('x', 100);

        // Act
        for (int i = 0; i < 420; i++)
        {
            object?[] row = [shared];
            memory.RetainInput(rows, row, false, CancellationToken.None);
            rows.Add(row);
        }

        // Assert
        memory.Active.ShouldBeFalse();
        memory.OwnsPayload(shared).ShouldBeTrue();
        rows.Count.ShouldBe(420);
        metrics.PeakHashMemoryBytes.ShouldBeLessThanOrEqualTo(64000);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - A refused key buffer reuses the input on the partition file path")]
    public async Task Execute_RefusedRecords_ShouldReturnRowAnswersAsync()
    {
        // Arrange
        await using var query = new SqlPositionWindowCase(true);
        await query.SeedAsync(1970);
        const string sql = "SELECT ROW_NUMBER() OVER(PARTITION BY p ORDER BY k) FROM t";

        // Act
        var expected = await query.RunAsync(sql, force: true);
        var actual = await query.RunAsync(sql);

        // Assert
        expected.Error.ShouldBeNull();
        actual.ShouldMatch(expected, sql);
        query.Phases.ShouldContain("retry");
        query.Phases.ShouldContain("rows");
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Navigation preserves large values and compound payloads")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Execute_SharedPayloads_ShouldRemainReadableAsync(bool files)
    {
        // Arrange
        await using var query = new SqlPositionWindowCase(files, 1048576);
        await query.SeedAsync(12);
        await query.ExecuteAsync("CREATE TABLE payload(id INT,body TEXT,label CHAR(200),items INT[],doc JSONB)");
        await query.ExecuteAsync("INSERT INTO payload SELECT id,RPAD('a',12000,'a'),LEFT(pad,165)::CHAR(200)," +
            "ARRAY[id,k,v],CAST('[1,2,3]' AS JSONB) FROM t");
        const string sql = "SELECT id,LENGTH(LAG(body) OVER w),COUNT(body) OVER w," +
            "LEAD(label) OVER w,(LAG(items) OVER w)::TEXT,(LAST_VALUE(doc) OVER w)::TEXT " +
            "FROM payload WINDOW w AS (ORDER BY id)";

        // Act
        var expected = await query.RunAsync(sql, force: true);
        var actual = await query.RunAsync(sql);

        // Assert
        expected.Error.ShouldBeNull();
        actual.ShouldMatch(expected, sql);
        query.Phases.ShouldContain("positions");
        Convert.ToInt32(actual.Rows[^1][1]).ShouldBe(12000);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - A derived relation takes the completed scalar list without a second copy")]
    public async Task Execute_DerivedWindow_ShouldAdmitOneListAsync()
    {
        // Arrange
        const int count = 1600;
        await using var query = new SqlPositionWindowCase(true);
        await query.SeedAsync(count);
        const string sql = "SELECT SUM(n) FROM (SELECT ROW_NUMBER() OVER(ORDER BY id) AS n FROM t) w";

        // Act
        var actual = await query.RunAsync(sql);

        // Assert
        actual.Error.ShouldBeNull();
        query.Phases.ShouldContain("positions");
        Convert.ToInt64(actual.Rows.Single()[0]).ShouldBe((long)count * (count + 1) / 2);
        query.Metrics.PeakHashMemoryBytes.ShouldBeLessThan(250000);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - A large derived window list leaves memory for a later operator")]
    [InlineData("SELECT COUNT(*),SUM(a.v),SUM(b.k) FROM " +
        "(SELECT id,v,ROW_NUMBER() OVER(ORDER BY k,id) AS n FROM t) AS a JOIN (SELECT id AS i,k FROM t) AS b ON b.i=a.n")]
    [InlineData("SELECT a.n,COUNT(*) FROM " +
        "(SELECT id,v,ROW_NUMBER() OVER(PARTITION BY p ORDER BY k,id) AS n FROM t) AS a GROUP BY a.n ORDER BY a.n")]
    public async Task Execute_LargeDerivedWindow_ShouldLeaveMemoryAsync(string sql)
    {
        // Arrange
        const int budget = 393216;
        await using var query = new SqlPositionWindowCase(true, budget);
        await query.SeedAsync(2000);
        var expected = await query.RunAsync(sql, force: true);

        // Act
        var actual = await query.RunAsync(sql);

        // Assert
        expected.Error.ShouldBeNull();
        query.Phases.ShouldContain("positions");
        actual.ShouldMatch(expected, sql);
        query.Metrics.PeakHashMemoryBytes.ShouldBeLessThanOrEqualTo(budget);
    }

    // The smallest budget sends the rows of the join to a file. The middle one has room for them
    // but not for the copy that the group keeps, and the largest one has room for both.
    [Theory(DisplayName = "Cohesion Test [Sql] - A group in a recursive statement reads its input from a file when a copy does not fit")]
    [InlineData(589824, true)]
    [InlineData(819200, true)]
    [InlineData(819200, false)]
    [InlineData(1048576, true)]
    public async Task Execute_RecursiveGroupInput_ShouldMoveToFileAsync(int budget, bool positions)
    {
        // Arrange
        const string sql = "WITH RECURSIVE r(n) AS (SELECT 1 UNION ALL SELECT n+1 FROM r WHERE n<900) " +
            "SELECT b.p,BOOL_OR(b.k>5),MAX(a.n),COUNT(*),MAX(b.pad) FROM (SELECT n+0 AS i," +
            "ROW_NUMBER() OVER(PARTITION BY n%50 ORDER BY n) AS n,RANK() OVER(PARTITION BY n%50 ORDER BY n) AS m FROM r) AS a " +
            "JOIN t AS b ON b.id=a.m WHERE a.i<=700 GROUP BY b.p ORDER BY b.p";
        await using var query = new SqlPositionWindowCase(true, budget);
        await query.SeedAsync(2000);

        // Act
        var answer = await query.RunAsync(sql, force: !positions);

        // Assert
        answer.Error.ShouldBeNull();
        query.Phases.Contains("positions").ShouldBe(positions);
        answer.Rows.Select(row => row[0]).ShouldBe([0, 1, 2, 3, 4, 5, 6]);
        answer.Rows.Select(row => row[1]).ShouldAllBe(value => Equals(value, false));
        answer.Rows.Select(row => row[2]).ShouldBe([14L, 8L, 9L, 10L, 11L, 12L, 13L]);
        answer.Rows.Select(row => row[3]).ShouldAllBe(value => Equals(value, 100L));
        query.Metrics.PeakHashMemoryBytes.ShouldBeLessThanOrEqualTo(budget);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Rows with an equal window number share one object")]
    public async Task Execute_RepeatedNumbers_ShouldShareObjectsAsync()
    {
        // Arrange
        await using var query = new SqlPositionWindowCase(false);
        await query.SeedAsync(520);

        // Act
        var answer = await query.RunAsync(
            "SELECT COUNT(*) OVER(PARTITION BY p),RANK() OVER(PARTITION BY p ORDER BY k),LAG(k) OVER(ORDER BY id) FROM t");

        // Assert
        answer.Error.ShouldBeNull();
        query.Phases.ShouldContain("positions");
        for (int column = 0; column < 3; column++)
        {
            var values = answer.Rows.Select(row => row[column]).OfType<object>().ToArray();
            int objects = values.Distinct(ReferenceEqualityComparer.Instance).Count();
            objects.ShouldBe(values.Distinct().Count());
        }
    }
}
