using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Sql.Tests.TestObjects;

using static Assimalign.Cohesion.Database.Sql.Tests.SqlPartialIndexTests;

namespace Assimalign.Cohesion.Database.Sql.Tests;

/// <summary>
/// Checks the numbers of rows and of different values that a join is planned with, by the rows that the chosen join reads.
/// </summary>
public sealed class SqlJoinCardinalityTests
{
    private const string onCustomer = " JOIN orders o ON o.customer = c.n";

    private const string chain = "customers c JOIN orders o ON o.customer = c.id JOIN lines l ON l.item = o.id";

    private const string writtenChain = "c by key, o by orders_customer, l by lines_item";

    private static readonly Dictionary<string, object?> _parameters = new()
    {
        ["first"] = 5,
        ["last"] = 7,
        ["count"] = 3L,
        ["keys"] = new[] { 5, 6, 7 },
    };

    [Theory(DisplayName = "Cohesion Test [Sql] - A join that starts with a few rows reads only the rows of their keys")]
    [InlineData("SELECT o.id FROM GENERATE_SERIES(5, 7) c(n)" + onCustomer, 12, 12)]
    [InlineData("SELECT o.id FROM GENERATE_SERIES(5, 7) c(n) LEFT" + onCustomer, 12, 12)]
    [InlineData("SELECT o.id FROM GENERATE_SERIES(@first, @last) c(n)" + onCustomer, 12, 12)]
    [InlineData("SELECT o.id FROM GENERATE_SERIES(1, 1000) c(n)" + onCustomer, 4000, 4000)]
    [InlineData("SELECT o.id FROM orders o JOIN GENERATE_SERIES(5, 7) c(n) ON o.customer = c.n", 12, 12)]
    [InlineData("SELECT o.id FROM GENERATE_SERIES(5, 7) c(n), orders o WHERE o.customer = c.n", 12, 12)]
    [InlineData("SELECT o.id FROM UNNEST(@keys) c(n)" + onCustomer, 12, 12)]
    [InlineData("SELECT o.id FROM UNNEST(CAST('{5,6,7}' AS INT[])) c(n)" + onCustomer, 12, 12)]
    [InlineData("SELECT o.id FROM (VALUES (5), (6), (7)) c(n)" + onCustomer, 12, 12)]
    [InlineData("SELECT o.id FROM (SELECT 5 AS n UNION ALL SELECT 6) c" + onCustomer, 8, 8)]
    [InlineData("SELECT o.id FROM (SELECT DISTINCT customer AS n FROM orders WHERE id < 10) c" + onCustomer, 36, 45)]
    [InlineData("SELECT o.id FROM (SELECT id AS n FROM customers WHERE id < 10 LIMIT 3) c" + onCustomer, 12, 21)]
    [InlineData("SELECT o.id FROM (SELECT id AS n FROM customers WHERE id < 10 LIMIT @count) c" + onCustomer, 12, 21)]
    [InlineData("SELECT o.id FROM (SELECT id AS n FROM customers WHERE id < 10 OFFSET 6 ROWS) c" + onCustomer, 12, 21)]
    [InlineData("SELECT o.id FROM (SELECT MAX(id) AS n FROM customers WHERE id < 10) c" + onCustomer, 4, 13)]
    [InlineData("SELECT o.id FROM (SELECT MAX(id) AS n FROM orders WHERE customer < 10 GROUP BY customer) c JOIN orders o ON o.id = c.n", 10, 50)]
    [InlineData("SELECT o.id FROM (SELECT id AS n, ROW_NUMBER() OVER (ORDER BY id) AS place FROM customers WHERE id < 4) c" + onCustomer, 12, 15)]
    [InlineData("SELECT o.id FROM (SELECT x.id AS n FROM customers x JOIN orders y ON y.id = x.id WHERE x.id < 4) c" + onCustomer, 12, 18)]
    // A view reads its whole table.
    [InlineData("SELECT o.id FROM few c" + onCustomer, 36, 5036)]
    [InlineData("WITH c AS (SELECT id AS n FROM customers WHERE id < 10) SELECT o.id FROM c" + onCustomer, 36, 45)]
    [InlineData("WITH RECURSIVE c(n) AS (SELECT 5 UNION ALL SELECT n + 1 FROM c WHERE n < 7) SELECT o.id FROM c" + onCustomer, 12, 12)]
    [InlineData("SELECT o.id FROM orders c JOIN orders o ON o.customer = c.customer WHERE c.id <= 100", 400, 500)]
    [InlineData("SELECT o.id FROM orders c LEFT JOIN orders o ON o.customer = c.customer WHERE c.id <= 100", 400, 500)]
    [InlineData("SELECT o.id FROM orders c, orders o WHERE o.customer = c.customer AND c.id <= 100", 400, 500)]
    public async Task ExecuteAsync_FewOuterRows_ShouldReadTheirKeys(string sql, int count, int reads)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("few-rows", new());
        await using var session = await SeedAsync(engine);
        await Execute(session, "CREATE VIEW few AS SELECT id AS n FROM customers WHERE id < 10");

