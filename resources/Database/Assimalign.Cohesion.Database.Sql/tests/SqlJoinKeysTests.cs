using System;
using System.Collections.Generic;
using System.Globalization;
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

namespace Assimalign.Cohesion.Database.Sql.Tests;

/// <summary>
/// A condition on a joined row limits what is read from the table that the join starts at, and nothing else.
/// </summary>
public sealed class SqlJoinKeysTests
{
    private const string orders = "orders o LEFT JOIN customers c ON c.id = o.customer";
    private const string lines = "lines l LEFT JOIN orders o ON o.id = l.order_id LEFT JOIN customers c ON c.id = o.customer";
    private const string byCustomer = "IndexSeek customer_name";

    private readonly ITestOutputHelper _output;

    public SqlJoinKeysTests(ITestOutputHelper output)
    {
        _output = output;
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - An independent subquery can supply the first key of a join")]
    [InlineData("c.name = (SELECT name FROM customers WHERE id=7)")]
    [InlineData("c.name IN (SELECT name FROM customers WHERE id=7)")]
    [InlineData("c.name = ANY (SELECT name FROM customers WHERE id=7)")]
    public async Task Join_DeferredRestriction_ShouldStartAtCustomer(string condition)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("deferred-join", new());
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await ShopAsync(database);

        // Act
        var rows = await RowsAsync(session, $"SELECT o.id FROM {orders} WHERE {condition}");

        // Assert
        rows.ShouldBe(["207", "407", "607", "7", "807"]);
        session.LastStatementMetrics!.RecordsExamined.ShouldBe(7);
        session.LastStatementMetrics.JoinAccessPaths.ShouldBe(["join-seek:order_customer"]);
    }

    /// <summary>
    /// The five orders of one customer are read, or their fifteen lines, or the customer of one order, and not the whole table.
    /// </summary>
    /// <param name="from">The joined tables.</param>
    /// <param name="where">A condition that an index of a joined table serves.</param>
    /// <param name="start">Access to the first table.</param>
    /// <param name="examined">Total rows read, including probes.</param>
    /// <returns>A task representing the test.</returns>
    [Theory(DisplayName = "Cohesion Test [SqlEngine] - JOIN: a condition on a joined row reads only the rows that lead to it")]
    [InlineData(orders, "c.name = 'n7'", byCustomer, 6)]
    [InlineData(orders, "c.name = @name", byCustomer, 6)]
    [InlineData(orders, "c.name LIKE 'n7'", byCustomer, 6)]
    [InlineData(orders, "c.name = 'n7' AND o.note IS NOT NULL", byCustomer, 6)]
    [InlineData(orders, "c.name = 'n7' AND o.total + 1 > 5 AND c.city || 'x' = 'c7x'", byCustomer, 6)]
    [InlineData(orders, "c.name BETWEEN 'n7' AND 'n7' AND c.id IS NOT NULL", byCustomer, 6)]
    [InlineData(orders, "c.id = 7", "IndexSeek PrimaryKey_customers_id_0", 6)]
    [InlineData(orders + " AND c.city <> 'none'", "c.name = 'n7'", byCustomer, 6)]
    [InlineData("orders o INNER JOIN customers c ON c.id = o.customer", "c.name = 'n7'", byCustomer, 6)]
    [InlineData("customers c INNER JOIN orders o ON o.customer = c.id", "c.name = 'n7'", byCustomer, 6)]
    [InlineData("customers c INNER JOIN orders o ON o.customer = c.id INNER JOIN lines l ON l.order_id = o.id", "c.name = 'n7'", byCustomer, 21)]
    [InlineData("customers c INNER JOIN orders o ON o.customer = c.id LEFT JOIN lines l ON l.order_id = o.id", "c.name = 'n7'", byCustomer, 21)]
    [InlineData("customers c INNER JOIN profiles p ON p.customer = c.id", "c.name = 'n7'", "IndexSeek customer_name", 2)]
    [InlineData(orders + " LEFT JOIN lines l ON l.order_id = o.id", "c.name = 'n7'", byCustomer, 21)]
    [InlineData(orders + " LEFT JOIN (SELECT order_id, COUNT(*) AS n FROM lines GROUP BY order_id) s ON s.order_id = o.id", "c.name = 'n7'", byCustomer, 3006)]
    [InlineData(lines, "c.name = 'n7'", byCustomer, 21)]
    [InlineData(lines, "c.name = 'n7' AND o.total = 7", byCustomer, 21)]
    [InlineData(lines, "o.id = 7", "IndexSeek PrimaryKey_orders_id_0", 7)]
    [InlineData("lines l INNER JOIN orders o ON o.id = l.order_id INNER JOIN customers c ON c.id = o.customer", "c.name = 'n7'", byCustomer, 21)]
    [InlineData("lines l INNER JOIN orders o ON o.id = l.order_id LEFT JOIN customers c ON c.id = o.customer", "c.name = 'n7'", byCustomer, 21)]
    [InlineData("lines l LEFT JOIN orders o ON o.id = l.order_id INNER JOIN customers c ON c.id = o.customer", "c.name = 'n7'", byCustomer, 21)]
    [InlineData("profiles p LEFT JOIN customers c ON c.id = p.customer", "c.name = 'n7'", "IndexSeek customer_name", 2)]
    [InlineData("orders o INNER JOIN customers c ON c.id = o.customer INNER JOIN lines l ON l.order_id = o.id", "c.name = 'n7' AND l.product = 20", byCustomer, 21)]
    [InlineData("customers c INNER JOIN orders o ON o.customer = c.id INNER JOIN lines l ON l.order_id = o.id", "c.name = 'n7' AND l.product = 20", byCustomer, 21)]
    [InlineData("orders o INNER JOIN lines l ON l.order_id = o.id INNER JOIN customers c ON c.id = o.customer", "c.name = 'n7'", byCustomer, 21)]
    [InlineData("customers c LEFT JOIN orders o ON o.customer = c.id", "o.id = 7", "IndexSeek PrimaryKey_orders_id_0", 2)]
    [InlineData("customers c LEFT JOIN orders o ON o.customer = c.id LEFT JOIN lines l ON l.order_id = o.id", "l.order_id = 7", "IndexSeek PrimaryKey_orders_id_0", 5)]
    [InlineData("orders o LEFT JOIN orders p ON p.customer = o.customer", "p.id = 7", "IndexSeek PrimaryKey_orders_id_0", 6)]
    public async Task Join_ConditionOnAJoinedRow_ShouldReadWhatLeadsToIt(string from, string where, string start, int examined)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("join-keys", new());
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await ShopAsync(database);
        var parameters = new Dictionary<string, object?> { ["name"] = "n7" };
        string sql = $"SELECT * FROM {from} WHERE {where}";
        string written = $"SELECT * FROM {from} WHERE COALESCE(({where}), FALSE)";
        var expected = await RowsAsync(session, written, parameters);

