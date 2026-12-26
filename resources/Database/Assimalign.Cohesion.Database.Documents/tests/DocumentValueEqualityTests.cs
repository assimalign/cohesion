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
using Assimalign.Cohesion.Database.Execution;

namespace Assimalign.Cohesion.Database.Documents.Tests;

/// <summary>
/// The hash that finds the group of a row, and the values that DISTINCT and the set operations have seen.
/// </summary>
public sealed class DocumentValueEqualityTests
{
    private static readonly DocumentValueEquality _equality = new(CancellationToken.None);

    [Theory(DisplayName = "Cohesion Test [Documents] - Value hash: values that are equal have one hash")]
    [InlineData("1", "1.0", "1e0", "10e-1", "0.1e1", "1.0000000000000000000000000000")]
    [InlineData("0", "-0", "0.0", "-0.00", "0e5", "-0e-5")]
    [InlineData("100", "1e2", "100.000", "0.01e4", "1.00E+2")]
    [InlineData("-12.5", "-12.50", "-125e-1", "-0.125e2")]
    [InlineData("79228162514264337593543950335", "7.9228162514264337593543950335e28", "79228162514264337593543950335.0")]
    [InlineData("7.9228162514264337593543950335", "79228162514264337593543950335e-28")]
    [InlineData("\"é1\"", "\"\\u00e91\"", "\"\\u00e9\\u0031\"")]
    [InlineData("\"a/\\\"b\"", "\"\\u0061\\/\\u0022b\"")]
    [InlineData("\"\"")]
    [InlineData("[-0.50,0]", "[-0.5,-0]", "[-5e-1,-0.0]", "[-0.5000000000000000000000000000,0e3]")]
    [InlineData("[0.1,1]", "[0.10000000000000000000000000000000000001,0.99999999999999999999999999999999999999]")]
    [InlineData("[1,\"é\",null]", "[1.0, \"\\u00e9\", null]", "[ 1e0 ,\"é\",null ]")]
    [InlineData("{\"a\":1,\"b\":{\"c\":[2.50]}}", "{\"b\":{\"c\":[2.5]},\"a\":1.0}", "{\"\\u0061\":1,\"b\":{\"\\u0063\":[25e-1]}}")]
    [InlineData("[]")]
    [InlineData("{}")]
    [InlineData("null")]
    [InlineData("true")]
    public void GetHashCode_EqualValues_ShouldBeEqual(params string[] texts)
    {
        // Arrange
        var values = texts.SelectMany(Forms).ToArray();

        foreach (object? left in values)
        {
            foreach (object? right in values)
            {
                // Act & Assert
                _equality.Equals(left, right).ShouldBeTrue();
                _equality.GetHashCode(right).ShouldBe(_equality.GetHashCode(left));
                _equality.Equals([left, 7L], [right, 7m]).ShouldBeTrue();
                _equality.GetHashCode([right, 7m]).ShouldBe(_equality.GetHashCode([left, 7L]));
            }
        }
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - Value hash: values of different kinds and contents are apart")]
    public void GetHashCode_DifferentValues_ShouldDiffer()
    {
        // Arrange
        object?[] values = [null, DocumentMissing.Instance, false, true, .. new[]
        {
            "0", "1", "2", "10", "100", "0.1", "0.01", "-1", "1e20", "\"\"", "\"0\"", "\"1\"", "\"a\"", "\"A\"", "\"a \"", "\"null\"",
            "[]", "[null]", "[[]]", "[0]", "[false]", "[\"\"]", "[1,2]", "[2,1]", "[1,[2]]", "[[1],2]", "[12]",
            "{}", "{\"a\":1}", "{\"a\":2}", "{\"b\":1}", "{\"a\":\"b\",\"b\":\"a\"}", "{\"a\":\"a\",\"b\":\"b\"}", "{\"a\":null}", "[{\"a\":1}]", "{\"a\":[1]}",
        }.Select(text => Parse(text))];

        for (int left = 0; left < values.Length; left++)
        {
            for (int right = left + 1; right < values.Length; right++)
            {
                // Act & Assert: every process has its own hash, and two of these values meet once in millions of runs.
                _equality.Equals(values[left], values[right]).ShouldBeFalse($"{left} and {right}");
                _equality.GetHashCode(values[left]).ShouldNotBe(_equality.GetHashCode(values[right]), $"{left} and {right}");
            }
        }
        _equality.Equals([1m, 2m], [2m, 1m]).ShouldBeFalse();
        _equality.GetHashCode([1m, 2m]).ShouldNotBe(_equality.GetHashCode([2m, 1m]));
        _equality.Equals([1m], [1m, 2m]).ShouldBeFalse();
        _equality.Equals(null, (object?[]?)[]).ShouldBeFalse();
        _equality.Equals((object?[]?)null, null).ShouldBeTrue();
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - Value hash: 50,000 numbers keep their hash whatever zeros follow them and with an exponent")]
    public void GetHashCode_NumbersWithZeros_ShouldBeEqual()
    {
        // Arrange
        var random = new Random(1528);
        var seen = new HashSet<int>();
        var parts = new HashSet<int>();
        var numbers = new HashSet<decimal>();
        for (int round = 0; round < 50_000; round++)
        {
            byte scale = (byte)random.Next(29);
            decimal number = new(random.Next() >> random.Next(32), random.Next() >> random.Next(32), random.Next() >> random.Next(32), random.Next(2) == 0, scale);
            decimal longer = number;
            try { longer *= 1.000m; }
            catch (OverflowException) { }

            // Act
            int hash = _equality.GetHashCode(number);

            // Assert
            if (longer == number) { _equality.GetHashCode(longer).ShouldBe(hash, number.ToString(CultureInfo.InvariantCulture)); }
            _equality.Equals(number, longer).ShouldBe(longer == number);
            int part = _equality.GetHashCode(Parse($"[{number.ToString(CultureInfo.InvariantCulture)}]"));
            if (longer == number) { _equality.GetHashCode(Parse($"[{longer.ToString(CultureInfo.InvariantCulture)}]")).ShouldBe(part); }
            decimal digits = new(decimal.GetBits(number)[0], decimal.GetBits(number)[1], decimal.GetBits(number)[2], number < 0, 0);
            _equality.GetHashCode(Parse($"[{digits.ToString(CultureInfo.InvariantCulture)}E-{scale}]")).ShouldBe(part);
            if (numbers.Add(number)) { seen.Add(hash); parts.Add(part); }
        }
        seen.Count.ShouldBeGreaterThan(numbers.Count - 50);
        parts.Count.ShouldBeGreaterThan(numbers.Count - 50);
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - Value hash: a comparison reports its work and a hash does not")]
    public void Equality_Work_ShouldBeReported()
    {
        // Arrange
        int work = 0;
        var equality = new DocumentValueEquality(CancellationToken.None, () => work++);
        var set = new HashSet<JsonElement>(equality);

        // Act
        set.Add(Parse("1"));
        int added = work;
        set.Add(Parse("1.0"));

        // Assert
        added.ShouldBe(0);
        work.ShouldBe(1);
        set.Count.ShouldBe(1);
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - Value hash: a canceled statement stops inside a value")]
    public void GetHashCode_Canceled_ShouldThrow()
    {
        // Arrange
        using var source = new CancellationTokenSource();
        var equality = new DocumentValueEquality(source.Token);
        var array = Parse("[1,[2]]");
        source.Cancel();

        // Act & Assert
        Should.Throw<OperationCanceledException>(() => equality.GetHashCode(array));
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - Many groups: the first representation stays and the groups keep the order of their keys")]
    [InlineData("SELECT d.k, COUNT(*) AS n FROM items AS d GROUP BY d.k",
        "MISSING:2|null:2|false:1|true:2|-3:1|0.0:3|1.0:4|2:1|10:1|\"\":1|\"10\":1|\"a\":2|\"b\":1|[]:1|[1.0]:2|[1,2]:1|{}:1|{\"b\":2,\"a\":1}:2|")]
    [InlineData("SELECT d.k, COUNT(*) AS n FROM items AS d GROUP BY d.k ORDER BY COUNT(*) DESC, d.k DESC LIMIT 3",
        "1.0:4|0.0:3|{\"b\":2,\"a\":1}:2|")]
    [InlineData("SELECT DISTINCT d.k, 1 AS n FROM items AS d ORDER BY d.k DESC LIMIT 4", "{\"b\":2,\"a\":1}:1|{}:1|[1,2]:1|[1.0]:1|")]
    [InlineData("SELECT d.t AS k, COUNT(DISTINCT d.k) AS n FROM items AS d GROUP BY d.t", "1:16|")]
    public async Task Execute_MixedKeys_ShouldKeepOrderAsync(string query, string expected)
    {
        // Arrange: the ids give the order in which the rows arrive.
        string?[] keys = ["1.0", "\"b\"", null, "0.0", "true", "{\"b\":2,\"a\":1}", "[1.0]", "1", "\"a\"", "null", "2", "-0", "[]", "\"10\"", "10", "{}",
            "[1,2]", "\"\\u0061\"", "false", "1e0", "null", "{\"a\":1.0,\"b\":2}", "-3", "0", "true", "[1]", "\"\"", null, "10e-1"];
        await using var engine = DocumentDatabaseEngine.CreateBuilder("many-groups").Build();
        var database = await engine.CreateDatabaseAsync("test", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        var items = await session.CreateCollectionAsync("items", CancellationToken.None);
        for (int index = 0; index < keys.Length; index++)
        {
            await items.PutAsync(session, index.ToString("D3", CultureInfo.InvariantCulture),
                Encoding.UTF8.GetBytes(keys[index] is string key ? $"{{\"t\":1,\"k\":{key}}}" : "{\"t\":1}"), cancellationToken: CancellationToken.None);
        }

        // Act
        await using var result = (await session.ExecuteAsync(query, null, CancellationToken.None)).ShouldBeAssignableTo<DatabaseResultSet>();
        var text = new StringBuilder();
        await foreach (var row in result.GetRowsAsync(CancellationToken.None))
        { text.Append(row.IsMissing(0) ? "MISSING" : Text(row.GetValue(0))).Append(':').Append(Text(row.GetValue(1))).Append('|'); }

        // Assert
        text.ToString().ShouldBe(expected);
    }

    private static JsonElement Parse(string text)
    {
        using var document = JsonDocument.Parse(text);
        return document.RootElement.Clone();
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - Many groups: a statement that is canceled with its last row stops in the sort of the groups")]
    public async Task Execute_CanceledBeforeTheSort_ShouldStopAsync()
    {
        // Arrange: the last of the rows cancels the statement, and the keys are not in order.
        using var cancellation = new CancellationTokenSource();
        var builder = DocumentDatabaseEngine.CreateBuilder("canceled-sort");
        builder.Functions.Add(DocumentScalarFunction.Create<decimal, decimal>("mark", number =>
        {
            if (number == 1) { cancellation.Cancel(); }
            return number;
        }));
        await using var engine = builder.Build();
        var database = await engine.CreateDatabaseAsync("test", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        var items = await session.CreateCollectionAsync("items", CancellationToken.None);
        foreach (int key in new[] { 3, 2, 4, 1 })
        {
            await items.PutAsync(session, (9 - key).ToString(CultureInfo.InvariantCulture), Encoding.UTF8.GetBytes($"{{\"k\":{key}}}"),
                cancellationToken: CancellationToken.None);
        }

        // Act
        var execute = async () => await session.ExecuteAsync("SELECT d.k, SUM(mark(d.k)) AS s FROM items AS d GROUP BY d.k", null, cancellation.Token);

        // Assert
        await execute.ShouldThrowAsync<OperationCanceledException>();
    }

    // A value as a part of a document, and as an expression gives it.
    private static IEnumerable<object?> Forms(string text)
    {
        var json = Parse(text);
        yield return json;
        yield return DocumentExpressionEvaluator.ReadValue(json);
        if (json.ValueKind == JsonValueKind.Number && json.TryGetInt64(out long number)) { yield return number; }
    }

    private static string Text(object? value) => value switch
    {
        null => "null",
        JsonElement json => json.GetRawText(),
        string text => $"\"{text}\"",
        bool boolean => boolean ? "true" : "false",
        _ => Convert.ToString(value, CultureInfo.InvariantCulture)!,
    };
}
