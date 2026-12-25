using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Documents.Internal;
using Assimalign.Cohesion.Database.Documents.Language;
using Assimalign.Cohesion.Database.Documents.Tests.TestObjects;

namespace Assimalign.Cohesion.Database.Documents.Tests;

/// <summary>
/// A list that no document changes is read once for the statement. It answers as the walk over the
/// list does, which a list that a document supplies still takes.
/// </summary>
public sealed class DocumentInListTests
{
    private const string answers = "SELECT TYPE(d.v IN @) AS a, d.v IN @ AS b, TYPE(d.v NOT IN @) AS c, d.v NOT IN @ AS e FROM items d";

    private static readonly string[] _operands =
    [
        "1", "1.0", "2", "-0.5", "\"1\"", "\"\"", "\"a\"", "true", "false", "null",
        "[1]", "[1.0]", "[]", "[null]", "{\"a\":1}", "{\"a\":1.0}", "{\"a\":null}", "{}",
    ];

    [Theory(DisplayName = "Cohesion Test [Documents] - IN list: a list in a parameter answers as the same list in the document")]
    [InlineData("[]")]
    [InlineData("[1]")]
    [InlineData("[1.00,2,1,-0.50]")]
    [InlineData("[\"a\",\"\",\"1\"]")]
    [InlineData("[true,null]")]
    [InlineData("[null]")]
    [InlineData("[[1],{\"a\":1}]")]
    [InlineData("[[1.0],{\"a\":1.0},[]]")]
    [InlineData("[[null],{\"a\":null},{},2]")]
    [InlineData("[1,\"1\",true,null,[1],{\"a\":1}]")]
    [InlineData("1")]
    [InlineData("\"a\"")]
    [InlineData("null")]
    [InlineData("{\"a\":1}")]
    public async Task Execute_ListInAParameter_ShouldAnswerAsTheWalkAsync(string list)
    {
        // Arrange: one document for each operand and one without the operand.
        await using var fixture = await DocumentAccessFixture.CreateAsync();
        await fixture.FillAsync(_operands.Length + 1, i => i == _operands.Length
            ? $"{{\"list\":{list}}}" : $"{{\"v\":{_operands[i]},\"list\":{list}}}");
        var parameters = new Dictionary<string, object?> { ["list"] = JsonSerializer.Deserialize<JsonElement>(list) };

        // Act
        var read = await fixture.RowsAsync(answers.Replace("@", "$list"), parameters);
        var walked = await fixture.RowsAsync(answers.Replace("@", "d.list"));

        // Assert
        read.Count.ShouldBe(_operands.Length + 1);
        read.ShouldBe(walked);
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - IN list: constants answer as the same values in the document")]
    [InlineData("(1, 'a')", "(d.one, d.a)")]
    [InlineData("(1, NULL)", "(d.one, d.none)")]
    [InlineData("(1, MISSING)", "(d.one, d.missing)")]
    [InlineData("(NULL, MISSING)", "(d.none, d.missing)")]
    [InlineData("(MISSING, TRUE, NULL, 1.0, 'a')", "(d.missing, d.yes, d.none, d.one, d.a)")]
    [InlineData("([1], {'a': 1}, NULL)", "(d.array, d.object, d.none)")]
    [InlineData("[1, NULL, 'a']", "[d.one, d.none, d.a]")]
    [InlineData("(0.5 + 0.5)", "(d.one)")]
    public async Task Execute_ConstantValues_ShouldAnswerAsTheWalkAsync(string constants, string fields)
    {
        // Arrange
        await using var fixture = await DocumentAccessFixture.CreateAsync();
        const string values = "\"one\":1,\"a\":\"a\",\"none\":null,\"yes\":true,\"array\":[1],\"object\":{\"a\":1}";
        await fixture.FillAsync(_operands.Length + 1, i => i == _operands.Length
            ? $"{{{values}}}" : $"{{\"v\":{_operands[i]},{values}}}");

        // Act
        var read = await fixture.RowsAsync(answers.Replace("@", constants));
        var walked = await fixture.RowsAsync(answers.Replace("@", fields));

        // Assert
        read.Count.ShouldBe(_operands.Length + 1);
        read.ShouldBe(walked);
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - IN list: a list is read wherever an expression may stand")]
    [InlineData("SELECT CASE WHEN d.n IN @ THEN 'in' ELSE 'out' END AS c FROM items d")]
    [InlineData("SELECT RAW ARRAY t FOR t IN d.tags WHEN t IN @ END FROM items d")]
    [InlineData("SELECT RAW d.n FROM items d WHERE ANY t IN d.tags SATISFIES t NOT IN @ END")]
    [InlineData("SELECT RAW d.n FROM items d WHERE EXISTS (SELECT o.n FROM items o WHERE o.n = d.n + 1 AND o.n IN @)")]
    [InlineData("SELECT d.n IN @ AS k, COUNT(*) AS c FROM items d GROUP BY d.n IN @ HAVING COUNT(*) IN @ ORDER BY d.n IN @")]
    [InlineData("SELECT RAW d.n FROM items d ORDER BY d.n IN @ DESC, d.n LIMIT 3")]
    [InlineData("SELECT RAW d.n FROM items d WHERE d.n IN @ UNION SELECT RAW d.n FROM items d WHERE d.n - 1 IN @")]
    [InlineData("SELECT d.n AS n, SUM(CASE WHEN d.n IN @ THEN 1 ELSE 0 END) OVER (ORDER BY d.n) AS s FROM items d")]
    public async Task Execute_ListInAnyClause_ShouldAnswerAsTheWalkAsync(string statement)
    {
        // Arrange
        await using var fixture = await DocumentAccessFixture.CreateAsync();
        await fixture.FillAsync(6, i => $"{{\"n\":{i},\"tags\":[{i},{i + 1}]}}");
        var parameters = new Dictionary<string, object?> { ["list"] = JsonSerializer.SerializeToElement(new[] { 1, 2, 3 }) };

        // Act
        var read = await fixture.RowsAsync(statement.Replace("@", "$list"), parameters);
        var inText = await fixture.RowsAsync(statement.Replace("@", "(1, 2, 3)"));

        // Assert
        read.ShouldNotBeEmpty();
        inText.ShouldBe(read);
        read.ShouldBe(await fixture.RowsAsync(statement.Replace("d.n IN @", "(d.n = 1 OR d.n = 2 OR d.n = 3)")
            .Replace("t IN @", "(t = 1 OR t = 2 OR t = 3)").Replace("t NOT IN @", "(t != 1 AND t != 2 AND t != 3)")
            .Replace("o.n IN @", "(o.n = 1 OR o.n = 2 OR o.n = 3)").Replace("d.n - 1 IN @", "(d.n = 2 OR d.n = 3 OR d.n = 4)")
            .Replace("COUNT(*) IN @", "(COUNT(*) = 1 OR COUNT(*) = 2 OR COUNT(*) = 3)")));
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - IN list: the values are distinct and in the order of the index keys")]
    public void ReadList_MixedValues_ShouldSortThemOnce()
    {
        // Arrange: in UTF-8 the last two strings would stand the other way round.
        var parameters = new Dictionary<string, object?>
        {
            ["list"] = JsonSerializer.SerializeToElement(new object?[]
            {
                "\uE000", "\U00010000", "a", "A", "", 2, 1.0m, 1, -1.5m, true, false, true, "a", null, new[] { 1 },
            }),
        };

        // Act
        var list = new DocumentExpressionEvaluator(null, parameters).ReadList(Condition("d.v IN $list", parameters), null).ShouldNotBeNull();

        // Assert
        list.Scalars.ShouldBe(new object[] { false, true, -1.5m, 1m, 2m, "", "A", "a", "\U00010000", "\uE000" });
        list.Composites.ShouldHaveSingleItem().GetRawText().ShouldBe("[1]");
        list.HasNull.ShouldBeTrue();
        list.HasMissing.ShouldBeFalse();
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - IN list: a list larger than the statement's memory is walked")]
    public async Task Execute_ListWithoutRoom_ShouldWalkAsync()
    {
        // Arrange: the table of 1,000 numbers would take 128,000 bytes.
        await using var fixture = await DocumentAccessFixture.CreateAsync(new() { StatementMemoryBudget = 64 * 1024 });
        await fixture.FillAsync(100, i => $"{{\"n\":{i * 100}}}");
        await fixture.ExecuteAsync("CREATE INDEX by_n ON items (n)");
        const string query = "SELECT RAW d.n FROM items d WHERE d.n IN $list";
        var few = new Dictionary<string, object?> { ["list"] = JsonSerializer.SerializeToElement(Enumerable.Range(0, 100)) };
        var many = new Dictionary<string, object?> { ["list"] = JsonSerializer.SerializeToElement(Enumerable.Range(0, 1000)) };

        // Act
        var fewRows = await fixture.RowsAsync(query, few);
        long fewRead = fixture.Session.LastQueryDocumentsRead;
        var manyRows = await fixture.RowsAsync(query, many);
        long manyRead = fixture.Session.LastQueryDocumentsRead;

        // Assert
        fewRows.ShouldBe(["0"]);
        fewRead.ShouldBe(1);
        (await PrepareAsync(few)).ShouldBe((100, 12_800));
        manyRows.ShouldBe(Enumerable.Range(0, 10).Select(i => $"{i * 100}"));
        manyRead.ShouldBe(100);
        (await PrepareAsync(many)).ShouldBe((null, 0));

        ValueTask<(int? Values, long Bytes)> PrepareAsync(Dictionary<string, object?> parameters)
            => fixture.Database.RunAsync(fixture.Session, operation =>
            {
                var condition = Condition("d.n IN $list", parameters);
                new DocumentExpressionEvaluator(null, parameters, operation: operation).ValidateInputs(condition);
                return ValueTask.FromResult((operation.InLists.ShouldNotBeNull()[condition]?.Scalars.Length,
                    operation.GetStatementMemory(CancellationToken.None).Bytes));
            }, CancellationToken.None);
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - IN list: a cancellation stops the reading of a list")]
    public void ReadList_CanceledInside_ShouldStop()
    {
        // Arrange
        using var cancellation = new CancellationTokenSource();
        var parameters = new Dictionary<string, object?> { ["list"] = JsonSerializer.SerializeToElement(Enumerable.Range(0, 1000)) };
        var memory = new DocumentAggregateMemory(1024 * 1024, CancellationToken.None);
        int values = 0;
        memory.RetentionObserved = () =>
        {
            if (++values == 3) { cancellation.Cancel(); }
        };
        using var retained = memory.Reserve();
        var evaluator = new DocumentExpressionEvaluator(null, parameters, cancellation.Token);

        // Act
        Should.Throw<OperationCanceledException>(() => evaluator.ReadList(Condition("d.v IN $list", parameters), retained));

        // Assert
        values.ShouldBe(3);
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - IN list: a value that fails reports its error only where a document reaches it")]
    public async Task Execute_FailingValue_ShouldReportWhereItIsReachedAsync()
    {
        // Arrange
        await using var fixture = await DocumentAccessFixture.CreateAsync();
        await fixture.FillAsync(4, i => $"{{\"n\":{i}}}");
        await fixture.ExecuteAsync("CREATE INDEX by_n ON items (n)");
        await fixture.Session.CreateCollectionAsync("empty", CancellationToken.None);
        const string query = "SELECT RAW d.n FROM items d WHERE ";

        // Act
        var failure = await Should.ThrowAsync<DatabaseException>(async () => await fixture.RowsAsync(query + "d.n IN (1, 1 / 0)"));
        var unreached = await fixture.RowsAsync(query + "d.n < 2 OR d.n > 5 AND d.n IN (1, 1 / 0) OR d.n >= 2 OR d.n IN (1 / 0)");
        var nothing = await fixture.RowsAsync("SELECT RAW d.n FROM empty d WHERE d.n IN (1 / 0)");

        // Assert
        failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CD02006");
        unreached.ShouldBe(["0", "1", "2", "3"]);
        nothing.ShouldBeEmpty();
    }

    private static OqlInExpression Condition(string predicate, IReadOnlyDictionary<string, object?> parameters)
        => ((OqlSelectExpression)DocumentQueryRequest.FromOql("SELECT * FROM items d WHERE " + predicate, parameters)
            .Statement.OqlExpression).Predicate.ShouldBeOfType<OqlInExpression>();
}