        // Act
        var rows = await RowsAsync(session, sql, parameters);

        // Assert
        rows.ShouldBe(expected);
        rows.ShouldNotBeEmpty();
        session.LastStatementMetrics.ShouldNotBeNull().RecordsExamined.ShouldBe(examined);
        (await StartAsync(session, sql, parameters)).ShouldBe(start);
    }

    /// <summary>
    /// A row without a customer stays where the condition does not reject it, or where that is not proven.
    /// </summary>
    /// <param name="where">A condition on the customer.</param>
    /// <param name="count">The number of orders it keeps.</param>
    /// <returns>A task representing the test.</returns>
    [Theory(DisplayName = "Cohesion Test [SqlEngine] - JOIN: a condition that can keep the missing row reads the whole first table")]
    [InlineData("c.name IS NULL", 50)]
    [InlineData("c.name = 'n7' OR c.id IS NULL", 55)]
    [InlineData("COALESCE(c.name, 'n7') = 'n7'", 55)]
    [InlineData("c.name IS NOT DISTINCT FROM NULL", 50)]
    [InlineData("c.name IS DISTINCT FROM 'n7'", 995)]
    [InlineData("(c.name = 'n7') IS NOT TRUE", 995)]
    [InlineData("o.note = 'x' OR c.name = 'n7'", 5)]
    [InlineData("NOT (c.name <> 'n7')", 5)]
    [InlineData("c.name = NULL", 0)]
    public async Task Join_ConditionThatIsNoProof_ShouldReadTheFirstTable(string where, int count)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("join-keys-missing", new());
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await ShopAsync(database);
        string sql = $"SELECT o.id FROM {orders} WHERE {where}";

        // Act
        var rows = await RowsAsync(session, sql);

        // Assert
        rows.Count.ShouldBe(count);
        if (where == "c.name = NULL")
        {
            session.LastStatementMetrics!.RecordsExamined.ShouldBe(0);
            (await StartAsync(session, sql)).ShouldBe("EmptyResult ~");
        }
        else { (await StartAsync(session, sql)).ShouldBe(where.StartsWith("NOT ", StringComparison.Ordinal) ? byCustomer : "TableScan ~"); }
    }

    /// <summary>
    /// The driver can scan or seek even when another input has no usable index.
    /// </summary>
    /// <param name="start">Access to the first table.</param>
    /// <param name="setup">Statements before the query.</param>
    /// <param name="from">The joined tables.</param>
    /// <param name="where">The condition.</param>
    /// <returns>A task representing the test.</returns>
    [Theory(DisplayName = "Cohesion Test [SqlEngine] - JOIN: missing or broad indexes still allow a restricted driver")]
    [InlineData("DROP INDEX order_customer ON orders", orders, "c.name = 'n7'", byCustomer)]
    [InlineData("DROP INDEX order_customer ON orders", orders, "c.id = 7", "IndexSeek PrimaryKey_customers_id_0")]
    [InlineData("DROP INDEX order_customer ON orders", lines, "c.name = 'n7'", byCustomer)]
    [InlineData("DROP INDEX customer_name ON customers", orders, "c.name = 'n7'", "TableScan ~")]
    [InlineData("DELETE FROM orders WHERE id > 16", orders, "c.name = 'n7'", byCustomer)]
    [InlineData("SELECT 1", orders, "c.id > 0", "TableScan ~")]
    [InlineData("SELECT 1", "orders o LEFT JOIN (SELECT id, name FROM customers) c ON c.id = o.customer", "c.name = 'n7'", "TableScan ~")]
    [InlineData("SELECT 1", "orders o LEFT JOIN customers c ON c.id = o.customer + 0", "c.name = 'n7'", "TableScan ~")]
    [InlineData("SELECT 1", "orders o LEFT JOIN customers c ON c.id = o.customer OR c.id = 1", "c.name = 'n7'", byCustomer)]
    [InlineData("SELECT 1", orders + " AND c.name = 'n7'", "o.note IS NOT NULL", "TableScan ~")]
    [InlineData("DROP INDEX order_customer ON orders; CREATE INDEX some_orders ON orders(customer) WHERE total > 5", orders, "c.name = 'n7' AND o.total + 0 > 5", byCustomer)]
    [InlineData("DROP INDEX customer_name ON customers; CREATE INDEX some_customers ON customers(name) WHERE city = 'c7'", orders, "c.name = 'n7' AND c.city || '' = 'c7'", "TableScan ~")]
    public async Task Join_LimitedIndexes_ShouldChooseTheDriver(string setup, string from, string where, string start)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("join-keys-none", new());
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await ShopAsync(database);
        foreach (string statement in setup.Split(';')) { await RowsAsync(session, statement); }

        // Act
        var rows = await RowsAsync(session, $"SELECT * FROM {from} WHERE {where}");

        // Assert
        rows.ShouldBe(await RowsAsync(session, $"SELECT * FROM {from} WHERE COALESCE(({where}), FALSE)"));
        rows.ShouldNotBeEmpty();
        (await StartAsync(session, $"SELECT * FROM {from} WHERE {where}")).ShouldBe(start);
    }

    /// <summary>
    /// The cost of the whole join decides which restriction supplies the first rows.
    /// </summary>
    /// <param name="where">A condition on the customer and on the product.</param>
    /// <param name="start">The first part of the plan.</param>
    /// <returns>A task representing the test.</returns>
    [Theory(DisplayName = "Cohesion Test [SqlEngine] - JOIN: of several conditions on referenced rows the cheapest one leads")]
    [InlineData("c.name = 'n7' AND p.name = 'p3'", byCustomer)]
    [InlineData("c.city = 'c7' AND p.name = 'p3'", "IndexSeek product_name")]
    [InlineData("c.id > 0 AND p.name = 'p3'", "IndexSeek product_name")]
    [InlineData("c.name = 'n7' AND p.id > 0", byCustomer)]
    [InlineData("c.name = 'nobody' AND p.name = 'p3'", byCustomer)]
    [InlineData("c.city = 'c7' AND o.id BETWEEN 101 AND 130", "IndexSeek customer_city")]
    [InlineData("c.id > 0 AND o.id BETWEEN 101 AND 130", "IndexSeek PrimaryKey_orders_id_0")]
    public async Task Join_SeveralConditions_ShouldChooseTheCheapestStart(string where, string start)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("join-keys-several", new());
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await ShopAsync(database);
        string from = $"{lines} LEFT JOIN products p ON p.id = l.product";

        // Act
        var rows = await RowsAsync(session, $"SELECT * FROM {from} WHERE {where}");

        // Assert
        rows.ShouldBe(await RowsAsync(session, $"SELECT * FROM {from} WHERE COALESCE(({where}), FALSE)"));
        (await StartAsync(session, $"SELECT * FROM {from} WHERE {where}")).ShouldBe(start);
    }

    /// <summary>
    /// The first table keeps its own index where that finds few rows, and an INNER JOIN the start that costing has chosen.
    /// </summary>
    /// <param name="from">The joined tables.</param>
    /// <param name="where">The condition.</param>
    /// <param name="start">The first part of the plan.</param>
    /// <returns>A task representing the test.</returns>
    [Theory(DisplayName = "Cohesion Test [SqlEngine] - JOIN: the first table can still give the cheapest start")]
    [InlineData(orders, "o.id = 7 AND c.name = 'n7'", "IndexSeek PrimaryKey_orders_id_0")]
    [InlineData(orders, "o.total = 7 AND c.city = 'c7'", "IndexSeek customer_city")]
    [InlineData(orders, "o.note = 'note 7' AND c.city = 'c7'", "IndexSeek order_note")]
    [InlineData("customers c INNER JOIN orders o ON o.customer = c.id", "o.note = 'note 7' AND c.city = 'c7'", "IndexSeek order_note")]
    [InlineData("customers c INNER JOIN orders o ON o.customer = c.id", "c.id = 7", "IndexSeek PrimaryKey_customers_id_0")]
    [InlineData("customers c LEFT JOIN orders o ON o.customer = c.id", "c.name = 'n7' AND o.total = 7", "IndexSeek customer_name")]
    [InlineData("lines l INNER JOIN orders o ON o.id = l.order_id INNER JOIN customers c ON c.id = o.customer", "o.note = 'note 7' AND c.city = 'c7'", "IndexSeek order_note")]
    [InlineData("orders o INNER JOIN customers c ON c.id = o.customer", "c.id = 7", "IndexSeek PrimaryKey_customers_id_0")]
    [InlineData("profiles p INNER JOIN orders o ON o.customer = p.customer", "p.about = 'about 7'", "IndexSeek profile_about")]
    [InlineData(orders, "o.id BETWEEN 1 AND 12 AND c.name = 'n7'", byCustomer)]
    [InlineData(orders, "o.id BETWEEN 1 AND 30 AND c.name = 'n7'", byCustomer)]
    [InlineData("orders o INNER JOIN orders p ON p.customer = o.customer", "p.note = 'note 7'", "IndexSeek order_note")]
    [InlineData("orders o INNER JOIN orders p ON p.customer = o.customer INNER JOIN customers c ON c.id = o.customer", "p.note = 'note 7' AND c.city = 'c7'", "IndexSeek order_note")]
    [InlineData("orders o INNER JOIN cities t ON t.name = o.note INNER JOIN customers c ON c.id = o.customer", "c.city = 'c7'", "IndexSeek customer_city")]
    public async Task Join_BetterStart_ShouldStay(string from, string where, string start)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("join-keys-own", new());
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await ShopAsync(database);
        await RowsAsync(session, "CREATE INDEX order_note ON orders(note)");
        await RowsAsync(session, "CREATE UNIQUE INDEX profile_about ON profiles(about)");
        await RowsAsync(session, "CREATE TABLE cities(name TEXT)");
        await RowsAsync(session, "INSERT INTO cities SELECT 'note ' || CAST(g.v AS VARCHAR(10)) FROM GENERATE_SERIES(1, 50) AS g(v)");

        // Act
        var rows = await RowsAsync(session, $"SELECT * FROM {from} WHERE {where}");

        // Assert
        rows.ShouldBe(await RowsAsync(session, $"SELECT * FROM {from} WHERE COALESCE(({where}), FALSE)"));
        rows.ShouldNotBeEmpty();
        (await StartAsync(session, $"SELECT * FROM {from} WHERE {where}")).ShouldBe(start);
    }

    /// <summary>
    /// The number of rows at the start is known. So costing chooses by it between an index and a hash for the next table, whose
    /// size it does not know as well.
    /// </summary>
    /// <param name="lines">The number of lines of the 3500 orders.</param>
    /// <param name="method">How they are joined with the 700 orders of one customer.</param>
    /// <returns>A task representing the test.</returns>
    [Theory(DisplayName = "Cohesion Test [SqlEngine] - JOIN: the number of rows at the start decides how the next table is joined")]
    [InlineData(1000, "LeftOuter; IndexNestedLoop")]
    [InlineData(7000, "LeftOuter; IndexNestedLoop")]
    public async Task Join_ManyKeys_ShouldChooseTheMethodOfTheNextTable(int lines, string method)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("join-keys-many", new());
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await RowsAsync(session, "CREATE TABLE customers(id INT PRIMARY KEY, name TEXT)");
        await RowsAsync(session, "CREATE TABLE orders(id INT PRIMARY KEY, customer INT)");
        await RowsAsync(session, "CREATE TABLE lines(id INT PRIMARY KEY, order_id INT)");
        await RowsAsync(session, "INSERT INTO customers SELECT g.v, 'n' || CAST(g.v AS VARCHAR(10)) FROM GENERATE_SERIES(1, 5) AS g(v)");
        await RowsAsync(session, "INSERT INTO orders SELECT g.v, g.v % 5 + 1 FROM GENERATE_SERIES(1, 3500) AS g(v)");
        await RowsAsync(session, $"INSERT INTO lines SELECT g.v, g.v % 3500 + 1 FROM GENERATE_SERIES(1, {lines}) AS g(v)");
        await RowsAsync(session, "CREATE INDEX customer_name ON customers(name)");
        await RowsAsync(session, "CREATE INDEX order_customer ON orders(customer)");
        await RowsAsync(session, "CREATE INDEX line_order ON lines(order_id)");
        const string sql = "SELECT o.id FROM orders o LEFT JOIN lines l ON l.order_id = o.id LEFT JOIN customers c ON c.id = o.customer WHERE c.name = 'n3'";

        // Act
        var plan = await ReadAsync((DatabaseResultSet)await session.ExecuteAsync("EXPLAIN " + sql, cancellationToken: CancellationToken.None), sort: false);
        var rows = await RowsAsync(session, sql);

        // Assert
        plan[1].ShouldStartWith("1|0|IndexSeek|dbo.customers|customer_name|name = 'n3';");
        plan.Last(row => row.Contains("JoinStep", StringComparison.Ordinal)).ShouldContain($"|{method};");
        session.LastStatementMetrics!.RecordsExamined.ShouldBe(lines == 1000 ? 901 : 2101);
        rows.Count.ShouldBe(Math.Max(700, lines / 5));
    }

    /// <summary>
    /// The first pair of an INNER JOIN can use an index of either table, and the names of the indexes must not decide.
    /// </summary>
    /// <param name="table">A name of the first table before and after the name of the second one.</param>
    /// <returns>A task representing the test.</returns>
    [Theory(DisplayName = "Cohesion Test [SqlEngine] - JOIN: the cost of indexed probes is independent of index names")]
    [InlineData("a_lines")]
    [InlineData("z_lines")]
    public async Task Join_InnerWithTwoUniqueIndexes_ShouldReadWhatLeadsToTheRow(string table)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("join-keys-names", new());
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await ShopAsync(database);
        await RowsAsync(session, $"CREATE TABLE {table}(order_id INT, line INT, product INT, PRIMARY KEY(order_id, line))");
        await RowsAsync(session, $"INSERT INTO {table} SELECT order_id, line, product FROM lines");
        // The lines of 25 orders: as many as the count of an INNER JOIN that starts at them would not find small.
        string from = $"{table} l INNER JOIN orders o ON o.id = l.order_id INNER JOIN customers c ON c.id = o.customer WHERE c.city";

        // Act
        var rows = await RowsAsync(session, $"SELECT * FROM {from} = 'c7'");

        // Assert
        rows.ShouldBe(await RowsAsync(session, $"SELECT * FROM {from} || '' = 'c7'"));
        rows.Count.ShouldBe(75);
    }

    /// <summary>
    /// A key of several columns leads back through an index of all of them, or of one.
    /// </summary>
    /// <param name="index">The columns of the index on the reference.</param>
    /// <returns>A task representing the test.</returns>
    [Theory(DisplayName = "Cohesion Test [SqlEngine] - JOIN: a reference of several columns leads back by an index of all or of some")]
    [InlineData("tenant, account")]
    [InlineData("account, tenant")]
    [InlineData("account")]
    [InlineData("account, amount")]
    public async Task Join_ReferenceOfSeveralColumns_ShouldReadWhatLeadsToTheRow(string index)
    {
        // Arrange: each account number exists for four tenants.
        await using var engine = SqlDatabaseEngine.Create("join-keys-composite", new());
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await RowsAsync(session, "CREATE TABLE accounts(tenant INT, id INT, name TEXT, PRIMARY KEY(tenant, id))");
        await RowsAsync(session, "CREATE TABLE payments(id INT PRIMARY KEY, tenant INT, account INT, amount INT)");
        await RowsAsync(session, "INSERT INTO accounts SELECT g.v % 4, g.v / 4, 'a' || CAST(g.v AS VARCHAR(10)) FROM GENERATE_SERIES(0, 199) AS g(v)");
        await RowsAsync(session, "INSERT INTO payments SELECT g.v, g.v % 4, g.v / 4 % 50, g.v % 9 FROM GENERATE_SERIES(0, 1999) AS g(v)");
        await RowsAsync(session, "CREATE INDEX account_name ON accounts(name)");
        await RowsAsync(session, $"CREATE INDEX payment_account ON payments({index})");
        const string from = "payments p LEFT JOIN accounts a ON a.tenant = p.tenant AND a.id = p.account WHERE a.name";

        // Act
        var rows = await RowsAsync(session, $"SELECT * FROM {from} = 'a30'");

        // Assert
        rows.ShouldBe(await RowsAsync(session, $"SELECT * FROM {from} || '' = 'a30'"));
        rows.Count.ShouldBe(10);
        (await StartAsync(session, $"SELECT * FROM {from} = 'a30'")).ShouldBe("IndexSeek account_name");
    }

    /// <summary>
    /// A self join can probe an index for each reference to the same table.
    /// </summary>
    /// <returns>A task representing the test.</returns>
    [Fact(DisplayName = "Cohesion Test [SqlEngine] - JOIN: a condition leads over a table that refers to itself")]
    public async Task Join_TableThatRefersToItself_ShouldReadWhatLeadsToTheRow()
    {
        // Arrange: the ten people below 20 have the bosses 20 to 29, and these have the boss 2.
        await using var engine = SqlDatabaseEngine.Create("join-keys-self", new());
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await RowsAsync(session, "CREATE TABLE people(id INT PRIMARY KEY, name TEXT, boss INT)");
        await RowsAsync(session, "INSERT INTO people SELECT g.v, 'n' || CAST(g.v AS VARCHAR(10)), g.v / 10 FROM GENERATE_SERIES(1, 1000) AS g(v)");
        await RowsAsync(session, "CREATE INDEX person_name ON people(name)");
        await RowsAsync(session, "CREATE INDEX person_boss ON people(boss)");
        const string sql = "SELECT p.id FROM people p LEFT JOIN people b ON b.id = p.boss LEFT JOIN people t ON t.id = b.boss WHERE t.name = 'n2'";

        // Act
        var rows = await RowsAsync(session, sql);

        // Assert
        rows.ShouldBe(Enumerable.Range(200, 100).Select(id => id.ToString(CultureInfo.InvariantCulture)));
        (await StartAsync(session, sql)).ShouldBe("IndexSeek person_name");
    }

    /// <summary>
    /// A nullable reference can be probed even with very long keys.
    /// </summary>
    /// <param name="length">The length of each key.</param>
    /// <param name="start">The first part of the plan.</param>
    /// <returns>A task representing the test.</returns>
    [Theory(DisplayName = "Cohesion Test [SqlEngine] - JOIN: long keys probe the non-null part of a reference")]
    [InlineData(20, "TableScan ~")]
    [InlineData(900, "TableScan ~")]
    public async Task Join_LongKeys_ShouldTakeLimitedMemory(int length, string start)
    {
        // Arrange: the city has 700 authors, and each of them has one of the 14000 papers.
        await using var engine = SqlDatabaseEngine.Create("join-keys-long", new());
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await RowsAsync(session, "CREATE TABLE authors(id TEXT PRIMARY KEY, city TEXT)");
        await RowsAsync(session, "CREATE TABLE papers(id INT PRIMARY KEY, author TEXT)");
        await RowsAsync(session, $"INSERT INTO authors SELECT LPAD(CAST(g.v AS TEXT), {length}, 'a'), 'here' FROM GENERATE_SERIES(1, 700) AS g(v)");
        await RowsAsync(session, $"INSERT INTO papers SELECT g.v, CASE WHEN g.v <= 700 THEN LPAD(CAST(g.v AS TEXT), {length}, 'a') END FROM GENERATE_SERIES(1, 14000) AS g(v)");
        await RowsAsync(session, "CREATE INDEX author_city ON authors(city)");
        await RowsAsync(session, "CREATE INDEX paper_author ON papers(author)");
        const string sql = "SELECT p.id FROM papers p LEFT JOIN authors a ON a.id = p.author WHERE a.city = 'here'";

        // Act
        var rows = await RowsAsync(session, sql);

        // Assert
        session.LastStatementMetrics!.RecordsExamined.ShouldBe(1400);
        rows.Count.ShouldBe(700);
        (await StartAsync(session, sql)).ShouldBe(start);
    }

    /// <summary>
    /// A statement that writes finds its rows by a query with such a join.
    /// </summary>
    /// <param name="sql">The statement.</param>
    /// <param name="check">A query for what it wrote.</param>
    /// <param name="expected">The result of that query.</param>
    /// <returns>A task representing the test.</returns>
    [Theory(DisplayName = "Cohesion Test [SqlEngine] - JOIN: a writing statement can start at the restricted table")]
    [InlineData($"UPDATE orders SET note = 'found' WHERE id IN (SELECT o.id FROM {orders} WHERE c.name = 'n7')", "SELECT COUNT(*) FROM orders WHERE note = 'found'", "5")]
    [InlineData($"UPDATE orders SET customer = 8 WHERE id IN (SELECT o.id FROM {orders} WHERE c.name = 'n7')", "SELECT COUNT(*) FROM orders WHERE customer = 8", "10")]
    [InlineData($"DELETE FROM orders WHERE id IN (SELECT o.id FROM {orders} WHERE c.name = 'n7')", "SELECT COUNT(*) FROM orders", "995")]
    [InlineData($"INSERT INTO orders SELECT o.id + 5000, o.customer, 0, 'copy' FROM {orders} WHERE c.name = 'n7'", "SELECT COUNT(*) FROM orders WHERE customer = 7", "10")]
    public async Task Join_QueryOfAWritingStatement_ShouldFindTheSameRows(string sql, string check, string expected)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("join-keys-writes", new());
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await ShopAsync(database);

        // Act
        await RowsAsync(session, sql);
        long examined = session.LastStatementMetrics.ShouldNotBeNull().RecordsExamined;

        // Assert
        (await RowsAsync(session, check)).ShouldHaveSingleItem().ShouldBe(expected);
        examined.ShouldBeLessThan(sql.StartsWith("INSERT", StringComparison.Ordinal) ? 60 : 1100);
    }

    /// <summary>
    /// A row that no result needs is not read any more, so it cannot fail. A row that is read still fails.
    /// </summary>
    /// <returns>A task representing the test.</returns>
    [Fact(DisplayName = "Cohesion Test [SqlEngine] - JOIN: a row that does not lead to the condition cannot fail the statement")]
    public async Task Join_ConditionThatFailsForOtherRows_ShouldOnlyFailForRowsThatAreRead()
    {
        // Arrange: the total of every tenth order is 0, also of the orders of customer 10.
        await using var engine = SqlDatabaseEngine.Create("join-keys-errors", new());
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await ShopAsync(database);

        // Act
        var rows = await RowsAsync(session, $"SELECT o.id FROM {orders} WHERE 10 / o.total > 0 AND c.name = 'n7'");
        var failure = await Should.ThrowAsync<DatabaseException>(() => RowsAsync(session, $"SELECT o.id FROM {orders} WHERE 10 / o.total > 0 AND c.name = 'n10'"));

        // Assert
        rows.Count.ShouldBe(5);
        failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS02001");
    }

    /// <summary>
    /// A snapshot from before a unique index came can see two rows of one key. Both lead to the same orders, and each order
    /// joins with both, once.
    /// </summary>
    /// <param name="type">A type of the key whose values can be equal and differ.</param>
    /// <returns>A task representing the test.</returns>
    [Theory(DisplayName = "Cohesion Test [SqlEngine] - JOIN: two rows of one key in an old snapshot do not read their referrers twice")]
    [InlineData("VARCHAR(20) COLLATE case_insensitive")]
    [InlineData("VARCHAR(20) COLLATE case_accent_insensitive")]
    public async Task Join_TwoRowsOfOneKeyInAnOldSnapshot_ShouldReadEachReferrerOnce(string type)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("join-keys-snapshot", new());
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await using var old = await database.CreateSessionAsync(CancellationToken.None);
        await RowsAsync(session, $"CREATE TABLE customers(id {type}, name TEXT)");
        await RowsAsync(session, $"CREATE TABLE orders(id INT PRIMARY KEY, customer {type})");
        await RowsAsync(session, "INSERT INTO customers SELECT 'k' || CAST(g.v AS VARCHAR(10)), 'n' || CAST(g.v AS VARCHAR(10)) FROM GENERATE_SERIES(1, 50) AS g(v)");
        await RowsAsync(session, "INSERT INTO customers VALUES ('K7', 'n7')");
        await RowsAsync(session, "INSERT INTO orders SELECT g.v, 'k' || CAST(g.v % 50 AS VARCHAR(10)) FROM GENERATE_SERIES(1, 500) AS g(v)");
        await RowsAsync(session, "CREATE INDEX customer_name ON customers(name)");
        await RowsAsync(session, "CREATE INDEX order_customer ON orders(customer)");
        await RowsAsync(old, "BEGIN");
        await RowsAsync(old, "SELECT COUNT(*) FROM customers");
        await RowsAsync(session, "DELETE FROM customers WHERE id = 'K7' AND id COLLATE binary = 'K7'");
        await RowsAsync(session, "CREATE UNIQUE INDEX customer_id ON customers(id)");
        const string sql = "SELECT o.id FROM orders o LEFT JOIN customers c ON c.id = o.customer WHERE c.name = 'n7'";

        // Act
        var rows = await RowsAsync(old, sql);
        var now = await RowsAsync(session, sql);

        // Assert
        now.ShouldBe(Enumerable.Range(0, 10).Select(i => (i * 50 + 7).ToString(CultureInfo.InvariantCulture)).Order(StringComparer.Ordinal));
        rows.ShouldBe(now.SelectMany(id => new[] { id, id }));
        (await StartAsync(old, sql)).ShouldBe("IndexSeek customer_name");
    }

    /// <summary>
    /// The keys are found again for each execution, in the snapshot that the statement reads.
    /// </summary>
    /// <returns>A task representing the test.</returns>
    [Fact(DisplayName = "Cohesion Test [SqlEngine] - JOIN: each execution of a text follows the rows of its own snapshot")]
    public async Task Join_ChangedRows_ShouldFollowTheSnapshotOfTheStatement()
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("join-keys-changes", new());
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await ShopAsync(database);
        await using var writer = await database.CreateSessionAsync(CancellationToken.None);
        const string sql = $"SELECT o.id FROM {orders} WHERE c.name = 'n7'";
        for (int i = 0; i < 3; i++) { (await RowsAsync(session, sql)).ShouldBe(["207", "407", "607", "7", "807"]); }

        // Act: the changes of an open transaction, and then of a committed one.
        await RowsAsync(writer, "BEGIN");
        await RowsAsync(writer, "INSERT INTO orders VALUES (5000, 7, 1, 'new')");
        await RowsAsync(writer, "DELETE FROM orders WHERE id = 7");
        await RowsAsync(writer, "UPDATE customers SET name = 'n7' WHERE id = 8");
        var own = await RowsAsync(writer, sql);
        var before = await RowsAsync(session, sql);
        await RowsAsync(writer, "COMMIT");
        var after = await RowsAsync(session, sql);

        // Assert
        own.ShouldBe(["207", "208", "407", "408", "5000", "607", "608", "8", "807", "808"]);
        before.ShouldBe(["207", "407", "607", "7", "807"]);
        after.ShouldBe(own);
        (await StartAsync(session, sql)).ShouldBe(byCustomer);
    }

    /// <summary>
    /// The first table is read by its own path when the index of the keys is dropped before the rows are read.
    /// </summary>
    /// <returns>A task representing the test.</returns>
    [Fact(DisplayName = "Cohesion Test [SqlEngine] - JOIN: an index that is dropped after its keys were found is not needed")]
    public async Task Join_IndexDroppedAfterCosting_ShouldReadTheFirstTable()
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("join-keys-dropped", new());
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await ShopAsync(database);
        var transaction = await database.Coordinator.BeginAsync(IsolationLevel.ReadCommitted, CancellationToken.None);
        try
        {
            var context = new SqlStatementContext(transaction, database.Coordinator);
            var executor = new SqlPlanExecutor(database.DataStorage, database.Catalog, database.IndexManager, database.Definitions);
            var plan = executor.Cost(Plan(database, $"SELECT o.id FROM {orders} WHERE c.name = 'n7'"), context, CancellationToken.None);
            plan.ShouldBeOfType<SqlSearchedJoinPlan>().Steps[0].Access.ShouldNotBeNull().Index.Name.ShouldBe("order_customer");
            await RowsAsync(session, "DROP INDEX order_customer ON orders");

            // Act
            var rows = await ReadAsync((DatabaseResultSet)await executor.ExecuteAsync(plan, context, CancellationToken.None));

            // Assert
            rows.ShouldBe(["207", "407", "607", "7", "807"]);
        }
        finally { await database.Coordinator.RollbackAsync(transaction, CancellationToken.None); }
    }

    /// <summary>
    /// EXPLAIN counts the rows of each lookup starting with the customer.
    /// </summary>
    /// <returns>A task representing the test.</returns>
    [Fact(DisplayName = "Cohesion Test [SqlEngine] - JOIN: EXPLAIN ANALYZE shows each probe from the restricted customer")]
    public async Task Explain_KeysOfAJoin_ShouldShowEachProbe()
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("join-keys-explain", new());
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await ShopAsync(database);

        // Act
        var plan = await ReadAsync((DatabaseResultSet)await session.ExecuteAsync($"EXPLAIN ANALYZE SELECT l.line FROM {lines} WHERE c.name = 'n7' AND o.id < 500", cancellationToken: CancellationToken.None), sort: false);

        // Assert
        plan.Skip(1).ShouldBe([
            "1|0|IndexSeek|dbo.customers|customer_name|name = 'n7'; estimate_kind=exact_probe; probe_entries=2; probe_pages=1|1|1",
            "2|0|JoinStep|dbo.orders|~|Inner; IndexNestedLoop; estimate_kind=heuristic; hash_budget=no_spill|499|3",
            "3|2|IndexSeek|dbo.orders|order_customer|customer = c.id|~|5",
            "4|0|JoinStep|dbo.lines|~|Inner; IndexNestedLoop; estimate_kind=heuristic; hash_budget=no_spill|~|9",
            "5|4|IndexOnlyScan|dbo.lines|PrimaryKey_lines_order_id_line_0|order_id = o.id; index_entries_read=9; base_rows_fetched=0|~|9",
        ]);
    }

    /// <summary>
    /// The keys do not change the rows of random joins of two to four tables.
    /// </summary>
    /// <param name="seed">The seed of the tables and the conditions.</param>
    /// <param name="budget">The read ceiling for the hundred joins of this seed, including costing.</param>
    /// <returns>A task representing the test.</returns>
    [Theory(DisplayName = "Cohesion Test [SqlEngine] - JOIN: random conditions on referenced rows return the rows of the whole first table")]
    [InlineData(1, 45545)]
    [InlineData(2, 35429)]
    [InlineData(3, 47799)]
    [InlineData(4, 29392)]
    public async Task Join_RandomConditions_ShouldReturnTheRowsOfTheWholeTable(int seed, long budget)
    {
        // Arrange: each table refers to the next one by k.
        var random = new Random(seed);
        await using var engine = SqlDatabaseEngine.Create("join-keys-random", new());
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        foreach (var (table, rows, next) in new[] { ("a", 400, 150), ("b", 150, 60), ("c", 60, 30), ("d", 30, 30) })
        {
            await RowsAsync(session, $"CREATE TABLE {table}(id INT PRIMARY KEY, k INT, n INT, s TEXT)");
            await RowsAsync(session, $"INSERT INTO {table} VALUES " + string.Join(',', Enumerable.Range(1, rows).Select(id =>
                $"({id},{Value(random.Next(1, next + 5))},{Value(random.Next(0, 20))},{Value($"'s{random.Next(20)}'")})")));
            await RowsAsync(session, $"CREATE INDEX {table}_k ON {table}(k)");
            await RowsAsync(session, $"CREATE INDEX {table}_n ON {table}(n)");
            if (random.Next(2) == 0) { await RowsAsync(session, $"CREATE INDEX {table}_s ON {table}(s)"); }
        }
        int reordered = 0;
        long examined = 0;
        var transaction = await database.Coordinator.BeginAsync(IsolationLevel.ReadCommitted, CancellationToken.None);
        try
        {
            var context = new SqlStatementContext(transaction, database.Coordinator);
            var executor = new SqlPlanExecutor(database.DataStorage, database.Catalog, database.IndexManager, database.Definitions);
            for (int query = 0; query < 100; query++)
            {
                string[] tables = ["a", "b", "c", "d"];
                int count = random.Next(2, 5);
                string sql = $"SELECT {string.Join(", ", tables.Take(count).Select(table => table + ".id"))} FROM a";
                for (int i = 1; i < count; i++)
                {
                    sql += $" {(random.Next(3) == 0 ? "INNER" : "LEFT")} JOIN {tables[i]} ON {tables[i]}.id = {tables[random.Next(5) == 0 ? 0 : i - 1]}.k{(random.Next(6) == 0 ? " AND " + Term(tables[i]) : "")}";
                }
                sql += $" WHERE {Term(tables[random.Next(1, count)])}{(random.Next(2) == 0 ? $" {(random.Next(6) == 0 ? "OR" : "AND")} {Term(tables[random.Next(count)])}" : "")}";
                var plan = Plan(database, sql);
                long start = context.Metrics.RecordsExamined;
                var chosen = executor.Cost(plan, context, CancellationToken.None).ShouldBeAssignableTo<SqlJoinPlan>()!;
                examined += context.Metrics.RecordsExamined - start;
                var written = plan with
                {
                    FirstBinding = 0,
                    Inputs = plan.Inputs.Select(_ => new SqlJoinInput(SqlScanPath.Instance, null)).ToArray(),
                    Steps = plan.Steps.Select(step => step.Access?.InnerBinding == step.Binding ? step : step with { Access = null }).ToArray(),
                };

                // Act
                var expected = await ReadAsync((DatabaseResultSet)await executor.ExecuteAsync(written, context, CancellationToken.None));
                start = context.Metrics.RecordsExamined;
                var actual = await ReadAsync((DatabaseResultSet)await executor.ExecuteAsync(chosen, context, CancellationToken.None));

                // Assert
                actual.ShouldBe(expected, sql);
                examined += context.Metrics.RecordsExamined - start;
                reordered += chosen.FirstBinding != 0 ? 1 : 0;
            }
        }
        finally { await database.Coordinator.RollbackAsync(transaction, CancellationToken.None); }
        _output.WriteLine($"reordered={reordered} examined={examined}");
        examined.ShouldBeLessThanOrEqualTo(budget);
        reordered.ShouldBeGreaterThan(20);

        string Value(object value) => random.Next(12) == 0 ? "NULL" : Convert.ToString(value, CultureInfo.InvariantCulture)!;

        string Term(string table) => random.Next(12) switch
        {
            0 or 1 or 2 => $"{table}.s = 's{random.Next(20)}'",
            3 or 4 or 5 => $"{table}.n = {random.Next(20)}",
            6 => $"{table}.id <= {random.Next(9)}",
            7 => $"{table}.n BETWEEN 1 AND {random.Next(4)}",
            8 => $"{table}.s IS NOT NULL",
            9 => $"{table}.s IS NULL",
            10 => $"COALESCE({table}.n, 2) = 2",
            _ => $"NOT {table}.n = {random.Next(6)}",
        };
    }

    // 200 customers in 40 cities, 1000 orders (every twentieth without a customer) and 3000 lines of 50 products.
    /// <summary>
    /// Joins over a virtual column, whose value each read computes.
    /// </summary>
    /// <param name="from">The FROM list and its conditions.</param>
    /// <param name="compared">The same question with a condition that compares every pair.</param>
    /// <returns>A task representing the test.</returns>
    [Theory(DisplayName = "Cohesion Test [SqlEngine] - JOIN: a virtual column is a hash key in every kind of join")]
    [InlineData("a JOIN b ON a.g = b.y", "a JOIN b ON a.g = b.y OR a.id < 0")]
    [InlineData("b JOIN a ON b.y = a.g", "b JOIN a ON b.y = a.g OR a.id < 0")]
    [InlineData("a LEFT JOIN b ON a.g = b.y", "a LEFT JOIN b ON a.g = b.y OR a.id < 0")]
    [InlineData("b LEFT JOIN a ON a.g = b.y", "b LEFT JOIN a ON a.g = b.y OR a.id < 0")]
    [InlineData("a RIGHT JOIN b ON a.g = b.y", "a RIGHT JOIN b ON a.g = b.y OR a.id < 0")]
    [InlineData("a JOIN a b ON a.g = b.g", "a JOIN a b ON a.g = b.g OR a.id < 0")]
    [InlineData("a JOIN b ON a.s = b.t", "a JOIN b ON a.s = b.t OR a.id < 0")]
    [InlineData("a JOIN b ON a.k = b.y", "a JOIN b ON a.k = b.y OR a.id < 0")]
    [InlineData("a FULL JOIN b ON a.g = b.y WHERE b.id > 0", "a RIGHT JOIN b ON a.g = b.y OR a.id < 0 WHERE b.id > 0")]
    [InlineData("a FULL JOIN b ON a.g = b.y WHERE a.id > 0 AND b.id > 0", "a JOIN b ON a.g = b.y OR a.id < 0")]
    [InlineData("a FULL JOIN (b LEFT JOIN a c ON c.id = b.id) ON a.g = b.y WHERE a.id > 0 AND b.id > 0", "a JOIN b ON a.g = b.y OR a.id < 0")]
    public async Task Join_VirtualColumn_ShouldBeAHashKey(string from, string compared)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("virtual-join", new());
        await using var session = await VirtualAsync(engine);
        const string query = "SELECT a.id, b.id FROM ";
        var expected = await RowsAsync(session, query + compared);
        long written = session.LastStatementMetrics.ShouldNotBeNull().JoinCandidatePairs;

        // Act
        var rows = await RowsAsync(session, query + from);

        // Assert
        rows.ShouldBe(expected);
        rows.ShouldContain(row => !row.Contains('~'));
        written.ShouldBe(120 * 120);
        session.LastStatementMetrics.ShouldNotBeNull().JoinCandidatePairs.ShouldBeLessThan(written / 10);
    }

    /// <summary>
    /// Joins over a virtual column that divides by zero in some rows.
    /// </summary>
    /// <param name="from">The FROM list and its conditions.</param>
    /// <param name="code">The code of the error, or nothing when no such row meets a row of the other table.</param>
    /// <returns>A task representing the test.</returns>
    [Theory(DisplayName = "Cohesion Test [SqlEngine] - JOIN: a virtual column that fails fails only when there is a pair")]
    [InlineData("a JOIN b ON a.r = b.y", "CS02001")]
    [InlineData("b JOIN a ON a.r = b.y", "CS02001")]
    [InlineData("a LEFT JOIN b ON a.r = b.y", "CS02001")]
    [InlineData("b LEFT JOIN a ON a.r = b.y", "CS02001")]
    [InlineData("a JOIN none b ON a.r = b.y", null)]
    [InlineData("none b JOIN a ON a.r = b.y", null)]
    [InlineData("a LEFT JOIN none b ON a.r = b.y", null)]
    [InlineData("none b LEFT JOIN a ON a.r = b.y", null)]
    public async Task Join_VirtualColumnThatFails_ShouldFailOnlyWithAPair(string from, string? code)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("virtual-join", new());
        await using var session = await VirtualAsync(engine);

        // Act
        var failure = await Record.ExceptionAsync(() => RowsAsync(session, "SELECT a.id, b.id FROM " + from));

        // Assert
        (failure as DatabaseException)?.Diagnostics.Single().Code.ShouldBe(code);
        (failure is null).ShouldBe(code is null);
    }

    private static async Task<SqlDatabaseSession> VirtualAsync(SqlDatabaseEngine engine)
    {
        var database = await engine.CreateDatabaseAsync("db");
        var session = await database.CreateSessionAsync();
        foreach (string statement in new[]
        {
            "CREATE TABLE a (id INT PRIMARY KEY, x INT, g INT GENERATED ALWAYS AS (COALESCE(x, 0) + 1) VIRTUAL, " +
                "r INT GENERATED ALWAYS AS (100 / x) VIRTUAL, k INT GENERATED ALWAYS AS (6) VIRTUAL, " +
                "s VARCHAR(10) GENERATED ALWAYS AS ('k' || CAST(x AS VARCHAR(8))) VIRTUAL)",
            "CREATE TABLE b (id INT PRIMARY KEY, y INT, t VARCHAR(10))",
            "CREATE TABLE none (id INT PRIMARY KEY, y INT, t VARCHAR(10))",
            "INSERT INTO a (id, x) SELECT n, NULLIF(MOD(n * 7, 50), 3) FROM GENERATE_SERIES(1, 120) AS s(n)",
            "INSERT INTO b SELECT n, NULLIF(MOD(n * 3, 60), 9), 'k' || CAST(MOD(n, 70) AS VARCHAR(8)) FROM GENERATE_SERIES(1, 120) AS s(n)",
        })
        {
            await RowsAsync(session, statement);
        }
        return session;
    }

    private static async Task<SqlDatabaseSession> ShopAsync(SqlDatabase database)
    {
        var session = await database.CreateSessionAsync(CancellationToken.None);
        foreach (string statement in new[]
        {
            "CREATE TABLE customers(id INT PRIMARY KEY, name TEXT, city TEXT)",
            "CREATE TABLE profiles(customer INT PRIMARY KEY REFERENCES customers(id), about TEXT)",
            "CREATE TABLE orders(id INT PRIMARY KEY, customer INT REFERENCES customers(id), total INT, note TEXT)",
            "CREATE TABLE lines(order_id INT, line INT, product INT, PRIMARY KEY(order_id, line))",
            "CREATE TABLE products(id INT PRIMARY KEY, name TEXT)",
            "INSERT INTO customers SELECT g.v, 'n' || CAST(g.v AS VARCHAR(10)), 'c' || CAST(g.v % 40 AS VARCHAR(10)) FROM GENERATE_SERIES(1, 200) AS g(v)",
            "INSERT INTO profiles SELECT g.v, 'about ' || CAST(g.v AS VARCHAR(10)) FROM GENERATE_SERIES(1, 200) AS g(v)",
            "INSERT INTO orders SELECT g.v, CASE WHEN g.v % 20 = 0 THEN NULL ELSE (g.v - 1) % 200 + 1 END, g.v % 10, 'note ' || CAST(g.v AS VARCHAR(10)) FROM GENERATE_SERIES(1, 1000) AS g(v)",
            "INSERT INTO lines SELECT g.v / 3 + 1, g.v % 3, g.v % 50 + 1 FROM GENERATE_SERIES(0, 2999) AS g(v)",
            "INSERT INTO products SELECT g.v, 'p' || CAST(g.v AS VARCHAR(10)) FROM GENERATE_SERIES(1, 50) AS g(v)",
            "CREATE INDEX customer_name ON customers(name)",
            "CREATE INDEX customer_city ON customers(city)",
            "CREATE INDEX order_customer ON orders(customer)",
            "CREATE INDEX line_product ON lines(product)",
            "CREATE INDEX product_name ON products(name)",
        })
        {
            await RowsAsync(session, statement);
        }
        return session;
    }

    private static SqlJoinPlan Plan(SqlDatabase database, string sql)
        => new SqlPlanner(database.Catalog, null, database.Definitions.Functions)
            .Plan(SqlQueryRequest.FromSql(sql).Statement.SqlExpression).ShouldBeAssignableTo<SqlJoinPlan>()!;

    // The operators and indexes of the plan before its first join step.
    private static async Task<string> StartAsync(SqlDatabaseSession session, string sql, IReadOnlyDictionary<string, object?>? parameters = null)
    {
        await using var result = (DatabaseResultSet)await session.ExecuteAsync("EXPLAIN " + sql, parameters, CancellationToken.None);
        var plan = await ReadAsync(result, sort: false);
        return string.Join(" < ", plan.Select(row => row.Split('|')).Skip(1).TakeWhile(cells => cells[2] != "JoinStep").Select(cells => $"{cells[2]} {cells[4]}"));
    }

    private static async Task<List<string>> RowsAsync(SqlDatabaseSession session, string sql, IReadOnlyDictionary<string, object?>? parameters = null)
    {
        if (await session.ExecuteAsync(sql, parameters, CancellationToken.None) is not DatabaseResultSet result) { return []; }
        await using (result) { return await ReadAsync(result); }
    }

    private static async Task<List<string>> ReadAsync(DatabaseResultSet result, bool sort = true)
    {
        var rows = new List<string>();
        await foreach (var row in result.GetRowsAsync(CancellationToken.None))
        {
            rows.Add(string.Join('|', Enumerable.Range(0, row.FieldCount).Select(i => row.GetValue(i) ?? "~")));
        }
        return sort ? rows.Order(StringComparer.Ordinal).ToList() : rows;
    }
}
