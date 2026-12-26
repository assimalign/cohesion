using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Documents.Tests.TestObjects;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Documents.Tests;

/// <summary>
/// A condition on a joined document can name the few documents that pass it. Their ids then limit what is
/// read of the source that names them, as a written list of ids does.
/// </summary>
public sealed class DocumentJoinedIdsAccessTests
{
    private const string join = "SELECT RAW META(o).id FROM items o JOIN customers c ON META(c).id = o.customerId";
    private const string left = "SELECT RAW META(o).id FROM items o LEFT JOIN customers c ON META(c).id = o.customerId";
    private const string chain = left + " LEFT JOIN regions r ON META(r).id = c.regionId";

    [Theory(DisplayName = "Cohesion Test [Documents] - Joined ids: a condition on a joined document reads only the documents that name it")]
    [InlineData(left + " WHERE c.name = 'c07'", 1 + 4 + 1)]
    [InlineData(join + " WHERE 'c07' = c.name", 1 + 4 + 1)]
    [InlineData("SELECT RAW META(items).id FROM items LEFT JOIN customers ON META(customers).id = customerId WHERE customers.name = 'c07'", 1 + 4 + 1)]
    [InlineData(left + " WHERE c.name = 'c07' AND o.n < 100", 1 + 4 + 1)]
    [InlineData(left + " WHERE c.name IN ['c07', 'c08']", 2 + 8 + 2)]
    [InlineData(left + " WHERE c.name BETWEEN 'c07' AND 'c09'", 3 + 12 + 3)]
    [InlineData(left + " WHERE c.name > 'c07' AND 'c09' >= c.name", 2 + 8 + 2)]
    [InlineData(left + " WHERE c.name LIKE 'c0%'", 10 + 40 + 10)]
    [InlineData(left + " WHERE c.city = 'few'", 5 + 20 + 5)]
    [InlineData(left + " WHERE c.name = 'nobody'", 0)]
    [InlineData(left + " WHERE META(c).id IN ['0007', '0008']", 0 + 8 + 2)]
    [InlineData(left + " WHERE META(c).id < '0003'", 0 + 12 + 3)]
    [InlineData("SELECT RAW META(o).id FROM items o JOIN customers c ON META(c).id = META(o).id WHERE c.name = 'c07'", 1 + 1 + 1)]
    [InlineData("SELECT RAW META(o).id FROM items o NEST regions x ON META(x).id = o.none JOIN customers c ON META(c).id = o.customerId WHERE c.name = 'c07'", 1 + 4 + 0)]
    [InlineData(chain + " WHERE r.name = 'r2'", 1 + 0 + 20 + 5 + 1)]
    [InlineData(chain + " WHERE r.name = 'r2' AND c.name = 'c12'", 1 + 4 + 2)]
    [InlineData(left + " WHERE c.name = 'c07' ORDER BY o.n DESC", 1 + 4 + 1)]
    [InlineData(left + " WHERE c.name = 'c07' OFFSET 1 LIMIT 2", 1 + 3 + 1)]
    [InlineData("SELECT c.city, COUNT(*) FROM items o JOIN customers c ON META(c).id = o.customerId WHERE c.name < 'c02' GROUP BY c.city", 2 + 8 + 2)]
    public async Task Execute_ConditionOnAJoinedDocument_ShouldReadOnlyWhatNamesItAsync(string statement, long documents)
    {
        // Arrange
        await using var fixture = await CreateAsync();
        var expected = await fixture.RowsAsync(WithoutList(statement));

        // Act
        var rows = await fixture.RowsAsync(statement);

        // Assert: the joined documents are read for their ids and again by the join. The index on the regions
        // of the customers supplies the ids of those customers alone.
        rows.ShouldBe(expected);
        fixture.Session.LastQueryDocumentsRead.ShouldBe(documents);
        (await fixture.AccessAsync(statement)).ShouldStartWith("deferred ");
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - Joined ids: a condition that a missing document can pass does not limit the source")]
    [InlineData(left + " WHERE c.name IS MISSING")]
    [InlineData(left + " WHERE c.name = 'c07' OR o.n = 3")]
    [InlineData(left + " WHERE NOT (c.name = 'c07')")]
    [InlineData(left + " WHERE c.name IS DISTINCT FROM 'c07'")]
    [InlineData(left + " WHERE IFMISSING(c.name, 'c07') = 'c07'")]
    [InlineData("SELECT RAW META(o).id FROM items o LEFT NEST customers c ON META(c).id = o.customerId WHERE c.name = 'c07'")]
    [InlineData("SELECT RAW META(o).id FROM items o LEFT NEST customers c ON META(c).id = o.customerId WHERE ANY x IN c SATISFIES x.name = 'c07' END")]
    public async Task Plan_ConditionThatAcceptsMissing_ShouldReadTheSourceAsync(string statement)
    {
        // Arrange
        await using var fixture = await CreateAsync();

        // Act
        var access = await fixture.AccessAsync(statement);

        // Assert
        access.ShouldBe("scan");
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - Joined ids: a list needs an index on each side and a source that is worth it")]
    [InlineData("SELECT RAW META(o).id FROM items o JOIN customers c ON META(c).id = o.free WHERE c.name = 'c07'", "scan")]
    [InlineData("SELECT RAW META(o).id FROM items o JOIN customers c ON META(c).id = IFNULL(o.customerId, '0001') WHERE c.name = 'c07'", "scan")]
    [InlineData("SELECT RAW META(o).id FROM items o UNNEST o.parts AS p JOIN customers c ON META(c).id = p.customerId WHERE c.name = 'c07'", "scan")]
    [InlineData(join + " WHERE c.free = 'c07'", "scan")]
    [InlineData(join + " WHERE c.name = o.free", "scan")]
    [InlineData(join + " WHERE c.name = 'c07' AND o.pair = 1", "by_pair: =1")]
    [InlineData(join + " WHERE c.city = 'many'", "scan")]
    [InlineData(join + " WHERE c.city = 'few' LIMIT 2", "scan")]
    [InlineData(chain + " WHERE r.name >= 'r0'", "scan")]
    public async Task Plan_ListThatDoesNotHelp_ShouldKeepTheAccessAsync(string statement, string expected)
    {
        // Arrange: two items make a pair. 45 of the 50 customers live in one city, 5 in the other. An index on
        // the path p.customerId of an item has nothing to do with the variable p.
        await using var fixture = await CreateAsync();

        // Act
        var access = await fixture.AccessAsync(statement);

        // Assert
        access.ShouldBe(expected);
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - Joined ids: the ids of a subquery do not depend on the row that it runs for")]
    [InlineData("SELECT RAW (" + join + " WHERE c.name = 'c07' AND o.n > x.n) FROM regions x", 10 + 1 + 10 * 4 + 1)]
    [InlineData("SELECT RAW META(x).id FROM regions x WHERE EXISTS (" + join + " WHERE c.name = 'c07' AND o.region = META(x).id)", 10 + 1 + 10 * 4 + 1)]
    public async Task Execute_SubqueryForEachRow_ShouldReadTheIdsOnceAsync(string statement, long most)
    {
        // Arrange
        await using var fixture = await CreateAsync();
        var expected = await fixture.RowsAsync(statement.Replace("c.name = 'c07'", "(FALSE OR c.name = 'c07')"));
        fixture.Session.LastQueryDocumentsRead.ShouldBeGreaterThan(1000);

        // Act
        var rows = await fixture.RowsAsync(statement);

        // Assert
        rows.ShouldBe(expected);
        fixture.Session.LastQueryDocumentsRead.ShouldBeLessThanOrEqualTo(most);
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - Joined ids: each run of a subquery reads what the ids or its own values find, whichever is less")]
    [InlineData("META(o).id = META(x).id", 1 + 10 * 1 + 10)]
    [InlineData("o.pair = x.n", 10 + 1 + 10 * 2 + 20)]
    [InlineData("o.region = META(x).id", 1 + 10 * 4 + 1)]
    [InlineData("o.region >= META(x).id", 1 + 10 * 4 + 1)]
    [InlineData("o.free = META(x).id", 1 + 10 * 4 + 1)]
    public async Task Execute_SubqueryWithAValueOfItsRow_ShouldReadTheFewerAsync(string condition, long documents)
    {
        // Arrange: customer 7 has four items. Each region has 20 of them, and no index knows the free path. A region
        // is read only for its number. Two indexes find the items of a customer, so the planner counts them.
        await using var fixture = await CreateAsync();
        await fixture.ExecuteAsync("CREATE INDEX by_customer_n ON items (customerId, n)");
        await fixture.ExecuteAsync("CREATE INDEX by_item_region ON items (region)");
        string statement = $"SELECT RAW ({join} WHERE {condition} AND c.name = 'c07') FROM regions x";
        var expected = await fixture.RowsAsync(statement.Replace("c.name = 'c07'", "(FALSE OR c.name = 'c07')"));

        // Act
        var rows = await fixture.RowsAsync(statement);

        // Assert
        rows.ShouldBe(expected);
        fixture.Session.LastQueryDocumentsRead.ShouldBe(documents);
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - Joined ids: a list that leads to more documents than it seemed is not used")]
    [InlineData("c.name > 'c30'", 19 + 203 + 50)]
    [InlineData("c.name > 'c30' AND o.pair < 60", 19 + 120 + 1)]
    [InlineData("c.name = 'c37'", 1 + 203 + 50)]
    [InlineData("c.name = 'c37' AND o.pair < 30", 1 + 60 + 1)]
    public async Task Execute_OneCustomerHasMostItems_ShouldReadLessWithoutTheIdsAsync(string condition, long documents)
    {
        // Arrange: a sample of 16 of the 19 customers after c30 leaves out customer 37, who has most items.
        await using var fixture = await CreateAsync();
        await fixture.ExecuteAsync("UPDATE items AS o SET o.customerId = '0037' WHERE o.n < 150");
        string statement = join + " WHERE " + condition;
        var expected = await fixture.RowsAsync(WithoutList(statement).Replace("OR c", "OR (c") + ")");

        // Act
        var rows = await fixture.RowsAsync(statement);

        // Assert
        rows.ShouldBe(expected);
        fixture.Session.LastQueryDocumentsRead.ShouldBe(documents);
        (await fixture.AccessAsync(statement)).ShouldStartWith("deferred ");
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - Joined ids: the key of a join in a subquery can belong to the document of the outer query")]
    public async Task Execute_KeyOfAnOuterDocument_ShouldNotLimitTheSourceAsync()
    {
        // Arrange: the items have an index on their own path x.customerId, which no document has.
        await using var fixture = await CreateAsync();
        const string statement = "SELECT RAW META(x).id FROM items x WHERE x.n < 60 AND EXISTS " +
            "(SELECT RAW 1 FROM items o JOIN customers c ON META(c).id = x.customerId WHERE c.name = 'c07')";

        // Act
        var rows = await fixture.RowsAsync(statement);

        // Assert
        rows.ShouldBe(["0007", "0057"]);
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - Joined ids: more ids than estimated are given up")]
    public async Task Execute_EstimateIsTooLow_ShouldReadTheSourceAsync()
    {
        // Arrange: 16 of the 32 values are counted, and nobody has one of these.
        await using var fixture = await CreateAsync();
        for (int i = 0; i < 50; i++)
        {
            await fixture.ExecuteAsync($"UPDATE customers AS c SET c.name = 'n{101 + 2 * (i % 16)}' WHERE META(c).id = '{i:D4}'");
        }
        string names = string.Join(", ", Enumerable.Range(100, 32).Select(i => $"'n{i}'"));
        string statement = join + $" WHERE c.name IN [{names}]";

        // Act
        var rows = await fixture.RowsAsync(statement);

        // Assert
        rows.Count.ShouldBe(200);
        fixture.Session.LastQueryDocumentsRead.ShouldBe(203 + 50);
        (await fixture.AccessAsync(statement)).ShouldBe("deferred scan");
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - Joined ids: a joined collection is not read whole for its ids")]
    public async Task Execute_IdsOfTheLastJoinAreGivenUp_ShouldReadTheSourceAsync()
    {
        // Arrange: 16 of the 32 values are counted, and no region has one of these.
        await using var fixture = await CreateAsync();
        for (int i = 0; i < 10; i++)
        {
            await fixture.ExecuteAsync($"UPDATE regions AS r SET r.name = 'n{101 + 2 * i}' WHERE META(r).id = '{i:D4}'");
        }
        string names = string.Join(", ", Enumerable.Range(100, 32).Select(i => $"'n{i}'"));
        string statement = chain + $" WHERE r.name IN [{names}]";

        // Act
        var rows = await fixture.RowsAsync(statement);

        // Assert: nothing limits the customers without the regions, so the items are read without the customers.
        rows.Count.ShouldBe(200);
        fixture.Session.LastQueryDocumentsRead.ShouldBe(203 + 50 + 10);
        (await fixture.AccessAsync(statement)).ShouldBe("deferred scan");
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - Joined ids: a key that can name no document is an error only where it is read")]
    public async Task Execute_KeyIsANumber_ShouldFailWhereItIsReadAsync()
    {
        // Arrange
        await using var fixture = await CreateAsync();
        await fixture.PutAsync("number", """{"n":300,"customerId":7}""");
        const string statement = join + " WHERE c.name = 'c07'";

        // Act
        var refused = await Should.ThrowAsync<DatabaseException>(async () => await fixture.RowsAsync(WithoutList(statement)));
        var rows = await fixture.RowsAsync(statement);

        // Assert
        refused.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CD02028");
        rows.ShouldBe(["0007", "0057", "0107", "0157"]);
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - Joined ids: each statement uses its own snapshot, its pending writes and its parameters")]
    public async Task Execute_SameTextInTwoTransactions_ShouldUseTheirOwnIdsAsync()
    {
        // Arrange: customer 7 takes the name of customer 8, and item 8 leaves its customer in a transaction that is open.
        await using var fixture = await CreateAsync();
        await using var older = await fixture.Database.CreateSessionAsync(CancellationToken.None);
        await using var snapshot = await older.BeginTransactionAsync(IsolationLevel.Snapshot, CancellationToken.None);
        await fixture.RowsAsync("SELECT RAW r.n FROM regions r", session: older);
        await fixture.ExecuteAsync("UPDATE customers AS c SET c.name = 'c08' WHERE META(c).id = '0007'");
        await using var pending = await fixture.Session.BeginTransactionAsync(cancellationToken: CancellationToken.None);
        await fixture.ExecuteAsync("UPDATE items AS o SET o.customerId = '0009' WHERE META(o).id = '0008'");
        const string statement = join + " WHERE c.name = $name";

        // Act
        var before = await fixture.RowsAsync(statement, Name("c07"), older);
        var beforeOther = await fixture.RowsAsync(statement, Name("c08"), older);
        var now = await fixture.RowsAsync(statement, Name("c07"));
        var nowOther = await fixture.RowsAsync(statement, Name("c08"));

        // Assert
        before.ShouldBe(["0007", "0057", "0107", "0157"]);
        beforeOther.ShouldBe(["0008", "0058", "0108", "0158"]);
        now.ShouldBeEmpty();
        nowOther.ShouldBe(["0007", "0057", "0058", "0107", "0108", "0157", "0158"]);
        fixture.Session.LastQueryDocumentsRead.ShouldBe(2 + 7 + 2);

        static Dictionary<string, object?> Name(string name) => new() { ["name"] = name };
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - Joined ids: a write reads only what its join needs")]
    [InlineData("UPDATE items AS i SET i.mark = 1 WHERE META(i).id IN (" + join + " WHERE c.name = 'c07')")]
    [InlineData("DELETE FROM items AS i WHERE META(i).id IN (" + join + " WHERE c.name = 'c07')")]
    [InlineData("INSERT INTO copies (KEY k, VALUE v) SELECT META(o).id AS k, c.name AS v FROM items o JOIN customers c ON META(c).id = o.customerId WHERE c.name = 'c07'")]
    [InlineData("MERGE INTO items t USING (SELECT META(o).id AS k FROM items o JOIN customers c ON META(c).id = o.customerId WHERE c.name = 'c07') AS s " +
        "ON META(t).id = s.k WHEN MATCHED THEN UPDATE SET t.mark = 1")]
    public async Task Execute_WriteWithAJoin_ShouldReadOnlyWhatItNeedsAsync(string statement)
    {
        // Arrange
        await using var fixture = await CreateAsync();
        await fixture.ExecuteAsync("CREATE COLLECTION copies");

        // Act
        long changed = await fixture.ExecuteAsync(statement);

        // Assert
        changed.ShouldBe(4);
        fixture.Session.LastQueryDocumentsRead.ShouldBeLessThanOrEqualTo(1 + 4 + 1 + 4);
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - Joined ids: a statement that fits in its memory without the list fits with it")]
    [InlineData(join + " WHERE c.name = 'c07'")]
    [InlineData("SELECT o, c FROM items o JOIN customers c ON META(c).id = o.customerId WHERE c.city = 'few' ORDER BY o.n DESC LIMIT 3")]
    [InlineData("SELECT o, r FROM items o JOIN customers c ON META(c).id = o.customerId JOIN regions r ON META(r).id = c.regionId WHERE r.name = 'r2' ORDER BY o.n")]
    [InlineData("SELECT c.name, ARRAY_AGG(o) FROM items o JOIN customers c ON META(c).id = o.customerId WHERE c.name LIKE 'c0%' GROUP BY c.name")]
    public async Task Execute_LittleMemory_ShouldNotFailBecauseOfTheListAsync(string statement)
    {
        // Arrange
        await using var plain = await CreateWithoutListAsync();
        await using var fixture = await CreateAsync();
        var expected = await plain.RowsAsync(statement);
        long smallest = await FindSmallestAsync(bytes => FitsAsync(plain, statement, bytes: bytes));
        for (long bytes = smallest; bytes < smallest + 10_240; bytes += 512)
        {
            fixture.Database.Engine.EngineOptions.StatementMemoryBudget = bytes;

            // Act
            var rows = await TryAsync(fixture, statement);

            // Assert
            rows.ShouldBe(expected, $"with {bytes} bytes");
        }
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - Joined ids: a statement that fits in its work without the list fits with it")]
    [InlineData(join + " WHERE c.name < 'c10'")]
    [InlineData(join + " WHERE c.name < 'c10' ORDER BY o.n DESC LIMIT 3")]
    [InlineData(chain + " WHERE r.name = 'r2'")]
    public async Task Execute_LittleWork_ShouldNotFailBecauseOfTheListAsync(string statement)
    {
        // Arrange: ten customers have all items, so their ids save nothing.
        await using var plain = await CreateWithoutListAsync();
        await using var fixture = await CreateAsync();
        for (int i = 0; i < 10; i++)
        {
            string update = $"UPDATE items AS o SET o.customerId = '{i:D4}' WHERE o.n < 200 AND o.n % 10 = {i}";
            await plain.ExecuteAsync(update);
            await fixture.ExecuteAsync(update);
        }
        var expected = await plain.RowsAsync(statement);
        long smallest = await FindSmallestAsync(work => FitsAsync(plain, statement, work: work));
        fixture.Database.Engine.EngineOptions.StatementWorkBudget = smallest;

        // Act
        var rows = await TryAsync(fixture, statement);

        // Assert
        rows.ShouldBe(expected);
        (await fixture.AccessAsync(statement)).ShouldStartWith("deferred ");
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - Joined ids: a subquery that fits in its work without the list fits with it")]
    [InlineData("META(o).id = META(x).id", 150)]
    [InlineData("o.pair = x.n", 150)]
    [InlineData("o.pair = x.n", 0)]
    [InlineData("o.pair = x.none", 0)]
    public async Task Execute_LittleWorkForEachRow_ShouldNotFailBecauseOfTheListAsync(string condition, int changed)
    {
        // Arrange: customer 7 has four items, or most of them. Two indexes find them, so the planner counts them.
        await using var plain = await CreateWithoutListAsync();
        await using var fixture = await CreateAsync();
        await fixture.ExecuteAsync("CREATE INDEX by_customer_n ON items (customerId, n)");
        foreach (var database in new[] { plain, fixture })
        { await database.ExecuteAsync($"UPDATE items AS o SET o.customerId = '0007' WHERE o.n < {changed}"); }
        string statement = $"SELECT RAW ({join} WHERE {condition} AND c.name = 'c07') FROM regions x";
        var expected = await plain.RowsAsync(statement);
        fixture.Database.Engine.EngineOptions.StatementWorkBudget = await FindSmallestAsync(work => FitsAsync(plain, statement, work: work));

        // Act
        var rows = await TryAsync(fixture, statement);

        // Assert
        rows.ShouldBe(expected);
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - Joined ids: EXPLAIN shows the ids below the access that they can replace")]
    public async Task Explain_ChainOfJoins_ShouldShowTheIdsAsync()
    {
        // Arrange
        await using var fixture = await CreateAsync();

        // Act
        var nodes = await fixture.ExplainAsync(chain + " WHERE r.name = 'r2'");

        // Assert: the ids of the regions wait below the customers, and those of the customers below the items.
        int root = nodes.Single(node => node.Operator == "DeferredAccess" && node.Target == "items").NodeId;
        Describe(root).ShouldBe(["CollectionScan items", "SubqueryExpression JOIN; cached_for_statement; correlation=none; alias=c; most_rows=33"]);
        int customers = nodes.Single(node => node.Operator == "DeferredAccess" && node.Target == "customers").NodeId;
        Describe(customers).ShouldBe(["CollectionScan customers", "SubqueryExpression JOIN; cached_for_statement; correlation=none; alias=r; most_rows=6"]);
        nodes.Single(node => node.Index == "by_region_name").Detail.ShouldStartWith("name >= 'r2' AND name <= 'r2'; ");
        nodes.Where(node => node.Operator == "Select").Select(node => node.Target).ShouldBe(["items", "customers", "regions"]);

        string[] Describe(int parent) => nodes.Where(node => node.ParentId == parent && node.Operator != "IndexOrderCandidate")
            .Select(node => $"{node.Operator} {node.Target ?? node.Detail}").ToArray();
    }

    private static async Task<DocumentAccessFixture> CreateAsync(DocumentDatabaseEngineOptions? options = null)
    {
        var fixture = await DocumentAccessFixture.CreateAsync(options);
        var customers = await fixture.Session.CreateCollectionAsync("customers", CancellationToken.None);
        var regions = await fixture.Session.CreateCollectionAsync("regions", CancellationToken.None);
        await fixture.FillAsync(200, i => $$"""{"n":{{i}},"pair":{{i / 2}},"customerId":"{{i % 50:D4}}","free":"{{i % 50:D4}}","region":"{{i % 10:D4}}","parts":[{"customerId":"{{i % 50:D4}}"}]}""");
        await fixture.FillAsync(customers, 50, i => $$"""{"name":"c{{i:D2}}","free":"c{{i:D2}}","city":"{{(i % 10 == 0 ? "few" : "many")}}","regionId":"{{i % 10:D4}}"}""");
        await fixture.FillAsync(regions, 10, i => $$"""{"n":{{i}},"name":"r{{i}}"}""");
        // These three belong to no customer.
        await fixture.PutAsync("missing", """{"n":200}""");
        await fixture.PutAsync("null", """{"n":201,"customerId":null}""");
        await fixture.PutAsync("unknown", """{"n":202,"customerId":"9999"}""");
        await fixture.ExecuteAsync("CREATE INDEX by_customer ON items (customerId)");
        await fixture.ExecuteAsync("CREATE INDEX by_pair ON items (pair)");
        await fixture.ExecuteAsync("CREATE INDEX by_x ON items (x.customerId)");
        await fixture.ExecuteAsync("CREATE INDEX by_p ON items (p.customerId)");
        await fixture.ExecuteAsync("CREATE INDEX by_name ON customers (name)");
        await fixture.ExecuteAsync("CREATE INDEX by_city ON customers (city)");
        await fixture.ExecuteAsync("CREATE INDEX by_region ON customers (regionId)");
        await fixture.ExecuteAsync("CREATE INDEX by_region_name ON regions (name)");
        return fixture;
    }

    // No index finds the items of a customer here, so nothing limits them.
    private static async Task<DocumentAccessFixture> CreateWithoutListAsync()
    {
        var fixture = await CreateAsync();
        await fixture.ExecuteAsync("DROP INDEX by_customer ON items");
        return fixture;
    }

    private static async Task<long> FindSmallestAsync(Func<long, Task<bool>> fits)
    {
        long low = 0, high = 1;
        while (!await fits(high)) { (low, high) = (high, high * 2); }
        while (high - low > 1)
        {
            long middle = (low + high) / 2;
            if (await fits(middle)) { high = middle; }
            else { low = middle; }
        }
        return high;
    }

    private static async Task<bool> FitsAsync(DocumentAccessFixture fixture, string statement, long? bytes = null, long? work = null)
    {
        var options = fixture.Database.Engine.EngineOptions;
        options.StatementMemoryBudget = bytes ?? options.StatementMemoryBudget;
        options.StatementWorkBudget = work ?? options.StatementWorkBudget;
        return await TryAsync(fixture, statement) is not null;
    }

    // Null when the statement does not fit in its memory or its work.
    private static async Task<List<string>?> TryAsync(DocumentAccessFixture fixture, string statement)
    {
        try { return await fixture.RowsAsync(statement); }
        catch (DatabaseException refused) when (refused.Diagnostics[0].Code is "CD05018" or "CD05020") { return null; }
    }

    // The same condition below an OR, which no list can stand for.
    private static string WithoutList(string statement) => statement.Replace(" WHERE ", " WHERE FALSE OR ");
}
