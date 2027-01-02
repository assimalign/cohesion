using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;
using Xunit.Abstractions;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Sql.Language;
using Assimalign.Cohesion.Database.Transactions;

using static Assimalign.Cohesion.Database.Sql.Tests.SqlPartialIndexTests;

namespace Assimalign.Cohesion.Database.Sql.Tests;

/// <summary>
/// Groups of tables in parentheses beside an outer join. Keys find their rows, or each group is computed once.
/// </summary>
public sealed class SqlJoinGroupTests : IClassFixture<SqlJoinGroupTests.Shop>
{
    private const string linesOfOrders = "FROM orders o LEFT JOIN (lines l JOIN tiers t ON l.qty BETWEEN t.lo AND t.hi) ON l.order_id = o.id";

    private const string sourceOfWrites = "b LEFT JOIN (c JOIN d ON d.id > c.y AND d.id <= c.y + 1 AND c.z > 50) ON b.y + 1 = d.id WHERE a.id = b.id";

    private readonly Shop _shop;
    private readonly ITestOutputHelper _output;

    public SqlJoinGroupTests(Shop shop, ITestOutputHelper output)
    {
        _shop = shop;
        _output = output;
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - A join with a group compares at most the rows that the written order compares")]
    [InlineData("a LEFT JOIN (b JOIN c ON b.x = c.x) ON a.y = b.y")]
    [InlineData("a LEFT JOIN (b JOIN c ON b.x = c.x) ON a.y = c.y")]
    [InlineData("a LEFT JOIN (b JOIN c ON b.x = c.x JOIN d ON c.z = d.z) ON a.y = d.y")]
    [InlineData("a LEFT JOIN (b JOIN c ON b.x = c.x JOIN d ON c.z = d.z) ON a.y = c.y")]
    [InlineData("a LEFT JOIN (b JOIN c ON b.x = c.x) ON a.y > b.y + 190")]
    [InlineData("a LEFT JOIN (b JOIN c ON b.x = c.x) ON a.y < b.y AND a.z = 5")]
    [InlineData("a LEFT JOIN (b JOIN c ON b.x = c.x) ON a.y = b.y + 1")]
    [InlineData("a LEFT JOIN (b JOIN c ON b.x = c.x) ON UPPER(a.t) = UPPER(b.t)")]
    [InlineData("a LEFT JOIN (b JOIN c ON b.x = c.x + 1) ON a.y = b.y")]
    [InlineData("a LEFT JOIN (b JOIN c ON b.x = c.x) ON a.y = b.y OR a.z = c.z")]
    [InlineData("a LEFT JOIN (b LEFT JOIN c ON b.x = c.x) ON a.y = b.y")]
    [InlineData("a LEFT JOIN (b LEFT JOIN c ON b.x = c.x) ON a.y = COALESCE(c.y, b.y)")]
    [InlineData("a LEFT JOIN (b LEFT JOIN c ON b.x = c.x) ON a.y = b.y AND (c.z IS NULL OR c.z > 5)")]
    [InlineData("a LEFT JOIN (b LEFT JOIN c ON b.x = c.x) ON a.y = b.y OR a.z = c.z")]
    [InlineData("a JOIN (b LEFT JOIN c ON b.x = c.x) ON a.y > b.y + 190")]
    [InlineData("a JOIN (b LEFT JOIN c ON b.x = c.x) ON a.y = COALESCE(c.y, b.y)")]
    [InlineData("a JOIN (b LEFT JOIN c ON b.x = c.x) ON a.y = b.y + 1")]
    [InlineData("a JOIN (b LEFT JOIN c ON b.x = c.x + 1) ON a.y = b.y")]
    [InlineData("a JOIN (b LEFT JOIN c ON b.x = c.x) ON a.y = b.y OR a.z = c.z")]
    [InlineData("a JOIN (b LEFT JOIN c ON b.x = c.x OR b.z = c.z) ON a.y = b.y")]
    [InlineData("a LEFT JOIN (b JOIN c ON b.x BETWEEN c.x AND c.x + 2) ON a.y = b.y")]
    [InlineData("a LEFT JOIN (b JOIN c ON b.x = c.x OR b.z = c.z) ON a.y = b.y")]
    [InlineData("b JOIN c ON b.x = c.x RIGHT JOIN a ON a.y > b.y + 190")]
    [InlineData("b JOIN c ON b.x = c.x RIGHT JOIN a ON a.y = b.y + 1")]
    [InlineData("b JOIN c ON b.x = c.x JOIN d ON c.z = d.z RIGHT JOIN a ON a.y = d.y")]
    [InlineData("a LEFT JOIN (b CROSS JOIN c) ON a.y = b.y AND a.z = c.z")]
    [InlineData("(a LEFT JOIN b ON a.x = b.x) LEFT JOIN (c LEFT JOIN d ON c.x = d.x) ON b.y = d.y")]
    [InlineData("a LEFT JOIN (b LEFT JOIN (c JOIN d ON c.x BETWEEN d.x AND d.x + 2) ON b.y = c.y) ON a.y = b.y")]
    [InlineData("a LEFT JOIN (b LEFT JOIN (d RIGHT JOIN c ON c.x BETWEEN d.x AND d.x + 2) ON b.y = c.y) ON a.y = b.y")]
    [InlineData("a JOIN (b JOIN (d RIGHT JOIN c ON c.x = d.x) ON b.y = c.y) ON a.y = c.y + 1")]
    [InlineData("a LEFT JOIN (b JOIN (c FULL JOIN d ON c.x = d.x) ON b.y = d.y) ON a.y = b.y + 1")]
    [InlineData("a JOIN (b JOIN c ON b.x = c.x) ON a.y + 1 = c.y LEFT JOIN d ON d.id = a.id")]
    [InlineData("a JOIN (b JOIN c ON b.x = c.x + 1) ON a.y = c.y LEFT JOIN d ON d.id = a.id")]
    [InlineData("a JOIN (b LEFT JOIN c ON b.x = c.x) ON a.y + 1 = c.y")]
    [InlineData("a JOIN (b JOIN (c JOIN d ON c.x + 1 = d.x) ON b.y = d.y) ON a.x = d.y LEFT JOIN orders o ON o.id = a.id")]
    [InlineData("b LEFT JOIN c ON b.x = c.x RIGHT JOIN a ON c.y = a.y AND b.z + 1 = a.z WHERE c.id > 0")]
    [InlineData("a LEFT JOIN (b JOIN c ON b.x BETWEEN c.x AND c.x + 2) ON a.y = c.y " +
        "LEFT JOIN (d JOIN a e ON d.x BETWEEN e.x AND e.x + 2) ON b.z = e.z")]
    [InlineData("a LEFT JOIN ((SELECT id, x, y FROM b WHERE z > 20) q JOIN c ON q.x BETWEEN c.x AND c.x + 2) ON a.y = q.y")]
    [InlineData("a LEFT JOIN (b JOIN c ON b.x BETWEEN c.x AND c.x + 2) ON a.y = b.y AND a.z < c.z WHERE b.id IS NULL OR c.z > 50")]
    public async Task ExecuteAsync_Group_ShouldCompareAtMostTheWrittenPairs(string from)
    {
        // Act
        var (written, chosen) = await RunBothAsync("SELECT * FROM " + from);

        // Assert
        _output.WriteLine($"{written.Rows.Length} rows, {written.Pairs} pairs as written, {chosen.Pairs} pairs as chosen");
        chosen.Rows.ShouldBe(written.Rows);
        chosen.Pairs.ShouldBeLessThanOrEqualTo(written.Pairs);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - A group is read by keys for a few rows and computed once for many")]
    [InlineData(linesOfOrders + " WHERE o.id = 5", false)]
    [InlineData(linesOfOrders + " WHERE o.id BETWEEN 5 AND 7", false)]
    [InlineData(linesOfOrders, true)]
    [InlineData("FROM orders o JOIN (product_tags p LEFT JOIN tiers t ON p.tag BETWEEN t.lo AND t.hi) ON p.product = o.product WHERE o.id = 5", false)]
    [InlineData("FROM orders o JOIN (product_tags p LEFT JOIN tiers t ON p.tag BETWEEN t.lo AND t.hi) ON p.product = o.product", true)]
    [InlineData("FROM orders o LEFT JOIN (product_tags p JOIN tags t ON p.tag = t.id AND t.name = 'sale') ON o.product = p.product " +
        "WHERE o.id = 5", false)]
    [InlineData("FROM orders o LEFT JOIN (product_tags p JOIN tags t ON p.tag = t.id AND t.name = 'sale') ON o.product = p.product", true)]
    // The join starts with the tables of the group, so no row from outside of it reads them again.
    [InlineData("FROM a JOIN (few f JOIN c ON f.m < c.x LEFT JOIN d t ON t.y = c.y) ON a.y = c.y", false)]
    // One row of the first table, but the second one has many.
    [InlineData("FROM few f CROSS JOIN a LEFT JOIN (b JOIN c ON b.x = c.x JOIN d t ON c.z = t.z) ON a.y = b.y + t.y WHERE f.id = 5", true)]
    // Keys lead to every table of the first group. In the second one they lead to the last table only.
    [InlineData("FROM a JOIN d g ON a.y + 1 = g.y LEFT JOIN (b JOIN c ON b.x = c.x JOIN d ON c.z = d.z JOIN a h ON h.id = d.id) ON a.y = b.y " +
        "LEFT JOIN (b e JOIN c f ON e.x = f.x JOIN d t ON f.z = t.z) ON a.y = t.y", true)]
    public async Task Explain_Group_ShouldFollowTheNumberOfOuterRows(string from, bool isComputedOnce)
    {
        // Arrange
        await using var session = await _shop.Database.CreateSessionAsync(CancellationToken.None);

        // Act
        var plan = await Rows(session, "EXPLAIN SELECT COUNT(*) " + from);
        var (written, chosen) = await RunBothAsync("SELECT COUNT(*), COUNT(t.id) " + from);

        // Assert
        _output.WriteLine($"{written.Rows.Single()} rows, {written.Pairs} pairs as written, {chosen.Pairs} pairs as chosen");
        foreach (var row in plan) { _output.WriteLine(string.Join(" | ", row)); }
        IsComputedOnce(plan).ShouldBe(isComputedOnce);
        chosen.Rows.ShouldBe(written.Rows);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - A join of a few rows keeps its flat form without a look at the other one")]
    public async Task Explain_JoinOfFewRows_ShouldStayFlat()
    {
        // Arrange
        const string from = "FROM orders o LEFT JOIN (few f JOIN tiers t ON f.m = t.id) ON f.m = o.id WHERE o.id = 1";
        await using var session = await _shop.Database.CreateSessionAsync(CancellationToken.None);

        // Act
        var plan = await Rows(session, "EXPLAIN SELECT COUNT(*) " + from);
        var (written, chosen) = await RunBothAsync("SELECT f.id, t.id " + from);

        // Assert
        IsComputedOnce(plan).ShouldBeFalse();
        chosen.Rows.ShouldBe(["1|1", "4|1", "7|1"]);
        written.Rows.ShouldBe(chosen.Rows);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - A row that leads to all tables of a group by keys needs no second form")]
    public void Plan_RowWithKeys_ShouldHaveOneForm()
    {
        // Arrange
        const string sql = "SELECT * FROM orders o LEFT JOIN (product_tags p JOIN tags t ON p.tag = t.id) ON o.product = p.product WHERE o.id ";

        // Act
        var one = Plan(sql + "= 5");
        var some = Plan(sql + "< 5");

        // Assert
        one.Groups.ShouldBeNull();
        some.Groups.ShouldNotBeNull();
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - A statement with INNER joins only has one form, in which the WHERE limits every table")]
    [InlineData("a JOIN (b JOIN c ON b.x = c.x) ON a.y + 1 = c.y", false)]
    [InlineData("a JOIN (b CROSS JOIN c) ON a.y + 1 = b.y WHERE a.z = c.z AND b.id = c.x", false)]
    [InlineData("a JOIN (b JOIN c ON b.x = c.x) ON a.y + 1 = c.y LEFT JOIN d ON d.id = a.id", true)]
    [InlineData("a JOIN (b JOIN c ON b.x = c.x) ON a.y + 1 = c.y LEFT JOIN d ON d.id = a.id WHERE d.z > 5", true)]
    public void Plan_InnerGroup_ShouldHaveASecondFormBesideAnOuterJoin(string from, bool hasSecondForm)
    {
        // Act
        var plan = Plan("SELECT * FROM " + from);

        // Assert
        (plan.Groups is not null).ShouldBe(hasSecondForm);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - A join that waits for a subquery picks its form when the value is known")]
    [InlineData("SELECT COUNT(*), COUNT(t.id) " + linesOfOrders + " WHERE o.id = ", "(SELECT MIN(id) + 4 FROM orders)", "5")]
    [InlineData("SELECT COUNT(*), COUNT(d.id) FROM a LEFT JOIN (b JOIN c ON b.x = c.x JOIN d ON c.z = d.z) ON a.y = d.y WHERE a.id > ",
        "(SELECT MIN(id) - 1 FROM orders)", "0")]
    [InlineData("SELECT COUNT(*), COUNT(d.id) FROM a LEFT JOIN (b JOIN c ON b.x = c.x JOIN d ON c.z = d.z) ON a.y = d.y WHERE a.id > ",
        "(SELECT MIN(id) + 179 FROM orders)", "180")]
    public async Task ExecuteAsync_DeferredValue_ShouldReadAsTheConstant(string sql, string subquery, string constant)
    {
        // Arrange
        await using var session = await _shop.Database.CreateSessionAsync(CancellationToken.None);

        // Act
        var expected = await Rows(session, sql + constant);
        long pairs = session.LastStatementMetrics.ShouldNotBeNull().JoinCandidatePairs;
        var actual = await Rows(session, sql + subquery);
        long deferred = session.LastStatementMetrics.ShouldNotBeNull().JoinCandidatePairs;

        // Assert
        _output.WriteLine($"{pairs} pairs with the constant, {deferred} with the subquery");
        actual.Single().ShouldBe(expected.Single());
        deferred.ShouldBe(pairs);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - A group that does not fit into the memory of the statement refuses it")]
    [InlineData("(a CROSS JOIN b FULL JOIN c ON b.k = c.k) CROSS JOIN d WHERE c.k IS NULL")]
    [InlineData("(a CROSS JOIN b) CROSS JOIN c FULL JOIN d ON b.k = d.k CROSS JOIN e WHERE c.k IS NULL")]
    public async Task ExecuteAsync_GroupBeyondTheMemory_ShouldRefuseTheStatement(string from)
    {
        // Arrange. The join reads its second input first. Without room for the group it starts again with the group.
        await using var engine = SqlDatabaseEngine.Create("join-groups-memory", new() { StatementMemoryBudget = 8192 });
        await using var session = await (await engine.CreateDatabaseAsync("db")).CreateSessionAsync();
        foreach (string table in new[] { "a(id,k) VALUES (1,NULL),(2,1),(2,1),(3,2)", "b(id,k) VALUES (1,1),(2,1),(3,NULL),(4,3)",
            "c(id,k) VALUES (1,2),(2,1),(3,NULL)", "d(id,k) VALUES (1,3),(2,2),(3,2),(4,NULL)", "e(id,k) VALUES (1,1),(2,NULL),(3,3)" })
        {
            await Execute(session, $"CREATE TABLE {table[0]}(id INT NOT NULL, k INT)");
            await Execute(session, "INSERT INTO " + table);
        }

        // Act & Assert
        await Refuses(session, "SELECT SUM(a.id), SUM(b.id), SUM(c.id), SUM(d.id), COUNT(*) FROM " + from, "CS05067");
        (await Rows(session, "SELECT COUNT(*) FROM a")).ShouldHaveSingleItem().ShouldBe([4L]);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - A group that no row asks for is not computed and cannot fail")]
    [InlineData("d JOIN (a LEFT JOIN b ON a.x <= b.y AND a.z = 100 / (b.z - 7)) ON a.y + d.y > 150")]
    [InlineData("d LEFT JOIN (a LEFT JOIN b ON a.x <= b.y AND a.z = 100 / (b.z - 7)) ON a.y + d.y > 150")]
    [InlineData("d CROSS JOIN (a LEFT JOIN b ON a.x <= b.y AND a.z = 100 / (b.z - 7))")]
    public async Task ExecuteAsync_GroupWithoutOuterRows_ShouldNotFail(string from)
    {
        // Arrange. The planner does not know that no row of d passes the first condition.
        await using var session = await _shop.Database.CreateSessionAsync(CancellationToken.None);
        string none = "SELECT d.id FROM " + from + " WHERE d.z > 1000";
        IsComputedOnce(await Rows(session, "EXPLAIN " + none)).ShouldBeTrue();

        // Act
        var rows = await Rows(session, none);

        // Assert
        rows.ShouldBeEmpty();
        await Refuses(session, "SELECT d.id FROM " + from + " WHERE d.z > 50", "CS02001");
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - A locked read computes a group once and locks the rows of the named tables")]
    [InlineData("a")]
    [InlineData("a_by_key")]
    public async Task ExecuteAsync_LockedTablesAroundGroup_ShouldLockTheirRows(string second)
    {
        // Arrange. The group stands between the locked tables, so the second one has another position in each form.
        string sql = "SELECT d.id, c.id, a.id FROM d LEFT JOIN (b JOIN c ON b.x = c.x) ON d.y > c.y + b.y + 150 " +
            $"JOIN {second} a ON a.id = d.id + 1 WHERE d.id BETWEEN 10 AND 150";
        await using var owner = await _shop.Database.CreateSessionAsync(CancellationToken.None);
        await using var other = await _shop.Database.CreateSessionAsync(CancellationToken.None);
        var expected = await Rows(owner, sql);
        IsComputedOnce(await Rows(owner, "EXPLAIN " + sql + " FOR UPDATE OF d, a")).ShouldBeTrue();
        await Execute(owner, "BEGIN");
        try
        {
            // Act
            var locked = await Rows(owner, sql + " FOR UPDATE OF d, a");

            // Assert
            Sorted(locked).ShouldBe(Sorted(expected));
            foreach (string row in new[] { "d WHERE id = 10", "d WHERE id = 150", $"{second} WHERE id = 11", $"{second} WHERE id = 151" })
            { await Refuses(other, $"SELECT id FROM {row} FOR UPDATE NOWAIT", "CS04077"); }
            foreach (string row in new[] { "d WHERE id = 9", "d WHERE id = 151", $"{second} WHERE id = 10", $"{second} WHERE id = 152", "b", "c" })
            { (await Rows(other, $"SELECT id FROM {row} FOR UPDATE NOWAIT")).ShouldNotBeEmpty(); }
        }
        finally { await Execute(owner, "ROLLBACK"); }
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - A group with a locked table keeps its stored rows")]
    public async Task ExecuteAsync_LockedTableInGroup_ShouldStayInTheFlatJoin()
    {
        // Arrange
        const string sql = "SELECT a.id, b.id, c.id FROM a JOIN (b LEFT JOIN c ON b.x = c.x) ON a.y = COALESCE(c.y, b.y) WHERE b.id > 20";
        await using var owner = await _shop.Database.CreateSessionAsync(CancellationToken.None);
        await using var other = await _shop.Database.CreateSessionAsync(CancellationToken.None);
        var expected = await Rows(owner, sql);
        IsComputedOnce(await Rows(owner, "EXPLAIN " + sql)).ShouldBeTrue();
        IsComputedOnce(await Rows(owner, "EXPLAIN " + sql + " FOR UPDATE OF b")).ShouldBeFalse();
        await Execute(owner, "BEGIN");
        try
        {
            // Act
            var locked = await Rows(owner, sql + " FOR UPDATE OF b");

            // Assert
            Sorted(locked).ShouldBe(Sorted(expected));
            await Refuses(other, $"SELECT id FROM b WHERE id = {expected[0][1]} FOR UPDATE NOWAIT", "CS04077");
            (await Rows(other, "SELECT id FROM b WHERE id <= 20 FOR UPDATE NOWAIT")).Length.ShouldBe(20);
            (await Rows(other, "SELECT id FROM a FOR UPDATE NOWAIT")).Length.ShouldBe(200);
        }
        finally { await Execute(owner, "ROLLBACK"); }
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - A write reads its source with a group that is computed once")]
    [InlineData("UPDATE a SET z = -1 - COALESCE(d.id, 0) FROM " + sourceOfWrites, "SELECT id, -1 - z FROM a",
        "SELECT b.id, CASE WHEN c.z > 50 THEN b.y + 1 ELSE 0 END FROM b JOIN c ON c.y = b.y")]
    [InlineData("DELETE FROM a USING " + sourceOfWrites + " AND (c.id IS NULL OR c.z > 150)", "SELECT b.id FROM b WHERE b.id NOT IN (SELECT id FROM a)",
        "SELECT b.id FROM b JOIN c ON c.y = b.y WHERE c.z NOT BETWEEN 51 AND 150")]
    public async Task ExecuteAsync_WriteFromGroup_ShouldChangeTheJoinedRows(string write, string changed, string joined)
    {
        // Arrange
        await using var session = await _shop.Database.CreateSessionAsync(CancellationToken.None);
        var expected = await Rows(session, joined);
        IsComputedOnce(await Rows(session, "EXPLAIN " + write)).ShouldBeTrue();
        await Execute(session, "BEGIN");
        try
        {
            // Act
            await Execute(session, write);

            // Assert
            expected.Length.ShouldBeGreaterThan(50);
            Sorted(await Rows(session, changed)).ShouldBe(Sorted(expected));
        }
        finally { await Execute(session, "ROLLBACK"); }
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Groups up to the last table that the search covers have the rows of the written join")]
    [InlineData(64, true)]
    [InlineData(67, false)]
    public async Task ExecuteAsync_ManyGroups_ShouldMatchTheWrittenJoin(int tables, bool hasSecondForm)
    {
        // Arrange. Each group matches one row of the first table.
        string from = "pairs t0" + string.Concat(Enumerable.Range(0, tables / 3).Select(i =>
            $" LEFT JOIN (pairs t{3 * i + 1} JOIN pairs t{3 * i + 2} ON t{3 * i + 1}.k < t{3 * i + 2}.k " +
            $"JOIN pairs t{3 * i + 3} ON t{3 * i + 3}.k = t{3 * i + 1}.k) ON t{3 * i + 3}.k = t0.k"));

        // Act
        var plan = Plan("SELECT * FROM " + from);
        var (written, chosen) = await RunBothAsync("SELECT * FROM " + from);

        // Assert
        _output.WriteLine($"{written.Pairs} pairs as written, {chosen.Pairs} pairs as chosen");
        (plan.Groups is not null).ShouldBe(hasSecondForm);
        chosen.Rows.ShouldBe(written.Rows);
        chosen.Rows.Length.ShouldBe(2);
        chosen.Rows.ShouldContain(string.Join('|', Enumerable.Repeat("1|2|1", tables / 3).Prepend("1")));
    }

    // EXPLAIN shows such a group as an input with a plan of its own.
    private SqlJoinPlan Plan(string query) => new SqlPlanner(_shop.Database.Catalog, null)
        .Plan(SqlQueryRequest.FromSql(query).Statement.SqlExpression).ShouldBeAssignableTo<SqlJoinPlan>()!;

    // A group that is computed once has a join of its own.
    private static bool IsComputedOnce(object?[][] plan) => plan.Count(row => row[2] is "HashJoin" or "NestedLoopJoin") > 1;

    private static string[] Sorted(object?[][] rows) => [.. rows.Select(row => string.Join('|', row)).Order(StringComparer.Ordinal)];

    // Runs the join in its written order, then in the form that the executor chooses.
    private async Task<(JoinRun Written, JoinRun Chosen)> RunBothAsync(string sql)
    {
        var database = _shop.Database;
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        var executor = new SqlPlanExecutor(database.DataStorage, database.Catalog, database.IndexManager, database.Definitions);
        var statement = SqlQueryRequest.FromSql(sql).Statement.SqlExpression;
        var transaction = await database.Coordinator.BeginAsync(IsolationLevel.ReadCommitted, CancellationToken.None);
        try
        {
            var written = new SqlPlanner(database.Catalog, null) { KeepWrittenJoinForTest = true }.Plan(statement);
            var chosen = executor.Cost(new SqlPlanner(database.Catalog, null).Plan(statement), Context(), CancellationToken.None);
            return (await ReadAsync(written), await ReadAsync(chosen));
        }
        finally { await database.Coordinator.RollbackAsync(transaction, CancellationToken.None); }

        SqlStatementContext Context() => new SqlStatementContext(transaction, database.Coordinator).WithSession(session);

        async Task<JoinRun> ReadAsync(SqlPlan plan)
        {
            var rows = new List<string>();
            var context = Context();
            await using var result = (DatabaseResultSet)await executor.ExecuteAsync(plan, context, CancellationToken.None);
            await foreach (var row in result.GetRowsAsync(CancellationToken.None))
            { rows.Add(string.Join('|', Enumerable.Range(0, row.FieldCount).Select(row.GetValue))); }
            return new([.. rows.Order(StringComparer.Ordinal)], context.Metrics.JoinCandidatePairs);
        }
    }

    private sealed record JoinRun(string[] Rows, long Pairs);

    /// <summary>
    /// Four small tables without a second index, and a shop with the indexes that its joins need.
    /// </summary>
    public sealed class Shop : IAsyncLifetime
    {
        private SqlDatabaseEngine? _engine;

        internal SqlDatabase Database { get; private set; } = null!;

        public async Task InitializeAsync()
        {
            _engine = SqlDatabaseEngine.Create("join-groups", new());
            Database = await _engine.CreateDatabaseAsync("db", CancellationToken.None);
            await using var session = await Database.CreateSessionAsync(CancellationToken.None);
            foreach (var (table, x, y, z, t) in new[] { ('a', 7, 11, 13, 17), ('b', 19, 23, 29, 31), ('c', 37, 41, 43, 47), ('d', 53, 59, 61, 67) })
            {
                await Execute(session, $"CREATE TABLE {table} (id INT PRIMARY KEY, x INT, y INT, z INT, t VARCHAR(20))");
                await Execute(session, $"INSERT INTO {table} SELECT n, CASE WHEN MOD(n, 10) = {x % 10} THEN NULL ELSE MOD(n * {x}, 100) END, " +
                    $"MOD(n * {y}, 200), MOD(n * {z}, 200), 'k' || CAST(MOD(n * {t}, 200) AS VARCHAR(10)) FROM GENERATE_SERIES(1, 200) s(n)");
            }
            await Execute(session, "CREATE TABLE a_by_key (id INT PRIMARY KEY CLUSTERED, x INT, y INT, z INT, t VARCHAR(20))");
            await Execute(session, "INSERT INTO a_by_key SELECT id, x, y, z, t FROM a");
            await Execute(session, "CREATE TABLE orders (id INT PRIMARY KEY, product INT)");
            await Execute(session, "INSERT INTO orders SELECT n, 1 + MOD(n * 37, 500) FROM GENERATE_SERIES(1, 2000) s(n)");
            await Execute(session, "CREATE TABLE lines (id INT PRIMARY KEY, order_id INT, qty INT)");
            await Execute(session, "INSERT INTO lines SELECT n, 1 + MOD(n * 7, 2500), 1 + MOD(n * 19, 500) FROM GENERATE_SERIES(1, 6000) s(n)");
            await Execute(session, "CREATE INDEX lines_order ON lines (order_id)");
            await Execute(session, "CREATE TABLE tiers (id INT PRIMARY KEY, lo INT, hi INT)");
            await Execute(session, "INSERT INTO tiers SELECT n, n * 10 - 9, n * 10 FROM GENERATE_SERIES(1, 50) s(n)");
            await Execute(session, "CREATE TABLE few (id INT PRIMARY KEY, m INT)");
            await Execute(session, "INSERT INTO few SELECT n, MOD(n, 3) FROM GENERATE_SERIES(1, 8) s(n)");
            await Execute(session, "CREATE TABLE tags (id INT PRIMARY KEY, name VARCHAR(20))");
            await Execute(session, "INSERT INTO tags SELECT n, CASE WHEN n = 7 THEN 'sale' ELSE 'other' END FROM GENERATE_SERIES(1, 200) s(n)");
            await Execute(session, "CREATE TABLE product_tags (id INT PRIMARY KEY, product INT, tag INT)");
            await Execute(session, "INSERT INTO product_tags SELECT n, 1 + MOD(n * 31, 500), 1 + MOD(n * 17, 200) FROM GENERATE_SERIES(1, 2000) s(n)");
            await Execute(session, "CREATE INDEX product_tags_product ON product_tags (product)");
            await Execute(session, "CREATE TABLE pairs (k INT)");
            await Execute(session, "INSERT INTO pairs VALUES (1), (2)");
        }

        public async Task DisposeAsync()
        {
            if (_engine is not null) { await _engine.DisposeAsync(); }
        }
    }
}
