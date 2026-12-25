using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Documents.Tests.TestObjects;

namespace Assimalign.Cohesion.Database.Documents.Tests;

/// <summary>
/// A page computes its projection for the rows that it returns, whatever the order in which they arrive.
/// </summary>
public sealed class DocumentPageProjectionTests
{
    [Theory(DisplayName = "Cohesion Test [Documents] - Page projection: a row that is not returned cannot fail the statement")]
    [InlineData("SELECT RAW 4 / d.n FROM items d LIMIT 1", new[] { "4" })]
    [InlineData("SELECT RAW 4 / d.n FROM items d OFFSET 2", new[] { "2", "1" })]
    [InlineData("SELECT RAW 4 / d.n FROM items d ORDER BY d.n DESC LIMIT 2", new[] { "1", "2" })]
    [InlineData("SELECT RAW 4 / d.n FROM items d ORDER BY d.n LIMIT 2 OFFSET 1", new[] { "4", "2" })]
    [InlineData("SELECT RAW 4 / d.n FROM items d ORDER BY d.n OFFSET 1", new[] { "4", "2", "1" })]
    [InlineData("SELECT RAW 4 / t FROM items d UNNEST d.tags AS t ORDER BY t DESC LIMIT 2", new[] { "1", "2" })]
    [InlineData("SELECT RAW 4 / SUM(d.n) FROM items d GROUP BY d.n ORDER BY d.n DESC LIMIT 1", new[] { "1" })]
    [InlineData("SELECT RAW 4 / SUM(d.n) FROM items d GROUP BY d.n OFFSET 1 LIMIT 2", new[] { "4", "2" })]
    [InlineData("SELECT 4 / (ROW_NUMBER() OVER (ORDER BY d.n) - 1) AS q FROM items d ORDER BY d.n DESC LIMIT 2", new[] { "1.3333333333333333333333333333", "2" })]
    public async Task Execute_RowOutsideThePage_ShouldNotFailTheStatementAsync(string statement, string[] expected)
    {
        // Arrange
        await using var fixture = await CreateAsync();

        // Act
        var rows = await fixture.RowsAsync(statement);

        // Assert
        rows.ShouldBe(expected);
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - Page projection: a row that is returned fails the statement, and so does each row that DISTINCT compares")]
    [InlineData("SELECT RAW 4 / d.n FROM items d LIMIT 2")]
    [InlineData("SELECT RAW 4 / d.n FROM items d ORDER BY d.n LIMIT 1")]
    [InlineData("SELECT RAW 4 / d.n FROM items d ORDER BY META(d).id DESC")]
    [InlineData("SELECT RAW META(d).id FROM items d ORDER BY 4 / d.n LIMIT 1")]
    [InlineData("SELECT DISTINCT d.n AS n, 4 / d.n AS q FROM items d ORDER BY d.n LIMIT 1")]
    [InlineData("SELECT DISTINCT d.n AS n, 4 / d.n AS q FROM items d ORDER BY d.n DESC LIMIT 1")]
    public async Task Execute_RowThatCounts_ShouldFailTheStatementAsync(string statement)
    {
        // Arrange
        await using var fixture = await CreateAsync();

        // Act
        var failure = await Should.ThrowAsync<DatabaseException>(async () => await fixture.RowsAsync(statement));

        // Assert
        failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CD02006");
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - Page projection: a subquery runs only for the rows of the page")]
    [InlineData("LIMIT 1", new[] { "[1]" }, 1)]
    [InlineData("OFFSET 1 LIMIT 2", new[] { "[0]", "[2]" }, 2)]
    [InlineData("ORDER BY d.n DESC LIMIT 1", new[] { "[4]" }, 1)]
    [InlineData("ORDER BY d.n OFFSET 1", new[] { "[1]", "[2]", "[4]" }, 3)]
    public async Task Execute_SubqueryInTheProjection_ShouldRunForThePageAsync(string clauses, string[] expected, long executed)
    {
        // Arrange
        await using var fixture = await CreateAsync();

        // Act
        var rows = await fixture.RowsAsync("SELECT RAW (SELECT RAW s.n FROM items s WHERE s.n = d.n) FROM items d " + clauses);

        // Assert
        rows.ShouldBe(expected);
        fixture.Session.LastQuerySubqueriesExecuted.ShouldBe(executed);
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - Page projection: a page of distinct rows begins after the distinct rows before it")]
    [InlineData("OFFSET 1 LIMIT 1", new[] { "True" })]
    [InlineData("OFFSET 1 LIMIT 9223372036854775807", new[] { "True" })]
    [InlineData("LIMIT 1", new[] { "False" })]
    public async Task Execute_PageOfDistinctRows_ShouldCountTheRowsBeforeItAsync(string clauses, string[] expected)
    {
        // Arrange
        await using var fixture = await CreateAsync();

        // Act
        var rows = await fixture.RowsAsync("SELECT DISTINCT RAW d.n > 1 FROM items d " + clauses);

        // Assert
        rows.ShouldBe(expected);
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - Page projection: a source and a branch have a page of their own and stop after it")]
    [InlineData("SELECT RAW s.n FROM (SELECT d.n FROM items d OFFSET 1 LIMIT 2) AS s", new[] { "0", "2" }, 3)]
    [InlineData("SELECT RAW s.n FROM (SELECT d.n FROM items d ORDER BY META(d).id DESC OFFSET 1 LIMIT 2) AS s", new[] { "2", "0" }, 3)]
    [InlineData("(SELECT RAW d.n FROM items d OFFSET 1 LIMIT 2) UNION ALL (SELECT RAW d.n FROM items d LIMIT 1)", new[] { "0", "2", "1" }, 4)]
    public async Task Execute_PageOfASource_ShouldStopAfterItsRowsAsync(string statement, string[] expected, long documentsRead)
    {
        // Arrange
        await using var fixture = await CreateAsync();

        // Act
        var rows = await fixture.RowsAsync(statement);

        // Assert
        rows.ShouldBe(expected);
        fixture.Session.LastQueryDocumentsRead.ShouldBe(documentsRead);
    }

    private static async Task<DocumentAccessFixture> CreateAsync()
    {
        var fixture = await DocumentAccessFixture.CreateAsync();
        await fixture.PutAsync("a", "{\"n\":1,\"tags\":[4,0]}");
        await fixture.PutAsync("b", "{\"n\":0,\"tags\":[1]}");
        await fixture.PutAsync("c", "{\"n\":2,\"tags\":[2]}");
        await fixture.PutAsync("d", "{\"n\":4}");
        return fixture;
    }
}
