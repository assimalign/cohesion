using System;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Execution;

namespace Assimalign.Cohesion.Database.Graph.Tests;

public sealed class GraphParseBudgetTests
{
    [Fact(DisplayName = "Cohesion Test [Database.Graph] - The engine sets a separate parse allowance with a floor")]
    public async Task ExecuteAsync_Budget_ShouldControlParsing()
    {
        // Arrange
        string text = "RETURN 1" + new string(' ', 600000);
        await using var small = GraphDatabaseEngine.Create("small", new() { QueryMemoryBudget = 1 });
        await using var large = GraphDatabaseEngine.Create("large", new() { QueryMemoryBudget = 8 * 1024 * 1024 });
        var first = await small.CreateDatabaseAsync("app", CancellationToken.None);
        var second = await large.CreateDatabaseAsync("app", CancellationToken.None);
        await using var limited = await first.CreateSessionAsync(CancellationToken.None);
        await using var allowed = await second.CreateSessionAsync(CancellationToken.None);

        // Act
        var failure = await Should.ThrowAsync<DatabaseParseException>(async () =>
            await limited.ExecuteAsync(text, cancellationToken: CancellationToken.None));
        await using var result = (DatabaseResultSet)await allowed.ExecuteAsync(text, cancellationToken: CancellationToken.None);

        // Assert
        failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CG05034");
        failure.Message.ShouldContain("1048576", Case.Sensitive);
        GraphQueryRequest.FromGql(small.ParserOptions, "RETURN 1", null).ShouldNotBeNull();
    }

    [Fact(DisplayName = "Cohesion Test [Database.Graph] - Declared scripts use a quarter of the engine budget")]
    public async Task BuildAsync_WideScript_ShouldUseEngineParseLimit()
    {
        // Arrange
        string text = "RETURN 1" + new string(' ', 1200000);
        var small = GraphDatabaseEngine.CreateBuilder("small").AddDatabase("app", db => db.Script("probe", text));
        small.Options.QueryMemoryBudget = 8 * 1024 * 1024;
        var large = GraphDatabaseEngine.CreateBuilder("large").AddDatabase("app", db => db.Script("probe", text));
        large.Options.QueryMemoryBudget = 12 * 1024 * 1024;

        // Act
        var failure = await Should.ThrowAsync<DatabaseException>(async () => await small.BuildAsync(CancellationToken.None));
        await using var started = await large.BuildAsync(CancellationToken.None);

        // Assert
        failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CG05034");
        failure.Message.ShouldContain("2097152", Case.Sensitive);
        failure.Message.ShouldContain("probe", Case.Sensitive);
    }
}
