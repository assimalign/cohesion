using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;
using Xunit.Abstractions;

using Assimalign.Cohesion.Database.Documents.Tests.TestObjects;
using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Testing;

namespace Assimalign.Cohesion.Database.Documents.Tests;

/// <summary>
/// A grouped select may read a part of a key, and the elements of an array that an aggregate gives.
/// </summary>
public sealed class DocumentGroupPartTests
{
    private readonly ITestOutputHelper _output;

    public DocumentGroupPartTests(ITestOutputHelper output)
    {
        _output = output;
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - Grouping: a part of a key gives the value that a select over the groups reads from it")]
    [InlineData("SELECT d.a[0] AS x, COUNT(*) AS c FROM items d GROUP BY d.a",
        "SELECT g.k[0] AS x, g.c FROM (SELECT d.a AS k, COUNT(*) AS c FROM items d GROUP BY d.a) AS g")]
    [InlineData("SELECT a[1].b AS x, d.a[1] AS y FROM items d GROUP BY d.a",
        "SELECT g.k[1].b AS x, g.k[1] AS y FROM (SELECT d.a AS k FROM items d GROUP BY d.a) AS g")]
    [InlineData("SELECT d.o.p.q + SUM(d.n) AS x FROM items d GROUP BY o",
        "SELECT g.k.p.q + g.s AS x FROM (SELECT d.o AS k, SUM(d.n) AS s FROM items d GROUP BY d.o) AS g")]
    [InlineData("SELECT d.o.p.q AS x, d.o.p AS y, d.o AS z FROM items d GROUP BY d.o.p, d.o",
        "SELECT g.p.q AS x, g.p AS y, g.o AS z FROM (SELECT d.o.p AS p, d.o AS o FROM items d GROUP BY d.o.p, d.o) AS g")]
    [InlineData("SELECT d.n AS x, o.p.q AS y, a AS z FROM items d GROUP BY d",
        "SELECT d.n AS x, d.o.p.q AS y, d.a AS z FROM items d ORDER BY d")]
    [InlineData("SELECT COUNT(*) AS c FROM items d GROUP BY d.a HAVING d.a[0] = 1 OR d.a[1].b > 1 ORDER BY d.a[0] DESC, d.a[1].b DESC",
        "SELECT g.c FROM (SELECT d.a AS k, COUNT(*) AS c FROM items d GROUP BY d.a) AS g WHERE g.k[0] = 1 OR g.k[1].b > 1 ORDER BY g.k[0] DESC, g.k[1].b DESC")]
    [InlineData("SELECT DISTINCT d.a[0] AS x FROM items d GROUP BY d.a ORDER BY d.a[0]",
        "SELECT DISTINCT g.k[0] AS x FROM (SELECT d.a AS k FROM items d GROUP BY d.a) AS g ORDER BY g.k[0]")]
    [InlineData("SELECT d.a[1].b AS x, SUM(COUNT(*)) OVER (PARTITION BY d.a[0] ORDER BY d.a[1].b) AS s FROM items d GROUP BY d.a ORDER BY d.a",
        "SELECT g.k[1].b AS x, SUM(g.c) OVER (PARTITION BY g.k[0] ORDER BY g.k[1].b) AS s FROM (SELECT d.a AS k, COUNT(*) AS c FROM items d GROUP BY d.a) AS g ORDER BY g.k")]
    [InlineData("SELECT d.a[0] AS x, k[1].b AS y, ARRAY_LENGTH(g) AS c FROM items d GROUP BY d.a AS k GROUP AS g",
        "SELECT g.k[0] AS x, g.k[1].b AS y, g.c FROM (SELECT d.a AS k, COUNT(*) AS c FROM items d GROUP BY d.a) AS g")]
    [InlineData("SELECT u.b AS x, COUNT(*) AS c FROM items d UNNEST d.a AS u GROUP BY u",
        "SELECT g.k.b AS x, g.c FROM (SELECT u AS k, COUNT(*) AS c FROM items d UNNEST d.a AS u GROUP BY u) AS g")]
    [InlineData("SELECT ARRAY d.a[0] + v FOR v IN [1, 2] WHEN d.a[1].b >= v END AS x FROM items d GROUP BY d.a",
        "SELECT ARRAY g.k[0] + v FOR v IN [1, 2] WHEN g.k[1].b >= v END AS x FROM (SELECT d.a AS k FROM items d GROUP BY d.a) AS g")]
    [InlineData("SELECT (SELECT RAW s.b + d.a[0] FROM d.a[1] AS s WHERE s.b < d.a[1].b + 1) AS x FROM items d GROUP BY d.a",
        "SELECT (SELECT RAW s.b + g.k[0] FROM g.k[1] AS s WHERE s.b < g.k[1].b + 1) AS x FROM (SELECT d.a AS k FROM items d GROUP BY d.a) AS g")]
    [InlineData("SELECT d.a[0] AS x, (SELECT RAW 1 FROM [1] AS z)[0] AS y FROM items d GROUP BY d.a",
        "SELECT g.k[0] AS x, 1 AS y FROM (SELECT d.a AS k FROM items d GROUP BY d.a) AS g")]
    public async Task Execute_PartOfAKey_ShouldReadItFromTheKeyAsync(string statement, string overTheGroups)
    {
        // Arrange
        await using var fixture = await CreateAsync();
        var expected = await fixture.RowsAsync(overTheGroups);

        // Act
        var rows = await fixture.RowsAsync(statement);

        // Assert
        rows.ShouldBe(expected);
        rows.Count.ShouldBeGreaterThan(1);
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - Grouping: a part that a key does not have is MISSING")]
    public async Task Execute_PartThatAKeyLacks_ShouldBeMissingAsync()
    {
        // Arrange: a key is MISSING, NULL, a number, an array and an object.
        await using var fixture = await DocumentAccessFixture.CreateAsync();
        string[] items = ["{}", "{\"k\":null}", "{\"k\":4}", "{\"k\":[[5]]}", "{\"k\":{\"x\":null}}"];
        await fixture.FillAsync(items.Length, index => items[index]);

        // Act
        var rows = await fixture.RowsAsync("SELECT TYPE(d.k) AS t, TYPE(d.k[0][0]) AS a, TYPE(d.k[1]) AS b, TYPE(d.k.x) AS c, TYPE(d.k.x.y) AS e FROM items d GROUP BY d.k");

        // Assert
        rows.ShouldBe(
        [
            "missing missing missing missing missing",
            "null missing missing missing missing",
            "number missing missing missing missing",
            "array number missing missing missing",
            "object missing missing null missing",
        ]);
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - Grouping: what is no part of a key stays hidden")]
    [InlineData("SELECT d.o AS x FROM items d GROUP BY d.o.p")]
    [InlineData("SELECT d.o.r AS x FROM items d GROUP BY d.o.p")]
    [InlineData("SELECT d.o.r.q AS x FROM items d GROUP BY d.o.p")]
    [InlineData("SELECT (SELECT RAW d.o.r.q FROM [1] AS z) AS x FROM items d GROUP BY d.o.p")]
    [InlineData("SELECT d.a[1] AS x FROM items d GROUP BY d.a[0]")]
    [InlineData("SELECT d.n AS x FROM items d GROUP BY d.a")]
    [InlineData("SELECT d.n AS x FROM items d UNNEST d.a AS u GROUP BY u")]
    [InlineData("SELECT u.b AS x FROM items d UNNEST d.a AS u GROUP BY d")]
    [InlineData("SELECT META(d).id AS x FROM items d GROUP BY d")]
    [InlineData("SELECT d.a[0] AS x FROM items d GROUP BY [d.a]")]
    [InlineData("SELECT (SELECT RAW d.o.r FROM [1] AS z) AS x FROM items d GROUP BY d.o.p")]
    [InlineData("SELECT (SELECT RAW META(d).id FROM [1] AS z) AS x FROM items d GROUP BY d")]
    [InlineData("SELECT COUNT(*) AS c FROM items d GROUP BY d.o.p ORDER BY d.o.r")]
    [InlineData("SELECT COUNT(*) AS c FROM items d GROUP BY d.o.p HAVING d.o.r = 1")]
    public async Task Execute_NoPartOfAKey_ShouldRefuseAsync(string statement)
    {
        // Arrange
        await using var fixture = await CreateAsync();

        // Act
        var failure = await Should.ThrowAsync<DatabaseException>(() => fixture.RowsAsync(statement));

        // Assert
        failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CD05001");
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - Grouping: a local variable with the name of a key hides the parts of the key")]
    [InlineData("SELECT ARRAY a[0] FOR a IN [[7], [8]] END AS x FROM items d GROUP BY d.a LIMIT 1", "[7,8]")]
    [InlineData("SELECT (SELECT RAW a.b FROM [{'b': 9}] AS a) AS x FROM items d GROUP BY a LIMIT 1", "[9]")]
    [InlineData("SELECT ANY d IN [{'a': [3]}] SATISFIES d.a[0] = 3 END AS x FROM items d GROUP BY d.a LIMIT 1", "True")]
    public async Task Execute_VariableNamedLikeAKey_ShouldReadTheVariableAsync(string statement, string expected)
    {
        // Arrange
        await using var fixture = await CreateAsync();

        // Act
        var rows = await fixture.RowsAsync(statement);

        // Assert
        rows.ShouldHaveSingleItem().ShouldBe(expected);
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - Grouping: a part in ORDER BY does not keep its whole key after the turn of the group")]
    public async Task Execute_OrderByAPart_ShouldNotKeepTheKeyAsync()
    {
        // Arrange
        if (!HeapProcess.IsChild)
        {
            await HeapProcess.RunAsync(_output, Execute_OrderByAPart_ShouldNotKeepTheKeyAsync);
            return;
        }
        const int groups = 40;
        const int width = 100_000;
        int calls = 0;
        var live = new long[2];
        var builder = DocumentDatabaseEngine.CreateBuilder("order-parts");
        builder.Functions.Add(DocumentScalarFunction.Create<decimal, decimal>("mark", number =>
        {
            if (++calls is 1 or groups) { live[calls / groups] = LiveHeap.Read(); }
            return number;
        }));
        await using var engine = builder.Build();
        var database = await engine.CreateDatabaseAsync("test", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        var parameters = new Dictionary<string, object?>
        {
            ["items"] = JsonElement.Parse($"[{string.Join(",", Enumerable.Range(0, groups).Select(index => $"[{{\"v\":{index}}},\"{new string('p', width)}\"]"))}]"),
        };
        long start = LiveHeap.Read();

        // Act
        await using var result = (DatabaseResultSet)await session.ExecuteAsync(
            "SELECT mark(COUNT(*)) AS c FROM ARRAY i FOR i IN $items END AS x GROUP BY x ORDER BY x[0]", parameters, CancellationToken.None);

        // Assert
        _output.WriteLine($"{live[0] - start} bytes at the first turn and {live[1] - start} at the last");
        calls.ShouldBe(groups);
        (live[0] - start).ShouldBeGreaterThan((groups - 2) * (long)width);
        (live[1] - start).ShouldBeLessThan(4L * width);
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - Comprehensions: aggregates in them belong to the group around them")]
    [InlineData("SELECT ARRAY v FOR v IN ARRAY_AGG(d.n) END AS x FROM items d WHERE d.n < 3", new[] { "[0,1,2]" })]
    [InlineData("SELECT d.g, ARRAY v FOR v IN ARRAY_AGG(d.n) WHEN v < MAX(d.n) END AS x FROM items d GROUP BY d.g", new[] { "0 [0,2,4]", "1 [1,3,5]" })]
    [InlineData("SELECT d.g, FIRST v + COUNT(*) FOR v IN ARRAY_AGG(d.n) WHEN v > MIN(d.n) END AS x FROM items d GROUP BY d.g", new[] { "0 6", "1 7" })]
    [InlineData("SELECT d.g, ARRAY v * SUM(d.n) FOR v IN [1, 2] END AS x FROM items d GROUP BY d.g", new[] { "0 [12,24]", "1 [16,32]" })]
    [InlineData("SELECT d.g, ARRAY v * SUM(d.n) FOR v IN [1, 2] END AS x, (SELECT RAW 1 FROM [1] AS z)[0] AS y FROM items d GROUP BY d.g", new[] { "0 [12,24] 1", "1 [16,32] 1" })]
    [InlineData("SELECT d.g FROM items d GROUP BY d.g HAVING ARRAY_LENGTH(ARRAY v FOR v IN ARRAY_AGG(d.n) WHEN v > 5 END) = 1 ORDER BY FIRST v FOR v IN [MAX(d.n)] END DESC", new[] { "1", "0" })]
    [InlineData("SELECT d.g, ARRAY SUM(ARRAY_LENGTH(ARRAY v FOR v IN [d.n, d.n] END)) + v FOR v IN [1] END AS x FROM items d GROUP BY d.g", new[] { "0 [9]", "1 [9]" })]
    [InlineData("SELECT k, ARRAY SUM(k) FOR v IN [1] END AS x FROM items d GROUP BY d.g AS k", new[] { "0 [0]", "1 [4]" })]
    public async Task Execute_AggregateInAComprehension_ShouldUseTheGroupAsync(string statement, string[] expected)
    {
        // Arrange
        await using var fixture = await CreateAsync();

        // Act
        var rows = await fixture.RowsAsync(statement);

        // Assert
        rows.ShouldBe(expected);
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - Aggregates: an argument cannot read the variable of a quantifier or comprehension around it")]
    [InlineData("SELECT ANY v IN [1, 2] SATISFIES SUM(d.n * v) > 5 END AS x FROM items d GROUP BY d.g")]
    [InlineData("SELECT EVERY n IN [1, 2] SATISFIES SUM(n) > 5 END AS x FROM items d")]
    [InlineData("SELECT ARRAY SUM(n) FOR n IN [1, 2] END AS x FROM items d")]
    [InlineData("SELECT FIRST v FOR v IN [1, 2] WHEN MAX(v) = 1 END AS x FROM items d")]
    [InlineData("SELECT ARRAY SUM(d.n) FOR d IN [1, 2] END AS x FROM items d")]
    [InlineData("SELECT ARRAY MAX((SELECT RAW v FROM [1] AS z)[0]) FOR v IN [1, 2] END AS x FROM items d")]
    [InlineData("SELECT ARRAY SUM(k) FOR k IN [1, 2] END AS x FROM items d GROUP BY d.g AS k")]
    [InlineData("SELECT COUNT(*) AS c FROM items d GROUP BY d.g HAVING ANY n IN [1] SATISFIES SUM(n) > 1 END")]
    public async Task Execute_AggregateReadsAVariable_ShouldRefuseAsync(string statement)
    {
        // Arrange
        await using var fixture = await CreateAsync();

        // Act
        var failure = await Should.ThrowAsync<DatabaseException>(() => fixture.RowsAsync(statement));

        // Assert
        var diagnostic = failure.Diagnostics.ShouldHaveSingleItem();
        diagnostic.Code.ShouldBe("CD05001");
        diagnostic.Message.ShouldContain("cannot read a variable");
        diagnostic.Start.ShouldNotBeNull();
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - Comprehensions: an aggregate in them is refused where a group has no place")]
    [InlineData("SELECT d.n AS x FROM items d WHERE ARRAY_LENGTH(ARRAY SUM(d.n) FOR v IN [1] END) = 1")]
    [InlineData("SELECT d.n AS x FROM items d WHERE FIRST v FOR v IN ARRAY_AGG(d.n) END = 1")]
    [InlineData("SELECT COUNT(*) AS c FROM items d GROUP BY ARRAY v FOR v IN ARRAY_AGG(d.n) END")]
    public async Task Execute_AggregateInAComprehensionOfWhere_ShouldRefuseAsync(string statement)
    {
        // Arrange
        await using var fixture = await CreateAsync();

        // Act
        var failure = await Should.ThrowAsync<DatabaseException>(() => fixture.RowsAsync(statement));

        // Assert
        // The plan is refused, not the first row that the condition reads.
        var diagnostic = failure.Diagnostics.ShouldHaveSingleItem();
        diagnostic.Code.ShouldBe("CD05001");
        diagnostic.Message.ShouldContain("not valid in this OQL planning context");
        diagnostic.Start.ShouldNotBeNull();
    }

    // Eight documents. n is the number of the document, g is 0 or 1, a has six values and o has four.
    private static string Content(int index)
        => $"{{\"n\":{index},\"g\":{index % 2},\"a\":[{index % 2},{{\"b\":{index % 3}}}],\"o\":{{\"p\":{{\"q\":{index % 2}}},\"r\":{index % 4}}}}}";

    private static async Task<DocumentAccessFixture> CreateAsync()
    {
        var fixture = await DocumentAccessFixture.CreateAsync();
        await fixture.FillAsync(8, Content);
        return fixture;
    }
}
