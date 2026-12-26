using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Documents.Tests.TestObjects;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Documents.Tests;

/// <summary>
/// A subquery that compares with the document around it chooses its access for each such document. Every
/// statement also runs with a condition in a form that no access serves, and gives the same rows.
/// </summary>
public sealed class DocumentOuterValueAccessTests
{
    private const int count = 100;

    private static readonly string[] _owners =
    [
        """{"n":0,"ref":"0003","a":3,"s":"s3","p":"s3%","tag":"t3","ids":["0003","0005","9999"],"lo":3,"hi":4,"list":[3,4,null]}""",
        """{"n":1,"ref":"nobody","a":30,"s":"none","p":"none_","tag":"none","ids":["nobody"],"lo":30,"hi":40,"list":[30]}""",
        """{"n":2,"ref":null,"a":null,"s":null,"p":null,"tag":null,"ids":null,"lo":null,"hi":null,"list":null}""",
        """{"n":3}""",
        """{"n":4,"ref":["0003"],"a":{"x":1},"s":["s3"],"p":["s3%"],"tag":["t3"],"ids":{"a":"0003"},"lo":[3],"hi":{"x":4},"list":7}""",
        """{"n":5,"ref":3,"a":"3","s":3,"p":3,"tag":3,"ids":"0003","lo":"3","hi":"4","list":"3"}""",
        """{"n":6,"ref":"","a":true,"s":"","p":"%","tag":"","ids":[],"lo":5.0,"hi":5.00,"list":[[3],{"x":1},3.0]}""",
        """{"n":7,"ref":"0005","a":5.0,"s":"S3","p":"_3","tag":"t5","ids":[null,"0005","0005",[1]],"lo":9,"hi":1,"list":[null]}""",
    ];