        // Act
        int found = await CountAsync(session, sql);

        // Assert
        found.ShouldBe(count);
        session.LastStatementMetrics!.RecordsExamined.ShouldBeLessThanOrEqualTo(reads);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - The rows of a join in its written order are known when each step has an index")]
    [InlineData("SELECT x.id AS n FROM GENERATE_SERIES(5, 7) g(n) JOIN orders x ON x.customer = g.n", 12, 24)]
    [InlineData("SELECT x.id AS n FROM orders x JOIN customers y ON y.id = x.customer WHERE x.id = 7", 1, 3)]
    public async Task ExecuteAsync_DerivedJoinWithoutSearch_ShouldReadItsKeys(string derived, int count, int reads)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("written-join", new());
        await using var session = await SeedAsync(engine);

        // Act
        int found = await CountAsync(session, $"SELECT o.id FROM ({derived}) c JOIN orders o ON o.id = c.n");

        // Assert
        found.ShouldBe(count);
        session.LastStatementMetrics!.RecordsExamined.ShouldBeLessThanOrEqualTo(reads);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - A join that leads from one row to a few keeps its written order without a search")]
    [InlineData(chain + " WHERE c.id = 2", 8, "bound: " + writtenChain)]
    [InlineData("customers c, orders o, lines l WHERE o.customer = c.id AND l.item = o.id AND c.id = 2", 8, "bound: " + writtenChain)]
    [InlineData("customers c LEFT JOIN orders o ON o.customer = c.id LEFT JOIN lines l ON l.item = o.id WHERE c.id = 2", 8, "bound: " + writtenChain)]
    [InlineData("customers c LEFT JOIN orders o ON o.customer = c.id LEFT JOIN lines l ON l.item = o.id WHERE c.id = 5002", 1, "bound: " + writtenChain)]
    [InlineData("customers c JOIN orders o ON o.customer = c.id JOIN customers d ON d.id = o.status JOIN lines l ON l.item = o.id WHERE c.id = 2", 8,
        "bound: c by key, o by orders_customer, d by key, l by lines_item")]
    // The customer has more than 16 orders, the orders have a condition of their own, or one of two indexes has to be chosen.
    [InlineData(chain + " WHERE c.id = 5001", 34, writtenChain)]
    [InlineData(chain + " WHERE c.id = 2 AND o.status = 2", 8, "o by orders_customer, c by key, l by lines_item")]
    [InlineData(chain + " AND l.part = o.status WHERE c.id = 2", 4, "c by key, o loop by orders_customer, l by lines_item")]
    public async Task ExecuteAsync_ChainFromOneRow_ShouldSearchOnlyForManyRows(string from, int count, string plan)
    {
        // Arrange: 5,000 customers have four orders each, one has 17 and one has none. Each order has two lines.
        await using var engine = SqlDatabaseEngine.Create("chain", new());
        await using var session = await SeedAsync(engine);
        await Execute(session, "INSERT INTO customers VALUES (5001, 1), (5002, 1)");
        await Execute(session, "INSERT INTO orders SELECT n, 5001, 1 FROM GENERATE_SERIES(20001, 20017) g(n)");
        await Execute(session, "CREATE TABLE lines(id INT PRIMARY KEY, item INT, part INT)");
        await Execute(session, "INSERT INTO lines SELECT n, MOD(n, 20017) + 1, MOD(n + 1, 10) FROM GENERATE_SERIES(1, 40034) g(n)");
        await Execute(session, "CREATE INDEX lines_item ON lines(item)");
        await Execute(session, "CREATE INDEX lines_part ON lines(part)");

        // Act
        string found = await JoinPlan.ReadAsync(session, "SELECT l.id FROM " + from);
        int rows = await CountAsync(session, "SELECT l.id FROM " + from);

        // Assert
        found.ShouldBe(plan);
        rows.ShouldBe(count);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - A column without an index is expected to range over the key that it is compared with")]
    [InlineData("(SELECT id FROM customers WHERE id <= 100) c JOIN details d ON d.customer = c.id JOIN marks m ON m.id = d.id")]
    [InlineData("(SELECT id FROM customers WHERE id <= 100) c, details d, marks m WHERE d.customer = c.id AND m.id = d.id")]
    public async Task ExecuteAsync_ProjectedKey_ShouldCountItsValues(string from)
    {
        // Arrange: 100 of the 5,000 customers have 400 of the 20,000 details.
        await using var engine = SqlDatabaseEngine.Create("projected-key", new());
        await using var session = await SeedAsync(engine);
        await Execute(session, "CREATE TABLE details(id INT PRIMARY KEY, customer INT)");
        await Execute(session, "INSERT INTO details SELECT n, MOD(n, 5000) + 1 FROM GENERATE_SERIES(1, 20000) g(n)");
        await Execute(session, "CREATE TABLE marks(id INT PRIMARY KEY)");
        await Execute(session, "INSERT INTO marks SELECT n * 2 FROM GENERATE_SERIES(1, 3000) g(n)");

        // Act
        int found = await CountAsync(session, "SELECT m.id FROM " + from);

        // Assert: a hash table over the marks would read all 3,000.
        found.ShouldBe(99);
        session.LastStatementMetrics!.RecordsExamined.ShouldBeLessThanOrEqualTo(20_500);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - A join on a frequent value of a referenced key starts at the few rows")]
    public async Task ExecuteAsync_FrequentReference_ShouldStartAtTheFewRows()
    {
        // Arrange: the referenced table has 1,000 keys, and the orders use five of them.
        await using var engine = SqlDatabaseEngine.Create("frequent-reference", new());
        await using var session = await SeedAsync(engine);
        await Execute(session, "CREATE TABLE kinds(id INT PRIMARY KEY, name INT UNIQUE)");
        await Execute(session, "INSERT INTO kinds SELECT n, -n FROM GENERATE_SERIES(0, 999) g(n)");
        await Execute(session, "ALTER TABLE orders ADD CONSTRAINT kind FOREIGN KEY (status) REFERENCES kinds(id)");
        await Execute(session, "CREATE INDEX orders_status ON orders(status)");

        // Act
        int found = await CountAsync(session, "SELECT o.id FROM orders o JOIN kinds k ON k.id = o.status WHERE o.customer < 10 AND k.name = -3");

        // Assert
        found.ShouldBe(8);
        session.LastStatementMetrics!.RecordsExamined.ShouldBeLessThanOrEqualTo(80);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - An index on the more frequent one of two compared columns gives way to a hash table")]
    public async Task ExecuteAsync_SecondEquality_ShouldNotFetchTheFrequentValue()
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("second-equality", new());
        await using var session = await SeedAsync(engine);
        await Execute(session, "CREATE TABLE coded(id INT PRIMARY KEY, status INT, code INT)");
        await Execute(session, "INSERT INTO coded SELECT n, MOD(n, 5), MOD(n, 1000) FROM GENERATE_SERIES(1, 20000) g(n)");
        await Execute(session, "CREATE INDEX coded_status ON coded(status)");

        // Act
        int found = await CountAsync(session, "SELECT b.id FROM coded a JOIN coded b ON b.status = a.status AND b.code = a.code WHERE a.id <= 100");

        // Assert: one probe would fetch the 4,000 rows of a status.
        found.ShouldBe(2000);
        session.LastStatementMetrics!.RecordsExamined.ShouldBeLessThanOrEqualTo(20_100);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Rows without a key do not count for a probe")]
    [InlineData("ASC NULLS FIRST")]
    [InlineData("ASC NULLS LAST")]
    [InlineData("DESC NULLS FIRST")]
    [InlineData("DESC NULLS LAST")]
    public async Task ExecuteAsync_MostKeysNull_ShouldProbeTheOthers(string order)
    {
        // Arrange: 500 keys have four rows each, and 18,000 rows have none.
        await using var engine = SqlDatabaseEngine.Create("null-keys", new());
        await using var session = await SeedAsync(engine);
        await Execute(session, "CREATE TABLE sparse(id INT PRIMARY KEY, k INT)");
        await Execute(session, "INSERT INTO sparse SELECT n, CASE WHEN n <= 2000 THEN MOD(n, 500) + 1 END FROM GENERATE_SERIES(1, 20000) g(n)");
        await Execute(session, $"CREATE INDEX sparse_key ON sparse(k {order})");

        // Act
        int found = await CountAsync(session, "SELECT s.id FROM GENERATE_SERIES(1, 300) g(n) JOIN sparse s ON s.k = g.n");

        // Assert
        found.ShouldBe(1200);
        session.LastStatementMetrics!.RecordsExamined.ShouldBeLessThanOrEqualTo(1200);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - One frequent key does not hide the index from the others")]
    public async Task ExecuteAsync_OneFrequentKey_ShouldProbeTheOthers()
    {
        // Arrange: one key has half of the rows, and 2,500 keys have four each.
        await using var engine = SqlDatabaseEngine.Create("frequent-key", new());
        await using var session = await SeedAsync(engine);
        await Execute(session, "CREATE TABLE skewed(id INT PRIMARY KEY, k INT)");
        await Execute(session, "INSERT INTO skewed SELECT n, CASE WHEN n > 10000 THEN MOD(n, 2500) + 1 ELSE 0 END FROM GENERATE_SERIES(1, 20000) g(n)");
        await Execute(session, "CREATE INDEX skewed_key ON skewed(k)");

        // Act
        int found = await CountAsync(session, "SELECT s.id FROM GENERATE_SERIES(1, 10) g(n) JOIN skewed s ON s.k = g.n");

        // Assert
        found.ShouldBe(40);
        session.LastStatementMetrics!.RecordsExamined.ShouldBeLessThanOrEqualTo(40);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - A partial index tells the rows of its own keys")]
    public async Task ExecuteAsync_PartialIndex_ShouldProbeItsRows()
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("partial-keys", new());
        await using var session = await SeedAsync(engine);
        await Execute(session, "DROP INDEX orders_customer ON orders");
        await Execute(session, "CREATE INDEX orders_open ON orders(customer) WHERE status = 1");

        // Act
        int found = await CountAsync(session, "SELECT o.id FROM GENERATE_SERIES(1, 10) g(n) JOIN orders o ON o.customer = g.n AND o.status = 1");

        // Assert
        found.ShouldBe(8);
        session.LastStatementMetrics!.RecordsExamined.ShouldBeLessThanOrEqualTo(8);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - A join looks at an index again when its table has grown")]
    public async Task ExecuteAsync_GrownTable_ShouldMeasureItsKeysAgain()
    {
        // Arrange: each key has one row at first, and ten keys get 2,000 more each.
        await using var engine = SqlDatabaseEngine.Create("grown-table", new());
        await using var session = await SeedAsync(engine);
        await Execute(session, "CREATE TABLE grown(id INT PRIMARY KEY, k INT)");
        await Execute(session, "INSERT INTO grown SELECT n, n - 1 FROM GENERATE_SERIES(1, 2000) g(n)");
        await Execute(session, "CREATE INDEX grown_key ON grown(k)");
        const string sql = "SELECT s.id FROM (SELECT MOD(n, 10) AS k FROM GENERATE_SERIES(1, 100) g(n)) x JOIN grown s ON s.k = x.k";

        // Act
        int before = await CountAsync(session, sql);
        long readBefore = session.LastStatementMetrics!.RecordsExamined;
        await Execute(session, "INSERT INTO grown SELECT n, MOD(n, 10) FROM GENERATE_SERIES(2001, 22000) g(n)");
        int after = await CountAsync(session, sql);

        // Assert: the index would fetch the rows of each key ten times.
        before.ShouldBe(100);
        readBefore.ShouldBe(100);
        after.ShouldBe(200_100);
        session.LastStatementMetrics!.RecordsExamined.ShouldBe(22_000);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - One look at an index serves 64 joins")]
    public async Task ExecuteAsync_ChangedKeysInOneSize_ShouldMeasureThemLater()
    {
        // Arrange: each key has one row when the first join looks. The rows of one more key are less than an eighth of the table.
        await using var engine = SqlDatabaseEngine.Create("changed-keys", new());
        await using var session = await SeedAsync(engine);
        await Execute(session, "CREATE TABLE changed(id INT PRIMARY KEY, k INT)");
        await Execute(session, "INSERT INTO changed SELECT n, n FROM GENERATE_SERIES(1, 20000) g(n)");
        await Execute(session, "CREATE INDEX changed_key ON changed(k)");
        const string sql = "SELECT s.id FROM GENERATE_SERIES(1, 6000) g(n) JOIN changed s ON s.k = g.n";
        (await CountAsync(session, sql)).ShouldBe(6000);
        await Execute(session, "INSERT INTO changed SELECT n, 0 FROM GENERATE_SERIES(20001, 22300) g(n)");
        var reads = new List<long>();

        // Act
        for (int i = 0; i < 64; i++)
        {
            (await CountAsync(session, sql)).ShouldBe(6000);
            reads.Add(session.LastStatementMetrics!.RecordsExamined);
        }

        // Assert: the new key makes the index look worse than a hash table.
        reads.ShouldBe([.. Enumerable.Repeat(6000L, 63), 22_300L]);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - A comparison in the WHERE clause reduces the rows of a join once")]
    public async Task ExecuteAsync_ManyDerivedRows_ShouldKeepTheHashTable()
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("counted-once", new());
        await using var session = await SeedAsync(engine);
        const string derived = "(SELECT o.id, o.customer FROM GENERATE_SERIES(1, 4999) g(n), orders o WHERE o.customer = g.n) x";

        // Act
        int found = await CountAsync(session, $"SELECT x.id FROM {derived}, customers c WHERE c.id = x.customer");

        // Assert: a probe for each of the 19,996 rows would read as many customers.
        found.ShouldBe(19_996);
        session.LastStatementMetrics!.RecordsExamined.ShouldBeLessThanOrEqualTo(25_000);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Queries of a WITH that name each other twice are counted once")]
    public async Task ExecuteAsync_RepeatedReferences_ShouldPlanInTime()
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var engine = SqlDatabaseEngine.Create("repeated-references", new());
        await using var session = await SeedAsync(engine);
        string queries = string.Concat(Enumerable.Range(1, 40).Select(i => $", c{i} AS (SELECT a.n FROM c{i - 1} a JOIN c{i - 1} b ON b.n = a.n)"));

        // Act
        var result = await session.ExecuteAsync($"EXPLAIN WITH c0 AS (SELECT id AS n FROM customers WHERE id < 10){queries} SELECT n FROM c40",
            cancellationToken: timeout.Token);

        // Assert
        result.Status.ShouldBe(DatabaseResultStatus.Success);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - A function that cannot be counted fails when it runs and not when it is planned")]
    [InlineData("GENERATE_SERIES(1, 3, 0)", "CS02091")]
    [InlineData("GENERATE_SERIES(TIMESTAMP '9999-12-30', TIMESTAMP '9999-12-31', INTERVAL '2 days')", "CS02092")]
    public async Task ExecuteAsync_FailingFunction_ShouldKeepItsError(string function, string code)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("failing-function", new());
        await using var session = await SeedAsync(engine);
        string sql = $"SELECT o.id FROM {function} g(n) JOIN orders o ON o.id = 1";

        // Act
        var plan = await Rows(session, "EXPLAIN " + sql);

        // Assert
        plan.ShouldNotBeEmpty();
        await Refuses(session, sql, code);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - The rows of an array are counted without its elements")]
    [InlineData("UNNEST(@keys)", 3)]
    [InlineData("UNNEST(CAST('{1,NULL,3,4}' AS INT[]))", 4)]
    [InlineData("UNNEST(CAST('{}' AS INT[]))", 0)]
    [InlineData("UNNEST(CAST(NULL AS INT[]))", 0)]
    [InlineData("UNNEST(ARRAY[1, 2], CAST(NULL AS INT[]), ARRAY[1, 2, 3])", 3)]
    public async Task ExecuteAsync_CountOfArray_ShouldEqualItsRows(string function, int count)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("array-rows", new());
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);

        // Act
        int rows = await CountAsync(session, "SELECT * FROM " + function);
        await using var counted = (DatabaseResultSet)await session.ExecuteAsync("SELECT COUNT(*) FROM " + function, _parameters, CancellationToken.None);

        // Assert
        rows.ShouldBe(count);
        await foreach (var row in counted.GetRowsAsync(CancellationToken.None)) { row.GetValue(0).ShouldBe((long)count); }
    }

    private static async Task<int> CountAsync(SqlDatabaseSession session, string sql)
    {
        await using var result = (DatabaseResultSet)await session.ExecuteAsync(sql, _parameters, CancellationToken.None);
        int count = 0;
        await foreach (var _ in result.GetRowsAsync(CancellationToken.None)) { count++; }
        return count;
    }

    private static async Task<SqlDatabaseSession> SeedAsync(SqlDatabaseEngine engine)
    {
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        var session = await database.CreateSessionAsync(CancellationToken.None);
        await Execute(session, "CREATE TABLE customers(id INT PRIMARY KEY, region INT)");
        await Execute(session, "CREATE TABLE orders(id INT PRIMARY KEY, customer INT, status INT)");
        await Execute(session, "INSERT INTO customers SELECT n, MOD(n, 20) FROM GENERATE_SERIES(1, 5000) g(n)");
        await Execute(session, "INSERT INTO orders SELECT n, MOD(n, 5000), MOD(n, 5) FROM GENERATE_SERIES(1, 20000) g(n)");
        await Execute(session, "CREATE INDEX orders_customer ON orders(customer)");
        return session;
    }
}
