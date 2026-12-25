using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Documents.Internal;
using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Documents.Tests;

/// <summary>
/// A double or float parameter means the number it prints, the one a JSON writer stores for it. The
/// runtime's own conversion returns the exact binary value instead, 0.1000000000000000055511151231
/// for 0.1, which no stored document holds.
/// </summary>
public sealed class DocumentApproximateNumberTests
{
    [Theory(DisplayName = "Cohesion Test [Documents] - Approximate numbers: a double or float parameter finds the document with its printed digits")]
    [InlineData("n = $double", false)]
    [InlineData("n = $double", true)]
    [InlineData("n = $float", false)]
    [InlineData("n = $float", true)]
    [InlineData("n IN [7, $double]", false)]
    [InlineData("n IN [7, $double]", true)]
    [InlineData("n >= $double AND n <= $double", true)]
    [InlineData("n BETWEEN $float AND $float", true)]
    [InlineData("n + 1 = $double + 1", false)]
    [InlineData("n * 100 = $float * 100", false)]
    public async Task Execute_ApproximateParameter_ShouldFindTheDocumentAsync(string predicate, bool indexed)
    {
        // Arrange
        await using var engine = DocumentDatabaseEngine.Create("approximate", new());
        var database = await engine.CreateDatabaseAsync("approximate", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        var items = await session.CreateCollectionAsync("items", CancellationToken.None);
        await items.PutAsync(session, "below", "{\"n\":2.6749999}"u8.ToArray(), cancellationToken: CancellationToken.None);
        await items.PutAsync(session, "same", "{\"n\":2.675}"u8.ToArray(), cancellationToken: CancellationToken.None);
        await items.PutAsync(session, "above", "{\"n\":2.6750001}"u8.ToArray(), cancellationToken: CancellationToken.None);
        if (indexed)
        {
            await session.ExecuteAsync("CREATE INDEX by_n ON items (n)", cancellationToken: CancellationToken.None);
        }

        // Act
        var found = await ValuesAsync(session, $"SELECT RAW META().id FROM items WHERE {predicate}");

        // Assert
        found.ShouldBe(["same"]);
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - Approximate numbers: a double or float parameter is stored and computed with its printed digits")]
    [InlineData("INSERT INTO items (KEY, VALUE) VALUES ('new', {'n': $double})", "2.675")]
    [InlineData("INSERT INTO items (KEY, VALUE) VALUES ('new', {'n': $float})", "2.675")]
    [InlineData("INSERT INTO items (KEY k, VALUE v) SELECT 'new' AS k, {'n': $double * 2} AS v FROM items", "5.350")]
    [InlineData("UPSERT INTO items (KEY, VALUE) VALUES ('new', {'n': $float + 0.2})", "2.875")]
    public async Task Execute_ApproximateValue_ShouldStorePrintedDigitsAsync(string statement, string expected)
    {
        // Arrange
        await using var engine = DocumentDatabaseEngine.Create("approximate", new());
        var database = await engine.CreateDatabaseAsync("approximate", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        var items = await session.CreateCollectionAsync("items", CancellationToken.None);
        await items.PutAsync(session, "seed", "{\"n\":0}"u8.ToArray(), cancellationToken: CancellationToken.None);

        // Act
        await session.ExecuteAsync(statement, Parameters(), CancellationToken.None);
        await session.ExecuteAsync("UPDATE items SET n = $double WHERE META().id = 'seed'", Parameters(), CancellationToken.None);

        // Assert
        var stored = (await items.GetAsync(session, "new", CancellationToken.None)).ShouldNotBeNull();
        Encoding.UTF8.GetString(stored.Content.Span).ShouldBe($"{{\"n\":{expected}}}");
        var updated = (await items.GetAsync(session, "seed", CancellationToken.None)).ShouldNotBeNull();
        Encoding.UTF8.GetString(updated.Content.Span).ShouldBe("{\"n\":2.675}");
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - Approximate numbers: a result row writes a double or float with its printed digits")]
    public void Write_ApproximateValues_ShouldWritePrintedDigits()
    {
        // Arrange
        using var encoder = new DocumentRowWriter();
        var row = new DocumentQueryResult.DocumentQueryRow([0.1, 2.675f], default);
        DatabaseColumn[] columns =
        [
            new() { Name = "double", Ordinal = 0, Type = DatabaseType.Float64 },
            new() { Name = "float", Ordinal = 1, Type = DatabaseType.Float32 },
        ];

        // Act
        ReadOnlyMemory<byte> payload = encoder.Write(row, columns, bareValue: false);

        // Assert
        Encoding.UTF8.GetString(payload.Span).ShouldBe("{\"double\":0.1,\"float\":2.675}");
    }

    private static Dictionary<string, object?> Parameters()
    {
        return new Dictionary<string, object?> { ["double"] = 2.675, ["float"] = 2.675f };
    }

    private static async Task<List<object?>> ValuesAsync(DocumentDatabaseSession session, string statement)
    {
        await using var result = (DatabaseResultSet)await session.ExecuteAsync(statement, Parameters(), CancellationToken.None);
        var values = new List<object?>();
        await foreach (var row in result.GetRowsAsync(CancellationToken.None))
        {
            values.Add(row.GetValue(0));
        }

        return values;
    }
}
