using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;
using Xunit.Abstractions;

using static Assimalign.Cohesion.Database.Sql.Tests.SqlPartialIndexTests;

namespace Assimalign.Cohesion.Database.Sql.Tests;

/// <summary>
/// Measures the stored rows examined by each join, including work for rows that it discards.
/// </summary>
public sealed class SqlJoinTreeReadTests : IClassFixture<SqlJoinTreeReadTests.Orders>
{
    private readonly Orders _orders;
    private readonly ITestOutputHelper _output;

    public SqlJoinTreeReadTests(Orders orders, ITestOutputHelper output)
    {
        _orders = orders;
        _output = output;
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Join scans and probes read the rows they need")]
    [InlineData(1, "SELECT COUNT(*) FROM l RIGHT JOIN o ON l.o_id = o.id WHERE o.id = 5", "20", 21)]
    [InlineData(2, "SELECT COUNT(*) FROM l RIGHT JOIN o ON l.o_id = o.id WHERE l.id = 77", "1", 2)]
    [InlineData(3, "SELECT COUNT(*), SUM(l.q) FROM l RIGHT JOIN o ON l.o_id = o.id",
        "400200,5000200000", 421200)]
    [InlineData(4, "SELECT COUNT(*) FROM l RIGHT JOIN o ON l.o_id = o.id WHERE l.id IS NULL",
        "200", 421200)]
    [InlineData(5, "SELECT COUNT(*) FROM l FULL JOIN o ON l.o_id = o.id WHERE o.id = 5", "20", 21)]
    [InlineData(6, "SELECT COUNT(*) FROM l FULL JOIN o ON l.o_id = o.id WHERE l.id = 77", "1", 2)]
    [InlineData(7, "SELECT COUNT(*) FROM l FULL JOIN o ON l.o_id = o.id " +
        "WHERE l.q < 5000 AND o.c = 9", "72", 378)]
    [InlineData(8, "SELECT COUNT(*), COUNT(l.id), COUNT(o.id) FROM l FULL JOIN o ON l.o_id = o.id",
        "401200,401000,400200", 421200)]
    [InlineData(9, "SELECT COUNT(*) FROM l FULL JOIN o ON l.o_id = o.id " +
        "JOIN c ON c.id = o.c WHERE c.id = 8", "380", 400)]
    [InlineData(10, "SELECT COUNT(*), COUNT(p.id) FROM o JOIN (l LEFT JOIN o AS p ON p.id = l.q) " +
        "ON l.o_id = o.id WHERE o.id = 5", "20,20", 41)]
    [InlineData(11, "SELECT COUNT(*), COUNT(p.id) FROM o LEFT JOIN (l JOIN o AS p ON p.id = l.q) " +
        "ON l.o_id = o.id WHERE o.id = 5", "20,20", 41)]
    [InlineData(12, "SELECT COUNT(*), COUNT(p.id) FROM o LEFT JOIN " +
        "(l LEFT JOIN o AS p ON p.id = l.q) ON l.o_id = o.id WHERE o.id = 5", "20,20", 41)]
    [InlineData(13, "SELECT COUNT(*) FROM (o JOIN c ON c.id = o.c) " +
        "LEFT JOIN l ON l.o_id = o.id WHERE c.id = 8", "380", 400)]
    [InlineData(14, "SELECT COUNT(*), COUNT(p.id), COUNT(x.id) FROM o LEFT JOIN " +
        "(l JOIN (o AS p LEFT JOIN c AS x ON x.id = p.c) ON p.id = l.q) " +
        "ON l.o_id = o.id WHERE o.id = 5", "20,20,20", 61)]
    [InlineData(15, "SELECT COUNT(*), COUNT(p.id) FROM o LEFT JOIN (l JOIN o AS p ON p.id = l.q) " +
        "ON l.o_id = o.id", "323400,323200", 441400)]
    [InlineData(17, "SELECT COUNT(*) FROM (SELECT o.id FROM l RIGHT JOIN o " +
        "ON l.o_id = o.id LIMIT 10) AS d(a)", "10", 11)]
    [InlineData(18, "SELECT COUNT(*), SUM(n) FROM (SELECT o.id, COUNT(l.id) FROM l RIGHT JOIN o " +
        "ON l.o_id = o.id GROUP BY o.id) AS d(i, n)", "20200,400000", 421200)]
    [InlineData(19, "SELECT COUNT(*) FROM l RIGHT JOIN n USING (o_id) WHERE o_id = 5", "20", 21)]
    [InlineData(20, "SELECT COUNT(*) FROM l FULL JOIN n USING (o_id) WHERE o_id = 5", "20", 21)]
    [InlineData(21, "SELECT COUNT(*) FROM c JOIN o ON c.id = o.c RIGHT JOIN l " +
        "ON l.o_id = o.id WHERE l.id = 77", "1", 3)]
    public async Task ExecuteAsync_JoinTree_ShouldProbeOrScanOnce(
        int number, string sql, string expected, long reads)
    {
        // Arrange
        await using var session = await _orders.Database.CreateSessionAsync(CancellationToken.None);

        // Act
        var row = (await Rows(session, sql)).Single();
        long examined = session.LastStatementMetrics.ShouldNotBeNull().RecordsExamined;

        // Assert
        _output.WriteLine($"Statement {number} examined {examined} rows");
        (string.Join(',', row), examined).ShouldBe((expected, reads), sql);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - A RIGHT join stops in the first index range")]
    public async Task ExecuteAsync_OrderedLimit_ShouldReadTenLinesOfTheFirstOrder()
    {
        // Arrange
        await using var session = await _orders.Database.CreateSessionAsync(CancellationToken.None);
        const string sql = "SELECT o.id, l.id FROM l RIGHT JOIN o ON l.o_id = o.id " +
            "ORDER BY o.id LIMIT 10";

        // Act
        var rows = await Rows(session, sql);
        long examined = session.LastStatementMetrics.ShouldNotBeNull().RecordsExamined;

        // Assert. Any ten of the twenty lines of order 1 tie for this page.
        _output.WriteLine($"Statement 16 examined {examined} rows");
        rows.Length.ShouldBe(10);
        rows.ShouldAllBe(row => Equals(row[0], 1));
        var ids = rows.Select(row => (int)row[1]!).ToArray();
        ids.Distinct().Count().ShouldBe(10);
        ids.ShouldAllBe(id => id >= 20000 && id <= 400000 && id % 20000 == 0);
        examined.ShouldBe(11);
    }

    /// <summary>
    /// The first 20,000 orders have twenty lines each. Another 200 orders have none,
    /// and 1,000 lines refer to absent orders. All cases share these read-only tables.
    /// </summary>
    public sealed class Orders : IAsyncLifetime
    {
        private readonly string _folder = Directory.CreateTempSubdirectory("join-orders-").FullName;
        private SqlDatabaseEngine? _engine;

        internal SqlDatabase Database { get; private set; } = null!;

        public async Task InitializeAsync()
        {
            _engine = SqlDatabaseEngine.Create("join-orders", new()
            {
                TempDirectory = _folder,
                StatementMemoryBudget = 64L * 1024 * 1024,
            });
            Database = await _engine.CreateDatabaseAsync("db", CancellationToken.None);
            await using var session = await Database.CreateSessionAsync(CancellationToken.None);
            await Execute(session, "CREATE TABLE c (id INT PRIMARY KEY, r INT NOT NULL)");
            await Execute(session, "CREATE TABLE o (id INT PRIMARY KEY, c INT NOT NULL)");
            await Execute(session, "CREATE TABLE l (id INT PRIMARY KEY, o_id INT NOT NULL, " +
                "q INT NOT NULL)");
            await Execute(session, "CREATE TABLE n (o_id INT PRIMARY KEY, w INT NOT NULL)");
            await Execute(session, "INSERT INTO c SELECT n, MOD(n, 10) " +
                "FROM GENERATE_SERIES(1, 1000) AS g(n)");
            await Execute(session, "INSERT INTO o SELECT n, 1 + MOD(n * 7, 1100) " +
                "FROM GENERATE_SERIES(1, 20200) AS g(n)");
            await Execute(session, "INSERT INTO l SELECT n, 1 + MOD(n, 20000), " +
                "1 + MOD(n * 7, 25000) FROM GENERATE_SERIES(1, 400000) AS g(n)");
            await Execute(session, "INSERT INTO l SELECT 400000 + n, 30000 + n, " +
                "1 + MOD(n * 7, 25000) FROM GENERATE_SERIES(1, 1000) AS g(n)");
            await Execute(session, "CREATE INDEX l_o ON l (o_id)");
            await Execute(session, "CREATE INDEX o_c ON o (c)");
            await Execute(session, "INSERT INTO n SELECT id, c FROM o");
        }

        public async Task DisposeAsync()
        {
            try { if (_engine is not null) { await _engine.DisposeAsync(); } }
            finally { Directory.Delete(_folder, recursive: true); }
        }
    }
}
