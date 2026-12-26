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
/// <c>EXISTS</c> asks only whether its subquery has a row, so the subquery ends with the first one. The
/// answer is the same as that of the array which the subquery returns outside of <c>EXISTS</c>.
/// </summary>
public sealed class DocumentExistsTests
{
    private const int count = 100;

    [Theory(DisplayName = "Cohesion Test [Documents] - EXISTS: the answer is whether the array of the subquery has an element")]
    [InlineData("SELECT RAW d.missing FROM items d WHERE d.a = o.a")]
    [InlineData("SELECT RAW d.x FROM items d WHERE d.a = o.a")]
    [InlineData("SELECT RAW NULL FROM items d WHERE d.n < o.n")]
    [InlineData("SELECT d.missing AS a, d.x AS b FROM items d WHERE d.a = o.a")]
    [InlineData("SELECT * FROM items d WHERE d.a >= o.a")]
    [InlineData("SELECT d.n FROM items d WHERE d.a >= o.a AND d.n > 95")]
    [InlineData("SELECT DISTINCT d.k FROM items d WHERE d.a = o.a")]
    [InlineData("SELECT DISTINCT d.k FROM items d WHERE d.a >= o.a OFFSET 2")]
    [InlineData("SELECT d.n FROM items d WHERE d.a = o.a ORDER BY d.n DESC")]
    [InlineData("SELECT d.n FROM items d WHERE d.a = o.a ORDER BY d.a")]
    [InlineData("SELECT d.n FROM items d WHERE d.a = o.a ORDER BY META(d).id DESC LIMIT 1")]
    [InlineData("SELECT d.n FROM items d WHERE d.a = o.a LIMIT 0")]
    [InlineData("SELECT d.n FROM items d WHERE d.a = o.a LIMIT 2 OFFSET 9")]
    [InlineData("SELECT d.n FROM items d WHERE d.a = o.a LIMIT 2 OFFSET 10")]
    [InlineData("SELECT d.n FROM items d WHERE d.a >= o.a ORDER BY d.n OFFSET 30")]
    [InlineData("SELECT d.k, COUNT(*) AS c FROM items d WHERE d.a = o.a GROUP BY d.k")]
    [InlineData("SELECT d.a, COUNT(*) AS c FROM items d WHERE d.a >= o.a GROUP BY d.a HAVING d.a = 9 AND COUNT(*) = 10")]
    [InlineData("SELECT d.a, COUNT(*) AS c FROM items d WHERE d.a >= o.a GROUP BY d.a OFFSET 3")]
    [InlineData("SELECT COUNT(*) AS c FROM items d WHERE d.a = o.a")]
    [InlineData("SELECT COUNT(*) AS c FROM items d WHERE d.a = o.a HAVING COUNT(*) > 1")]
    [InlineData("SELECT ROW_NUMBER() OVER (ORDER BY d.n) AS r FROM items d WHERE d.a = o.a")]
    [InlineData("SELECT x FROM items d UNNEST d.tags AS x WHERE x = o.tag")]
    [InlineData("SELECT x FROM items d UNNEST d.tags AS x WHERE d.a = o.a AND x = 6 ORDER BY x")]
    [InlineData("SELECT d.n FROM items d WHERE ANY x IN d.tags SATISFIES x = o.tag END")]
    [InlineData("SELECT d.n FROM items d WHERE ANY x IN d.tags SATISFIES x > o.a END AND d.n > 90")]
    [InlineData("SELECT d.n FROM items d JOIN owners p ON META(p).id = d.s WHERE d.a = o.a")]
    [InlineData("SELECT d.n FROM items d LEFT JOIN owners p ON META(p).id = d.s WHERE d.a = o.a")]
    [InlineData("SELECT y.n FROM (SELECT d.n FROM items d WHERE d.a = o.a ORDER BY d.n) AS y WHERE y.n > 20")]
    [InlineData("SELECT RAW x FROM o.list AS x")]
    [InlineData("SELECT RAW x FROM [NULL, 1] AS x WHERE x IS NULL")]
    [InlineData("SELECT d.n FROM items d WHERE d.a = o.a UNION SELECT d.n FROM items d WHERE d.a = o.n")]
    [InlineData("SELECT d.n FROM items d WHERE d.a = o.a INTERSECT SELECT d.n FROM items d WHERE d.a = o.n")]
    [InlineData("SELECT d.n FROM items d WHERE d.a = o.a AND NOT EXISTS (SELECT e.n FROM items e WHERE e.a = d.a AND e.n > d.n)")]
    [InlineData("SELECT d.n FROM items d WHERE SEARCH(d.w, 'red') AND d.a = o.a")]
    [InlineData("SELECT d.n FROM items d WHERE SEARCH(d.w, 'red') AND d.a >= o.a ORDER BY SEARCH_SCORE(d) DESC")]
    [InlineData("SELECT d.n FROM items d WHERE d.a = o.a ORDER BY PLANAR_DISTANCE(d.p, [1,1]) LIMIT 3")]
    [InlineData("SELECT d.n FROM items d WHERE PLANAR_WITHIN_CIRCLE(d.p, [3,3], 1) AND d.a = o.a")]
    [InlineData("SELECT c.COLLECTION_NAME FROM COHESION_SCHEMA.COLLECTIONS AS c WHERE c.COLLECTION_NAME = o.s")]
    public async Task Execute_Subquery_ShouldAnswerForItsArrayAsync(string subquery)
    {
        await using var fixture = await CreateAsync();
        await fixture.ExecuteAsync("CREATE INDEX by_w ON items (w) USING FTS");
        var expected = (await fixture.RowsAsync($"SELECT RAW ({subquery}) FROM owners o")).Select(array => array != "[]").ToList();

        (await fixture.RowsAsync($"SELECT RAW EXISTS ({subquery}) FROM owners o")).ShouldBe(expected.Select(some => some.ToString()));
        (await fixture.RowsAsync($"SELECT RAW NOT EXISTS ({subquery}) FROM owners o")).ShouldBe(expected.Select(some => (!some).ToString()));
        (await fixture.RowsAsync($"SELECT RAW COUNT(*) FROM owners o WHERE EXISTS ({subquery})")).ShouldBe([expected.Count(some => some).ToString()]);
        (await fixture.RowsAsync($"SELECT RAW CASE WHEN EXISTS ({subquery}) THEN 1 ELSE 0 END FROM owners o")).ShouldBe(expected.Select(some => some ? "1" : "0"));
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - EXISTS: the first row ends the subquery")]
    [InlineData("SELECT d.n FROM items d", 1, 0)]
    [InlineData("SELECT DISTINCT d.n FROM items d", 1, 0)]
    [InlineData("SELECT d.n FROM items d ORDER BY d.k DESC, d.n", 1, 0)]
    [InlineData("SELECT 1 FROM items d ORDER BY d.k DESC", 0, 0)]
    [InlineData("SELECT d.n FROM items d LIMIT 7", 1, 0)]
    [InlineData("SELECT d.n FROM items d LIMIT 0", 0, 0)]
    [InlineData("SELECT d.n FROM items d OFFSET 4", 5, 0)]
    [InlineData("SELECT d.n FROM items d WHERE d.k = 3", 4, 0)]
    [InlineData("SELECT d.n FROM items d WHERE d.a = 3", 1, 1)]
    [InlineData("SELECT d.n FROM items d WHERE d.a = 3 OFFSET 2", 3, 0)]
    [InlineData("SELECT d.n FROM items d WHERE d.a = 3 AND d.n > 40", 5, 5)]
    [InlineData("SELECT d.n FROM items d WHERE d.a = 3 AND META(d).id > '0040'", 1, 0)]
    [InlineData("SELECT d.n FROM items d WHERE d.a >= 2 ORDER BY d.n DESC", 1, 1)]
    [InlineData("SELECT d.n FROM items d WHERE d.a >= 2 ORDER BY d.a DESC LIMIT 5", 1, 1)]
    [InlineData("SELECT d.n FROM items d WHERE d.a = 77", 0, 0)]
    [InlineData("SELECT d.n FROM items d WHERE d.s LIKE 's%'", 1, 1)]
    [InlineData("SELECT d.n FROM items d WHERE ANY x IN d.tags SATISFIES x = 't3' END", 1, 1)]
    [InlineData("SELECT d.n FROM items d ORDER BY PLANAR_DISTANCE(d.p, [9,9]) LIMIT 3", 1, 0)]
    [InlineData("SELECT x FROM items d UNNEST d.tags AS x", 1, 0)]
    [InlineData("SELECT d.n FROM items d JOIN owners p ON META(p).id = '0001'", 2, 0)]
    [InlineData("SELECT y.n FROM (SELECT d.n FROM items d) AS y", 1, 0)]
    [InlineData("SELECT d.k, COUNT(d.n) AS c FROM items d GROUP BY d.k", count, 0)]
    [InlineData("SELECT COUNT(d.n) AS c FROM items d", count, 0)]
    [InlineData("SELECT SUM(d.n) OVER () AS s FROM items d", count, 0)]
    public async Task Execute_FirstRow_ShouldEndTheSubqueryAsync(string subquery, int documentsRead, int entriesRead)
    {
        await using var fixture = await CreateAsync();

        await fixture.RowsAsync($"SELECT RAW EXISTS ({subquery}) FROM [1, 2] AS o");

        fixture.Session.LastQueryDocumentsRead.ShouldBe(documentsRead);
        fixture.Session.LastQueryIndexEntriesRead.ShouldBe(entriesRead);
        fixture.Session.LastQuerySubqueriesExecuted.ShouldBe(1);
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - EXISTS: each outer document reads up to its first match")]
    [InlineData("d.a = o.a", 1 + 1 + count, "0,7")]
    [InlineData("d.a > o.a", 1 + 1 + 1 + count, "0,6,7")]
    [InlineData("d.s = o.s AND d.n > 20", 3 + count, "0")]
    [InlineData("ANY x IN d.tags SATISFIES x = o.tag END", 1 + 1 + count, "0,7")]
    [InlineData("META(d).id = o.ref", 1 + 1, "0,7")]
    [InlineData("d.n = o.n", 1 + 2 + 3 + 4 + 5 + 6 + 7 + 8, "0,1,2,3,4,5,6,7")]
    public async Task Execute_OuterDocument_ShouldReadUpToItsFirstMatchAsync(string predicate, int documentsRead, string owners)
    {
        await using var fixture = await CreateAsync();

        string.Join(',', await fixture.RowsAsync($"SELECT RAW o.n FROM owners o WHERE EXISTS (SELECT d.n FROM items d WHERE {predicate})")).ShouldBe(owners);

        // The owner with an array or an object reads the collection, because an index does not find such a value.
        fixture.Session.LastQueryDocumentsRead.ShouldBe(8 + documentsRead);
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - EXISTS: only an error before the first row counts")]
    [InlineData("SELECT 1 / (d.n - 0) AS x FROM items d", "CD02006")]
    [InlineData("SELECT 1 / (d.n - 1) AS x FROM items d", null)]
    [InlineData("SELECT d.n FROM items d WHERE 1 / (d.n - 2) < 9 AND d.n > 3", "CD02006")]
    [InlineData("SELECT d.n FROM items d WHERE 1 / (d.n - 2) < 9 AND d.n > 0", null)]
    [InlineData("SELECT d.n FROM items d ORDER BY 1 / (d.n - 0)", null)]
    [InlineData("SELECT d.n FROM items d WHERE d.a = 3 ORDER BY 1 / (d.n - 3)", null)]
    [InlineData("SELECT DISTINCT 1 / (d.n - 5) AS x FROM items d", null)]
    [InlineData("SELECT 1 / (d.a - 5) AS x FROM items d GROUP BY d.a", null)]
    [InlineData("SELECT c.COLLECTION_NAME FROM COHESION_SCHEMA.COLLECTIONS AS c ORDER BY 1 / (LENGTH(c.COLLECTION_NAME) - 5)", null)]
    [InlineData("SELECT d.a FROM items d GROUP BY d.a HAVING 1 / (d.a - 5) > 7", "CD02006")]
    [InlineData("SELECT 1 / (d.n - 5) AS x FROM items d UNION ALL SELECT 1 AS x FROM items d", "CD02006")]
    [InlineData("SELECT SUM(d.n) OVER (ORDER BY 1 / (d.n - 5)) AS s FROM items d", "CD02006")]
    public async Task Execute_ErrorOfALaterRow_ShouldNotBeReachedAsync(string subquery, string? code)
    {
        await using var fixture = await CreateAsync();
        string query = $"SELECT RAW EXISTS ({subquery}) FROM [1] AS o";
        if (code is null) { (await fixture.RowsAsync(query)).ShouldBe(["True"]); return; }

        var error = await Should.ThrowAsync<DatabaseException>(() => fixture.RowsAsync(query));

        error.Diagnostics[0].Code.ShouldBe(code);
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - EXISTS: a result that does not fit in the memory of the statement is not collected")]
    [InlineData("SELECT RAW d FROM items d")]
    [InlineData("SELECT RAW d FROM items d WHERE d.a >= 0")]
    [InlineData("SELECT RAW d FROM items d ORDER BY d.pad")]
    [InlineData("SELECT DISTINCT RAW d.pad FROM items d")]
    public async Task Execute_LargeResult_ShouldNotBeCollectedAsync(string subquery)
    {
        await using var fixture = await CreateAsync(new() { StatementMemoryBudget = 100_000 }, pad: 2_000);
        (await Should.ThrowAsync<DatabaseException>(() => fixture.RowsAsync($"SELECT RAW ({subquery}) FROM [1] AS o"))).Diagnostics[0].Code.ShouldBe("CD05018");

        (await fixture.RowsAsync($"SELECT RAW EXISTS ({subquery}) FROM [1] AS o")).ShouldBe(["True"]);
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - EXISTS: an index entry that is no match gives its memory back")]
    public async Task Execute_EntriesWithoutMatch_ShouldGiveTheirMemoryBackAsync()
    {
        await using var fixture = await CreateAsync(new() { StatementMemoryBudget = 20_000 });

        (await fixture.RowsAsync("SELECT RAW EXISTS (SELECT d.n FROM items d WHERE d.a >= 0 AND d.n < 0) FROM [1] AS o")).ShouldBe(["False"]);

        // Without memory for the next entry the select would begin again and read the collection.
        fixture.Session.LastQueryIndexEntriesRead.ShouldBe(count);
        fixture.Session.LastQueryDocumentsRead.ShouldBe(count);
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - EXISTS: the place of a match in the order of the ids does not count against an index")]
    public async Task Execute_ManyMatches_ShouldStillReadTheIndexAsync()
    {
        await using var fixture = await CreateAsync();
        await fixture.ExecuteAsync("CREATE INDEX by_k ON items (k)");

        (await fixture.RowsAsync("SELECT RAW o.n FROM owners o WHERE EXISTS (SELECT d.n FROM items d WHERE d.k = o.n OFFSET 2)")).ShouldBe(["0", "1", "2", "3", "4"]);

        // Five owners have 20 matches each and need the third one.
        fixture.Session.LastQueryDocumentsRead.ShouldBe(8 + 5 * 3);
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - EXISTS: an array index tests each document once")]
    [InlineData("ANY x IN d.more SATISFIES x >= 0 END", count, 0)]
    [InlineData("ANY x IN d.more SATISFIES x = 8 END", 3, 3)]
    [InlineData("d.k = 3 AND ANY x IN d.more SATISFIES x >= 0 END", count / 5, 0)]
    [InlineData("d.k = 3 AND ANY x IN d.more SATISFIES x = 8 END", 1, 1)]
    public async Task Execute_ArrayIndex_ShouldTestEachDocumentOnceAsync(string predicate, int documentsRead, int entriesRead)
    {
        await using var fixture = await CreateAsync();
        await fixture.ExecuteAsync("CREATE INDEX by_k_more ON items (k, DISTINCT ARRAY x FOR x IN more END)");

        (await fixture.RowsAsync($"SELECT RAW EXISTS (SELECT d.n FROM items d WHERE {predicate} AND d.n < 0) FROM [1] AS o")).ShouldBe(["False"]);

        fixture.Session.LastQueryDocumentsRead.ShouldBe(documentsRead);
        fixture.Session.LastQueryIndexEntriesRead.ShouldBe(entriesRead);
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - EXISTS: a transaction sees its own writes and an old snapshot its documents")]
    public async Task Execute_OpenTransaction_ShouldSeeItsSnapshotAsync()
    {
        await using var fixture = await CreateAsync();
        await using var other = await fixture.Database.CreateSessionAsync(CancellationToken.None);
        const string query = "SELECT RAW o.n FROM owners o WHERE EXISTS (SELECT d.n FROM items d WHERE d.a = o.a)";
        await using var old = await other.BeginTransactionAsync(IsolationLevel.Snapshot, CancellationToken.None);
        (await fixture.RowsAsync(query, session: other)).ShouldBe(["0", "7"]);
        await using var transaction = await fixture.Session.BeginTransactionAsync(cancellationToken: CancellationToken.None);
        await fixture.ExecuteAsync("DELETE FROM items AS d WHERE d.a = 3 AND d.n < 50");
        await fixture.ExecuteAsync("UPDATE items AS d SET d.a = 30 WHERE d.a = 3");

        (await fixture.RowsAsync(query)).ShouldBe(["1", "7"]);
        (await fixture.RowsAsync(query, session: other)).ShouldBe(["0", "7"]);
        await transaction.CommitAsync(CancellationToken.None);

        (await fixture.RowsAsync(query, session: other)).ShouldBe(["0", "7"]);
        await old.RollbackAsync(CancellationToken.None);
        (await fixture.RowsAsync(query, session: other)).ShouldBe(["1", "7"]);
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - EXISTS: a write finds the same documents")]
    [InlineData("DELETE FROM owners AS o WHERE NOT EXISTS (SELECT d.n FROM items d WHERE d.a = o.a)", 6)]
    [InlineData("UPDATE owners AS o SET o.x = EXISTS (SELECT d.n FROM items d WHERE d.a = o.a) WHERE EXISTS (SELECT d.n FROM items d WHERE d.a >= o.a)", 3)]
    [InlineData("DELETE FROM items AS i WHERE EXISTS (SELECT d.n FROM items d WHERE d.a = i.a AND d.n < i.n ORDER BY d.n)", 90)]
    [InlineData("INSERT INTO owners (KEY k, VALUE v) SELECT 'x' || META(i).id AS k, i AS v FROM items i WHERE EXISTS (SELECT d.n FROM items d WHERE d.a = i.a AND d.n < i.n)", 90)]
    [InlineData("MERGE INTO owners t USING items AS s ON KEY 'x' || META(s).id WHEN NOT MATCHED THEN INSERT {'n':s.n} WHERE EXISTS (SELECT d.n FROM items d WHERE d.a = s.a AND d.n < s.n)", 90)]
    public async Task Execute_Write_ShouldFindTheSameDocumentsAsync(string statement, int affected)
    {
        await using var fixture = await CreateAsync();

        (await fixture.ExecuteAsync(statement)).ShouldBe(affected);
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - EXISTS: EXPLAIN says that any row will do")]
    [InlineData("SELECT d.n FROM items d", "limit=1; offset=0; row=any", "CollectionScan")]
    [InlineData("SELECT d.n FROM items d WHERE d.a = 3", "limit=1; offset=0; row=any", "IndexSeek")]
    [InlineData("SELECT d.n FROM items d WHERE d.a = 3 ORDER BY d.n LIMIT 9 OFFSET 2", "limit=1; offset=2; row=any", "IndexSeek")]
    [InlineData("SELECT d.n FROM items d WHERE d.a = 3 LIMIT 0", "limit=0; offset=0; row=any", "IndexSeek")]
    [InlineData("SELECT COUNT(*) AS c FROM items d WHERE d.a = 3", "limit=1; offset=0", "IndexSeek")]
    [InlineData("SELECT d.n FROM items d ORDER BY PLANAR_DISTANCE(d.p, [9,9])", "limit=1; offset=0; row=any", "CollectionScan")]
    [InlineData("SELECT d.n FROM items d ORDER BY GEO_DISTANCE(d.p, {'type':'Point','coordinates':[9,9]})", "limit=1; offset=0; row=any", "CollectionScan")]
    [InlineData("SELECT RAW x FROM o.list AS x ORDER BY x", "limit=1; offset=0; row=any", "ExpressionSource")]
    public async Task Explain_Exists_ShouldSayThatAnyRowWillDoAsync(string subquery, string page, string access)
    {
        await using var fixture = await CreateAsync();

        var nodes = await fixture.ExplainAsync($"SELECT RAW o.n FROM owners o WHERE EXISTS ({subquery})");

        var select = nodes.Last(node => node.Operator == "Select");
        select.Detail.ShouldNotBeNull().ShouldContain(page);
        select.Detail.Contains("row=any").ShouldBe(page.Contains("row=any"));
        nodes[^1].Operator.ShouldBe(access);
        nodes.Skip(select.NodeId).ShouldNotContain(node => node.Operator.StartsWith("Exact"));
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - EXISTS: a repeated statement reads its page and its first row again")]
    public async Task Execute_RepeatedText_ShouldReadThePageOfEachRunAsync()
    {
        await using var fixture = await CreateAsync();
        const string query = "SELECT RAW EXISTS (SELECT d.n FROM items d WHERE d.k = 3 ORDER BY d.n LIMIT $limit OFFSET $offset) FROM [1] AS o";

        foreach (var (limit, offset, some, documentsRead) in new[] { (5, 0, true, 4), (0, 0, false, 0), (1, 1, true, 9), (7, 20, false, count), (1, 0, true, 4) })
        {
            (await fixture.RowsAsync(query, new Dictionary<string, object?> { ["limit"] = limit, ["offset"] = offset })).ShouldBe([some.ToString()]);
            fixture.Session.LastQueryDocumentsRead.ShouldBe(documentsRead, $"LIMIT {limit} OFFSET {offset}");
        }
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - EXISTS: the same subquery elsewhere still returns all rows")]
    public async Task Execute_SameTextElsewhere_ShouldReturnAllRowsAsync()
    {
        await using var fixture = await CreateAsync();
        const string subquery = "(SELECT RAW d.n FROM items d WHERE d.a = o.a AND d.n < 30)";

        (await fixture.RowsAsync($"SELECT RAW {subquery} FROM owners o WHERE EXISTS {subquery} ORDER BY EXISTS {subquery}, {subquery}"))
            .ShouldBe(["[3,13,23]", "[5,15,25]"]);
        (await fixture.RowsAsync($"SELECT EXISTS y.x AS e, y.x AS x FROM (SELECT {subquery} AS x FROM owners o WHERE o.n < 2) AS y")).ShouldBe(["True [3,13,23]", "False []"]);
    }

    private static async Task<DocumentAccessFixture> CreateAsync(DocumentDatabaseEngineOptions? options = null, int pad = 1)
    {
        var fixture = await DocumentAccessFixture.CreateAsync(options);
        await fixture.FillAsync(count, n => $"{{\"n\":{n},\"a\":{n % 10},\"s\":\"s{n % 10}\",\"k\":{n % 5},\"x\":null,\"tags\":[\"t{n % 10}\",{n % 7}]," +
            $"\"more\":[{n},{n + 1},{n + 2}],\"p\":[{n % 10},{n % 10}],\"w\":\"{(n % 3 == 0 ? "red" : "blue")}\",\"pad\":\"{n}{new string('x', pad)}\"}}");
        var owners = await fixture.Session.CreateCollectionAsync("owners", CancellationToken.None);
        string[] documents =
        [
            """{"n":0,"a":3,"s":"s3","tag":"t3","ref":"0003","list":[3,null]}""",
            """{"n":1,"a":30,"s":"items","tag":"none","ref":"nobody","list":[]}""",
            """{"n":2,"a":null,"s":null,"tag":null,"ref":null,"list":null}""",
            """{"n":3}""",
            """{"n":4,"a":{"x":1},"s":["s3"],"tag":["t3"],"ref":["0003"],"list":7}""",
            """{"n":5,"a":"3","s":3,"tag":"3","ref":3,"list":[null]}""",
            """{"n":6,"a":-1,"s":"","tag":"","ref":"","list":[[]]}""",
            """{"n":7,"a":5.0,"s":"S3","tag":"t5","ref":"0005","list":[1]}""",
        ];
        await fixture.FillAsync(owners, documents.Length, n => documents[n]);
        await fixture.ExecuteAsync("CREATE INDEX by_a ON items (a)");
        await fixture.ExecuteAsync("CREATE INDEX by_s ON items (s)");
        await fixture.ExecuteAsync("CREATE INDEX by_tag ON items (DISTINCT ARRAY x FOR x IN tags END)");
        await fixture.ExecuteAsync("CREATE INDEX by_more ON items (DISTINCT ARRAY x FOR x IN more END)");
        await fixture.ExecuteAsync("CREATE INDEX by_p ON items (p) USING PLANAR");
        return fixture;
    }
}