    [Theory(DisplayName = "Cohesion Test [Documents] - Outer values: a comparison with the outer document reads only what can match")]
    [InlineData("META(d).id = o.ref", 2)]
    [InlineData("o.ref = META(d).id", 2)]
    [InlineData("META(d).id = META(o).id", 8)]
    [InlineData("META(o).id = META(d).id AND d.n < 3", 8)]
    [InlineData("META(d).id IN o.ids", 3)]
    [InlineData("META(d).id IN [o.ref, '0007']", 10)]
    [InlineData("META(d).id >= '0098' AND META(d).id > o.ref", 16)]
    [InlineData("META(d).id BETWEEN o.ref AND '0004'", 40)]
    [InlineData("META(d).id < o.ref", 308)]
    [InlineData("d.a = o.a", 120)]
    [InlineData("o.a = d.a", 120)]
    [InlineData("d.a IN o.list", 120)]
    [InlineData("d.a IN [o.a, o.lo, 7]", 210)]
    [InlineData("d.a > o.lo AND d.a <= o.hi", 110)]
    [InlineData("d.a BETWEEN o.lo AND o.hi", 130)]
    [InlineData("d.a BETWEEN 3 AND o.hi", 350)]
    [InlineData("d.a BETWEEN o.lo AND 4", 120)]
    [InlineData("d.s LIKE o.p", 210)]
    [InlineData("d.s LIKE (o.s || '%')", 800)]
    [InlineData("d.k = 2 AND d.t = o.s", 20)]
    [InlineData("d.t = o.s AND d.k = o.a", 110)]
    [InlineData("ANY x IN d.tags SATISFIES x = o.tag END", 134)]
    [InlineData("ANY x IN d.tags SATISFIES x IN [o.tag, 't9'] END", 203)]
    [InlineData("d.a = o.a AND META(d).id = o.ref", 2)]
    [InlineData("d.a = CASE WHEN o.a = 3 THEN 4 ELSE o.a END", 120)]
    public async Task Execute_ComparisonWithTheOuterDocument_ShouldReadOnlyMatchesAsync(string predicate, int documentsRead)
    {
        await using var fixture = await CreateAsync();
        // Each form needs a field of the documents, so none is answered from the ids alone.
        foreach (string form in new[]
        {
            "SELECT o.n, (SELECT META(d).id AS i, d.n FROM items d WHERE {0}) AS found FROM owners o",
            "SELECT RAW o.n FROM owners o WHERE EXISTS (SELECT d.n FROM items d WHERE {0})",
            "SELECT RAW o.n FROM owners o WHERE 10 IN (SELECT RAW COUNT(d.n) FROM items d WHERE {0})",
            "SELECT o.n, (SELECT RAW d.n FROM items d WHERE {0} ORDER BY d.n DESC LIMIT 2) AS last FROM owners o",
            "SELECT o.n, (SELECT RAW d.n FROM items d WHERE {0} LIMIT 2 OFFSET 1) AS second FROM owners o",
            "SELECT o.n, (SELECT d.k, SUM(d.n) AS s FROM items d WHERE {0} GROUP BY d.k) AS groups FROM owners o",
            "SELECT RAW o.n FROM owners o WHERE '0005' IN (SELECT RAW x.i FROM (SELECT META(d).id AS i, d.n FROM items d WHERE {0}) AS x)",
        })
        {
            var expected = await fixture.RowsAsync(form.Replace("{0}", $"({predicate}) OR FALSE"));
            // A page without an order ends early, and so does EXISTS.
            bool endsEarly = form.Contains("OFFSET") || form.Contains("EXISTS");
            if (!endsEarly) { fixture.Session.LastQueryDocumentsRead.ShouldBe(_owners.Length * (count + 1)); }

            var rows = await fixture.RowsAsync(form.Replace("{0}", predicate));

            rows.ShouldBe(expected, customMessage: form);
            long read = fixture.Session.LastQueryDocumentsRead - _owners.Length;
            (endsEarly ? read <= documentsRead : read == documentsRead).ShouldBeTrue($"{read} documents: {form}");
        }
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - Outer values: every kind of outer name supplies a value")]
    [InlineData("SELECT o.n, u, (SELECT RAW d.n FROM items d WHERE META(d).id = u) AS x FROM owners o UNNEST o.ids AS u", 12)]
    [InlineData("SELECT o.n, ARRAY (SELECT RAW d.n FROM items d WHERE META(d).id = x) FOR x IN o.ids END AS x FROM owners o", 12)]
    [InlineData("SELECT o.n FROM owners o WHERE ANY x IN o.ids SATISFIES EXISTS (SELECT d.n FROM items d WHERE META(d).id = x) END", 10)]
    [InlineData("SELECT o.n, p.n AS p, (SELECT RAW d.n FROM items d WHERE META(d).id = p.ref AND d.a = o.a) AS x FROM owners o JOIN owners p ON META(p).id = META(o).id", 18)]
    [InlineData("SELECT k, (SELECT RAW d.n FROM items d WHERE META(d).id = k) AS x FROM owners o GROUP BY o.ref AS k", 10)]
    [InlineData("SELECT o.n, (SELECT RAW (SELECT RAW e.n FROM items e WHERE e.a = d.a AND META(e).id = o.ref) FROM items d WHERE META(d).id = META(o).id) AS x FROM owners o", 18)]
    [InlineData("SELECT x.n, x.y FROM owners o UNNEST (SELECT d.n, o.n AS y FROM items d WHERE META(d).id IN o.ids) AS x", 11)]
    [InlineData("SELECT o.n, (SELECT RAW d.n FROM items d WHERE META(d).id = o.ref UNION ALL SELECT RAW d.n FROM items d WHERE META(d).id = META(o).id) AS x FROM owners o", 18)]
    [InlineData("SELECT o.n FROM owners o ORDER BY (SELECT RAW d.n FROM items d WHERE META(d).id = o.ref), o.n", 10)]
    [InlineData("SELECT o.ref AS z, o.n FROM owners o ORDER BY (SELECT RAW d.n FROM items d WHERE META(d).id = z), o.n", 10)]
    [InlineData("SELECT k, COUNT(*) AS c FROM owners o GROUP BY o.ref AS k HAVING EXISTS (SELECT d.n FROM items d WHERE META(d).id = k)", 10)]
    [InlineData("SELECT k, (SELECT RAW d.n FROM items d WHERE META(d).id = g[0].o.ref) AS x FROM owners o GROUP BY o.n AS k GROUP AS g", 10)]
    [InlineData("UPDATE owners AS o SET o.ref = '0007' RETURNING o.n, (SELECT RAW d.n FROM items d WHERE META(d).id = o.ref) AS x", 16)]
    [InlineData("SELECT owners.n, (SELECT RAW items.n FROM items WHERE META(items).id = owners.ref) AS x FROM owners", 10)]
    [InlineData("SELECT o.n, ids, (SELECT RAW d.n FROM items d WHERE META(d).id = ids) AS x FROM owners o UNNEST o.ids", 12)]
    [InlineData("SELECT o.n, FIRST (SELECT RAW d.n FROM items d WHERE META(d).id = x) FOR x IN o.ids WHEN x IS NOT NULL END AS x FROM owners o", 10)]
    public async Task Execute_OuterName_ShouldSupplyTheValueAsync(string query, int documentsRead)
    {
        await using var fixture = await CreateAsync();
        var expected = await fixture.RowsAsync(query.Replace("WHERE META(", "WHERE FALSE OR META(").Replace("WHERE e.a", "WHERE FALSE OR e.a"));
        fixture.Session.LastQueryDocumentsRead.ShouldBeGreaterThan(2 * count);

        var rows = await fixture.RowsAsync(query);

        rows.ShouldBe(expected);
        fixture.Session.LastQueryDocumentsRead.ShouldBe(documentsRead);
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - Outer values: a name of the subquery hides the outer name")]
    [InlineData("SELECT RAW (SELECT RAW d.n FROM items d WHERE d.n < o.lo AND ANY o IN d.tags SATISFIES o = o END) FROM owners o WHERE o.n = 0", "[0,1,2]")]
    [InlineData("SELECT RAW (SELECT RAW COUNT(*) FROM items d UNNEST d.tags AS o WHERE d.a = 3 AND o = 't3') FROM owners o WHERE o.a = 3", "[10]")]
    [InlineData("SELECT RAW (SELECT RAW COUNT(*) FROM items o WHERE o.a = 3 AND o.a = o.a) FROM owners o WHERE o.n = 0", "[10]")]
    [InlineData("SELECT RAW (SELECT RAW COUNT(*) FROM items d UNNEST o.ids AS o WHERE META(d).id = '0003' AND d.s = o) FROM owners o WHERE o.n = 0", "[0]")]
    [InlineData("SELECT RAW (SELECT RAW COUNT(*) FROM items d UNNEST o.list AS o WHERE d.a = o) FROM owners o WHERE o.n = 0", "[20]")]
    [InlineData("SELECT RAW (SELECT RAW COUNT(*) FROM items d WHERE d.a = o.a AND d.s != x AND ANY x IN d.tags SATISFIES x = x END) FROM owners o UNNEST ['none'] AS x WHERE o.n = 0", "[10]")]
    [InlineData("SELECT RAW (SELECT RAW COUNT(*) FROM items d UNNEST [d.s, x] AS x WHERE d.a = o.a AND d.s = x) FROM owners o UNNEST ['none'] AS x WHERE o.n = 0", "[10]")]
    [InlineData("SELECT RAW (SELECT RAW COUNT(*) FROM items d WHERE d.a = o.a AND d.k IN d.tags) FROM [{'a':3,'d':{'tags':[1000]}}] AS o", "[2]")]
    [InlineData("SELECT RAW (SELECT RAW COUNT(*) FROM items d WHERE d.a = o.a AND d.k IN [d.k, 1000]) FROM [{'a':3,'d':{'k':1000}}] AS o", "[10]")]
    [InlineData("SELECT RAW (SELECT RAW COUNT(*) FROM items d WHERE d.a = o.a AND d.k IN (d.k, 1000)) FROM [{'a':3,'d':{'k':1000}}] AS o", "[10]")]
    [InlineData("SELECT RAW (SELECT RAW COUNT(*) FROM items d WHERE d.a = o.a AND d.s LIKE 's3%' ESCAPE CASE WHEN d.n >= 0 THEN '!' ELSE '3' END) FROM [{'a':3,'d':{'n':-1}}] AS o", "[10]")]
    [InlineData("SELECT RAW (SELECT RAW d.n FROM items d WHERE d.n < 15 AND d.a = o.a AND ANY o IN d.pairs SATISFIES (ANY x IN o.b SATISFIES x = o.k END) END) FROM owners o WHERE o.n = 0", "[3,13]")]
    [InlineData("SELECT RAW (SELECT RAW d.n FROM items d WHERE d.n < 15 AND d.a = o.a AND ANY o IN d.pairs SATISFIES (ANY x IN o.b SATISFIES x IN o.b END) END) FROM owners o WHERE o.n = 0", "[3,13]")]
    public async Task Execute_HiddenName_ShouldBeTheOwnOneAsync(string query, string expected)
    {
        await using var fixture = await CreateAsync();

        (await fixture.RowsAsync(query)).ShouldBe([expected]);
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - Outer values: an error of the outer value stays the error of the condition")]
    [InlineData("d.a = 1 / o.n", "CD02006")]
    [InlineData("d.a IN [1 / o.n]", "CD02006")]
    [InlineData("d.a BETWEEN 1 / o.n AND 9", "CD02006")]
    [InlineData("d.a = -o.ref", "CD02008")]
    [InlineData("d.s LIKE o.bad", "CD02013")]
    [InlineData("d.s LIKE o.none ESCAPE 1 / o.n", "CD02006")]
    [InlineData("d.a = o.a AND 1 / (d.n - 3) = o.none", "CD02006")]
    [InlineData("d.n < 0 AND d.a = 1 / o.n", null)]
    public async Task Execute_ErrorOfTheOuterValue_ShouldBeRaisedByTheConditionAsync(string predicate, string? code)
    {
        await using var fixture = await CreateAsync();
        await fixture.ExecuteAsync("UPDATE owners AS o SET o.bad = 's\\' WHERE o.n = 0");
        foreach (string condition in new[] { predicate, $"({predicate}) OR FALSE" })
        {
            string query = $"SELECT RAW (SELECT RAW d.n FROM items d WHERE {condition}) FROM owners o WHERE o.n = 0";
            if (code is null) { (await fixture.RowsAsync(query)).ShouldBe(["[]"]); continue; }

            var error = await Should.ThrowAsync<DatabaseException>(() => fixture.RowsAsync(query));

            error.Diagnostics[0].Code.ShouldBe(code);
        }
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - Outer values: a page of a broad match still ends early")]
    public async Task Execute_BroadMatchWithALimit_ShouldEndEarlyAsync()
    {
        await using var fixture = await CreateAsync(documents: 3000);
        const string query = "SELECT RAW (SELECT RAW META(d).id FROM items d WHERE d.a >= o.n LIMIT 3) FROM owners o WHERE o.n < 3";

        (await fixture.RowsAsync(query)).ShouldBe(["[\"0000\",\"0001\",\"0002\"]", "[\"0001\",\"0002\",\"0003\"]", "[\"0002\",\"0003\",\"0004\"]"]);
        fixture.Session.LastQueryDocumentsRead.ShouldBe(_owners.Length + 3 + 4 + 5);
        fixture.Session.LastQueryIndexEntriesRead.ShouldBe(0);
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - Outer values: a write finds the same documents")]
    [InlineData("UPDATE owners AS o SET o.x = (SELECT RAW d.n FROM items d WHERE d.a = o.a) WHERE EXISTS (SELECT 1 FROM items d WHERE META(d).id = o.ref)", 2)]
    [InlineData("DELETE FROM owners AS o WHERE EXISTS (SELECT 1 FROM items d WHERE META(d).id IN o.ids)", 2)]
    [InlineData("UPDATE items AS i SET i.x = (SELECT RAW e.n FROM items e WHERE e.a = i.a AND META(e).id != META(i).id) WHERE i.n < 20", 20)]
    [InlineData("INSERT INTO owners (KEY k, VALUE v) SELECT 'new' || META(o).id AS k, {'x':(SELECT RAW d.n FROM items d WHERE d.a = o.a)} AS v FROM owners o", 8)]
    [InlineData("MERGE INTO items AS i USING owners AS o ON META(i).id = o.ref WHEN MATCHED THEN UPDATE SET i.x = (SELECT RAW d.n FROM items d WHERE d.a = o.a)", 2)]
    public async Task Execute_Write_ShouldFindTheSameDocumentsAsync(string statement, long affected)
    {
        var results = new List<List<string>>();
        foreach (bool indexed in new[] { false, true })
        {
            await using var fixture = await CreateAsync(indexed: indexed);
            string form = indexed ? statement : statement.Replace("WHERE META(d)", "WHERE FALSE OR META(d)").Replace("WHERE d.a", "WHERE FALSE OR d.a").Replace("WHERE e.a", "WHERE FALSE OR e.a");

            (await fixture.ExecuteAsync(form)).ShouldBe(affected);

            results.Add([.. await fixture.RowsAsync("SELECT META(o).id AS i, o AS o FROM owners o"), .. await fixture.RowsAsync("SELECT META(o).id AS i, o AS o FROM items o")]);
        }

        results[1].ShouldBe(results[0]);
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - Outer values: a transaction sees its own writes and an old snapshot its documents")]
    public async Task Execute_OpenTransaction_ShouldSeeItsSnapshotAsync()
    {
        await using var fixture = await CreateAsync();
        await using var other = await fixture.Database.CreateSessionAsync(CancellationToken.None);
        const string query = "SELECT RAW (SELECT RAW META(d).id FROM items d WHERE {0} ORDER BY META(d).id) FROM owners o WHERE o.n = 0";
        string byIndex = query.Replace("{0}", "d.a = o.a AND d.n < 25"), byId = query.Replace("{0}", "META(d).id = o.ref");
        await using var old = await other.BeginTransactionAsync(IsolationLevel.Snapshot, CancellationToken.None);
        (await fixture.RowsAsync(byIndex, session: other)).ShouldBe(["[\"0003\",\"0013\",\"0023\"]"]);
        await using var transaction = await fixture.Session.BeginTransactionAsync(cancellationToken: CancellationToken.None);
        await fixture.ExecuteAsync("UPDATE items AS d SET d.a = 3 WHERE META(d).id = '0004'");
        await fixture.ExecuteAsync("UPDATE items AS d SET d.a = 4 WHERE META(d).id = '0013'");
        await fixture.ExecuteAsync("DELETE FROM items AS d WHERE META(d).id = '0003'");

        (await fixture.RowsAsync(byIndex)).ShouldBe(["[\"0004\",\"0023\"]"]);
        (await fixture.RowsAsync(byId)).ShouldBe(["[]"]);
        (await fixture.RowsAsync(byIndex, session: other)).ShouldBe(["[\"0003\",\"0013\",\"0023\"]"]);
        await transaction.CommitAsync(CancellationToken.None);

        (await fixture.RowsAsync(byIndex, session: other)).ShouldBe(["[\"0003\",\"0013\",\"0023\"]"]);
        (await fixture.RowsAsync(byId, session: other)).ShouldBe(["[\"0003\"]"]);
        await old.RollbackAsync(CancellationToken.None);
        (await fixture.RowsAsync(byIndex, session: other)).ShouldBe(["[\"0004\",\"0023\"]"]);
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - Outer values: EXPLAIN says when the access is chosen")]
    [InlineData("META(d).id = o.ref", true)]
    [InlineData("d.a = o.a AND d.n > 1", true)]
    [InlineData("d.k = 3 AND d.t = o.s", true)]
    [InlineData("d.k = o.a AND d.t = 's3'", true)]
    [InlineData("d.k IN (1, 2) AND d.t = o.s", true)]
    [InlineData("d.k > 3 AND d.t = o.s", false)]
    [InlineData("d.a > 3 AND d.t = o.s", false)]
    [InlineData("d.a > 3 AND d.t IN o.list", false)]
    [InlineData("d.a = 3 AND d.s = o.s", false)]
    [InlineData("ANY x IN d.tags SATISFIES x = o.tag END", true)]
    [InlineData("ANY x IN d.tags SATISFIES x.y = o.tag END", false)]
    [InlineData("ANY x IN d.pairs SATISFIES x.a = o.a END", false)]
    [InlineData("ANY x IN d.pairs SATISFIES x.b = o.a END", false)]
    [InlineData("ANY x IN d.pairs SATISFIES x.b = o.a AND x.k > 1 END", true)]
    [InlineData("d.n = o.n", false)]
    [InlineData("d.a = o.a OR d.n = 1", false)]
    [InlineData("d.a = o.a + d.n", false)]
    [InlineData("d.a != o.a", false)]
    [InlineData("NOT (d.a = o.a)", false)]
    [InlineData("o.a = o.lo", false)]
    [InlineData("d.a = 3 AND META(d).id = '0003' AND d.s = o.s", false)]
    [InlineData("META(d).version = o.n", false)]
    public async Task Explain_OuterValue_ShouldSayThatTheAccessWaitsAsync(string predicate, bool waits)
    {
        await using var fixture = await CreateAsync();
        await fixture.ExecuteAsync("CREATE INDEX by_a_pair ON items (a, DISTINCT ARRAY x.k FOR x IN pairs END)");
        await fixture.ExecuteAsync("CREATE INDEX by_large_pair ON items (DISTINCT ARRAY x.b FOR x IN pairs WHEN x.k > 1 END)");

        var nodes = await fixture.ExplainAsync($"SELECT o.n FROM owners o WHERE EXISTS (SELECT 1 FROM items d WHERE {predicate})");

        nodes.Where(node => node.Operator == "DeferredAccess").Select(node => node.Detail)
            .ShouldBe(waits ? ["subquery_lists=0; chosen=for_each_outer_document"] : []);
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - Outer values: the list of a subquery and an outer value choose together")]
    public async Task Execute_ListAndOuterValue_ShouldBothCountAsync()
    {
        await using var fixture = await CreateAsync();
        const string query = "SELECT o.n, (SELECT RAW META(d).id FROM items d WHERE d.a IN (SELECT RAW p.a FROM owners p WHERE p.n = 0) AND {0}) AS x FROM owners o WHERE o.n < 2";

        (await fixture.RowsAsync(query.Replace("{0}", "META(d).id = o.ref"))).ShouldBe(["0 [\"0003\"]", "1 []"]);
        fixture.Session.LastQueryDocumentsRead.ShouldBe(_owners.Length * 2 + 1);
        fixture.Session.LastQuerySubqueriesExecuted.ShouldBe(3);
        (await fixture.RowsAsync(query.Replace("{0}", "d.a = o.a AND d.n < 9"))).ShouldBe(["0 [\"0003\"]", "1 []"]);
        fixture.Session.LastQueryDocumentsRead.ShouldBe(_owners.Length * 2 + 10);
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - Outer values: a value of many documents reads the collection")]
    [InlineData("d.k >= o.n", 100, 420, 1)]
    [InlineData("d.k >= o.n", 3000, 12600, 1)]
    [InlineData("d.k >= o.n LIMIT 1", 3000, 15, 0)]
    [InlineData("d.a >= o.n ORDER BY d.a LIMIT 3", 3000, 15, 0)]
    [InlineData("d.k >= o.n AND d.s LIKE o.p", 100, 10, 2)]
    [InlineData("META(d).id IN o.most", 100, 100, 0)]
    public async Task Execute_ValueOfManyDocuments_ShouldReadTheCollectionAsync(string predicate, int documents, int documentsRead, int rangesRead)
    {
        await using var fixture = await CreateAsync(documents: documents);
        await fixture.ExecuteAsync("UPDATE owners AS o SET o.most = (SELECT RAW META(d).id FROM items d WHERE d.n < 40) WHERE o.n = 0");
        string query = $"SELECT o.n, (SELECT RAW d.n FROM items d WHERE {predicate}) AS x FROM owners o WHERE {(predicate.Contains("most") ? "o.n = 0" : "o.n < 5")}";
        var expected = await fixture.RowsAsync(query.Replace("WHERE d.", "WHERE FALSE OR d.").Replace("WHERE META", "WHERE FALSE OR META"));

        long ranges = fixture.Database.Catalog.IndexRangesRead;

        (await fixture.RowsAsync(query)).ShouldBe(expected);

        (fixture.Session.LastQueryDocumentsRead - _owners.Length).ShouldBe(documentsRead);
        (fixture.Database.Catalog.IndexRangesRead - ranges).ShouldBe(rangesRead);
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - Outer values: a list with more values than there are documents reads the collection")]
    public async Task Execute_ListLongerThanTheCollection_ShouldReadTheCollectionAsync()
    {
        await using var fixture = await CreateAsync();
        await fixture.ExecuteAsync("CREATE INDEX by_n ON items (n)");
        const string query = "SELECT RAW (SELECT RAW COUNT(d.n) FROM items d WHERE d.n IN o.list) FROM [{'list':@list}] AS o";
        foreach (int length in new[] { count, count + 1 })
        {
            using var list = JsonDocument.Parse($"[{string.Join(',', Enumerable.Range(count - 1, length))}]");

            (await fixture.RowsAsync(query, new Dictionary<string, object?> { ["list"] = list.RootElement })).ShouldBe(["[1]"]);

            fixture.Session.LastQueryDocumentsRead.ShouldBe(length > count ? count : 1);
        }
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - Outer values: UNNEST of an indexed array reads the documents with the value")]
    public async Task Execute_UnnestOfAnIndexedArray_ShouldReadOnlyMatchesAsync()
    {
        await using var fixture = await CreateAsync();
        const string query = "SELECT o.n, (SELECT RAW d.n FROM items d UNNEST d.tags AS x WHERE {0}x = o.tag) AS found FROM owners o WHERE o.n < 2";
        var expected = await fixture.RowsAsync(query.Replace("{0}", "FALSE OR "));

        (await fixture.RowsAsync(query.Replace("{0}", ""))).ShouldBe(expected);

        fixture.Session.LastQueryDocumentsRead.ShouldBe(_owners.Length + 10);
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - Outer values: EVERY is TRUE for an empty array, whatever the outer value")]
    public async Task Execute_EveryWithoutAValue_ShouldFindEmptyArraysAsync()
    {
        await using var fixture = await CreateAsync();
        await fixture.PutAsync("empty", """{"a":3,"tags":[]}""");

        (await fixture.RowsAsync("SELECT RAW (SELECT RAW META(d).id FROM items d WHERE d.a = o.a AND EVERY x IN d.tags SATISFIES x = o.none END) FROM owners o WHERE o.n = 0"))
            .ShouldBe(["[\"empty\"]"]);
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - Outer values: a run pays for the values that it looks for and leaves memory to its rows")]
    [InlineData("META(d).id IN o.texts", 10, 2000, 850_000, true)]
    [InlineData("d.n IN o.numbers", 60, 1000, 720_000, true)]
    [InlineData("d.n IN o.numbers", 60, 1000, 660_000, false)]
    public async Task Execute_ListBesideLargeRows_ShouldLeaveMemoryAsync(string predicate, int rows, int size, int memory, bool fits)
    {
        // Arrange: the texts need more than half of the memory. The numbers need 128,000 bytes for the
        // choice of the access and 40,000 bytes after it, and the rows need 640,000 bytes.
        await using var fixture = await DocumentAccessFixture.CreateAsync(new() { StatementMemoryBudget = memory });
        await fixture.FillAsync(1000, n => $"{{\"n\":{n},\"pad\":\"{(n < rows ? new string('x', size) : "")}\"}}");
        await fixture.ExecuteAsync("CREATE INDEX by_n ON items (n)");
        var owners = await fixture.Session.CreateCollectionAsync("owners", CancellationToken.None);
        string texts = string.Join(',', Enumerable.Range(0, 90).Select(n => n < rows ? $"\"{n:D4}\"" : $"\"{new string('y', 3000)}{n}\""));
        string numbers = string.Join(',', Enumerable.Range(0, 1000).Select(n => n < rows ? n : n + 10_000));
        await fixture.PutAsync(owners, "0", predicate.Contains("texts") ? $"{{\"texts\":[{texts}]}}" : $"{{\"numbers\":[{numbers}]}}");
        string query = $"SELECT RAW (SELECT RAW d.pad FROM items d WHERE {{0}}{predicate}) FROM owners o";
        var expected = await fixture.RowsAsync(query.Replace("{0}", "FALSE OR "));

        if (fits) { (await fixture.RowsAsync(query.Replace("{0}", ""))).ShouldBe(expected); return; }
        (await Should.ThrowAsync<DatabaseException>(() => fixture.RowsAsync(query.Replace("{0}", "")))).Diagnostics[0].Code.ShouldBe("CD05018");
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - Outer values: a long list needs no more memory than the condition")]
    [InlineData("d.n IN o.big")]
    [InlineData("d.a = o.a AND d.n IN o.big")]
    [InlineData("d.a IN o.big")]
    [InlineData("d.a = o.a AND d.a IN o.big AND d.s IN o.big")]
    [InlineData("META(d).id IN o.big")]
    public async Task Execute_LongList_ShouldNotNeedMoreMemoryAsync(string predicate)
    {
        await using var fixture = await CreateAsync(new() { StatementMemoryBudget = 200_000 }, documents: 1200);
        string list = string.Join(',', Enumerable.Range(0, 1100));
        await fixture.PutAsync(await fixture.Session.GetCollectionAsync("owners", CancellationToken.None), "long", $"{{\"n\":8,\"a\":3,\"big\":[{list}]}}");
        string query = $"SELECT RAW (SELECT RAW COUNT(*) FROM items d WHERE {predicate}) FROM owners o WHERE o.n = 8";
        var expected = await fixture.RowsAsync(query.Replace("WHERE d.", "WHERE FALSE OR d.").Replace("WHERE META", "WHERE FALSE OR META"));

        (await fixture.RowsAsync(query)).ShouldBe(expected);
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - Outer values: the id of a document that was read leaves its memory to the rows")]
    [InlineData(600)]
    [InlineData(900)]
    public async Task Execute_LongIds_ShouldFreeEachIdWithItsDocumentAsync(int length)
    {
        await using var fixture = await CreateAsync(new() { StatementMemoryBudget = 260_000 }, documents: 0);
        var items = await fixture.Session.GetCollectionAsync("items", CancellationToken.None);
        for (int number = 0; number < 60; number++)
        {
            await fixture.PutAsync(items, new string('i', 890) + number.ToString("000"), $"{{\"a\":1,\"pad\":\"{new string('x', length)}{number:000}\"}}");
        }

        (await fixture.RowsAsync("SELECT RAW d.pad FROM items d WHERE d.a = 1 ORDER BY d.pad")).Count.ShouldBe(60);
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - Outer values: two values for one path match nothing and read nothing")]
    [InlineData("d.a = o.a AND 1 / (d.n - 3) > -5 AND d.a = 5")]
    [InlineData("d.a = 5 AND 1 / (d.n - 3) > -5 AND d.a = o.a")]
    [InlineData("ANY x IN d.tags SATISFIES x = o.tag AND 1 / (d.n - 3) > -5 AND x = 't5' END")]
    public async Task Execute_TwoValuesForOnePath_ShouldReadNothingAsync(string predicate)
    {
        await using var fixture = await CreateAsync(documents: 3 * count);
        string query = $"SELECT RAW (SELECT RAW COUNT(*) FROM items d WHERE {predicate}) FROM owners o WHERE o.n IN (0, 7)";

        (await fixture.RowsAsync(query)).ShouldBe(["[0]", "[30]"]);

        fixture.Session.LastQueryDocumentsRead.ShouldBe(_owners.Length + 30);
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - Outer values: one pattern serves two array indexes")]
    public async Task Execute_PatternOfTwoArrayIndexes_ShouldBePreparedOnceAsync()
    {
        await using var fixture = await CreateAsync();
        await fixture.ExecuteAsync("CREATE INDEX by_k_tag ON items (k, DISTINCT ARRAY x FOR x IN tags END)");

        (await fixture.RowsAsync("SELECT RAW (SELECT RAW COUNT(*) FROM items d WHERE d.k = o.a AND ANY x IN d.tags SATISFIES x LIKE 't3%' END) FROM owners o WHERE o.n < 2"))
            .ShouldBe(["[10]", "[0]"]);
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - Outer values: only the documents that are read count as work")]
    public async Task Execute_SmallWork_ShouldCountWhatIsReadAsync()
    {
        await using var fixture = await CreateAsync(new() { StatementWorkBudget = 1024 });
        const string query = "SELECT RAW o.n FROM owners o WHERE EXISTS (SELECT d.n FROM items d WHERE {0})";

        (await fixture.RowsAsync(query.Replace("{0}", "META(d).id = o.ref"))).ShouldBe(["0", "7"]);
        (await Should.ThrowAsync<DatabaseException>(() => fixture.RowsAsync(query.Replace("{0}", "FALSE OR META(d).id = o.ref"))))
            .Diagnostics[0].Code.ShouldBe("CD05020");
    }

    private static async Task<DocumentAccessFixture> CreateAsync(DocumentDatabaseEngineOptions? options = null, bool indexed = true, int documents = count)
    {
        var fixture = await DocumentAccessFixture.CreateAsync(options);
        await fixture.FillAsync(documents, n => $"{{\"n\":{n},\"a\":{n % 10},\"s\":\"s{n % 10}\",\"k\":{n % 5},\"t\":\"s{n % 10}\",\"tags\":[\"t{n % 10}\",{n % 7}],\"pairs\":[{{\"b\":[{n % 3}],\"k\":{n % 3}}}]}}");
        var owners = await fixture.Session.CreateCollectionAsync("owners", CancellationToken.None);
        await fixture.FillAsync(owners, _owners.Length, n => _owners[n]);
        if (indexed)
        {
            await fixture.ExecuteAsync("CREATE INDEX by_a ON items (a)");
            await fixture.ExecuteAsync("CREATE INDEX by_s ON items (s)");
            await fixture.ExecuteAsync("CREATE INDEX by_k_t ON items (k, t)");
            await fixture.ExecuteAsync("CREATE INDEX by_tag ON items (DISTINCT ARRAY x FOR x IN tags END)");
        }

        return fixture;
    }
}
