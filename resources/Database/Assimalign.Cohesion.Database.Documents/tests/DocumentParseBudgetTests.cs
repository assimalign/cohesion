using System;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Execution;

namespace Assimalign.Cohesion.Database.Documents.Tests;

public sealed class DocumentParseBudgetTests
{
    [Fact(DisplayName = "Cohesion Test [Database.Documents] - The engine sets a separate parse allowance with a floor")]
    public async Task ExecuteAsync_Budget_ShouldControlParsing()
    {
        // Arrange
        string text = "SELECT * FROM cohesion_schema.collections" + new string(' ', 600000);
        await using var small = DocumentDatabaseEngine.Create("small", new() { StatementMemoryBudget = 1 });
        await using var large = DocumentDatabaseEngine.Create("large", new() { StatementMemoryBudget = 8 * 1024 * 1024 });
        var first = await small.CreateDatabaseAsync("app", CancellationToken.None);
        var second = await large.CreateDatabaseAsync("app", CancellationToken.None);
        await using var limited = await first.CreateSessionAsync(CancellationToken.None);
        await using var allowed = await second.CreateSessionAsync(CancellationToken.None);

        // Act
        var failure = await Should.ThrowAsync<DatabaseParseException>(async () =>
            await limited.ExecuteAsync(text, cancellationToken: CancellationToken.None));
        await using var result = (DatabaseResultSet)await allowed.ExecuteAsync(text, cancellationToken: CancellationToken.None);

        // Assert
        failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CD05025");
        failure.Message.ShouldContain("1048576", Case.Sensitive);
        DocumentQueryRequest.FromOql(small.ParserOptions, "SELECT * FROM cohesion_schema.collections", null).ShouldNotBeNull();
    }
}
