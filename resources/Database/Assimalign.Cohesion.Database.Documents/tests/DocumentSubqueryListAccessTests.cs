using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Documents.Internal;
using Assimalign.Cohesion.Database.Documents.Language;
using Assimalign.Cohesion.Database.Documents.Tests.TestObjects;

namespace Assimalign.Cohesion.Database.Documents.Tests;

/// <summary>
/// A list that a subquery supplies once for the statement is read first. Its values then choose the
/// access as a list of constants does.
/// </summary>
public sealed class DocumentSubqueryListAccessTests
{
    private const string open = "(SELECT RAW u.name FROM users u WHERE u.open = TRUE)";

    [Theory(DisplayName = "Cohesion Test [Documents] - Subquery list: its values seek the index or name the documents")]
    [InlineData("SELECT RAW META(d).id FROM items d WHERE d.owner IN " + open, 8)]
    [InlineData("SELECT RAW META(d).id FROM items d WHERE d.owner IN " + open + " AND d.n < 100", 8)]
    [InlineData("SELECT RAW META(d).id FROM items d WHERE d.part = 'x' AND d.kind IN " + open, 4)]
    [InlineData("SELECT RAW IFMISSING(d.none, META(d).id) FROM items d WHERE META(d).id IN (SELECT RAW META(u).id FROM users u WHERE u.open = TRUE)", 2)]
    [InlineData("SELECT RAW META(d).id FROM items d WHERE META().id IN (SELECT RAW u.target FROM users u) AND d.n > 3", 10)]
    [InlineData("SELECT RAW META(d).id FROM items d WHERE d.owner IN (SELECT RAW u.name FROM users u ORDER BY u.name DESC LIMIT 1)", 4)]
    [InlineData("SELECT RAW META(d).id FROM items d WHERE d.owner IN (SELECT RAW u.missing FROM users u)", 0)]
    [InlineData("SELECT RAW META(d).id FROM items d WHERE d.owner IN (SELECT RAW u.name FROM users u WHERE FALSE)", 0)]
    public async Task Execute_ListFromASubquery_ShouldReadOnlyItsDocumentsAsync(string statement, int documents)
    {
        // Arrange
        await using var fixture = await CreateAsync();
        var expected = await fixture.RowsAsync(statement.Replace(" WHERE d.", " WHERE FALSE OR d.").Replace(" WHERE META", " WHERE FALSE OR META"));
        fixture.Session.LastQueryDocumentsRead.ShouldBeGreaterThanOrEqualTo(200);

        // Act
        var rows = await fixture.RowsAsync(statement);

        // Assert: the subquery reads the 10 users once.
        rows.ShouldBe(expected);
        fixture.Session.LastQuerySubqueriesExecuted.ShouldBe(1);
        fixture.Session.LastQueryDocumentsRead.ShouldBe(10 + documents);
        (await fixture.AccessAsync(statement)).ShouldStartWith("deferred ");
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - Subquery list: a list that no seek can use does not defer the choice")]
    [InlineData("SELECT RAW META(d).id FROM items d WHERE d.owner IN (SELECT RAW u.name FROM users u WHERE u.n = d.n)")]
    [InlineData("SELECT RAW META(d).id FROM items d WHERE d.free IN " + open)]
    [InlineData("SELECT RAW META(d).id FROM items d WHERE d.kind IN " + open)]
    [InlineData("SELECT RAW META(d).id FROM items d WHERE d.word IN " + open)]
    [InlineData("SELECT RAW META(d).id FROM items d WHERE d.owner NOT IN " + open)]
    [InlineData("SELECT RAW META(d).id FROM items d WHERE d.owner IN " + open + " OR d.n = 5")]
    [InlineData("SELECT RAW META(d).id FROM items d WHERE d.owner = 'u1' OR META(d).id IN " + open)]
    public async Task Plan_ListWithoutASeek_ShouldNotDeferAsync(string statement)
    {
        // Arrange
        await using var fixture = await CreateAsync();

        // Act
        var access = await fixture.AccessAsync(statement);

        // Assert
        access.ShouldBe("scan");
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - Subquery list: the cheapest access is chosen when the values are known")]
    public async Task Execute_ListBesideAnEquality_ShouldChooseByItsValuesAsync()
    {
        // Arrange: 4 documents belong to an owner, 100 to a part and 2 to a pair.
        await using var fixture = await CreateAsync();
        const string few = "SELECT RAW META(d).id FROM items d WHERE d.pair = 1 AND d.owner IN (SELECT RAW u.name FROM users u)";
        const string many = "SELECT RAW META(d).id FROM items d WHERE d.part = 'x' AND d.owner IN (SELECT RAW u.name FROM users u WHERE u.n = 8)";

        // Act
        var fewRows = await fixture.RowsAsync(few);
        long fewRead = fixture.Session.LastQueryDocumentsRead;
        var manyRows = await fixture.RowsAsync(many);
        long manyRead = fixture.Session.LastQueryDocumentsRead;

        // Assert: beside the 10 users, two documents of the pair and four of the owner.
        fewRows.ShouldBe(["0002", "0003"]);
        fewRead.ShouldBe(12);
        manyRows.ShouldBe(["0008", "0058", "0108", "0158"]);
        manyRead.ShouldBe(14);
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - Subquery list: an access that is known to read fewer than 16 documents is kept")]
    [InlineData("d.pair = 1", "by_pair: =1")]
    [InlineData("d.size = 15", "by_size: =15")]
    [InlineData("d.size = 16", "deferred by_size: =16")]
    [InlineData("META(d).id IN ('0001', '0002')", "ids 0001,0002")]
    public async Task Plan_ListBesideFewDocuments_ShouldNotDeferAsync(string condition, string expected)
    {
        // Arrange: 15 documents have the size 15 and 16 documents the size 16.
        await using var fixture = await CreateAsync();

        // Act
        var access = await fixture.AccessAsync($"SELECT RAW META(d).id FROM items d WHERE {condition} AND d.owner IN {open}");

        // Assert
        access.ShouldBe(expected);
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - Subquery list: a subquery that runs for each row chooses its access once")]
    public async Task Execute_ListInsideACorrelatedSubquery_ShouldChooseOnceAsync()
    {
        // Arrange
        await using var fixture = await CreateAsync();
        const string exists = "EXISTS (SELECT RAW 1 FROM items d WHERE d.n = u.n AND d.part = 'y' AND d.owner IN " + open + ")";

        // Act
        var one = await CountAsync("u.n = 3 AND " + exists);
        var all = await CountAsync(exists);

        // Assert: ten users ask, and the index is counted as often as for one of them.
        one.Rows.ShouldBe(["3"]);
        all.Rows.ShouldBe(["1", "3"]);
        all.Counted.ShouldBe(one.Counted);
        one.Counted.ShouldBeGreaterThan(0);

        async Task<(List<string> Rows, long Counted)> CountAsync(string predicate)
        {
            long before = fixture.Database.Catalog.IndexRangesCounted;
            var rows = await fixture.RowsAsync("SELECT RAW u.n FROM users u WHERE " + predicate);
            return (rows, fixture.Database.Catalog.IndexRangesCounted - before);
        }
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - Subquery list: UPDATE and DELETE read only its documents")]
    public async Task Execute_WriteByASubquery_ShouldReadOnlyItsDocumentsAsync()
    {
        // Arrange
        await using var fixture = await CreateAsync();

        // Act
        long updated = await fixture.ExecuteAsync("UPDATE items SET n = -1 WHERE owner IN " + open);
        long updateRead = fixture.Session.LastQueryDocumentsRead;
        long deleted = await fixture.ExecuteAsync("DELETE FROM items WHERE META().id IN (SELECT RAW u.target FROM users u) AND n > 0");
        long deleteRead = fixture.Session.LastQueryDocumentsRead;

        // Assert
        updated.ShouldBe(8);
        updateRead.ShouldBe(18);
        deleted.ShouldBe(9);
        deleteRead.ShouldBe(20);
        (await fixture.RowsAsync("SELECT COUNT(*) AS c, SUM(CASE WHEN d.n = -1 THEN 1 ELSE 0 END) AS m FROM items d")).ShouldBe(["191 8"]);
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - Subquery list: a failing subquery reports its error only where a document reaches it")]
    public async Task Execute_FailingSubquery_ShouldReportWhereItIsReachedAsync()
    {
        // Arrange
        await using var fixture = await CreateAsync();
        const string failing = "(SELECT RAW 1 / 0 FROM users u)";

        // Act
        var failure = await Should.ThrowAsync<DatabaseException>(async () =>
            await fixture.RowsAsync("SELECT RAW d.n FROM items d WHERE d.owner IN " + failing));
        var unreached = await fixture.RowsAsync("SELECT RAW d.n FROM items d WHERE d.n < 0 AND d.owner IN " + failing);

        // Assert
        failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CD02006");
        unreached.ShouldBeEmpty();
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - Subquery list: a failing subquery that no document reaches costs no work")]
    public async Task Execute_FailingSubqueryNotReached_ShouldCostNoWorkAsync()
    {
        // Arrange: the condition on n evaluates four expressions for each of the 200 items.
        await using var fixture = await CreateAsync(new() { StatementWorkBudget = 800 });
        const string failing = " AND d.owner IN (SELECT RAW 1 / (u.n - 9) FROM users u)";

        // Act
        var rows = await fixture.RowsAsync("SELECT RAW d.n FROM items d WHERE d.n < 0" + failing);
        var failure = await Should.ThrowAsync<DatabaseException>(async () =>
            await fixture.RowsAsync("SELECT RAW d.n FROM items d WHERE -d.n > 0" + failing));

        // Assert: one more expression for each item is more than the budget allows.
        rows.ShouldBeEmpty();
        failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CD05020");
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - Subquery list: it counts in the statement's memory until the statement ends")]
    public async Task PrepareList_SubqueryList_ShouldCountUntilTheStatementEndsAsync()
    {
        // Arrange
        await using var fixture = await CreateAsync();
        var plan = (await DocumentPlanTestHelper.PlanAsync(fixture.Database,
            "SELECT RAW META(d).id FROM items d WHERE d.owner IN (SELECT RAW u.name FROM users u)")).ShouldBeOfType<DocumentNestedPlan>();
        var condition = plan.Root.ShouldBeOfType<DocumentPlan>().Logical.Query.Predicate.ShouldBeOfType<OqlInExpression>();
        long array = 0, table = 0, counted = 0;
        long afterwards = await fixture.Database.RunAsync(fixture.Session, async operation =>
        {
            var memory = operation.GetStatementMemory(CancellationToken.None);
            using (var nested = new DocumentNestedExecutionContext(fixture.Database, operation, plan.Queries, null, CancellationToken.None))
            {
                var evaluator = new DocumentExpressionEvaluator(null, null, CancellationToken.None, operation: operation, nested: nested);
                await nested.EvaluateAsync(condition.Array.ShouldBeOfType<OqlSubqueryExpression>(), null, CancellationToken.None);
                array = nested.RetainedBytes;

                // Act
                nested.PrepareList(condition, evaluator).ShouldNotBeNull().Scalars.Length.ShouldBe(10);
                table = nested.RetainedBytes - array;
                counted = memory.Bytes;
            }

            return memory.Bytes;
        }, CancellationToken.None);

        // Assert
        table.ShouldBeGreaterThan(10 * 32);
        counted.ShouldBe(array + table);
        afterwards.ShouldBe(0);
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - Subquery list: it composes with the other clauses")]
    [InlineData("SELECT RAW META(d).id FROM items d WHERE d.owner IN " + open + " ORDER BY d.n DESC LIMIT 3", 8, new[] { "0153", "0151", "0103" })]
    [InlineData("SELECT d.owner AS o, COUNT(*) AS c FROM items d WHERE d.owner IN " + open + " GROUP BY d.owner", 8, new[] { "u1 4", "u3 4" })]
    [InlineData("SELECT RAW META(d).id FROM items d WHERE d.owner IN " + open + " AND d.n < 50 UNION ALL SELECT RAW IFMISSING(d.none, META(d).id) FROM items d WHERE META(d).id IN (SELECT RAW META(u).id FROM users u WHERE u.n = 9)", 19, new[] { "0001", "0003", "0009" })]
    [InlineData("SELECT d.n AS n, t AS t FROM items d UNNEST [1, 2] AS t WHERE d.owner IN " + open + " AND d.n < 4", 8, new[] { "1 1", "1 2", "3 1", "3 2" })]
    [InlineData("SELECT d.n AS n, u.n AS m FROM items d JOIN users u ON META(u).id = META(d).id WHERE d.owner IN " + open, 10, new[] { "1 1", "3 3" })]
    [InlineData("SELECT RAW i.n FROM (SELECT d.n AS n FROM items d WHERE d.owner IN " + open + ") AS i WHERE i.n < 50", 8, new[] { "1", "3" })]
    public async Task Execute_SubqueryListWithOtherClauses_ShouldComposeAsync(string statement, int documents, string[] expected)
    {
        // Arrange
        await using var fixture = await CreateAsync();

        // Act
        var rows = await fixture.RowsAsync(statement);

        // Assert: the subquery of each list reads the 10 users, and the join two of them.
        rows.ShouldBe(expected);
        fixture.Session.LastQueryDocumentsRead.ShouldBe(10 + documents);
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - Subquery list: a page of a full-text search is sorted before it is cut")]
    public async Task Execute_ListBesideASearch_ShouldSortThePageAsync()
    {
        // Arrange: by_sort could supply the order, which is not that of the ids. The search reads its
        // own index instead.
        await using var fixture = await CreateAsync();
        await fixture.ExecuteAsync("CREATE INDEX by_sort ON items (kind INCLUDE MISSING)");
        const string page = "SELECT RAW META(d).id FROM items d WHERE SEARCH(d, 'u3') AND d.owner IN " + open + " ORDER BY d.kind";

        // Act
        var first = await fixture.RowsAsync(page + " LIMIT 2");
        var all = await fixture.RowsAsync(page);

        // Assert
        first.ShouldBe(["0003", "0103"]);
        all.ShouldBe(["0003", "0103", "0053", "0153"]);
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - Subquery list: EXPLAIN shows that the access is chosen later")]
    public async Task Explain_SubqueryList_ShouldShowTheDeferredChoiceAsync()
    {
        // Arrange
        await using var fixture = await CreateAsync();

        // Act
        var plan = await fixture.ExplainAsync("SELECT RAW d.n FROM items d WHERE d.part = 'x' AND d.owner IN " + open);

        // Assert: below it stands the access that would be used without the list.
        var deferred = plan.Single(node => node.Operator == "DeferredAccess");
        deferred.Detail.ShouldBe("subquery_lists=1; chosen=when_lists_are_read");
        plan.Single(node => node.ParentId == deferred.NodeId).Index.ShouldBe("by_kind");
        plan.Count(node => node.Operator == "CollectionScan").ShouldBe(1);
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - Subquery list: EXPLAIN describes the order and the exact test of the access below")]
    public async Task Explain_SubqueryListWithOrder_ShouldDescribeTheAccessBelowAsync()
    {
        // Arrange
        await using var fixture = await CreateAsync();
        await fixture.ExecuteAsync("CREATE INDEX by_n ON items (n INCLUDE MISSING)");
        const string query = "SELECT RAW META(d).id FROM items d WHERE d.owner IN " + open;

        // Act
        var ordered = await fixture.ExplainAsync(query + " ORDER BY d.n LIMIT 3");
        var spatial = await fixture.ExplainAsync(query + " AND GEO_WITHIN_DISTANCE(d.place, {type:'Point',coordinates:[1,2]}, 5)");

        // Assert
        ordered.Single(node => node.Operator == "Select" && node.ParentId == null).Detail.ShouldNotBeNull()
            .ShouldContain("consumed=True; sort=elided");
        ordered.Single(node => node.Operator == "IndexSeek").Index.ShouldBe("by_n");
        spatial.Single(node => node.Operator == "ExactGeo").ParentId.ShouldBe(spatial.Single(node => node.Operator == "DeferredAccess").NodeId);
    }

    private static string Id(int number) => number.ToString("D4");

    // 200 items: an owner has 4 of them, the first 10 owners are users. Users 1 and 3 are open.
    private static async Task<DocumentAccessFixture> CreateAsync(DocumentDatabaseEngineOptions? options = null)
    {
        var fixture = await DocumentAccessFixture.CreateAsync(options);
        var users = await fixture.Session.CreateCollectionAsync("users", CancellationToken.None);
        await fixture.FillAsync(200, i => $"{{\"n\":{i},\"owner\":\"u{i % 50}\",\"part\":\"{(i % 2 == 0 ? 'x' : 'y')}\",\"kind\":\"u{i / 2 % 50}\",\"pair\":{i / 2},\"size\":{(i < 15 ? 15 : i < 31 ? 16 : 0)},\"free\":\"u{i % 50}\",\"word\":\"u{i % 50}\"}}");
        await fixture.FillAsync(users, 10, i => $"{{\"n\":{i},\"name\":\"u{i}\",\"open\":{(i is 1 or 3 ? "true" : "false")},\"target\":\"{Id(i * 11)}\"}}");
        await fixture.ExecuteAsync("CREATE INDEX by_owner ON items (owner)");
        await fixture.ExecuteAsync("CREATE INDEX by_kind ON items (part, kind)");
        await fixture.ExecuteAsync("CREATE INDEX by_pair ON items (pair)");
        await fixture.ExecuteAsync("CREATE INDEX by_size ON items (size)");
        await fixture.ExecuteAsync("CREATE INDEX words ON items (word) USING FTS");
        return fixture;
    }
}
