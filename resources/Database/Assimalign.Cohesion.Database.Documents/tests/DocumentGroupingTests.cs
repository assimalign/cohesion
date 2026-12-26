using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Documents.Internal;
using Assimalign.Cohesion.Database.Documents.Tests.TestObjects;
using Assimalign.Cohesion.Database.Execution;

namespace Assimalign.Cohesion.Database.Documents.Tests;

/// <summary>
/// A grouped select puts each row into its group while it reads. The group keeps the values of its keys and
/// the states of its aggregates, and the select shows them where it names them.
/// </summary>
public sealed class DocumentGroupingTests
{
    [Theory(DisplayName = "Cohesion Test [Documents] - Grouping: random grouped selects give the rows of a model in C#")]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task Execute_RandomGroupedSelect_ShouldMatchTheModelAsync(int seed)
    {
        // Arrange: g is a number, NULL or MISSING, h is a string, and n can be missing.
        var random = new Random(seed);
        var items = Enumerable.Range(0, 120).Select(_ => new Item(
            random.Next(6) switch { 4 => "null", 5 => null, int number => number.ToString(CultureInfo.InvariantCulture) },
            "h" + random.Next(3),
            random.Next(8) == 0 ? null : random.Next(-40, 40) * 0.25m)).ToArray();
        await using var fixture = await DocumentAccessFixture.CreateAsync();
        await fixture.FillAsync(items.Length, i => items[i].ToJson());

        for (int round = 0; round < 60; round++)
        {
            string[] keys = random.Next(5) switch { 0 => [], 1 => ["g"], 2 => ["h"], 3 => ["h", "g"], _ => ["g", "h"] };
            decimal? minimum = random.Next(2) == 0 ? random.Next(-30, 30) * 0.25m : null;
            int? members = random.Next(3) == 0 ? random.Next(1, 25) : null;
            bool isOrdered = random.Next(2) == 0;
            var (offset, limit) = random.Next(3) == 0 ? (random.Next(4), random.Next(1, 6)) : (0, int.MaxValue);
            string statement = "SELECT " + string.Concat(keys.Select(key => $"d.{key} AS {key}, ")) +
                "COUNT(*) AS c, COUNT(d.n) AS v, SUM(d.n) AS s, MIN(d.n) AS a, MAX(d.n) AS b, AVG(d.n) AS m, COUNT(DISTINCT d.n) AS u FROM items d" +
                (minimum is null ? "" : $" WHERE d.n >= {Text(minimum)}") +
                (keys.Length == 0 ? "" : " GROUP BY " + string.Join(", ", keys.Select(key => "d." + key))) +
                (members is null ? "" : $" HAVING COUNT(*) >= {members}") +
                (isOrdered ? " ORDER BY COUNT(*) DESC" + string.Concat(keys.Select(key => $", d.{key} DESC")) : "") +
                (limit == int.MaxValue ? "" : $" OFFSET {offset} LIMIT {limit}");
            var groups = items.Where(item => minimum is null || item.N >= minimum)
                .GroupBy(item => string.Concat(keys.Select(key => key == "g" ? item.Rank + " " : item.H + " ")))
                .Select(group => (group.Key, Items: group.ToArray())).ToList();

            // Without GROUP BY there is one group, also when no row arrives.
            if (keys.Length == 0 && groups.Count == 0) { groups.Add(("", [])); }
            var accepted = groups.Where(group => members is null || group.Items.Length >= members);
            var ordered = isOrdered ? accepted.OrderByDescending(group => group.Items.Length).ThenByDescending(group => group.Key, StringComparer.Ordinal)
                : accepted.OrderBy(group => group.Key, StringComparer.Ordinal);
            string[] expected = [.. ordered.Skip(offset).Take(limit).Select(group => Describe(keys, group.Items))];

            // Act
            var rows = await fixture.RowsAsync(statement);

            // Assert
            rows.ShouldBe(expected, ignoreOrder: false, statement);
        }

        static string Describe(string[] keys, Item[] items)
        {
            decimal[] numbers = [.. items.Where(item => item.N is not null).Select(item => item.N!.Value)];
            string known = numbers.Length == 0 ? "null null null null"
                : $"{Text(numbers.Sum())} {Text(numbers.Min())} {Text(numbers.Max())} {Text(numbers.Sum() / numbers.Length)}";
            return string.Concat(keys.Select(key => (key == "g" ? items[0].G ?? "null" : items[0].H) + " ")) +
                $"{items.Length} {numbers.Length} {known} {numbers.Distinct().Count()}";
        }
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - Grouping: equal built-in aggregates share one state")]
    [InlineData("SELECT SUM(d.n) AS a, SUM(d.n) + 1 AS b, AVG(d.n) AS c FROM items d GROUP BY d.g HAVING SUM(d.n) > 0 ORDER BY SUM(d.n)", 2)]
    [InlineData("SELECT MIN(d.n) AS a, MAX(d.n) AS b, MIN(d.n) AS c, SUM(MIN(d.n)) OVER () AS e FROM items d GROUP BY d.g", 2)]
    [InlineData("SELECT SUM(d.n) AS a, SUM(ALL d.n) AS b, SUM(DISTINCT d.n) AS c FROM items d", 2)]
    [InlineData("SELECT SUM(d.n * 1) AS a, SUM(d.n * 1.0) AS b FROM items d", 2)]
    [InlineData("SELECT MAX(NOW_MILLIS()) AS a, MAX(NOW_MILLIS()) AS b FROM items d", 2)]
    [InlineData("SELECT RAW d.g FROM items d GROUP BY d.g", 0)]
    public async Task Plan_RepeatedAggregate_ShouldHaveOneStateAsync(string statement, int expected)
    {
        // Arrange
        await using var fixture = await CreateAsync();

        // Act
        int states = await CountStatesAsync(fixture, statement);

        // Assert
        states.ShouldBe(expected);
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - Grouping: an aggregate is compared with the first 64 of its select")]
    public async Task Plan_VeryManyAggregates_ShouldCompareALimitedNumberAsync()
    {
        // Arrange
        await using var fixture = await CreateAsync();
        string first = string.Join(", ", Enumerable.Range(0, 65).Select(i => $"SUM(d.n + {i}) AS a{i}"));

        // Act
        int distinct = await CountStatesAsync(fixture, $"SELECT {first} FROM items d");
        int repeatsThe64th = await CountStatesAsync(fixture, $"SELECT {first}, SUM(d.n + 63) AS b FROM items d");
        int repeatsThe65th = await CountStatesAsync(fixture, $"SELECT {first}, SUM(d.n + 64) AS b FROM items d");

        // Assert
        (distinct, repeatsThe64th, repeatsThe65th).ShouldBe((65, 65, 66));
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - Grouping: a registered aggregate takes each row once per appearance and finishes where it is read")]
    [InlineData("SELECT tally(d.n) AS t FROM items d GROUP BY d.g", 3, 10, 3)]
    [InlineData("SELECT tally(d.n) AS a, tally(d.n) AS b FROM items d GROUP BY d.g", 6, 20, 6)]
    [InlineData("SELECT tally(d.n) AS t FROM items d GROUP BY d.g ORDER BY t", 3, 10, 3)]
    [InlineData("SELECT tally(d.n) AS t FROM items d GROUP BY d.g HAVING tally(d.n) > 12", 6, 20, 5)]
    [InlineData("SELECT tally(d.n) AS t FROM items d GROUP BY d.g HAVING COUNT(*) > 3", 3, 10, 1)]
    [InlineData("SELECT tally(d.n) AS t FROM items d GROUP BY d.g LIMIT 1", 3, 10, 1)]
    [InlineData("SELECT SUM(tally(d.n)) OVER (ORDER BY d.g) AS t FROM items d GROUP BY d.g", 3, 10, 3)]
    [InlineData("SELECT tally(DISTINCT d.g) AS t FROM items d", 1, 3, 1)]
    [InlineData("SELECT tally(d.n) AS t FROM items d GROUP BY d.g GROUP AS members", 3, 10, 3)]
    [InlineData("SELECT tally(d.n) AS t FROM items d GROUP BY d.g GROUP AS members LIMIT 1", 1, 4, 1)]
    [InlineData("SELECT tally(d.n) AS t FROM items d WHERE d.n < 0", 1, 0, 0)]
    public async Task Execute_RegisteredAggregate_ShouldRunOncePerAppearanceAsync(string statement, int seeds, int steps, int finishes)
    {
        // Arrange: a group that keeps its rows for GROUP AS computes its aggregates when it has its turn.
        var calls = (Seeds: 0, Steps: 0, Finishes: 0);
        var builder = DocumentDatabaseEngine.CreateBuilder("registered");
        builder.Functions.Add(DocumentAggregateFunction.Create<decimal, decimal, decimal>("tally",
            () => { calls.Seeds++; return 0; },
            (sum, number) => { calls.Steps++; return sum + number; },
            sum => { calls.Finishes++; return sum; }));
        await using var engine = builder.Build();
        await using var session = await CreateSessionAsync(engine);

        // Act
        await using var result = (DatabaseResultSet)await session.ExecuteAsync(statement, cancellationToken: CancellationToken.None);

        // Assert
        calls.ShouldBe((seeds, steps, finishes));
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - Grouping: a registered aggregate can keep the JSON values it is given")]
    [InlineData("SELECT keep(d.o) FROM items d GROUP BY d.g", new[] { """{"i":0},{"i":3},{"i":6},{"i":9}""", """{"i":1},{"i":4},{"i":7}""", """{"i":2},{"i":5},{"i":8}""" })]
    [InlineData("SELECT keep(DISTINCT d.o) FROM items d WHERE d.g = 1", new[] { """{"i":1},{"i":4},{"i":7}""" })]
    [InlineData("SELECT keep(d.o) FROM items d WHERE d.g = 2 GROUP BY d.g GROUP AS members", new[] { """{"i":2},{"i":5},{"i":8}""" })]
    public async Task Execute_AggregateThatKeepsItsValues_ShouldOwnThemAsync(string statement, string[] expected)
    {
        // Arrange: a document is lent until the next one is read.
        var builder = DocumentDatabaseEngine.CreateBuilder("keeping");
        builder.Functions.Add(DocumentAggregateFunction.Create<List<JsonElement>, JsonElement, string>("keep",
            () => [], (values, value) => { values.Add(value); return values; },
            values => string.Join(",", values.Select(value => value.GetRawText()))));
        await using var engine = builder.Build();
        await using var session = await CreateSessionAsync(engine);
        var rows = new List<string?>();

        // Act
        await using var result = (DatabaseResultSet)await session.ExecuteAsync(statement, cancellationToken: CancellationToken.None);
        await foreach (var row in result.GetRowsAsync(CancellationToken.None)) { rows.Add(row.GetString(0)); }

        // Assert
        rows.ShouldBe(expected);
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - Grouping: an aggregate that failed does not fail the select until it is read")]
    [InlineData("SELECT RAW CASE WHEN COUNT(*) > 100 THEN SUM(1 / d.n) ELSE 0 END FROM items d", new[] { "0" })]
    [InlineData("SELECT RAW COALESCE(COUNT(*), SUM(1 / d.n)) FROM items d", new[] { "10" })]
    [InlineData("SELECT d.g AS g, MAX(10 / d.n) AS m FROM items d GROUP BY d.g HAVING d.g > 0", new[] { "1 10", "2 5" })]
    [InlineData("SELECT d.g AS g, MAX(10 / d.n) AS m FROM items d GROUP BY d.g ORDER BY d.g DESC LIMIT 2", new[] { "2 5", "1 10" })]
    [InlineData("SELECT d.g AS g, MAX(10 / d.n) AS m FROM items d GROUP BY d.g OFFSET 1", new[] { "1 10", "2 5" })]
    [InlineData("SELECT d.g AS g, MAX(10 / d.n) AS m FROM items d GROUP BY d.g GROUP AS members HAVING ARRAY_LENGTH(members) = 3", new[] { "1 10", "2 5" })]
    public async Task Execute_FailedAggregateIsLeftOut_ShouldAnswerAsync(string statement, string[] expected)
    {
        // Arrange: the group 0 has the number 0.
        await using var fixture = await CreateAsync();

        // Act
        var rows = await fixture.RowsAsync(statement);

        // Assert
        rows.ShouldBe(expected);
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - Grouping: a registered aggregate that cannot start or finish fails only where it is read")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Execute_RegisteredAggregateFails_ShouldFailWhereItIsReadAsync(bool atTheStart)
    {
        // Arrange
        var builder = DocumentDatabaseEngine.CreateBuilder("failing");
        builder.Functions.Add(DocumentAggregateFunction.Create<decimal, decimal, decimal>("broken",
            () => atTheStart ? throw new InvalidOperationException("no start") : 0, (sum, number) => sum + number,
            sum => atTheStart ? sum : throw new InvalidOperationException("no end")));
        await using var engine = builder.Build();
        await using var session = await CreateSessionAsync(engine);
        const string statement = "SELECT RAW CASE WHEN COUNT(*) > 9 THEN COUNT(*) ELSE broken(d.n) END FROM items d";
        var rows = new List<object?>();

        // Act
        await using var result = (DatabaseResultSet)await session.ExecuteAsync(statement, cancellationToken: CancellationToken.None);
        await foreach (var row in result.GetRowsAsync(CancellationToken.None)) { rows.Add(row.GetValue(0)); }
        var failure = await Should.ThrowAsync<DatabaseException>(async () =>
            await session.ExecuteAsync(statement + " WHERE d.n > 0", cancellationToken: CancellationToken.None));

        // Assert
        rows.ShouldBe([10L]);
        failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CD05017");
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - Grouping: an aggregate that is read reports the first row that failed, and its place")]
    [InlineData("SELECT d.g AS g, MAX(10 / d.n) AS m FROM items d GROUP BY d.g", "CD02006", "10 / d.n")]
    [InlineData("SELECT d.g AS g FROM items d GROUP BY d.g HAVING MAX(10 / d.n) > 0", "CD02006", "10 / d.n")]
    [InlineData("SELECT d.g AS g FROM items d GROUP BY d.g ORDER BY MAX(10 / d.n)", "CD02006", "10 / d.n")]
    [InlineData("SELECT SUM(CASE WHEN d.n = 4 THEN 1 / (d.n - 4) WHEN d.n > 4 THEN 1 + 'x' END) AS s FROM items d", "CD02006", "1 / (d.n - 4)")]
    [InlineData("SELECT SUM(CASE WHEN d.n = 4 THEN 1 + 'x' WHEN d.n > 4 THEN 1 / (d.n - d.n) END) AS s FROM items d", "CD02008", "1 + 'x'")]
    [InlineData("SELECT COUNT(*) AS c FROM items d GROUP BY 10 / d.n", "CD02006", "10 / d.n")]
    [InlineData("SELECT SUM(d.n * 9999999999999999999999999999) AS s FROM items d", "CD02007", "SUM(d.n * 9999999999999999999999999999)")]
    public async Task Execute_FailedAggregateIsRead_ShouldNameTheFirstFailureAsync(string statement, string code, string place)
    {
        // Arrange
        await using var fixture = await CreateAsync();

        // Act
        var failure = await Should.ThrowAsync<DatabaseException>(async () => await fixture.RowsAsync(statement));

        // Assert
        var diagnostic = failure.Diagnostics.ShouldHaveSingleItem();
        diagnostic.Code.ShouldBe(code);
        statement[diagnostic.Start.ShouldNotBeNull()..diagnostic.End.ShouldNotBeNull()].ShouldBe(place);
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - Grouping: a budget that an aggregate uses up ends the statement, although nothing reads the aggregate")]
    [InlineData("SELECT RAW CASE WHEN COUNT(*) > 0 THEN 1 ELSE ARRAY_AGG(i) END FROM $numbers AS i", "CD05018", "ARRAY_AGG(i)")]
    [InlineData("SELECT RAW CASE WHEN COUNT(*) > 0 THEN 1 ELSE MAX((SELECT RAW SUM(i) FROM $numbers AS i)) END FROM [1] AS z", "CD05020", "i")]
    [InlineData("SELECT RAW CASE WHEN COUNT(*) > 0 THEN 1 ELSE MAX((SELECT RAW size(i) OVER (ORDER BY i ROWS BETWEEN 9999 PRECEDING AND 9999 FOLLOWING) FROM $numbers AS i)) END FROM [1] AS z",
        "CD05024", "size(i) OVER (ORDER BY i ROWS BETWEEN 9999 PRECEDING AND 9999 FOLLOWING)")]
    public async Task Execute_BudgetIsUsedUp_ShouldEndTheStatementAsync(string statement, string code, string place)
    {
        // Arrange: a window counts the rows that a registered function takes again for every frame.
        var builder = DocumentDatabaseEngine.CreateBuilder("budgets");
        builder.Functions.Add(DocumentAggregateFunction.Create<long, decimal, long>("size", () => 0, (count, _) => count + 1, count => count));
        if (code == "CD05018") { builder.Options.StatementMemoryBudget = 64 * 1024; }
        if (code == "CD05020") { builder.Options.StatementWorkBudget = 1000; }
        await using var engine = builder.Build();
        await using var session = await CreateSessionAsync(engine);
        var parameters = new Dictionary<string, object?> { ["numbers"] = JsonElement.Parse($"[{string.Join(",", Enumerable.Range(0, 1001))}]") };

        // Act
        var failure = await Should.ThrowAsync<DatabaseException>(async () => await session.ExecuteAsync(statement, parameters, CancellationToken.None));

        // Assert
        var diagnostic = failure.Diagnostics.ShouldHaveSingleItem();
        diagnostic.Code.ShouldBe(code);
        statement[diagnostic.Start.ShouldNotBeNull()..diagnostic.End.ShouldNotBeNull()].ShouldBe(place);
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - Grouping: an expression that equals a key and writes other digits is computed from the first row")]
    [InlineData("SELECT RAW d.v * 1.0 FROM items d GROUP BY d.v * 1.0", new[] { "1.50" })]
    [InlineData("SELECT RAW d.v * 1.00 FROM items d GROUP BY d.v * 1.0", new[] { "1.500" })]
    [InlineData("SELECT d.v * 1.00 AS a, d.v * 1.0 AS b, COUNT(*) AS c FROM items d GROUP BY d.v * 1.0 GROUP AS members", new[] { "1.500 1.50 10" })]
    [InlineData("SELECT RAW d.w FROM items d GROUP BY d.w", new[] { "2.0", "3.0" })]
    [InlineData("SELECT RAW k FROM items d GROUP BY d.w AS k", new[] { "2.0", "3.0" })]
    [InlineData("SELECT RAW k FROM items d GROUP BY d.w AS k GROUP AS members", new[] { "2.0", "3.0" })]
    [InlineData("SELECT RAW MIN(d.w) FROM items d", new[] { "2.0" })]
    [InlineData("SELECT RAW MAX(d.w) FROM items d", new[] { "3.0" })]
    [InlineData("SELECT RAW ARRAY_LENGTH(ARRAY_AGG(DISTINCT d.w)) FROM items d", new[] { "2" })]
    public async Task Execute_EqualNumbersWithOtherDigits_ShouldShowThoseOfTheFirstRowAsync(string statement, string[] expected)
    {
        // Arrange: w is 2.0, 3.0, 2, 3, 2, ...
        await using var fixture = await CreateAsync();

        // Act
        var rows = await fixture.RowsAsync(statement);

        // Assert
        rows.ShouldBe(expected);
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - Grouping: an aggregate takes the whole numbers that a function gives")]
    public async Task Execute_AggregateOfWholeNumbers_ShouldTakeThemAsync()
    {
        // Arrange
        await using var fixture = await CreateAsync();

        // Act
        var rows = await fixture.RowsAsync("SELECT RAW ROUND(VARIANCE(ARRAY_LENGTH(CASE WHEN d.g = 0 THEN [1] ELSE [1, 2, 3] END)), 3) FROM items d WHERE d.n < 5");

        // Assert: the lengths are 1, 3, 3, 1 and 3.
        rows.ShouldHaveSingleItem().ShouldBe("1.200");
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - Grouping: how deep an ARRAY_AGG may be nested depends on its place in the result")]
    [InlineData("SELECT RAW ARRAY_AGG($deep) FROM items d WHERE d.n = 0", 255)]
    [InlineData("SELECT ARRAY_AGG($deep) AS a FROM items d WHERE d.n = 0", 254)]
    public async Task Execute_DeepArrayOfAnAggregate_ShouldUseTheResultLimitAsync(string statement, int deepest)
    {
        // Arrange: the array is one level, and the object of a row with names another one.
        await using var fixture = await CreateAsync();

        // Act
        var rows = await fixture.RowsAsync(statement, DeepParameter(deepest));
        var failure = await Should.ThrowAsync<DatabaseException>(async () => await fixture.RowsAsync(statement, DeepParameter(deepest + 1)));

        // Assert
        rows.Count.ShouldBe(1);
        failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CD05015");
        failure.Message.ShouldBe("SELECT array constructor values must be nested no deeper than 256 levels.");
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - Grouping: an ARRAY_AGG that an INSERT stores may be as deep as a document, and is named when it is deeper")]
    public async Task Execute_DeepArrayToInsert_ShouldUseTheStorageLimitAsync()
    {
        // Arrange: the array is one of the 128 levels.
        const string statement = "INSERT INTO items (KEY k, VALUE v) SELECT 'new' AS k, ARRAY_AGG($deep) AS v FROM items d WHERE d.n = 0";
        await using var fixture = await CreateAsync();

        // Act
        await fixture.ExecuteAsync(statement, DeepParameter(127));
        var failure = await Should.ThrowAsync<DatabaseException>(async () => await fixture.ExecuteAsync(statement, DeepParameter(128)));

        // Assert
        (await fixture.RowsAsync("SELECT RAW META(d).id FROM items d WHERE d.n IS MISSING")).ShouldBe(["new"]);
        var diagnostic = failure.Diagnostics.ShouldHaveSingleItem();
        diagnostic.Code.ShouldBe("CD02008");
        diagnostic.Message.ShouldBe("INSERT JSON must be valid and nested no deeper than 128 levels.");
        statement[diagnostic.Start.ShouldNotBeNull()..diagnostic.End.ShouldNotBeNull()].ShouldBe("ARRAY_AGG($deep)");
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - Grouping: a search score beside the groups is the one of the group's document")]
    public async Task Execute_SearchScoreOfAGroup_ShouldBeThatOfItsDocumentAsync()
    {
        // Arrange: the second document has the word more often.
        await using var fixture = await DocumentAccessFixture.CreateAsync();
        await fixture.ExecuteAsync("CREATE INDEX words ON items (text) USING FTS");
        await fixture.PutAsync("a", "{\"text\":\"red blue\"}");
        await fixture.PutAsync("b", "{\"text\":\"red red red\"}");
        const string select = "SELECT META(d).id AS id, SEARCH_SCORE(d) AS score FROM items d WHERE SEARCH(d.text, 'red')";

        // Act
        var documents = await fixture.RowsAsync(select + " ORDER BY META(d).id");
        var groups = await fixture.RowsAsync(select + " GROUP BY META(d).id, d ORDER BY META(d).id");

        // Assert
        documents.Count.ShouldBe(2);
        groups.ShouldBe(documents);
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - Grouping: a statement with a subquery pays for each value of a group that it reads")]
    [InlineData("COUNT(*)")]
    [InlineData("n")]
    public async Task Execute_ValuesOfAGroupAreRead_ShouldCountAsWorkAsync(string value)
    {
        // Arrange
        await using var fixture = await DocumentAccessFixture.CreateAsync(new() { StatementWorkBudget = 1000 });

        // Act
        var rows = await fixture.RowsAsync(Statement(900));
        var failure = await Should.ThrowAsync<DatabaseException>(async () => await fixture.RowsAsync(Statement(1001)));

        // Assert
        rows.Count.ShouldBe(1);
        failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CD05020");

        string Statement(int times)
            => $"SELECT RAW ARRAY_LENGTH([{string.Join(", ", Enumerable.Repeat(value, times))}]) FROM [1] AS n WHERE EXISTS (SELECT RAW 1 FROM [1] AS z) GROUP BY n";
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - Grouping: a group that HAVING rejects is not projected")]
    public async Task Execute_RejectedGroup_ShouldNotBeProjectedAsync()
    {
        // Arrange
        var projected = new List<decimal>();
        var builder = DocumentDatabaseEngine.CreateBuilder("rejected");
        builder.Functions.Add(DocumentScalarFunction.Create<decimal, decimal>("mark", number => { projected.Add(number); return number; }));
        await using var engine = builder.Build();
        await using var session = await CreateSessionAsync(engine);

        // Act
        await using var result = (DatabaseResultSet)await session.ExecuteAsync(
            "SELECT mark(SUM(d.n)) AS s FROM items d GROUP BY d.g HAVING COUNT(*) = 3", cancellationToken: CancellationToken.None);

        // Assert
        projected.ShouldBe([12m, 15m]);
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - Grouping: the statement ends with the row or the group during which it was canceled")]
    [InlineData("SELECT SUM(mark(d.n)) AS s FROM items d")]
    [InlineData("SELECT SUM(mark(d.n)) AS s FROM items d WHERE EXISTS (SELECT RAW 1 FROM [1] AS z)")]
    [InlineData("SELECT SUM(mark(d.n)) AS s FROM items d GROUP BY d.h GROUP AS members")]
    [InlineData("SELECT COUNT(*) AS c FROM items d GROUP BY mark(d.n)")]
    [InlineData("SELECT COUNT(*) AS c FROM items d GROUP BY d.n HAVING mark(d.n) < 0")]
    public async Task Execute_CanceledWhileReading_ShouldStopAsync(string statement)
    {
        // Arrange
        using var cancellation = new CancellationTokenSource();
        int calls = 0;
        var builder = DocumentDatabaseEngine.CreateBuilder("canceled");
        builder.Functions.Add(DocumentScalarFunction.Create<decimal, decimal>("mark", number =>
        {
            if (++calls == 4) { cancellation.Cancel(); }
            return number;
        }));
        await using var engine = builder.Build();
        await using var session = await CreateSessionAsync(engine);

        // Act
        var execute = async () => await session.ExecuteAsync(statement, cancellationToken: cancellation.Token);

        // Assert
        await execute.ShouldThrowAsync<OperationCanceledException>();
        calls.ShouldBe(4);
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - Grouping: a grouped select gives its memory back however it ends")]
    [InlineData("SELECT d.g AS g, ARRAY_AGG(d.h) AS a, COUNT(DISTINCT d.o) AS c FROM items d GROUP BY d.g", null)]
    [InlineData("SELECT d.g AS g, STDDEV(d.n) AS a FROM items d GROUP BY d.g AS k GROUP AS members ORDER BY k DESC LIMIT 1", null)]
    [InlineData("SELECT SUM(COUNT(*)) OVER (ORDER BY d.g) AS s FROM items d GROUP BY d.g HAVING d.g > 0", null)]
    [InlineData("SELECT ARRAY_AGG(d.o) AS a FROM items d GROUP BY d.g LIMIT 1", null)]
    [InlineData("SELECT 1 / (d.g - 1) AS q, ARRAY_AGG(d.o) AS a FROM items d GROUP BY d.g", "CD02006")]
    [InlineData("SELECT ARRAY_AGG(DISTINCT d.o) AS a FROM items d GROUP BY 1 / (d.n - 5)", "CD02006")]
    [InlineData("SELECT ARRAY_AGG(1 / (d.n - 5)) AS a FROM items d GROUP BY d.g", "CD02006")]
    [InlineData("SELECT ARRAY_AGG(d.o) AS a FROM items d GROUP BY d.g HAVING 1 / (d.g - 1) < 0", "CD02006")]
    [InlineData("SELECT ARRAY_AGG(d.o) AS a FROM items d UNNEST $numbers AS i", "CD05018")]
    [InlineData("SELECT ARRAY_AGG(DISTINCT i) AS a FROM items d UNNEST $numbers AS i", "CD05018")]
    [InlineData("SELECT COUNT(*) AS a FROM items d UNNEST $numbers AS i GROUP BY i", "CD05018")]
    public async Task Execute_EveryEnd_ShouldGiveTheMemoryBackAsync(string statement, string? code)
    {
        // Arrange
        await using var fixture = await CreateAsync(new() { StatementMemoryBudget = 256 * 1024 });
        var parameters = new Dictionary<string, object?> { ["numbers"] = JsonElement.Parse($"[{string.Join(",", Enumerable.Range(0, 4000))}]") };
        var request = DocumentQueryRequest.FromOql(statement);

        // Act
        var (failure, left) = await fixture.Database.RunAsync(fixture.Session, async operation =>
        {
            string? failed = null;
            try
            {
                await using var result = (DatabaseResultSet)await DocumentPlanExecutor.ExecuteAsync(fixture.Database, operation,
                    request.Statement, parameters, CancellationToken.None);
            }
            catch (DatabaseException error) { failed = error.Diagnostics.ShouldHaveSingleItem().Code; }
            return (failed, operation.GetStatementMemory(CancellationToken.None).Bytes);
        }, CancellationToken.None);

        // Assert
        failure.ShouldBe(code);
        left.ShouldBe(0L);
    }

    private static async Task<int> CountStatesAsync(DocumentAccessFixture fixture, string statement)
    {
        var plan = await DocumentPlanTestHelper.PlanAsync(fixture.Database, statement);
        plan = plan is DocumentNestedPlan nested ? nested.Root : plan;
        return plan.ShouldBeOfType<DocumentPlan>().Logical.Grouping.ShouldNotBeNull().Aggregates.Count;
    }

    // Ten documents in three groups: 0, 3, 6 and 9, then 1, 4 and 7, then 2, 5 and 8.
    private static string Content(int index)
        => $"{{\"n\":{index},\"g\":{index % 3},\"h\":\"x\",\"v\":1.5,\"w\":{index % 2 + 2}{(index < 2 ? ".0" : "")},\"o\":{{\"i\":{index}}}}}";

    private static async Task<DocumentAccessFixture> CreateAsync(DocumentDatabaseEngineOptions? options = null)
    {
        var fixture = await DocumentAccessFixture.CreateAsync(options);
        await fixture.FillAsync(10, Content);
        return fixture;
    }

    private static async Task<DocumentDatabaseSession> CreateSessionAsync(DocumentDatabaseEngine engine)
    {
        var database = await engine.CreateDatabaseAsync("grouping", CancellationToken.None);
        var session = await database.CreateSessionAsync(CancellationToken.None);
        var collection = await session.CreateCollectionAsync("items", CancellationToken.None);
        for (int index = 0; index < 10; index++)
        {
            await collection.PutAsync(session, index.ToString(CultureInfo.InvariantCulture), Encoding.UTF8.GetBytes(Content(index)),
                cancellationToken: CancellationToken.None);
        }
        return session;
    }

    private static Dictionary<string, object?> DeepParameter(int depth)
    {
        using var json = JsonDocument.Parse(new string('[', depth) + new string(']', depth), new JsonDocumentOptions { MaxDepth = 256 });
        return new() { ["deep"] = json.RootElement.Clone() };
    }

    private static string Text(decimal? number) => Convert.ToString(number, CultureInfo.InvariantCulture)!;

    // G is JSON, or null for a field that is missing.
    private sealed record Item(string? G, string H, decimal? N)
    {
        // The order of the keys: MISSING, NULL and then the numbers.
        public string Rank => G switch { null => "0", "null" => "1", _ => "2" + G };

        public string ToJson() => "{" + (G is null ? "" : $"\"g\":{G},") + (N is null ? "" : $"\"n\":{Text(N)},") + $"\"h\":\"{H}\"}}";
    }
}
